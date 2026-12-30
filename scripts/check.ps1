# P8: сквозная проверка Rust-workspace. Шаги по порядку, на первом провале —
# ненулевой код: fmt, clippy, test, build release, cargo tree -p tray.
# Вывод каждого шага пишется в файл в ResultsDir; итог CHECK OK / CHECK FAIL.
# Совместим с PowerShell 5.1 (запуск: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\check.ps1).
param(
    # Каталог workspace (по умолчанию — корень репозитория).
    [string]$WorkspaceDir = (Split-Path -Parent $PSScriptRoot),
    # Каталог отчётов (по умолчанию artifacts\check\<timestamp>).
    [string]$ResultsDir,
    # Пропустить сборку release.
    [switch]$SkipBuild,
    # Пропустить clippy.
    [switch]$SkipClippy
)
$ErrorActionPreference = 'Continue'

if (-not $ResultsDir) {
    $ResultsDir = Join-Path (Split-Path -Parent $PSScriptRoot) ('artifacts\check\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
New-Item -ItemType Directory -Force -Path $ResultsDir | Out-Null

# cargo из %USERPROFILE%\.cargo\bin (PATH дополняется сам).
$env:PATH = (Join-Path $env:USERPROFILE '.cargo\bin') + ';' + $env:PATH
Set-Location $WorkspaceDir

# Шаги: имя, аргументы cargo.
$steps = New-Object System.Collections.Generic.List[object]
$steps.Add(@{ name = 'fmt';    args = @('fmt', '--all', '--', '--check') })
if (-not $SkipClippy) {
    $steps.Add(@{ name = 'clippy'; args = @('clippy', '--workspace', '--all-targets', '--locked', '--', '-D', 'warnings') })
}
$steps.Add(@{ name = 'test';   args = @('test', '--workspace', '--locked') })
if (-not $SkipBuild) {
    $steps.Add(@{ name = 'build';  args = @('build', '--workspace', '--release', '--locked') })
}
$steps.Add(@{ name = 'tree';   args = @('tree', '-p', 'tray') })

$i = 0
foreach ($step in $steps) {
    $i++
    $name = '{0:d2}-{1}' -f $i, $step.name
    $log = Join-Path $ResultsDir ($name + '.log')
    Write-Host ('=== {0} ===' -f $step.name)
    & cargo @($step.args) 2>&1 | Tee-Object -FilePath $log | Out-Null
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        Write-Host ('шаг {0} провалился (код {1}); вывод: {2}' -f $step.name, $code, $log)
        Write-Host ('CHECK FAIL ' + $step.name)
        exit 1
    }
    Write-Host ('шаг {0} OK' -f $step.name)
}

Write-Host ('CHECK OK (отчёты: {0})' -f $ResultsDir)
exit 0