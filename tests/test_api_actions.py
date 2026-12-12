"""Тесты действий Api: белый список, сценарии/профили, отказы без исключений."""

from __future__ import annotations

import json
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import api, app_update, config, self_update, wizard  # noqa: E402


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
        self.pick_result: dict = {}
        self._servers_loading = False
        # Как в TrayApp: конфиг публикуется под общим замком.
        self._cfg_lock = threading.RLock()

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


class DiskApp(FakeApp):
    """Приложение без ``save_config``: запись идёт через ``config.save_config``."""

    save_config = None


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

    #: Все компоненты на месте: иначе шаг «components» не пропустит дальше.
    COMPONENTS = [
        {"id": "zapret", "installed": True},
        {"id": "tgws", "installed": True},
        {"id": "xray", "installed": True},
    ]

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-wiznav-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))

    def test_next_requires_components(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "components"}}
        with mock.patch.object(api.components_auto, "status",
                              return_value=[{"id": "zapret",
                                             "installed": False}]):
            result = instance.action("wizard_next")
        self.assertFalse(result["accepted"], result)
        self.assertIn("zapret", result["error"])
        self.assertEqual(wizard.Wizard.load(app.state).current_step(),
                         "components")

    def test_next_from_components_goes_to_vpn(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "components"}}
        with mock.patch.object(api.components_auto, "status",
                               return_value=self.COMPONENTS), \
                mock.patch.object(api.components, "installed",
                                  return_value={"zapret": True,
                                                "zapret_core": "v2"}):
            result = instance.action("wizard_next")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(wizard.Wizard.load(app.state).current_step(), "vpn")
        self.assertEqual(result["result"]["step"], "vpn")

    def test_next_vpn_needs_servers_or_skip(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "vpn"}}
        result = instance.action("wizard_next")
        self.assertFalse(result["accepted"], result)
        self.assertIn("сервер", result["error"])
        self.assertEqual(wizard.Wizard.load(app.state).current_step(), "vpn")

        cfg = dict(config.DEFAULTS)
        cfg["xray_subscription"] = "https://sub.example.com/api/abc"
        instance, app = facade(FakeApp(cfg))
        app.state = {"wizard": {"step": "vpn"}}
        result = instance.action("wizard_next")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(wizard.Wizard.load(app.state).current_step(),
                         "telegram")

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

    def test_back_from_vpn_to_components(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "vpn"}}
        result = instance.action("wizard_back")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(wizard.Wizard.load(app.state).current_step(),
                         "components")

    def test_back_refused_on_transfer(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "transfer"}}
        result = instance.action("wizard_back")
        self.assertFalse(result["accepted"], result)
        self.assertIn("первый", result["error"])


