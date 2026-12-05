"""``components.installed`` без сети: поколение ядра и число general*.bat."""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import components, zapret_core  # noqa: E402


class InstalledCoreTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-core-")
        self.addCleanup(self._tmp.cleanup)
        self.root = Path(self._tmp.name)

    def _dir(self, name: str = "zapret") -> Path:
        path = self.root / name
        path.mkdir()
        return path

    def test_v1_core(self) -> None:
        target = self._dir()
        (target / "bin").mkdir()
        (target / "bin" / "winws.exe").write_bytes(b"MZ")
        (target / "general.bat").write_text("@echo off\n", encoding="utf-8")
        state = components.installed({"zapret_dir": str(target)})
        self.assertEqual(state["zapret_core"], zapret_core.CORE_V1)
        self.assertTrue(state["zapret"])
        self.assertEqual(state["zapret_dir"], str(target))

    def test_v2_core_by_exe(self) -> None:
        target = self._dir()
        (target / "bin").mkdir()
        (target / "bin" / "winws2.exe").write_bytes(b"MZ")
        (target / "general.bat").write_text("@echo off\n", encoding="utf-8")
        state = components.installed({"zapret_dir": str(target)})
        self.assertEqual(state["zapret_core"], zapret_core.CORE_V2)

    def test_v2_core_by_lua_dir(self) -> None:
        target = self._dir()
        (target / "lua").mkdir()
        (target / "general.bat").write_text("@echo off\n", encoding="utf-8")
        state = components.installed({"zapret_dir": str(target)})
        self.assertEqual(state["zapret_core"], zapret_core.CORE_V2)

    def test_empty_dir_is_unknown(self) -> None:
        target = self._dir()
        state = components.installed({"zapret_dir": str(target)})
        self.assertEqual(state["zapret_core"], zapret_core.CORE_UNKNOWN)
        self.assertFalse(state["zapret"])
        self.assertEqual(state["zapret_bats"], 0)

    def test_missing_dir_is_unknown(self) -> None:
        state = components.installed(
            {"zapret_dir": str(self.root / "no-such-dir")})
        self.assertEqual(state["zapret_core"], zapret_core.CORE_UNKNOWN)
        self.assertEqual(state["zapret_dir"], "")
        self.assertFalse(state["zapret"])

    def test_empty_config_is_unknown(self) -> None:
        state = components.installed({"zapret_dir": "", "tgws_exe": ""})
        self.assertEqual(state["zapret_core"], zapret_core.CORE_UNKNOWN)
        self.assertFalse(state["zapret"])
        self.assertFalse(state["tgws"])

    def test_zapret_bats_counts_general_only(self) -> None:
        target = self._dir()
        (target / "bin").mkdir()
        (target / "bin" / "winws2.exe").write_bytes(b"MZ")
        (target / "general.bat").write_text("@echo off\n", encoding="utf-8")
        (target / "general (ALT).bat").write_text(
            "@echo off\n", encoding="utf-8")
        (target / "other.bat").write_text("@echo off\n", encoding="utf-8")
        (target / "readme.txt").write_text("x", encoding="utf-8")
        state = components.installed({"zapret_dir": str(target)})
        self.assertEqual(state["zapret_bats"], 2)
        self.assertTrue(state["zapret"])

    def test_core_without_bats_is_not_installed(self) -> None:
        target = self._dir()
        (target / "bin").mkdir()
        (target / "bin" / "winws2.exe").write_bytes(b"MZ")
        state = components.installed({"zapret_dir": str(target)})
        self.assertEqual(state["zapret_core"], zapret_core.CORE_V2)
        self.assertFalse(state["zapret"])


if __name__ == "__main__":
    unittest.main()
