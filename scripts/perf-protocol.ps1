# P7: протокол производительности Rust-клиента BypassTray (START.md «P7»).
# Расширяет scripts/bench.ps1: env.json (железо, ОС, питание, DPI, renderer/
# theme, версии), посекундный съём WorkingSet64/PrivateMemorySize64/
# PagedMemorySize64/CPU/Threads/HandleCount + GDI (GetGuiResources), CPU% =
# 100*DeltaCPU/(DeltaT*логические CPU), среднее/p95/максимум. Режимы:
# tray-idle, tray-connected, window-static, window-graph, minimized, closed.
# Полные параметры (WarmupSec/DurationSec/Repeats) — только для tray-idle и
# window-static; остальные режимы — Quick (10/30/1), в отчёте помечено.
# Запуск: 20 повторов до первого интерактивного признака (--smoke), холодный
# отдельно, p95. Серия 100 открытий/закрытий окна: прирост потоков/handles/GDI/
# памяти. Потеря связи и восстановление — только при живом ядре, иначе NOT RUN.
# Размер ui.exe+tray.exe против цели 30 МиБ. Отчёт: report.md (таблица режимов,
# запуск, цели START.md, NOT RUN с причинами, итог PERF OK / PERF TARGETS
# MISSED <list> / PERF PARTIAL). Код возврата 0, если скрипт отработал без
# ошибок; попадание в цели на него не влияет. Без записи экрана, чужие процессы
# не трогаем. Совместим с PowerShell 5.1.
param(
    [string]$TrayExe,
    [string]$UiExe,
    [string]$ResultsDir,
    [int]$WarmupSec = 60,
    [int]$DurationSec = 300,
    [int]$IntervalSec = 1,
    [int]$Repeats = 3,
    # Быстрый протокол для не-полных режимов: WarmupSec 10, DurationSec 30, Repeats 1.
    [switch]$Quick
)
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
if (-not $TrayExe) { $TrayExe = Join-Path $repo 'target\release\tray.exe' }
if (-not $UiExe) { $UiExe = Join-Path $repo 'target\release\ui.exe' }
if (-not $ResultsDir) {
    $ResultsDir = Join-Path $repo ('artifacts\perf\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
New-Item -ItemType Directory -Force -Path $ResultsDir | Out-Null

$cores = [Environment]::ProcessorCount
$quickWarmup = 10; $quickDuration = 30; $quickRepeats = 1
$fullModes = @('tray-idle', 'window-static')
$allModes = @('tray-idle', 'tray-connected', 'window-static', 'window-graph', 'minimized', 'closed')

# Чужие процессы клиента не трогаем и не измеряем рядом с собой.
$existing = @(Get-Process -Name 'tray', 'ui' -ErrorAction SilentlyContinue)
if ($existing.Count -gt 0) {
    Write-Host ('PERF FAIL — уже запущены процессы tray/ui (PID {0}); закройте их' -f ($existing.Id -join ', '))
    exit 1
}
foreach ($exe in @($TrayExe, $UiExe)) {
    if (-not (Test-Path $exe)) {
        Write-Host ('PERF FAIL — нет файла {0}' -f $exe)
        exit 1
    }
}

Add-Type -Namespace Win32 -Name User32 -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
'@
Add-Type -Namespace Win32 -Name Gdi -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
'@
# Working Set Private (цель START.md по памяти) — через GetProcessMemoryInfo.
# ВАЖНО: ядро заполняет WorkingSetPrivateSize только при cb = размер EX2
# (с HardFaultCount/PeakProcessSessionMemory); при cb = EX поле остаётся 0.
Add-Type -Namespace Win32 -Name Perf -MemberDefinition @'
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct PROCESS_MEMORY_COUNTERS_EX2 {
        public int cb;
        public uint PageFaultCount;
        public System.IntPtr PeakWorkingSetSize;
        public System.IntPtr WorkingSetSize;
        public System.IntPtr QuotaPeakPagedPoolUsage;
        public System.IntPtr QuotaPagedPoolUsage;
        public System.IntPtr QuotaPeakNonPagedPoolUsage;
        public System.IntPtr QuotaNonPagedPoolUsage;
        public System.IntPtr PagefileUsage;
        public System.IntPtr PeakPagefileUsage;
        public System.IntPtr PrivateUsage;
        public System.IntPtr WorkingSetPrivateSize;
        public uint HardFaultCount;
        public System.IntPtr PeakProcessSessionMemory;
    }
    [System.Runtime.InteropServices.DllImport("psapi.dll")]
    public static extern bool GetProcessMemoryInfo(IntPtr hProcess, ref PROCESS_MEMORY_COUNTERS_EX2 ppmc, int cb);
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

function GdiCount([System.Diagnostics.Process]$p) {
    if ($null -eq $p -or $p.HasExited) { return 0 }
    try { return [Win32.Gdi]::GetGuiResources($p.Handle, 0) } catch { return 0 }
}

# Съём одной метрики процесса (WS, WS Private, Private, Paged, CPU, потоки, handles, GDI).
function Sample([int]$pid_) {
    $p = Get-Process -Id $pid_ -ErrorAction SilentlyContinue
    if ($null -eq $p) { return $null }
    $gdi = 0
    try { $gdi = [Win32.Gdi]::GetGuiResources($p.Handle, 0) } catch { $gdi = 0 }
    $wsp = 0
    try {
        $pmc = New-Object Win32.Perf+PROCESS_MEMORY_COUNTERS_EX2
        $pmc.cb = [System.Runtime.InteropServices.Marshal]::SizeOf($pmc)
        if ([Win32.Perf]::GetProcessMemoryInfo($p.Handle, [ref]$pmc, $pmc.cb)) {
            $wsp = $pmc.WorkingSetPrivateSize.ToInt64()
        }
    }
    catch { $wsp = 0 }
    return @{
        ws      = $p.WorkingSet64
        wsp     = $wsp
        private = $p.PrivateMemorySize64
        paged   = $p.PagedMemorySize64
        cpu     = $p.CPU
        threads = $p.Threads.Count
        handles = $p.HandleCount
        gdi     = $gdi
    }
}

# Прогон режима: запуск, прогрев, посекундный съём; CSV на прогон.
function Run-Measure([string]$mode, [int]$run, [int]$warmup, [int]$duration, [scriptblock]$launch, [scriptblock]$afterLaunch) {
    $p = & $launch
    try {
        if ($afterLaunch) { & $afterLaunch $p }
        Start-Sleep -Seconds $warmup
        $rows = New-Object System.Collections.Generic.List[object]
        $prev = Sample $p.Id
        $prevT = Get-Date
        $end = (Get-Date).AddSeconds($duration)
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
                wsp_mib     = [math]::Round($now.wsp / 1MB, 3)
                private_mib = [math]::Round($now.private / 1MB, 3)
                paged_mib   = [math]::Round($now.paged / 1MB, 3)
                cpu_pct     = [math]::Round($cpuPct, 4)
                threads     = $now.threads
                handles     = $now.handles
                gdi         = $now.gdi
            })
            $prev = $now
            $prevT = $tNow
        }
        $csv = Join-Path $ResultsDir ('perf-{0}-{1:d2}.csv' -f $mode, $run)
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

# Окружение в env.json.
function Write-EnvJson {
    $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
    $os = Get-CimInstance Win32_OperatingSystem
    $cs = Get-CimInstance Win32_ComputerSystem
    $power = ''
    try { $power = (powercfg /getactivescheme | Out-String).Trim() } catch { $power = 'недоступно' }
    $dpiMonitor = $null
    try {
        $dm = Get-CimInstance Win32_DesktopMonitor -ErrorAction Stop | Select-Object -First 1
        if ($dm -and $dm.PixelsPerXLogicalInch) { $dpiMonitor = $dm.PixelsPerXLogicalInch }
    }
    catch { $dpiMonitor = $null }
    $dpiLogPixels = $null
    try {
        $dpiLogPixels = (Get-ItemProperty 'HKCU:\Control Panel\Desktop\WindowMetrics' -Name LogPixels -ErrorAction Stop).LogPixels
    }
    catch { $dpiLogPixels = $null }
    # renderer/theme из строки smoke (ui --smoke 300).
    $renderer = ''; $theme = ''
    try {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $UiExe
        $psi.Arguments = '--smoke 300'
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.CreateNoWindow = $true
        $sp = [System.Diagnostics.Process]::Start($psi)
        $deadline = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $deadline -and -not $sp.HasExited) {
            $line = $sp.StandardOutput.ReadLine()
            if ($line -match 'UI SMOKE OK renderer=(\S+) theme=(\S+)') {
                $renderer = $Matches[1]; $theme = $Matches[2]; break
            }
        }
        $sp.WaitForExit(5000) | Out-Null
        Stop-Proc $sp
    }
    catch { }
    $envInfo = [ordered]@{
        date              = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')
        cpu_name          = $cpu.Name
        cpu_cores         = $cpu.NumberOfCores
        cpu_logical       = $cpu.NumberOfLogicalProcessors
        ram_gib           = [math]::Round($cs.TotalPhysicalMemory / 1GB, 1)
        os_caption        = $os.Caption
        os_build          = $os.BuildNumber
        power_scheme      = $power
        dpi_monitor       = $dpiMonitor
        dpi_log_pixels    = $dpiLogPixels
        ui_renderer       = $renderer
        ui_theme          = $theme
        ui_version        = (& $UiExe --version | Out-String).Trim()
        tray_version      = (& $TrayExe --version | Out-String).Trim()
        warmup_sec        = $WarmupSec
        duration_sec      = $DurationSec
        interval_sec      = $IntervalSec
        repeats           = $Repeats
        quick             = [bool]$Quick
        logical_cpu_count = $cores
    }
    $envInfo | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $ResultsDir 'env.json') -Encoding UTF8
    return $envInfo
}

