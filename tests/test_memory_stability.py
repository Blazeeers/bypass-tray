"""Память и изоляция снимка: тик панели не течёт, snapshot не отдаёт ссылки."""

from __future__ import annotations

import gc
import sys
import tracemalloc
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import api, config  # noqa: E402

#: Прирост после прогрева, который ещё считается нормой: словари на тик
#: создаются и умирают, поэтому ноль не ждём, но мегабайты — уже утечка.
GROWTH_LIMIT = 5 * 1024 * 1024


class FakeApp:
    """Фейковый TrayApp: только поля, которые читает ``Api.snapshot``."""

    def __init__(self) -> None:
        self.cfg = dict(config.DEFAULTS)
        self.status = {"zapret": {"running": False, "pid": 0}}
        self.proxy = {"running": False, "server": "", "port": 10818}
        self.busy = {}
        self.health_report = {"verdict": "ok", "level": "ok",
                             "items": [{"id": "youtube", "state": "ok"}]}
        self.updates_report = {"outdated": []}
        self.sweep = {"running": False, "message": ""}
        self._level = "ok"
        self.updated_at = 0.0
        self._servers_loading = False

    def fake_refresh(self, tick: int) -> None:
        """Подмена ``TrayApp.refresh``: новые словари, как на живом тике."""
        self.status = {"zapret": {"running": bool(tick % 2), "pid": tick}}
        self.proxy = {"running": True, "server": "Финляндия", "port": 10818,
                      "latency": tick}
        self.busy = {"health": "проверяю…"} if tick % 3 else {}
        self.health_report = {
            "verdict": "ok",
            "level": "ok",
            "items": [{"id": "youtube", "state": "ok", "detail": f"тик {tick}"}],
        }
        self.updates_report = {"outdated": ["zapret"] if tick % 5 == 0 else []}
        self.sweep = {"running": False, "message": f"тик {tick}"}
        self.updated_at = float(tick)


class SnapshotMemoryTests(unittest.TestCase):
    def test_snapshot_loop_does_not_grow(self) -> None:
        app = FakeApp()
        facade = api.Api(app)
        with mock.patch.object(api.tun, "status", return_value={"running": True}), \
                mock.patch.object(api.status, "is_admin", return_value=False):
            tracemalloc.start()
            try:
                for tick in range(50):
                    app.fake_refresh(tick)
                    facade.snapshot()
                gc.collect()
                baseline = tracemalloc.get_traced_memory()[0]
                for tick in range(50, 200):
                    app.fake_refresh(tick)
                    facade.snapshot()
                gc.collect()
                current = tracemalloc.get_traced_memory()[0]
            finally:
                tracemalloc.stop()
        growth = current - baseline
        self.assertLess(
            growth, GROWTH_LIMIT,
            f"прирост после прогрева {growth / (1024 * 1024):.2f} МБ")


class SnapshotIsolationTests(unittest.TestCase):
    def test_snapshot_copies_do_not_touch_state(self) -> None:
        app = FakeApp()
        facade = api.Api(app)
        live_tun = {"running": True, "adapter": "wintun"}
        with mock.patch.object(api.tun, "status", return_value=live_tun), \
                mock.patch.object(api.status, "is_admin", return_value=False):
            first = facade.snapshot()
            first["status"]["zapret"]["running"] = "подмена"
            first["proxy"]["server"] = "подмена"
            first["busy"]["x"] = "подмена"
            first["health"]["items"][0]["state"] = "bad"
            first["health"]["verdict"] = "bad"
            first["updates"]["outdated"].append("мусор")
            first["sweep"]["message"] = "мусор"
            first["tun"]["running"] = "подмена"
            second = facade.snapshot()

        self.assertIs(app.status["zapret"]["running"], False)
        self.assertEqual(app.proxy["server"], "")
        self.assertEqual(app.busy, {})
        self.assertEqual(app.health_report["items"][0]["state"], "ok")
        self.assertEqual(app.health_report["verdict"], "ok")
        self.assertEqual(app.updates_report["outdated"], [])
        self.assertEqual(app.sweep["message"], "")
        self.assertIs(live_tun["running"], True)

        self.assertEqual(second["health"]["items"][0]["state"], "ok")
        self.assertEqual(second["health"]["verdict"], "ok")
        self.assertEqual(second["updates"]["outdated"], [])
        self.assertIs(second["tun"]["running"], True)


if __name__ == "__main__":
    unittest.main()
