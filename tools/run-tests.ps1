# Прогон тестов и отчёт-пример испытаний (этап 8).
# 1. Сборка Release. 2. Полный прогон тестов (включая ScenarioReportTests,
# который исполняет авто-сценарии и пишет docs/report-sample/report.md/report.json).
# 3. Проверка отчёта-примера: нет имени пользователя и секретов.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot\..

dotnet build BypassTray.slnx -c Release --nologo
if ($LASTEXITCODE -ne 0) { Write-Error 'сборка не удалась'; exit $LASTEXITCODE }

dotnet test BypassTray.slnx -c Release --no-build --nologo
if ($LASTEXITCODE -ne 0) { Write-Error 'тесты не прошли'; exit $LASTEXITCODE }

$reportMd = 'docs\report-sample\report.md'
$reportJson = 'docs\report-sample\report.json'
if (-not (Test-Path $reportMd) -or -not (Test-Path $reportJson)) {
    Write-Error "отчёт-пример не сформирован: $reportMd / $reportJson"
    exit 1
}

$md = Get-Content $reportMd -Raw
$json = Get-Content $reportJson -Raw
if ($md -match 'Egor' -or $json -match 'Egor') {
    Write-Error 'в отчёте-примере найдено имя пользователя'
    exit 1
}
foreach ($id in 'T01','T02','T03','T04','T05','T06','T07','T08','T09','T10','T11','T12','T13','T14','T15','T16','T17','T18','T19') {
    if ($json -notmatch [regex]::Escape($id)) {
        Write-Error "в отчёте-примере нет сценария $id"
        exit 1
    }
}

Write-Host "Отчёт-пример: $reportMd, $reportJson — OK"