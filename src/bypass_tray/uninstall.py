"""Удаление программы: скрипт PowerShell и его запуск с UAC.

Порядок: ``build_script`` → ``launch``. Скрипт ждёт выхода приложения,
гасит службы и процессы (zapret, WinDivert, Xray, tg-ws-proxy, Droute),
убирает автозапуск и системный прокси, при желании — пользовательские
данные, и удаляет папку программы с повторами: файлы часто ещё заняты
после остановки службы.

Скрипт пишется с кодировкой UTF-8 с BOM: Windows PowerShell 5.1 без BOM
читает кириллицу как ANSI. Переменная с PID — ``$AppPid``: ``$PID`` в
PowerShell только для чтения и означает сам скрипт.
"""

from __future__ import annotations

import os
import subprocess
import tempfile
from pathlib import Path

from . import app_paths

#: Сколько скрипт ждёт выхода приложения после UAC-запроса.
WAIT_SECONDS = 60
#: Повторы удаления папки: службы отпускают файлы не мгновенно.
DELETE_RETRIES = 5
DELETE_DELAY = 2
#: Код Windows «операция отменена пользователем» (отказ в UAC).
UAC_CANCELLED = 1223
#: Переменная для тестов и отладки: разрешить удаление не из сборки.
ALLOW_ENV = "BYPASS_TRAY_ALLOW_UNINSTALL"

#: Шаблон скрипта: подстановка вместо f-строки — в PowerShell слишком много
#: собственных фигурных скобок, дублировать их вручную легко ошибиться.
_TEMPLATE = """param([int]$AppPid = @APP_PID@)

$ErrorActionPreference = 'Continue'
$AppDir = @APP_DIR@
$LogPath = Join-Path $env:TEMP 'bypass-tray-uninstall.log'
$Shortcut = Join-Path $env:APPDATA 'Microsoft\\Windows\\Start Menu\\Programs\\Startup\\bypass-tray.lnk'

function Write-Log([string]$Text) {
    $stamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    try { Add-Content -LiteralPath $LogPath -Value "[$stamp] $Text" -Encoding UTF8 } catch {}
}

Write-Log '--- удаление bypass-tray: начало ---'

# 1. дождаться выхода приложения
if ($AppPid -gt 0) {
    Write-Log "жду завершения процесса $AppPid (до @WAIT@ с)"
    try {
        $proc = Get-Process -Id $AppPid -ErrorAction SilentlyContinue
        if ($proc) { $proc.WaitForExit(@WAIT@ * 1000) }
    } catch { Write-Log "ожидание процесса: $($_.Exception.Message)" }
}
Start-Sleep -Milliseconds 500

# 2. служба zapret: ошибки не фатальны
try { & sc.exe stop zapret | Out-Null } catch { Write-Log "sc.exe stop zapret: $($_.Exception.Message)" }
try { & sc.exe delete zapret | Out-Null } catch { Write-Log "sc.exe delete zapret: $($_.Exception.Message)" }

# 3. службы WinDivert: остановить и удалить все windivert*
try {
    $names = @()
    foreach ($line in (& sc.exe query type= service state= all 2>$null)) {
        if ($line -match 'SERVICE_NAME:\\s*(windivert\\S+)') { $names += $matches[1] }
    }
    foreach ($name in $names) {
        & sc.exe stop $name | Out-Null
        & sc.exe delete $name | Out-Null
        Write-Log "служба $name остановлена и удалена"
    }
} catch { Write-Log "службы windivert: $($_.Exception.Message)" }

# 4. процессы обходов
Stop-Process -Name xray,winws,winws2,tgwsproxy,droute -ErrorAction SilentlyContinue

# 5. ярлык автозапуска
if (Test-Path -LiteralPath $Shortcut) {
    Remove-Item -LiteralPath $Shortcut -Force -ErrorAction SilentlyContinue
    Write-Log 'ярлык автозапуска удалён'
}

# 6. задачи планировщика bypass-tray*: ошибки не фатальны
try {
    foreach ($row in (& schtasks.exe /Query /FO CSV /NH 2>$null)) {
        $name = ($row -split '","')[0].Trim('"')
        if ($name -like 'bypass-tray*') {
            & schtasks.exe /Delete /TN $name /F | Out-Null
            Write-Log "задача удалена: $name"
        }
    }
} catch { Write-Log "задачи планировщика: $($_.Exception.Message)" }

# 7. системный прокси: чужой PAC не трогаем
try {
    $key = 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings'
    Set-ItemProperty -Path $key -Name ProxyEnable -Value 0 -Type DWord
    Remove-ItemProperty -Path $key -Name ProxyServer -ErrorAction SilentlyContinue
    $pac = (Get-ItemProperty -Path $key -Name AutoConfigURL -ErrorAction SilentlyContinue).AutoConfigURL
    if ($pac -and ($pac -match '127\\.0\\.0\\.1|localhost|bypass-tray')) {
        Remove-ItemProperty -Path $key -Name AutoConfigURL -ErrorAction SilentlyContinue
        Write-Log "свой PAC снят: $pac"
    }
    Write-Log 'системный прокси выключен'
} catch { Write-Log "прокси: $($_.Exception.Message)" }

@DATA_BLOCK@
# 9. папка приложения: пять попыток по 2 с, службы отпускают файлы не сразу
for ($i = 1; $i -le @RETRIES@; $i++) {
    if (-not (Test-Path -LiteralPath $AppDir)) { break }
    Remove-Item -LiteralPath $AppDir -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $AppDir) {
        Write-Log "попытка $i из @RETRIES@: папка ещё занята"
        Start-Sleep -Seconds @DELAY@
    }
}

# 11. папка осталась — попросить удалить вручную
if (Test-Path -LiteralPath $AppDir) {
    Write-Log "папка не удалена: $AppDir"
    try {
        Add-Type -AssemblyName PresentationFramework
        [System.Windows.MessageBox]::Show("Не удалось удалить папку:`n$AppDir`nЗакройте программы и удалите её вручную.", 'Удаление bypass-tray', 'OK', 'Warning') | Out-Null
    } catch { Write-Log "окно: $($_.Exception.Message)" }
} else {
    Write-Log 'папка приложения удалена'
}

Write-Log '--- удаление bypass-tray: конец ---'
"""

