"""Тесты действий Api: белый список, сценарии/профили, отказы без исключений."""

from __future__ import annotations

import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import api, config, wizard  # noqa: E402


class FakeApp:
    def __init__(self, cfg: dict | None = None) -> None:
        self.cfg = dict(cfg if cfg is not None else config.DEFAULTS)
        self.status = {"zapret": {"running": False}}
        self.proxy = {"running": False}
        self.busy: dict = {}
        self.state: dict = {}
        self.servers: list = []
        self.health_report: dict = {}
        self.updates_report: dict = {}
        self.calls: list = []
        self.saved: list = []

    def save_config(self, cfg: dict) -> bool:
        self.saved.append(dict(cfg))
        return True

    def _record(self, name, *args):
        self.calls.append((name, *args))
        return True

    def set_proxy(self, value):
        return self._record("set_proxy", value)

    def restart_proxy(self):
        return self._record("restart_proxy")

    def restart_zapret(self):
        return self._record("restart_zapret")

    def set_zapret(self, value):
        return self._record("set_zapret", value)

    def set_tun_enabled(self, value):
        return self._record("set_tun_enabled", value)

    def set_droute_enabled(self, value):
        return self._record("set_droute_enabled", value)

    def set_telegram_mode(self, mode):
        return self._record("set_telegram_mode", mode)

    def set_youtube_via_vpn(self, value):
        return self._record("set_youtube_via_vpn", value)

    def set_autostart(self, value):
        return self._record("set_autostart", value)

    def set_quiet(self, value):
        return self._record("set_quiet", value)

    def apply_theme(self, mode):
        self.calls.append(("apply_theme", mode))

    def select_server(self, name):
        self.calls.append(("select_server", name))

    def pick_best_server(self):
        return self._record("pick_best_server")


def facade(app: FakeApp | None = None) -> tuple[api.Api, FakeApp]:
    app = app or FakeApp()
    return api.Api(app), app


def wait_job(instance: api.Api, job_id: str, timeout: float = 3.0) -> dict:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        snapshot = instance.jobs.get(job_id)
        if snapshot is not None and snapshot.get("done"):
            return snapshot
        time.sleep(0.01)
    raise AssertionError(f"задача {job_id} не завершилась")


class WhitelistTests(unittest.TestCase):
    def test_unknown_action_refused(self) -> None:
        result = facade()[0].action("rm -rf", {})
        self.assertFalse(result["accepted"])
        self.assertIsNone(result["job"])
        self.assertIn("неизвестное действие", result["error"])

    def test_all_whitelisted_handlers_exist(self) -> None:
        instance, _app = facade()
        self.assertEqual(set(api.ACTIONS), set(instance._handlers))

    def test_exception_inside_action_is_caught(self) -> None:
        instance, app = facade()

        def boom(value):
            raise RuntimeError("сломалось")

        app.set_proxy = boom
        result = instance.action("proxy_connect")
        self.assertFalse(result["accepted"])
        self.assertIn("RuntimeError", result["error"])
        self.assertIn("сломалось", result["error"])

    def test_method_false_means_busy(self) -> None:
        instance, app = facade()
        app.restart_zapret = lambda: False
        result = instance.action("zapret_restart")
        self.assertFalse(result["accepted"])
        self.assertEqual(result["error"], "занято")

    def test_fix_unknown(self) -> None:
        result = facade()[0].fix("no-such-fix")
        self.assertFalse(result["accepted"])

    def test_fix_disable_tun(self) -> None:
        instance, app = facade()
        result = instance.fix("disable_tun")
        self.assertTrue(result["accepted"])
        self.assertIn(("set_tun_enabled", False), app.calls)


