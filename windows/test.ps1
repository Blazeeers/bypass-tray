#Requires -Version 7
[CmdletBinding()]
param(
    [string]$Filter,
    [string]$ResultsDirectory = (Join-Path $PSScriptRoot 'TestResults')
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

$arguments = @('test', "$root/tests/Obhody.Tests/Obhody.Tests.csproj", '-c', 'Release', '--nologo', '--logger', 'trx')
if ($Filter) {
    $arguments += @('--filter', $Filter)
}
$arguments += @('--results-directory', $ResultsDirectory)

dotnet @arguments
if ($LASTEXITCODE -ne 0) {
    Write-Error "Тесты завершились с ошибкой."
    exit 1
}

exit 0