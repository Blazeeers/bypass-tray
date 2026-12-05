"""Остановка обхода: гасятся оба ядра zapret — winws и winws2."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import actions  # noqa: E402

WINWS = "taskkill /f /im winws.exe"
WINWS2 = "taskkill /f /im winws2.exe"


class StopAllLinesTests(unittest.TestCase):
    def test_both_kernels_are_killed(self) -> None:
        lines = actions._stop_all_lines(True, ["WinDivert", "windivert"])
        self.assertEqual(lines[0], "sc.exe stop zapret")
        self.assertIn(WINWS, lines)
        self.assertIn(WINWS2, lines)
        # Старое имя осталось, новое идёт сразу за ним.
        self.assertEqual(lines.index(WINWS2), lines.index(WINWS) + 1)

    def test_drivers_are_stopped_after_both_kills(self) -> None:
        lines = actions._stop_all_lines(True, ["WinDivert"])
        self.assertLess(lines.index(WINWS2),
                        lines.index("sc.exe stop WinDivert"))

    def test_without_service(self) -> None:
        lines = actions._stop_all_lines(False, [])
        self.assertEqual(lines, [WINWS, WINWS2])

    def test_command_joins_both_kills(self) -> None:
        command = actions._stop_all_command(False, [])
        self.assertIn(WINWS, command)
        self.assertIn(WINWS2, command)


if __name__ == "__main__":
    unittest.main()
