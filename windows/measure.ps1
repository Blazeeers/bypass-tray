#Requires -Version 7
<#
.SYNOPSIS
    Замер ресурсов GUI-процесса «Обходы» (план, раздел 6).
.DESCRIPTION
    Запускает Obhody.Desktop с указанным --data-dir, снимает private bytes
    процесса с интервалом 1 с и печатает p50/p95. Без принудительного GC и
    урезания working set. Метрика «трей после закрытия окна» требует
    отдельного сценария с закрытием окна — см. docs/STATUS.md.
.PARAMETER DataDir
    Каталог профиля ядра (endpoint.json). По умолчанию — временный пустой.
.PARAMETER Seconds
    Длительность замера, секунд. По умолчанию 120.
#>
[CmdletBinding()]
param(
    [string]$DataDir = (Join-Path ([System.IO.Path]::GetTempPath()) ('obhody-measure-' + [Guid]::NewGuid().ToString('N'))),
    [int]$Seconds = 120,
    [switch]$TrayOnly,
    [string]$ExePath = (Join-Path $PSScriptRoot 'src/Obhody.Desktop/bin/Release/net10.0-windows/Obhody.Desktop.exe')
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $ExePath)) {
    Write-Error "Исполняемый файл не найден: $ExePath. Сначала выполните build.ps1."
    exit 1
}

New-Item -ItemType Directory -Path $DataDir -Force | Out-Null

$arguments = @('--data-dir', ('"' + $DataDir + '"'))
if ($TrayOnly) {
    $arguments += '--tray-only'
}

$process = Start-Process -FilePath $ExePath -ArgumentList $arguments -PassThru
$samples = [System.Collections.Generic.List[double]]::new()
try {
    $deadline = (Get-Date).AddSeconds($Seconds)
    Start-Sleep -Seconds 5
    while ((Get-Date) -lt $deadline -and -not $process.HasExited) {
        $process.Refresh()
        $samples.Add($process.PrivateMemorySize64 / 1MB)
        Start-Sleep -Seconds 1
    }
}
finally {
    if (-not $process.HasExited) {
        $process.Kill()
    }
}

if ($samples.Count -eq 0) {
    Write-Error "Не удалось собрать образцы памяти."
    exit 1
}

$sorted = $samples | Sort-Object
$p50 = $sorted[[int]($sorted.Count * 0.5)]
$p95 = $sorted[[Math]::Min([int]($sorted.Count * 0.95), $sorted.Count - 1)]

$budget = if ($TrayOnly) { 70 } else { 140 }

[pscustomobject]@{
    Mode      = if ($TrayOnly) { 'tray' } else { 'window-open' }
    Samples   = $samples.Count
    P50MiB    = [Math]::Round($p50, 1)
    P95MiB    = [Math]::Round($p95, 1)
    MaxMiB    = [Math]::Round($sorted[-1], 1)
    BudgetMiB = $budget
} | Format-List

if ($p95 -gt $budget) {
    Write-Warning "p95 превышает бюджет $budget МиБ — см. план, раздел 6."
}
exit 0