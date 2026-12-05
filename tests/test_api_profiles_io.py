"""Экспорт и импорт своих профилей: JSON, пределы, ошибки по записям."""

from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import api, config, custom_profiles, profiles  # noqa: E402


def profile_data(**overrides) -> dict:
    data = {
        "title": "Профиль",
        "path": "direct",
        "domains": ["example.com"],
        "ports": {},
    }
    data.update(overrides)
    return data


def cfg_with(*datas) -> dict:
    """Конфиг с созданными профилями (порядок сохраняется)."""
    cfg = dict(config.DEFAULTS)
    for data in datas:
        result = custom_profiles.create(cfg, data)
        assert result["ok"], result
        cfg = result["cfg"]
    return cfg


class FakeApp:
    def __init__(self, cfg: dict | None = None) -> None:
        self.cfg = dict(cfg if cfg is not None else config.DEFAULTS)
        self.status: dict = {}
        self.proxy: dict = {}
        self.busy: dict = {}
        self.state: dict = {}
        self.servers: list = []
        self.health_report: dict = {}
        self.updates_report: dict = {}
        self.saved: list = []

    def save_config(self, cfg: dict) -> bool:
        self.saved.append(dict(cfg))
        return True


class ExportTests(unittest.TestCase):
    def test_export_all_keeps_ids_and_fields(self) -> None:
        cfg = cfg_with(profile_data(title="A", domains=["a.com"]),
                       profile_data(title="B", domains=["b.com"]))
        text = custom_profiles.export_text(cfg)
        self.assertIn("\n", text)  # pretty-print
        items = json.loads(text)
        self.assertEqual([item["title"] for item in items], ["A", "B"])
        stored = custom_profiles.load(cfg)[0]
        self.assertEqual([item["id"] for item in items],
                         [item["id"] for item in stored])
        for item in items:
            self.assertEqual(set(item),
                             {"id"} | set(custom_profiles._FIELDS))

    def test_export_one_profile(self) -> None:
        cfg = cfg_with(profile_data(title="A", domains=["a.com"]),
                       profile_data(title="B", domains=["b.com"]))
        wanted = custom_profiles.load(cfg)[0][1]
        text = custom_profiles.export_text(cfg, wanted["id"])
        items = json.loads(text)
        self.assertEqual(len(items), 1)
        self.assertEqual(items[0]["id"], wanted["id"])
        self.assertEqual(items[0]["title"], "B")

    def test_export_empty_list(self) -> None:
        self.assertEqual(json.loads(custom_profiles.export_text({})), [])


class ImportTests(unittest.TestCase):
    def test_import_array(self) -> None:
        cfg = dict(config.DEFAULTS)
        payload = [profile_data(title="A", domains=["a.com"]),
                   profile_data(title="B", domains=["b.com"])]
        result = custom_profiles.import_text(
            cfg, json.dumps(payload, ensure_ascii=False))
        self.assertEqual(result["imported"], 2)
        self.assertEqual(result["skipped"], 0)
        self.assertEqual(result["errors"], [])
        self.assertEqual(len(result["cfg"]["custom_profiles"]), 2)
        # Исходный конфиг не тронут: модуль чистый.
        self.assertIsNone(cfg.get("custom_profiles"))

    def test_import_single_object(self) -> None:
        result = custom_profiles.import_text(
            {}, json.dumps(profile_data(title="Один")))
        self.assertEqual(result["imported"], 1)
        self.assertEqual(len(result["cfg"]["custom_profiles"]), 1)

    def test_bom_and_crlf_accepted(self) -> None:
        text = "\ufeff" + json.dumps([profile_data()]).replace(", ", ",\r\n")
        result = custom_profiles.import_text({}, text)
        self.assertEqual(result["imported"], 1)

    def test_broken_record_reported_others_kept(self) -> None:
        payload = [profile_data(title="A", domains=["a.com"]),
                   profile_data(title="B", domains=["bad_domain"])]
        result = custom_profiles.import_text({}, json.dumps(payload))
        self.assertEqual(result["imported"], 1)
        self.assertEqual(result["skipped"], 1)
        self.assertEqual(len(result["errors"]), 1)
        self.assertTrue(result["errors"][0].startswith("запись 2:"),
                        result["errors"])
        self.assertIn("не похож на домен", result["errors"][0])
        titles = [item["title"]
                  for item in result["cfg"]["custom_profiles"]]
        self.assertEqual(titles, ["A"])

    def test_conflicting_id_replaced(self) -> None:
        cfg = cfg_with(profile_data(title="A", domains=["a.com"]))
        existing_id = custom_profiles.load(cfg)[0][0]["id"]
        payload = {"id": existing_id, "title": "B", "path": "direct",
                   "domains": ["b.com"]}
        result = custom_profiles.import_text(cfg, json.dumps(payload))
        new_id = result["profiles"][0]["id"]
        self.assertNotEqual(new_id, existing_id)
        self.assertTrue(custom_profiles.ID_RE.match(new_id))
        self.assertEqual(len(result["cfg"]["custom_profiles"]), 2)

    def test_limit_50_imports_tail_skipped(self) -> None:
        payload = [profile_data(title=f"P{i}", domains=[f"p{i}.com"])
                   for i in range(51)]
        result = custom_profiles.import_text({}, json.dumps(payload))
        self.assertEqual(result["imported"], 50)
        self.assertEqual(result["skipped"], 1)
        self.assertEqual(len(result["cfg"]["custom_profiles"]), 50)
        self.assertEqual(len(result["errors"]), 1)
        self.assertIn("предел 50", result["errors"][0])
        self.assertIn("пропущено 1", result["errors"][0])

    def test_size_limit_raises(self) -> None:
        big = "[" + " " * custom_profiles.MAX_IMPORT_BYTES + "]"
        with self.assertRaises(ValueError):
            custom_profiles.import_text({}, big)


