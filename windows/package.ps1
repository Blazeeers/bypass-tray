#Requires -Version 7
<#
.SYNOPSIS
    Публикация и упаковка клиента «Обходы» (фаза 10).
.DESCRIPTION
    publish → zip-архив и (при наличии ISCC) установщик Inno Setup.
    По умолчанию self-contained: запуск без установленного .NET Runtime.
.PARAMETER SelfContained
    Self-contained публикация (по умолчанию: да).
.PARAMETER SkipInstaller
    Пропустить сборку установщика.
#>
[CmdletBinding()]
param(
    [bool]$SelfContained = $true,
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$publishDir = Join-Path $root 'dist/publish'
$distDir = Join-Path $root 'dist'

if (Test-Path $publishDir) {
    Remove-Item $publishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $distDir -Force | Out-Null

$publishArgs = @(
    'publish', (Join-Path $root 'src/Obhody.Desktop/Obhody.Desktop.csproj'),
    '-c', 'Release', '-r', 'win-x64', '-o', $publishDir, '--nologo'
)
if ($SelfContained) {
    $publishArgs += @('--self-contained', 'true', '/p:PublishSingleFile=false')
}
else {
    $publishArgs += @('--self-contained', 'false')
}

dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    Write-Error 'Публикация не удалась.'
    exit 1
}

$zipPath = Join-Path $distDir 'Obhody-vNext-win-x64.zip'
if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath
Write-Host "Архив: $zipPath"

$isccCandidates = @(
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe',
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
)
$isccPath = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $isccPath) {
    $isccCmd = Get-Command ISCC -ErrorAction SilentlyContinue
    $isccPath = $isccCmd.Source
}

if (-not $SkipInstaller) {
    if (-not $isccPath) {
        Write-Warning 'Inno Setup не найден — установщик пропущен (только zip).'
    }
    else {
        & $isccPath (Join-Path $root 'installer/obhody.iss') "/DAppDir=$publishDir"
        if ($LASTEXITCODE -ne 0) {
            Write-Error 'Сборка установщика не удалась.'
            exit 1
        }
        Write-Host "Установщик: $(Join-Path $distDir 'Obhody-vNext-Setup.exe')"
    }
}

exit 0