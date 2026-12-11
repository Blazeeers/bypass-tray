"""Удаление программы: скрипт PowerShell и его запуск с UAC.

Порядок: ``build_script`` → ``launch``. Скрипт ждёт выхода приложения,
гасит только свои службы и процессы, убирает автозапуск и системный прокси,
при желании — пользовательские данные, и удаляет папку программы.

Удалять папку можно только когда в ней лежит ``Обходы.exe`` и все элементы
верхнего уровня входят в манифест сборки (:func:`manifest`). Чужие файлы в
папке означают, что её могли использовать для другого: тогда каталог не
удаляется, а переименовывается в ``<имя>-removed-<ts>``, и путь показывается
пользователю.

Скрипт пишется с кодировкой UTF-8 с BOM: Windows PowerShell 5.1 без BOM
читает кириллицу как ANSI. Переменная с PID — ``$AppPid``: ``$PID`` в
PowerShell только для чтения и означает сам скрипт.
"""

from __future__ import annotations

import fnmatch
import os
import subprocess
import sys
import tempfile
from pathlib import Path

from . import app_paths, panic, scheduled_task

#: Сколько скрипт ждёт выхода приложения после UAC-запроса.
WAIT_SECONDS = 60
#: Повторы удаления папки: службы отпускают файлы не мгновенно.
DELETE_RETRIES = 5
DELETE_DELAY = 2
#: Код Windows «операция отменена пользователем» (отказ в UAC).
UAC_CANCELLED = 1223
#: Переменная для тестов и отладки: разрешить удаление не из сборки.
ALLOW_ENV = "BYPASS_TRAY_ALLOW_UNINSTALL"

#: Имя exe: по нему узнаём «свою» папку.
OWN_EXE = "Обходы.exe"

#: Манифест своих элементов верхнего уровня в ONEDIR-сборке.
#: Шаблоны (``*``) — потому что имена DLL и PYD зависят от версии Python.
#: Список сверен с текущим ``dist/Обходы``; всё, чего здесь нет, считается
#: чужим файлом и блокирует удаление каталога.
OWN_TOP_LEVEL = (
    OWN_EXE,
    "unins.exe",
    "web",
    "webview",
    "pythonnet",
    "clr_loader",
    "PIL",
    "psutil",
    "setuptools",
    "bin",
    "data",
    "base_library.zip",
    "python3*.dll",
    "*.pyd",
    "*.dll",
    "LICENSE",
    "THIRD_PARTY.md",
)

#: Каталоги, из которых разрешено удалять службу zapret.
ZAPRET_DIRS = (r"C:\Program Files\Zapret",)


def manifest() -> list[str]:
    """Манифест своих файлов: шаблоны элементов верхнего уровня сборки."""
    return list(OWN_TOP_LEVEL)


def is_own_entry(name: str) -> bool:
    """Входит ли элемент верхнего уровня в манифест (без учёта регистра)."""
    lowered = str(name or "").casefold()
    return any(fnmatch.fnmatchcase(lowered, pattern.casefold())
               for pattern in OWN_TOP_LEVEL)


def foreign_entries(app_dir) -> list[str]:
    """Элементы верхнего уровня папки, которых нет в манифесте."""
    root = Path(app_dir)
    if not root.is_dir():
        return []
    return sorted(child.name for child in root.iterdir()
                  if not is_own_entry(child.name))


def _ps_string(value) -> str:
    """Литерал PowerShell в одинарных кавычках."""
    return "'" + str(value).replace("'", "''") + "'"


def _ps_array(values) -> str:
    """Массив PowerShell из строковых литералов."""
    return "@(" + ", ".join(_ps_string(value) for value in values) + ")"


