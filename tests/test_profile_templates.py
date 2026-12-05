"""Тесты шаблонов профилей: каталог, описания и пригодность к валидации."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import custom_profiles, profile_templates  # noqa: E402

EXPECTED_IDS = {
    "cs2", "dota2", "valorant", "roblox", "warframe", "minecraft",
    "steam-downloads", "twitch-stream", "obs-stream", "discord-voice",
}


class TemplateCatalogueTests(unittest.TestCase):
    def test_ten_unique_templates(self) -> None:
        ids = [item["id"] for item in profile_templates.TEMPLATES]
        self.assertEqual(len(ids), 10)
        self.assertEqual(len(set(ids)), 10)
        self.assertEqual(set(ids), EXPECTED_IDS)

    def test_every_template_passes_validation(self) -> None:
        for item in profile_templates.TEMPLATES:
            with self.subTest(template=item["id"]):
                clean, errors = custom_profiles.validate(item)
                self.assertEqual(errors, [], errors)
                self.assertTrue(clean["title"])
                self.assertIn(clean["path"], custom_profiles.PATHS)

    def test_descriptions_are_one_line(self) -> None:
        for item in profile_templates.TEMPLATES:
            with self.subTest(template=item["id"]):
                text = str(item.get("description") or "")
                self.assertTrue(text.strip())
                self.assertNotIn("\n", text)
                self.assertNotIn("\r", text)

    def test_tun_templates(self) -> None:
        by_id = {item["id"]: item for item in profile_templates.TEMPLATES}
        self.assertIs(by_id["valorant"]["tun"], True)
        self.assertIs(by_id["obs-stream"]["tun"], True)
        self.assertIs(by_id["discord-voice"]["tun"], False)

    def test_create_from_template_data(self) -> None:
        template = profile_templates.get("minecraft")
        self.assertIsNotNone(template)
        data = {
            "title": template["title"],
            "note": template["description"],
            "path": template["path"],
            "domains": template["domains"],
            "ports": template["ports"],
            "game_filter": template["game_filter"],
            "tun": template["tun"],
        }
        made = custom_profiles.create({}, data)
        self.assertTrue(made["ok"], made)
        self.assertIn("minecraft.net", made["profile"]["domains"])


if __name__ == "__main__":
    unittest.main()
