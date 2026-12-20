"""Подмена собранной программы с откатом.

Порядок: ``prepare`` (app_update) → ``write_script`` → ``launch``. Скрипт
запускается с UAC, ждёт выхода текущего процесса, переименовывает папку
``<имя>`` в ``<имя>.old-<ts>``, распаковывает новый архив и возвращает
сохранённые ``bin``/``data``.

Старая папка не удаляется сразу после ``Start-Process``: до 60 секунд
скрипт ждёт признак успешного старта — новый процесс жив **и** в
``startup.log`` появилась строка с новой версией (или маркер ``startup-ok``).
Только после этого ``.old-<ts>`` удаляется. Иначе процесс гасится, старая
папка возвращается на место и запускается, а в
``%APPDATA%\\bypass-tray\\self-update.log`` пишется «откат: новая версия не
стартовала».

Папку программы после выхода трея ещё держат дочерние процессы (WebView2,
xray.exe, tun2socks.exe) и антивирус, поэтому переименование и перенос
повторяются до ``RENAME_WAIT_SECONDS``. При любой ошибке (в том числе до
переименования — битый архив, нет exe) старая версия возвращается на место
и запускается: пользователь не остаётся без трея.
"""

from __future__ import annotations

import os
from pathlib import Path

from . import actions, app_paths, app_update

#: Сколько скрипт ждёт завершения старого процесса.
WAIT_SECONDS = 60
#: Сколько ждём признак успешного старта новой версии.
SUCCESS_WAIT_SECONDS = 60
#: Сколько ждём освобождения папки программы (её держат дочерние процессы
#: трея и антивирус) перед переименованием и переносом новой версии.
RENAME_WAIT_SECONDS = 45

