"""Тесты чтения через Api: снимок, конфиг без секретов, каталоги, журнал."""

from __future__ import annotations

import sys
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import api, config  # noqa: E402


class FakeApp:
    def __init__(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg.update({
            "zapret_dir": "C:/Zapret",
            "xray_subscription": "https://example.invalid/sub?token=secret",
            "xray_links": ["vless://uuid@host:443#server", ""],
            "scenario_id": "just",
            "scenario_snapshot": {"routing_mode": "blocked"},
            "ui_engine": "web",
        })
        self.cfg = cfg
        self.status = {"zapret": {"running": True}}
        self.proxy = {"running": True, "server": "Финляндия", "port": 10818}
        self.busy = {"health": "проверяю…"}
        self.health_report = {"verdict": "ok", "items": [{"id": "youtube"}]}
        self.updates_report = {"outdated": ["zapret"]}
        self.servers = [
            {"name": "Финляндия", "host": "fi.example", "port": 443,
             "latency": 20, "link": "vless://uuid@host:443#fi"},
            "мусор",
        ]
        self.state = {}
        self._level = ""
        self.updated_at = 123.0
        self._servers_loading = False


class SnapshotTests(unittest.TestCase):
    def test_snapshot_fields(self) -> None:
        app = FakeApp()
        facade = api.Api(app)
        with mock.patch.object(api.tun, "status",
                               return_value={"running": True}), \
                mock.patch.object(api.status, "is_admin", return_value=True):
            snapshot = facade.snapshot()
        for key in ("status", "proxy", "tun", "health", "level", "verdict",
                    "busy", "admin", "updates", "ui_engine"):
            with self.subTest(key=key):
                self.assertIn(key, snapshot)
        self.assertEqual(snapshot["level"], "ok")
        self.assertEqual(snapshot["verdict"], "ok")
        self.assertTrue(snapshot["admin"])
        self.assertEqual(snapshot["ui_engine"], "web")
        self.assertEqual(snapshot["status"]["zapret"]["running"], True)
        snapshot["busy"]["health"] = "подмена"
        self.assertEqual(app.busy["health"], "проверяю…")


class ConfigTests(unittest.TestCase):
    def test_no_subscription_or_links(self) -> None:
        facade = api.Api(FakeApp())
        cfg = facade.get_config()
        self.assertNotIn("xray_subscription", cfg)
        self.assertNotIn("xray_links", cfg)
        self.assertTrue(cfg["has_subscription"])
        self.assertEqual(cfg["links_count"], 1)
        self.assertEqual(cfg["zapret_dir"], "C:/Zapret")

    def test_empty_secrets(self) -> None:
        app = FakeApp()
        app.cfg["xray_subscription"] = ""
        app.cfg["xray_links"] = []
        cfg = api.Api(app).get_config()
        self.assertFalse(cfg["has_subscription"])
        self.assertEqual(cfg["links_count"], 0)

    def test_redact_hook_used(self) -> None:
        with mock.patch.object(api.secrets, "redact_obj",
                               side_effect=lambda obj: {"redacted": True}) as hook:
            cfg = api.Api(FakeApp()).get_config()
        self.assertEqual(cfg, {"redacted": True})
        self.assertTrue(hook.called)


class ConfigZapretRefreshTests(unittest.TestCase):
    """``get_config`` не ждёт GitHub и не падает на фоновой проверке.

    Регресс: ``_refresh_zapret_state()`` звался без аргумента при сигнатуре
    ``(self, cfg)`` — ``TypeError`` на каждом открытии настроек, а страница
    так и оставалась в скелетоне.
    """

    def test_get_config_does_not_wait_network(self) -> None:
        release = threading.Event()

        def hang(*args, **kwargs):
            if not kwargs.get("blocking", True):
                return {"tag": "v1", "checked_at": 0.0, "stale": True}
            release.set()
            time.sleep(2)
            return {"tag": "v2", "checked_at": time.time(), "stale": False}

        facade = api.Api(FakeApp(), bridge=object())
        # Дисковые/субпроцессные части zapret_state и кэша компонентов
        # подменяются: на runner'е CI они занимают секунды, и тайминг-ассерт
        # ниже поймал бы это вместо синхронного ожидания сети.
        with mock.patch.object(api.components, "latest_zapret_release",
                               side_effect=hang), \
                mock.patch.object(api.components, "zapret_state",
                                  return_value={"installed": False,
                                                "tag": None, "core": "",
                                                "latest": None,
                                                "update_available": None,
                                                "checked_at": 0.0,
                                                "stale": False}), \
                mock.patch.object(api.components_auto, "status",
                                  return_value=[]):
            began = time.monotonic()
            cfg = facade.get_config()
            elapsed = time.monotonic() - began
        self.assertLess(elapsed, 1.0, f"get_config ждал сеть: {elapsed:.2f} с")
        self.assertIn("zapret_state", cfg)
        self.assertTrue(release.wait(1.0), "фоновая проверка не началась")

    def test_network_not_touched_without_bridge(self) -> None:
        seen: list[bool] = []

        def spy(*args, **kwargs):
            seen.append(bool(kwargs.get("blocking", True)))
            return None

        with mock.patch.object(api.components, "latest_zapret_release",
                               side_effect=spy):
            api.Api(FakeApp()).get_config()  # без моста: CLI, тесты
        time.sleep(0.1)
        self.assertNotIn(True, seen, f"сеть без моста: {seen}")


class CatalogTests(unittest.TestCase):
    def test_scenarios(self) -> None:
        data = api.Api(FakeApp()).get_scenarios()
        ids = {item["id"] for item in data["scenarios"]}
        self.assertEqual(ids, {"just", "games", "streams", "max"})
        self.assertEqual(data["state"]["id"], "just")

    def test_scenarios_are_copies(self) -> None:
        facade = api.Api(FakeApp())
        first = facade.get_scenarios()
        first["scenarios"][0]["title"] = "подмена"
        second = facade.get_scenarios()
        self.assertNotEqual(second["scenarios"][0]["title"], "подмена")

    def test_profiles(self) -> None:
        data = api.Api(FakeApp()).get_profiles()
        ids = {item["id"] for item in data["profiles"]}
        self.assertIn("steam", ids)
        self.assertIn("obs", ids)
        self.assertEqual(data["enabled"], [])

    def test_diagnostics_delegates(self) -> None:
        item = {"id": "no_admin", "fix_action": "relaunch_elevated"}
        with mock.patch.object(api.diagnostics, "diagnose",
                               return_value=[item]) as diagnose, \
                mock.patch.object(api.status, "is_admin", return_value=False):
            data = api.Api(FakeApp()).get_diagnostics()
        self.assertEqual(data, [item])
        self.assertFalse(diagnose.call_args.kwargs["admin"])

    def test_diagnostics_never_raises(self) -> None:
        with mock.patch.object(api.diagnostics, "diagnose",
                               side_effect=RuntimeError("сломалось")):
            self.assertEqual(api.Api(FakeApp()).get_diagnostics(), [])

    def test_servers_without_links(self) -> None:
        data = api.Api(FakeApp()).get_servers()
        self.assertEqual(len(data), 1)
        self.assertNotIn("link", data[0])
        self.assertEqual(data[0]["name"], "Финляндия")
        self.assertEqual(data[0]["host"], "fi.example")
        self.assertEqual(data[0]["latency"], 20)

    def test_activity_limit(self) -> None:
        with mock.patch.object(api.activity, "recent",
                               return_value=[{"text": "ok"}]) as recent:
            data = api.Api(FakeApp()).get_activity(7)
        self.assertEqual(data, [{"text": "ok"}])
        recent.assert_called_once_with(7)

    def test_jobs_empty(self) -> None:
        self.assertEqual(api.Api(FakeApp()).get_jobs(), [])


class WizardReadTests(unittest.TestCase):
    def test_wizard_status(self) -> None:
        app = FakeApp()
        app.state = {"wizard": {"step": "verify", "skipped": [],
                                "results": {"components": "ok"}}}
        with mock.patch.object(api.wizard, "needs_run", return_value=True):
            data = api.Api(app).get_wizard()
        self.assertEqual(data["step"], "verify")
        self.assertFalse(data["done"])
        self.assertTrue(data["needs_run"])
        self.assertEqual(data["results"]["components"], "ok")
        self.assertIn("verify", data["skippable"])

    def test_wizard_done(self) -> None:
        app = FakeApp()
        app.state = {"wizard": {"step": "done", "done_at": 5.0}}
        with mock.patch.object(api.wizard, "needs_run", return_value=False):
            data = api.Api(app).wizard_status()
        self.assertTrue(data["done"])
        self.assertFalse(data["needs_run"])


if __name__ == "__main__":
    unittest.main()
