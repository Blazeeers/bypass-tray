"""Скрипт самообновления: ожидание старта новой версии, откат, .old.

Текст ``update.ps1`` проверяется разбором Windows PowerShell и порядком
блоков, а сам скрипт — настоящим запуском в песочнице: ``APPDATA``
подменяется на временный, вместо ``Обходы.exe`` лежат batch-заглушки,
которые дописывают метку в ``startup.log``. Живая установка не трогается.
Запуск: ``python -m unittest tests.test_self_update -v``.
"""

from __future__ import annotations

import os
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import self_update  # noqa: E402

#: Новая версия: пишет маркер старта и живёт ~3 с, чтобы скрипт успел его
#: увидеть (проверка «процесс жив и маркер появился» идёт раз в 0.5 с).
FAKE_NEW_EXE = (
    "@echo off\r\n"
    ">>\"%APPDATA%\\bypass-tray\\startup.log\" echo startup-ok\r\n"
    "ping -n 4 127.0.0.1 >nul\r\n"
)
#: Новая версия, которая стартовала, но признак успеха не пишет.
FAKE_SILENT_EXE = (
    "@echo off\r\n"
    "ping -n 3 127.0.0.1 >nul\r\n"
)
#: Старая версия: только метка, что её запустили.
FAKE_OLD_EXE = (
    "@echo off\r\n"
    ">>\"%APPDATA%\\bypass-tray\\startup.log\" echo old-started\r\n"
)


class WriteScriptTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-selfupd-")
        self.addCleanup(self.tmp.cleanup)
        self.base = Path(self.tmp.name)
        self.app = self.base / "Обходы"
        self.app.mkdir()
        self.archive = self.base / "obhody-2.0.10.zip"
        self.archive.write_bytes(b"zip")
        self.path = self_update.write_script(
            self.app, self.archive, version="2.0.10")
        self.text = self.path.read_text(encoding="utf-8-sig")

    def test_script_is_utf8_bom(self) -> None:
        self.assertTrue(self.path.read_bytes().startswith(b"\xef\xbb\xbf"))

    def test_waits_for_success_marker_before_deleting_old(self) -> None:
        marker = self.text.index("startup-ok")
        rollback = self.text.index("откат: новая версия не стартовала")
        remove_old = self.text.index("Remove-Item -LiteralPath $OldDir")
        self.assertLess(marker, rollback)
        self.assertLess(rollback, remove_old)

    def test_version_and_log_are_written(self) -> None:
        self.assertIn("$NewVersion = '2.0.10'", self.text)
        self.assertIn("startup.log", self.text)
        self.assertIn("запуск $NewVersion", self.text)
        self.assertIn("$Deadline = (Get-Date).AddSeconds(60)", self.text)

    def test_rollback_restores_and_restarts_old(self) -> None:
        self.assertIn("Stop-NewProcess", self.text)
        self.assertIn("Restore-Old", self.text)
        self.assertIn(
            "Move-WithRetry $OldDir $AppDir 'возврат старой папки' 15",
            self.text)
        self.assertIn("Write-Log 'старая версия запущена'", self.text)
        rollback = self.text.index("откат: новая версия не стартовала")
        success = self.text.index("Write-Log 'обновление завершено")
        self.assertIn("Start-OldVersion", self.text[rollback:success])

    def test_error_branch_starts_old_version(self) -> None:
        catch = self.text.index('ошибка: " + $_.Exception.Message')
        tail = self.text[catch:]
        self.assertIn("Restore-Old", tail)
        self.assertIn("Start-OldVersion", tail)
        self.assertLess(tail.index("Restore-Old"),
                        tail.index("Start-OldVersion"))

    def test_catch_guards_empty_stage(self) -> None:
        # Ошибка до создания $Stage: Test-Path '' бросил бы исключение
        # внутри catch, и старая версия не запустилась бы.
        catch = self.text.index('ошибка: " + $_.Exception.Message')
        tail = self.text[catch:]
        self.assertIn("if ($Stage -and (Test-Path -LiteralPath $Stage))", tail)

    def test_start_prefers_old_dir_when_it_has_exe(self) -> None:
        # Если .old ещё существует, в $AppDir мог остаться провалившийся
        # новый exe — запускать надо старую версию из .old.
        start = self.text.index("function Start-OldVersion")
        body = self.text[start:self.text.index("try {", start)]
        self.assertIn(
            "if ($OldDir -and (Test-Path -LiteralPath "
            "(Join-Path $OldDir $ExeName))) {",
            body)
        self.assertIn("$dir = $OldDir", body)

    def test_locked_folder_is_retried(self) -> None:
        self.assertEqual(self_update.RENAME_WAIT_SECONDS, 45)
        self.assertIn("$deadline = (Get-Date).AddSeconds(45)", self.text)
        self.assertIn(
            "папка занята, попытка $attempt (жду до 45 с)", self.text)
        self.assertNotIn("Rename-Item -LiteralPath $AppDir", self.text)
        self.assertIn(
            "Rename-AppDir $AppDir (Split-Path -Leaf $OldDir)", self.text)
        self.assertIn(
            "Move-WithRetry $Payload $AppDir 'установка новой версии' 45",
            self.text)

    def test_rename_wait_is_configurable(self) -> None:
        other = self_update.write_script(
            self.app, self.archive, version="2.0.10",
            rename_wait_seconds=7, wait_seconds=2)
        text = other.read_text(encoding="utf-8-sig")
        self.assertIn("$deadline = (Get-Date).AddSeconds(7)", text)
        self.assertIn("(жду до 7 с)", text)
        self.assertIn("Wait-Process -Id $ProcessId -Timeout 2 ", text)
        self.assertIn("Move-WithRetry $Payload $AppDir 'установка новой "
                      "версии' 7", text)

    def test_no_placeholders_left(self) -> None:
        for placeholder in ("@APP_DIR@", "@ZIP_PATH@", "@EXE_NAME@",
                            "@NEW_VERSION@", "@WAIT@", "@SUCCESS_WAIT@",
                            "@RENAME_WAIT@"):
            self.assertNotIn(placeholder, self.text)

    def test_script_parses_in_powershell(self) -> None:
        if os.name != "nt":
            self.skipTest("PowerShell проверяется только на Windows")
        printable = str(self.path).replace("'", "''")
        command = ("$null = [scriptblock]::Create((Get-Content -Raw "
                   f"'{printable}'))")
        completed = subprocess.run(
            ["powershell.exe", "-NoProfile", "-Command", command],
            capture_output=True, text=True, timeout=60)
        self.assertEqual(completed.returncode, 0,
                         completed.stderr or completed.stdout)


