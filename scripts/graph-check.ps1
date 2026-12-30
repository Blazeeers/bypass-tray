# Независимая проверка эталонов графа (P5): скрипт читает CSV-наборы из
# crates\graph\tests\data, сам считает Мбит/с по формуле
# байт × 8 / секунды / 1 000 000 и сверяет с ручными эталонами
# (допуск 0,05 — половина последнего отображаемого разряда). Код графа не
# импортируется. Совместим с PowerShell 5.1.
#
# Запуск из корня репозитория:
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\graph-check.ps1
param(
    [string]$DataDir = (Join-Path (Split-Path $PSScriptRoot -Parent) 'crates\graph\tests\data')
)

$ErrorActionPreference = 'Stop'
$TOL = 0.05
$inv = [System.Globalization.CultureInfo]::InvariantCulture

function Read-CsvLines([string]$Path) {
    $lines = New-Object System.Collections.Generic.List[string]
    foreach ($line in (Get-Content -Path $Path -Encoding UTF8)) {
        $trimmed = $line.Trim()
        if ($trimmed.Length -gt 0) { $lines.Add($trimmed) }
    }
    return $lines
}

if (-not (Test-Path $DataDir)) {
    Write-Host ("GRAPH CHECK FAIL — нет каталога данных: {0}" -f $DataDir)
    exit 1
}

$failures = 0
$checked = 0
foreach ($nn in '01', '02', '03', '04', '05', '06', '07', '08', '09', '10', '11', '12') {
    $expectedPath = Join-Path $DataDir ('g{0}_expected.csv' -f $nn)
    if (-not (Test-Path $expectedPath)) { continue }
    $tag = 'g' + $nn
    $inputPath = Join-Path $DataDir ('g{0}_input.csv' -f $nn)
    if (-not (Test-Path $inputPath)) {
        Write-Host ('GRAPH CHECK {0} FAIL — нет файла входа' -f $tag)
        $failures++
        continue
    }
    $checked++
    $ok = $true
    $detail = ''

    # Вход: generation,seq,ts_ms,id,target,service,path,rx_bytes,tx_bytes,rx_mbps_in,tx_mbps_in,desired_path
    $inputLines = Read-CsvLines $inputPath
    $byId = @{}
    for ($i = 1; $i -lt $inputLines.Count; $i++) {
        $f = $inputLines[$i].Split(',')
        $id = $f[3].Trim()
        $tsMs = [double]::Parse($f[2].Trim(), $inv)
        $rxBytes = [double]::Parse($f[7].Trim(), $inv)
        $txBytes = [double]::Parse($f[8].Trim(), $inv)
        $rxMbps = $null
        $txMbps = $null
        if ($tsMs -gt 0) {
            $rxMbps = $rxBytes * 8.0 / ($tsMs / 1000.0) / 1000000.0
            $txMbps = $txBytes * 8.0 / ($tsMs / 1000.0) / 1000000.0
        }
        $byId[$id] = @{ rx = $rxMbps; tx = $txMbps }
    }

    # Эталон: id,group,path,rx_mbps,tx_mbps,state,note
    $expectedLines = Read-CsvLines $expectedPath
    for ($i = 1; $i -lt $expectedLines.Count; $i++) {
        $f = $expectedLines[$i].Split(',')
        $id = $f[0].Trim()
        if ($id.Length -eq 0) { continue }
        if (-not $byId.ContainsKey($id)) {
            $ok = $false
            $detail += ('{0}: нет во входе; ' -f $id)
            continue
        }
        $got = $byId[$id]
        foreach ($pair in @(@(3, 'rx'), @(4, 'tx'))) {
            $wantText = $f[$pair[0]].Trim()
            if ($wantText.Length -eq 0) { continue }
            $want = [double]::Parse($wantText, $inv)
            $actual = $got[$pair[1]]
            if ($null -eq $actual -or [Math]::Abs($actual - $want) -gt $TOL) {
                $ok = $false
                $detail += ('{0} {1}: ожидалось {2}, посчитано {3}; ' -f $id, $pair[1], $want, $actual)
            }
        }
    }

    if ($ok) {
        Write-Host ('GRAPH CHECK {0} OK' -f $tag)
    }
    else {
        Write-Host ('GRAPH CHECK {0} FAIL — {1}' -f $tag, $detail)
        $failures++
    }
}

if ($failures -gt 0) {
    Write-Host ('ИТОГ: FAIL ({0} из {1} наборов)' -f $failures, $checked)
    exit 1
}
Write-Host ('ИТОГ: OK ({0} наборов проверено)' -f $checked)
exit 0