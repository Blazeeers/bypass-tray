"""Тесты пользовательских профилей: валидация, хранение, маршруты."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config, custom_profiles  # noqa: E402


def base_cfg() -> dict:
    return dict(config.DEFAULTS)


def profile_data(**overrides) -> dict:
    data = {
        "title": "Мой профиль",
        "note": "заметка",
        "path": "direct",
        "domains": ["example.com"],
        "ports": {"tcp": ["443"]},
        "game_filter": None,
        "youtube_ws": None,
        "droute": False,
        "tun": False,
    }
    data.update(overrides)
    return data


class ValidateTests(unittest.TestCase):
    def test_domains_normalised_and_wildcard_kept(self) -> None:
        clean, errors = custom_profiles.validate(profile_data(
            domains=["Example.COM", "*.Foo.org", "site.com:8443"]))
        self.assertEqual(errors, [])
        self.assertEqual(clean["domains"],
                         ["example.com", "*.foo.org", "site.com:8443"])
        # Регистр и повторы убираются.
        clean, errors = custom_profiles.validate(
            profile_data(domains=["a.com", "A.COM", "a.com"]))
        self.assertEqual(errors, [])
        self.assertEqual(clean["domains"], ["a.com"])

    def test_bad_domain_explained(self) -> None:
        clean, errors = custom_profiles.validate(
            profile_data(domains=["bad_domain", "ok.com"]))
        self.assertEqual(clean["domains"], ["ok.com"])
        self.assertTrue(any("bad_domain" in text for text in errors), errors)
        self.assertTrue(any("не похож на домен" in text for text in errors),
                        errors)

    def test_domain_port_must_be_number_in_range(self) -> None:
        _clean, errors = custom_profiles.validate(
            profile_data(domains=["site.com:0", "site.com:70000",
                                  "site.com:abc"]))
        self.assertEqual(len(errors), 3, errors)

    def test_too_many_domains(self) -> None:
        domains = [f"d{index}.com" for index in range(201)]
        _clean, errors = custom_profiles.validate(
            profile_data(domains=domains))
        self.assertEqual(len(errors), 1)
        self.assertIn("не больше 200", errors[0])

    def test_ports_ranges(self) -> None:
        for bad in ("0-10", "70000", "100-50", "abc"):
            with self.subTest(bad=bad):
                _clean, errors = custom_profiles.validate(
                    profile_data(ports={"udp": [bad]}))
                self.assertTrue(errors, bad)
                self.assertIn("диапазон", errors[0])
        clean, errors = custom_profiles.validate(profile_data(
            ports={"tcp": ["80", "443"], "udp": ["27015-27050"]}))
        self.assertEqual(errors, [])
        self.assertEqual(clean["ports"]["udp"], ["27015-27050"])

    def test_title_rules(self) -> None:
        _clean, errors = custom_profiles.validate(profile_data(title=""))
        self.assertTrue(errors)
        _clean, errors = custom_profiles.validate(profile_data(title="a" * 61))
        self.assertTrue(errors)
        _clean, errors = custom_profiles.validate(
            profile_data(title="две\nстроки"))
        self.assertTrue(errors)
        clean, errors = custom_profiles.validate(profile_data(title="a" * 60))
        self.assertEqual(errors, [])

    def test_path_and_filters(self) -> None:
        _clean, errors = custom_profiles.validate(profile_data(path="proxy"))
        self.assertTrue(any("direct, zapret или vpn" in text
                            for text in errors), errors)
        _clean, errors = custom_profiles.validate(
            profile_data(game_filter="both"))
        self.assertTrue(any("игровой фильтр" in text for text in errors), errors)
        _clean, errors = custom_profiles.validate(
            profile_data(youtube_ws="no-such-mode"))
        self.assertTrue(any("YouTube WS" in text for text in errors), errors)


class StorageTests(unittest.TestCase):
    def test_create_update_delete(self) -> None:
        cfg = base_cfg()
        made = custom_profiles.create(cfg, profile_data())
        self.assertTrue(made["ok"], made)
        profile = made["profile"]
        self.assertRegex(profile["id"], r"^custom-[0-9a-f]{8}$")
        self.assertEqual(len(made["cfg"]["custom_profiles"]), 1)

        updated = custom_profiles.update(
            made["cfg"], profile["id"], {"title": "Новое имя"})
        self.assertTrue(updated["ok"], updated)
        self.assertEqual(updated["profile"]["title"], "Новое имя")
        self.assertEqual(updated["profile"]["id"], profile["id"])

        deleted = custom_profiles.delete(updated["cfg"], profile["id"])
        self.assertTrue(deleted["ok"], deleted)
        self.assertEqual(deleted["cfg"]["custom_profiles"], [])

    def test_update_rejects_unknown(self) -> None:
        result = custom_profiles.update(base_cfg(), "custom-00000000",
                                        {"title": "x"})
        self.assertFalse(result["ok"])
        self.assertIn("неизвестный профиль", result["error"])

    def test_fifty_profile_limit(self) -> None:
        cfg = base_cfg()
        for index in range(custom_profiles.MAX_PROFILES):
            made = custom_profiles.create(
                cfg, profile_data(title=f"Профиль {index}"))
            self.assertTrue(made["ok"], made)
            cfg = made["cfg"]
        extra = custom_profiles.create(cfg, profile_data(title="Лишний"))
        self.assertFalse(extra["ok"])
        self.assertIn("предел", extra["error"])

    def test_broken_records_do_not_break_list(self) -> None:
        good = profile_data(title="Рабочий")
        good.update({"id": "custom-12345678", "created_at": 1.0})
        broken_id = profile_data(title="Битый id")
        broken_id.update({"id": "not-an-id", "created_at": 2.0})
        cfg = base_cfg()
        cfg["custom_profiles"] = [
            good,
            "строка вместо профиля",
            {"title": "без пути"},
            {"title": "плохой домен", "path": "direct",
             "domains": ["bad_domain"]},
            broken_id,
        ]
        stored, warnings = custom_profiles.load(cfg)
        self.assertEqual(len(stored), 2)
        self.assertTrue(warnings)
        self.assertEqual(stored[0]["id"], "custom-12345678")
        self.assertRegex(stored[1]["id"], r"^custom-[0-9a-f]{8}$")

        listing = custom_profiles.list_all(cfg)
        builtin = [item for item in listing if item["source"] == "builtin"]
        custom = [item for item in listing if item["source"] == "custom"]
        self.assertEqual(len(builtin), 20)
        self.assertEqual(len(custom), 2)

    def test_list_all_custom_enabled_flag(self) -> None:
        cfg = base_cfg()
        made = custom_profiles.create(cfg, profile_data())
        cfg = made["cfg"]
        profile_id = made["profile"]["id"]
        cfg["profiles"] = [profile_id]
        custom = [item for item in custom_profiles.list_all(cfg)
                  if item["source"] == "custom"]
        self.assertEqual(len(custom), 1)
        self.assertTrue(custom[0]["enabled"])
        self.assertEqual(custom[0]["domains_direct"], ["example.com"])


class ApplyTests(unittest.TestCase):
    def _create(self, cfg, **overrides) -> tuple[dict, dict]:
        made = custom_profiles.create(cfg, profile_data(**overrides))
        self.assertTrue(made["ok"], made)
        return made["cfg"], made["profile"]

    def test_direct_routes_are_direct(self) -> None:
        cfg, profile = self._create(
            base_cfg(), path="direct",
            domains=["example.com", "*.foo.org"])
        plan = custom_profiles.apply(cfg, profile["id"])
        self.assertEqual(plan["cfg"]["xray_routes"]["example.com"], "direct")
        self.assertEqual(plan["cfg"]["xray_routes"]["foo.org"], "direct")
        self.assertEqual(plan["restart"], ())
        self.assertIn(profile["id"], plan["cfg"]["profiles"])

    def test_vpn_routes_are_proxy(self) -> None:
        cfg, profile = self._create(
            base_cfg(), path="vpn", domains=["riotgames.com"])
        plan = custom_profiles.apply(cfg, profile["id"])
        self.assertEqual(plan["cfg"]["xray_routes"]["riotgames.com"], "proxy")
        self.assertEqual(plan["restart"], ("xray",))

    def test_zapret_adds_no_routes(self) -> None:
        cfg, profile = self._create(
            base_cfg(), path="zapret", domains=["discord.com"],
            game_filter="udp", ports={"udp": ["50000-65535"]})
        plan = custom_profiles.apply(cfg, profile["id"])
        self.assertNotIn("discord.com", plan["cfg"].get("xray_routes") or {})
        self.assertEqual(plan["files"], {"game_filter": "udp"})
        self.assertEqual(plan["restart"], ("zapret",))

    def test_tun_adds_restart_and_warning(self) -> None:
        cfg, profile = self._create(
            base_cfg(), path="vpn", tun=True, domains=["valorant.com"])
        plan = custom_profiles.apply(cfg, profile["id"])
        self.assertEqual(plan["restart"], ("xray", "tun"))
        self.assertTrue(any("TUN" in text for text in plan["warnings"]))

    def test_remove_keeps_user_routes(self) -> None:
        cfg = base_cfg()
        cfg["xray_routes"] = {"keep.com": "direct"}
        cfg, profile = self._create(cfg, path="direct",
                                    domains=["example.com"])
        applied = custom_profiles.apply(cfg, profile["id"])
        self.assertIn("example.com", applied["cfg"]["xray_routes"])
        removed = custom_profiles.remove(applied["cfg"], profile["id"])
        self.assertNotIn("example.com", removed["cfg"]["xray_routes"])
        self.assertEqual(removed["cfg"]["xray_routes"]["keep.com"], "direct")
        self.assertNotIn(profile["id"], removed["cfg"]["profiles"])

    def test_apply_conflict_does_not_override(self) -> None:
        cfg = base_cfg()
        cfg["xray_routes"] = {"example.com": "proxy"}
        cfg, profile = self._create(cfg, path="direct",
                                    domains=["example.com"])
        plan = custom_profiles.apply(cfg, profile["id"])
        self.assertEqual(plan["cfg"]["xray_routes"]["example.com"], "proxy")
        self.assertTrue(any("не перебивает" in text
                            for text in plan["warnings"]))

    def test_unknown_profile_returns_same_cfg(self) -> None:
        cfg = base_cfg()
        plan = custom_profiles.apply(cfg, "custom-deadbeef")
        self.assertIs(plan["cfg"], cfg)
        self.assertEqual(plan["routes_add"], [])


if __name__ == "__main__":
    unittest.main()