class WizardTransferStatusTests(unittest.TestCase):
    """``wizard_transfer_status``: только смотрит файлы, ничего не копирует."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-wiztr-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        self.root = Path(self._tmp.name)
        config.set_config_dir(self.root / "config")
        self.local = self.root / "local"
        self.local.mkdir()
        patcher = mock.patch.dict("os.environ",
                                  {"LOCALAPPDATA": str(self.local)})
        patcher.start()
        self.addCleanup(patcher.stop)

    def test_legacy_config_in_localappdata(self) -> None:
        legacy = self.local / config.APP_NAME
        legacy.mkdir()
        (legacy / "config.json").write_text("{}", encoding="utf-8")
        instance, _app = facade()
        result = instance.action("wizard_transfer_status")
        self.assertTrue(result["accepted"], result)
        self.assertIs(result["legacy_found"], True)
        self.assertEqual(result["legacy_path"],
                         str(legacy / "config.json"))
        self.assertIs(result["has_settings"], False)

    def test_no_legacy_settings(self) -> None:
        instance, _app = facade()
        result = instance.action("wizard_transfer_status")
        self.assertTrue(result["accepted"], result)
        self.assertIs(result["legacy_found"], False)
        self.assertIsNone(result["legacy_path"])

    def test_own_state_is_not_legacy(self) -> None:
        # Приложение пишет state.json (кэш проверок) ещё до мастера, без
        # ключа wizard. Это собственный файл, а не настройки прежней установки.
        config.save_state({"checked": 1.0, "items": []})
        instance, _app = facade()
        result = instance.action("wizard_transfer_status")
        self.assertTrue(result["accepted"], result)
        self.assertIs(result["legacy_found"], False)
        self.assertIsNone(result["legacy_path"])

    def test_current_settings_are_reported(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg["xray_links"] = [VpnActionTests.vless("de.example.com", "DE")]
        instance, _app = facade(FakeApp(cfg))
        result = instance.action("wizard_transfer_status")
        self.assertTrue(result["accepted"], result)
        self.assertIs(result["has_settings"], True)
        self.assertEqual(result["current"]["servers"], 1)


class WizardTransferTests(unittest.TestCase):
    """``wizard_transfer``: ``keep`` — без изменений, ``reset`` — с бэкапом."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-wizreset-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        self.root = Path(self._tmp.name)
        config.set_config_dir(self.root)

    def test_keep_changes_nothing(self) -> None:
        cfg = dict(config.DEFAULTS)
        instance, app = facade(FakeApp(cfg))
        before = dict(app.cfg)
        result = instance.action("wizard_transfer", {"mode": "keep"})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["backup"], "")
        self.assertEqual(app.cfg, before)
        self.assertFalse(app.saved)

    def test_reset_writes_backup_and_defaults(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg["xray_subscription"] = "https://sub.example.com/api/abc"
        config.save_config(cfg)
        instance, app = facade(FakeApp(cfg))
        result = instance.action("wizard_transfer", {"mode": "reset"})
        self.assertTrue(result["accepted"], result)
        # Путь от ``config.CONFIG_FILE`` уже развёрнут (длинная форма), а
        # ``self.root`` из tempfile — короткая: сравниваем развёрнутыми.
        backup = Path(result["backup"]).resolve()
        self.assertTrue(backup.is_file(), result)
        self.assertEqual(backup.parent, self.root.resolve())
        self.assertTrue(backup.name.startswith("config.json.bak-"))
        # Копий может быть две: вторая — от нормализации при чтении снимка
        # после сброса; проверяем, что копия сброса среди них есть.
        self.assertIn(backup, [item.resolve()
                               for item in self.root.glob("config.json.bak-*")])
        self.assertEqual(app.cfg, config.DEFAULTS)
        # На диске лежит не сырой DEFAULTS, а нормализованный ``load_config()``:
        # сверяем ключи, которые мастер обязан сбросить.
        stored = json.loads(config.CONFIG_FILE.read_text(encoding="utf-8"))
        expected_routes = {domain.removeprefix("*."): "direct"
                           for domain in config.DEFAULTS["xray_direct_domains"]}
        self.assertEqual(stored.get("xray_subscription"), "")
        self.assertEqual(stored.get("xray_links"), [])
        self.assertEqual(stored.get("xray_routes"), expected_routes)
        self.assertEqual(stored.get("profile_routes"), {})
        self.assertEqual(stored.get("custom_profiles") or [], [])

    def test_bad_mode_refused(self) -> None:
        instance, _app = facade()
        result = instance.action("wizard_transfer", {"mode": "delete"})
        self.assertFalse(result["accepted"], result)
        self.assertIn("keep", result["error"])


class WizardVpnSaveTests(unittest.TestCase):
    """``wizard_vpn_save``: проверка вставки и запись в конфиг."""

    def test_valid_link_saved(self) -> None:
        instance, app = facade()
        link = VpnActionTests.vless("de.example.com", "DE")
        result = instance.action("wizard_vpn_save", {"text": link})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(app.cfg["xray_links"], [link])
        self.assertGreaterEqual(result["links_count"], 1)
        self.assertEqual(result["servers"], 1)

    def test_junk_refused(self) -> None:
        instance, app = facade()
        before = dict(app.cfg)
        result = instance.action("wizard_vpn_save", {"text": "мусор"})
        self.assertFalse(result["accepted"], result)
        self.assertTrue(result["error"])
        self.assertEqual(app.cfg, before)
        self.assertFalse(app.saved)

    def test_saved_vpn_opens_next(self) -> None:
        # После сохранения «Далее» активна: готовность шага считается по
        # новому конфигу, а не по прежнему снимку статуса.
        instance, app = facade()
        app.state = {"wizard": {"step": "vpn"}}
        link = VpnActionTests.vless("de.example.com", "DE")
        result = instance.action("wizard_vpn_save", {"text": link})
        self.assertTrue(result["accepted"], result)
        with mock.patch.object(api.components_auto, "status",
                               return_value=[]), \
                mock.patch.object(api.components, "installed",
                                  return_value={}):
            status = instance.wizard_status()
        self.assertTrue(status["can_next"], status)
        self.assertEqual(status["step"], "vpn")


class WizardComponentsContractTests(unittest.TestCase):
    """``wizard_status.components``: одна структура для таблицы и «Далее»."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-wizcmp-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))

    @staticmethod
    def row(name: str, installed: bool, version: str = "",
            latest: str | None = None,
            update: bool | None = None) -> dict:
        return {"id": name, "title": api.components_auto.TITLES[name],
                "installed": installed, "version": version,
                "latest": latest, "update_available": update}

    def status(self, rows: list[dict], installed: dict) -> dict:
        instance, app = facade()
        app.state = {"wizard": {"step": "components"}}
        with mock.patch.object(api.components_auto, "status",
                               return_value=rows), \
                mock.patch.object(api.components, "installed",
                                  return_value=installed):
            return instance.wizard_status()

    def test_all_installed_is_ready_and_shown(self) -> None:
        rows = [self.row("zapret", True, "2.0.0", "2.0.9", True),
                self.row("tgws", True, "1.0.0", "1.0.0", False),
                self.row("xray", True, "25.1.0", "25.1.0", False)]
        data = self.status(rows, {"zapret": True, "tgws": True,
                                  "zapret_core": "v2"})
        comps = data["components"]
        self.assertTrue(comps["zapret"]["installed"])
        self.assertEqual(comps["zapret"]["core"], "v2")
        self.assertEqual(comps["zapret"]["version"], "2.0.0")
        self.assertEqual(comps["zapret"]["latest"], "2.0.9")
        self.assertTrue(comps["zapret"]["update_available"])
        self.assertEqual(comps["tgws"],
                         {"installed": True, "version": "1.0.0",
                          "latest": "1.0.0", "update_available": False})
        self.assertTrue(comps["xray"]["installed"])
        self.assertTrue(data["can_next"], data)
        # Алиас прежнего плоского вида оставлен, но помечен deprecated.
        self.assertEqual(data["components_legacy"],
                         {"zapret": True, "core": "v2", "tgws": True})

    def test_missing_one_is_not_ready_and_names_it(self) -> None:
        rows = [self.row("zapret", True, "2.0.0", "2.0.0", False),
                self.row("tgws", True, "1.0.0", "1.0.0", False),
                self.row("xray", False)]
        data = self.status(rows, {"zapret": True, "tgws": True,
                                  "zapret_core": "v2"})
        self.assertTrue(data["components"]["zapret"]["installed"])
        self.assertTrue(data["components"]["tgws"]["installed"])
        self.assertFalse(data["components"]["xray"]["installed"])
        self.assertFalse(data["can_next"], data)
        self.assertIn("ядро Xray", data["reason"])

    def test_old_core_is_not_ready(self) -> None:
        rows = [self.row("zapret", True, "1.10.4", "2.0.0", True),
                self.row("tgws", True, "1.0.0", "1.0.0", False),
                self.row("xray", True, "25.1.0", "25.1.0", False)]
        data = self.status(rows, {"zapret": True, "tgws": True,
                                  "zapret_core": "v1"})
        self.assertEqual(data["components"]["zapret"]["core"], "v1")
        self.assertFalse(data["can_next"], data)
        self.assertIn("2.0", data["reason"])


class WizardVerifyTests(unittest.TestCase):
    """``wizard_test``: результат виден, шаг сам не двигается."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-wizver-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))

    @staticmethod
    def item(name: str, state: str, ms: int = 1000) -> dict:
        return {"id": name, "state": state, "detail": f"{name}: {state}",
                "ms": ms}

    def run_verify(self, items: list[dict], streams: dict):
        instance, app = facade()
        app.state = {"wizard": {"step": "verify"}}
        report = {"items": items, "verdict": "ok"}
        with mock.patch.object(api.health, "collect",
                               return_value=report), \
                mock.patch.object(api.health, "probe_streams",
                                  return_value=streams):
            result = instance.action("wizard_test")
            self.assertTrue(result["accepted"], result)
            job = wait_job(instance, result["job"])
        return job, app, instance

    def test_all_ok_shows_three_services(self) -> None:
        job, app, instance = self.run_verify(
            [self.item("youtube", "ok"), self.item("discord", "ok"),
             self.item("telegram", "ok")],
            {"youtube": True, "discord": True})
        self.assertTrue(job["ok"], job)
        services = job["result"]["services"]
        self.assertEqual([row["state"] for row in services],
                         ["ok", "ok", "ok"])
        self.assertEqual([row["title"] for row in services],
                         ["YouTube", "Discord", "Telegram"])
        self.assertTrue(all(row["ms"] > 0 for row in services))
        raw = str((app.state.get("wizard") or {}).get("step") or "")
        self.assertEqual(raw, "verify")
        self.assertEqual(
            wizard.Wizard.load(app.state).data["results"]["verify"]
            ["services"][0]["state"], "ok")
        self.assertTrue(instance.wizard_status()["can_next"])

    def test_partial_failure_shows_hint(self) -> None:
        job, app, _instance = self.run_verify(
            [self.item("youtube", "ok"), self.item("discord", "bad"),
             self.item("telegram", "ok")],
            {"youtube": True, "discord": False})
        services = job["result"]["services"]
        discord = next(row for row in services if row["id"] == "discord")
        self.assertEqual(discord["state"], "fail")
        self.assertIn("Discord", discord["hint"])
        self.assertEqual(str((app.state.get("wizard") or {}).get("step")),
                         "verify")

    def test_full_failure_does_not_advance(self) -> None:
        job, app, instance = self.run_verify(
            [self.item("youtube", "bad"), self.item("discord", "bad"),
             self.item("telegram", "bad")],
            {"youtube": False, "discord": False})
        self.assertEqual([row["state"] for row in job["result"]["services"]],
                         ["fail", "fail", "fail"])
        self.assertEqual(
            wizard.Wizard.load(app.state).current_step(), "verify")
        # Шаг закрывается только явным «Далее».
        result = instance.action("wizard_next")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(
            wizard.Wizard.load(app.state).current_step(), "autostart")


class WizardTransferImportTests(unittest.TestCase):
    """``wizard_transfer``: ``import`` копирует найденное и делает бэкап."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-wizimp-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        self.root = Path(self._tmp.name)
        config.set_config_dir(self.root / "config")
        self.local = self.root / "local"
        (self.local / config.APP_NAME).mkdir(parents=True)
        patcher = mock.patch.dict("os.environ",
                                  {"LOCALAPPDATA": str(self.local)})
        patcher.start()
        self.addCleanup(patcher.stop)

    def write_legacy(self, payload) -> Path:
        target = self.local / config.APP_NAME / "config.json"
        text = payload if isinstance(payload, str) else json.dumps(payload)
        target.write_text(text, encoding="utf-8")
        return target

    def test_import_copies_servers_routes_and_backup(self) -> None:
        link1 = VpnActionTests.vless("de.example.com", "DE")
        link2 = VpnActionTests.vless("fi.example.com", "FI")
        legacy = {
            "xray_links": [link1, link2],
            "xray_subscription": "https://sub.example.com/api/abc",
            "profiles": ["discord"],
            "profile_routes": {"discord": {"route": "proxy"}},
            "xray_routes": {"youtube.com": "proxy", "example.org": "direct"},
            "zapret_dir": r"C:\zapret",
        }
        self.write_legacy(legacy)
        current = dict(config.DEFAULTS)
        current["theme_mode"] = "dark"
        config.save_config(current)
        instance, app = facade(FakeApp(current))

        result = instance.action("wizard_transfer", {"mode": "import"})
        self.assertTrue(result["accepted"], result)
        self.assertTrue(result["applied"])
        self.assertEqual(result["imported"],
                         {"servers": 2, "subscription": True, "profiles": 1,
                          "zapret_dir": r"C:\zapret", "routes": 2})
        self.assertEqual(app.cfg["xray_links"], [link1, link2])
        self.assertEqual(app.cfg["xray_subscription"],
                         "https://sub.example.com/api/abc")
        self.assertEqual(app.cfg["profiles"], ["discord"])
        self.assertEqual(app.cfg["profile_routes"],
                         {"discord": {"route": "proxy"}})
        self.assertEqual(app.cfg["xray_routes"],
                         {"youtube.com": "proxy", "example.org": "direct"})
        backup = Path(result["backup"]).resolve()
        self.assertTrue(backup.is_file(), result)
        self.assertTrue(backup.name.startswith("config.json.bak-"))

    def test_broken_source_refused_without_changes(self) -> None:
        self.write_legacy("{это не json")
        instance, app = facade()
        before = dict(app.cfg)
        result = instance.action("wizard_transfer", {"mode": "import"})
        self.assertFalse(result["accepted"], result)
        self.assertIn("JSON", result["error"])
        self.assertEqual(app.cfg, before)
        self.assertFalse(app.saved)

    def test_status_shows_summary_before_apply(self) -> None:
        self.write_legacy({"xray_links": ["vless://one"],
                           "xray_subscription": "https://sub.example.com/x",
                           "profiles": ["discord", "obs"],
                           "xray_routes": {"youtube.com": "proxy"}})
        instance, _app = facade()
        result = instance.action("wizard_transfer_status")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["legacy"],
                         {"servers": 1, "subscription": True,
                          "profiles": 2, "zapret_dir": None, "routes": 1})

    def test_import_without_legacy_refused(self) -> None:
        instance, app = facade()
        before = dict(app.cfg)
        result = instance.action("wizard_transfer", {"mode": "import"})
        self.assertFalse(result["accepted"], result)
        self.assertIn("не найдены", result["error"])
        self.assertEqual(app.cfg, before)


class WizardInstallAllTests(unittest.TestCase):
    """``wizard_install_all``: доустановка и обновление одной задачей."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-wizall-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))

    def test_ensure_and_update_job_reports_installed_updated(self) -> None:
        instance, _app = facade()
        ensured = {"ok": True, "results": [
            {"id": "tgws", "action": "installed", "ok": True},
            {"id": "zapret", "action": "current", "ok": True}]}
        updated = {"ok": True, "results": [
            {"id": "xray", "action": "updated", "ok": True}]}
        with mock.patch.object(api.components_auto, "ensure",
                               return_value=ensured) as ensure, \
                mock.patch.object(api.components_auto, "update",
                                  return_value=updated) as update:
            result = instance.action("wizard_install_all")
            self.assertTrue(result["accepted"], result)
            job = wait_job(instance, result["job"])
        ensure.assert_called_once()
        update.assert_called_once()
        self.assertTrue(job["ok"], job)
        payload = job["result"]
        self.assertEqual(payload["installed"], ["tgws"])
        self.assertEqual(payload["updated"], ["xray"])
        self.assertEqual(payload["error"], "")

    def test_failed_component_reported(self) -> None:
        instance, _app = facade()
        ensured = {"ok": True, "results": []}
        updated = {"ok": False, "results": [
            {"id": "zapret", "action": "failed", "ok": False}]}
        with mock.patch.object(api.components_auto, "ensure",
                               return_value=ensured), \
                mock.patch.object(api.components_auto, "update",
                                  return_value=updated):
            result = instance.action("wizard_install_all")
            job = wait_job(instance, result["job"])
        self.assertFalse(job["ok"], job)
        self.assertIn("zapret", job["result"]["error"])


class WizardResetTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-wizrs-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))

    def test_reset_returns_to_transfer(self) -> None:
        instance, app = facade()
        app.state = {"wizard": {"step": "verify", "skipped": ["telegram"],
                                "results": {"vpn": 1}}}
        result = instance.action("wizard_reset")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["result"]["step"], "transfer")
        self.assertFalse(result["result"]["can_back"])
        state = wizard.Wizard.load(app.state)
        self.assertEqual(state.current_step(), "transfer")
        self.assertEqual(state.data["results"], {})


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