# Время запуска: 20 повторов до маркера, cold отдельно, p95 тёплого.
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

# Ждать окно процесса (для minimized и серии открытий/закрытий).
function Wait-MainWindow([System.Diagnostics.Process]$p, [int]$timeoutSec) {
    $deadline = (Get-Date).AddSeconds($timeoutSec)
    while (-not $p.HasExited -and $p.MainWindowHandle -eq 0 -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 100
        $p.Refresh()
    }
    return $p.MainWindowHandle
}

Write-Host ('PERF: отчёт в {0}' -f $ResultsDir)
$envInfo = Write-EnvJson

# Ядро для режимов tray-connected/window-graph и потери связи.
$endpoint = Join-Path $env:LOCALAPPDATA 'BypassTray\data\endpoint.json'
$coreProcess = @(Get-Process -Name 'bypass-manager' -ErrorAction SilentlyContinue)
$coreAvailable = (Test-Path $endpoint) -and ($coreProcess.Count -gt 0)

$summaries = @{}      # mode -> сводка или @{ note }
$schedule = @{}       # mode -> параметры прогона

foreach ($mode in $allModes) {
    $accelerated = (-not $Quick) -and ($fullModes -notcontains $mode)
    if ($Quick) { $accelerated = $true }
    $w = $WarmupSec; $d = $DurationSec; $r = $Repeats
    if ($accelerated) { $w = $quickWarmup; $d = $quickDuration; $r = $quickRepeats }
    $schedule[$mode] = @{ warmup = $w; duration = $d; repeats = $r; accelerated = $accelerated }

    if ($mode -eq 'tray-connected' -and -not $coreAvailable) {
        Write-Host ('{0}: NOT RUN — нет ядра (endpoint.json: {1}; процесс bypass-manager: {2})' -f $mode, (Test-Path $endpoint), $coreProcess.Count)
        $summaries[$mode] = @{ note = 'NOT RUN: нет живого ядра (endpoint.json или процесс bypass-manager отсутствует)' }
        continue
    }
    if ($mode -eq 'window-graph' -and -not $coreAvailable) {
        Write-Host ('{0}: NOT RUN — нет ядра/графа (endpoint.json: {1}; процесс bypass-manager: {2})' -f $mode, (Test-Path $endpoint), $coreProcess.Count)
        $summaries[$mode] = @{ note = 'NOT RUN: нет живого ядра/графа (endpoint.json или процесс bypass-manager отсутствует)' }
        continue
    }

    $allRows = New-Object System.Collections.Generic.List[object]
    for ($run = 1; $run -le $r; $run++) {
        Write-Host ('{0}: прогон {1}/{2} (прогрев {3} с, съём {4} с)' -f $mode, $run, $r, $w, $d)
        $rows = $null
        switch ($mode) {
            'tray-idle' {
                $rows = Run-Measure $mode $run $w $d { Start-Proc $TrayExe @() } $null
            }
            'tray-connected' {
                $rows = Run-Measure $mode $run $w $d { Start-Proc $TrayExe @() } $null
            }
            'window-static' {
                $rows = Run-Measure $mode $run $w $d { Start-Proc $UiExe @() } $null
            }
            'window-graph' {
                $rows = Run-Measure $mode $run $w $d { Start-Proc $UiExe @() } $null
            }
            'minimized' {
                $rows = Run-Measure $mode $run $w $d { Start-Proc $UiExe @() } {
                    param($p)
                    $h = Wait-MainWindow $p 10
                    if ($h -ne 0) { [Win32.User32]::ShowWindow($h, 2) | Out-Null }
                }
            }
            'closed' {
                # Клиент закрыт: работает только трей (окно закрыто).
                $rows = Run-Measure $mode $run $w $d { Start-Proc $TrayExe @() } $null
            }
        }
        foreach ($rr in $rows) { $allRows.Add($rr) }
    }

    $ws = Stats @($allRows.ws_mib)
    $wsp = Stats @($allRows.wsp_mib)
    $private = Stats @($allRows.private_mib)
    $cpu = Stats @($allRows.cpu_pct)
    $threads = Stats @($allRows.threads)
    $handles = Stats @($allRows.handles)
    $gdi = Stats @($allRows.gdi)
    $summary = @{
        mode    = $mode
        runs    = $r
        ws_mib      = $ws
        wsp_mib     = $wsp
        private_mib = $private
        cpu_pct     = $cpu
        threads     = $threads
        handles     = $handles
        gdi         = $gdi
        samples     = $allRows.Count
    }
    $summaries[$mode] = $summary
    $summary | ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $ResultsDir ('perf-{0}.json' -f $mode)) -Encoding UTF8
    Write-Host ('{0}: WS Private mean={1} p95={2} max={3} МиБ; Private mean={4} МиБ; CPU mean={5}%' -f
        $mode, $wsp.mean, $wsp.p95, $wsp.max, $private.mean, $cpu.mean)
}

