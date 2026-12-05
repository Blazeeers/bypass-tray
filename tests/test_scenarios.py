"""Тесты сценариев для новичков: чистые функции, без Tk и файлов."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config, presets  # noqa: E402

SCENARIO_IDS = {"just", "games", "streams", "max"}

#: Ожидаемые ключевые значения — записаны руками, чтобы тест не подтверждал
#: сам себя.
EXPECTED = {
    "just": {"routing_mode": "blocked", "youtube_via_vpn": False,
             "blocked_list_enabled": True, "youtube_ws_mode": "ws-disorder",
             "game_filter_mode": "disabled", "tun_enabled": False},
    "games": {"routing_mode": "blocked", "game_filter_mode": "all",
              "game_filter_tcp": "1024-65535",
              "game_filter_udp": "1024-65535", "tun_enabled": False},
    "streams": {"routing_mode": "blocked", "youtube_ws_mode": "ws-disorder",
                "game_filter_mode": "disabled", "tun_enabled": False},
    "max": {"routing_mode": "all", "youtube_via_vpn": True,
            "blocked_list_enabled": True, "tun_enabled": True},
}

TOUCHED_NEVER = ("xray_routes", "xray_links", "game_exe", "health_items",
                 "theme_mode", "autoconnect", "tun_bypass_subnets")


def user_cfg(**extra) -> dict:
    cfg = dict(config.DEFAULTS)
    cfg.update({
        "zapret_dir": "C:/Zapret",
        "xray_routes": {"x.com": "proxy", "steam.com": "direct"},
        "xray_links": ["vless://user@host:443#server"],
        "game_exe": "C:/games/WARNO.exe",
        "health_items": [{"id": "mine", "title": "Моя", "kind": "tcp",
                          "target": "1.1.1.1:443", "check": True}],
        "theme_mode": "dark",
        "autoconnect": True,
        "tun_bypass_subnets": ["10.0.0.0/8"],
    })
    cfg.update(extra)
    return cfg


class ScenarioShapeTests(unittest.TestCase):
    def test_ids_and_levels(self) -> None:
        ids = [item["id"] for item in presets.SCENARIOS]
        self.assertEqual(len(ids), len(set(ids)))
        self.assertEqual(set(ids), SCENARIO_IDS)
        for item in presets.SCENARIOS:
            with self.subTest(scenario=item["id"]):
                self.assertIn(item["level"], ("beginner", "advanced"))
                self.assertTrue(item["title"])
                self.assertTrue(item["hint"])

    def test_values_use_only_defaults(self) -> None:
        known = set(config.DEFAULTS)
        for item in presets.SCENARIOS:
            with self.subTest(scenario=item["id"]):
                self.assertEqual(set(item["values"]) - known, set())

    def test_files_and_restart(self) -> None:
        for item in presets.SCENARIOS:
            with self.subTest(scenario=item["id"]):
                self.assertEqual(set(item["files"]) - {"youtube_ws", "game_filter"},
                                 set())
                self.assertIn(item["files"].get("youtube_ws"),
                              config.YOUTUBE_WS_MODES)
                self.assertIn(item["files"].get("game_filter"),
                              config.GAME_FILTER_MODES)
                self.assertIsInstance(item["restart"], tuple)
                self.assertEqual(
                    set(item["restart"]) - {"zapret", "xray", "tun"}, set())
                self.assertIsInstance(item["warn"], list)

    def test_get_scenario(self) -> None:
        self.assertEqual(presets.get_scenario("max")["id"], "max")
        self.assertIsNone(presets.get_scenario("нет"))
        self.assertIsNone(presets.get_scenario(None))


class ApplyScenarioTests(unittest.TestCase):
    def test_each_applies_values(self) -> None:
        for scenario_id, expected in EXPECTED.items():
            with self.subTest(scenario=scenario_id):
                result = presets.apply_scenario(user_cfg(), scenario_id)
                merged = result["cfg"]
                for key, value in expected.items():
                    self.assertEqual(merged[key], value)

    def test_sets_scenario_id_and_snapshot(self) -> None:
        result = presets.apply_scenario(user_cfg(), "just")
        scenario = presets.get_scenario("just")
        self.assertEqual(result["cfg"]["scenario_id"], "just")
        self.assertEqual(result["cfg"]["scenario_snapshot"],
                         dict(scenario["values"]))

    def test_returns_files_and_restart(self) -> None:
        result = presets.apply_scenario(user_cfg(), "games")
        self.assertEqual(result["files"]["game_filter"], "all")
        self.assertEqual(result["restart"], ("zapret",))
        self.assertEqual(
            presets.apply_scenario(user_cfg(), "max")["restart"],
            ("tun", "zapret"))

    def test_does_not_mutate_input(self) -> None:
        source = user_cfg()
        before = {key: source[key] for key in source}
        presets.apply_scenario(source, "max")
        self.assertEqual(source, before)

    def test_never_touches_user_keys(self) -> None:
        source = user_cfg()
        for scenario_id in SCENARIO_IDS:
            with self.subTest(scenario=scenario_id):
                merged = presets.apply_scenario(source, scenario_id)["cfg"]
                for key in TOUCHED_NEVER:
                    self.assertEqual(merged[key], source[key])

    def test_changed_lists_only_differences(self) -> None:
        result = presets.apply_scenario(user_cfg(routing_mode="all"), "just")
        self.assertIn("routing_mode", result["changed"])
        again = presets.apply_scenario(user_cfg(), "just")
        self.assertEqual(again["changed"], [])

    def test_unknown_id_returns_same_object(self) -> None:
        source = user_cfg()
        result = presets.apply_scenario(source, "no-such")
        self.assertIs(result["cfg"], source)
        self.assertEqual(result["changed"], [])
        self.assertTrue(result["warnings"])

    def test_empty_zapret_dir_warns(self) -> None:
        result = presets.apply_scenario(user_cfg(zapret_dir=""), "just")
        self.assertIn(presets.ZAPRET_MISSING_WARNING, result["warnings"])
        ok = presets.apply_scenario(user_cfg(), "just")
        self.assertNotIn(presets.ZAPRET_MISSING_WARNING, ok["warnings"])

    def test_scenario_warnings_included(self) -> None:
        games = presets.apply_scenario(user_cfg(), "games")
        self.assertTrue(any("античит" in text.lower()
                            for text in games["warnings"]))
        streams = presets.apply_scenario(user_cfg(), "streams")
        self.assertTrue(any("OBS" in text for text in streams["warnings"]))


class ScenarioStateTests(unittest.TestCase):
    def test_fresh_apply_has_no_manual_changes(self) -> None:
        merged = presets.apply_scenario(user_cfg(), "games")["cfg"]
        state = presets.scenario_state(merged)
        self.assertEqual(state["id"], "games")
        self.assertEqual(state["manual"], [])

    def test_manual_detects_changed_keys(self) -> None:
        merged = presets.apply_scenario(user_cfg(), "games")["cfg"]
        merged["game_filter_mode"] = "disabled"
        merged["tun_enabled"] = True
        state = presets.scenario_state(merged)
        self.assertEqual(state["manual"],
                         ["game_filter_mode", "tun_enabled"])

    def test_no_snapshot(self) -> None:
        self.assertEqual(presets.scenario_state({}),
                         {"id": "", "manual": []})
        self.assertEqual(presets.scenario_state(None),
                         {"id": "", "manual": []})


if __name__ == "__main__":
    unittest.main()
