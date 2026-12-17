#Requires -Version 7
<#
.SYNOPSIS
    Интеграционный тест фаз 03–04 с закреплённым демоном bypass-manager.
.DESCRIPTION
    Поднимает демон из указанного каталога бинарников во временном профиле и
    два локальных probe-сервера (свободные порты, HTTP 200 на любой запрос —
    движок ядра работает внутри того же бинарника в роли engine и проксирует
    на адрес узла). Прогоняет полный вертикальный сценарий:
    catalog → settings → apply → select A → start (running) →
    select B (deferred, applied остаётся A) → restart (applied=B, gen+1) →
    stop → panic. Синтетические данные, реальные подписки не используются.
.PARAMETER CoreBinDir
    Каталог с bypass-manager.exe и bypass-ctl.exe (сборка ядра на закреплённом SHA).
.PARAMETER CoreSha
    Ожидаемый SHA ядра для записи в отчёт.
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

# Свободные порты для probe-серверов.
function Get-FreePort {
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
    $listener.Stop()
    return $port
}

$portA = Get-FreePort
$portB = Get-FreePort

# Probe-серверы: HTTP 200 на любой запрос (движок проксирует HEAD /probe сюда).
$probeJobs = foreach ($port in @($portA, $portB)) {
    Start-Job -ScriptBlock {
        param($port)
        $ErrorActionPreference = 'Stop'
        $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $port)
        $listener.Start()
        $resp = [System.Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Length: 0`r`nConnection: close`r`n`r`n")
        while ($true) {
            $client = $listener.AcceptTcpClient()
            $stream = $client.GetStream()
            $buf = New-Object byte[] 4096
            $null = $stream.Read($buf, 0, $buf.Length)
            $stream.Write($resp, 0, $resp.Length)
            $stream.Flush()
            $client.Close()
        }
    } -ArgumentList $port
}

$profile = Join-Path ([System.IO.Path]::GetTempPath()) ('obhody-integration-' + [Guid]::NewGuid().ToString('N'))
$catalogFile = Join-Path $profile 'catalog.json'
$daemonProcess = $null