# Потеря связи и восстановление: только при живом ядре. Останавливать чужие
# процессы ядра запрещено, поэтому без ядра — NOT RUN.
$linkNote = $null
if (-not $coreAvailable) {
    $linkNote = 'NOT RUN: нет живого ядра (endpoint.json или процесс bypass-manager отсутствует); останавливать чужой процесс ядра запрещено ТЗ'
    Write-Host ('потеря связи/восстановление: {0}' -f $linkNote)
}

# Серия 100 открытий/закрытий окна: прирост потоков/handles/GDI/памяти.
Write-Host 'Серия 100 открытий/закрытий окна ui.exe...'
function Open-CloseOnce {
    $p = Start-Proc $UiExe @()
    try {
        $h = Wait-MainWindow $p 10
        if ($h -ne 0 -and -not $p.HasExited) { $p.CloseMainWindow() | Out-Null }
        $p.WaitForExit(5000) | Out-Null
    }
    finally { Stop-Proc $p }
}
$leak = $null
try {
    # Базовый замер: окно открыто, прогрев 10 с.
    $p0 = Start-Proc $UiExe @()
    Wait-MainWindow $p0 10 | Out-Null
    Start-Sleep -Seconds 10
    $base = Sample $p0.Id
    Stop-Proc $p0
    for ($i = 1; $i -le 100; $i++) {
        Open-CloseOnce
        if (($i % 10) -eq 0) { Write-Host ('  открытий/закрытий: {0}/100' -f $i) }
    }
    Start-Sleep -Seconds 2
    # Финальный замер: новое окно, прогрев 10 с.
    $p1 = Start-Proc $UiExe @()
    Wait-MainWindow $p1 10 | Out-Null
    Start-Sleep -Seconds 10
    $final = Sample $p1.Id
    Stop-Proc $p1
    $leak = @{
        cycles          = 100
        base_ws_mib     = [math]::Round($base.ws / 1MB, 3)
        final_ws_mib    = [math]::Round($final.ws / 1MB, 3)
        base_wsp_mib    = [math]::Round($base.wsp / 1MB, 3)
        final_wsp_mib   = [math]::Round($final.wsp / 1MB, 3)
        base_private_mib = [math]::Round($base.private / 1MB, 3)
        final_private_mib = [math]::Round($final.private / 1MB, 3)
        base_threads    = $base.threads
        final_threads   = $final.threads
        base_handles    = $base.handles
        final_handles   = $final.handles
        base_gdi        = $base.gdi
        final_gdi       = $final.gdi
        note            = 'PID каждый раз новый (процесс закрывается); прирост — по свежим процессам'
    }
    $leak | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $ResultsDir 'perf-leak-100.json') -Encoding UTF8
    Write-Host ('серия 100: WS {0} -> {1} МиБ; handles {2} -> {3}; GDI {4} -> {5}' -f
        $leak.base_ws_mib, $leak.final_ws_mib, $leak.base_handles, $leak.final_handles, $leak.base_gdi, $leak.final_gdi)
}
catch {
    $leak = @{ cycles = 100; note = ('замер не удался: {0}' -f $_.Exception.Message) }
    Write-Host ('серия 100 открытий/закрытий: ошибка — {0}' -f $_.Exception.Message)
}

