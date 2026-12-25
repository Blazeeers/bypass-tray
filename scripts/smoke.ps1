#Requires -Version 7
# Смоук BypassTray (этап 9 ТЗ): по умолчанию ТОЛЬКО ЧИТАЕТ состояние отдельного тестового профиля.
# - запускает BypassTray.exe на 5–8 секунд (свой процесс, каталог приложения не читает и не пишет);
# - проверяет, что процесс жив и окно создано;
# - проверяет отсутствие записи в чужой data-dir (лабораторный каталог этапа 0 и клиентские настройки);
# - останавливает СВОЙ процесс по PID.
# Использование: pwsh -NoProfile -File scripts\smoke.ps1 [-DataDir <каталог>] [-ExePath <exe>] [-Full]
param(
    # Тестовый каталог: свой temp-каталог по умолчанию; НЕ каталог пользователя и НЕ чужой лаб.
    [string]$DataDir,
    # Путь к BypassTray.exe: по умолчанию опубликованная сборка, иначе dev-сборка.
    [string]$ExePath,
    # Путь к bypass-manager.exe для -Full (полный цикл с демоном на тестовом каталоге).
    [string]$CoreExePath = 'C:\Users\Egor Egorov\bypass-manager\bin\bypass-manager.exe',
    # Полный цикл: запуск демона на тестовом каталоге (с предупреждением; клиент каталог из аргумента не принимает).
    [switch]$Full
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot\..

# 1. Тестовый каталог.
if ([string]::IsNullOrWhiteSpace($DataDir)) {
    $DataDir = Join-Path $env:TEMP ('BypassTray-smoke-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
Write-Host "Тестовый каталог: $DataDir"

# 2. EXE.
if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = if (Test-Path 'artifacts\win-x64\BypassTray.exe') { 'artifacts\win-x64\BypassTray.exe' }
               else { 'src\App\bin\Release\net10.0-windows\BypassTray.exe' }
}
if (-not (Test-Path $ExePath)) {
    Write-Error "нет $ExePath — сначала scripts\build.ps1 или scripts\publish.ps1"
    exit 1
}

# 3. Свой процесс уже запущен? (Mutex одного экземпляра: второй показал бы диалог и вышел.)
$existing = Get-Process -Name BypassTray -ErrorAction SilentlyContinue
if ($existing) {
    Write-Error "BypassTray уже запущен (PID $($existing.Id -join ', ')) — закройте его; чужие процессы смоук не трогает."
    exit 1
}

# 4. Снимок «чужого» data-dir до запуска: лабораторный каталог этапа 0 и клиентские настройки.
$labDir = Join-Path $env:LOCALAPPDATA 'BypassTrayLab\test01'
$settingsFile = Join-Path $env:APPDATA 'BypassTray\client-settings.json'
function Get-Snapshot([string]$dir) {
    if (-not (Test-Path $dir)) { return @() }
    Get-ChildItem $dir -Recurse -File -ErrorAction SilentlyContinue |
        ForEach-Object { '{0}|{1}|{2}' -f $_.FullName, $_.LastWriteTimeUtc.Ticks, $_.Length } |
        Sort-Object
}
$labBefore = Get-Snapshot $labDir
$settingsBefore = if (Test-Path $settingsFile) { (Get-Item $settingsFile).LastWriteTimeUtc.Ticks } else { -1 }

# 5. Запуск своего процесса.
Write-Host "Запуск: $ExePath"
$p = Start-Process $ExePath -PassThru
try {
    Start-Sleep -Seconds 6
    $p.Refresh()
    $alive = -not $p.HasExited
    $windowCreated = $p.MainWindowHandle -ne 0
    $title = $p.MainWindowTitle
    Write-Host "alive=$alive window=$windowCreated title='$title' pid=$($p.Id)"

    $ok = $alive -and $windowCreated
    if (-not $alive) { Write-Error 'процесс завершился сразу — см. логи приложения'; exit 1 }

    # 6. Полный цикл (только по явному флагу): демон на тестовом каталоге.
    if ($Full) {
        Write-Warning '-Full: клиент берёт каталог ядра из клиентских настроек (%APPDATA%\BypassTray\client-settings.json), а не из аргумента; проверяется только запуск демона на тестовом каталоге.'
        if (-not (Test-Path $CoreExePath)) {
            Write-Error "нет $CoreExePath — укажите -CoreExePath"
            exit 1
        }
        $d = Start-Process $CoreExePath -ArgumentList @('serve', '-data-dir', $DataDir) -PassThru
        $endpoint = Join-Path $DataDir 'endpoint.json'
        $deadline = (Get-Date).AddSeconds(15)
        while (-not (Test-Path $endpoint) -and (Get-Date) -lt $deadline -and -not $d.HasExited) {
            Start-Sleep -Milliseconds 500
        }
        $endpointOk = Test-Path $endpoint
        Write-Host "демон: pid=$($d.Id) alive=$(-not $d.HasExited) endpoint.json=$endpointOk"
        if (-not $d.HasExited) {
            Stop-Process -Id $d.Id -Force -ErrorAction SilentlyContinue
            $d.WaitForExit(5000) | Out-Null
            Write-Host "демон остановлен по PID: exited=$($d.HasExited)"
        }
        $ok = $ok -and $endpointOk
    }

    # 7. Отсутствие записи в чужой data-dir.
    $labAfter = Get-Snapshot $labDir
    $labUnchanged = -not (Compare-Object $labBefore $labAfter)
    $settingsAfter = if (Test-Path $settingsFile) { (Get-Item $settingsFile).LastWriteTimeUtc.Ticks } else { -1 }
    $settingsUnchanged = $settingsAfter -eq $settingsBefore
    Write-Host "чужой data-dir без изменений: lab=$labUnchanged client-settings=$settingsUnchanged"
    $ok = $ok -and $labUnchanged -and $settingsUnchanged
}
finally {
    # 8. Остановка СВОЕГО процесса по PID.
    if (-not $p.HasExited) {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 1
        $p.Refresh()
    }
    Write-Host "свой процесс остановлен: exited=$($p.HasExited) pid=$($p.Id)"
}

if ($ok) {
    Write-Host 'Смоук: OK'
    exit 0
}
Write-Error 'Смоук: ПРОВАЛ (см. строки выше)'
exit 1