class GetProfilesMergedTests(unittest.TestCase):
    """Каталог для UI: свои профили идут после встроенных, с ``custom: true``."""

    def test_custom_profile_listed_after_builtin(self) -> None:
        cfg = cfg_with(profile_data(title="Свой", note="моя заметка",
                                    domains=["my.example.com"]))
        payload = api.Api(FakeApp(cfg)).get_profiles()
        items = payload["profiles"]
        builtin = [item for item in items if not item.get("custom")]
        custom = [item for item in items if item.get("custom")]
        # Встроенные не поломаны: тот же список и то же число.
        self.assertEqual([item["id"] for item in builtin],
                         [item["id"] for item in profiles.list_profiles(cfg)])
        self.assertEqual(len(custom), 1)
        self.assertEqual(len(items), len(builtin) + 1)
        self.assertFalse(items[0].get("custom"))
        # Свой профиль — последним, в форме каталога.
        item = items[-1]
        self.assertIs(item, custom[0])
        for key in ("id", "title", "platform", "kind", "path", "level",
                    "badge", "enabled", "status", "routes", "why",
                    "explain", "needs", "limits"):
            with self.subTest(key=key):
                self.assertIn(key, item)
        self.assertEqual(item["platform"], "свой")
        self.assertEqual(item["kind"], "custom")
        self.assertEqual(item["why"], "моя заметка")
        self.assertEqual(item["routes"]["direct"], ["my.example.com"])
        self.assertFalse(item["enabled"])
        self.assertEqual(item["status"]["badge"], "работает без TUN")

    def test_enabled_custom_profile_in_enabled_list(self) -> None:
        cfg = cfg_with(profile_data(title="Свой", domains=["my.example.com"]))
        profile_id = custom_profiles.load(cfg)[0][0]["id"]
        cfg["profiles"] = [profile_id]
        payload = api.Api(FakeApp(cfg)).get_profiles()
        self.assertIn(profile_id, payload["enabled"])
        item = next(row for row in payload["profiles"] if row["id"] == profile_id)
        self.assertTrue(item["enabled"])
        self.assertTrue(item["status"]["works"])


class ApiProfileIoTests(unittest.TestCase):
    def test_action_export_returns_text_and_count(self) -> None:
        app = FakeApp(cfg_with(profile_data(title="A"),
                               profile_data(title="B")))
        result = api.Api(app).action("profile_export", {})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["count"], 2)
        self.assertEqual(len(json.loads(result["text"])), 2)

    def test_action_export_one(self) -> None:
        cfg = cfg_with(profile_data(title="A"), profile_data(title="B"))
        profile_id = custom_profiles.load(cfg)[0][0]["id"]
        result = api.Api(FakeApp(cfg)).action(
            "profile_export", {"id": profile_id})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["count"], 1)
        self.assertEqual(json.loads(result["text"])[0]["id"], profile_id)

    def test_action_import_persists(self) -> None:
        app = FakeApp()
        text = json.dumps([profile_data(title="A", domains=["a.com"])],
                          ensure_ascii=False)
        result = api.Api(app).action("profile_import", {"text": text})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["imported"], 1)
        self.assertEqual(result["skipped"], 0)
        self.assertEqual(result["errors"], [])
        self.assertEqual(len(app.cfg["custom_profiles"]), 1)
        self.assertTrue(app.saved)

    def test_action_import_size_limit_fails_cleanly(self) -> None:
        big = "[" + " " * custom_profiles.MAX_IMPORT_BYTES + "]"
        result = api.Api(FakeApp()).action("profile_import", {"text": big})
        self.assertFalse(result["accepted"])
        self.assertIn("КБ", result["error"])


class ApiProfileExportFileTests(unittest.TestCase):
    """``profile_export_file``: тот же JSON, но файлом в «Загрузки»."""

    def setUp(self) -> None:
        self.root = tempfile.TemporaryDirectory()
        self.addCleanup(self.root.cleanup)
        self.home = Path(self.root.name)
        self.downloads = self.home / "Downloads"
        self.downloads.mkdir()
        patcher = mock.patch.dict(os.environ, {"USERPROFILE": str(self.home)})
        patcher.start()
        self.addCleanup(patcher.stop)

    def test_file_created_named_and_matches_export(self) -> None:
        app = FakeApp(cfg_with(profile_data(title="Кириллица",
                                            domains=["a.com"])))
        facade = api.Api(app)
        text = facade.action("profile_export", {})["text"]
        result = facade.action("profile_export_file", {})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["count"], 1)
        path = Path(result["path"])
        self.assertEqual(path.parent, self.downloads)
        self.assertRegex(path.name,
                         r"^bypass-tray-profiles-\d{8}-\d{6}\.json$")
        raw = path.read_bytes()
        self.assertFalse(raw.startswith(b"\xef\xbb\xbf"))  # UTF-8 без BOM
        self.assertEqual(raw.decode("utf-8"), text)
        # Атомарная запись: временный файл не остался.
        self.assertFalse((path.parent / (path.name + ".tmp")).exists())

    def test_empty_list_fails_with_reason(self) -> None:
        result = api.Api(FakeApp()).action("profile_export_file", {})
        self.assertFalse(result["accepted"], result)
        self.assertIn("нечего", result["error"])
        self.assertEqual(list(self.downloads.iterdir()), [])

    def test_falls_back_to_home_without_downloads(self) -> None:
        self.downloads.rmdir()
        app = FakeApp(cfg_with(profile_data(title="A")))
        result = api.Api(app).action("profile_export_file", {})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(Path(result["path"]).parent, self.home)


if __name__ == "__main__":
    unittest.main()