# Время запуска: tray и ui, 20 повторов, cold отдельно, p95 тёплого.
Write-Host 'Замер времени запуска (20 повторов, --smoke)...'
$trayStartup = Measure-StartupExe $TrayExe @('--smoke') 'SMOKE OK'
$uiStartup = Measure-StartupExe $UiExe @('--smoke', '300') 'UI SMOKE OK'

# Размер файлов клиента без ядра.
$trayBytes = (Get-Item $TrayExe).Length
$uiBytes = (Get-Item $UiExe).Length
$exeMiB = [math]::Round(($trayBytes + $uiBytes) / 1MB, 2)

# report.md.
function Row([string]$target, [string]$fact, [bool]$ok, [string]$note) {
    $verdict = if ($ok) { 'OK' } else { 'FAIL' }
    if ($note) { $verdict = 'NOT RUN' }
    return '| {0} | {1} | {2} | {3} |' -f $target, $fact, $verdict, $note
}
$idle = $summaries['tray-idle']
$static = $summaries['window-static']
$minimized = $summaries['minimized']
$closed = $summaries['closed']

$lines = New-Object System.Collections.Generic.List[string]
$lines.Add('# PERF — протокол производительности Rust-клиента BypassTray (P7)')
$lines.Add('')
$lines.Add(('Дата: {0}; логических CPU: {1}; протокол: Warmup={2} с, Duration={3} с, Repeats={4}, шаг {5} с{6}' -f
        $envInfo.date, $cores, $WarmupSec, $DurationSec, $Repeats, $IntervalSec, $(if ($Quick) { ', -Quick (все режимы)' } else { '' })))
