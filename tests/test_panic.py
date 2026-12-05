"""Аварийный выключатель: порядок шагов, изоляция ошибок, прокси и проба.

Живая система не трогается: реестр подменяется словарём, бэкап прокси —
временным файлом, процессы и службы — заглушками. Запуск:
``python -m unittest tests.test_panic -v``.
"""

from __future__ import annotations

import io
import json
import sys
import tempfile
import unittest
import urllib.error
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import app, config, guard, panic, xray  # noqa: E402


class FakeKey:
    """Ключ реестра: хранилище общее с ``FakeWinreg``."""

    def __init__(self, store: dict):
        self._store = store

    def __enter__(self):
        return self

    def __exit__(self, *exc) -> bool:
        return False


class FakeWinreg:
    """Мини-winreg: значения ``{имя: (значение, тип)}`` в словаре."""

    HKEY_CURRENT_USER = "HKCU"
    KEY_SET_VALUE = 1
    KEY_QUERY_VALUE = 2
    REG_DWORD = 4
    REG_SZ = 1

    def __init__(self, values: dict | None = None):
        self.values = dict(values or {})

    def CreateKeyEx(self, root, sub_key, reserved=0, access=0):
        return FakeKey(self.values)

    def QueryValueEx(self, key, name):
        if name not in key._store:
            raise FileNotFoundError(2, "значение не найдено")
        return key._store[name]

    def SetValueEx(self, key, name, reserved, kind, value):
        key._store[name] = (value, kind)

    def DeleteValue(self, key, name):
        if name not in key._store:
            raise FileNotFoundError(2, "значение не найдено")
        del key._store[name]


class FakeResponse:
    def __init__(self, code: int):
        self._code = code

    def getcode(self) -> int:
        return self._code

    def __enter__(self):
        return self

    def __exit__(self, *exc) -> bool:
        return False


class FakeOpener:
    def __init__(self, code: int | None = None, error: Exception | None = None):
        self._code = code
        self._error = error

    def open(self, url, timeout=None):
        if self._error is not None:
            raise self._error
        return FakeResponse(int(self._code or 0))