class ScenarioTests(unittest.TestCase):
    def test_scenario_apply_writes_cfg_files_and_restarts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            cfg = dict(config.DEFAULTS)
            cfg["zapret_dir"] = directory
            instance, app = facade(FakeApp(cfg))
            result = instance.action("scenario_apply", {"id": "just"})
            self.assertTrue(result["accepted"], result)
            self.assertEqual(app.cfg["scenario_id"], "just")
            self.assertEqual(app.cfg["routing_mode"], "blocked")
            self.assertTrue(app.saved)
            utils = Path(directory) / "utils"
            youtube = utils / "youtube_ws.enabled"
            game = utils / "game_filter.enabled"
            self.assertTrue(youtube.is_file())
            self.assertTrue(game.is_file())
            self.assertIn("mode=ws-disorder",
                          youtube.read_text(encoding="utf-8"))
            self.assertIn("mode=disabled", game.read_text(encoding="utf-8"))
            self.assertTrue(result["job"])
            job = wait_job(instance, result["job"])
            self.assertTrue(job["ok"], job)
            self.assertIn(("restart_zapret",), app.calls)

    def test_scenario_max_uses_tun_and_skips_zapret(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            cfg = dict(config.DEFAULTS)
            cfg["zapret_dir"] = directory
            instance, app = facade(FakeApp(cfg))
            result = instance.action("scenario_apply", {"scenario": "max"})
            self.assertTrue(result["accepted"], result)
            wait_job(instance, result["job"])
            self.assertIn(("set_tun_enabled", True), app.calls)
            self.assertNotIn(("restart_zapret",), app.calls)

    def test_unknown_scenario(self) -> None:
        instance, app = facade()
        before = dict(app.cfg)
        result = instance.action("scenario_apply", {"id": "нет"})
        self.assertFalse(result["accepted"])
        self.assertEqual(app.cfg, before)
        self.assertFalse(app.saved)

    def test_preview_does_not_apply(self) -> None:
        instance, app = facade()
        before = dict(app.cfg)
        result = instance.action("scenario_preview", {"id": "games"})
        self.assertTrue(result["accepted"])
        self.assertEqual(app.cfg, before)
        self.assertIn("game_filter_mode", result["preview"]["changed"])
        self.assertEqual(result["preview"]["restart"], ["zapret"])

    def test_scenario_without_zapret_dir_still_saves(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg["zapret_dir"] = ""
        instance, app = facade(FakeApp(cfg))
        result = instance.action("scenario_apply", {"id": "streams"})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(app.cfg["scenario_id"], "streams")
        wait_job(instance, result["job"])
        self.assertIn(("restart_zapret",), app.calls)


class SettingsFileActionTests(unittest.TestCase):
    def test_youtube_ws_writes_file_and_restarts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            cfg = dict(config.DEFAULTS)
            cfg["zapret_dir"] = directory
            instance, app = facade(FakeApp(cfg))
            result = instance.action("set_youtube_ws", {"mode": "ws-fake"})
            self.assertTrue(result["accepted"], result)
            self.assertEqual(app.cfg["youtube_ws_mode"], "ws-fake")
            path = Path(directory) / "utils" / "youtube_ws.enabled"
            self.assertIn("mode=ws-fake", path.read_text(encoding="utf-8"))
            job = wait_job(instance, result["job"])
            self.assertTrue(job["ok"], job)
            self.assertIn(("restart_zapret",), app.calls)

    def test_youtube_ws_same_mode_is_noop(self) -> None:
        instance, app = facade()
        before = dict(app.cfg)
        result = instance.action(
            "set_youtube_ws", {"mode": app.cfg["youtube_ws_mode"]})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(app.cfg, before)
        self.assertFalse(result["job"])

    def test_youtube_ws_rewrites_when_file_differs(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg["zapret_dir"] = r"C:\Zapret"
        cfg["youtube_ws_mode"] = "ws-fake"
        instance, app = facade(FakeApp(cfg))
        with mock.patch.object(
                api.config, "youtube_ws_status",
                return_value={"mode": "ws-disorder", "file": "", "present": True}), \
                mock.patch.object(api.config, "set_youtube_ws",
                                  return_value=True) as write:
            result = instance.action("set_youtube_ws", {"mode": "ws-fake"})
            self.assertTrue(result["accepted"], result)
            write.assert_called_once_with(r"C:\Zapret", "ws-fake")
            self.assertTrue(result["job"])
            wait_job(instance, result["job"])
        self.assertIn(("restart_zapret",), app.calls)

    def test_youtube_ws_noop_when_file_matches(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg["zapret_dir"] = r"C:\Zapret"
        cfg["youtube_ws_mode"] = "ws-fake"
        instance, app = facade(FakeApp(cfg))
        with mock.patch.object(
                api.config, "youtube_ws_status",
                return_value={"mode": "ws-fake", "file": "", "present": True}), \
                mock.patch.object(api.config, "set_youtube_ws") as write:
            result = instance.action("set_youtube_ws", {"mode": "ws-fake"})
        self.assertTrue(result["accepted"], result)
        self.assertFalse(result["job"])
        write.assert_not_called()
        self.assertFalse(app.saved)

    def test_game_filter_rejects_bad_ranges(self) -> None:
        instance, app = facade()
        before = dict(app.cfg)
        for bad in ("abc", "1-", "--", "0-70000"):
            with self.subTest(tcp=bad):
                result = instance.action(
                    "set_game_filter", {"mode": "all", "tcp": bad})
                self.assertFalse(result["accepted"])
                self.assertIn("TCP", result["error"])
        self.assertEqual(app.cfg, before)

    def test_game_filter_writes_ranges(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            cfg = dict(config.DEFAULTS)
            cfg["zapret_dir"] = directory
            instance, app = facade(FakeApp(cfg))
            result = instance.action("set_game_filter", {
                "mode": "all", "tcp": "27000-27100", "udp": "27015"})
            self.assertTrue(result["accepted"], result)
            text = (Path(directory) / "utils"
                    / "game_filter.enabled").read_text(encoding="utf-8")
            self.assertIn("mode=all", text)
            self.assertIn("tcp=27000-27100", text)
            self.assertIn("udp=27015", text)
            wait_job(instance, result["job"])

    def test_game_filter_empty_resets_to_default(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            cfg = dict(config.DEFAULTS)
            cfg["zapret_dir"] = directory
            cfg["game_filter_mode"] = "all"
            cfg["game_filter_tcp"] = "2000-3000"
            cfg["game_filter_udp"] = "4000"
            utils = Path(directory) / "utils"
            utils.mkdir()
            (utils / "game_filter.enabled").write_text(
                "mode=all\ntcp=2000-3000\nudp=4000\n", encoding="utf-8")
            instance, app = facade(FakeApp(cfg))
            result = instance.action(
                "set_game_filter", {"mode": "all", "tcp": "", "udp": ""})
            self.assertTrue(result["accepted"], result)
            self.assertEqual(app.cfg["game_filter_tcp"], "")
            self.assertEqual(app.cfg["game_filter_udp"], "")
            text = (utils / "game_filter.enabled").read_text(encoding="utf-8")
            self.assertIn("tcp=1024-65535", text)
            self.assertIn("udp=1024-65535", text)
            wait_job(instance, result["job"])


class WizardInstallTests(unittest.TestCase):
    """``wizard_install``: старая 1.x обновляется через ``update_zapret``."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-wiz-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))
        root = Path(self._tmp.name)
        self.zapret = root / "zapret"
        (self.zapret / "bin").mkdir(parents=True)
        (self.zapret / "bin" / "winws.exe").write_bytes(b"MZ")
        (self.zapret / "general.bat").write_text(
            "@echo off\n", encoding="utf-8")
        self.tgws = root / "tgws" / "TgWsProxy_windows.exe"
        self.tgws.parent.mkdir(parents=True)
        self.tgws.write_bytes(b"MZ")
        cfg = dict(config.DEFAULTS)
        cfg["zapret_dir"] = str(self.zapret)
        cfg["tgws_exe"] = str(self.tgws)
        self.instance, self.app = facade(FakeApp(cfg))
        self.app.state = {"wizard": {"step": "components"}}

    def run_install(self, update_result: dict):
        with mock.patch.object(
                api.components, "zapret_state",
                return_value={"update_available": None}), \
                mock.patch.object(api.components, "update_zapret",
                                  return_value=update_result) as update, \
                mock.patch.object(api.components,
                                  "install_zapret") as install:
            result = self.instance.action("wizard_install")
            self.assertTrue(result["accepted"], result)
            job = wait_job(self.instance, result["job"])
        return job, update, install

    def test_v1_existing_dir_updates_instead_of_install(self) -> None:
        job, update, install = self.run_install({
            "ok": True, "core": "v2", "dir": str(self.zapret),
            "strategy": "general.bat", "error": ""})

        self.assertTrue(job["ok"], job)
        update.assert_called_once()
        install.assert_not_called()
        self.assertEqual(self.app.cfg["zapret_bat"], "general.bat")

    def test_failed_update_keeps_step(self) -> None:
        job, update, install = self.run_install({
            "ok": False, "core": "v1", "dir": str(self.zapret),
            "strategy": "", "error": "служба zapret не запустилась"})

        self.assertFalse(job["ok"])
        update.assert_called_once()
        install.assert_not_called()
        raw = str((self.app.state.get("wizard") or {}).get("step") or "")
        self.assertEqual(raw, "failed:components")
        self.assertEqual(wizard.Wizard.load(self.app.state).current_step(),
                         "components")


class WizardNextBackTests(unittest.TestCase):
    """``wizard_next``/``wizard_back``: «Далее» без установки и «Назад»."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-wiznav-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))

    def test_next_requires_zapret(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "components"}}
        with mock.patch.object(api.components, "installed", return_value={}):
            result = instance.action("wizard_next")
        self.assertFalse(result["accepted"], result)
        self.assertIn("zapret", result["error"])
        self.assertEqual(wizard.Wizard.load(app.state).current_step(),
                         "components")

    def test_next_advances_when_installed(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "components"}}
        state = {"installed": True, "core": "v2", "tag": "2.0.0",
                 "latest": "2.0.0", "update_available": False}
        with mock.patch.object(api.components, "installed",
                               return_value={"zapret": True,
                                             "zapret_core": "v2"}), \
                mock.patch.object(api.components, "zapret_state",
                                  return_value=state):
            result = instance.action("wizard_next")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(wizard.Wizard.load(app.state).current_step(),
                         "strategy")
        self.assertEqual(result["result"]["step"], "strategy")

    def test_next_allows_strategy_refuses_autostart(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "strategy"}}
        result = instance.action("wizard_next")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(wizard.Wizard.load(app.state).current_step(),
                         "verify")

        app.state = {"wizard": {"step": "autostart"}}
        result = instance.action("wizard_next")
        self.assertFalse(result["accepted"], result)
        self.assertIn("Далее", result["error"])

    def test_next_from_strategy_to_verify(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "strategy"}}
        result = instance.action("wizard_next")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["result"]["step"], "verify")

    def test_next_from_verify_to_autostart(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "verify"}}
        result = instance.action("wizard_next")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(wizard.Wizard.load(app.state).current_step(),
                         "autostart")
        self.assertEqual(result["result"]["step"], "autostart")

    def test_next_refused_after_failed_step(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "failed:verify"}}
        with mock.patch.object(api.components, "installed",
                               return_value={"zapret": True}):
            result = instance.action("wizard_next")
        self.assertFalse(result["accepted"], result)
        self.assertIn("ошибкой", result["error"])
        self.assertEqual(wizard.Wizard.load(app.state).current_step(),
                         "verify")

    def test_back_returns_to_components(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "strategy"}}
        with mock.patch.object(api.components, "installed",
                               return_value={"zapret": True, "tgws": True,
                                             "zapret_core": "v2"}), \
                mock.patch.object(api.components, "zapret_state",
                                  return_value={"update_available": False}):
            result = instance.action("wizard_back")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(wizard.Wizard.load(app.state).current_step(),
                         "components")

    def test_back_refused_on_first_step(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "components"}}
        result = instance.action("wizard_back")
        self.assertFalse(result["accepted"], result)
        self.assertIn("первый", result["error"])