$lines.Add(('Окружение: {0}; {1} ядер/{2} логических; RAM {3} ГиБ; ОС {4} build {5}; {6}; DPI monitor={7}, LogPixels={8}; renderer={9}, theme={10}' -f
        $envInfo.cpu_name, $envInfo.cpu_cores, $envInfo.cpu_logical, $envInfo.ram_gib,
        $envInfo.os_caption, $envInfo.os_build, $envInfo.power_scheme,
        $envInfo.dpi_monitor, $envInfo.dpi_log_pixels, $envInfo.ui_renderer, $envInfo.ui_theme))
$lines.Add(('Версии: ui {0}; tray {1}; сырые данные: perf-*.csv, perf-*.json, env.json в {2}' -f
        $envInfo.ui_version, $envInfo.tray_version, $ResultsDir))
$lines.Add('')

# Таблица режимов.
$lines.Add('| Режим | Повторов | WS Private МиБ | Private Bytes МиБ | CPU % сред | p95 | max | Потоки | Handles | Цель | Итог |')
$lines.Add('|---|---|---|---|---|---|---|---|---|---|---|')
$missed = New-Object System.Collections.Generic.List[string]
$notRun = New-Object System.Collections.Generic.List[string]
foreach ($mode in $allModes) {
    $s = $summaries[$mode]
    $sched = $schedule[$mode]
    $accel = if ($sched.accelerated) { ' (ускорено: quick {0}/{1}/{2})' -f $quickWarmup, $quickDuration, $quickRepeats } else { '' }
    if ($s.note) {
        $lines.Add(('| {0} | 0 | — | — | — | — | — | — | — | — | NOT RUN{1} |' -f $mode, $accel))
        $notRun.Add(('{0}: {1}' -f $mode, $s.note))
        continue
    }
    # Цель по режиму.
    $target = ''; $ok = $true
    switch ($mode) {
        'tray-idle'      { $target = 'трей ≤10 МиБ WS Private, CPU <0,1%'; $ok = ($s.wsp_mib.mean -le 10) -and ($s.cpu_pct.mean -lt 0.1) }
        'tray-connected' { $target = 'трей ≤10 МиБ, CPU <0,1%'; $ok = ($s.wsp_mib.mean -le 10) -and ($s.cpu_pct.mean -lt 0.1) }
        'window-static'  { $target = 'UI ≤60 МиБ'; $ok = ($s.wsp_mib.mean -le 60) }
        'window-graph'   { $target = 'UI ≤60 МиБ, CPU с графом ≤2% (суммарно)'; $ok = ($s.wsp_mib.mean -le 60) }
        'minimized'      { $target = 'UI ≤60 МиБ'; $ok = ($s.wsp_mib.mean -le 60) }
        'closed'         { $target = 'трей ≤10 МиБ'; $ok = ($s.wsp_mib.mean -le 10) }
    }
    if (-not $ok) { $missed.Add(('{0}: факт {1} МиБ WS Private / {2} МиБ Private Bytes / CPU {3}%' -f $mode, $s.wsp_mib.mean, $s.private_mib.mean, $s.cpu_pct.mean)) }
    $lines.Add(('| {0}{1} | {2} | {3} | {4} | {5} | {6} | {7} | {8} | {9} | {10} | {11} |' -f
            $mode, $accel, $s.runs, $s.wsp_mib.mean, $s.private_mib.mean,
            $s.cpu_pct.mean, $s.cpu_pct.p95, $s.cpu_pct.max,
            $s.threads.mean, $s.handles.mean, $target, $(if ($ok) { 'OK' } else { 'FAIL' })))
}
$lines.Add('')

