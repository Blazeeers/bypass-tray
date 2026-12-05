"""Поколение zapret: определение по файлам и по командной строке."""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import zapret_core  # noqa: E402


class DetectTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        self.addCleanup(self.tmp.cleanup)

    def touch(self, relative: str) -> Path:
        path = self.dir / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(b"")
        return path

    def test_constants(self) -> None:
        self.assertEqual(zapret_core.CORE_V1, "v1")
        self.assertEqual(zapret_core.CORE_V2, "v2")
        self.assertEqual(zapret_core.CORE_UNKNOWN, "")

    def test_exe_name(self) -> None:
        self.assertEqual(zapret_core.exe_name(zapret_core.CORE_V2), "winws2.exe")
        self.assertEqual(zapret_core.exe_name(zapret_core.CORE_V1), "winws.exe")
        self.assertEqual(zapret_core.exe_name(zapret_core.CORE_UNKNOWN), "")

    def test_v2_by_winws2(self) -> None:
        self.touch("bin/winws2.exe")
        self.assertEqual(zapret_core.detect(self.dir), zapret_core.CORE_V2)

    def test_v2_by_lua_dir(self) -> None:
        (self.dir / "lua").mkdir()
        self.assertEqual(zapret_core.detect(self.dir), zapret_core.CORE_V2)

    def test_v1_by_winws(self) -> None:
        self.touch("bin/winws.exe")
        self.assertEqual(zapret_core.detect(self.dir), zapret_core.CORE_V1)

    def test_unknown_and_bad_input(self) -> None:
        self.assertEqual(zapret_core.detect(self.dir), zapret_core.CORE_UNKNOWN)
        self.assertEqual(zapret_core.detect(None), zapret_core.CORE_UNKNOWN)
        self.assertEqual(zapret_core.detect(""), zapret_core.CORE_UNKNOWN)
        missing = self.dir / "нет-такой"
        self.assertEqual(zapret_core.detect(missing), zapret_core.CORE_UNKNOWN)


class FromCmdlineTests(unittest.TestCase):
    def test_v2_by_winws2(self) -> None:
        cmd = '"C:\\zapret\\bin\\winws2.exe" --lua-desync=fake'
        self.assertEqual(zapret_core.from_cmdline(cmd), zapret_core.CORE_V2)

    def test_v1_by_winws(self) -> None:
        cmd = '"C:\\zapret\\bin\\winws.exe" --dpi-desync=fake'
        self.assertEqual(zapret_core.from_cmdline(cmd), zapret_core.CORE_V1)

    def test_winws2_wins_when_both_present(self) -> None:
        cmd = "winws2.exe --old winws.exe"
        self.assertEqual(zapret_core.from_cmdline(cmd), zapret_core.CORE_V2)

    def test_empty(self) -> None:
        for value in (None, "", "sc.exe stop zapret", 42):
            with self.subTest(value=value):
                self.assertEqual(zapret_core.from_cmdline(value),
                                 zapret_core.CORE_UNKNOWN)


if __name__ == "__main__":
    unittest.main()
