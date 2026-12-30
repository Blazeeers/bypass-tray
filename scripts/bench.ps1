# P8: бенчмарк ресурсов Rust-клиента (tray, ui). Режимы: all|tray-idle|
# tray-connected|window-static|window-graph|minimized|closed. Для каждого
# процесса и режима: запуск, прогрев, посекундный съём Get-Process
# (WorkingSet64, PrivateMemorySize64, CPU, Threads, HandleCount), CSV на прогон
# и JSON-сводка (среднее/p95/максимум памяти WS/Private в МиБ, средний CPU% =
# 100*DeltaCPU/(DeltaT*число логических CPU), потоки, handles). Время запуска:
# 20 повторов до готовности (маркер --smoke в stdout), отдельно холодный первый;
# p95. Режим без ядра/графа — строка NOT RUN с причиной, числа не выдумываются.
# Итог: table.md со сравнением с целями START.md. Без записи экрана.
# Совместим с PowerShell 5.1.
param(
    [string]$TrayExe,
    [string]$UiExe,
    [string]$ResultsDir,
    [int]$WarmupSec = 60,
    [int]$DurationSec = 300,
    [int]$IntervalSec = 1,
    [int]$Repeats = 3,
    [ValidateSet('all', 'tray-idle', 'tray-connected', 'window-static', 'window-graph', 'minimized', 'closed')]
    [string]$Mode = 'all',
    # Быстрый протокол: WarmupSec 5, DurationSec 30, Repeats 1.
    [switch]$Quick
)
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
if (-not $TrayExe) { $TrayExe = Join-Path $repo 'target\release\tray.exe' }
if (-not $UiExe) { $UiExe = Join-Path $repo 'target\release\ui.exe' }
if (-not $ResultsDir) {
    $ResultsDir = Join-Path $repo ('artifacts\bench\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
if ($Quick) { $WarmupSec = 5; $DurationSec = 30; $Repeats = 1 }
New-Item -ItemType Directory -Force -Path $ResultsDir | Out-Null

$cores = [Environment]::ProcessorCount
$inv = [System.Globalization.CultureInfo]::InvariantCulture

# Чужие процессы клиента не трогаем и не измеряем рядом с собой.
$existing = @(Get-Process -Name 'tray', 'ui' -ErrorAction SilentlyContinue)
if ($existing.Count -gt 0) {
    Write-Host ('BENCH FAIL — уже запущены процессы tray/ui (PID {0}); закройте их' -f ($existing.Id -join ', '))
    exit 1
}
foreach ($exe in @($TrayExe, $UiExe)) {
    if (-not (Test-Path $exe)) {
        Write-Host ('BENCH FAIL — нет файла {0}' -f $exe)
        exit 1
    }
}

Add-Type -Namespace Win32 -Name User32 -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
'@

function Start-Proc([string]$exe, [string[]]$procArgs) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    if ($procArgs) { $psi.Arguments = $procArgs -join ' ' }
    $psi.UseShellExecute = $false
    return [System.Diagnostics.Process]::Start($psi)
}

function Stop-Proc([System.Diagnostics.Process]$p) {
    if ($null -ne $p -and -not $p.HasExited) {
        $p.Kill()
        $p.WaitForExit(5000) | Out-Null
    }
}

# Съём одной метрики процесса.
function Sample([int]$pid_) {
    $p = Get-Process -Id $pid_ -ErrorAction SilentlyContinue
    if ($null -eq $p) { return $null }
    return @{
        ws      = $p.WorkingSet64
        private = $p.PrivateMemorySize64
        cpu     = $p.CPU
        threads = $p.Threads.Count
        handles = $p.HandleCount
    }
}

# Прогон режима: запуск, прогрев, посекундный съём; CSV на прогон.
function Run-Measure([string]$mode, [int]$run, [scriptblock]$launch, [scriptblock]$afterLaunch) {
    $p = & $launch
    try {
        if ($afterLaunch) { & $afterLaunch $p }
        Start-Sleep -Seconds $WarmupSec
        $rows = New-Object System.Collections.Generic.List[object]
        $prev = Sample $p.Id
        $prevT = Get-Date
        $end = (Get-Date).AddSeconds($DurationSec)
        while ((Get-Date) -lt $end) {
            Start-Sleep -Seconds $IntervalSec
            $now = Sample $p.Id
            $tNow = Get-Date
            if ($null -eq $now) { break }
            $dt = ($tNow - $prevT).TotalSeconds
            $cpuPct = if ($prev -ne $null -and $dt -gt 0 -and $prev.cpu -ne $null -and $now.cpu -ne $null) {
                100.0 * ($now.cpu - $prev.cpu) / ($dt * $cores)
            }
            else { 0.0 }
            $rows.Add([pscustomobject]@{
                t_sec       = [math]::Round(($tNow - $prevT).TotalSeconds, 1)
                ws_mib      = [math]::Round($now.ws / 1MB, 3)
                private_mib = [math]::Round($now.private / 1MB, 3)
                cpu_pct     = [math]::Round($cpuPct, 4)
                threads     = $now.threads
                handles     = $now.handles
            })
            $prev = $now
            $prevT = $tNow
        }
        $csv = Join-Path $ResultsDir ('bench-{0}-{1:d2}.csv' -f $mode, $run)
        $rows | Export-Csv -Path $csv -NoTypeInformation -Encoding UTF8
        return $rows
    }
    finally {
        Stop-Proc $p
    }
}

# Среднее/p95/максимум по колонке.
function Stats([double[]]$values) {
    if ($values.Count -eq 0) { return @{ mean = 0.0; p95 = 0.0; max = 0.0 } }
    $sorted = $values | Sort-Object
    $idx = [math]::Max(0, [math]::Ceiling(0.95 * $sorted.Count) - 1)
    return @{
        mean = [math]::Round(($values | Measure-Object -Average).Average, 3)
        p95  = [math]::Round($sorted[$idx], 3)
        max  = [math]::Round($sorted[-1], 3)
    }
}

$allModes = @('tray-idle', 'tray-connected', 'window-static', 'window-graph', 'minimized', 'closed')
if ($Mode -ne 'all') { $allModes = @($Mode) }

# Ядро для режимов tray-connected/window-graph: endpoint.json в data-dir по
# умолчанию И запущенный процесс ядра (иначе режим был бы «трей без ядра»).
$endpoint = Join-Path $env:LOCALAPPDATA 'BypassTray\data\endpoint.json'
$coreProcess = @(Get-Process -Name 'bypass-manager' -ErrorAction SilentlyContinue)
$coreAvailable = (Test-Path $endpoint) -and ($coreProcess.Count -gt 0)

$summaries = @{}   # mode -> @{ ws, private, cpu, threads, handles, runs, note }

foreach ($mode in $allModes) {
    if ($mode -eq 'tray-connected' -and -not $coreAvailable) {
        Write-Host ('{0}: NOT RUN — нет ядра (endpoint.json: {1}; процесс bypass-manager: {2})' -f $mode, (Test-Path $endpoint), ($coreProcess.Count -gt 0))
        $summaries[$mode] = @{ note = 'NOT RUN: нет ядра (endpoint.json или процесс bypass-manager отсутствует)' }
        continue
    }
    if ($mode -eq 'window-graph' -and -not $coreAvailable) {
        Write-Host ('{0}: NOT RUN — нет ядра/графа (endpoint.json: {1}; процесс bypass-manager: {2})' -f $mode, (Test-Path $endpoint), ($coreProcess.Count -gt 0))
        $summaries[$mode] = @{ note = 'NOT RUN: нет ядра/графа (endpoint.json или процесс bypass-manager отсутствует)' }
        continue
    }

    $allRows = New-Object System.Collections.Generic.List[object]
    for ($run = 1; $run -le $Repeats; $run++) {
        Write-Host ('{0}: прогон {1}/{2} (прогрев {3} с, съём {4} с)' -f $mode, $run, $Repeats, $WarmupSec, $DurationSec)
        $rows = $null
        switch ($mode) {
            'tray-idle' {
                $rows = Run-Measure $mode $run { Start-Proc $TrayExe @() } $null
            }
            'tray-connected' {
                $rows = Run-Measure $mode $run { Start-Proc $TrayExe @() } $null
            }
            'window-static' {
                $rows = Run-Measure $mode $run { Start-Proc $UiExe @() } $null
            }
            'window-graph' {
                $rows = Run-Measure $mode $run { Start-Proc $UiExe @() } $null
            }
            'minimized' {
                $rows = Run-Measure $mode $run { Start-Proc $UiExe @() } {
                    param($p)
                    # Ждём окно и сворачиваем (SW_MINIMIZE = 2).
                    $deadline = (Get-Date).AddSeconds(10)
                    while (-not $p.HasExited -and $p.MainWindowHandle -eq 0 -and (Get-Date) -lt $deadline) {
                        Start-Sleep -Milliseconds 100
                        $p.Refresh()
                    }
                    if (-not $p.HasExited -and $p.MainWindowHandle -ne 0) {
                        [Win32.User32]::ShowWindow($p.MainWindowHandle, 2) | Out-Null
                    }
                }
            }
            'closed' {
                # Клиент закрыт: работает только трей.
                $rows = Run-Measure $mode $run { Start-Proc $TrayExe @() } $null
            }
        }
        foreach ($r in $rows) { $allRows.Add($r) }
    }

    $ws = Stats @($allRows.ws_mib)
    $private = Stats @($allRows.private_mib)
    $cpu = Stats @($allRows.cpu_pct)
    $threads = Stats @($allRows.threads)
    $handles = Stats @($allRows.handles)
    $summary = @{
        mode    = $mode
        runs    = $Repeats
        ws_mib      = $ws
        private_mib = $private
        cpu_pct     = $cpu
        threads     = $threads
        handles     = $handles
        samples     = $allRows.Count
    }
    $summaries[$mode] = $summary
    $json = Join-Path $ResultsDir ('bench-{0}.json' -f $mode)
    $summary | ConvertTo-Json -Depth 5 | Set-Content -Path $json -Encoding UTF8
    Write-Host ('{0}: WS mean={1} p95={2} max={3} МиБ; Private mean={4} МиБ; CPU mean={5}%' -f
        $mode, $ws.mean, $ws.p95, $ws.max, $private.mean, $cpu.mean)
}

# Время запуска: tray и ui, 20 повторов, cold отдельно, p95 тёплого.
Write-Host 'Замер времени запуска (20 повторов, --smoke)...'
function Measure-StartupExe([string]$exe, [string[]]$smokeArgs, [string]$marker) {
    $times = New-Object System.Collections.Generic.List[double]
    for ($i = 1; $i -le 20; $i++) {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $exe
        $psi.Arguments = $smokeArgs -join ' '
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.CreateNoWindow = $true
        $p = [System.Diagnostics.Process]::Start($psi)
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $ready = $false
        $deadline = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $deadline) {
            if ($p.StandardOutput.Peek() -ge 0) {
                $line = $p.StandardOutput.ReadLine()
                if ($line -match [regex]::Escape($marker)) { $ready = $true; break }
            }
            if ($p.HasExited) { break }
            Start-Sleep -Milliseconds 10
        }
        $sw.Stop()
        $p.WaitForExit(5000) | Out-Null
        Stop-Proc $p
        if ($ready) { $times.Add($sw.Elapsed.TotalMilliseconds) }
    }
    if ($times.Count -lt 2) { return $null }
    $warm = @($times | Select-Object -Skip 1)
    return @{ cold = [math]::Round($times[0], 0); warmP95 = (Stats $warm).p95; warmN = $warm.Count; readyN = $times.Count }
}
$trayStartup = Measure-StartupExe $TrayExe @('--smoke') 'SMOKE OK'
$uiStartup = Measure-StartupExe $UiExe @('--smoke', '300') 'UI SMOKE OK'