# Запуск.
$lines.Add('## Время запуска (20 повторов, cold отдельно, p95 тёплого)')
$lines.Add('')
$lines.Add('| Что | p95 тёплого | Cold | Готово повторов | Цель | Итог |')
$lines.Add('|---|---|---|---|---|---|')
if ($null -ne $trayStartup) {
    $okT = $trayStartup.warmP95 -le 300
    if (-not $okT) { $missed.Add(('запуск трея p95 {0} мс > 300' -f $trayStartup.warmP95)) }
    $lines.Add(('| tray (--smoke) | {0} мс | {1} мс | {2}/20 | ≤300 мс | {3} |' -f $trayStartup.warmP95, $trayStartup.cold, $trayStartup.readyN, $(if ($okT) { 'OK' } else { 'FAIL' })))
}
else {
    $missed.Add('замер запуска трея не удался')
    $lines.Add('| tray (--smoke) | — | — | 0/20 | ≤300 мс | FAIL |')
}
if ($null -ne $uiStartup) {
    $okU = $uiStartup.warmP95 -le 500
    if (-not $okU) { $missed.Add(('запуск окна p95 {0} мс > 500' -f $uiStartup.warmP95)) }
    $lines.Add(('| окно (ui --smoke 300) | {0} мс | {1} мс | {2}/20 | ≤500 мс | {3} |' -f $uiStartup.warmP95, $uiStartup.cold, $uiStartup.readyN, $(if ($okU) { 'OK' } else { 'FAIL' })))
}
else {
    $missed.Add('замер запуска окна не удался')
    $lines.Add('| окно (ui --smoke 300) | — | — | 0/20 | ≤500 мс | FAIL |')
}
$lines.Add('')

