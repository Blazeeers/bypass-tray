#Requires -Version 7
<#
.SYNOPSIS
    Генерация иконки приложения (простой щит) в формате ICO с PNG-данными.
.DESCRIPTION
    Рисует щит 256x256 через System.Drawing и упаковывает PNG в ICO-контейнер
    (Vista+ поддерживает PNG-записи). Файл: src/Obhody.Desktop/Assets/obhody.ico.
#>
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path $PSScriptRoot -Parent
$assetsDir = Join-Path $repoRoot 'src/Obhody.Desktop/Assets'
New-Item -ItemType Directory -Path $assetsDir -Force | Out-Null
$icoPath = Join-Path $assetsDir 'obhody.ico'

Add-Type -AssemblyName System.Drawing

$size = 256
$bitmap = [System.Drawing.Bitmap]::new($size, $size)
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.Clear([System.Drawing.Color]::Transparent)

# Щит: скруглённый контур, тёмный фон, мятная дуга.
$shieldPath = [System.Drawing.Drawing2D.GraphicsPath]::new()
$w = $size
$points = @(
    [System.Drawing.Point]::new([int]($w * 0.5), [int]($w * 0.06)),
    [System.Drawing.Point]::new([int]($w * 0.92), [int]($w * 0.2)),
    [System.Drawing.Point]::new([int]($w * 0.92), [int]($w * 0.52)),
    [System.Drawing.Point]::new([int]($w * 0.5), [int]($w * 0.94)),
    [System.Drawing.Point]::new([int]($w * 0.08), [int]($w * 0.52)),
    [System.Drawing.Point]::new([int]($w * 0.08), [int]($w * 0.2))
)
$shieldPath.AddPolygon([System.Drawing.Point[]]$points)
$shieldPath.CloseFigure()
$graphics.FillPath([System.Drawing.Brushes]::White, $shieldPath)

$inner = [System.Drawing.Drawing2D.GraphicsPath]::new()
$innerPoints = @(
    [System.Drawing.Point]::new([int]($w * 0.5), [int]($w * 0.12)),
    [System.Drawing.Point]::new([int]($w * 0.87), [int]($w * 0.24)),
    [System.Drawing.Point]::new([int]($w * 0.87), [int]($w * 0.5)),
    [System.Drawing.Point]::new([int]($w * 0.5), [int]($w * 0.88)),
    [System.Drawing.Point]::new([int]($w * 0.13), [int]($w * 0.5)),
    [System.Drawing.Point]::new([int]($w * 0.13), [int]($w * 0.24))
)
$inner.AddPolygon([System.Drawing.Point[]]$innerPoints)
$inner.CloseFigure()
$graphics.FillPath([System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 16, 20, 25)), $inner)

$pen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(255, 104, 223, 192), $w * 0.06)
$pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
$pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
$graphics.DrawArc($pen, $w * 0.28, $w * 0.3, $w * 0.44, $w * 0.44, 200, 140)
$pen.Dispose()

$graphics.Dispose()

$pngStream = [System.IO.MemoryStream]::new()
$bitmap.Save($pngStream, [System.Drawing.Imaging.ImageFormat]::Png)
$bitmap.Dispose()
$pngBytes = $pngStream.ToArray()
$pngStream.Dispose()

# ICO-контейнер: ICONDIR + ICONDIRENTRY + PNG.
$ms = [System.IO.MemoryStream]::new()
$writer = [System.IO.BinaryWriter]::new($ms)
$writer.Write([UInt16]0)          # reserved
$writer.Write([UInt16]1)          # type: icon
$writer.Write([UInt16]1)          # count
$writer.Write([Byte]0)            # width 256 (0 = 256)
$writer.Write([Byte]0)            # height
$writer.Write([Byte]0)            # colors
$writer.Write([Byte]0)            # reserved
$writer.Write([UInt16]1)          # planes
$writer.Write([UInt16]32)         # bit count
$writer.Write([UInt32]$pngBytes.Length)
$writer.Write([UInt32]22)         # offset
$writer.Write($pngBytes)
$writer.Dispose()

[System.IO.File]::WriteAllBytes($icoPath, $ms.ToArray())
$ms.Dispose()
Write-Host "Иконка записана: $icoPath ($((Get-Item $icoPath).Length) байт)"