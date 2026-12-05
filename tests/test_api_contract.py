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
    "telegram_config",
    "set_youtube_via_vpn",
    "set_system_proxy",
    "set_discord_via",
    "scenario_apply",
    "scenario_preview",
    "profile_apply",
    "profile_remove",
    "profile_create",
    "profile_update",
    "profile_delete",
    "profile_templates",
    "profile_from_template",
    "profile_export",
    "profile_export_file",
    "profile_import",
    "health_check",
    "check_target",
    "install_components",
    "components_status",
    "components_check",
    "components_update",
    "components_ensure",
    "set_auto_update_components",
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
    "wizard_install_all",
    "wizard_vpn_save",
    "wizard_transfer",
    "wizard_transfer_status",
    "wizard_reset",
    "relaunch_elevated",
    "set_youtube_ws",
    "set_game_filter",
    "update_app",
    "check_app_update",
    "disable_all",
    "uninstall",
    "connect_best",
    "vpn_import",
    "vpn_save",
    "vpn_servers",
    "vpn_clear",
    "vpn_subscription_refresh",
)


class _FakeApp:
    """Минимальный app для ``snapshot``: только поля, которые он читает."""

    def __init__(self) -> None:
        self.cfg = {"ui_engine": "web", "auto_update_components": True}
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
        self.assertGreaterEqual(latest.call_count, 1)
        for call in latest.call_args_list:
            self.assertFalse(call.kwargs.get("blocking", True),
                             "snapshot не должен просить блокирующую проверку")

    def test_app_update_block_has_install_dir(self) -> None:
        """Диалог удаления показывает фактическую папку программы."""
        with mock.patch.object(api.app_update, "cached", return_value={}):
            block = api.Api._app_update_block()
        self.assertTrue(block["dir"])
        self.assertEqual(block["dir"], str(api.app_paths.app_dir()))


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


class ComponentsAutoContractTests(unittest.TestCase):
    """Компоненты в снимке и конфиге — из кэша, действия — в белом списке."""

    def test_snapshot_and_config_expose_components_auto(self) -> None:
        items = [{"id": "zapret", "title": "zapret", "installed": True,
                  "version": "2.0.0", "latest": "2.0.1",
                  "update_available": True, "can_update": False,
                  "needs_admin": True, "reason": "требуются права администратора"}]
        instance = api.Api(_FakeApp())
        with mock.patch.object(api.tun, "status", return_value={}), \
                mock.patch.object(api.status, "is_admin",
                                  return_value=False), \
                mock.patch.object(api.components, "latest_zapret_release",
                                  return_value=None), \
                mock.patch.object(api.components_auto, "status",
                                  return_value=items) as status, \
                mock.patch.object(api.traffic.xraystats, "query",
                                  return_value=None):
            payload = instance.snapshot()
            config = instance.get_config()

        self.assertEqual(payload["components_auto"]["items"], items)
        self.assertIs(payload["components_auto"]["auto"], True)
        self.assertEqual(config["components_auto"]["items"], items)
        self.assertTrue(status.called)

    def test_components_actions_are_whitelisted(self) -> None:
        for name in ("components_status", "components_check",
                     "components_update", "components_ensure",
                     "set_auto_update_components"):
            with self.subTest(name=name):
                self.assertIn(name, api.ACTIONS)
        for name in ("components_check", "components_update",
                     "components_ensure"):
            with self.subTest(name=name):
                self.assertIn(name, api.JOB_ACTIONS)
        self.assertNotIn("components_status", api.JOB_ACTIONS)


class AppUpdateContractTests(unittest.TestCase):
    """Кэш релиза программы и новые действия обновления — часть контракта."""

    def setUp(self) -> None:
        self.block = {
            "installed": "2.0.1", "latest": "2.0.10",
            "update_available": True,
            "url": "https://github.com/x/y/build.zip",
            "checked_at": 1.0, "error": "",
        }

    def test_snapshot_and_config_expose_cached_release(self) -> None:
        instance = api.Api(_FakeApp())
        with mock.patch.object(api.tun, "status", return_value={}), \
                mock.patch.object(api.status, "is_admin",
                                  return_value=False), \
                mock.patch.object(api.components, "latest_zapret_release",
                                  return_value=None), \
                mock.patch.object(api.components, "zapret_state",
                                  return_value={}), \
                mock.patch.object(api.traffic.xraystats, "query",
                                  return_value=None), \
                mock.patch.object(api.app_update, "cached",
                                  return_value=dict(self.block)) as cached, \
                mock.patch.object(
                    api.app_update, "latest_release",
                    side_effect=AssertionError("сеть в snapshot")):
            payload = instance.snapshot()
            config = instance.get_config()

        self.assertEqual(payload["app_update"]["latest"], "2.0.10")
        self.assertTrue(payload["app_update"]["update_available"])
        self.assertEqual(config["app_update"]["latest"], "2.0.10")
        self.assertGreaterEqual(cached.call_count, 2)

    def test_update_actions_are_whitelisted(self) -> None:
        self.assertIn("update_app", api.ACTIONS)
        self.assertIn("check_app_update", api.ACTIONS)
        self.assertIn("check_app_update", api.JOB_ACTIONS)