class PanicBase(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        config.set_config_dir(Path(self.tmp.name))
        self.backup_path = Path(self.tmp.name) / "proxy_backup.json"
        self.refreshed: list[int] = []
        patches = [
            mock.patch.object(xray, "proxy_backup_path",
                              lambda: self.backup_path),
            mock.patch.object(xray, "_refresh_wininet",
                              lambda: self.refreshed.append(1)),
        ]
        for item in patches:
            item.start()
            self.addCleanup(item.stop)

    def use_registry(self, values: dict | None = None) -> FakeWinreg:
        fake = FakeWinreg(values)
        patcher = mock.patch.dict(sys.modules, {"winreg": fake})
        patcher.start()
        self.addCleanup(patcher.stop)
        return fake

    def write_backup(self, data: dict) -> None:
        self.backup_path.write_text(json.dumps(data), encoding="utf-8")


class RestoreProxyTests(PanicBase):
    def test_backup_is_restored_and_removed(self) -> None:
        fake = self.use_registry({
            "ProxyEnable": (1, 4),
            "ProxyServer": ("127.0.0.1:10818", 1),
            "ProxyOverride": ("localhost", 1),
        })
        self.write_backup({"ProxyEnable": 1, "ProxyServer": "corp.local:3128",
                           "ProxyOverride": "<local>"})
        result = panic.restore_system_proxy()
        self.assertTrue(result["ok"])
        self.assertEqual(fake.values["ProxyEnable"], (1, 4))
        self.assertEqual(fake.values["ProxyServer"], ("corp.local:3128", 1))
        self.assertEqual(fake.values["ProxyOverride"], ("<local>", 1))
        self.assertFalse(self.backup_path.exists())
        self.assertEqual(self.refreshed, [1])

    def test_without_backup_proxy_is_switched_off(self) -> None:
        fake = self.use_registry({
            "ProxyEnable": (1, 4),
            "ProxyServer": ("127.0.0.1:10818", 1),
        })
        result = panic.restore_system_proxy()
        self.assertTrue(result["ok"])
        self.assertEqual(fake.values["ProxyEnable"], (0, 4))
        self.assertNotIn("ProxyServer", fake.values)
        self.assertEqual(self.refreshed, [1])

    def test_own_pac_is_removed(self) -> None:
        fake = self.use_registry({
            "ProxyEnable": (1, 4),
            "AutoConfigURL": ("http://127.0.0.1:10818/proxy.pac", 1),
        })
        panic.restore_system_proxy()
        self.assertNotIn("AutoConfigURL", fake.values)

    def test_foreign_pac_is_kept(self) -> None:
        fake = self.use_registry({
            "ProxyEnable": (1, 4),
            "AutoConfigURL": ("http://pac.corp.local/proxy.pac", 1),
        })
        result = panic.restore_system_proxy()
        # Чужой прокси и чужой PAC: не наше — не трогаем вовсе.
        self.assertFalse(result["ok"])
        self.assertTrue(result["skipped"])
        self.assertEqual(result["reason"], panic.FOREIGN_PROXY_REASON)
        self.assertEqual(fake.values["ProxyEnable"], (1, 4))
        self.assertEqual(fake.values["AutoConfigURL"],
                         ("http://pac.corp.local/proxy.pac", 1))
        self.assertEqual(self.refreshed, [])

    def test_foreign_server_is_kept(self) -> None:
        fake = self.use_registry({
            "ProxyEnable": (1, 4),
            "ProxyServer": ("corp.local:3128", 1),
        })
        result = panic.restore_system_proxy()
        self.assertTrue(result["skipped"])
        self.assertEqual(fake.values["ProxyServer"], ("corp.local:3128", 1))
        self.assertEqual(fake.values["ProxyEnable"], (1, 4))

    def test_own_server_with_foreign_pac_keeps_pac(self) -> None:
        fake = self.use_registry({
            "ProxyEnable": (1, 4),
            "ProxyServer": ("127.0.0.1:10818", 1),
            "AutoConfigURL": ("http://pac.corp.local/proxy.pac", 1),
        })
        result = panic.restore_system_proxy()
        self.assertTrue(result["ok"], result)
        self.assertNotIn("ProxyServer", fake.values)
        self.assertEqual(fake.values["ProxyEnable"], (0, 4))
        self.assertEqual(fake.values["AutoConfigURL"],
                         ("http://pac.corp.local/proxy.pac", 1))

    def test_own_pac_by_marker_or_local_port(self) -> None:
        for url in ("http://localhost:10818/proxy.pac",
                    "http://127.0.0.1:10818/pac",
                    "http://127.0.0.1:7777/bypass-tray.pac"):
            with self.subTest(url=url):
                fake = self.use_registry({
                    "ProxyEnable": (1, 4),
                    "AutoConfigURL": (url, 1),
                })
                result = panic.restore_system_proxy()
                self.assertTrue(result["ok"], result)
                self.assertNotIn("AutoConfigURL", fake.values)
                self.assertEqual(fake.values["ProxyEnable"], (1, 4))

    def test_pac_with_foreign_host_and_our_port_is_foreign(self) -> None:
        fake = self.use_registry({
            "ProxyEnable": (1, 4),
            "AutoConfigURL": ("http://pac.corp.local/10818.pac", 1),
        })
        result = panic.restore_system_proxy()
        self.assertTrue(result["skipped"])
        self.assertEqual(fake.values["AutoConfigURL"],
                         ("http://pac.corp.local/10818.pac", 1))

    def test_port_comes_from_config(self) -> None:
        fake = self.use_registry({
            "ProxyEnable": (1, 4),
            "ProxyServer": ("127.0.0.1:10820", 1),
        })
        result = panic.restore_system_proxy({"xray_port": 10820})
        self.assertTrue(result["ok"], result)
        self.assertNotIn("ProxyServer", fake.values)

    def test_proxy_is_ours_checks_server_and_pac(self) -> None:
        self.assertTrue(panic.proxy_is_ours(
            {"ProxyServer": "localhost:10818"}, 10818))
        self.assertTrue(panic.proxy_is_ours(
            {"ProxyServer": "bypass-tray:10818"}, 10818))
        self.assertTrue(panic.proxy_is_ours(
            {"ProxyServer": "http=127.0.0.1:10818;https=127.0.0.1:10818"},
            10818))
        self.assertTrue(panic.proxy_is_ours(
            {"AutoConfigURL": "http://localhost:10818/pac"}, 10818))
        self.assertTrue(panic.proxy_is_ours(
            {"AutoConfigURL": "http://[::1]:10818/pac"}, 10818))
        self.assertFalse(panic.proxy_is_ours(
            {"ProxyServer": "corp.local:3128"}, 10818))
        self.assertFalse(panic.proxy_is_ours(
            {"ProxyServer": "127.0.0.1.evil:10818"}, 10818))
        self.assertFalse(panic.proxy_is_ours(
            {"AutoConfigURL": "http://pac.local/proxy.pac"}, 10818))
        self.assertFalse(panic.proxy_is_ours(
            {"AutoConfigURL": "http://127.0.0.1.evil/10818.pac"}, 10818))
        self.assertFalse(panic.proxy_is_ours({}, 10818))


class ProbeTests(PanicBase):
    def _probe(self, opener: FakeOpener) -> bool | None:
        with mock.patch.object(urllib.request, "build_opener",
                               lambda *a, **k: opener):
            return panic.probe_internet()

    def test_204_is_true(self) -> None:
        self.assertIs(self._probe(FakeOpener(204)), True)

    def test_200_is_true(self) -> None:
        self.assertIs(self._probe(FakeOpener(200)), True)

    def test_http_error_is_false(self) -> None:
        error = urllib.error.HTTPError(
            panic.PROBE_URL, 403, "Forbidden", {}, io.BytesIO(b""))
        self.assertIs(self._probe(FakeOpener(error=error)), False)

    def test_network_error_is_none(self) -> None:
        error = urllib.error.URLError("нет сети")
        self.assertIsNone(self._probe(FakeOpener(error=error)))

    def test_other_code_is_false(self) -> None:
        self.assertIs(self._probe(FakeOpener(500)), False)


class DisableAllTests(PanicBase):
    def _patch_steps(self, order: list[str], failing: str = ""):
        def make(step_id: str):
            def step(*args, **kwargs):
                order.append(step_id)
                if step_id == failing:
                    raise RuntimeError(f"сбой {step_id}")
                return {"ok": True, "message": step_id}
            return step

        steps = [
            ("restore_system_proxy", "proxy"),
            ("_stop_vpn", "vpn"),
            ("_stop_tun", "tun"),
            ("_stop_zapret", "zapret"),
            ("_stop_droute", "droute"),
            ("_stop_tgws", "tgws"),
        ]
        patches = []
        for name, step_id in steps:
            patcher = mock.patch.object(panic, name, make(step_id))
            patcher.start()
            patches.append(patcher)
            self.addCleanup(patcher.stop)
        probe = mock.patch.object(panic, "probe_internet", lambda: True)
        probe.start()
        self.addCleanup(probe.stop)

    def test_steps_run_in_order(self) -> None:
        order: list[str] = []
        self._patch_steps(order)
        result = panic.disable_all({})
        self.assertEqual(order, ["proxy", "tun", "vpn", "zapret",
                                 "droute", "tgws"])
        self.assertEqual([item["id"] for item in result["results"]],
                         ["proxy", "tun", "vpn", "zapret", "droute", "tgws"])
        self.assertTrue(result["ok"])
        self.assertIs(result["internet_direct"], True)

    def test_failing_step_does_not_stop_others(self) -> None:
        order: list[str] = []
        self._patch_steps(order, failing="vpn")
        result = panic.disable_all({})
        self.assertEqual(order, ["proxy", "tun", "vpn", "zapret",
                                 "droute", "tgws"])
        vpn = next(item for item in result["results"] if item["id"] == "vpn")
        self.assertFalse(vpn["ok"])
        self.assertIn("сбой vpn", vpn["message"])
        self.assertFalse(result["ok"])
        self.assertTrue(all(item["ok"] for item in result["results"]
                            if item["id"] != "vpn"))

    def test_no_internet_makes_result_false(self) -> None:
        order: list[str] = []
        self._patch_steps(order)
        with mock.patch.object(panic, "probe_internet", lambda: False):
            result = panic.disable_all({})
        self.assertIs(result["internet_direct"], False)
        self.assertFalse(result["ok"])

    def test_unknown_internet_is_not_failure(self) -> None:
        order: list[str] = []
        self._patch_steps(order)
        with mock.patch.object(panic, "probe_internet", lambda: None):
            result = panic.disable_all({})
        self.assertIsNone(result["internet_direct"])
        self.assertTrue(result["ok"])

    def test_progress_reports_each_step(self) -> None:
        order: list[str] = []
        self._patch_steps(order)
        seen: list[tuple] = []
        panic.disable_all({}, on_progress=lambda done, total, item: seen.append(
            (done, total, item["id"])))
        self.assertEqual([entry[:2] for entry in seen], [(n, 6)
                                                         for n in range(1, 7)])
        self.assertEqual([entry[2] for entry in seen], order)

    def test_progress_exception_is_ignored(self) -> None:
        order: list[str] = []
        self._patch_steps(order)

        def bad_progress(done, total, item):
            raise ValueError("обработчик сломан")

        result = panic.disable_all({}, on_progress=bad_progress)
        self.assertTrue(result["ok"])
        self.assertEqual(len(order), 6)

    def test_skipped_step_is_not_failure(self) -> None:
        order: list[str] = []
        self._patch_steps(order)
        with mock.patch.object(
                panic, "restore_system_proxy",
                return_value={"ok": False, "skipped": True,
                              "reason": panic.FOREIGN_PROXY_REASON}):
            result = panic.disable_all({})
        proxy = next(item for item in result["results"]
                     if item["id"] == "proxy")
        self.assertEqual(proxy["status"], "skipped")
        self.assertTrue(proxy["skipped"])
        self.assertIn("другой программой", proxy["message"])
        self.assertTrue(result["ok"], result)

    def test_every_step_has_status(self) -> None:
        order: list[str] = []
        self._patch_steps(order)
        result = panic.disable_all({})
        for item in result["results"]:
            self.assertIn(item["status"], ("ok", "error", "skipped"))
        self.assertTrue(all(item["status"] == "ok"
                            for item in result["results"]))

    def test_isolated_profile_touches_no_system_action(self) -> None:
        with mock.patch.object(config, "is_isolated", return_value=True), \
                mock.patch.object(panic.actions, "control_service") as service, \
                mock.patch.object(panic.actions, "_pids") as pids, \
                mock.patch.object(panic.actions, "kill_process") as kill, \
                mock.patch.object(panic.actions, "stop_tgws") as stop_tgws, \
                mock.patch.object(panic.xray, "stop") as xray_stop, \
                mock.patch.object(panic.tun, "set_enabled") as tun_set, \
                mock.patch.object(panic.droute, "restore_settings") as restore:
            result = panic.disable_all({})
        self.assertEqual(result["results"], [])
        self.assertEqual(result["error"], panic.ISOLATED_ERROR)
        for action in (service, pids, kill, stop_tgws, xray_stop, tun_set,
                       restore):
            action.assert_not_called()

    def test_isolated_profile_refuses_before_step_wrappers(self) -> None:
        calls: list[str] = []
        names = ("restore_system_proxy", "_stop_tun", "_stop_vpn",
                 "_stop_zapret", "_stop_droute", "_stop_tgws")
        for name in names:
            patcher = mock.patch.object(
                panic, name, lambda *a, **k: calls.append("шаг"))
            patcher.start()
            self.addCleanup(patcher.stop)
        probe_patcher = mock.patch.object(panic, "probe_internet")
        probe = probe_patcher.start()
        self.addCleanup(probe_patcher.stop)
        with mock.patch.object(config, "is_isolated", return_value=True):
            result = panic.disable_all({})
        self.assertEqual(result, {"ok": False, "error": panic.ISOLATED_ERROR,
                                  "results": [], "internet_direct": None})
        self.assertEqual(calls, [])
        probe.assert_not_called()


class StepWrapperTests(PanicBase):
    def test_stop_tun_does_not_restore_proxy(self) -> None:
        calls: list[tuple] = []

        def fake_set(enabled, restore_proxy=True):
            calls.append((enabled, restore_proxy))
            return {"ok": True}

        with mock.patch.object(panic.tun, "set_enabled", fake_set):
            result = panic._stop_tun()
        self.assertEqual(calls, [(False, False)])
        self.assertTrue(result["ok"])

    def test_stop_vpn_does_not_restore_proxy(self) -> None:
        calls: list[bool] = []

        def fake_stop(restore_proxy=True):
            calls.append(restore_proxy)
            return {"ok": True}

        with mock.patch.object(panic.xray, "stop", fake_stop):
            panic._stop_vpn()
        self.assertEqual(calls, [False])

    def test_stop_droute_kills_and_clears_flag(self) -> None:
        cfg = {"droute_enabled": True}
        with mock.patch.object(panic.actions, "_pids", lambda p: {7}), \
                mock.patch.object(panic.actions, "kill_process",
                                  lambda p: {"killed": 1, "denied": 0}), \
                mock.patch.object(panic.droute, "restore_settings",
                                  lambda backup=None: {"ok": True}):
            result = panic._stop_droute(cfg)
        self.assertFalse(cfg["droute_enabled"])
        self.assertTrue(result["ok"])
        self.assertIn("1", result["message"])

    def test_stop_droute_without_process(self) -> None:
        cfg = {"droute_enabled": True}
        with mock.patch.object(panic.actions, "_pids", lambda p: set()), \
                mock.patch.object(panic.droute, "restore_settings",
                                  lambda backup=None: {"ok": True}):
            result = panic._stop_droute(cfg)
        self.assertFalse(cfg["droute_enabled"])
        self.assertTrue(result["ok"])


class FlagTests(PanicBase):
    """Ручная фиксация выключения: флаги в конфиге переживают перезапуск."""

    def test_stop_tun_and_tgws_set_flags(self) -> None:
        cfg = {"tun_enabled": True, "tgws_manual_off": False}
        with mock.patch.object(panic.tun, "set_enabled",
                               lambda *a, **k: {"ok": True}), \
                mock.patch.object(panic.actions, "stop_tgws",
                                  lambda: {"killed": 1, "denied": 0}):
            panic._stop_tun(cfg)
            panic._stop_tgws(cfg)
        self.assertFalse(cfg["tun_enabled"])
        self.assertTrue(cfg["tgws_manual_off"])

    def test_flags_persist_after_restart(self) -> None:
        cfg = dict(config.DEFAULTS)
        cfg.update({"tun_enabled": True, "droute_enabled": True,
                    "tgws_manual_off": False})
        self.assertTrue(config.save_config(cfg))
        self.assertTrue(config.load_config()["tun_enabled"])

        cfg["tun_enabled"] = False
        cfg["droute_enabled"] = False
        cfg["tgws_manual_off"] = True
        self.assertTrue(config.save_config(cfg))
        reloaded = config.load_config()
        self.assertFalse(reloaded["tun_enabled"])
        self.assertFalse(reloaded["droute_enabled"])
        self.assertTrue(reloaded["tgws_manual_off"])

    def test_manual_off_from_hand_written_config(self) -> None:
        path = Path(self.tmp.name) / "config.json"
        path.write_text(json.dumps({"tgws_manual_off": "true"}),
                        encoding="utf-8")
        self.assertTrue(config.load_config()["tgws_manual_off"])
        path.write_text(json.dumps({"tgws_manual_off": "мусор"}),
                        encoding="utf-8")
        self.assertFalse(config.load_config()["tgws_manual_off"])


class GuardManualOffTests(PanicBase):
    """Сторожа и авто-логика не поднимают tg-ws-proxy после паники."""

    def _exe(self) -> str:
        exe = Path(self.tmp.name) / "TgWsProxy.exe"
        exe.write_bytes(b"MZ")
        return str(exe)

    def test_guard_does_not_start_tgws_after_panic(self) -> None:
        cfg = {"telegram_mode": "tgws", "tgws_exe": self._exe(),
               "tgws_manual_off": True}
        with mock.patch.object(guard.actions, "start_tgws") as start, \
                mock.patch.object(guard.activity, "log"):
            done = guard._heal_tgws(cfg, {"tgwsproxy": {"running": False}})
        self.assertEqual(done, [])
        start.assert_not_called()

    def test_guard_still_starts_without_flag(self) -> None:
        cfg = {"telegram_mode": "tgws", "tgws_exe": self._exe()}
        with mock.patch.object(guard.actions, "start_tgws",
                               return_value=False) as start, \
                mock.patch.object(guard.activity, "log"):
            done = guard._heal_tgws(cfg, {"tgwsproxy": {"running": False}})
        start.assert_called_once()
        self.assertEqual(done[0]["kind"], "warn")

    def test_watchdog_does_not_start_tgws_after_panic(self) -> None:
        instance = app.TrayApp.__new__(app.TrayApp)
        instance.cfg = {"telegram_mode": "tgws", "tgws_exe": self._exe(),
                        "tgws_manual_off": True}
        instance._tgws_user_off = False
        instance._shutting_down = False
        with mock.patch.object(app.actions, "start_tgws") as start:
            instance._watch_tgws()
        start.assert_not_called()

    def test_startup_sync_skips_manual_off(self) -> None:
        instance = app.TrayApp.__new__(app.TrayApp)
        instance.cfg = {"telegram_mode": "tgws", "tgws_manual_off": True}
        instance._telegram_applied = False
        instance._shutting_down = False
        instance._started_at = 0.0
        instance._telegram_next_try = 0.0
        instance.busy = {}
        instance.proxy = {"busy": False}
        instance.updates_running = False
        instance.health_running = False
        instance.guard_running = False
        with mock.patch.object(app.telegram, "apply") as apply:
            instance._maybe_apply_telegram()
        apply.assert_not_called()
        self.assertTrue(instance._telegram_applied)

    def test_user_start_clears_manual_off(self) -> None:
        instance = app.TrayApp.__new__(app.TrayApp)
        instance.cfg = {"telegram_mode": "tgws", "tgws_manual_off": True}
        instance._tgws_user_off = True
        instance._tgws_down = True
        instance._run_action_busy = mock.MagicMock(return_value=True)
        with mock.patch.object(app.activity, "log"), \
                mock.patch.object(app.config, "save_config",
                                  return_value=True) as save:
            started = instance.start_tgws()
        self.assertTrue(started)
        self.assertFalse(instance.cfg["tgws_manual_off"])
        save.assert_called_once_with(instance.cfg)


if __name__ == "__main__":
    unittest.main()