class ArgsSanitizerTests(unittest.TestCase):
    def test_timeout_and_limit_clamped(self) -> None:
        clean = api._sanitize_args({"timeout": 0, "limit": 9999})
        self.assertEqual(clean, {"timeout": 1, "limit": 500})

    def test_junk_and_none_dropped(self) -> None:
        clean = api._sanitize_args({
            "timeout": "abc", "limit": None, "target": "example.org",
            "mode": None, "tcp": ""})
        self.assertEqual(clean, {"target": "example.org", "tcp": ""})

    def test_numeric_strings_accepted(self) -> None:
        clean = api._sanitize_args({"timeout": "7", "limit": "20"})
        self.assertEqual(clean, {"timeout": 7, "limit": 20})

    def test_check_target_gets_clamped_timeout(self) -> None:
        instance, _app = facade()
        with mock.patch.object(
                api.strategy, "probe_url",
                return_value={"ok": True}) as probe:
            result = instance.action(
                "check_target", {"target": "example.org", "timeout": 9999})
            self.assertTrue(result["accepted"], result)
            wait_job(instance, result["job"])
        self.assertEqual(probe.call_args.kwargs["timeout"], 30)


class StrategyActionTests(unittest.TestCase):
    def test_parent_traversal_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            cfg = dict(config.DEFAULTS)
            cfg["zapret_dir"] = directory
            instance, app = facade(FakeApp(cfg))

            def should_not_run(name):
                raise AssertionError("set_strategy не должен вызываться")

            app.set_strategy = should_not_run
            result = instance.action(
                "set_strategy", {"name": r"..\..\evil.bat"})
            self.assertFalse(result["accepted"])
            self.assertIn("вне папки zapret", result["error"])