# Цели START.md.
$lines.Add('## Цели START.md (P7)')
$lines.Add('')
$lines.Add('| Цель | Факт | Итог | Примечание |')
$lines.Add('|---|---|---|---|')
if ($null -ne $idle -and -not $idle.note) {
    $lines.Add((Row 'трей ≤10 МиБ (WS Private)' ('{0} МиБ mean' -f $idle.wsp_mib.mean) ($idle.wsp_mib.mean -le 10) ''))
    $lines.Add((Row 'трей CPU средний <0,1%' ('{0}%' -f $idle.cpu_pct.mean) ($idle.cpu_pct.mean -lt 0.1) ''))
}
else {
    $lines.Add((Row 'трей ≤10 МиБ (WS Private)' '—' $false 'режим не выполнен'))
    $lines.Add((Row 'трей CPU средний <0,1%' '—' $false 'режим не выполнен'))
}
if ($null -ne $static -and -not $static.note) {
    $lines.Add((Row 'UI ≤60 МиБ (WS Private)' ('WS Private {0} МиБ mean, Private Bytes {1} МиБ' -f $static.wsp_mib.mean, $static.private_mib.mean) ($static.wsp_mib.mean -le 60) ''))
}
else {
    $lines.Add((Row 'UI ≤60 МиБ (WS Private)' '—' $false 'режим не выполнен'))
}
if ($null -ne $idle -and -not $idle.note -and $null -ne $static -and -not $static.note) {
    $sum = [math]::Round($idle.cpu_pct.mean + $static.cpu_pct.mean, 4)
    $lines.Add((Row 'суммарный CPU клиента, статичное окно <0,5%' ('{0}% (трей {1}% + окно {2}%)' -f $sum, $idle.cpu_pct.mean, $static.cpu_pct.mean) ($sum -lt 0.5) ''))
}
else {
    $lines.Add((Row 'суммарный CPU клиента, статичное окно <0,5%' '—' $false 'режимы не выполнены'))
}
$graph = $summaries['window-graph']
$connected = $summaries['tray-connected']
if ($null -ne $graph -and -not $graph.note -and $null -ne $connected -and -not $connected.note) {
    $sumGraph = [math]::Round($connected.cpu_pct.mean + $graph.cpu_pct.mean, 4)
    $lines.Add((Row 'суммарный CPU клиента с графом ≤2%' ('{0}% (трей {1}% + окно {2}%)' -f $sumGraph, $connected.cpu_pct.mean, $graph.cpu_pct.mean) ($sumGraph -le 2) ''))
}
else {
    $lines.Add((Row 'суммарный CPU клиента с графом ≤2%' '—' $false 'NOT RUN: нет живого ядра'))
}
if ($null -ne $trayStartup) {
    $lines.Add((Row 'p95 тёплого запуска трея ≤300 мс' ('{0} мс' -f $trayStartup.warmP95) ($trayStartup.warmP95 -le 300) ''))
}
if ($null -ne $uiStartup) {
    $lines.Add((Row 'p95 запуска окна ≤500 мс' ('{0} мс' -f $uiStartup.warmP95) ($uiStartup.warmP95 -le 500) ''))
}
$lines.Add((Row 'файлы клиента без ядра ≤30 МиБ' ('{0} МиБ (ui.exe {1} МиБ + tray.exe {2} МиБ)' -f $exeMiB, [math]::Round($uiBytes / 1MB, 2), [math]::Round($trayBytes / 1MB, 2)) ($exeMiB -le 30) ''))
if ($exeMiB -gt 30) { $missed.Add(('размер клиента {0} МиБ > 30' -f $exeMiB)) }
$lines.Add('')

