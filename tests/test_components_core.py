"""Установка zapret: проверка ядра, отказ при запущенном winws."""

from __future__ import annotations

import shutil
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import actions, components, zapret_core  # noqa: E402

ASSET = {"name": "zapret.zip", "url": "https://example.invalid/zapret.zip",
         "size": 10, "tag": "2.0.0", "repo": components.ZAPRET_REPO}

V2_ENTRIES = {
    "bin/winws2.exe": b"MZ",
    "lua/zapret-lib.lua": b"--",
    "general.bat": b"@echo off\n",
}
V1_ENTRIES = {
    "bin/winws.exe": b"MZ",
    "general.bat": b"@echo off\n",
}


class InstallZapretCoreTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        self.target = self.dir / "zapret"
        self.addCleanup(self.tmp.cleanup)

    def make_archive(self, entries: dict[str, bytes]) -> Path:
        path = self.dir / "release.zip"
        with zipfile.ZipFile(path, "w") as bundle:
            for name, data in entries.items():
                bundle.writestr(name, data)
        return path

    def run_install(self, entries: dict[str, bytes],
                    pids: set[int] = frozenset()) -> dict:
        archive = self.make_archive(entries)

        def fake_download(url, target, progress=None):
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(archive, target)
            return Path(target)

        with mock.patch.object(components, "latest_asset", return_value=ASSET), \
                mock.patch.object(components, "download",
                                  side_effect=fake_download), \
                mock.patch.object(actions, "_pids", return_value=set(pids)):
            return components.install_zapret(target=self.target)

    def test_v2_is_detected(self) -> None:
        result = self.run_install(V2_ENTRIES)
        self.assertTrue(result["ok"], result["error"])
        self.assertEqual(result["core"], zapret_core.CORE_V2)
        self.assertEqual(result["dir"], str(self.target))
        self.assertTrue((self.target / "bin" / "winws2.exe").is_file())
        self.assertEqual(result["bats"], 1)

    def test_v1_is_detected(self) -> None:
        result = self.run_install(V1_ENTRIES)
        self.assertTrue(result["ok"], result["error"])
        self.assertEqual(result["core"], zapret_core.CORE_V1)

    def test_archive_without_kernel_is_rejected(self) -> None:
        result = self.run_install({"general.bat": b"@echo off\n"})
        self.assertFalse(result["ok"])
        self.assertIn("winws", result["error"])
        self.assertEqual(result["core"], "")
        self.assertFalse(self.target.exists())

    def test_running_winws_blocks_replacement(self) -> None:
        result = self.run_install(V2_ENTRIES, pids={4242})
        self.assertFalse(result["ok"])
        self.assertIn("winws", result["error"])
        self.assertIn("WinError 32", result["error"])
        self.assertFalse(self.target.exists())

    def test_core_key_does_not_break_result_items(self) -> None:
        result = self.run_install(V2_ENTRIES)
        items = components._result_items(result)
        self.assertTrue(items["zapret"]["ok"])
        self.assertEqual(items["zapret"]["version"], "2.0.0")


if __name__ == "__main__":
    unittest.main()
