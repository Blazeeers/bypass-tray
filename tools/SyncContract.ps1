#Requires -Version 7
<#
.SYNOPSIS
Сверка контракта IPC v1 ядра (contracts/ipc/v1) с намерениями приложения (ContractCatalog.cs).
.DESCRIPTION
Читает registry.json и *.schema.json ядра, строит отчёт (SHA, api_version, методы с сервисом,
каналами, параметрами, маскированием, ошибками, возможностями), сравнивает с каталогом приложения.
Непокрытые методы и несовпавшие обязательные поля → раздел differences; код возврата 1 при расхождении.
.PARAMETER CoreDir
Каталог ядра. По умолчанию C:\Users\Egor Egorov\bypass-manager-deepseek.
#>
[CmdletBinding()]
param(
    [string]$CoreDir = 'C:\Users\Egor Egorov\bypass-manager-deepseek',
    [string]$OutJson,
    [string]$OutMd
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (-not $OutJson) { $OutJson = Join-Path $root 'docs\contract-report.json' }
if (-not $OutMd)   { $OutMd   = Join-Path $root 'docs\contract-report.md' }

$registryPath = Join-Path $CoreDir 'contracts\ipc\v1\registry.json'
$catalogPath  = Join-Path $root 'src\Application\Contract\ContractCatalog.cs'
if (-not (Test-Path $registryPath)) { throw "Реестр не найден: $registryPath" }
if (-not (Test-Path $catalogPath))  { throw "Каталог приложения не найден: $catalogPath" }

# --- SHA ядра ---
$sha = (& git -C $CoreDir rev-parse HEAD).Trim()

# --- Реестр ---
$registry = Get-Content $registryPath -Raw | ConvertFrom-Json

$methods = foreach ($p in $registry.methods.PSObject.Properties | Sort-Object Name) {
    $m = $p.Value
    $params = foreach ($pp in $m.params.PSObject.Properties | Sort-Object Name) {
        [pscustomobject]@{
            name     = $pp.Name
            type     = $pp.Value.type
            required = [bool]$pp.Value.required
        }
    }
    [pscustomobject]@{
        name       = $p.Name
        service    = $m.service
        family     = $m.family
        op_type    = $m.op_type
        capability = $m.capability
        channels   = @($m.channels)
        params     = @($params)
        masking    = @($m.masking)
        errors     = @($m.errors)
    }
}

# --- Схемы: обязательные поля верхнего уровня ---
$schemas = @{}
foreach ($f in Get-ChildItem (Join-Path $CoreDir 'contracts\ipc\v1\*.schema.json')) {
    $s = Get-Content $f.FullName -Raw | ConvertFrom-Json
    $schemas[$f.Name] = @($s.required)
}

# --- Каталог приложения: разбор строк M("имя", "param", ...) ---
$catalog = [regex]::Matches((Get-Content $catalogPath -Raw), 'M\("([^"]+)"((?:,\s*"[^"]+")*)\)') | ForEach-Object {
    $name = $_.Groups[1].Value
    $req = if ($_.Groups[2].Value) {
        [regex]::Matches($_.Groups[2].Value, '"([^"]+)"') | ForEach-Object { $_.Groups[1].Value }
    } else { @() }
    [pscustomobject]@{ name = $name; required = @($req) }
}

# --- Сверка ---
$differences = [System.Collections.Generic.List[object]]::new()
$registryByName = @{}
foreach ($m in $methods) { $registryByName[$m.name] = $m }
$catalogByName = @{}
foreach ($c in $catalog) { $catalogByName[$c.name] = $c }

foreach ($name in ($registryByName.Keys | Sort-Object)) {
    if (-not $catalogByName.ContainsKey($name)) {
        $differences.Add([pscustomobject]@{ method = $name; kind = 'uncovered'; detail = 'Метод есть в реестре, отсутствует в каталоге приложения' })
        continue
    }
    $regReq = @($registryByName[$name].params | Where-Object required | ForEach-Object name | Sort-Object)
    $catReq = @($catalogByName[$name].required | Sort-Object)
    $missing = @($regReq | Where-Object { $_ -notin $catReq })
    $extra   = @($catReq | Where-Object { $_ -notin $regReq })
    if ($missing.Count -or $extra.Count) {
        $differences.Add([pscustomobject]@{
            method = $name; kind = 'required_mismatch'
            detail = "не заявлены приложением: $($missing -join ', '); заявлены лишние: $($extra -join ', ')"
        })
    }
}
foreach ($name in ($catalogByName.Keys | Sort-Object)) {
    if (-not $registryByName.ContainsKey($name)) {
        $differences.Add([pscustomobject]@{ method = $name; kind = 'unknown'; detail = 'Метод заявлен приложением, отсутствует в реестре' })
    }
}

# --- Отчёт JSON ---
$report = [pscustomobject]@{
    generated  = (Get-Date).ToString('o')
    core_dir   = $CoreDir
    core_sha   = $sha
    api_version = $registry.api_version
    message_limits = $registry.message_limits
    schemas    = $schemas
    method_count = @($methods).Count
    methods    = $methods
    catalog_count = @($catalog).Count
    differences = @($differences)
    ok         = ($differences.Count -eq 0)
}
New-Item -ItemType Directory -Force -Path (Split-Path $OutJson) | Out-Null
$report | ConvertTo-Json -Depth 8 | Set-Content $OutJson -Encoding utf8

# --- Отчёт MD ---
$md = [System.Text.StringBuilder]::new()
[void]$md.AppendLine("# Отчёт сверки контракта IPC v1")
[void]$md.AppendLine()
[void]$md.AppendLine("- Ядро: ``$CoreDir``")
[void]$md.AppendLine("- SHA: ``$sha``")
[void]$md.AppendLine("- api_version: $($registry.api_version)")
[void]$md.AppendLine("- Методов в реестре: $($report.method_count); в каталоге приложения: $($report.catalog_count)")
[void]$md.AppendLine("- Расхождений: $($differences.Count)")
[void]$md.AppendLine()
[void]$md.AppendLine("| Метод | Сервис | Каналы | Capability | Обязательные параметры | Маскирование | Ошибки |")
[void]$md.AppendLine("|---|---|---|---|---|---|---|")
foreach ($m in $methods) {
    $req = @($m.params | Where-Object required | ForEach-Object name) -join ', '
    [void]$md.AppendLine("| ``$($m.name)`` | $($m.service) | $($m.channels -join ', ') | $($m.capability ?? '—') | $(if ($req) { $req } else { '—' }) | $(if ($m.masking.Count) { $m.masking -join ', ' } else { '—' }) | $($m.errors -join ', ') |")
}
if ($differences.Count) {
    [void]$md.AppendLine()
    [void]$md.AppendLine("## Расхождения")
    [void]$md.AppendLine()
    foreach ($d in $differences) { [void]$md.AppendLine("- ``$($d.method)`` [$($d.kind)]: $($d.detail)") }
}
Set-Content $OutMd -Value $md.ToString() -Encoding utf8

Write-Host "Методов: $($report.method_count); расхождений: $($differences.Count)"
foreach ($d in $differences) { Write-Host "  [$($d.kind)] $($d.method): $($d.detail)" }
if ($differences.Count) { exit 1 }
exit 0