_TEMPLATE = """param([int]$ProcessId)

$ErrorActionPreference = 'Stop'
$AppDir = @APP_DIR@
$ZipPath = @ZIP_PATH@
$ExeName = @EXE_NAME@
$NewVersion = @NEW_VERSION@
$LogDir = Join-Path $env:APPDATA 'bypass-tray'
$LogPath = Join-Path $LogDir 'self-update.log'
$StartupLog = Join-Path $LogDir 'startup.log'
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$OldDir = ''
$Stage = ''
$StartedProcess = $null

function Write-Log([string]$Text) {
    $stamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    Add-Content -LiteralPath $LogPath -Value "[$stamp] $Text" -Encoding UTF8
}

function Test-OldAlive {
    try {
        return [bool](Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)
    } catch { return $false }
}

function Stop-NewProcess {
    if ($null -ne $StartedProcess) {
        try {
            if (-not $StartedProcess.HasExited) {
                Stop-Process -Id $StartedProcess.Id -Force -ErrorAction SilentlyContinue
                $StartedProcess.WaitForExit(3000) | Out-Null
            }
        } catch { Write-Log "остановка новой версии: $($_.Exception.Message)" }
    }
}

# Перенос с повтором: папку могут держать дочерние процессы трея или
# антивирус, поэтому ждём до $Seconds, а не падаем с первой попытки.
function Move-WithRetry([string]$Source, [string]$Destination, [string]$What, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    $attempt = 0
    while ($true) {
        $attempt++
        try {
            Move-Item -LiteralPath $Source -Destination $Destination -ErrorAction Stop
            if ($attempt -gt 1) { Write-Log "${What}: получилось с попытки $attempt" }
            return
        } catch {
            if ((Get-Date) -ge $deadline) { throw }
            if (($attempt -eq 1) -or (($attempt % 5) -eq 0)) {
                Write-Log "${What}: попытка $attempt не прошла, жду: $($_.Exception.Message)"
            }
            Start-Sleep -Seconds 1
        }
    }
}

# Переименование папки программы: повторяем, пока её не отпустят.
function Rename-AppDir([string]$Path, [string]$NewName) {
    $deadline = (Get-Date).AddSeconds(@RENAME_WAIT@)
    $attempt = 0
    while ($true) {
        $attempt++
        try {
            Rename-Item -LiteralPath $Path -NewName $NewName -ErrorAction Stop
            if ($attempt -gt 1) { Write-Log "переименование папки: удалось с попытки $attempt" }
            return
        } catch {
            if ((Get-Date) -ge $deadline) { throw }
            if (($attempt -eq 1) -or (($attempt % 5) -eq 0)) {
                Write-Log "папка занята, попытка $attempt (жду до @RENAME_WAIT@ с): $($_.Exception.Message)"
            }
            Start-Sleep -Seconds 1
        }
    }
}

function Restore-Old {
    if (-not ($OldDir -and (Test-Path -LiteralPath $OldDir))) { return }
    if (Test-Path -LiteralPath $AppDir) {
        for ($i = 1; $i -le 15; $i++) {
            Remove-Item -LiteralPath $AppDir -Recurse -Force -ErrorAction SilentlyContinue
            if (-not (Test-Path -LiteralPath $AppDir)) { break }
            Start-Sleep -Seconds 1
        }
    }
    if (Test-Path -LiteralPath $AppDir) {
        Write-Log "не удалось освободить $AppDir для отката: старая папка $OldDir"
        return
    }
    try {
        Move-WithRetry $OldDir $AppDir 'возврат старой папки' 15
        Write-Log 'старая версия восстановлена'
    } catch {
        Write-Log "не удалось вернуть старую папку из $OldDir : $($_.Exception.Message)"
    }
}

function Start-OldVersion {
    if (Test-OldAlive) {
        Write-Log "старая версия ещё работает (PID $ProcessId) — запуск не нужен"
        return
    }
    $dir = $AppDir
    # Если старая папка ещё лежит под .old-именем, запускаем именно её: в
    # $AppDir мог остаться провалившийся новый exe (Restore-Old не смог
    # освободить папку). После успешного возврата .old уже не существует.
    if ($OldDir -and (Test-Path -LiteralPath (Join-Path $OldDir $ExeName))) {
        $dir = $OldDir
    }
    $exe = Join-Path $dir $ExeName
    if (-not (Test-Path -LiteralPath $exe)) {
        Write-Log "старая версия не запущена: нет $exe"
        return
    }
    try {
        Start-Process -FilePath $exe -WorkingDirectory $dir
        Write-Log 'старая версия запущена'
        if ($dir -ne $AppDir) { Write-Log "запущена из $dir" }
    } catch {
        Write-Log ("старая версия не запущена: " + $_.Exception.Message)
    }
}

try {
    Write-Log "обновление: жду завершения процесса $ProcessId"
    Wait-Process -Id $ProcessId -Timeout @WAIT@ -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 800

    $Parent = Split-Path -Parent $AppDir
    $Name = Split-Path -Leaf $AppDir
    $Stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $OldDir = Join-Path $Parent ($Name + '.old-' + $Stamp)
    $Stage = Join-Path $Parent ($Name + '.new-' + $Stamp)

    if (Test-Path -LiteralPath $AppDir) {
        Rename-AppDir $AppDir (Split-Path -Leaf $OldDir)
        Write-Log "старая папка: $OldDir"
    }

    New-Item -ItemType Directory -Force -Path $Stage | Out-Null
    Expand-Archive -LiteralPath $ZipPath -DestinationPath $Stage -Force
    $found = Get-ChildItem -LiteralPath $Stage -Filter $ExeName -File -Recurse |
        Select-Object -First 1
    if (-not $found) { throw "в архиве нет $ExeName" }
    $Payload = $found.Directory.FullName
    Move-WithRetry $Payload $AppDir 'установка новой версии' @RENAME_WAIT@

    # Локальные данные прошлой версии важнее упаковки нового архива.
    foreach ($sub in @('bin', 'data')) {
        $oldSub = Join-Path $OldDir $sub
        $newSub = Join-Path $AppDir $sub
        if ((Test-Path -LiteralPath $oldSub) -and -not (Test-Path -LiteralPath $newSub)) {
            Copy-Item -LiteralPath $oldSub -Destination $newSub -Recurse -Force
            Write-Log "сохранено из старой версии: $sub"
        }
    }
    if (Test-Path -LiteralPath $Stage) {
        Remove-Item -LiteralPath $Stage -Recurse -Force -ErrorAction SilentlyContinue
    }

    # Позиция в startup.log до старта: успехом считается только то, что
    # новая версия дописала после этой точки.
    $LogOffset = 0
    if (Test-Path -LiteralPath $StartupLog) {
        $LogOffset = (Get-Item -LiteralPath $StartupLog).Length
    }
    $StartedProcess = Start-Process -FilePath (Join-Path $AppDir $ExeName) `
        -WorkingDirectory $AppDir -PassThru
    $Deadline = (Get-Date).AddSeconds(@SUCCESS_WAIT@)
    $Ok = $false
    while ((Get-Date) -lt $Deadline) {
        Start-Sleep -Milliseconds 500
        $alive = $false
        try { $alive = -not $StartedProcess.HasExited } catch { $alive = $false }
        if (-not $alive) { break }
        if (Test-Path -LiteralPath $StartupLog) {
            $chunk = ''
            try {
                $stream = [System.IO.File]::Open($StartupLog, 'Open', 'Read', 'ReadWrite')
                try {
                    if ($stream.Length -lt $LogOffset) { $LogOffset = 0 }
                    $stream.Seek($LogOffset, 'Begin') | Out-Null
                    $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
                    $chunk = $reader.ReadToEnd()
                    $reader.Dispose()
                } finally { $stream.Dispose() }
            } catch { $chunk = '' }
            if ($chunk -match 'startup-ok') { $Ok = $true; break }
            if ($NewVersion -and ($chunk -match [regex]::Escape("запуск $NewVersion"))) {
                $Ok = $true
                break
            }
        }
    }

    if (-not $Ok) {
        Write-Log 'откат: новая версия не стартовала'
        Stop-NewProcess
        Start-Sleep -Milliseconds 800
        Restore-Old
        Start-OldVersion
        exit 1
    }

    Write-Log 'обновление завершено: новая версия стартовала'
    if (Test-Path -LiteralPath $OldDir) {
        Remove-Item -LiteralPath $OldDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
catch {
    Write-Log ("ошибка: " + $_.Exception.Message)
    Stop-NewProcess
    if ($Stage -and (Test-Path -LiteralPath $Stage)) {
        Remove-Item -LiteralPath $Stage -Recurse -Force -ErrorAction SilentlyContinue
    }
    Restore-Old
    # И при ошибке до переименования (папка на месте), и после возврата
    # старой папки пользователь должен получить работающий трей.
    Start-OldVersion
    exit 1
}
"""