@unittest.skipUnless(os.name == "nt",
                     "update.ps1 исполняется только Windows PowerShell")
class RunScriptTests(unittest.TestCase):
    """Настоящий прогон update.ps1 во временной папке."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory(
            prefix="bypass-tray-selfupd-run-")
        self.addCleanup(self.tmp.cleanup)
        self.base = Path(self.tmp.name)
        self.appdata = self.base / "AppData"
        self.logdir = self.appdata / "bypass-tray"
        self.logdir.mkdir(parents=True)
        self.app = self.base / "Обходы"
        (self.app / "bin").mkdir(parents=True)
        self.core = self.app / "bin" / "xray.dat"
        self.core.write_bytes(b"old-core")
        (self.app / "Обходы.cmd").write_bytes(FAKE_OLD_EXE.encode("ascii"))
        self.archive = self.base / "obhody-2.0.10.zip"
        self.dead_pid = self._dead_pid()

    def _dead_pid(self) -> int:
        """PID уже завершённого процесса: ждать нечего, как после выхода трея."""
        proc = subprocess.Popen(["cmd", "/c", "exit"])
        proc.wait(timeout=10)
        return proc.pid

    def _make_zip(self, exe_text: str | None = FAKE_NEW_EXE) -> None:
        with zipfile.ZipFile(self.archive, "w") as zf:
            if exe_text is not None:
                zf.writestr("payload/Обходы.cmd", exe_text)
            zf.writestr("payload/version.txt", "2.0.10")

    def _write(self, rename_wait: int = 5, wait: int | None = None) -> Path:
        extra = {} if wait is None else {"wait_seconds": wait}
        return self_update.write_script(
            self.app, self.archive, exe_name="Обходы.cmd",
            version="2.0.10", rename_wait_seconds=rename_wait, **extra)

    def _env(self) -> dict:
        env = {k: v for k, v in os.environ.items()
               if k.upper() != "PSMODULEPATH"}
        env["APPDATA"] = str(self.appdata)
        # Из pwsh 7 в PSModulePath попадает Microsoft.PowerShell.Archive
        # 1.2.x, и Windows PowerShell 5.1 с ней падает на Expand-Archive
        # -Force («нет перегрузки ExtractToDirectory»). У трея окружение
        # обычное (WindowsPowerShell), поэтому оставляем только его пути.
        parts = [p for p in os.environ.get("PSMODULEPATH", "").split(
                     os.pathsep) if "windowspowershell" in p.lower()]
        if parts:
            env["PSModulePath"] = os.pathsep.join(parts)
        return env

    def _run(self, script: Path, pid: int | None = None) -> subprocess.CompletedProcess:
        return subprocess.run(
            ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass",
             "-File", str(script),
             "-ProcessId", str(self.dead_pid if pid is None else pid)],
            capture_output=True, timeout=120, env=self._env(),
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))

    def _log(self) -> str:
        path = self.logdir / "self-update.log"
        if not path.is_file():
            return ""
        return path.read_text(encoding="utf-8-sig", errors="replace")

    def _read_logfile(self, name: str) -> str:
        path = self.logdir / name
        if not path.is_file():
            return ""
        return path.read_text(encoding="utf-8", errors="replace")

    def _wait_log(self, name: str, text: str, timeout: float = 10.0) -> str:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            data = self._read_logfile(name)
            if text in data:
                return data
            time.sleep(0.2)
        self.fail(f"{text!r} не появился в {name}: "
                  f"startup={self._read_logfile('startup.log')!r} "
                  f"self-update={self._log()!r}")

    def _wait_unlocked(self, path: Path, timeout: float = 25.0) -> None:
        """Дождаться, пока папку отпустят batch-заглушки.

        Иначе TemporaryDirectory.cleanup на медленной машине не сможет
        удалить каталог: процесс-заглушка ещё жив и держит его как cwd.
        """
        probe = path.with_name(path.name + ".probe")
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            try:
                path.rename(probe)
            except OSError:
                time.sleep(0.2)
                continue
            probe.rename(path)
            return
        self.fail(f"папка {path} всё ещё занята через {timeout} с")

    def test_locked_folder_is_waited_out(self) -> None:
        self._make_zip()
        script = self._write(rename_wait=20)
        # Открытый файл внутри папки не даёт переименовать саму папку.
        holder = open(self.core, "rb")
        self.addCleanup(holder.close)

        def release_after_first_attempt() -> None:
            # Держим, пока скрипт не упрётся в занятую папку и не запишет
            # попытку в лог: фиксированная пауза на медленной машине могла
            # бы истечь до первой попытки переименования.
            deadline = time.monotonic() + 30.0
            while time.monotonic() < deadline:
                if "папка занята, попытка 1" in self._log():
                    break
                time.sleep(0.1)
            time.sleep(0.5)
            holder.close()

        threading.Thread(target=release_after_first_attempt,
                         daemon=True).start()
        done = self._run(script)
        log = self._log()
        self.assertEqual(done.returncode, 0,
                         log + done.stdout.decode("utf-8", "replace"))
        self.assertIn("папка занята, попытка 1", log)
        self.assertIn("переименование папки: удалось с попытки", log)
        self.assertIn("обновление завершено: новая версия стартовала", log)
        self.assertEqual((self.app / "version.txt").read_text("ascii"),
                         "2.0.10")
        self.assertEqual(list(self.base.glob("Обходы.old-*")), [])
        self.assertEqual(list(self.base.glob("Обходы.new-*")), [])
        self._wait_log("startup.log", "startup-ok")
        self._wait_unlocked(self.app)

    def test_archive_without_exe_starts_old_version(self) -> None:
        self._make_zip(exe_text=None)
        done = self._run(self._write())
        log = self._log()
        self.assertEqual(done.returncode, 1, log)
        self.assertIn("ошибка:", log)
        self.assertIn("в архиве нет Обходы.cmd", log)
        self.assertIn("старая версия восстановлена", log)
        self.assertIn("старая версия запущена", log)
        self.assertEqual((self.app / "bin" / "xray.dat").read_bytes(),
                         b"old-core")
        self.assertEqual(list(self.base.glob("Обходы.old-*")), [])
        self.assertEqual(list(self.base.glob("Обходы.new-*")), [])
        self._wait_log("startup.log", "old-started")
        self._wait_unlocked(self.app)

    def test_corrupt_archive_starts_old_version(self) -> None:
        self.archive.write_bytes(b"not a zip at all")
        done = self._run(self._write())
        log = self._log()
        self.assertEqual(done.returncode, 1, log)
        self.assertIn("ошибка:", log)
        self.assertIn("старая версия запущена", log)
        self.assertTrue((self.app / "Обходы.cmd").is_file())
        self.assertFalse((self.app / "version.txt").exists())
        self.assertEqual(list(self.base.glob("Обходы.old-*")), [])
        self.assertEqual(list(self.base.glob("Обходы.new-*")), [])
        self._wait_log("startup.log", "old-started")
        self._wait_unlocked(self.app)

    def test_lock_longer_than_wait_starts_old_version(self) -> None:
        self._make_zip()
        script = self._write(rename_wait=2)
        # Папка занята дольше, чем скрипт готов ждать: переименование не
        # удалось, папка старая и на месте — её и должны запустить.
        holder = open(self.core, "rb")
        self.addCleanup(holder.close)
        done = self._run(script)
        log = self._log()
        self.assertEqual(done.returncode, 1, log)
        self.assertIn("папка занята, попытка 1", log)
        self.assertIn("ошибка:", log)
        self.assertNotIn("старая версия восстановлена", log)
        self.assertIn("старая версия запущена", log)
        self.assertFalse((self.app / "version.txt").exists())
        self.assertEqual(list(self.base.glob("Обходы.new-*")), [])
        holder.close()
        self._wait_log("startup.log", "old-started")
        self._wait_unlocked(self.app)

    def test_live_old_process_is_not_duplicated(self) -> None:
        self._make_zip()
        # «Старый трей» ещё жив и держит папку как cwd: Wait-Process выйдет
        # по таймауту (2 с), переименование не успеет за 1 с, а
        # Start-OldVersion не должен запускать второй экземпляр.
        old = subprocess.Popen(
            ["ping", "-n", "30", "127.0.0.1"],
            cwd=str(self.app), stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        self.addCleanup(old.wait, 10)
        self.addCleanup(old.kill)
        done = self._run(self._write(rename_wait=1, wait=2), pid=old.pid)
        log = self._log()
        self.assertEqual(done.returncode, 1, log)
        self.assertIn("папка занята, попытка 1", log)
        self.assertIn(f"старая версия ещё работает (PID {old.pid})", log)
        self.assertNotIn("старая версия запущена", log)
        self.assertEqual(self._read_logfile("startup.log"), "")
        self.assertFalse((self.app / "version.txt").exists())
        self.assertEqual(list(self.base.glob("Обходы.old-*")), [])
        self.assertEqual(list(self.base.glob("Обходы.new-*")), [])
        old.kill()
        old.wait(timeout=10)
        self._wait_unlocked(self.app)

    def test_new_version_without_marker_rolls_back(self) -> None:
        self._make_zip(exe_text=FAKE_SILENT_EXE)
        done = self._run(self._write())
        log = self._log()
        self.assertEqual(done.returncode, 1, log)
        self.assertIn("откат: новая версия не стартовала", log)
        self.assertIn("старая версия восстановлена", log)
        self.assertIn("старая версия запущена", log)
        self.assertFalse((self.app / "version.txt").exists())
        self.assertEqual((self.app / "bin" / "xray.dat").read_bytes(),
                         b"old-core")
        self.assertEqual(list(self.base.glob("Обходы.old-*")), [])
        self._wait_log("startup.log", "old-started")
        self._wait_unlocked(self.app)


if __name__ == "__main__":
    unittest.main()
