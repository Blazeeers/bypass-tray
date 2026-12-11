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
        # Процессы гасятся не по имени, а только если exe внутри нашей папки.
        self.assertIn("Get-Process -Name $name", text)
        self.assertIn("Test-UnderDir $exe $AppDir", text)

    def test_service_checked_by_image_path(self) -> None:
        _path, text = self.build()
        self.assertIn("Get-CimInstance -ClassName Win32_Service", text)
        self.assertIn("$zapretOurs", text)
        self.assertIn("C:\\Program Files\\Zapret", text)
        self.assertIn("служба zapret чужая, не трогаю", text)

    def test_tasks_by_exact_name_and_exit_code(self) -> None:
        _path, text = self.build()
        self.assertIn("bypass-tray-sweep", text)
        self.assertIn("'\\bypass-tray-sweep'", text)
        self.assertIn("$LASTEXITCODE", text)
        # Никаких масок по имени задачи.
        self.assertNotIn("bypass-tray*", text)

    def test_manifest_and_foreign_entries(self) -> None:
        self.assertIn("Обходы.exe", uninstall.manifest())
        for name in ("web", "webview", "pythonnet", "clr_loader", "PIL",
                     "psutil", "setuptools", "bin", "data",
                     "base_library.zip", "python3*.dll", "*.pyd", "*.dll",
                     "LICENSE", "THIRD_PARTY.md"):
            self.assertIn(name, uninstall.manifest())
        self.assertTrue(uninstall.is_own_entry("Обходы.exe"))
        self.assertTrue(uninstall.is_own_entry("python314.dll"))
        self.assertTrue(uninstall.is_own_entry("_wmi.pyd"))
        self.assertFalse(uninstall.is_own_entry("мои-заметки.txt"))

    def test_manifest_includes_unins_exe(self) -> None:
        # unins.exe лежит в корне сборки, поэтому должен быть в манифесте:
        # иначе скрипт удаления сочтёт его чужим файлом и не удалит папку.
        self.assertIn("unins.exe", uninstall.manifest())
        self.assertTrue(uninstall.is_own_entry("unins.exe"))
        self.assertTrue(uninstall.is_own_entry("UNINS.EXE"))

    def test_foreign_entries_detects_stranger(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "Обходы.exe").write_bytes(b"exe")
            (root / "web").mkdir()
            (root / "python314.dll").write_bytes(b"dll")
            (root / "мои-заметки.txt").write_text("не наше", encoding="utf-8")
            self.assertEqual(uninstall.foreign_entries(root),
                             ["мои-заметки.txt"])

    def test_folder_delete_requires_manifest(self) -> None:
        _path, text = self.build()
        manifest_check = text.index("foreach ($pattern in $OwnPatterns)")
        delete = text.index(
            "Remove-Item -LiteralPath $AppDir -Recurse -Force")
        self.assertLess(manifest_check, delete)
        self.assertIn("if ($foreign.Count -eq 0)", text)
        self.assertIn("Rename-Item -LiteralPath $AppDir", text)
        self.assertIn("-removed-", text)
        self.assertIn("Show-Message", text)
        # Родительскую папку не трогаем вовсе: удаляется только свой каталог.
        self.assertNotIn("Remove-Item -LiteralPath $Parent", text)
        self.assertNotIn("Remove-Item -LiteralPath (Split-Path -Parent", text)


    def test_proxy_ownership_rule_matches_panic(self) -> None:
        with mock.patch("bypass_tray.panic.own_proxy_port",
                        return_value=10818):
            _path, text = self.build()
        # Порт и хосты вписаны из правила владения panic.py, а не жёстко.
        self.assertIn("$ProxyPort = 10818", text)
        self.assertIn("$ProxyHosts = @('127.0.0.1', 'localhost', '[::1]')",
                      text)
        self.assertIn("$ProxyHostsBare = @('127.0.0.1', 'localhost', '::1')",
                      text)
        self.assertIn("($ProxyHosts -contains $hostPart)", text)
        self.assertIn("($ProxyHostsBare -contains $pacHost)", text)
        self.assertIn("системный прокси настроен другой программой", text)
        # ProxyEnable трогается только под проверкой «это наш сервер».
        self.assertLess(text.index("if ($serverOurs)"),
                        text.index("Set-ItemProperty -Path $key -Name ProxyEnable"))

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
            "Name='zapret'",
            "windivert*",
            "Get-Process -Name $name",
            "Remove-Item -LiteralPath $Shortcut",
            "/Delete /TN",
            "ProxyEnable",
            "Join-Path $env:APPDATA 'bypass-tray'",
            "foreach ($pattern in $OwnPatterns)",
            'Show-Message "В папке программы',
        )
        positions = [text.index(marker) for marker in order]
        self.assertEqual(positions, sorted(positions))

    def test_script_parses_in_powershell(self) -> None:
        """Сгенерированный текст должен разбираться Windows PowerShell 5.1."""
        if os.name != "nt":
            self.skipTest("PowerShell проверяется только на Windows")
        path, _text = self.build(include_data=True)
        command = ("$null = [scriptblock]::Create((Get-Content -Raw "
                   + uninstall._quote(str(path)) + "))")
        completed = subprocess.run(
            ["powershell.exe", "-NoProfile", "-Command", command],
            capture_output=True, text=True, timeout=60)
        self.assertEqual(completed.returncode, 0,
                         completed.stderr or completed.stdout)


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


