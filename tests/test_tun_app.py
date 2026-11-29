"""Обвязка TUN в приложении: порядок старта/стопа, откат, запрет zapret.

Живые сеть, маршруты и процессы не трогаются: app/tun/xray/actions
подменяются. Запуск: ``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import sys
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import app, config, guard, health, tun  # noqa: E402


def wait(predicate, timeout: float = 1.0) -> bool:
    deadline = time.time() + timeout
    while not predicate() and time.time() < deadline:
        time.sleep(0.01)
    return predicate()


def tray(cfg: dict | None = None) -> app.TrayApp:
    instance = app.TrayApp.__new__(app.TrayApp)
    instance.cfg = dict(cfg or {})
    instance.busy = {}
    instance._signature = None
    instance._tun_checked = False
    instance.status = {"zapret": {"running": False}}
    instance.proxy = {"running": True, "port": 10818, "busy": False}
    instance.state = {}
    instance._notified = {}
    instance._logged = {}
    # Health после TUN пересобирается: отчёт сбрасывается, проверка идёт
    # заново. В тестах не даём ей уйти в сеть/диск, но сам сброс выполняем.
    instance.health_report = {"level": "degraded"}
    instance.run_health = mock.MagicMock(return_value=True)
    instance._reset_health = mock.MagicMock(
        side_effect=lambda: app.TrayApp._reset_health(instance))
    instance.refresh = lambda: None
    instance.refresh_activity = lambda: None
    instance.notify = lambda *args, **kwargs: None
    return instance


class EnableTests(unittest.TestCase):
    def enable(self, instance, start_result=None, current=None, foreign=None):
        calls: list[tuple] = []
        proxy_state = {"on": True}

        def record(name, result=None):
            def inner(*args, **kwargs):
                calls.append((name, *args))
                return result
            return inner

        def set_proxy(value, port=10818):
            calls.append(("set_proxy", value, port))
            proxy_state["on"] = bool(value)

        patches = [
            mock.patch.object(app.status, "is_admin", return_value=True),
            mock.patch.object(app.tun, "status",
                              return_value={"running": False}),
            mock.patch.object(app.actions, "stop_zapret",
                              side_effect=record("stop_zapret", {})),
            mock.patch.object(app.xray, "system_proxy_enabled",
                              side_effect=lambda: proxy_state["on"]),
            mock.patch.object(app.xray, "set_system_proxy",
                              side_effect=set_proxy),
            mock.patch.object(app.xray, "is_running", return_value=False),
            mock.patch.object(app.xray, "saved_server", return_value=current),
            mock.patch.object(app.xray, "pick_foreign_server",
                              return_value=foreign),
            mock.patch.object(app.xray, "switch_to",
                              side_effect=record("xray_switch", {"ok": True})),
            mock.patch.object(app.xray, "start",
                              side_effect=record("xray_start",
                                                 {"ok": True})),
            mock.patch.object(app.xray, "status",
                              return_value={"running": True,
                                            "port": 10818}),
            mock.patch.object(app.tun, "start",
                              side_effect=record(
                                  "tun_start",
                                  start_result or {"ok": True,
                                                   "running": True})),
            mock.patch.object(app.actions, "start_zapret",
                              side_effect=record("start_zapret", {})),
            mock.patch.object(app.actions, "control_service",
                              side_effect=record("control_service", {})),
            mock.patch.object(app.config, "save_config", return_value=True),
            mock.patch.object(app.config, "load_state", return_value={}),
            mock.patch.object(app.config, "save_state", return_value=True),
            mock.patch.object(app.activity, "log"),
        ]
        for patch in patches:
            patch.start()
            self.addCleanup(patch.stop)
        self.assertTrue(instance.set_tun_enabled(True))
        self.assertTrue(wait(lambda: not instance.busy))
        return calls

    def test_enable_order(self) -> None:
        instance = tray()
        calls = self.enable(instance)
        names = [call[0] for call in calls]
        order = [names.index(name) for name in
                 ("stop_zapret", "set_proxy", "xray_start", "tun_start")]
        self.assertEqual(order, sorted(order))
        self.assertTrue(instance.cfg.get("tun_enabled"))

    def test_enable_resets_health_and_starts_check(self) -> None:
        instance = tray()
        instance.health_report = {"level": "degraded"}
        self.enable(instance)
        instance._reset_health.assert_called_once()
        instance.run_health.assert_called_once()
        # Старый отчёт из TUN/до TUN не должен переезжать на новое состояние.
        self.assertEqual(instance.health_report, {})

    def test_enable_switches_away_from_russian_server(self) -> None:
        instance = tray()
        current = {"name": "🇷🇺 Россия YouTube 1 без рекламы",
                   "host": "ru-yt.watchnode.shop", "port": 443}
        foreign = {"name": "🇫🇮 Финляндия", "host": "fi.example.com",
                   "port": 443}
        calls = self.enable(instance, current=current, foreign=foreign)
        switches = [call for call in calls if call[0] == "xray_switch"]
        self.assertEqual(len(switches), 1, calls)
        self.assertEqual(switches[0][1]["host"], "fi.example.com")
        # Переключение — до запуска ядра в режиме TUN.
        names = [call[0] for call in calls]
        self.assertLess(names.index("xray_switch"), names.index("xray_start"))

    def test_enable_without_foreign_server_does_not_fail(self) -> None:
        instance = tray()
        current = {"name": "🇷🇺 Россия", "host": "ru.example.ru", "port": 443}
        calls = self.enable(instance, current=current, foreign=None)
        self.assertNotIn("xray_switch", [call[0] for call in calls])
        self.assertTrue(instance.cfg.get("tun_enabled"))

    def test_enable_without_admin_is_refused(self) -> None:
        instance = tray()
        with mock.patch.object(app.status, "is_admin", return_value=False), \
                mock.patch.object(app.tun, "status",
                                  return_value={"running": False}), \
                mock.patch.object(app.actions, "stop_zapret") as stop, \
                mock.patch.object(app.activity, "log"):
            self.assertFalse(instance.set_tun_enabled(True))
        stop.assert_not_called()

    def test_enable_rollback_restores_zapret_and_proxy(self) -> None:
        instance = tray()
        # До включения zapret работал; после остановки refresh покажет «нет».
        instance.status = {"zapret": {"running": True}}

        def refresh():
            instance.status = {"zapret": {"running": False}}

        instance.refresh = refresh
        calls = self.enable(instance, start_result={"ok": False,
                                                    "error": "нет прав"})
        names = [call[0] for call in calls]
        self.assertIn("set_proxy", names)
        restored = [call for call in calls if call[0] == "set_proxy"]
        self.assertIn(("set_proxy", False, 10818), restored)
        self.assertIn(("set_proxy", True, 10818), restored)
        self.assertIn("start_zapret", names)
        self.assertFalse(instance.cfg.get("tun_enabled"))


class DisableTests(unittest.TestCase):
    def disable(self, instance) -> list[tuple]:
        snapshot = {"zapret": True, "proxy": True, "proxy_port": 10818}
        calls: list[tuple] = []

        def record(name, result=None):
            def inner(*args, **kwargs):
                calls.append((name, *args))
                return result
            return inner

        with mock.patch.object(app.tun, "status",
                               return_value={"running": True}), \
                mock.patch.object(app.tun, "stop",
                                  side_effect=record("tun_stop",
                                                     {"ok": True})), \
                mock.patch.object(app.config, "load_state",
                                  return_value={"tun_snapshot": snapshot}), \
                mock.patch.object(app.config, "save_state",
                                  return_value=True), \
                mock.patch.object(app.config, "save_config",
                                  return_value=True), \
                mock.patch.object(app.xray, "system_proxy_enabled",
                                  return_value=False), \
                mock.patch.object(app.xray, "set_system_proxy",
                                  side_effect=record("set_proxy")), \
                mock.patch.object(app.actions, "start_zapret",
                                  side_effect=record("start_zapret", {})), \
                mock.patch.object(app.activity, "log"):
            # Тело выключения вызываем напрямую: проверяем порядок действий и
            # пересчёт health, а не фоновую обвязку set_tun_enabled (её и так
            # покрывает test_disable_restores_snapshot через busy).
            instance._disable_tun()
        return calls

    def test_disable_restores_snapshot(self) -> None:
        instance = tray({"tun_enabled": True})
        calls = self.disable(instance)
        names = [call[0] for call in calls]
        self.assertLess(names.index("tun_stop"), names.index("set_proxy"))
        self.assertIn(("set_proxy", True, 10818), calls)
        self.assertIn("start_zapret", names)
        self.assertFalse(instance.cfg.get("tun_enabled"))

    def test_disable_resets_health_and_starts_check(self) -> None:
        instance = tray({"tun_enabled": True})
        instance.health_report = {"level": "degraded"}
        self.disable(instance)
        instance._reset_health.assert_called_once()
        instance.run_health.assert_called_once()
        # Отчёт, снятый под TUN, не должен остаться в обычном режиме.
        self.assertEqual(instance.health_report, {})


class ZapretBlockTests(unittest.TestCase):
    def test_zapret_blocked_while_tun_runs(self) -> None:
        instance = tray()
        with mock.patch.object(app.tun, "status",
                               return_value={"running": True}), \
                mock.patch.object(app.actions, "start_zapret") as start, \
                mock.patch.object(app.actions, "control_service") as service, \
                mock.patch.object(app.activity, "log"):
            self.assertFalse(instance.set_zapret(True))
        start.assert_not_called()
        service.assert_not_called()


class StartupTests(unittest.TestCase):
    def test_startup_starts_when_enabled(self) -> None:
        instance = tray({"tun_enabled": True})
        started: list[bool] = []
        instance.set_tun_enabled = lambda value: started.append(value)
        with mock.patch.object(app.tun, "status",
                               return_value={"running": False}), \
                mock.patch.object(app.status, "is_admin",
                                  return_value=True):
            instance._maybe_tun_startup()
        self.assertEqual(started, [True])

    def test_startup_skips_when_disabled(self) -> None:
        instance = tray({"tun_enabled": False})
        started: list[bool] = []
        instance.set_tun_enabled = lambda value: started.append(value)
        instance._maybe_tun_startup()
        self.assertEqual(started, [])

    def test_startup_warns_without_admin(self) -> None:
        instance = tray({"tun_enabled": True})
        started: list[bool] = []
        instance.set_tun_enabled = lambda value: started.append(value)
        with mock.patch.object(app.tun, "status",
                               return_value={"running": False}), \
                mock.patch.object(app.status, "is_admin",
                                  return_value=False), \
                mock.patch.object(app.activity, "log"):
            instance._maybe_tun_startup()
        self.assertEqual(started, [])


class GuardTests(unittest.TestCase):
    def setUp(self) -> None:
        # Сбрасываем паузу автоперезапуска: тесты не должны зависеть от порядка.
        guard._TUN_RESTART_AT = 0.0

    def test_heal_tun_restarts_dead_engine(self) -> None:
        calls: list[str] = []
        with mock.patch.object(guard.tun, "status",
                               return_value={"enabled": True,
                                             "running": False}), \
                mock.patch.object(guard.tun, "stop",
                                  side_effect=lambda: calls.append("stop")), \
                mock.patch.object(guard.tun, "start",
                                  side_effect=lambda cfg: calls.append("start")
                                  or {"ok": True}), \
                mock.patch.object(guard, "_log_throttled"):
            actions = guard._heal_tun({"tun_enabled": True})
        self.assertEqual(calls, ["stop", "start"])
        self.assertEqual(actions[0]["kind"], "ok")
        self.assertIn("заново", actions[0]["text"])

    def test_heal_tun_reports_failed_restart(self) -> None:
        with mock.patch.object(guard.tun, "status",
                               return_value={"enabled": True,
                                             "running": False}), \
                mock.patch.object(guard.tun, "stop"), \
                mock.patch.object(guard.tun, "start",
                                  return_value={"ok": False,
                                                "error": "нет админа"}), \
                mock.patch.object(guard, "_log_throttled"):
            actions = guard._heal_tun({"tun_enabled": True})
        self.assertEqual(actions[0]["kind"], "warn")
        self.assertIn("нет админа", actions[0]["text"])

    def test_heal_tun_throttles_rapid_retries(self) -> None:
        guard._TUN_RESTART_AT = 10_000_000.0  # «только что» пытались
        with mock.patch.object(guard.time, "time", return_value=10_000_001.0), \
                mock.patch.object(guard.tun, "status",
                                  return_value={"enabled": True,
                                                "running": False}), \
                mock.patch.object(guard.tun, "stop") as stop:
            self.assertEqual(guard._heal_tun({"tun_enabled": True}), [])
        stop.assert_not_called()

    def test_heal_tun_keeps_alive_engine(self) -> None:
        with mock.patch.object(guard.tun, "status",
                               return_value={"enabled": True,
                                             "running": True}), \
                mock.patch.object(guard.tun, "stop") as stop:
            self.assertEqual(guard._heal_tun({"tun_enabled": True}), [])
        stop.assert_not_called()

    def test_heal_tun_skips_when_disabled(self) -> None:
        with mock.patch.object(guard.tun, "stop") as stop:
            self.assertEqual(guard._heal_tun({"tun_enabled": False}), [])
        stop.assert_not_called()


class HealthProbeTests(unittest.TestCase):
    def test_probe_off_when_disabled(self) -> None:
        item = health._check_tun({"tun_enabled": False})
        self.assertEqual(item["state"], "off")

    def test_probe_ok_when_adapter_and_route_present(self) -> None:
        with mock.patch.object(tun, "status",
                               return_value={"running": True}), \
                mock.patch.object(tun, "adapter_present",
                                  return_value=True), \
                mock.patch.object(tun, "has_default_route",
                                  return_value=True):
            item = health._check_tun({"tun_enabled": True})
        self.assertEqual(item["state"], "ok")

    def test_probe_bad_when_engine_dead(self) -> None:
        with mock.patch.object(tun, "status",
                               return_value={"running": False}):
            item = health._check_tun({"tun_enabled": True})
        self.assertEqual(item["state"], "bad")


class DefaultsTests(unittest.TestCase):
    def test_tun_defaults(self) -> None:
        self.assertIs(config.DEFAULTS["tun_enabled"], False)
        self.assertEqual(config.DEFAULTS["tun_dns"], "1.1.1.1")


if __name__ == "__main__":
    unittest.main()
