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

from bypass_tray import config, panic, xray  # noqa: E402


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
        panic.restore_system_proxy()
        self.assertEqual(fake.values["AutoConfigURL"],
                         ("http://pac.corp.local/proxy.pac", 1))
        self.assertEqual(fake.values["ProxyEnable"], (0, 4))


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
        self.assertEqual(order, ["proxy", "vpn", "tun", "zapret",
                                 "droute", "tgws"])
        self.assertEqual([item["id"] for item in result["results"]],
                         ["proxy", "vpn", "tun", "zapret", "droute", "tgws"])
        self.assertTrue(result["ok"])
        self.assertIs(result["internet_direct"], True)

    def test_failing_step_does_not_stop_others(self) -> None:
        order: list[str] = []
        self._patch_steps(order, failing="vpn")
        result = panic.disable_all({})
        self.assertEqual(order, ["proxy", "vpn", "tun", "zapret",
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


if __name__ == "__main__":
    unittest.main()
