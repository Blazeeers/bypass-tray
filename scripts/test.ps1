#Requires -Version 7
# Тесты решения BypassTray (этап 9 ТЗ): сборка (если нужно) + dotnet test --no-build + сводка.
# Использование: pwsh -NoProfile -File scripts\test.ps1 [-Configuration Release] [-SkipIntegration]
param(
    [string]$Configuration = 'Release',
    [switch]$SkipIntegration
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot\..

# dotnet test --no-build требует готовой сборки: если её нет — собираем.
$marker = "src\App\bin\$Configuration\net10.0-windows\BypassTray.dll"
if (-not (Test-Path $marker)) {
    Write-Host "Сборка не найдена — собираю ($Configuration)..."
    dotnet build BypassTray.slnx -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) {
        Write-Error "сборка не удалась (код $LASTEXITCODE)"
        exit $LASTEXITCODE
    }
}

$testArgs = @('test', 'BypassTray.slnx', '-c', $Configuration, '--no-build', '--nologo')
if ($SkipIntegration) {
    # Интеграционные тесты (namespace BypassTray.Integration) запускают настоящего демона.
    $testArgs += @('--filter', 'FullyQualifiedName!~Integration')
    Write-Host 'Интеграционные тесты пропущены (-SkipIntegration).'
}

Write-Host "=== Тесты BypassTray ($Configuration) ==="
$output = & dotnet @testArgs 2>&1
$code = $LASTEXITCODE
$output | ForEach-Object { $_.ToString() } | Write-Host

# Сводка: строки итога каждого проекта (локализованы: Passed!/Failed! или Пройден!/Не пройдено).
$summaries = $output | Select-String -Pattern 'Passed!|Failed!|Пройден!|Не пройдено'
foreach ($line in $summaries) { Write-Host "Сводка: $($line.Line.Trim())" }

if ($code -ne 0) {
    Write-Error "тесты не прошли (код $code)"
    exit $code
}
Write-Host 'Тесты прошли.'
exit 0