# Размер файлов клиента без ядра.
$exeBytes = (Get-Item $TrayExe).Length + (Get-Item $UiExe).Length
$exeMiB = [math]::Round($exeBytes / 1MB, 2)

# table.md: сравнение с целями START.md.
function Row([string]$target, [string]$fact, [bool]$ok, [string]$note) {
    $verdict = if ($ok) { 'OK' } else { 'FAIL' }
    if ($note) { $verdict = 'NOT RUN' }
    return '| {0} | {1} | {2} | {3} |' -f $target, $fact, $verdict, $note
}
$idle = $summaries['tray-idle']
$static = $summaries['window-static']
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add('# BENCH — Rust-клиент BypassTray')
$lines.Add('')
$lines.Add(('Протокол: Repeats={0}, WarmupSec={1}, DurationSec={2}, IntervalSec={3}, логических CPU={4}{5}' -f
        $Repeats, $WarmupSec, $DurationSec, $IntervalSec, $cores, $(if ($Quick) { ', -Quick' } else { '' })))
$lines.Add('')
$lines.Add('| Цель (START.md) | Факт | Итог | Примечание |')
$lines.Add('|---|---|---|---|')
if ($null -ne $idle -and $idle.note -eq $null) {
    $lines.Add((Row 'трей ≤10 МиБ WS Private' ('{0} МиБ (mean)' -f $idle.private_mib.mean) ($idle.private_mib.mean -le 10) ''))
    $lines.Add((Row 'трей CPU средний <0,1%' ('{0}%' -f $idle.cpu_pct.mean) ($idle.cpu_pct.mean -lt 0.1) ''))
}
else {
    $lines.Add((Row 'трей ≤10 МиБ WS Private' '—' $false 'режим не выполнен'))
    $lines.Add((Row 'трей CPU средний <0,1%' '—' $false 'режим не выполнен'))
}
if ($null -ne $static -and $static.note -eq $null) {
    $lines.Add((Row 'UI ≤60 МиБ' ('WS {0} МиБ (mean), Private {1} МиБ' -f $static.ws_mib.mean, $static.private_mib.mean) ($static.ws_mib.mean -le 60) ''))
}
if ($null -ne $idle -and $null -ne $static -and $idle.note -eq $null -and $static.note -eq $null) {
    $sum = [math]::Round($idle.cpu_pct.mean + $static.cpu_pct.mean, 4)
    $lines.Add((Row 'суммарный CPU клиента, статичное окно <0,5%' ('{0}% (трей {1}% + окно {2}%)' -f $sum, $idle.cpu_pct.mean, $static.cpu_pct.mean) ($sum -lt 0.5) ''))
}
else {
    $lines.Add((Row 'суммарный CPU клиента, статичное окно <0,5%' '—' $false 'режимы не выполнены'))
}
$graph = $summaries['window-graph']
$connected = $summaries['tray-connected']
if ($null -ne $graph -and $null -ne $connected -and $graph.note -eq $null -and $connected.note -eq $null) {
    $sumGraph = [math]::Round($connected.cpu_pct.mean + $graph.cpu_pct.mean, 4)
    $lines.Add((Row 'суммарный CPU клиента с графом ≤2%' ('{0}% (трей {1}% + окно {2}%)' -f $sumGraph, $connected.cpu_pct.mean, $graph.cpu_pct.mean) ($sumGraph -le 2) ''))
}
else {
    $lines.Add((Row 'суммарный CPU клиента с графом ≤2%' '—' $false 'NOT RUN: нет ядра (endpoint.json или процесс bypass-manager отсутствует)'))
}
if ($null -ne $trayStartup) {
    $lines.Add((Row 'p95 тёплого запуска трея ≤300 мс' ('{0} мс (cold {1} мс)' -f $trayStartup.warmP95, $trayStartup.cold) ($trayStartup.warmP95 -le 300) ''))
}
else {
    $lines.Add((Row 'p95 тёплого запуска трея ≤300 мс' '—' $false 'замер не удался'))
}
if ($null -ne $uiStartup) {
    $lines.Add((Row 'p95 запуска окна ≤500 мс' ('{0} мс (cold {1} мс)' -f $uiStartup.warmP95, $uiStartup.cold) ($uiStartup.warmP95 -le 500) ''))
}
else {
    $lines.Add((Row 'p95 запуска окна ≤500 мс' '—' $false 'замер не удался'))
}
$lines.Add((Row 'файлы клиента без ядра ≤30 МиБ' ('{0} МиБ (ui.exe + tray.exe)' -f $exeMiB) ($exeMiB -le 30) ''))
$lines.Add('')
$lines.Add('Режимы NOT RUN:')
$notRunCount = 0
foreach ($m in $allModes) {
    $s = $summaries[$m]
    if ($s.note) { $lines.Add(('- {0}: {1}' -f $m, $s.note)); $notRunCount++ }
}
if ($notRunCount -eq 0) { $lines.Add('- нет (все запрошенные режимы выполнены)') }
$lines.Add('')
$lines.Add('Сырые данные: CSV по прогонам и JSON-сводки в каталоге отчётов.')
$tablePath = Join-Path $ResultsDir 'table.md'
$lines -join "`n" | Set-Content -Path $tablePath -Encoding UTF8

Write-Host ''
Get-Content $tablePath | Write-Host
Write-Host ('BENCH DONE (отчёты: {0})' -f $ResultsDir)
exit 0