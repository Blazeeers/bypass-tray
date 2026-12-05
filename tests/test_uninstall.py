"""Скрипт удаления: порядок шагов, кодировка, отказ UAC.

Живая система не трогается: скрипт только генерируется в временной папке,
``subprocess.run`` подменяется заглушкой. Запуск:
``python -m unittest tests.test_uninstall -v``.
"""

from __future__ import annotations

import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import uninstall  # noqa: E402


class ScriptTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-uninst-")
        self.addCleanup(self._tmp.cleanup)
        patcher = mock.patch.object(uninstall.tempfile, "gettempdir",
                                    return_value=self._tmp.name)
        patcher.start()
        self.addCleanup(patcher.stop)

    def build(self, include_data: bool = False, pid: int = 4242) -> tuple[Path, str]:
        path = uninstall.build_script(include_data, app_pid=pid)
        return path, path.read_text(encoding="utf-8-sig")

    def test_script_lives_in_temp_subdir(self) -> None:
        path, _text = self.build()
        self.assertEqual(path.parent, Path(self._tmp.name) / "bypass-tray-uninstall")
        self.assertEqual(path.name, "uninstall.ps1")

    def test_script_is_utf8_bom(self) -> None:
        path, _text = self.build()
        self.assertTrue(path.read_bytes().startswith(b"\xef\xbb\xbf"))

    def test_app_pid_not_reserved_pid(self) -> None:
        _path, text = self.build()
        self.assertIn("param([int]$AppPid = 4242)", text)
        self.assertIn("$AppPid", text)
        self.assertNotIn("$PID", text)

    def test_services_processes_and_autostart(self) -> None:
        _path, text = self.build()
        self.assertIn("sc.exe delete zapret", text)
        self.assertIn("windivert", text)
        self.assertIn("Start Menu\\Programs\\Startup\\bypass-tray.lnk", text)
        self.assertIn("/Delete /TN", text)
        self.assertIn("ProxyEnable", text)
        self.assertIn("AutoConfigURL", text)
        self.assertIn("Stop-Process -Name xray,winws,winws2,tgwsproxy,droute",
                      text)

    def test_messagebox_when_folder_left(self) -> None:
        _path, text = self.build()
        self.assertIn("Add-Type -AssemblyName PresentationFramework", text)
        self.assertIn("[System.Windows.MessageBox]::Show", text)

    def test_folder_retries(self) -> None:
        _path, text = self.build()
        self.assertIn("-le 5", text)
        self.assertIn("Start-Sleep -Seconds 2", text)
        self.assertIn("Remove-Item -LiteralPath $AppDir -Recurse -Force", text)

    def test_log_written(self) -> None:
        _path, text = self.build()
        self.assertIn("bypass-tray-uninstall.log", text)
        self.assertIn("Add-Content", text)

    def test_steps_run_in_order(self) -> None:
        _path, text = self.build(include_data=True)
        order = (
            "жду завершения процесса",
            "sc.exe delete zapret",
            "windivert",
            "Stop-Process -Name xray",
            "Remove-Item -LiteralPath $Shortcut",
            "/Delete /TN",
            "ProxyEnable",
            "Join-Path $env:APPDATA 'bypass-tray'",
            "for ($i = 1; $i -le 5",
            "PresentationFramework",
        )
        positions = [text.index(marker) for marker in order]
        self.assertEqual(positions, sorted(positions))

    def test_data_removed_only_when_asked(self) -> None:
        _path, plain = self.build(include_data=False)
        _path, full = self.build(include_data=True)
        self.assertNotIn("Join-Path $env:APPDATA 'bypass-tray'", plain)
        self.assertNotIn("Join-Path $env:LOCALAPPDATA 'bypass-tray'", plain)
        self.assertIn("Join-Path $env:APPDATA 'bypass-tray'", full)
        self.assertIn("Join-Path $env:LOCALAPPDATA 'bypass-tray'", full)


class LaunchTests(unittest.TestCase):
    def setUp(self) -> None:
        self.script = Path(tempfile.gettempdir()) / "uninstall.ps1"

    def test_uac_cancel_returns_false(self) -> None:
        denied = OSError(22, "операция отменена", None, uninstall.UAC_CANCELLED)
        with mock.patch.object(uninstall.subprocess, "run",
                               side_effect=denied):
            self.assertFalse(uninstall.launch(self.script))

    def test_successful_launch(self) -> None:
        done = subprocess.CompletedProcess([], 0, "", "")
        with mock.patch.object(uninstall.subprocess, "run",
                               return_value=done) as run:
            self.assertTrue(uninstall.launch(self.script))
        command = " ".join(run.call_args.args[0])
        self.assertIn("-Verb RunAs", command)
        self.assertIn("-File", command)

    def test_other_oserror_propagates(self) -> None:
        with mock.patch.object(uninstall.subprocess, "run",
                               side_effect=OSError(2, "нет файла")):
            with self.assertRaises(OSError):
                uninstall.launch(self.script)


class StartGuardTests(unittest.TestCase):
    """Удаление разрешено только собранной программе, а не исходникам."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-uninst-")
        self.addCleanup(self._tmp.cleanup)
        patcher = mock.patch.object(uninstall.tempfile, "gettempdir",
                                    return_value=self._tmp.name)
        patcher.start()
        self.addCleanup(patcher.stop)

    def script_path(self) -> Path:
        return Path(self._tmp.name) / "bypass-tray-uninstall" / "uninstall.ps1"

    def test_start_refused_from_sources(self) -> None:
        with mock.patch.object(uninstall.app_paths, "is_frozen",
                               return_value=False), \
                mock.patch.dict(os.environ), \
                mock.patch.object(uninstall, "launch") as launch:
            os.environ.pop(uninstall.ALLOW_ENV, None)
            result = uninstall.start(False)
        self.assertFalse(result["ok"])
        self.assertEqual(result["error"],
                         "удаление доступно только в установленной программе")
        launch.assert_not_called()
        self.assertFalse(self.script_path().exists())

    def test_env_allows_unfrozen_start(self) -> None:
        with mock.patch.object(uninstall.app_paths, "is_frozen",
                               return_value=False), \
                mock.patch.dict(os.environ,
                                {uninstall.ALLOW_ENV: "1"}), \
                mock.patch.object(uninstall, "launch",
                                  return_value=True) as launch:
            result = uninstall.start(False)
        self.assertTrue(result["ok"], result)
        launch.assert_called_once()
        self.assertTrue(self.script_path().is_file())

    def test_frozen_allows_start_without_env(self) -> None:
        with mock.patch.object(uninstall.app_paths, "is_frozen",
                               return_value=True), \
                mock.patch.dict(os.environ), \
                mock.patch.object(uninstall, "launch",
                                  return_value=True) as launch:
            os.environ.pop(uninstall.ALLOW_ENV, None)
            result = uninstall.start(True)
        self.assertTrue(result["ok"], result)
        launch.assert_called_once()
        self.assertTrue(self.script_path().is_file())


if __name__ == "__main__":
    unittest.main()
