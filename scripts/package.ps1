# P8: упаковка Rust-клиента BypassTray. Сборка release, staging-каталог
# <OutDir>\staging\BypassTray-<version>\ (ui.exe, tray.exe, README.txt, LICENSE
# при наличии), zip (Compress-Archive), SHA256SUMS.txt, manifest.json, проверка
# целостности (пересчёт хэшей), отчёт о размере файлов клиента без ядра против
# цели 30 МиБ. Работающие бинарники не заменяются — только копирование в новые
# каталоги. Без сертификата подписи — unsigned:true.
# Совместим с PowerShell 5.1.
param(
    [string]$Configuration = 'Release',
    [string]$OutDir,
    [string]$Version
)
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $repo 'artifacts\package' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$env:PATH = (Join-Path $env:USERPROFILE '.cargo\bin') + ';' + $env:PATH
Set-Location $repo

# 1. Сборка.
Write-Host ('=== Сборка ({0}) ===' -f $Configuration)
# stderr нативных команд в PS 5.1 через Tee становится ошибкой при Stop —
# на время вызова переходим на Continue.
$prevEap = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
& cargo build --workspace --release --locked 2>&1 | Tee-Object -FilePath (Join-Path $OutDir 'build.log') | Out-Null
$buildCode = $LASTEXITCODE
$ErrorActionPreference = $prevEap
if ($buildCode -ne 0) {
    Write-Host ('PACKAGE FAIL — сборка (код {0})' -f $buildCode)
    exit 1
}
$releaseDir = Join-Path $repo 'target\release'
$uiExe = Join-Path $releaseDir 'ui.exe'
$trayExe = Join-Path $releaseDir 'tray.exe'
if (-not (Test-Path $uiExe) -or -not (Test-Path $trayExe)) {
    Write-Host 'PACKAGE FAIL — нет ui.exe/tray.exe в target\release'
    exit 1
}

# 2. Версия: из ui.exe --version, иначе Cargo.toml (workspace.version).
if (-not $Version) {
    $versionOut = & $uiExe --version
    if ($versionOut -match '(\d+\.\d+\.\d+)') { $Version = $Matches[1] }
}
if (-not $Version) {
    $cargoToml = Get-Content (Join-Path $repo 'Cargo.toml') -Raw
    if ($cargoToml -match 'version\s*=\s*"(\d+\.\d+\.\d+)"') { $Version = $Matches[1] }
}
if (-not $Version) { $Version = '0.0.0' }

# 3. Staging.
$stageRoot = Join-Path $OutDir 'staging'
$stage = Join-Path $stageRoot ('BypassTray-' + $Version)
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item $uiExe $stage
Copy-Item $trayExe $stage

$readme = @'
Bypass Tray — клиент к ядру bypass-manager (Windows x64, Rust).

Запуск:
  ui.exe   — окно клиента (трей нужен для канала UI; без ядра окно откроется
             в состоянии «нет подключения»);
  tray.exe — фоновый трей (иконка в области уведомлений, канал UI, F2 —
             подключение/остановка сеанса).

Ядро (bypass-manager) ставится отдельно; endpoint.json ядра клиент читает из
%LOCALAPPDATA%\BypassTray\data.

Обновление и откат:
  1. Закройте ui.exe и tray.exe (меню трея — Выйти).
  2. Сделайте резервную копию заменяемого файла (ui.exe или tray.exe) в любое
     место вне папки установки.
  3. Замените файл новой версией из архива.
  4. Откат: верните резервную копию на место заменяемого файла.

Журналы: %LOCALAPPDATA%\BypassTray\logs (ui.log, tray.log).
Удаление: закройте приложение, удалите файлы клиента; каталоги
%LOCALAPPDATA%\BypassTray и %APPDATA%\BypassTray (настройки) — на ваше
усмотрение, установщик их не создаёт.
'@
$readme | Set-Content -Path (Join-Path $stage 'README.txt') -Encoding UTF8

$license = $null
foreach ($candidate in @('LICENSE', 'LICENSE.md', 'LICENSE-MIT', 'LICENSE-APACHE')) {
    $path = Join-Path $repo $candidate
    if (Test-Path $path) { $license = $path; break }
}
if ($license) { Copy-Item $license $stage }