class CustomProfileContractTests(unittest.TestCase):
    """Пользовательские профили и шаблоны — в белом списке и без задач."""

    def test_custom_profile_actions_are_whitelisted(self) -> None:
        for name in ("profile_create", "profile_update", "profile_delete",
                     "profile_templates", "profile_from_template",
                     "profile_apply"):
            with self.subTest(name=name):
                self.assertIn(name, api.ACTIONS)

    def test_custom_profile_actions_are_synchronous(self) -> None:
        for name in ("profile_create", "profile_update", "profile_delete",
                     "profile_templates", "profile_from_template"):
            with self.subTest(name=name):
                self.assertNotIn(name, api.JOB_ACTIONS)

    def test_normalise_passes_profile_payload(self) -> None:
        out = api.Api._normalise({"ok": True, "templates": [1],
                                  "errors": ["беда"], "clean": {"a": 1}})
        self.assertTrue(out["accepted"])
        self.assertEqual(out["templates"], [1])
        self.assertEqual(out["errors"], ["беда"])
        self.assertEqual(out["clean"], {"a": 1})


class RemovalContractTests(unittest.TestCase):
    """Аварийное выключение и удаление — синхронные действия белого списка."""

    def test_removal_actions_are_whitelisted(self) -> None:
        self.assertIn("disable_all", api.ACTIONS)
        self.assertIn("uninstall", api.ACTIONS)
        # Оба обработчика отвечают сразу (без job): в фоновых их быть не должно.
        self.assertNotIn("disable_all", api.JOB_ACTIONS)
        self.assertNotIn("uninstall", api.JOB_ACTIONS)

    def test_job_actions_are_actions(self) -> None:
        for name in api.JOB_ACTIONS:
            with self.subTest(name=name):
                self.assertIn(name, api.ACTIONS)


class ProfilesContractTests(unittest.TestCase):
    """Каталог профилей в фасаде: поля для карточек доходят до фронта."""

    def test_get_profiles_exposes_catalog_fields(self) -> None:
        payload = api.Api(_FakeApp()).get_profiles()
        items = payload["profiles"]
        self.assertEqual(len(items), 20)
        self.assertEqual(payload["enabled"], [])
        for item in items:
            for key in ("category", "vpn", "anticheat", "rf_status",
                        "vpn_note", "routes", "restart", "files", "status",
                        "enabled"):
                with self.subTest(profile=item["id"], key=key):
                    self.assertIn(key, item)
            self.assertIn(item["vpn"], {"no", "always", "session", "account"})


class WizardContractTests(unittest.TestCase):
    """Шаги нового мастера: действия в белом списке, задачи — только установка."""

    NAMES = ("wizard_install_all", "wizard_vpn_save", "wizard_transfer",
             "wizard_transfer_status", "wizard_reset")

    def test_wizard_actions_are_whitelisted(self) -> None:
        for name in self.NAMES:
            with self.subTest(name=name):
                self.assertIn(name, api.ACTIONS)

    def test_only_install_all_is_a_job(self) -> None:
        self.assertIn("wizard_install_all", api.JOB_ACTIONS)
        for name in self.NAMES:
            if name == "wizard_install_all":
                continue
            with self.subTest(name=name):
                self.assertNotIn(name, api.JOB_ACTIONS)

    def test_every_wizard_action_has_handler(self) -> None:
        instance = api.Api(_FakeApp())
        for name in self.NAMES:
            with self.subTest(name=name):
                self.assertIn(name, instance._handlers)

    def test_normalise_keeps_current_only_when_present(self) -> None:
        # Ключ ``current`` отдаёт только wizard_transfer_status; у прочих
        # действий он не появляется.
        self.assertNotIn("current", api.Api._normalise({"ok": True}))
        out = api.Api._normalise({"ok": True, "current": {"servers": 1}})
        self.assertEqual(out["current"], {"servers": 1})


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
