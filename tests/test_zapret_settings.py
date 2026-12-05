"""Настройки zapret 2.0: utils\\youtube_ws.enabled и utils\\game_filter.enabled.

Формат взят из service.bat 2.0.0, а не из спецификации:
``youtube_ws.enabled`` — одна строка ``mode=<режим>``;
``game_filter.enabled`` — строки ``mode=``, ``tcp=``, ``udp=``.
"""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config  # noqa: E402


class NormaliseTests(unittest.TestCase):
    def test_youtube_modes(self) -> None:
        for value in ("disabled", "ws-fake", "ws-disorder", "ws-disorder2"):
            with self.subTest(value=value):
                self.assertEqual(config.normalise_youtube_ws_mode(value), value)

    def test_youtube_garbage_is_disorder(self) -> None:
        for value in (None, "", "weird", "WS-DISORDER3", 42, []):
            with self.subTest(value=value):
                self.assertEqual(config.normalise_youtube_ws_mode(value),
                                 "ws-disorder")

    def test_youtube_case_and_spaces(self) -> None:
        self.assertEqual(config.normalise_youtube_ws_mode(" WS-FAKE "),
                         "ws-fake")

    def test_game_modes(self) -> None:
        for value in ("disabled", "all", "tcp", "udp"):
            with self.subTest(value=value):
                self.assertEqual(config.normalise_game_filter_mode(value), value)
        for value in (None, "", "both", 42):
            with self.subTest(value=value):
                self.assertEqual(config.normalise_game_filter_mode(value),
                                 "disabled")

    def test_game_ranges(self) -> None:
        self.assertEqual(config.normalise_game_filter("1024-65535"),
                         "1024-65535")
        self.assertEqual(config.normalise_game_filter("1024-1934,1936-65535"),
                         "1024-1934,1936-65535")
        # Пробелы вырезаются, как в service.bat перед проверкой.
        self.assertEqual(config.normalise_game_filter(" 1024 - 2000 "),
                         "1024-2000")
        self.assertEqual(config.normalise_game_filter("443"), "443")

    def test_game_range_garbage_is_empty(self) -> None:
        for value in (None, "", "abc", "1-2-3", "0-100", "70000", "2000-1000",
                      "1024;2000", "0100", "0100-0200", 443, []):
            with self.subTest(value=value):
                self.assertEqual(config.normalise_game_filter(value), "")


class YoutubeWsFileTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        self.addCleanup(self.tmp.cleanup)

    def file(self) -> Path:
        return self.dir / "utils" / "youtube_ws.enabled"

    def test_missing_file_defaults_to_disorder(self) -> None:
        state = config.youtube_ws_status(self.dir)
        self.assertEqual(state["mode"], "ws-disorder")
        self.assertFalse(state["present"])
        self.assertFalse(self.file().exists())

    def test_round_trip(self) -> None:
        self.assertTrue(config.set_youtube_ws(self.dir, "ws-fake"))
        self.assertEqual(self.file().read_bytes(), b"mode=ws-fake\r\n")
        state = config.youtube_ws_status(self.dir)
        self.assertEqual(state["mode"], "ws-fake")
        self.assertTrue(state["present"])

    def test_set_writes_normalised_mode(self) -> None:
        self.assertTrue(config.set_youtube_ws(self.dir, " WS-DISORDER2 "))
        self.assertEqual(self.file().read_bytes(),
                         b"mode=ws-disorder2\r\n")
        self.assertEqual(config.youtube_ws_status(self.dir)["mode"],
                         "ws-disorder2")

    def test_junk_mode_falls_back_to_disorder(self) -> None:
        self.assertTrue(config.set_youtube_ws(self.dir, "nonsense"))
        self.assertEqual(config.youtube_ws_status(self.dir)["mode"],
                         "ws-disorder")

    def test_status_reads_only_mode_line(self) -> None:
        self.file().parent.mkdir(parents=True)
        self.file().write_bytes(b"# comment\r\nmode=ws-fake\r\n")
        self.assertEqual(config.youtube_ws_status(self.dir)["mode"], "ws-fake")

    def test_missing_zapret_dir(self) -> None:
        self.assertEqual(config.youtube_ws_status("")["mode"], "ws-disorder")
        self.assertFalse(config.set_youtube_ws("", "ws-fake"))


class GameFilterFileTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        self.addCleanup(self.tmp.cleanup)

    def file(self) -> Path:
        return self.dir / "utils" / "game_filter.enabled"

    def write(self, text: bytes) -> None:
        self.file().parent.mkdir(parents=True, exist_ok=True)
        self.file().write_bytes(text)

    def test_missing_file_matches_service_defaults(self) -> None:
        state = config.game_filter_status(self.dir)
        self.assertEqual(state["mode"], "disabled")
        self.assertEqual(state["tcp"], "1024-65535")
        self.assertEqual(state["udp"], "1024-65535")
        self.assertFalse(state["present"])

    def test_round_trip(self) -> None:
        self.assertTrue(config.set_game_filter(
            self.dir, "all", "2000-3000", "4000"))
        self.assertEqual(self.file().read_bytes(),
                         b"mode=all\r\ntcp=2000-3000\r\nudp=4000\r\n")
        state = config.game_filter_status(self.dir)
        self.assertEqual((state["mode"], state["tcp"], state["udp"]),
                         ("all", "2000-3000", "4000"))

    def test_junk_keeps_previous_and_empty_resets(self) -> None:
        self.write(b"mode=tcp\r\ntcp=2000-3000\r\nudp=4000\r\n")
        # Мусор в TCP оставляет прежнюю полосу, а пустой UDP — осознанный
        # сброс к умолчанию 1024-65535 (семантика config.set_game_filter).
        self.assertTrue(config.set_game_filter(self.dir, "udp", "abc", ""))
        state = config.game_filter_status(self.dir)
        self.assertEqual((state["mode"], state["tcp"], state["udp"]),
                         ("udp", "2000-3000", "1024-65535"))

    def test_junk_mode_is_disabled(self) -> None:
        self.assertTrue(config.set_game_filter(self.dir, "both"))
        self.assertEqual(config.game_filter_status(self.dir)["mode"],
                         "disabled")

    def test_status_parses_all_line(self) -> None:
        # Голая строка «all» у service.bat включает оба протокола.
        self.write(b"all\r\ntcp=2000-3000\r\nudp=4000\r\n")
        self.assertEqual(config.game_filter_status(self.dir)["mode"], "all")

    def test_status_ignores_invalid_file_ranges(self) -> None:
        self.write(b"mode=all\r\ntcp=abc\r\nudp=70000\r\n")
        state = config.game_filter_status(self.dir)
        self.assertEqual((state["tcp"], state["udp"]),
                         ("1024-65535", "1024-65535"))

    def test_missing_zapret_dir(self) -> None:
        self.assertEqual(config.game_filter_status(None)["mode"], "disabled")
        self.assertFalse(config.set_game_filter(None, "all"))


class DefaultsTests(unittest.TestCase):
    def test_new_keys(self) -> None:
        self.assertEqual(config.DEFAULTS["youtube_ws_mode"], "ws-disorder")
        self.assertEqual(config.DEFAULTS["game_filter_mode"], "disabled")
        self.assertEqual(config.DEFAULTS["game_filter_tcp"], "")
        self.assertEqual(config.DEFAULTS["game_filter_udp"], "")


if __name__ == "__main__":
    unittest.main()