# 4. Установщик Windows: installer\BypassTray.iss — скрипт Inno Setup от C#-версии
# (пакует artifacts\win-x64, self-contained .NET-комплект); для Rust-клиента
# непригоден. Установщик Windows для Rust-клиента ещё не собирается — в архив
# кладётся zip-комплект; см. отчёт ниже.

# 5. Zip.
$zip = Join-Path $OutDir ('BypassTray-' + $Version + '-win64.zip')
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stageRoot ('BypassTray-' + $Version)) -DestinationPath $zip -CompressionLevel Optimal

# SHA256 файла: Get-FileHash, где доступен; иначе .NET-криптография
# (в минимальной сборке PS 5.1 на этой машине Get-FileHash нет).
function Get-Sha256([string]$path) {
    if (Get-Command Get-FileHash -ErrorAction SilentlyContinue) {
        return (Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($path)
        try {
            return ([BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant()
        }
        finally { $stream.Dispose() }
    }
    finally { $sha.Dispose() }
}

# 6. SHA256SUMS.txt и manifest.json.
$artifacts = @(
    (Join-Path $stage 'ui.exe'),
    (Join-Path $stage 'tray.exe'),
    (Join-Path $stage 'README.txt')
)
if ($license) { $artifacts += (Join-Path $stage ([System.IO.Path]::GetFileName($license))) }
$artifacts += $zip

$sumLines = New-Object System.Collections.Generic.List[string]
$files = New-Object System.Collections.Generic.List[object]
foreach ($artifact in $artifacts) {
    $hash = Get-Sha256 $artifact
    $bytes = (Get-Item $artifact).Length
    # Относительный путь к OutDir (GetRelativePath нет в .NET Framework).
    $rel = $artifact.Substring($OutDir.Length + 1) -replace '\\', '/'
    $sumLines.Add(('{0} *{1}' -f $hash, $rel))
    $files.Add(@{ path = $rel; sha256 = $hash; bytes = $bytes })
}
$sumsPath = Join-Path $OutDir 'SHA256SUMS.txt'
$sumLines -join "`n" | Set-Content -Path $sumsPath -Encoding UTF8

$rustc = (& rustc --version) 2>$null
$manifest = @{
    version  = $Version
    files    = $files
    unsigned = $true
    built_at = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    rustc    = $rustc
}
$manifestPath = Join-Path $OutDir 'manifest.json'
$manifest | ConvertTo-Json -Depth 5 | Set-Content -Path $manifestPath -Encoding UTF8

# 7. Проверка целостности: пересчёт хэшей по manifest.json.
$reloaded = Get-Content $manifestPath -Raw | ConvertFrom-Json
$integrityOk = $true
foreach ($file in $reloaded.files) {
    $full = Join-Path $OutDir ($file.path -replace '/', '\')
    $hash = Get-Sha256 $full
    if ($hash -ne $file.sha256) { $integrityOk = $false }
}
if (-not $integrityOk) {
    Write-Host 'PACKAGE FAIL — пересчёт хэшей не совпал с manifest.json'
    exit 1
}

# 8. Отчёт о размере файлов клиента без ядра (цель — 30 МиБ).
$clientBytes = (Get-Item $uiExe).Length + (Get-Item $trayExe).Length
$clientMiB = [math]::Round($clientBytes / 1MB, 2)
$sizeVerdict = if ($clientMiB -le 30) { 'OK' } else { 'FAIL' }

Write-Host ''
Write-Host ('Каталог: {0}' -f $OutDir)
Write-Host ('Staging: {0}' -f $stage)
Write-Host ('Zip: {0} ({1} МиБ)' -f $zip, [math]::Round((Get-Item $zip).Length / 1MB, 2))
Write-Host ('Файлы клиента без ядра: {0} МиБ (цель 30 МиБ) — {1}' -f $clientMiB, $sizeVerdict)
Write-Host 'Установщик Windows: не собирается для Rust-клиента (installer\BypassTray.iss — C#-версия); в архиве zip-комплект.'
Write-Host 'Подпись: сертификат недоступен — unsigned:true.'
Write-Host ('PACKAGE OK {0}' -f $OutDir)
exit 0