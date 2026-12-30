# P8: e2e-проверка релизных бинарников Rust-клиента (ui.exe, tray.exe).
# Проверки: существование файлов; tray --smoke -> «SMOKE OK», код 0;
# ui --smoke 1500 -> «UI SMOKE OK», код 0; ui --capture 01/48 -> «CAPTURE OK»,
# код 0, PNG > 20 КБ; неизвестный id экрана -> код 2; ui --version -> версия.
# Интерактивная приёмка мышью — отдельный этап, сюда не входит.
# Совместим с PowerShell 5.1.
param(
    [string]$UiExe,
    [string]$TrayExe,
    [string]$ResultsDir,
    [int]$TimeoutSec = 30
)
$ErrorActionPreference = 'Continue'

$repo = Split-Path -Parent $PSScriptRoot
if (-not $UiExe) { $UiExe = Join-Path $repo 'target\release\ui.exe' }
if (-not $TrayExe) { $TrayExe = Join-Path $repo 'target\release\tray.exe' }
if (-not $ResultsDir) {
    $ResultsDir = Join-Path $repo ('artifacts\e2e\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
New-Item -ItemType Directory -Force -Path $ResultsDir | Out-Null

$script:failures = 0

function Check([string]$name, [bool]$ok, [string]$detail) {
    if ($ok) {
        Write-Host ('{0} OK — {1}' -f $name, $detail)
    }
    else {
        Write-Host ('{0} FAIL — {1}' -f $name, $detail)
        $script:failures++
    }
}

# Запуск EXE с перехватом вывода и таймаутом; возвращает hashtable.
function Invoke-Exe([string]$exe, [string[]]$exeArgs, [string]$logName) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    # ArgumentList нет в .NET Framework (PS 5.1): собираем строку, аргументы с
    # пробелами — в кавычках.
    $quoted = foreach ($a in $exeArgs) {
        if ($a -match '[\s"]') { '"' + $a + '"' } else { $a }
    }
    $psi.Arguments = $quoted -join ' '
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $p = New-Object System.Diagnostics.Process
    $p.StartInfo = $psi
    $p.Start() | Out-Null
    $stdoutTask = $p.StandardOutput.ReadToEndAsync()
    $stderrTask = $p.StandardError.ReadToEndAsync()
    $exited = $p.WaitForExit($TimeoutSec * 1000)
    $result = @{ exited = $exited; code = -1; stdout = ''; stderr = '' }
    if ($exited) {
        $result.code = $p.ExitCode
        $result.stdout = $stdoutTask.Result
        $result.stderr = $stderrTask.Result
    }
    else {
        $p.Kill()
        $p.WaitForExit() | Out-Null
    }
    $logPath = Join-Path $ResultsDir $logName
    ("exit={0}`n--stdout--`n{1}`n--stderr--`n{2}" -f $result.code, $result.stdout, $result.stderr) |
        Set-Content -Path $logPath -Encoding UTF8
    return $result
}

# 1. Файлы существуют.
Check 'files' ((Test-Path $UiExe) -and (Test-Path $TrayExe)) "ui=$UiExe tray=$TrayExe"
if ($script:failures -gt 0) {
    Write-Host 'E2E FAIL'
    exit 1
}

# 2. tray --smoke -> «SMOKE OK», код 0.
$r = Invoke-Exe $TrayExe @('--smoke') 'tray-smoke.log'
Check 'tray-smoke' (($r.exited) -and ($r.code -eq 0) -and ($r.stdout -match 'SMOKE OK')) "exit=$($r.code) $($r.stdout.Trim())"

# 3. ui --smoke 1500 -> «UI SMOKE OK», код 0.
$r = Invoke-Exe $UiExe @('--smoke', '1500') 'ui-smoke.log'
Check 'ui-smoke' (($r.exited) -and ($r.code -eq 0) -and ($r.stdout -match 'UI SMOKE OK')) "exit=$($r.code) $($r.stdout.Trim())"

# 4. Захваты 01 и 48: «CAPTURE OK», код 0, PNG > 20 КБ.
foreach ($screen in @('01', '48')) {
    $png = Join-Path $ResultsDir ('capture-' + $screen + '.png')
    if (Test-Path $png) { Remove-Item $png -Force }
    $r = Invoke-Exe $UiExe @('--capture', $screen, '--out', $png) ('capture-' + $screen + '.log')
    $sizeOk = (Test-Path $png) -and ((Get-Item $png).Length -gt 20 * 1024)
    $sizeText = if (Test-Path $png) { '{0} bytes' -f (Get-Item $png).Length } else { 'нет файла' }
    Check ('capture-' + $screen) (($r.exited) -and ($r.code -eq 0) -and ($r.stdout -match 'CAPTURE OK') -and $sizeOk) "exit=$($r.code) $($r.stdout.Trim()) size=$sizeText"
}

# 5. Неизвестный id экрана -> код 2.
$r = Invoke-Exe $UiExe @('--capture', '99', '--out', (Join-Path $ResultsDir 'capture-99.png')) 'capture-99.log'
Check 'capture-unknown' (($r.exited) -and ($r.code -eq 2)) "exit=$($r.code) stderr=$($r.stderr.Trim())"

# 6. ui --version выводит версию.
$r = Invoke-Exe $UiExe @('--version') 'version.log'
Check 'version' (($r.exited) -and ($r.code -eq 0) -and ($r.stdout -match '\d+\.\d+\.\d+')) "exit=$($r.code) $($r.stdout.Trim())"

if ($script:failures -gt 0) {
    Write-Host ('E2E FAIL ({0} проверок провалено; отчёты: {1})' -f $script:failures, $ResultsDir)
    exit 1
}
Write-Host ('E2E OK (отчёты: {0})' -f $ResultsDir)
exit 0