class CustomProfileApiTests(unittest.TestCase):
    def test_templates_list(self) -> None:
        instance, _app = facade()
        result = instance.action("profile_templates")
        self.assertTrue(result["accepted"], result)
        self.assertEqual(len(result["templates"]), 10)
        self.assertTrue(any(item["id"] == "valorant"
                            for item in result["templates"]))

    def test_create_from_template_apply_and_delete(self) -> None:
        instance, app = facade()
        made = instance.action("profile_from_template",
                               {"template": "valorant"})
        self.assertTrue(made["accepted"], made)
        profile = made["value"]
        self.assertTrue(profile["id"].startswith("custom-"))
        self.assertEqual(len(app.cfg["custom_profiles"]), 1)
        self.assertTrue(app.saved)

        applied = instance.action("profile_apply", {"id": profile["id"]})
        self.assertTrue(applied["accepted"], applied)
        self.assertEqual(app.cfg["xray_routes"]["riotgames.com"], "proxy")
        wait_job(instance, applied["job"])

        deleted = instance.action("profile_delete", {"id": profile["id"]})
        self.assertTrue(deleted["accepted"], deleted)
        self.assertEqual(app.cfg["custom_profiles"], [])
        self.assertNotIn("riotgames.com", app.cfg["xray_routes"])
        if deleted["job"]:
            wait_job(instance, deleted["job"])

    def test_create_update_remove_custom_profile(self) -> None:
        instance, app = facade()
        made = instance.action("profile_create", {
            "title": "Своё", "path": "direct", "domains": ["example.com"],
            "ports": {"tcp": ["443"]}})
        self.assertTrue(made["accepted"], made)
        profile_id = made["value"]["id"]

        updated = instance.action("profile_update", {
            "id": profile_id, "title": "Новое имя"})
        self.assertTrue(updated["accepted"], updated)
        self.assertEqual(updated["value"]["title"], "Новое имя")

        applied = instance.action("profile_apply", {"id": profile_id})
        self.assertTrue(applied["accepted"], applied)
        self.assertEqual(app.cfg["xray_routes"]["example.com"], "direct")

        removed = instance.action("profile_remove", {"id": profile_id})
        self.assertTrue(removed["accepted"], removed)
        self.assertNotIn("example.com", app.cfg["xray_routes"])
        self.assertEqual(len(app.cfg["custom_profiles"]), 1)

    def test_create_rejects_bad_domain(self) -> None:
        instance, app = facade()
        result = instance.action("profile_create", {
            "title": "Плохое", "path": "direct", "domains": ["bad_domain"]})
        self.assertFalse(result["accepted"], result)
        self.assertTrue(result["errors"])
        self.assertEqual(app.cfg.get("custom_profiles", []), [])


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