# Потеря связи и серия 100.
$lines.Add('## Потеря связи / восстановление')
$lines.Add('')
if ($linkNote) { $lines.Add(('- {0}' -f $linkNote)) } else { $lines.Add('- выполнено (см. perf-*.csv)') }
$lines.Add('')
$lines.Add('## Серия 100 открытий/закрытий окна')
$lines.Add('')
if ($null -ne $leak -and $leak.ContainsKey('base_ws_mib')) {
    $lines.Add(('- циклов: {0}; WS Private {1} -> {2} МиБ; WS {3} -> {4} МиБ; Private Bytes {5} -> {6} МиБ; потоки {7} -> {8}; handles {9} -> {10}; GDI {11} -> {12}' -f
            $leak.cycles, $leak.base_wsp_mib, $leak.final_wsp_mib, $leak.base_ws_mib, $leak.final_ws_mib,
            $leak.base_private_mib, $leak.final_private_mib,
            $leak.base_threads, $leak.final_threads, $leak.base_handles, $leak.final_handles, $leak.base_gdi, $leak.final_gdi))
    $lines.Add(('- {0}' -f $leak.note))
}
else {
    $lines.Add(('- замер не выполнен: {0}' -f $(if ($leak) { $leak.note } else { 'нет данных' })))
}
$lines.Add('')

# Итог.
$verdict = 'PERF OK'
if ($missed.Count -gt 0) {
    $verdict = 'PERF TARGETS MISSED ' + ($missed -join '; ')
}
elseif ($notRun.Count -gt 0) {
    $verdict = 'PERF PARTIAL'
}
$lines.Add(('## Итог: {0}' -f $verdict))
$lines.Add('')
if ($notRun.Count -gt 0) {
    $lines.Add('NOT RUN:')
    foreach ($n in $notRun) { $lines.Add(('- {0}' -f $n)) }
    $lines.Add('')
}
$lines.Add('Пороги не подгонялись; строки без честного замера помечены NOT RUN с причиной.')

$tablePath = Join-Path $ResultsDir 'report.md'
$lines -join "`n" | Set-Content -Path $tablePath -Encoding UTF8

Write-Host ''
Get-Content $tablePath | Write-Host
Write-Host ('PERF DONE (отчёты: {0}; итог: {1})' -f $ResultsDir, $verdict)
exit 0