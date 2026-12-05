"""Изолированный профиль: экземпляр со своим каталогом не трогает системное.

Изоляцию включает ``--config-dir`` (``__main__._apply_config_dir``) или
переменная ``BYPASS_TRAY_ISOLATED=1``, а не сам по себе подменённый каталог
настроек: тесты подменяют его постоянно. В изолированном профиле служба
zapret, системный прокси, лечение надзирателем, авто-перебор, автообновление
и смена сети принадлежат настоящему экземпляру. Всё системное здесь
подменено — живых служб, реестра и сети тесты не касаются.
"""

from __future__ import annotations

import os
import shutil
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import (  # noqa: E402
    actions, app, components, components_auto, config, guard, panic, strategy,
    xray,
)
from bypass_tray.__main__ import _apply_config_dir  # noqa: E402

ASSET = {"name": "zapret.zip", "url": "https://example.invalid/zapret.zip",
         "size": 10, "tag": "2.0.1", "repo": components.ZAPRET_REPO}


class _IsolationCase(unittest.TestCase):
    """Общая гигиена: чужой каталог, флаг и переменная не протекают."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bt-iso-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        self.addCleanup(config.set_isolated, False)
        self.root = Path(self._tmp.name)

    def isolate(self) -> None:
        """Изолированный профиль: свой каталог и явный флаг."""
        config.set_config_dir(self.root / "cfg")
        config.set_isolated(True)


class IsolationFlagTests(_IsolationCase):
    """Как включается и выключается изоляция."""

    def test_set_isolated_switches_flag(self) -> None:
        config.set_isolated(True)
        self.assertTrue(config.is_isolated())
        config.set_isolated(False)
        self.assertFalse(config.is_isolated())

    def test_temp_config_dir_does_not_enable_isolation(self) -> None:
        config.set_config_dir(self.root)
        self.assertFalse(config.is_isolated())

    def test_standard_config_dir_is_not_isolated(self) -> None:
        config.set_config_dir(config.standard_dir())
        self.assertFalse(config.is_isolated())

    def test_environment_flag_enables_isolation(self) -> None:
        with mock.patch.dict(os.environ, {"BYPASS_TRAY_ISOLATED": "1"}):
            config.set_config_dir(None)
            self.assertTrue(config.is_isolated())

    def test_apply_config_dir_enables_and_disables(self) -> None:
        _apply_config_dir(str(self.root / "custom"))
        self.assertTrue(config.is_isolated())
        _apply_config_dir(None)
        self.assertFalse(config.is_isolated())


class UpdateZapretIsolationTests(_IsolationCase):
    """``components.update_zapret``: скачивание без подмены и службы."""

    def setUp(self) -> None:
        super().setUp()
        self.target = self.root / "zapret"
        (self.target / "bin").mkdir(parents=True)
        (self.target / "bin" / "winws.exe").write_bytes(b"MZ")
        (self.target / "general.bat").write_text("@echo off\n",
                                                 encoding="utf-8")
        self.cfg = {"zapret_dir": str(self.target), "zapret_bat": ""}
        self.archive = self.root / "release.zip"
        with zipfile.ZipFile(self.archive, "w") as bundle:
            bundle.writestr("bin/winws2.exe", b"MZ")
            bundle.writestr("general.bat", b"@echo off\n")

    def _fake_download(self, url, target, progress=None):
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(self.archive, target)
        return Path(target)

    def test_update_zapret_downloads_only_when_isolated(self) -> None:
        self.isolate()
        with mock.patch.object(components, "latest_asset",
                               return_value=ASSET), \
                mock.patch.object(components, "download",
                                  side_effect=self._fake_download) as download, \
                mock.patch.object(components, "_stop_obhod") as stop, \
                mock.patch("os.replace") as replace, \
                mock.patch.object(actions, "control_service") as service, \
                mock.patch.object(strategy, "install_service") as install:
            result = components.update_zapret(self.cfg)

        self.assertIs(result["ok"], False)
        self.assertTrue(result["downloaded"], result)
        self.assertIn("изолированный профиль", result["error"])
        download.assert_called_once()
        stop.assert_not_called()
        replace.assert_not_called()
        service.assert_not_called()
        install.assert_not_called()
        # Рабочий каталог не тронут: старое ядро и .bat на месте.
        self.assertTrue((self.target / "bin" / "winws.exe").is_file())
        self.assertFalse((self.target / "bin" / "winws2.exe").exists())


class ComponentsAutoIsolationTests(_IsolationCase):
    """``components_auto``: zapret в изоляции пропускается."""

    def test_ensure_zapret_skipped_when_isolated(self) -> None:
        self.isolate()
        with mock.patch.object(components, "install_zapret") as install:
            result = components_auto._ensure_zapret({})
        self.assertEqual(result["action"], "skipped")
        self.assertIn("изолированный профиль", result["message"])
        install.assert_not_called()

    def test_apply_zapret_skipped_when_isolated(self) -> None:
        self.isolate()
        with mock.patch.object(components, "update_zapret") as update:
            item = components_auto._apply({}, "zapret")
        self.assertEqual(item["action"], "skipped")
        update.assert_not_called()


class StrategyServiceIsolationTests(_IsolationCase):
    """``strategy.install_service``: в изоляции — отказ, без изоляции — как было."""

    def setUp(self) -> None:
        super().setUp()
        self.zapret = self.root / "zapret"
        (self.zapret / "bin").mkdir(parents=True)
        self.exe = self.zapret / "bin" / "winws2.exe"
        self.exe.write_bytes(b"MZ")
        self.command = f'"{self.exe}" --wf-tcp=80'

    def test_install_service_refused_when_isolated(self) -> None:
        self.isolate()
        with mock.patch.object(actions, "run_elevated") as elevated:
            with self.assertRaises(ValueError) as caught:
                strategy.install_service(self.command, "zapret", self.zapret)
        self.assertIn("изолированный профиль", str(caught.exception))
        elevated.assert_not_called()

    def test_install_service_works_without_isolation(self) -> None:
        config.set_config_dir(self.root / "cfg")
        config.set_isolated(False)
        with mock.patch.object(actions, "service_state",
                               return_value="absent"), \
                mock.patch.object(actions, "is_admin", return_value=False), \
                mock.patch.object(actions, "run_elevated",
                                  return_value=True):
            ok = strategy.install_service(self.command, "zapret", self.zapret)
        self.assertTrue(ok)


class GuardIsolationTests(_IsolationCase):
    """Надзиратель в изолированном профиле ничего не лечит."""

    STEPS = ("_heal_tgws", "_heal_tun", "_heal_vpn", "_heal_zapret",
             "_heal_routes")

    def test_heal_does_nothing_when_isolated(self) -> None:
        self.isolate()
        patches = [mock.patch.object(guard, name) for name in self.STEPS]
        mocks = [patch.start() for patch in patches]
        for patch in patches:
            self.addCleanup(patch.stop)
        with mock.patch.object(guard, "actions") as actions_module, \
                mock.patch.object(guard, "_sync_network") as sync, \
                mock.patch.object(guard.activity, "log"):
            done = guard.heal({}, {}, {}, None)
        self.assertEqual(done, [])
        for item in mocks:
            item.assert_not_called()
        sync.assert_not_called()
        self.assertEqual(actions_module.mock_calls, [])

    def test_heal_still_runs_without_isolation(self) -> None:
        config.set_config_dir(self.root / "cfg")
        config.set_isolated(False)
        # guard импортирует strategy лениво внутри heal, поэтому патчим
        # сам модуль: guard.heal зовёт strategy.trial_active() перед шагами.
        with mock.patch.object(strategy, "trial_active", return_value=False), \
                mock.patch.object(guard, "_sync_network"), \
                mock.patch.object(guard, "_heal_tgws", return_value=[]), \
                mock.patch.object(guard, "_heal_tun", return_value=[]), \
                mock.patch.object(guard, "_heal_vpn", return_value=[]), \
                mock.patch.object(guard, "_heal_routes", return_value=[]), \
                mock.patch.object(guard, "_heal_zapret",
                                  return_value=[]) as zapret:
            guard.heal({}, {}, {}, None)
        zapret.assert_called_once()


class SystemProxyIsolationTests(_IsolationCase):
    """Реестр системного прокси в изоляции не трогается."""

    def test_set_system_proxy_refused_when_isolated(self) -> None:
        self.isolate()
        with mock.patch.object(xray, "_write_proxy_values") as write:
            result = xray.set_system_proxy(True, 10818)
        self.assertIs(result["ok"], False)
        self.assertIn("изолированный профиль", result["error"])
        write.assert_not_called()

    def test_restore_system_proxy_refused_when_isolated(self) -> None:
        self.isolate()
        with mock.patch.object(xray, "_write_proxy_values") as write, \
                mock.patch.object(panic, "_read_proxy_backup") as backup:
            result = panic.restore_system_proxy()
        self.assertIs(result["ok"], False)
        self.assertIn("изолированный профиль", result["message"])
        write.assert_not_called()
        backup.assert_not_called()


def fake_app() -> app.TrayApp:
    """Минимальный экземпляр: только поля, которых касаются проверки."""
    instance = app.TrayApp.__new__(app.TrayApp)
    instance.cfg = {"auto_update_components": True}
    instance._components_auto_at = 0.0
    instance._log_throttled = mock.MagicMock()
    instance.sweep = {"running": False, "message": ""}
    instance._signature = None
    instance._net_checked = 0.0
    instance._net_key = ""
    instance.proxy = {"busy": False, "server": ""}
    instance.busy = {}
    instance.servers = []
    return instance


class AppIsolationTests(_IsolationCase):
    """Приложение: автообновление, перебор и смена сети не запускаются."""

    def test_components_auto_skipped_when_isolated(self) -> None:
        self.isolate()
        instance = fake_app()
        with mock.patch.object(components_auto, "auto") as auto:
            instance._maybe_components_auto()
        auto.assert_not_called()
        self.assertEqual(instance._components_auto_at, 0.0)
        instance._log_throttled.assert_called_once()

    def test_start_sweep_refused_when_isolated(self) -> None:
        self.isolate()
        instance = fake_app()
        with mock.patch.object(strategy, "trial_active") as trial, \
                mock.patch.object(actions, "discord_pids") as pids, \
                mock.patch.object(app.activity, "log"):
            started = instance.start_sweep()
        self.assertIs(started, False)
        self.assertIn("изолированный профиль", instance.sweep["message"])
        trial.assert_not_called()
        pids.assert_not_called()

    def test_check_network_skipped_when_isolated(self) -> None:
        self.isolate()
        instance = fake_app()
        with mock.patch.object(app.networks, "current") as current:
            instance.check_network()
        current.assert_not_called()


if __name__ == "__main__":
    unittest.main()