def _quote(value) -> str:
    """Литерал PowerShell в одинарных кавычках."""
    return "'" + str(value).replace("'", "''") + "'"


def write_script(app_dir, zip_path, exe_name: str = app_update.EXE_NAME,
                 version: str = "",
                 rename_wait_seconds: int = RENAME_WAIT_SECONDS,
                 wait_seconds: int = WAIT_SECONDS) -> Path:
    """Пишет ``update.ps1`` рядом с архивом и возвращает его путь.

    Скрипт самодостаточен: пути, имя exe, версия и терпение к занятой папке
    вписаны литералами, параметром передаётся только PID (его знает
    вызывающий). Кодировка — UTF-8 с BOM: Windows PowerShell 5.1 без BOM
    читает кириллицу как ANSI.
    """
    app = Path(app_dir).resolve()
    archive = Path(zip_path).resolve()
    script_path = archive.with_name("update.ps1")
    script = (_TEMPLATE
              .replace("@APP_DIR@", _quote(app))
              .replace("@ZIP_PATH@", _quote(archive))
              .replace("@EXE_NAME@", _quote(exe_name))
              .replace("@NEW_VERSION@", _quote(str(version or "")))
              .replace("@WAIT@", str(int(wait_seconds)))
              .replace("@SUCCESS_WAIT@", str(SUCCESS_WAIT_SECONDS))
              .replace("@RENAME_WAIT@", str(int(rename_wait_seconds))))
    script_path.write_text(script, encoding="utf-8-sig")
    return script_path


def launch(script_path) -> bool:
    """Запустить ``update.ps1`` с UAC; True — PowerShell принят системой."""
    args = [
        "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass",
        "-File", str(script_path), "-ProcessId", str(os.getpid()),
    ]
    try:
        return bool(actions.run_elevated(args))
    except Exception:  # noqa: BLE001 - отказ UAC не должен ронять UI
        return False


def start(asset_url, on_progress=None) -> dict:
    """Скачать, подготовить скрипт и запустить его.

    Приложение после успешного запуска обязано завершиться само (см. API):
    скрипт ждёт именно его PID. В исходниках самообновление не запускаем —
    переименование рабочего дерева сломало бы ``src``.
    """
    if not app_paths.is_frozen():
        return {"ok": False, "script": "",
                "reason": "самообновление доступно только собранной версии"}
    version = str(asset_url.get("version") or "") if isinstance(asset_url, dict) else ""
    try:
        prepared = app_update.prepare(asset_url, on_progress=on_progress)
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "script": "",
                "reason": f"подготовка: {type(exc).__name__}: {exc}"}
    try:
        script = write_script(app_paths.app_dir(), prepared["path"],
                              version=version)
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "script": "",
                "reason": f"скрипт: {type(exc).__name__}: {exc}"}
    try:
        ok = launch(script)
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "script": str(script),
                "reason": f"запуск: {type(exc).__name__}: {exc}"}
    if not ok:
        return {"ok": False, "script": str(script),
                "reason": "UAC отменён или PowerShell не запустился"}
    return {"ok": True, "script": str(script), "reason": "",
            "verified": bool(prepared.get("verified"))}
