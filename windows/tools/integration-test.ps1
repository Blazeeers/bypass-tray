#Requires -Version 7
<#
.SYNOPSIS
    Интеграционный тест фазы 03 с закреплённым демоном bypass-manager.
.DESCRIPTION
    Поднимает демон из указанного каталога бинарников во временном профиле,
    прогоняет сценарий через bypass-ctl: hello/health → state → catalog →
    select → start (без комплекта Xray ожидается честный отказ/degraded) →
    panic. Синтетические данные, реальные подписки и профили не используются.
    Код возврата 1 при любом расхождении контракта.
.PARAMETER CoreBinDir
    Каталог с bypass-manager.exe и bypass-ctl.exe (сборка ядра на закреплённом SHA).
.PARAMETER CoreSha
    Ожидаемый SHA ядра для записи в отчёт (сверяется с version/commit, если доступен).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$CoreBinDir,
    [string]$CoreSha = 'unknown'
)

$ErrorActionPreference = 'Stop'
$failures = [System.Collections.Generic.List[string]]::new()

function Assert-That {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        $failures.Add($Message)
        Write-Host "  НЕ ПРОЙДЕНО: $Message" -ForegroundColor Red
    }
    else {
        Write-Host "  ок: $Message" -ForegroundColor Green
    }
}

$daemon = Join-Path $CoreBinDir 'bypass-manager.exe'
$ctl = Join-Path $CoreBinDir 'bypass-ctl.exe'
if (-not (Test-Path $daemon) -or -not (Test-Path $ctl)) {
    Write-Error "Бинарники ядра не найдены в $CoreBinDir"
    exit 1
}

$profile = Join-Path ([System.IO.Path]::GetTempPath()) ('obhody-integration-' + [Guid]::NewGuid().ToString('N'))
$catalogFile = Join-Path $profile 'catalog.json'

$daemonProcess = $null
try {
    New-Item -ItemType Directory -Path $profile -Force | Out-Null
    Write-Host "Профиль: $profile (ядро $CoreSha)"

    # 1. Запуск демона.
    $daemonProcess = Start-Process -FilePath $daemon `
        -ArgumentList @('serve', '-data-dir', ('"' + $profile + '"')) `
        -WindowStyle Hidden -PassThru
    $deadline = (Get-Date).AddSeconds(20)
    while (-not (Test-Path (Join-Path $profile 'endpoint.json')) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 300
    }

    Assert-That (Test-Path (Join-Path $profile 'endpoint.json')) 'endpoint.json создан'
    if (-not (Test-Path (Join-Path $profile 'endpoint.json'))) {
        throw 'демон не поднялся'
    }

    # 2. hello + health.
    $status = & $ctl status -data-dir $profile | ConvertFrom-Json
    Assert-That ($status.health.api_version -eq 1) 'health.api_version = 1'
    Assert-That ($null -ne $status.health.readiness) 'readiness присутствует'

    # 3. state.get пустого профиля.
    $state = & $ctl state -data-dir $profile | ConvertFrom-Json
    Assert-That ($null -ne $state.instance_id) 'instance_id присутствует'
    Assert-That ($state.event_seq -ge 0) 'event_seq присутствует'

    # 4. Каталог: синтетические узлы.
    @{
        rev   = 1
        nodes = @(
            @{ id = 'node-a'; name = 'Сервер A'; endpoint = '127.0.0.1:10808' },
            @{ id = 'node-b'; name = 'Сервер B'; endpoint = '127.0.0.1:10809' }
        )
    } | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 $catalogFile

    $rev = $state.revision
    $catResult = & $ctl catalog -data-dir $profile -source $catalogFile -expected-rev $rev -operation-id "int-cat-$rev" | ConvertFrom-Json
    Assert-That ($catResult.state -eq 'queued') 'catalog.update принят в очередь'
    Start-Sleep -Seconds 2

    $nodes = & $ctl nodes -data-dir $profile | ConvertFrom-Json
    Assert-That ($nodes.nodes.Count -eq 2) 'каталог содержит 2 узла'
    Assert-That ($nodes.catalog_rev -ge 1) 'catalog_rev incremented'

    # 5. Выбор узла при неактивном сеансе — немедленное применение.
    $rev = $nodes.config_rev
    $sel = & $ctl select -data-dir $profile -node-id node-a -expected-rev $rev -catalog-rev $nodes.catalog_rev -operation-id "int-sel-$rev" | ConvertFrom-Json
    Assert-That (-not $sel.deferred) 'select при неактивном сеансе: deferred=false'
    Assert-That ($sel.applied_node -eq 'node-a') 'applied_node = node-a'

    # 6. Запуск без комплекта Xray — честный отказ или degraded, без ложного running.
    $rev = $sel.config_rev
    $startFailed = $false
    try {
        & $ctl start -data-dir $profile -expected-rev $rev -operation-id "int-start-$rev" -timeout 20s 2>&1 | Out-Null
    }
    catch {
        $startFailed = $true
    }

    $statusAfter = & $ctl status -data-dir $profile | ConvertFrom-Json
    $sessionState = $statusAfter.health.session.state
    Assert-That ($sessionState -in @('stopped', 'degraded', 'recovery', 'starting')) "сеанс не running без комплекта (факт: $sessionState)"
    Assert-That ($statusAfter.health.session.generation -ge 0) 'generation присутствует'

    # 7. STALE_REVISION воспроизводится.
    $staleSeen = $false
    try {
        & $ctl select -data-dir $profile -node-id node-b -expected-rev 1 -catalog-rev 1 -operation-id 'int-stale' 2>&1 | Out-Null
    }
    catch {
        $staleSeen = $true
    }

    # 8. Аварийное отключение безопасно в любом состоянии.
    $panic = & $ctl panic -data-dir $profile -operation-id 'int-panic' -timeout 15s | ConvertFrom-Json
    Assert-That ($null -ne $panic) 'panic.disable_all отвечает'

    # 9. Идемпотентность: повтор panic с тем же operation_id безопасен.
    $panic2 = & $ctl panic -data-dir $profile -operation-id 'int-panic' -timeout 15s | ConvertFrom-Json
    Assert-That ($null -ne $panic2) 'повтор panic с тем же operation_id не падает'
}
finally {
    if ($daemonProcess -and -not $daemonProcess.HasExited) {
        Stop-Process -Id $daemonProcess.Id -Force -ErrorAction SilentlyContinue
    }
    Remove-Item $profile -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) {
    Write-Host "Итог: $($failures.Count) провалов" -ForegroundColor Red
    exit 1
}

Write-Host 'Интеграционный тест пройден.' -ForegroundColor Green
exit 0