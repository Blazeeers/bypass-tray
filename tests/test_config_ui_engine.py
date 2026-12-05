"""Тесты новых ключей конфига: ui_engine, сценарии и профили."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config  # noqa: E402


class NormaliseUiEngineTests(unittest.TestCase):
    def test_known_engines(self) -> None:
        self.assertEqual(config.normalise_ui_engine("tk"), "tk")
        self.assertEqual(config.normalise_ui_engine("web"), "web")
        self.assertEqual(config.normalise_ui_engine(" WEB "), "web")

    def test_junk_falls_back_to_web(self) -> None:
        for value in (None, "", "qt", 42, [], "webb"):
            with self.subTest(value=value):
                self.assertEqual(config.normalise_ui_engine(value), "web")


class DefaultsTests(unittest.TestCase):
    def test_new_keys_exist(self) -> None:
        self.assertEqual(config.DEFAULTS["ui_engine"], "web")
        self.assertEqual(config.DEFAULTS["scenario_id"], "")
        self.assertEqual(config.DEFAULTS["scenario_snapshot"], {})
        self.assertEqual(config.DEFAULTS["profiles"], [])
        self.assertEqual(config.DEFAULTS["profile_routes"], {})


class LoadConfigTests(unittest.TestCase):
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

    def test_ui_engine_is_normalised_without_rewrite(self) -> None:
        before = self.write_raw(self.base(ui_engine="qt"))
        cfg = config.load_config()
        self.assertEqual(cfg["ui_engine"], "web")
        self.assertEqual((self.dir / "config.json").read_text(encoding="utf-8"),
                         before)

    def test_web_is_kept(self) -> None:
        self.write_raw(self.base(ui_engine="web"))
        self.assertEqual(config.load_config()["ui_engine"], "web")

    def test_scenario_keys_are_normalised(self) -> None:
        self.write_raw(self.base(
            scenario_id="  just ",
            scenario_snapshot={"routing_mode": "blocked"},
            profiles=["steam", 5, "steam", "  "],
            profile_routes={"steam": {"direct": ["steampowered.com"]}},
        ))
        cfg = config.load_config()
        self.assertEqual(cfg["scenario_id"], "just")
        self.assertEqual(cfg["scenario_snapshot"], {"routing_mode": "blocked"})
        self.assertEqual(cfg["profiles"], ["steam"])
        self.assertEqual(cfg["profile_routes"],
                         {"steam": {"direct": ["steampowered.com"]}})

    def test_junk_types_are_replaced(self) -> None:
        before = self.write_raw(self.base(
            scenario_snapshot="not-a-dict",
            profiles="steam",
            profile_routes=[1, 2],
        ))
        cfg = config.load_config()
        # Строка в profiles читается как один профиль, остальное — пустое.
        self.assertEqual(cfg["profiles"], ["steam"])
        self.assertEqual(cfg["scenario_snapshot"], {})
        self.assertEqual(cfg["profile_routes"], {})
        self.assertEqual((self.dir / "config.json").read_text(encoding="utf-8"),
                         before)

    def test_defaults_are_not_shared_between_reads(self) -> None:
        self.write_raw(self.base())
        first = config.load_config()
        first["scenario_snapshot"]["x"] = 1
        first["profiles"].append("steam")
        first["profile_routes"]["steam"] = {}
        self.assertEqual(config.DEFAULTS["scenario_snapshot"], {})
        self.assertEqual(config.DEFAULTS["profiles"], [])
        self.assertEqual(config.DEFAULTS["profile_routes"], {})
        second = config.load_config()
        self.assertEqual(second["scenario_snapshot"], {})
        self.assertEqual(second["profiles"], [])
        self.assertEqual(second["profile_routes"], {})


if __name__ == "__main__":
    unittest.main()
