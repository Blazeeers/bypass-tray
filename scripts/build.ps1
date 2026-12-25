#Requires -Version 7
# Сборка решения BypassTray (этап 9 ТЗ).
# Использование: pwsh -NoProfile -File scripts\build.ps1 [-Configuration Release]
param(
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot\..

Write-Host "=== Сборка BypassTray ($Configuration) ==="

dotnet restore BypassTray.slnx
if ($LASTEXITCODE -ne 0) {
    Write-Error "restore не удалась (код $LASTEXITCODE)"
    exit $LASTEXITCODE
}

dotnet build BypassTray.slnx -c $Configuration --no-restore --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Error "build не удалась (код $LASTEXITCODE)"
    exit $LASTEXITCODE
}

$exe = "src\App\bin\$Configuration\net10.0-windows\BypassTray.exe"
if (-not (Test-Path $exe)) {
    Write-Error "сборка не дала $exe"
    exit 1
}
Write-Host "Сборка успешна ($Configuration): $exe"
exit 0