"""Жизненный цикл TUN: выход приложения, честная чистка, чужой PID.

Живая система не трогается: netsh/psutil/маршруты/адаптер и Xray
подменяются; файл состояния — во временном каталоге.
Запуск: ``python -m unittest discover -s tests -t tests``.
"""

from __future__ import annotations

import tempfile
import unittest
from pathlib import Path
from unittest import mock

import sys

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import app, config, tun  # noqa: E402


class CleanupBase(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        config.set_config_dir(Path(self.tmp.name))
        self.patches = mock.patch.multiple(
            tun,
            _process_alive=mock.DEFAULT,
            _process_identity=mock.DEFAULT,
            _terminate=mock.DEFAULT,
            _del_route=mock.DEFAULT,
            _route_exists=mock.DEFAULT,
            _adapter_exists=mock.DEFAULT,
            _restore_dns=mock.DEFAULT,
            _delete_adapter=mock.DEFAULT,
            _restore_proxy=mock.DEFAULT,
        )
        self.mocks = self.patches.start()
        self.addCleanup(self.patches.stop)
        self.addCleanup(config.set_config_dir, None)
        self.addCleanup(self.tmp.cleanup)
        # По умолчанию всё убирается штатно.
        self.mocks["_process_alive"].return_value = False
        self.mocks["_terminate"].return_value = True
        self.mocks["_del_route"].return_value = True
        self.mocks["_route_exists"].return_value = False
        self.mocks["_adapter_exists"].return_value = True
        self.mocks["_restore_dns"].return_value = True
        self.mocks["_delete_adapter"].return_value = True
        self.mocks["_restore_proxy"].return_value = True

    def save_state(self, **extra) -> dict:
        state = {
            "enabled": True,
            "pid": 4242,
            "adapter": tun.ADAPTER_NAME,
            "routes": [
                {"cidr": "0.0.0.0/0", "alias": tun.ADAPTER_NAME,
                 "gateway": tun.TUN_ADDRESS},
            ],
            "dns_snapshot": [],
            "proxy_snapshot": {},
            **extra,
        }
        tun._save_state(state)
        return state


class CleanupResultTests(CleanupBase):
    def test_success_removes_state(self) -> None:
        self.save_state()
        result = tun.stop()
        self.assertTrue(result.get("ok"), result)
        self.assertFalse(tun.state_path().exists())
        self.mocks["_del_route"].assert_called_once()
        self.mocks["_route_exists"].assert_called_once()
        self.mocks["_delete_adapter"].assert_called_once()

    def test_netsh_failure_keeps_state_and_reports(self) -> None:
        self.save_state()
        self.mocks["_del_route"].return_value = False
        self.mocks["_route_exists"].return_value = True
        result = tun.stop()
        self.assertFalse(result.get("ok"), result)
        self.assertTrue(result.get("failures"))
        self.assertIn("0.0.0.0/0", " ".join(result.get("failures") or []))
        stored = tun._load_state()
        self.assertTrue(stored.get("enabled"))
        self.assertEqual([route.get("cidr") for route in stored.get("routes")],
                         ["0.0.0.0/0"])
        self.assertTrue(stored.get("failures"))

    def test_set_enabled_reports_refusal(self) -> None:
        self.save_state()
        self.mocks["_del_route"].return_value = False
        self.mocks["_route_exists"].return_value = True
        result = tun.set_enabled(False, restore_proxy=False)
        self.assertFalse(result.get("ok"), result)
        self.assertTrue(result.get("failures"))
        self.assertTrue(tun.state_path().exists())

    def test_adapter_failure_keeps_state(self) -> None:
        self.save_state(routes=[])
        self.mocks["_delete_adapter"].return_value = False
        self.mocks["_adapter_exists"].return_value = True
        result = tun.stop()
        self.assertFalse(result.get("ok"), result)
        self.assertIn("адаптер", " ".join(result.get("failures") or []))
        self.assertTrue(tun.state_path().exists())

    def test_no_state_is_still_noop(self) -> None:
        result = tun.stop()
        self.assertTrue(result.get("ok"))
        self.assertTrue(result.get("already"))
        self.mocks["_del_route"].assert_not_called()
        self.mocks["_terminate"].assert_not_called()


class ForeignProcessTests(CleanupBase):
    def test_path_mismatch_does_not_kill_and_cleans_routes(self) -> None:
        self.save_state(exe=r"C:\bin\tun2socks.exe", created=1000.0)
        self.mocks["_process_alive"].return_value = True
        self.mocks["_process_identity"].return_value = {
            "exe": r"C:\other\stealer.exe", "created": 1000.0}
        result = tun.stop()
        self.assertTrue(result.get("ok"), result)
        self.assertTrue(result.get("foreign_process"))
        self.mocks["_terminate"].assert_not_called()
        self.mocks["_del_route"].assert_called_once()
        self.mocks["_delete_adapter"].assert_called_once()

    def test_create_time_mismatch_does_not_kill(self) -> None:
        self.save_state(exe=r"C:\bin\tun2socks.exe", created=1000.0)
        self.mocks["_process_alive"].return_value = True
        self.mocks["_process_identity"].return_value = {
            "exe": r"C:\bin\tun2socks.exe", "created": 2000.0}
        result = tun.stop()
        self.assertTrue(result.get("ok"), result)
        self.assertTrue(result.get("foreign_process"))
        self.mocks["_terminate"].assert_not_called()

    def test_matching_identity_is_terminated(self) -> None:
        self.save_state(exe=r"C:\bin\tun2socks.exe", created=1000.0)
        self.mocks["_process_alive"].return_value = True
        self.mocks["_process_identity"].return_value = {
            "exe": r"C:\bin\tun2socks.exe", "created": 1000.0}
        result = tun.stop()
        self.assertTrue(result.get("ok"), result)
        self.assertFalse(result.get("foreign_process"))
        self.mocks["_terminate"].assert_called_once_with(4242)


class AppStopTests(unittest.TestCase):
    def make_app(self) -> app.TrayApp:
        instance = app.TrayApp.__new__(app.TrayApp)
        instance._shutting_down = False
        instance.api = None
        instance.jobs = None
        instance._autoconnect_timer = None
        instance._show_timer = None
        instance._show_event = None
        instance.proxy = {"port": 10818}
        instance.panel = mock.Mock()
        instance._icon = None
        return instance

    def test_stop_releases_tun_before_xray(self) -> None:
        instance = self.make_app()
        order: list[str] = []
        logged: list[str] = []

        def set_tun(enabled, restore_proxy=True):
            order.append("tun")
            return {"ok": True}

        def stop_xray(*args, **kwargs):
            order.append("xray")
            return {"ok": True}

        with mock.patch.object(app.tun, "status",
                               return_value={"enabled": True,
                                             "running": True}), \
                mock.patch.object(app.tun, "set_enabled",
                                  side_effect=set_tun), \
                mock.patch.object(app.xray, "stop", side_effect=stop_xray), \
                mock.patch.object(app.activity, "log",
                                  side_effect=lambda text, **kw:
                                  logged.append(str(text))):
            instance.stop()
        self.assertEqual(order, ["tun", "xray"])
        self.assertTrue(any("TUN снят при выходе" in text for text in logged))

    def test_stop_without_tun_stops_xray(self) -> None:
        instance = self.make_app()
        with mock.patch.object(app.tun, "status",
                               return_value={"enabled": False,
                                             "running": False}), \
                mock.patch.object(app.tun, "set_enabled") as set_tun, \
                mock.patch.object(app.xray, "stop",
                                  return_value={"ok": True}) as stop_xray, \
                mock.patch.object(app.activity, "log"):
            instance.stop()
        set_tun.assert_not_called()
        stop_xray.assert_called_once()

    def test_stop_reports_tun_failure(self) -> None:
        instance = self.make_app()
        logged: list[str] = []
        with mock.patch.object(app.tun, "status",
                               return_value={"enabled": True,
                                             "running": True}), \
                mock.patch.object(app.tun, "set_enabled",
                                  return_value={"ok": False,
                                                "failures": ["маршрут не снят"]}), \
                mock.patch.object(app.xray, "stop",
                                  return_value={"ok": True}), \
                mock.patch.object(app.activity, "log",
                                  side_effect=lambda text, **kw:
                                  logged.append(str(text))):
            instance.stop()
        self.assertTrue(any("TUN не снят: маршрут не снят" in text
                            for text in logged), logged)


if __name__ == "__main__":
    unittest.main()
