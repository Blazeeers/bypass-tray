"""Скрипт самообновления: ожидание старта новой версии, откат, .old.

Живых обновлений нет: проверяется только текст ``update.ps1``, его разбор
Windows PowerShell и порядок блоков. Запуск:
``python -m unittest tests.test_self_update -v``.
"""

from __future__ import annotations

import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import self_update  # noqa: E402


class WriteScriptTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-selfupd-")
        self.addCleanup(self.tmp.cleanup)
        self.base = Path(self.tmp.name)
        self.app = self.base / "Обходы"
        self.app.mkdir()
        self.archive = self.base / "obhody-2.0.10.zip"
        self.archive.write_bytes(b"zip")
        self.path = self_update.write_script(
            self.app, self.archive, version="2.0.10")
        self.text = self.path.read_text(encoding="utf-8-sig")

    def test_script_is_utf8_bom(self) -> None:
        self.assertTrue(self.path.read_bytes().startswith(b"\xef\xbb\xbf"))

    def test_waits_for_success_marker_before_deleting_old(self) -> None:
        marker = self.text.index("startup-ok")
        rollback = self.text.index("откат: новая версия не стартовала")
        remove_old = self.text.index("Remove-Item -LiteralPath $OldDir")
        self.assertLess(marker, rollback)
        self.assertLess(rollback, remove_old)

    def test_version_and_log_are_written(self) -> None:
        self.assertIn("$NewVersion = '2.0.10'", self.text)
        self.assertIn("startup.log", self.text)
        self.assertIn("запуск $NewVersion", self.text)
        self.assertIn("$Deadline = (Get-Date).AddSeconds(60)", self.text)

    def test_rollback_restores_and_restarts_old(self) -> None:
        self.assertIn("Stop-NewProcess", self.text)
        self.assertIn("Restore-Old", self.text)
        self.assertIn(
            "Move-Item -LiteralPath $OldDir -Destination $AppDir", self.text)
        self.assertIn("Write-Log 'старая версия запущена'", self.text)

    def test_no_placeholders_left(self) -> None:
        for placeholder in ("@APP_DIR@", "@ZIP_PATH@", "@EXE_NAME@",
                            "@NEW_VERSION@", "@WAIT@", "@SUCCESS_WAIT@"):
            self.assertNotIn(placeholder, self.text)

    def test_script_parses_in_powershell(self) -> None:
        if os.name != "nt":
            self.skipTest("PowerShell проверяется только на Windows")
        printable = str(self.path).replace("'", "''")
        command = ("$null = [scriptblock]::Create((Get-Content -Raw "
                   f"'{printable}'))")
        completed = subprocess.run(
            ["powershell.exe", "-NoProfile", "-Command", command],
            capture_output=True, text=True, timeout=60)
        self.assertEqual(completed.returncode, 0,
                         completed.stderr or completed.stdout)


if __name__ == "__main__":
    unittest.main()
