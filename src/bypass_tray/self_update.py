"""Подмена собранной программы с откатом.

Порядок: ``prepare`` (app_update) → ``write_script`` → ``launch``. Скрипт
запускается с UAC, ждёт выхода текущего процесса, переименовывает папку
``<имя>`` в ``<имя>.old-<ts>``, распаковывает новый архив и возвращает
сохранённые ``bin``/``data``. Любая ошибка до старта нового exe возвращает
старую папку на место и пишет ``%APPDATA%\\bypass-tray\\self-update.log``.
"""

from __future__ import annotations

import os
import shutil
from pathlib import Path

from . import actions, app_paths, app_update

#: Сколько скрипт ждёт завершения старого процесса.
WAIT_SECONDS = 60


def _quote(value) -> str:
    """Литерал PowerShell в одинарных кавычках."""
    return "'" + str(value).replace("'", "''") + "'"


def write_script(app_dir, zip_path, exe_name: str = app_update.EXE_NAME) -> Path:
    """Пишет ``update.ps1`` рядом с архивом и возвращает его путь.

    Скрипт самодостаточен: пути и имя exe вписаны литералами, параметром
    передаётся только PID (его знает вызывающий). Кодировка — UTF-8 с BOM:
    Windows PowerShell 5.1 без BOM читает кириллицу как ANSI.
    """
    app = Path(app_dir).resolve()
    archive = Path(zip_path).resolve()
    script_path = archive.with_name("update.ps1")
    app_literal = _quote(app)
    zip_literal = _quote(archive)
    exe_literal = _quote(exe_name)
    script = f"""param([int]$ProcessId)

$ErrorActionPreference = 'Stop'
$AppDir = {app_literal}
$ZipPath = {zip_literal}
$ExeName = {exe_literal}
$LogDir = Join-Path $env:APPDATA 'bypass-tray'
$LogPath = Join-Path $LogDir 'self-update.log'
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$OldDir = ''
$Stage = ''
$Started = $false

function Write-Log([string]$Text) {{
    $stamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    Add-Content -LiteralPath $LogPath -Value "[$stamp] $Text" -Encoding UTF8
}}

try {{
    Write-Log "обновление: жду завершения процесса $ProcessId"
    Wait-Process -Id $ProcessId -Timeout {WAIT_SECONDS} -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 800

    $Parent = Split-Path -Parent $AppDir
    $Name = Split-Path -Leaf $AppDir
    $Stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $OldDir = Join-Path $Parent ($Name + '.old-' + $Stamp)
    $Stage = Join-Path $Parent ($Name + '.new-' + $Stamp)

    if (Test-Path -LiteralPath $AppDir) {{
        Rename-Item -LiteralPath $AppDir -NewName (Split-Path -Leaf $OldDir)
        Write-Log "старая папка: $OldDir"
    }}

    New-Item -ItemType Directory -Force -Path $Stage | Out-Null
    Expand-Archive -LiteralPath $ZipPath -DestinationPath $Stage -Force
    $found = Get-ChildItem -LiteralPath $Stage -Filter $ExeName -File -Recurse |
        Select-Object -First 1
    if (-not $found) {{ throw "в архиве нет $ExeName" }}
    $Payload = $found.Directory.FullName
    Move-Item -LiteralPath $Payload -Destination $AppDir

    # Локальные данные прошлой версии важнее упаковки нового архива.
    foreach ($sub in @('bin', 'data')) {{
        $oldSub = Join-Path $OldDir $sub
        $newSub = Join-Path $AppDir $sub
        if ((Test-Path -LiteralPath $oldSub) -and -not (Test-Path -LiteralPath $newSub)) {{
            Copy-Item -LiteralPath $oldSub -Destination $newSub -Recurse -Force
            Write-Log "сохранено из старой версии: $sub"
        }}
    }}
    if (Test-Path -LiteralPath $Stage) {{
        Remove-Item -LiteralPath $Stage -Recurse -Force -ErrorAction SilentlyContinue
    }}

    Start-Process -FilePath (Join-Path $AppDir $ExeName) -WorkingDirectory $AppDir
    $Started = $true
    Write-Log 'обновление завершено'
    if (Test-Path -LiteralPath $OldDir) {{
        Remove-Item -LiteralPath $OldDir -Recurse -Force -ErrorAction SilentlyContinue
    }}
}}
catch {{
    Write-Log ("ошибка: " + $_.Exception.Message)
    if (-not $Started) {{
        if (Test-Path -LiteralPath $Stage) {{
            Remove-Item -LiteralPath $Stage -Recurse -Force -ErrorAction SilentlyContinue
        }}
        if ($OldDir -and (Test-Path -LiteralPath $OldDir)) {{
            if (Test-Path -LiteralPath $AppDir) {{
                Remove-Item -LiteralPath $AppDir -Recurse -Force -ErrorAction SilentlyContinue
            }}
            Move-Item -LiteralPath $OldDir -Destination $AppDir -ErrorAction SilentlyContinue
            Write-Log 'старая версия восстановлена'
        }}
    }}
    exit 1
}}
"""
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
    try:
        zip_path = app_update.prepare(asset_url, on_progress=on_progress)
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "script": "",
                "reason": f"подготовка: {type(exc).__name__}: {exc}"}
    try:
        script = write_script(app_paths.app_dir(), zip_path)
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
    return {"ok": True, "script": str(script), "reason": ""}
