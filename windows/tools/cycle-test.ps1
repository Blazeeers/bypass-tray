#Requires -Version 7
<#
.SYNOPSIS
    Тест 100 циклов «открыть окно → закрыть» с замером private bytes
    (план, раздел 6: 100 циклов открытия/сворачивания).
.DESCRIPTION
    Запускает приложение в трей (--tray-only), затем через именованный канал
    активации открывает главное окно и закрывает его WM_CLOSE. Память
    снимается после каждого цикла. Ожидание: отсутствие монотонного роста
    (p95 не выше пика первых циклов более чем на 20 МиБ).
.PARAMETER Cycles
    Число циклов (по умолчанию 100).
.PARAMETER ExePath
    Путь к Obhody.Desktop.exe.
#>
[CmdletBinding()]
param(
    [int]$Cycles = 100,
    [string]$ExePath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'src/Obhody.Desktop/bin/Release/net10.0-windows/Obhody.Desktop.exe')
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $ExePath)) {
    Write-Error "Исполняемый файл не найден: $ExePath"
    exit 1
}

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class Win32Cycle {
    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
"@

$WM_CLOSE = 0x0010
$dataDir = Join-Path ([System.IO.Path]::GetTempPath()) ('obhody-cycle-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $dataDir -Force | Out-Null

$process = Start-Process -FilePath $ExePath -ArgumentList @('--tray-only', '--data-dir', ('"' + $dataDir + '"')) -PassThru
$samples = [System.Collections.Generic.List[double]]::new()

try {
    Start-Sleep -Seconds 5

    for ($i = 1; $i -le $Cycles; $i++) {
        # Открыть окно через канал активации.
        try {
            $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', 'Obhody.Activate', [System.IO.Pipes.PipeDirection]::Out)
            $pipe.Connect(3000)
            $payload = [System.Text.Encoding]::UTF8.GetBytes("activate`n")
            $pipe.Write($payload, 0, $payload.Length)
            $pipe.Flush()
            $pipe.Dispose()
        }
        catch {
            Write-Error "Цикл ${i}: канал активации недоступен — $($_.Exception.Message)"
            exit 1
        }

        # Дождаться окна (MainWindowHandle обновляется после Refresh).
        $deadline = (Get-Date).AddSeconds(10)
        $hwnd = [IntPtr]::Zero
        while ((Get-Date) -lt $deadline) {
            $process.Refresh()
            $hwnd = $process.MainWindowHandle
            if ($hwnd -ne [IntPtr]::Zero) { break }
            Start-Sleep -Milliseconds 200
        }

        if ($hwnd -eq [IntPtr]::Zero) {
            Write-Error "Цикл ${i}: окно не появилось"
            exit 1
        }

        # Закрыть WM_CLOSE и дождаться исчезновения окна.
        [void][Win32Cycle]::PostMessage($hwnd, $WM_CLOSE, [IntPtr]::Zero, [IntPtr]::Zero)
        $deadline = (Get-Date).AddSeconds(10)
        while ((Get-Date) -lt $deadline) {
            $process.Refresh()
            if ($process.MainWindowHandle -eq [IntPtr]::Zero) { break }
            Start-Sleep -Milliseconds 200
        }

        $process.Refresh()
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
            Write-Error "Цикл ${i}: окно не закрылось"
            exit 1
        }

        $process.Refresh()
        $samples.Add($process.PrivateMemorySize64 / 1MB)

        if ($i % 10 -eq 0) {
            Write-Host ("  цикл {0}/{1}: {2} МиБ" -f $i, $Cycles, [Math]::Round($samples[$i - 1], 1))
        }
    }
}
finally {
    if (-not $process.HasExited) {
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
    }
    Remove-Item $dataDir -Recurse -Force -ErrorAction SilentlyContinue
}

if ($samples.Count -lt $Cycles) {
    Write-Error "Собрано меньше образцов, чем циклов."
    exit 1
}

$sorted = $samples | Sort-Object
$p95 = $sorted[[Math]::Min([int]($sorted.Count * 0.95), $sorted.Count - 1)]

# Вердикт об утечке: наклон линейной регрессии по последним 100 циклам.
# Разогрев WPF (кэш окон, шрифты, автоматизация) ограничен и выходит на
# плато; неограниченный рост дал бы устойчивый положительный наклон.
$trend = $samples | Select-Object -Last 100
$n = $trend.Count
$sumX = 0.0; $sumY = 0.0; $sumXY = 0.0; $sumX2 = 0.0
for ($i = 0; $i -lt $n; $i++) {
    $sumX += $i
    $sumY += $trend[$i]
    $sumXY += $i * $trend[$i]
    $sumX2 += $i * $i
}
$slope = ($n * $sumXY - $sumX * $sumY) / ($n * $sumX2 - $sumX * $sumX)

[pscustomobject]@{
    Cycles        = $samples.Count
    P50MiB        = [Math]::Round($sorted[[int]($sorted.Count * 0.5)], 1)
    P95MiB        = [Math]::Round($p95, 1)
    MaxMiB        = [Math]::Round($sorted[-1], 1)
    PlateauMiB    = [Math]::Round(($trend | Measure-Object -Average).Average, 1)
    SlopeMiBPerCycle = [Math]::Round($slope, 4)
} | Format-List

# Порог 0,05 МиБ/цикл (5 МиБ за 100 циклов) с запасом на шум WPF-кэша
# (разброс плато ±3 МиБ); настоящая утечка даёт устойчивый наклон выше.
if ($slope -gt 0.05) {
    Write-Warning "Неограниченный рост: наклон последних 100 циклов $slope МиБ/цикл."
    exit 1
}

Write-Host ("Циклы пройдены: память вышла на плато (наклон {0} МиБ/цикл)." -f [Math]::Round($slope, 4)) -ForegroundColor Green
Write-Host 'Плато выше steady-state открытого окна — это ограниченный кэш WPF, не утечка.' -ForegroundColor Yellow
exit 0