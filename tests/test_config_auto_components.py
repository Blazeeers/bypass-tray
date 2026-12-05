"""Автообновление компонентов: умолчание, нормализация и чтение конфига."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config  # noqa: E402


class DefaultsTests(unittest.TestCase):
    def test_auto_components_on_by_default(self) -> None:
        self.assertIs(config.DEFAULTS["auto_update_components"], True)


class NormaliseTests(unittest.TestCase):
    def test_truthy_values(self) -> None:
        for value in (True, 1, 2, 0.5, "1", "true", " TRUE ", "True"):
            with self.subTest(value=value):
                self.assertIs(
                    config.normalise_auto_update_components(value), True)

    def test_falsy_and_junk_values(self) -> None:
        for value in (False, 0, 0.0, "", "0", "false", "no", "да",
                      None, [], {}, "maybe"):
            with self.subTest(value=value):
                self.assertIs(
                    config.normalise_auto_update_components(value), False)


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

    def test_missing_key_defaults_true_without_rewrite(self) -> None:
        before = self.write_raw(self.base())
        cfg = config.load_config()
        self.assertIs(cfg["auto_update_components"], True)
        self.assertEqual((self.dir / "config.json").read_text(encoding="utf-8"),
                         before)

    def test_string_true_is_normalised_without_rewrite(self) -> None:
        before = self.write_raw(self.base(auto_update_components="true"))
        self.assertIs(config.load_config()["auto_update_components"], True)
        self.assertEqual((self.dir / "config.json").read_text(encoding="utf-8"),
                         before)

    def test_number_one_is_normalised_without_rewrite(self) -> None:
        before = self.write_raw(self.base(auto_update_components=1))
        self.assertIs(config.load_config()["auto_update_components"], True)
        self.assertEqual((self.dir / "config.json").read_text(encoding="utf-8"),
                         before)

    def test_junk_disables_without_rewrite(self) -> None:
        before = self.write_raw(self.base(auto_update_components="maybe"))
        self.assertIs(config.load_config()["auto_update_components"], False)
        self.assertEqual((self.dir / "config.json").read_text(encoding="utf-8"),
                         before)


if __name__ == "__main__":
    unittest.main()