class StandaloneTests(unittest.TestCase):
    """unins.exe: тот же сценарий удаления, но код выхода вместо dict."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-uninst-")
        self.addCleanup(self._tmp.cleanup)
        patcher = mock.patch.object(uninstall.tempfile, "gettempdir",
                                    return_value=self._tmp.name)
        patcher.start()
        self.addCleanup(patcher.stop)

    def script_path(self) -> Path:
        return Path(self._tmp.name) / "bypass-tray-uninstall" / "uninstall.ps1"

    def _run(self, argv: list[str], launch_ok: bool = True) -> int:
        with mock.patch.object(uninstall.app_paths, "is_frozen",
                               return_value=True), \
                mock.patch.object(uninstall, "launch",
                                  return_value=launch_ok), \
                mock.patch("builtins.print"):
            return uninstall.standalone(argv)

    def test_launches_script_and_returns_zero(self) -> None:
        self.assertEqual(self._run([]), 0)
        self.assertTrue(self.script_path().is_file())

    def test_script_does_not_wait_for_app_pid(self) -> None:
        # unins.exe не ждёт PID трей-приложения: приложения может не быть.
        self._run([])
        text = self.script_path().read_text(encoding="utf-8-sig")
        self.assertIn("$AppPid = 0", text)

    def test_uac_cancelled_returns_one(self) -> None:
        self.assertEqual(self._run([], launch_ok=False), 1)

    def test_not_allowed_returns_one_without_launch(self) -> None:
        with mock.patch.object(uninstall.app_paths, "is_frozen",
                               return_value=False), \
                mock.patch.dict(os.environ), \
                mock.patch.object(uninstall, "launch") as launch, \
                mock.patch("builtins.print"):
            os.environ.pop(uninstall.ALLOW_ENV, None)
            code = uninstall.standalone([])
        self.assertEqual(code, 1)
        launch.assert_not_called()
        self.assertFalse(self.script_path().exists())

    def test_with_data_flag_adds_data_block(self) -> None:
        self.assertEqual(self._run(["--with-data"]), 0)
        text = self.script_path().read_text(encoding="utf-8-sig")
        self.assertIn("Join-Path $env:APPDATA 'bypass-tray'", text)

    def test_without_data_keeps_user_data(self) -> None:
        self._run([])
        text = self.script_path().read_text(encoding="utf-8-sig")
        self.assertNotIn("Join-Path $env:APPDATA 'bypass-tray'", text)


if __name__ == "__main__":
    unittest.main()
