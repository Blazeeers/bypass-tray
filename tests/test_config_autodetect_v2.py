"""Автоопределение папки zapret 2.0 и нормализация новых ключей конфига."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config  # noqa: E402


class ZapretDirTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        self.addCleanup(self.tmp.cleanup)

    def touch(self, relative: str) -> None:
        path = self.dir / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(b"")

    def test_winws2_alone_is_enough(self) -> None:
        self.touch("bin/winws2.exe")
        self.assertTrue(config._is_zapret_dir(self.dir))

    def test_winws_alone_is_enough(self) -> None:
        self.touch("bin/winws.exe")
        self.assertTrue(config._is_zapret_dir(self.dir))

    def test_bat_alone_is_enough(self) -> None:
        self.touch("general.bat")
        self.assertTrue(config._is_zapret_dir(self.dir))

    def test_empty_dir_is_not_zapret(self) -> None:
        self.assertFalse(config._is_zapret_dir(self.dir))

    def test_missing_dir_is_not_zapret(self) -> None:
        self.assertFalse(config._is_zapret_dir(self.dir / "нет-такой"))


class LoadConfigV2Tests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        config.set_config_dir(self.dir)
        self.addCleanup(self.tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)

    def write_raw(self, data: dict) -> str:
        text = json.dumps(data, ensure_ascii=False)
        (self.dir / "config.json").write_text(text, encoding="utf-8")
        return text

    def base(self, **extra) -> dict:
        data = {"zapret_dir": "C:/Zapret", "tgws_exe": "C:/tgws.exe",
                "xray_routes": {}}
        data.update(extra)
        return data

    def test_junk_is_normalised_without_rewrite(self) -> None:
        before = self.write_raw(self.base(
            youtube_ws_mode="nonsense",
            game_filter_mode="both",
            game_filter_tcp="2000-1000",
            game_filter_udp="1,2;3",
        ))
        cfg = config.load_config()
        self.assertEqual(cfg["youtube_ws_mode"], "ws-disorder")
        self.assertEqual(cfg["game_filter_mode"], "disabled")
        self.assertEqual(cfg["game_filter_tcp"], "")
        self.assertEqual(cfg["game_filter_udp"], "")
        self.assertEqual(
            (self.dir / "config.json").read_text(encoding="utf-8"), before)

    def test_valid_values_survive_untouched(self) -> None:
        before = self.write_raw(self.base(
            youtube_ws_mode="ws-fake",
            game_filter_mode="all",
            game_filter_tcp="1024-65535",
            game_filter_udp="5000-6000",
        ))
        cfg = config.load_config()
        self.assertEqual(cfg["youtube_ws_mode"], "ws-fake")
        self.assertEqual(cfg["game_filter_mode"], "all")
        self.assertEqual(cfg["game_filter_tcp"], "1024-65535")
        self.assertEqual(cfg["game_filter_udp"], "5000-6000")
        self.assertEqual(
            (self.dir / "config.json").read_text(encoding="utf-8"), before)

    def test_missing_keys_get_defaults_without_rewrite(self) -> None:
        before = self.write_raw(self.base())
        cfg = config.load_config()
        self.assertEqual(cfg["youtube_ws_mode"], "ws-disorder")
        self.assertEqual(cfg["game_filter_mode"], "disabled")
        self.assertEqual(cfg["game_filter_tcp"], "")
        self.assertEqual(cfg["game_filter_udp"], "")
        self.assertEqual(
            (self.dir / "config.json").read_text(encoding="utf-8"), before)


if __name__ == "__main__":
    unittest.main()
