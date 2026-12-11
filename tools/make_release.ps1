# Локальная упаковка релиза: то же имя и тот же состав, что в CI.
# Запуск: powershell -NoProfile -ExecutionPolicy Bypass -File tools\make_release.ps1
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$match = Select-String -Path "pyproject.toml" -Pattern '^version\s*=\s*"([^"]+)"' |
    Select-Object -First 1
if (-not $match) { Write-Error "Не нашёл version в pyproject.toml"; exit 1 }
$version = $match.Matches[0].Groups[1].Value

$appDir = Join-Path $root "dist\Обходы"
if (-not (Test-Path -LiteralPath $appDir)) {
    Write-Error "Нет dist\Обходы — сначала собери программу"; exit 1
}

$required = @(
    (Join-Path $appDir "Обходы.exe"),
    (Join-Path $appDir "unins.exe"),
    (Join-Path $appDir "web\index.html"),
    (Join-Path $appDir "bin\tun2socks.exe"),
    (Join-Path $appDir "bin\wintun.dll")
)
$missing = @($required | Where-Object { -not (Test-Path -LiteralPath $_) })
if ($missing.Count -gt 0) {
    Write-Error ("В сборке нет обязательных файлов: " + ($missing -join ", "))
    exit 1
}

$zip = Join-Path $root "dist\obhody-$version.zip"
Remove-Item -LiteralPath $zip -ErrorAction SilentlyContinue
# Без \* в архив попадает сама папка «Обходы» — её и ждёт update.ps1.
Compress-Archive -Path $appDir -DestinationPath $zip

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    $entries = @($archive.Entries |
        ForEach-Object { $_.FullName.Replace('\', '/') })
} finally { $archive.Dispose() }

$wanted = @(
    "Обходы/Обходы.exe",
    "Обходы/unins.exe",
    "Обходы/web/index.html",
    "Обходы/bin/tun2socks.exe",
    "Обходы/bin/wintun.dll"
)
$absent = @($wanted | Where-Object { $entries -notcontains $_ })
if ($absent.Count -gt 0) {
    Write-Error ("В архиве нет обязательных файлов: " + ($absent -join ", "))
    exit 1
}

Write-Host "Архив: $zip; состав полный"
