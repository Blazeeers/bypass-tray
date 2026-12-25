#Requires -Version 7
# Сборка установщика BypassTray (этап 14): Inno Setup → artifacts\BypassTray-Setup-<версия>.exe.
# Использование: pwsh -NoProfile -File scripts\installer.ps1 [-Configuration Release] [-SkipPublish] [-Version 1.2.3]
param(
    [string]$Configuration = 'Release',
    [switch]$SkipPublish,
    [string]$Version
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot\..

# Публикация: установщик упаковывает ровно тот комплект, что лежит в artifacts\win-x64.
if (-not $SkipPublish) {
    Write-Host '=== Публикация (scripts\publish.ps1) ==='
    & (Join-Path $PSScriptRoot 'publish.ps1') -Configuration $Configuration
}

# Версия: из <Version> в src\App\App.csproj; если элемент отсутствует — 0.1.0.
if (-not $Version) {
    $csproj = Get-Content 'src\App\App.csproj' -Raw
    if ($csproj -match '<Version>\s*([^<]+?)\s*</Version>') { $Version = $Matches[1] }
    else { $Version = '0.1.0' }
}
Write-Host "=== Установщик BypassTray $Version (Inno Setup) ==="

# Поиск ISCC.exe в нескольких местах (путь не хардкодим): Get-Command + типовые каталоги.
$iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
if (-not $iscc) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    $iscc = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
}
if (-not $iscc) {
    Write-Error 'ISCC.exe не найден (нужен Inno Setup 6). Установите Inno Setup 6 и повторите.'
    exit 1
}
Write-Host "ISCC: $iscc"

$iss = 'installer\BypassTray.iss'
if (-not (Test-Path $iss)) {
    Write-Error "нет скрипта установщика $iss"
    exit 1
}

& $iscc /Qp "/DAppVersion=$Version" $iss
if ($LASTEXITCODE -ne 0) {
    Write-Error "ISCC завершился с кодом $LASTEXITCODE"
    exit $LASTEXITCODE
}

# Контроль результата: файл должен существовать; печатаем размер и SHA256.
$setup = Join-Path 'artifacts' "BypassTray-Setup-$Version.exe"
if (-not (Test-Path $setup)) {
    Write-Error "установщик не создан: $setup"
    exit 1
}
$fi = Get-Item $setup
$sha = (Get-FileHash $setup -Algorithm SHA256).Hash
Write-Host ("Установщик: {0} ({1:N1} МиБ)" -f $setup, ($fi.Length / 1MB))
Write-Host "SHA256: $sha"
exit 0