class ProfileTests(unittest.TestCase):
    def test_profile_apply_and_remove(self) -> None:
        # Discord маршрутов не пишет (path=zapret): берём Twitch с proxy-доменами.
        instance, app = facade()
        applied = instance.action("profile_apply", {"id": "twitch"})
        self.assertTrue(applied["accepted"], applied)
        self.assertIn("twitch", app.cfg["profiles"])
        self.assertEqual(app.cfg["xray_routes"].get("twitch.tv"), "proxy")
        wait_job(instance, applied["job"])
        self.assertIn(("restart_zapret",), app.calls)

        removed = instance.action("profile_remove", {"id": "twitch"})
        self.assertTrue(removed["accepted"], removed)
        self.assertNotIn("twitch", app.cfg["profiles"])
        self.assertNotIn("twitch.tv", app.cfg["xray_routes"])
        wait_job(instance, removed["job"])
        self.assertEqual(app.calls.count(("restart_zapret",)), 2)

    def test_discord_profile_adds_no_proxy_routes(self) -> None:
        # Новое поведение: при discord_via="zapret" профиль Discord не
        # добавляет proxy-маршруты — домены остаются под zapret.
        cfg = dict(config.DEFAULTS)
        cfg["discord_via"] = "zapret"
        instance, app = facade(FakeApp(cfg))
        before = dict(app.cfg.get("xray_routes") or {})
        applied = instance.action("profile_apply", {"id": "discord"})
        self.assertTrue(applied["accepted"], applied)
        self.assertIn("discord", app.cfg["profiles"])
        self.assertEqual(app.cfg["xray_routes"], before)
        self.assertNotIn("discord.com", app.cfg["xray_routes"])
        if applied["job"]:
            wait_job(instance, applied["job"])

    def test_unknown_profile(self) -> None:
        instance, app = facade()
        result = instance.action("profile_apply", {"id": "нет"})
        self.assertFalse(result["accepted"])
        self.assertIn("неизвестный профиль", result["error"])