class ConfigStoreTests(unittest.TestCase):
    """``_store_cfg``: запись на диск до публикации, всё под ``_cfg_lock``."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-cfgstore-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))

    def test_parallel_stores_keep_every_key(self) -> None:
        # FakeApp пишет в ``saved``, а не на диск; здесь нужна настоящая
        # запись, поэтому у подставного приложения нет save_config.
        app = DiskApp()
        instance = api.Api(app)
        failures: list = []

        def worker(tag: str) -> None:
            try:
                for index in range(50):
                    self.assertTrue(instance._store_cfg({f"{tag}_{index}": index}))
            except Exception as exc:  # noqa: BLE001 - покажем в основном потоке
                failures.append(exc)

        threads = [threading.Thread(target=worker, args=(tag,))
                   for tag in ("a", "b")]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join(10)
        self.assertEqual(failures, [])
        self.assertFalse(any(thread.is_alive() for thread in threads))
        expected = {f"{tag}_{index}": index
                    for tag in ("a", "b") for index in range(50)}
        for key, value in expected.items():
            self.assertEqual(app.cfg.get(key), value, key)
        stored = json.loads(config.CONFIG_FILE.read_text(encoding="utf-8"))
        # На диске ровно то, что в памяти: ни один ключ не потерян.
        self.assertEqual(stored, app.cfg)

    def test_write_failure_keeps_cfg_and_status(self) -> None:
        instance, app = facade()
        before = dict(app.cfg)

        def boom(cfg: dict) -> bool:
            raise OSError("диск отвалился")

        app.save_config = boom
        with mock.patch.object(api.status, "invalidate") as invalidate, \
                mock.patch.object(api.activity, "log") as log:
            stored = instance._store_cfg({"theme_mode": "light"})
        self.assertFalse(stored)
        self.assertEqual(app.cfg, before)
        invalidate.assert_not_called()
        messages = [str(call.args[0]) for call in log.call_args_list if call.args]
        self.assertTrue(any("не удалось сохранить настройки" in text
                            for text in messages), messages)

    def test_reset_write_failure_keeps_cfg(self) -> None:
        instance, app = facade()
        app.cfg["xray_subscription"] = "https://sub.example.com/api/abc"
        before = dict(app.cfg)
        with mock.patch.object(api.config, "save_config",
                               side_effect=OSError("диск отвалился")):
            result = instance.action("wizard_transfer", {"mode": "reset"})
        self.assertFalse(result["accepted"], result)
        self.assertTrue(result["error"])
        self.assertEqual(app.cfg, before)

    def test_import_write_failure_keeps_cfg(self) -> None:
        instance, app = facade()
        before = dict(app.cfg)
        with mock.patch.object(
                api.transfer, "import_settings",
                side_effect=OSError("диск отвалился")):
            result = instance.action("import_settings",
                                     {"path": "C:/tmp/import.json"})
        self.assertFalse(result["accepted"], result)
        self.assertTrue(result["error"])
        self.assertEqual(app.cfg, before)


class ComponentsActionTests(unittest.TestCase):
    """Компоненты: снимок без сети и обновление фоновой задачей."""

    def test_components_status_reads_cache_only(self) -> None:
        instance, _app = facade()
        release = {"tags": {}, "checked_at": 0.0, "stale": True, "error": ""}
        with mock.patch.object(api.components_auto, "_release_tags",
                               return_value=release) as tags, \
                mock.patch.object(api.components, "zapret_state",
                                  return_value={"installed": False, "tag": "",
                                                "core": ""}), \
                mock.patch.object(api.xray, "xray_path",
                                  return_value=Path("nope") / "xray.exe"):
            result = instance.action("components_status")

        self.assertTrue(result["accepted"], result)
        self.assertEqual([row["id"] for row in result["items"]],
                         ["zapret", "tgws", "xray"])
        # Снимок действия не просит блокирующую проверку: только кэш.
        self.assertTrue(tags.called)
        for call in tags.call_args_list:
            self.assertFalse(call.kwargs.get("blocking", True))

    def test_components_update_starts_job(self) -> None:
        instance, _app = facade()
        payload = {"ok": True, "results": [
            {"id": "xray", "action": "updated", "ok": True,
             "version": "25.7.0", "latest": "v25.7.0", "message": ""}]}
        with mock.patch.object(api.components_auto, "update",
                               return_value=payload) as update:
            result = instance.action("components_update", {"target": "xray"})
            self.assertTrue(result["accepted"], result)
            self.assertTrue(result["job"])
            job = wait_job(instance, result["job"])

        self.assertTrue(job["ok"], job)
        self.assertEqual(update.call_args.args[1], "xray")
        self.assertEqual(job["result"]["results"], payload["results"])

    def test_components_update_rejects_unknown_target(self) -> None:
        instance, _app = facade()
        with mock.patch.object(api.components_auto, "update") as update:
            result = instance.action("components_update", {"target": "droute"})
        self.assertFalse(result["accepted"])
        self.assertIsNone(result["job"])
        update.assert_not_called()

    def test_components_check_forces_network_in_job(self) -> None:
        instance, _app = facade()
        items = [{"id": "tgws", "installed": True, "version": "1.0",
                  "latest": "v1.1", "update_available": True}]
        with mock.patch.object(api.components_auto, "check",
                               return_value=items) as check:
            result = instance.action("components_check")
            self.assertTrue(result["accepted"], result)
            job = wait_job(instance, result["job"])

        self.assertTrue(job["ok"], job)
        self.assertTrue(check.call_args.kwargs["force"])
        self.assertEqual(job["result"]["items"], items)

    def test_components_ensure_runs_in_job(self) -> None:
        instance, _app = facade()
        payload = {"ok": True, "results": [
            {"id": "tgws", "action": "installed", "ok": True, "version": "",
             "message": ""}]}
        with mock.patch.object(api.components_auto, "ensure",
                               return_value=payload) as ensure:
            result = instance.action("components_ensure")
            self.assertTrue(result["accepted"], result)
            job = wait_job(instance, result["job"])

        self.assertTrue(job["ok"], job)
        self.assertTrue(ensure.called)

    def test_set_auto_update_components_saves_flag(self) -> None:
        instance, app = facade()
        result = instance.action("set_auto_update_components", {"value": False})
        self.assertTrue(result["accepted"], result)
        self.assertFalse(app.cfg["auto_update_components"])
        self.assertTrue(app.saved)
        self.assertFalse(app.saved[-1]["auto_update_components"])


class AppUpdateActionTests(unittest.TestCase):
    """Самообновление программы: фоновая задача, прогресс, отказы.

    Скачивание релиза идёт минутами, поэтому действие обязано вернуть id
    задачи сразу: синхронный вызов упирался в клиентский таймаут UI (120 с)
    и показывал «нет ответа», хотя обновление продолжалось.
    """

    @staticmethod
    def _release(version: str = "9.9.9") -> dict:
        return {"tag": f"v{version}", "version": version,
                "url": "https://github.com/x/y/build.zip",
                "size": 1, "published_at": ""}

    def test_update_app_returns_job_immediately(self) -> None:
        instance, _app = facade()
        with mock.patch.object(app_update, "latest_release",
                               return_value=self._release()):
            result = instance.action("update_app")
        self.assertTrue(result["accepted"], result)
        self.assertTrue(result["job"])
        # Ответ пришёл до конца загрузки: задача ещё живёт или уже закончила.
        self.assertIsInstance(instance.jobs.get(result["job"]), dict)

    def test_update_app_same_version_refused(self) -> None:
        instance, _app = facade()
        installed = app_update.current_version()
        release = self._release(installed)
        with mock.patch.object(app_update, "latest_release",
                               return_value=release):
            result = instance.action("update_app")
        self.assertTrue(result["accepted"], result)
        job = wait_job(instance, result["job"])
        self.assertFalse(job["ok"], job)
        self.assertIn("последняя версия", job["error"])
        self.assertIn(installed, job["error"])

    def test_update_app_success_reports_progress_and_stops_app(self) -> None:
        instance, _app = facade()
        seen = {}

        def fake_start(release, on_progress=None):
            on_progress(40, "скачано 20 из 50 МБ")
            seen["first"] = instance.jobs.list()[0]
            on_progress(100, "скачано")
            seen["second"] = instance.jobs.list()[0]
            return {"ok": True, "script": "update.ps1", "reason": "",
                    "verified": True}

        with mock.patch.object(app_update, "latest_release",
                               return_value=self._release()), \
                mock.patch.object(self_update, "start",
                                  side_effect=fake_start), \
                mock.patch.object(api.Api, "_stop_soon") as stop_soon:
            result = instance.action("update_app")
            job = wait_job(instance, result["job"])
        stop_soon.assert_called_once()
        self.assertTrue(job["ok"], job)
        self.assertEqual(job["result"].get("version"), "9.9.9")
        self.assertTrue(job["result"].get("restarting"))
        # Прогресс доходит до задачи, а 100 % загрузки не выдаётся за готовое
        # обновление: впереди ещё хеш и UAC.
        self.assertEqual(seen["first"]["percent"], 40)
        self.assertIn("20 из 50", seen["first"]["message"])
        self.assertEqual(seen["second"]["percent"], 99)

    def test_update_app_failure_reason_reaches_job(self) -> None:
        instance, _app = facade()
        with mock.patch.object(app_update, "latest_release",
                               return_value=self._release()), \
                mock.patch.object(
                    self_update, "start",
                    return_value={"ok": False, "script": "",
                                  "reason": "UAC отменён или PowerShell "
                                            "не запустился"}), \
                mock.patch.object(api.Api, "_stop_soon") as stop_soon:
            result = instance.action("update_app")
            job = wait_job(instance, result["job"])
        self.assertFalse(job["ok"], job)
        self.assertIn("UAC", job["error"])
        stop_soon.assert_not_called()

    def test_update_app_second_click_while_running_is_busy(self) -> None:
        instance, _app = facade()
        gate = threading.Event()

        def blocking_start(release, on_progress=None):
            gate.wait(5)
            return {"ok": True, "script": "update.ps1", "reason": ""}

        with mock.patch.object(app_update, "latest_release",
                               return_value=self._release()), \
                mock.patch.object(self_update, "start",
                                  side_effect=blocking_start), \
                mock.patch.object(api.Api, "_stop_soon"):
            first = instance.action("update_app")
            second = instance.action("update_app")
            gate.set()
            job = wait_job(instance, first["job"])
        self.assertTrue(first["accepted"], first)
        self.assertFalse(second["accepted"], second)
        self.assertTrue(job["ok"], job)


class DisableAllTests(unittest.TestCase):
    """Аварийное выключение: шаги panic, сохранение флага Droute, журнал."""

    def test_disable_all_delegates_to_panic_and_returns_results(self) -> None:
        instance, _app = facade()
        expected = {
            "ok": True,
            "results": [{"id": "proxy", "title": "Системный прокси",
                         "ok": True, "message": ""}],
            "internet_direct": True,
        }
        with mock.patch.object(api.panic, "disable_all",
                               return_value=expected) as disable, \
                mock.patch.object(api.activity, "log") as log:
            result = instance.action("disable_all")
        disable.assert_called_once()
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["results"], expected["results"])
        self.assertIs(result["internet_direct"], True)
        log.assert_called_once()

    def test_disable_all_saves_cfg_when_droute_changed(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg["droute_enabled"] = True
        instance, app = facade(FakeApp(cfg))

        def stop_everything(cfg_in: dict) -> dict:
            cfg_in["droute_enabled"] = False
            return {"ok": True, "results": [], "internet_direct": None}

        with mock.patch.object(api.panic, "disable_all",
                               side_effect=stop_everything), \
                mock.patch.object(api.activity, "log"):
            result = instance.action("disable_all")
        self.assertTrue(result["accepted"], result)
        self.assertFalse(app.cfg["droute_enabled"])
        self.assertTrue(app.saved)

    def test_disable_all_keeps_cfg_when_nothing_changed(self) -> None:
        instance, app = facade()
        with mock.patch.object(
                api.panic, "disable_all",
                return_value={"ok": True, "results": [],
                              "internet_direct": None}), \
                mock.patch.object(api.activity, "log"):
            instance.action("disable_all")
        self.assertFalse(app.saved)

    def test_disable_all_saves_manual_off_and_tun(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg["tun_enabled"] = True
        instance, app = facade(FakeApp(cfg))

        def stop_everything(cfg_in: dict) -> dict:
            cfg_in["tun_enabled"] = False
            cfg_in["tgws_manual_off"] = True
            return {"ok": True, "results": [], "internet_direct": True}

        with mock.patch.object(api.panic, "disable_all",
                               side_effect=stop_everything), \
                mock.patch.object(api.activity, "log"):
            instance.action("disable_all")
        self.assertTrue(app.saved)
        self.assertFalse(app.saved[-1]["tun_enabled"])
        self.assertTrue(app.saved[-1]["tgws_manual_off"])

    def test_isolated_profile_refused_before_panic(self) -> None:
        instance, app = facade()
        with mock.patch.object(api.config, "is_isolated",
                               return_value=True), \
                mock.patch.object(api.panic, "disable_all") as disable, \
                mock.patch.object(api.activity, "log") as log:
            result = instance.action("disable_all")
        self.assertFalse(result["accepted"], result)
        self.assertEqual(result["error"], api.panic.ISOLATED_ERROR)
        self.assertEqual(result["results"], [])
        self.assertIsNone(result["internet_direct"])
        disable.assert_not_called()
        log.assert_not_called()
        self.assertFalse(app.saved)

    def test_partial_failure_returns_results_and_statuses(self) -> None:
        instance, _app = facade()
        results = [
            {"id": "proxy", "title": "Системный прокси", "ok": False,
             "status": "skipped", "skipped": True,
             "message": api.panic.FOREIGN_PROXY_REASON},
            {"id": "vpn", "title": "VPN (Xray)", "ok": False,
             "status": "error", "message": "сбой vpn"},
        ]
        with mock.patch.object(
                api.panic, "disable_all",
                return_value={"ok": False, "results": results,
                              "internet_direct": True}), \
                mock.patch.object(api.activity, "log") as log:
            result = instance.action("disable_all")
        self.assertEqual(result["results"], results)
        self.assertTrue(result["internet_direct"])
        self.assertFalse(result["accepted"])  # ok false = что-то упало
        text = log.call_args.args[0]
        self.assertIn("не удалось", text)
        self.assertIn("пропущено", text)
        self.assertNotIn("другой программой", text)


class UninstallActionTests(unittest.TestCase):
    """Удаление: отказ UAC — не ошибка программы, успех — выход после ответа."""

    def test_uac_refused_returns_ok_false(self) -> None:
        instance, _app = facade()
        with mock.patch.object(
                api.uninstall, "start",
                return_value={"ok": False, "script": "",
                              "error": "UAC отменён"}):
            result = instance.action("uninstall", {"include_data": True})
        self.assertFalse(result["accepted"], result)
        self.assertIn("UAC", result["error"])
        self.assertIs(result["restarting"], False)

    def test_handler_ok_false_on_uac_refusal(self) -> None:
        instance, _app = facade()
        with mock.patch.object(
                api.uninstall, "start",
                return_value={"ok": False, "script": "",
                              "error": "UAC отменён"}):
            outcome = instance._a_uninstall({"include_data": False})
        self.assertFalse(outcome["ok"])
        self.assertIn("UAC", outcome["error"])
        self.assertIs(outcome["restarting"], False)

    def test_success_passes_include_data_and_stops_soon(self) -> None:
        instance, _app = facade()
        with mock.patch.object(
                api.uninstall, "start",
                return_value={"ok": True, "script": "uninstall.ps1",
                              "error": ""}) as start, \
                mock.patch.object(instance, "_stop_soon") as stop:
            result = instance.action("uninstall", {"include_data": True})
        start.assert_called_once_with(True)
        stop.assert_called_once_with(instance.UNINSTALL_STOP_DELAY)
        self.assertTrue(result["accepted"], result)
        self.assertIs(result["restarting"], False)


class VpnActionTests(unittest.TestCase):
    """Экран VPN: импорт, сохранение, список серверов и очистка — без сети."""

    URL = "https://sub.example.com/api/abc"
    UUID = "11111111-2222-3333-4444-555555555555"

    def setUp(self) -> None:
        # Кэш подписки читает каталог данных: изолируем, иначе на машине
        # с настоящей подпиской в списке появятся лишние узлы.
        self.tmp = tempfile.TemporaryDirectory()
        config.set_config_dir(Path(self.tmp.name))

    def tearDown(self) -> None:
        config.set_config_dir(None)
        self.tmp.cleanup()

    @staticmethod
    def vless(host: str, name: str) -> str:
        return (f"vless://{VpnActionTests.UUID}@{host}:443?type=tcp"
                f"&security=tls&sni={host}#{name}")

    @staticmethod
    def trojan() -> str:
        return ("trojan://secret@tj.example.com:443?security=tls"
                "&sni=tj.example.com#TJ")

    def test_vpn_import_returns_parse_result(self) -> None:
        instance, _app = facade()
        result = instance.action("vpn_import", {"text": self.URL})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["kind"], "subscription")
        self.assertEqual(result["subscription"], self.URL)
        self.assertEqual(result["servers"], [])

    def test_vpn_import_links_are_passed_through(self) -> None:
        instance, _app = facade()
        link = self.vless("de.example.com", "DE")
        result = instance.action("vpn_import", {"text": link})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["links"], [link])
        self.assertEqual(len(result["servers"]), 1)
        self.assertEqual(result["servers"][0]["protocol"], "vless")

    def test_vpn_save_writes_config_and_invalidates(self) -> None:
        instance, app = facade()
        link = self.vless("de.example.com", "DE")
        with mock.patch.object(instance, "_changed") as changed, \
                mock.patch.object(api.status, "invalidate") as invalidate:
            result = instance.action(
                "vpn_save", {"subscription": self.URL, "links": [link]})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(app.cfg["xray_subscription"], self.URL)
        self.assertEqual(app.cfg["xray_links"], [link])
        self.assertTrue(app.saved)
        invalidate.assert_called()
        changed.assert_called_once()
        self.assertTrue(result["subscription"])
        self.assertEqual(result["links_count"], 1)

    def test_vpn_save_rejects_bad_subscription(self) -> None:
        instance, app = facade()
        before = dict(app.cfg)
        result = instance.action("vpn_save", {"subscription": "не ссылка"})
        self.assertFalse(result["accepted"])
        self.assertIn("http", result["error"])
        self.assertEqual(app.cfg, before)
        self.assertFalse(app.saved)

    def test_vpn_save_refuses_empty_list(self) -> None:
        # Очистка — отдельное действие vpn_clear: пустой список не должен
        # затирать рабочие серверы.
        cfg = dict(config.DEFAULTS)
        cfg["xray_links"] = [self.vless("de.example.com", "DE")]
        instance, app = facade(FakeApp(cfg))
        before = dict(app.cfg)
        result = instance.action("vpn_save", {"links": []})
        self.assertFalse(result["accepted"], result)
        self.assertIn("очистка", result["error"])
        self.assertEqual(app.cfg, before)
        self.assertFalse(app.saved)

    def test_vpn_save_refuses_unparsable_links(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg["xray_links"] = [self.vless("de.example.com", "DE")]
        instance, app = facade(FakeApp(cfg))
        before = dict(app.cfg)
        bad = f"vless://{self.UUID}@de.example.com:99999#BadPort"
        result = instance.action("vpn_save", {"links": [bad]})
        self.assertFalse(result["accepted"], result)
        self.assertEqual(result["error"], api.vpn_import.NO_SERVERS_ERROR)
        self.assertEqual(app.cfg, before)
        self.assertFalse(app.saved)

    def test_vpn_import_garbage_is_not_accepted(self) -> None:
        instance, _app = facade()
        result = instance.action("vpn_import", {"text": "просто текст"})
        self.assertFalse(result["accepted"], result)
        self.assertEqual(result["error"], api.vpn_import.NO_SERVERS_ERROR)

    def test_vpn_servers_marks_active_by_state_link(self) -> None:
        first = self.vless("de.example.com", "DE")
        second = self.trojan()
        cfg = dict(config.DEFAULTS)
        cfg["xray_links"] = [first, second]
        instance, _app = facade(FakeApp(cfg))
        with mock.patch.object(api.xray, "saved_server",
                               return_value={"link": second, "name": "TJ"}):
            result = instance.action("vpn_servers", {})
        self.assertTrue(result["accepted"], result)
        servers = result["servers"]
        self.assertEqual(len(servers), 2)
        self.assertEqual([s["index"] for s in servers], [1, 2])
        self.assertEqual([s["protocol"] for s in servers], ["vless", "trojan"])
        self.assertEqual([s["active"] for s in servers], [False, True])
        self.assertEqual(servers[0]["host"], "de.example.com")
        self.assertEqual(servers[0]["port"], 443)
        self.assertIs(result["subscription"], False)

    def test_vpn_servers_falls_back_to_proxy_name(self) -> None:
        first = self.vless("de.example.com", "DE")
        second = self.trojan()
        cfg = dict(config.DEFAULTS)
        cfg["xray_links"] = [first, second]
        cfg["xray_subscription"] = self.URL
        app = FakeApp(cfg)
        app.proxy = {"running": True, "server": "TJ"}
        instance = api.Api(app)
        with mock.patch.object(api.xray, "saved_server", return_value=None):
            result = instance.action("vpn_servers", {})
        self.assertEqual([s["active"] for s in result["servers"]],
                         [False, True])
        self.assertIs(result["subscription"], True)

    def test_connect_best_waits_for_real_proxy(self) -> None:
        instance, app = facade()

        def pick():
            app.proxy = {"running": True, "server": "DE", "latency": 12}
            app.pick_result = {"ok": True, "server": "DE",
                               "at": time.time() + 1}
            return True

        app.pick_best_server = pick
        result = instance.action("connect_best")
        self.assertTrue(result["accepted"], result)
        self.assertTrue(result["connected"])
        self.assertEqual(result["server"], "DE")

    def test_connect_best_returns_backend_error(self) -> None:
        instance, app = facade()

        def pick():
            app.pick_result = {"ok": False, "error": "нет доступных серверов",
                               "at": time.time() + 1}
            return True

        app.pick_best_server = pick
        result = instance.action("connect_best")
        self.assertFalse(result["accepted"], result)
        self.assertIn("нет доступных", result["error"])

    def test_vpn_clear_removes_sources(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg["xray_subscription"] = self.URL
        cfg["xray_links"] = [self.vless("de.example.com", "DE")]
        instance, app = facade(FakeApp(cfg))
        with mock.patch.object(instance, "_changed") as changed:
            result = instance.action("vpn_clear", {})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(app.cfg["xray_subscription"], "")
        self.assertEqual(app.cfg["xray_links"], [])
        self.assertFalse(result["subscription"])
        self.assertEqual(result["links_count"], 0)
        changed.assert_called_once()


if __name__ == "__main__":
    unittest.main()
