#Requires -Version 7
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

dotnet build "$root/Obhody.slnx" -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Error "Сборка $Configuration завершилась с ошибкой."
    exit 1
}

Write-Host "Сборка $Configuration успешна." -ForegroundColor Green
exit 0