class SimpleActionTests(unittest.TestCase):
    def test_tun_set(self) -> None:
        instance, app = facade()
        result = instance.action("tun_set", {"enabled": True})
        self.assertTrue(result["accepted"])
        self.assertIn(("set_tun_enabled", True), app.calls)

    def test_proxy_actions(self) -> None:
        instance, app = facade()
        self.assertTrue(instance.action("proxy_connect")["accepted"])
        self.assertTrue(instance.action("proxy_disconnect")["accepted"])
        self.assertIn(("set_proxy", True), app.calls)
        self.assertIn(("set_proxy", False), app.calls)

    def test_set_theme(self) -> None:
        instance, app = facade()
        result = instance.action("set_theme", {"mode": "dark"})
        self.assertTrue(result["accepted"])
        self.assertEqual(app.cfg["theme_mode"], "dark")
        self.assertIn(("apply_theme", "dark"), app.calls)

    def test_set_system_proxy_saves_without_running_proxy(self) -> None:
        instance, app = facade()
        result = instance.action("set_system_proxy", {"value": False})
        self.assertTrue(result["accepted"])
        self.assertFalse(app.cfg["xray_system_proxy"])
        self.assertTrue(app.saved)

    def test_select_server_requires_name(self) -> None:
        instance, _app = facade()
        result = instance.action("select_server", {})
        self.assertFalse(result["accepted"])

    def test_export_settings(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory) / "export.json"
            instance, _app = facade()
            result = instance.action("export_settings", {"path": str(target)})
            self.assertTrue(result["accepted"], result)
            self.assertTrue(target.is_file())

    def test_import_settings_path_required(self) -> None:
        instance, _app = facade()
        result = instance.action("import_settings", {})
        self.assertFalse(result["accepted"])

    def test_import_settings_reloads_cfg(self) -> None:
        facade_instance, app = facade()
        fresh = dict(config.DEFAULTS)
        fresh["theme_mode"] = "light"
        # Импорт пишет настоящий config.json — в тесте подменяем сам модуль.
        with mock.patch.object(api.transfer, "import_settings",
                               return_value={"ok": True,
                                             "applied": ["theme_mode"]}), \
                mock.patch.object(api.config, "load_config", return_value=fresh):
            result = facade_instance.action("import_settings",
                                            {"path": "C:/tmp/import.json"})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(app.cfg["theme_mode"], "light")


if __name__ == "__main__":
    unittest.main()
