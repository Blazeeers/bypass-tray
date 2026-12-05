"""``strategy.extract_command`` принимает ядро zapret 2.0 (winws2.exe)."""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import strategy  # noqa: E402


class ExtractCommandV2Tests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        self.addCleanup(self.tmp.cleanup)

    def write_bat(self, name: str, text: str) -> Path:
        path = self.dir / name
        path.write_text(text, encoding="utf-8")
        return path

    def test_winws2_command_is_extracted(self) -> None:
        bat = self.write_bat("general.bat", (
            "@echo off\n"
            'set "BIN=%~dp0bin\\"\n'
            'set "LISTS=%~dp0lists\\"\n'
            'start "zapret: %~n0" /min "%BIN%winws2.exe" '
            "--wf-tcp-out=80,443 ^\n"
            '--hostlist="%LISTS%list-general.txt" ^\n'
            "--lua-desync=fake:blob=quic_google:repeats=6 ^\n"
            "--lua-desync=multisplit:pos=1:seqovl=681\n"
        ))
        command = strategy.extract_command(bat, timeout=20)
        self.assertIn("winws2.exe", command.lower())
        self.assertIn("--lua-desync=fake:blob=quic_google:repeats=6", command)
        self.assertIn("list-general.txt", command)

    def test_empty_title_is_accepted(self) -> None:
        bat = self.write_bat("empty-title.bat", (
            "@echo off\n"
            'start "" /min "%~dp0bin\\winws2.exe" '
            "--lua-desync=multidisorder:pos=1,midsld\n"
        ))
        command = strategy.extract_command(bat, timeout=20)
        self.assertIn("winws2.exe", command.lower())
        self.assertIn("multidisorder", command)

    def test_v1_is_still_accepted(self) -> None:
        bat = self.write_bat("old.bat", (
            "@echo off\n"
            'start "zapret: %~n0" /min "%~dp0bin\\winws.exe" '
            "--dpi-desync=fake\n"
        ))
        self.assertIn("winws.exe",
                      strategy.extract_command(bat, timeout=20).lower())

    def test_without_start_line_is_empty(self) -> None:
        bat = self.write_bat("plain.bat", "@echo off\nrem ничего\n")
        self.assertEqual(strategy.extract_command(bat, timeout=20), "")


if __name__ == "__main__":
    unittest.main()
