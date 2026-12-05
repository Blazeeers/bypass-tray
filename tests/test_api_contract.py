"""Контракт фасада: публичные методы и белый список не расходятся с фронтом."""

from __future__ import annotations

import os
import subprocess
import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import api  # noqa: E402

#: Ручной список: его правит тот, кто меняет контракт с HTML-интерфейсом.
EXPECTED_METHODS = {
    "action",
    "attach",
    "fix",
    "get_activity",
    "get_config",
    "get_diagnostics",
    "get_jobs",
    "get_profiles",
    "get_scenarios",
    "get_servers",
    "get_wizard",
    "public_api",
    "probe_destinations",
    "resample_traffic",
    "shutdown",
    "snapshot",
    "wizard_status",
}

#: Замороженный белый список для фронта: ``shutdown`` и ``public_api`` —
#: служебные, странице они не отдаются.
EXPECTED_PUBLIC_METHODS = EXPECTED_METHODS - {"public_api", "shutdown"}

#: Белый список действий — тоже контракт: лишнее действие = дыра, пропавшее
#: действие = молча сломанная кнопка.
EXPECTED_ACTIONS = (
    "proxy_connect",
    "proxy_disconnect",
    "proxy_restart",
    "select_server",
    "pick_best_server",
    "zapret_start",
    "zapret_stop",
    "zapret_restart",
    "zapret_set",
    "set_strategy",
    "sweep_strategies",
    "tun_set",
    "droute_set",
    "telegram_mode",
    "set_youtube_via_vpn",
    "set_system_proxy",
    "set_discord_via",
    "scenario_apply",
    "scenario_preview",
    "profile_apply",
    "profile_remove",
    "health_check",
    "check_target",
    "install_components",
    "updates_check",
    "update_all",
    "update_zapret",
    "zapret_recheck",
    "set_theme",
    "set_autostart",
    "set_quiet",
    "export_settings",
    "import_settings",
    "wizard_install",
    "wizard_test",
    "wizard_finish",
    "wizard_skip",
    "wizard_next",
    "wizard_back",
    "relaunch_elevated",
    "set_youtube_ws",
    "set_game_filter",
)


class _FakeApp:
    """Минимальный app для ``snapshot``: только поля, которые он читает."""

    def __init__(self) -> None:
        self.cfg = {"ui_engine": "web"}
        self.status = {}
        self.proxy = {}
        self.busy = {}
        self.state = {}
        self.servers = []
        self.health_report = {}
        self.updates_report = {}
        self.sweep = {}
        self.updated_at = 0.0


class SnapshotTests(unittest.TestCase):
    """Снимок панели опрашивается каждую секунду — сети в нём быть не должно."""

    def test_snapshot_never_blocks_on_release(self) -> None:
        instance = api.Api(_FakeApp())
        release = {"tag": "2.0.0", "asset": "", "url": "",
                   "checked_at": 1.0, "stale": False}
        with mock.patch.object(api.tun, "status", return_value={}), \
                mock.patch.object(api.status, "is_admin",
                                  return_value=False), \
                mock.patch.object(api.components, "latest_zapret_release",
                                  return_value=release) as latest:
            payload = instance.snapshot()

        self.assertIn("zapret_state", payload)
        self.assertEqual(latest.call_count, 1)
        for call in latest.call_args_list:
            self.assertFalse(call.kwargs.get("blocking", True),
                             "snapshot не должен просить блокирующую проверку")


class TrafficSnapshotTests(unittest.TestCase):
    """Снимок несёт структуру трафика, на которую рассчитывает Главная-схема."""

    def test_snapshot_has_traffic(self) -> None:
        instance = api.Api(_FakeApp())
        with mock.patch.object(api.tun, "status", return_value={}), \
                mock.patch.object(api.status, "is_admin",
                                  return_value=False), \
                mock.patch.object(api.components, "latest_zapret_release",
                                  return_value=None), \
                mock.patch.object(api.traffic.xraystats, "query",
                                  return_value=None):
            payload = instance.snapshot()

        self.assertIn("traffic", payload)
        data = payload["traffic"]
        self.assertEqual(set(data["vpn"]),
                         {"in", "out", "available", "reason"})
        self.assertEqual(set(data["zapret"]),
                         {"in", "out", "domains", "measured"})
        self.assertEqual(set(data["direct"]), {"in", "out", "estimate"})
        for way in ("vpn", "direct"):
            for value in (data[way]["in"], data[way]["out"]):
                self.assertGreaterEqual(value, 0)
        self.assertIs(data["direct"]["estimate"], True)
        self.assertIs(data["vpn"]["available"], False)
        self.assertIs(data["zapret"]["measured"], False)
        self.assertIsInstance(data["zapret"]["domains"], int)
        self.assertIn("sampled_at", data)


class ContractTests(unittest.TestCase):
    def test_public_methods(self) -> None:
        actual = {name for name in dir(api.Api)
                  if not name.startswith("_")
                  and callable(getattr(api.Api, name))}
        self.assertEqual(actual, EXPECTED_METHODS)
        self.assertEqual(set(api.PUBLIC_METHODS), EXPECTED_PUBLIC_METHODS)

    def test_action_whitelist(self) -> None:
        self.assertEqual(tuple(api.ACTIONS), EXPECTED_ACTIONS)
        self.assertEqual(len(set(api.ACTIONS)), len(api.ACTIONS))

    def test_api_import_has_no_gui(self) -> None:
        code = ("import sys; import bypass_tray.api; "
                "sys.stdout.write(str('tkinter' in sys.modules or "
                "'pystray' in sys.modules))")
        env = dict(os.environ)
        env["PYTHONPATH"] = str(ROOT / "src")
        completed = subprocess.run(
            [sys.executable, "-c", code], cwd=str(ROOT), env=env,
            capture_output=True, text=True, timeout=60)
        self.assertEqual(completed.returncode, 0, completed.stderr)
        self.assertEqual(completed.stdout.strip(), "False", completed.stdout)


if __name__ == "__main__":
    unittest.main()
