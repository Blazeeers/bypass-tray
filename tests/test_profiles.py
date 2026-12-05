"""Тесты профилей игр и стримов: каталог, маршруты, выключение, статус."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config, profiles, routes  # noqa: E402

REQUIRED_KEYS = {"id", "title", "platform", "kind", "level", "path",
                 "domains_direct", "domains_proxy", "ports", "game_filter",
                 "youtube_ws", "droute", "tun", "verify", "notes",
                 "why", "explain", "needs", "limits",
                 "category", "vpn", "anticheat", "rf_status", "vpn_note"}

EXPECTED_IDS = {"steam", "discord", "youtube", "twitch", "roblox", "epic",
                "gog", "battlenet", "ea", "ubisoft", "minecraft", "vkplay",
                "riot", "obs", "valorant", "lost-ark", "new-world", "apex",
                "cod", "diablo4"}

#: Допустимые значения поля ``vpn``.
VPN_LEVELS = {"no", "always", "session", "account"}

#: Группы профилей в интерфейсе (чипы фильтра).
CATEGORIES = {"games", "launchers", "streams", "services"}

#: Игры, добавленные вместе с переработкой каталога.
NEW_GAME_IDS = {"valorant", "lost-ark", "new-world", "apex", "cod", "diablo4"}


def steam_defaults() -> list[str]:
    return [routes.normalize_user_domain(raw)
            for raw in config.DEFAULTS["xray_direct_domains"]]


class CatalogueTests(unittest.TestCase):
    def test_ids(self) -> None:
        ids = [item["id"] for item in profiles.PROFILES]
        self.assertEqual(len(ids), len(set(ids)))
        self.assertEqual(len(ids), 20)
        self.assertEqual(set(ids), EXPECTED_IDS)

    def test_shape(self) -> None:
        for item in profiles.PROFILES:
            with self.subTest(profile=item["id"]):
                self.assertEqual(set(item), REQUIRED_KEYS)
                self.assertIn(item["kind"], profiles.PROFILE_KINDS)
                self.assertIn(item["path"], profiles.PROFILE_PATHS)
                self.assertIn(item["level"], profiles.PROFILE_LEVELS)
                self.assertIn(item["category"], CATEGORIES)
                self.assertIn(item["vpn"], VPN_LEVELS)
                self.assertTrue(item["anticheat"] is None
                                or isinstance(item["anticheat"], str))
                self.assertIsInstance(item["rf_status"], str)
                self.assertIsInstance(item["vpn_note"], str)
                self.assertIsInstance(item["domains_direct"], list)
                self.assertIsInstance(item["domains_proxy"], list)
                self.assertIsInstance(item["ports"], dict)
                self.assertIsInstance(item["verify"], list)
                self.assertIn(item["tun"].get("required"), (True, False))
                self.assertIsInstance(item["tun"].get("reason"), str)
                self.assertIsInstance(item["droute"], bool)
                self.assertIn(item["game_filter"],
                              (None, "tcp", "udp", "all"))
                self.assertTrue(
                    item["youtube_ws"] is None
                    or item["youtube_ws"] in config.YOUTUBE_WS_MODES)

    def test_domains_are_valid(self) -> None:
        for item in profiles.PROFILES:
            for domain in item["domains_direct"] + item["domains_proxy"]:
                with self.subTest(profile=item["id"], domain=domain):
                    ok, reason = routes.is_valid_domain(domain)
                    self.assertTrue(ok, reason)

    def test_twenty_profiles(self) -> None:
        self.assertEqual(len(profiles.PROFILES), 20)
        self.assertEqual(len(profiles._PROFILE_BY_ID), 20)

    def test_roblox_is_direct_without_game_filter(self) -> None:
        # Roblox снова доступен напрямую: ни игрового фильтра, ни прокси.
        roblox = profiles.get("roblox")
        self.assertEqual(roblox["path"], "direct")
        self.assertEqual(roblox["vpn"], "no")
        self.assertIsNone(roblox["game_filter"])
        self.assertEqual(roblox["domains_proxy"], [])
        self.assertFalse(roblox["tun"]["required"])

    def test_new_games_are_valid(self) -> None:
        for profile_id in NEW_GAME_IDS:
            with self.subTest(profile=profile_id):
                item = profiles.get(profile_id)
                self.assertIsNotNone(item)
                self.assertEqual(item["kind"], "game")
                self.assertEqual(item["category"], "games")
                self.assertIn(item["vpn"], VPN_LEVELS)
                self.assertTrue(item["verify"])
                self.assertTrue(item["rf_status"].strip())
                for domain in item["domains_direct"] + item["domains_proxy"]:
                    ok, reason = routes.is_valid_domain(domain)
                    self.assertTrue(ok, reason)

    def test_vpn_levels_are_known(self) -> None:
        for item in profiles.PROFILES:
            with self.subTest(profile=item["id"]):
                self.assertIn(item["vpn"], VPN_LEVELS)

    def test_anticheat_facts(self) -> None:
        self.assertEqual(profiles.get("lost-ark")["anticheat"], "EAC")
        self.assertEqual(profiles.get("new-world")["anticheat"], "EAC")
        self.assertEqual(profiles.get("diablo4")["anticheat"], "Warden")
        self.assertEqual(profiles.get("roblox")["anticheat"], "Hyperion")
        # Официального геоблока Riot нет: постоянный VPN не нужен, как у
        # Valorant — только на время сессии.
        self.assertEqual(profiles.get("riot")["vpn"], "session")

    def test_steam_uses_default_direct_domains(self) -> None:
        steam = profiles.get("steam")
        self.assertTrue(set(steam_defaults()) <= set(steam["domains_direct"]))
        self.assertFalse(steam["tun"]["required"])

    def test_obs_and_riot_require_tun(self) -> None:
        for profile_id in ("obs", "riot"):
            with self.subTest(profile=profile_id):
                self.assertTrue(profiles.get(profile_id)["tun"]["required"])
        self.assertIn("TUN выключает", profiles.get("obs")["notes"])

    def test_get(self) -> None:
        self.assertEqual(profiles.get("discord")["id"], "discord")
        self.assertIsNone(profiles.get("нет"))


class ApplyProfileTests(unittest.TestCase):
    def base(self, **extra) -> dict:
        cfg = {"xray_routes": {}, "profiles": [], "profile_routes": {},
               "tun_enabled": False}
        cfg.update(extra)
        return cfg

    def test_steam_adds_only_missing_without_duplicates(self) -> None:
        cfg = self.base(xray_routes={"steampowered.com": "direct"})
        result = profiles.apply_profile(cfg, "steam")
        self.assertNotIn("steampowered.com",
                         [row["domain"] for row in result["routes_add"]])
        names = list(result["cfg"]["xray_routes"])
        self.assertEqual(len(names), len(set(names)))
        self.assertEqual(set(steam_defaults()),
                         set(result["cfg"]["xray_routes"]))

    def test_apply_is_idempotent(self) -> None:
        first = profiles.apply_profile(self.base(), "discord")
        second = profiles.apply_profile(first["cfg"], "discord")
        self.assertEqual(second["routes_add"], [])
        self.assertEqual(second["routes_remove"], [])
        self.assertEqual(first["cfg"]["xray_routes"],
                         second["cfg"]["xray_routes"])

    def test_apply_does_not_mutate_input(self) -> None:
        cfg = self.base(xray_routes={"x.com": "proxy"})
        profiles.apply_profile(cfg, "steam")
        self.assertEqual(cfg["xray_routes"], {"x.com": "proxy"})
        self.assertEqual(cfg["profiles"], [])

    def test_user_route_is_not_overridden(self) -> None:
        # Discord идёт под zapret и маршрутов не пишет: берём Twitch.
        cfg = self.base(xray_routes={"twitch.tv": "direct"})
        result = profiles.apply_profile(cfg, "twitch")
        self.assertEqual(result["cfg"]["xray_routes"]["twitch.tv"], "direct")
        self.assertEqual(result["cfg"]["xray_routes"]["ttvnw.net"], "proxy")
        self.assertTrue(result["warnings"])

    def test_files_and_restart(self) -> None:
        # YouTube идёт через VPN: домены пишет профиль, перезапускается Xray,
        # собственных файлов zapret у профиля больше нет.
        youtube = profiles.apply_profile(self.base(), "youtube")
        self.assertEqual(youtube["files"], {})
        self.assertEqual(youtube["restart"], ("xray",))
        roblox = profiles.apply_profile(self.base(), "roblox")
        self.assertEqual(roblox["files"], {})
        self.assertEqual(roblox["restart"], ())
        obs = profiles.apply_profile(self.base(), "obs")
        self.assertEqual(obs["restart"], ("tun",))
        self.assertIn("TUN выключает zapret", obs["warnings"])

    def test_youtube_sets_via_vpn(self) -> None:
        result = profiles.apply_profile(self.base(), "youtube")
        self.assertIs(result["cfg"]["youtube_via_vpn"], True)
        self.assertIn("youtube", result["cfg"]["profiles"])

    def test_unknown_profile(self) -> None:
        cfg = self.base()
        result = profiles.apply_profile(cfg, "нет")
        self.assertIs(result["cfg"], cfg)
        self.assertTrue(result["warnings"])


class RemoveProfileTests(unittest.TestCase):
    def test_removes_only_own_routes(self) -> None:
        cfg = {"xray_routes": {"custom.com": "proxy"}, "profiles": [],
               "profile_routes": {}}
        # Маршруты теперь пишет Steam, а не Discord.
        applied = profiles.apply_profile(cfg, "steam")
        removed = profiles.remove_profile(applied["cfg"], "steam")
        self.assertEqual(removed["cfg"]["xray_routes"], {"custom.com": "proxy"})
        self.assertEqual(removed["cfg"]["profiles"], [])
        self.assertEqual(removed["cfg"]["profile_routes"], {})
        self.assertTrue(removed["routes_remove"])

    def test_keeps_user_route_with_same_direction(self) -> None:
        cfg = {"xray_routes": {"steampowered.com": "direct"}, "profiles": [],
               "profile_routes": {}}
        applied = profiles.apply_profile(cfg, "steam")
        removed = profiles.remove_profile(applied["cfg"], "steam")
        self.assertIn("steampowered.com", removed["cfg"]["xray_routes"])
        self.assertEqual(set(removed["cfg"]["xray_routes"]),
                         {"steampowered.com"})

    def test_keeps_route_changed_by_user(self) -> None:
        applied = profiles.apply_profile(
            {"xray_routes": {}, "profiles": [], "profile_routes": {}}, "steam")
        # Пользователь переставил домен на proxy после включения профиля.
        cfg = dict(applied["cfg"])
        cfg["xray_routes"] = dict(cfg["xray_routes"])
        first = next(iter(cfg["xray_routes"]))
        cfg["xray_routes"][first] = "proxy"
        removed = profiles.remove_profile(cfg, "steam")
        self.assertEqual(removed["cfg"]["xray_routes"][first], "proxy")
        self.assertTrue(removed["warnings"])

    def test_youtube_disable_clears_via_vpn(self) -> None:
        # Симметрично включению: выключение YouTube снимает youtube_via_vpn.
        cfg = {"xray_routes": {}, "profiles": [], "profile_routes": {},
               "youtube_via_vpn": True}
        applied = profiles.apply_profile(cfg, "youtube")
        self.assertIs(applied["cfg"]["youtube_via_vpn"], True)
        removed = profiles.remove_profile(applied["cfg"], "youtube")
        self.assertIs(removed["cfg"]["youtube_via_vpn"], False)
        self.assertEqual(removed["cfg"]["profiles"], [])
        self.assertEqual(removed["restart"], ("xray",))


class StatusTests(unittest.TestCase):
    def test_badge_without_tun_needed(self) -> None:
        status = profiles.profile_status({}, "steam")
        self.assertFalse(status["needs_tun"])
        self.assertEqual(status["badge"], "работает без TUN")

    def test_badge_tun_required_off_and_on(self) -> None:
        off = profiles.profile_status({}, "riot")
        self.assertTrue(off["needs_tun"])
        self.assertFalse(off["works"])
        self.assertEqual(off["badge"], "нужен TUN")
        on = profiles.profile_status({"tun_enabled": True, "profiles": ["riot"]},
                                     "riot")
        self.assertTrue(on["works"])
        self.assertEqual(on["badge"], "работает через TUN")

    def test_enabled_and_list(self) -> None:
        cfg = {"profiles": ["steam", "discord", "unknown", "steam"]}
        self.assertEqual(profiles.enabled(cfg), ["steam", "discord"])
        listed = profiles.list_profiles(cfg)
        self.assertEqual(len(listed), len(profiles.PROFILES))
        steam = next(item for item in listed if item["id"] == "steam")
        self.assertTrue(steam["enabled"])
        self.assertEqual(steam["status"]["badge"], "работает без TUN")
        self.assertEqual(profiles.enabled({}), [])

    def test_vkplay_is_direct_without_tun(self) -> None:
        # VK Play — российский сервис: трафик напрямую, TUN, zapret и прокси
        # ему не нужны.
        profile = profiles.get("vkplay")
        self.assertEqual(profile["path"], "direct")
        self.assertEqual(profile["domains_proxy"], [])
        self.assertIsNone(profile["game_filter"])
        self.assertEqual(profile["needs"], [])
        self.assertFalse(profile["droute"])
        self.assertFalse(profile["tun"]["required"])
        status = profiles.profile_status({"profiles": ["vkplay"]}, "vkplay")
        self.assertEqual(status["path"], "direct")
        self.assertFalse(status["needs_tun"])
        self.assertTrue(status["works"])
        self.assertEqual(status["badge"], "работает без TUN")

    def test_unknown_status(self) -> None:
        status = profiles.profile_status({}, "нет")
        self.assertFalse(status["enabled"])
        self.assertEqual(status["badge"], "")


if __name__ == "__main__":
    unittest.main()
