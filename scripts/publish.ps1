#Requires -Version 7
# Публикация BypassTray (этап 9 ТЗ): self-contained win-x64 → artifacts\win-x64 + ZIP.
# Использование: pwsh -NoProfile -File scripts\publish.ps1 [-Configuration Release]
param(
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot\..

$outDir = Join-Path 'artifacts' 'win-x64'
$zipPath = Join-Path 'artifacts' 'BypassTray-win-x64.zip'

Write-Host "=== Публикация ($Configuration, win-x64, self-contained) ==="

dotnet publish src\App\App.csproj -c $Configuration -r win-x64 --self-contained true -o $outDir --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Error "publish не удался (код $LASTEXITCODE)"
    exit $LASTEXITCODE
}

# AssemblyName=BypassTray (src\App\App.csproj): проверяем BypassTray.exe в выходе.
$exe = Join-Path $outDir 'BypassTray.exe'
if (-not (Test-Path $exe)) {
    Write-Error "нет $exe — проверь AssemblyName в App.csproj"
    exit 1
}

# Контроль содержимого публикации:
#  - pdb допустимы (отладочные символы self-contained-сборки);
#  - запрещены: endpoint.json, клиентские настройки, логи, личные данные (имя пользователя),
#    рабочие конфиги, вспомогательный tools\probe (bypass-probe).
$forbidden = Get-ChildItem $outDir -Recurse -File | Where-Object {
    $_.Name -in @('endpoint.json', 'client-settings.json') -or
    $_.Extension -eq '.log' -or
    $_.Name -match 'Egor|bypass-probe'
}
if ($forbidden) {
    Write-Error "в публикации найдены запрещённые файлы:"
    $forbidden | ForEach-Object { Write-Host "  $($_.FullName)" }
    exit 1
}

# Текстовые файлы публикации (json/txt/md/config) — на подстроки имени пользователя и токенов.
$suspects = Get-ChildItem $outDir -Recurse -File |
    Where-Object { $_.Extension -in @('.json', '.txt', '.md', '.config', '.xml') } |
    Where-Object {
        $text = Get-Content $_.FullName -Raw -ErrorAction SilentlyContinue
        $text -and ($text -match 'Egor' -or $text -match 'token\s*[:=]\s*"\S{8,}')
    }
if ($suspects) {
    Write-Error "в текстовых файлах публикации найдены личные данные/токены:"
    $suspects | ForEach-Object { Write-Host "  $($_.FullName)" }
    exit 1
}

# ZIP: содержимое папки (без вложенной папки win-x64).
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $outDir '*') -DestinationPath $zipPath -CompressionLevel Optimal

# Размеры файлов.
$exeInfo = Get-Item $exe
$zipInfo = Get-Item $zipPath
$totalSize = (Get-ChildItem $outDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
Write-Host ("BypassTray.exe: {0:N1} МиБ" -f ($exeInfo.Length / 1MB))
Write-Host ("Всего в {0}: {1:N1} МиБ, файлов: {2}" -f $outDir, ($totalSize / 1MB), (Get-ChildItem $outDir -Recurse -File).Count)
Write-Host ("ZIP {0}: {1:N1} МиБ" -f $zipPath, ($zipInfo.Length / 1MB))

Write-Host 'Публикация готова. Контроль содержимого пройден (pdb допустимы; endpoint.json/логи/личные данные отсутствуют).'
exit 0