#: Шаблон скрипта: подстановка вместо f-строки — в PowerShell слишком много
#: собственных фигурных скобок, дублировать их вручную легко ошибиться.
_TEMPLATE = """param([int]$AppPid = @APP_PID@)

$ErrorActionPreference = 'Continue'
$AppDir = @APP_DIR@
$ExeName = @EXE_NAME@
$LogPath = Join-Path $env:TEMP 'bypass-tray-uninstall.log'
$Shortcut = Join-Path $env:APPDATA 'Microsoft\\Windows\\Start Menu\\Programs\\Startup\\bypass-tray.lnk'
$OwnPatterns = @OWN_PATTERNS@
$ProxyPort = @PROXY_PORT@
$ProxyHosts = @PROXY_HOSTS@
$ProxyHostsBare = @PROXY_HOSTS_BARE@
$TaskNames = @TASK_NAMES@
$ZapretDirs = @ZAPRET_DIRS@

function Write-Log([string]$Text) {
    $stamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    try { Add-Content -LiteralPath $LogPath -Value "[$stamp] $Text" -Encoding UTF8 } catch {}
}

function Show-Message([string]$Text, [string]$Title) {
    try {
        Add-Type -AssemblyName PresentationFramework
        [System.Windows.MessageBox]::Show($Text, $Title, 'OK', 'Warning') | Out-Null
    } catch { Write-Log "окно: $($_.Exception.Message)" }
}

function Get-ExePath([string]$CommandLine) {
    $text = ([string]$CommandLine).Trim()
    if ($text.StartsWith('\\??\\')) { $text = $text.Substring(4) }
    if ($text.StartsWith('"')) {
        $end = $text.IndexOf('"', 1)
        if ($end -gt 1) { return $text.Substring(1, $end - 1) }
    }
    return ($text -split '\\s+')[0]
}

function Test-UnderDir([string]$Path, [string]$Dir) {
    if (-not $Path) { return $false }
    $prefix = $Dir.TrimEnd('\\') + '\\'
    return $Path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)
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

# 2. служба zapret: удаляем только если ImagePath ведёт в известную папку
try {
    $zapretService = Get-CimInstance -ClassName Win32_Service -Filter "Name='zapret'" -ErrorAction SilentlyContinue
    if ($zapretService) {
        $zapretImage = Get-ExePath ([string]$zapretService.PathName)
        $zapretOurs = $false
        foreach ($dir in $ZapretDirs) {
            if (Test-UnderDir $zapretImage $dir) { $zapretOurs = $true; break }
        }
        if ($zapretOurs) {
            & sc.exe stop zapret | Out-Null
            & sc.exe delete zapret | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Log "служба zapret: sc.exe вернул $LASTEXITCODE" }
            else { Write-Log "служба zapret остановлена и удалена ($zapretImage)" }
        } else {
            Write-Log "служба zapret чужая, не трогаю: $zapretImage"
        }
    } else {
        Write-Log 'служба zapret не найдена'
    }
} catch { Write-Log "служба zapret: $($_.Exception.Message)" }

# 3. службы WinDivert: тоже только из наших папок или из zapret
try {
    foreach ($svc in @(Get-CimInstance -ClassName Win32_Service -ErrorAction SilentlyContinue)) {
        if ($svc.Name -notlike 'windivert*') { continue }
        $image = Get-ExePath ([string]$svc.PathName)
        $ours = $false
        foreach ($dir in $ZapretDirs) {
            if (Test-UnderDir $image $dir) { $ours = $true; break }
        }
        if ($ours) {
            & sc.exe stop $svc.Name | Out-Null
            & sc.exe delete $svc.Name | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Log "служба $($svc.Name): sc.exe вернул $LASTEXITCODE" }
            else { Write-Log "служба $($svc.Name) остановлена и удалена" }
        } else {
            Write-Log "служба $($svc.Name) чужая, не трогаю: $image"
        }
    }
} catch { Write-Log "службы windivert: $($_.Exception.Message)" }

# 4. процессы обходов: гасим только те, чей exe лежит в нашей папке
foreach ($name in @('xray', 'winws', 'winws2', 'tgwsproxy', 'droute')) {
    foreach ($p in @(Get-Process -Name $name -ErrorAction SilentlyContinue)) {
        $exe = ''
        try { $exe = [string]$p.Path } catch { $exe = '' }
        if ($exe -and (Test-UnderDir $exe $AppDir)) {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            Write-Log "процесс остановлен: $exe"
        } else {
            Write-Log "процесс $($p.ProcessName) чужой или без пути, пропущен: $exe"
        }
    }
}

# 5. ярлык автозапуска
if (Test-Path -LiteralPath $Shortcut) {
    Remove-Item -LiteralPath $Shortcut -Force -ErrorAction SilentlyContinue
    Write-Log 'ярлык автозапуска удалён'
}

# 6. задача планировщика: точное имя и его вариант с ведущим обратным слэшем
foreach ($taskName in $TaskNames) {
    & schtasks.exe /Delete /TN $taskName /F | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-Log "задача не удалена ($LASTEXITCODE): $taskName"
    } else {
        Write-Log "задача удалена: $taskName"
    }
}

# 7. системный прокси: трогаем только свои значения (правило panic.py)
try {
    $key = 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings'
    $port = $ProxyPort
    $server = [string](Get-ItemProperty -Path $key -Name ProxyServer -ErrorAction SilentlyContinue).ProxyServer
    $pac = [string](Get-ItemProperty -Path $key -Name AutoConfigURL -ErrorAction SilentlyContinue).AutoConfigURL
    $serverOurs = $false
    if ($server) {
        if ($server -match 'bypass-tray') { $serverOurs = $true }
        foreach ($entry in ($server -split ';')) {
            $value = $entry.Trim()
            if ($value -match '=') { $value = ($value -split '=', 2)[1].Trim() }
            $hostPart = $value
            $portPart = ''
            $index = $value.LastIndexOf(':')
            if ($index -gt 0) {
                $hostPart = $value.Substring(0, $index)
                $portPart = $value.Substring($index + 1)
            }
            if (($portPart -ne '') -and ($ProxyHosts -contains $hostPart) -and ([int]$portPart -eq [int]$port)) {
                $serverOurs = $true
            }
        }
    }
    $pacOurs = $false
    if ($pac) {
        if ($pac -match 'bypass-tray') {
            $pacOurs = $true
        } else {
            try {
                $pacUri = [System.Uri]$pac
                $pacHost = [string]$pacUri.Host
                if (($ProxyHostsBare -contains $pacHost) -and ($pac -match "(?<!\\d)$port(?!\\d)")) {
                    $pacOurs = $true
                }
            } catch { Write-Log "PAC не разобран: $pac" }
        }
    }
    if ($serverOurs) {
        Set-ItemProperty -Path $key -Name ProxyEnable -Value 0 -Type DWord
        Remove-ItemProperty -Path $key -Name ProxyServer -ErrorAction SilentlyContinue
        Write-Log 'системный прокси выключен'
    }
    if ($pacOurs) {
        Remove-ItemProperty -Path $key -Name AutoConfigURL -ErrorAction SilentlyContinue
        Write-Log "свой PAC снят: $pac"
    }
    if (-not ($serverOurs -or $pacOurs)) {
        Write-Log 'системный прокси настроен другой программой — не трогаю'
    }
} catch { Write-Log "прокси: $($_.Exception.Message)" }

@DATA_BLOCK@
# 9. папка приложения: удаляем только свою и только по манифесту
if (Test-Path -LiteralPath $AppDir) {
    $hasExe = Test-Path -LiteralPath (Join-Path $AppDir $ExeName) -PathType Leaf
    $foreign = @()
    if ($hasExe) {
        foreach ($item in @(Get-ChildItem -LiteralPath $AppDir -Force -ErrorAction SilentlyContinue)) {
            $own = $false
            foreach ($pattern in $OwnPatterns) {
                if ($item.Name -like $pattern) { $own = $true; break }
            }
            if (-not $own) { $foreign += $item.Name }
        }
    } else {
        $foreign += "нет $ExeName"
    }

    if ($foreign.Count -eq 0) {
        for ($i = 1; $i -le @RETRIES@; $i++) {
            if (-not (Test-Path -LiteralPath $AppDir)) { break }
            Remove-Item -LiteralPath $AppDir -Recurse -Force -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $AppDir) {
                Write-Log "попытка $i из @RETRIES@: папка ещё занята"
                Start-Sleep -Seconds @DELAY@
            }
        }
        if (Test-Path -LiteralPath $AppDir) {
            Write-Log "папка не удалена: $AppDir"
            Show-Message "Не удалось удалить папку:`n$AppDir`nЗакройте программы и удалите её вручную." 'Удаление bypass-tray'
        } else {
            Write-Log 'папка приложения удалена'
        }
    } else {
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $parent = Split-Path -Parent $AppDir
        $leaf = Split-Path -Leaf $AppDir
        $removedTo = Join-Path $parent ($leaf + '-removed-' + $stamp)
        try {
            Rename-Item -LiteralPath $AppDir -NewName (Split-Path -Leaf $removedTo) -ErrorAction Stop
            Write-Log "чужие файлы ($($foreign -join ', ')): папка переименована в $removedTo"
            Show-Message "В папке программы найдены чужие файлы, поэтому она не удалена, а переименована:`n$removedTo`nЧужие элементы: $($foreign -join ', ')" 'Удаление bypass-tray'
        } catch {
            Write-Log "переименовать папку не удалось: $($_.Exception.Message)"
            Show-Message "Удалить папку нельзя: в ней чужие файлы:`n$AppDir`n$($foreign -join ', ')" 'Удаление bypass-tray'
        }
    }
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
    return _ps_string(value)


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
    app_dir = Path(app_paths.app_dir()).resolve()
    pid = int(app_pid or 0)
    # Порт и хосты берём из того же правила владения, что и аварийный
    # выключатель: один источник правды для Python и PowerShell.
    port = int(panic.own_proxy_port())
    hosts = list(panic.PROXY_LOCAL_HOSTS)
    bare_hosts = [host.strip("[]") for host in hosts]
    task_names = [scheduled_task.TASK_NAME, "\\" + scheduled_task.TASK_NAME]
    zapret_dirs = [str(app_dir), *ZAPRET_DIRS]
    try:
        from . import config

        configured = str(config.load_config().get("zapret_dir") or "").strip()
    except Exception:  # noqa: BLE001 - битый конфиг не мешает удалению
        configured = ""
    if configured:
        zapret_dirs.append(configured)
    script = (_TEMPLATE
              .replace("@APP_PID@", str(pid))
              .replace("@APP_DIR@", _ps_string(app_dir))
              .replace("@EXE_NAME@", _ps_string(OWN_EXE))
              .replace("@OWN_PATTERNS@", _ps_array(OWN_TOP_LEVEL))
              .replace("@PROXY_PORT@", str(port))
              .replace("@PROXY_HOSTS@", _ps_array(hosts))
              .replace("@PROXY_HOSTS_BARE@", _ps_array(bare_hosts))
              .replace("@TASK_NAMES@", _ps_array(task_names))
              .replace("@ZAPRET_DIRS@", _ps_array(zapret_dirs))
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


def start(include_data: bool, app_pid: int | None = None) -> dict:
    """Собрать скрипт и запустить его; ``{ok, script, error}``.

    Приложение после успешного запуска обязано завершиться само (см. API):
    скрипт ждёт именно его PID и без этого не удалит папку. ``app_pid=0``
    отключает ожидание — так делает автономный unins.exe, ждать нечего.
    """
    if not allowed():
        return {"ok": False, "script": "",
                "error": "удаление доступно только в установленной программе"}
    try:
        script = build_script(bool(include_data),
                              app_pid=os.getpid() if app_pid is None else app_pid)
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


#: Флаги командной строки unins.exe: стереть пользовательские данные.
_DATA_FLAGS = frozenset({"--with-data", "--data", "/with-data", "/data"})


def standalone(argv: list[str] | None = None) -> int:
    """Точка входа автономного unins.exe; возвращает код выхода процесса.

    unins.exe нужен, когда приложение сломано и удаление из Настроек
    недоступно. Скрипт собирается и запускается те же функциями, что и
    штатное удаление (:func:`start`), но без ожидания PID приложения
    (``app_pid=0``): деинсталлятор работает тогда, когда приложения нет
    или оно не отвечает. Пользовательские данные по умолчанию сохраняются;
    флаг ``--with-data`` стирает их вместе с программой.

    Код выхода: 0 — скрипт удаления запущен, 1 — удаление не началось.
    """
    args = list(sys.argv[1:] if argv is None else argv)
    include_data = any(arg.casefold() in _DATA_FLAGS for arg in args)
    result = start(include_data, app_pid=0)
    if result["ok"]:
        print("Скрипт удаления запущен.")
        print("Будут удалены: папка программы, её службы и автозапуск.")
        if not include_data:
            print("Настройки сохранены; стереть их — unins.exe --with-data.")
        return 0
    print(result.get("error") or "удаление не запустилось")
    return 1