#: Блок удаления пользовательских данных — только когда их просили стереть.
_DATA_BLOCK = """# 8. пользовательские данные
foreach ($DataDir in @((Join-Path $env:APPDATA 'bypass-tray'), (Join-Path $env:LOCALAPPDATA 'bypass-tray'))) {
    if (Test-Path -LiteralPath $DataDir) {
        Remove-Item -LiteralPath $DataDir -Recurse -Force -ErrorAction SilentlyContinue
        Write-Log "данные удалены: $DataDir"
    }
}
"""


def _quote(value) -> str:
    """Литерал PowerShell в одинарных кавычках."""
    return "'" + str(value).replace("'", "''") + "'"


def allowed() -> bool:
    """Удаление разрешено только собранной программе.

    Из исходников папкой программы считается корень репозитория, и запуск
    скрипта снёс бы её целиком; отладочный запуск разрешает env-флаг.
    """
    return app_paths.is_frozen() or os.environ.get(ALLOW_ENV) == "1"


def script_dir() -> Path:
    """Каталог скрипта: ``%TEMP%\\bypass-tray-uninstall``."""
    return Path(tempfile.gettempdir()) / "bypass-tray-uninstall"


def build_script(include_data: bool, app_pid: int | None = None) -> Path:
    """Пишет ``uninstall.ps1`` и возвращает его путь.

    ``app_pid`` вписывается значением по умолчанию: скрипт ждёт именно
    завершения этого процесса. ``include_data`` добавляет удаление
    ``%APPDATA%\\bypass-tray`` и ``%LOCALAPPDATA%\\bypass-tray``.
    """
    app_dir = _quote(app_paths.app_dir().resolve())
    pid = int(app_pid or 0)
    script = (_TEMPLATE
              .replace("@APP_PID@", str(pid))
              .replace("@APP_DIR@", app_dir)
              .replace("@DATA_BLOCK@", _DATA_BLOCK if include_data else "")
              .replace("@WAIT@", str(WAIT_SECONDS))
              .replace("@RETRIES@", str(DELETE_RETRIES))
              .replace("@DELAY@", str(DELETE_DELAY)))
    directory = script_dir()
    directory.mkdir(parents=True, exist_ok=True)
    path = directory / "uninstall.ps1"
    path.write_text(script, encoding="utf-8-sig")
    return path


def _start_command(script: Path) -> str:
    """Строка PowerShell: запуск скрипта повышенным процессом."""
    arguments = ",".join([
        "'-NoProfile'", "'-ExecutionPolicy'", "'Bypass'",
        "'-File'", _quote(str(script)),
    ])
    return ("Start-Process powershell.exe -Verb RunAs "
            f"-ArgumentList {arguments}")


def launch(script: Path) -> bool:
    """Запустить скрипт с UAC; False — пользователь отменил запрос.

    UAC Windows сообщает отказом 1223 на ShellExecute; ``Start-Process``
    в этом случае завершается с ненулевым кодом. И то, и другое — отказ
    пользователя, а не сбой: вызывающий не должен считать это ошибкой.
    """
    try:
        completed = subprocess.run(
            ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass",
             "-Command", _start_command(Path(script))],
            capture_output=True, text=True, timeout=60,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    except OSError as exc:
        if getattr(exc, "winerror", None) == UAC_CANCELLED:
            return False
        raise
    return completed.returncode == 0


def start(include_data: bool) -> dict:
    """Собрать скрипт и запустить его; ``{ok, script, error}``.

    Приложение после успешного запуска обязано завершиться само (см. API):
    скрипт ждёт именно его PID и без этого не удалит папку.
    """
    if not allowed():
        return {"ok": False, "script": "",
                "error": "удаление доступно только в установленной программе"}
    try:
        script = build_script(bool(include_data), app_pid=os.getpid())
    except Exception as exc:  # noqa: BLE001 - ответ фасаду, а не падение UI
        return {"ok": False, "script": "",
                "error": f"скрипт: {type(exc).__name__}: {exc}"}
    try:
        ok = launch(script)
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "script": str(script),
                "error": f"запуск: {type(exc).__name__}: {exc}"}
    if not ok:
        return {"ok": False, "script": str(script),
                "error": "UAC отменён или PowerShell не запустился"}
    return {"ok": True, "script": str(script), "error": ""}