try {
    New-Item -ItemType Directory -Path $profile -Force | Out-Null
    Write-Host "Профиль: $profile (ядро $CoreSha, probe-порты $portA/$portB)"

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

    # 3. Каталог: синтетические узлы с адресами probe-серверов.
    @{
        rev   = 1
        nodes = @(
            @{ id = 'node-a'; name = 'Сервер A'; endpoint = "127.0.0.1:$portA" },
            @{ id = 'node-b'; name = 'Сервер B'; endpoint = "127.0.0.1:$portB" }
        )
    } | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 $catalogFile

    $state = & $ctl state -data-dir $profile | ConvertFrom-Json
    $catResult = & $ctl catalog -data-dir $profile -source $catalogFile -expected-rev $state.revision -operation-id 'int-cat' | ConvertFrom-Json
    Assert-That ($catResult.state -eq 'queued') 'catalog.update принят в очередь'
    Start-Sleep -Seconds 2

    $nodes = & $ctl nodes -data-dir $profile | ConvertFrom-Json
    Assert-That ($nodes.nodes.Count -eq 2) 'каталог содержит 2 узла'

    # 4. Настройки и профиль.
    @{ mode = 'all'; profiles = @(@{ id = 'main'; name = 'Основной' }) } |
        ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 (Join-Path $profile 'settings.json')
    $nodes = & $ctl nodes -data-dir $profile | ConvertFrom-Json
    & $ctl set -data-dir $profile -patch-file (Join-Path $profile 'settings.json') -expected-rev $nodes.config_rev -operation-id 'int-set' | Out-Null
    $state = & $ctl state -data-dir $profile | ConvertFrom-Json
    & $ctl apply -data-dir $profile -profile-id main -expected-rev $state.revision -operation-id 'int-apply' | Out-Null

    # 5. Выбор A и запуск: сеанс должен стать running.
    $state = & $ctl state -data-dir $profile | ConvertFrom-Json
    $selA = & $ctl select -data-dir $profile -node-id node-a -expected-rev $state.revision -catalog-rev $nodes.catalog_rev -operation-id 'int-sel-a' | ConvertFrom-Json
    Assert-That (-not $selA.deferred) 'select A при неактивном сеансе: deferred=false'
    $state = & $ctl state -data-dir $profile | ConvertFrom-Json
    & $ctl start -data-dir $profile -expected-rev $state.revision -operation-id 'int-start' -timeout 25s | Out-Null

    $health = & $ctl status -data-dir $profile | ConvertFrom-Json
    Assert-That ($health.health.session.state -eq 'running') "сеанс running после start (факт: $($health.health.session.state))"
    $genA = $health.health.session.generation

    # 6. Выбор B при работающем A: отложенное применение.
    $state = & $ctl state -data-dir $profile | ConvertFrom-Json
    $selB = & $ctl select -data-dir $profile -node-id node-b -expected-rev $state.revision -catalog-rev $nodes.catalog_rev -operation-id 'int-sel-b' | ConvertFrom-Json
    Assert-That ($selB.deferred) 'select B при работающем A: deferred=true'
    Assert-That ($selB.applied_node -eq 'node-a') "applied остаётся A (факт: $($selB.applied_node))"
    Assert-That ($selB.pending_node -eq 'node-b') "pending = B (факт: $($selB.pending_node))"
    $state = & $ctl state -data-dir $profile | ConvertFrom-Json
    Assert-That ($state.data.pending_node -eq 'node-b') 'state.get подтверждает pending_node'

    # 7. Подтверждённый перезапуск: B применяется, новое поколение.
    $state = & $ctl state -data-dir $profile | ConvertFrom-Json
    $restart = & $ctl restart -data-dir $profile -expected-rev $state.revision -operation-id 'int-restart' -timeout 25s | ConvertFrom-Json
    Assert-That ($restart.generation -gt $genA) "generation вырос ($genA → $($restart.generation))"
    Start-Sleep -Seconds 2
    $state = & $ctl state -data-dir $profile | ConvertFrom-Json
    Assert-That ($state.data.applied_node -eq 'node-b') "applied_node = B после перезапуска (факт: $($state.data.applied_node))"
    Assert-That (-not $state.data.pending_node) 'pending_node очищен'
    $health = & $ctl status -data-dir $profile | ConvertFrom-Json
    Assert-That ($health.health.session.state -eq 'running') 'сеанс running после перезапуска'

    # 8. Остановка и аварийное отключение.
    $state = & $ctl state -data-dir $profile | ConvertFrom-Json
    & $ctl stop -data-dir $profile -expected-rev $state.revision -operation-id 'int-stop' -timeout 20s | Out-Null
    $health = & $ctl status -data-dir $profile | ConvertFrom-Json
    Assert-That ($health.health.session.state -in @('stopped', 'stopping')) "сеанс остановлен (факт: $($health.health.session.state))"

    $panic = & $ctl panic -data-dir $profile -operation-id 'int-panic' -timeout 15s | ConvertFrom-Json
    Assert-That ($null -ne $panic) 'panic.disable_all отвечает'
    $panic2 = & $ctl panic -data-dir $profile -operation-id 'int-panic' -timeout 15s | ConvertFrom-Json
    Assert-That ($null -ne $panic2) 'повтор panic с тем же operation_id не падает'

    # 9. STALE_REVISION воспроизводится.
    $staleSeen = $false
    try {
        & $ctl select -data-dir $profile -node-id node-a -expected-rev 1 -catalog-rev 1 -operation-id 'int-stale' 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { $staleSeen = $true }
    }
    catch {
        $staleSeen = $true
    }

    Assert-That $staleSeen 'устаревшая ревизия отклоняется'
}
finally {
    if ($daemonProcess -and -not $daemonProcess.HasExited) {
        Stop-Process -Id $daemonProcess.Id -Force -ErrorAction SilentlyContinue
    }
    foreach ($job in $probeJobs) {
        Stop-Job $job -ErrorAction SilentlyContinue
        Remove-Job $job -Force -ErrorAction SilentlyContinue
    }
    Remove-Item $profile -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) {
    Write-Host "Итог: $($failures.Count) провалов" -ForegroundColor Red
    exit 1
}

Write-Host 'Интеграционный тест пройден.' -ForegroundColor Green
exit 0