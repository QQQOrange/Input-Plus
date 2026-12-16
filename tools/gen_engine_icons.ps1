# Generates original monogram icons (64x64 PNG) for src/InputPlus/Assets/engine-icons.
# Replaces the previous third-party site logo set with self-drawn letter marks:
# deterministic background colour from the file name + 1-2 letter monogram, no external assets.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools/gen_engine_icons.ps1 [-Dir <path>] [-WhatIfOnly]
param(
    [string]$Dir = "",
    [switch]$WhatIfOnly
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

if (-not $Dir) {
    $Dir = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\InputPlus\Assets\engine-icons'
}
if (-not (Test-Path -LiteralPath $Dir)) { throw "icon directory not found: $Dir" }

$palette = @(
    '#3B82F6', '#10B981', '#F59E0B', '#EF4444', '#8B5CF6', '#EC4899',
    '#06B6D4', '#F97316', '#64748B', '#14B8A6', '#6366F1', '#84CC16'
)

function Get-Monogram([string]$stem) {
    $tokens = @($stem -split '[^A-Za-z0-9]+' | Where-Object { $_ -ne '' })
    if ($tokens.Count -eq 0) { return '#' }
    if ($tokens[0] -match '^\d+$') {
        $d = $tokens[0]
        if ($d.Length -ge 3) { return $d.Substring(0, 3) }
        if ($d.Length -eq 2) { return $d }
        if ($tokens.Count -ge 2) { return ($d + $tokens[1].Substring(0, 1)).ToUpperInvariant() }
        return $d
    }
    if ($tokens.Count -ge 2) {
        return (($tokens[0].Substring(0, 1) + $tokens[1].Substring(0, 1)).ToUpperInvariant())
    }
    $t = $tokens[0]
    if ($t.Length -ge 2) { return $t.Substring(0, 2).ToUpperInvariant() }
    return $t.ToUpperInvariant()
}

function Get-StableIndex([string]$text, [int]$mod) {
    $h = [int64]7
    foreach ($ch in $text.ToCharArray()) {
        $h = (($h * 131) + [int]$ch) % 1000003
    }
    return [int]($h % [int64]$mod)
}

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

$files = @(Get-ChildItem -LiteralPath $Dir -Filter *.png -File | Sort-Object Name)
Write-Host ("generating {0} monogram icons in {1}" -f $files.Count, $Dir)
$made = 0
foreach ($f in $files) {
    $mono = Get-Monogram $f.BaseName
    $color = $palette[(Get-StableIndex $f.Name $palette.Count)]
    if ($WhatIfOnly) {
        Write-Host ("{0} -> {1} {2}" -f $f.Name, $mono, $color)
        $made++
        continue
    }
    $bmp = New-Object System.Drawing.Bitmap 64, 64, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $g.Clear([System.Drawing.Color]::Transparent)

    $path = New-RoundedRectPath 2 2 60 60 14
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml($color))
    $g.FillPath($brush, $path)
    $path.Dispose()
    $brush.Dispose()

    $size = if ($mono.Length -ge 3) { 21 } elseif ($mono.Length -eq 2) { 25 } else { 30 }
    $font = New-Object System.Drawing.Font 'Segoe UI', ([float]$size), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $fmt = New-Object System.Drawing.StringFormat
    $fmt.Alignment = [System.Drawing.StringAlignment]::Center
    $fmt.LineAlignment = [System.Drawing.StringAlignment]::Center
    $fmt.FormatFlags = [System.Drawing.StringFormatFlags]::NoWrap
    $rect = New-Object System.Drawing.RectangleF 0, 0, 64, 64
    $tb = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $g.DrawString($mono, $font, $tb, $rect, $fmt)
    $tb.Dispose(); $fmt.Dispose(); $font.Dispose(); $g.Dispose()

    $tmp = $f.FullName + '.tmp'
    $bmp.Save($tmp, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Move-Item -LiteralPath $tmp -Destination $f.FullName -Force
    $made++
}
Write-Host ("done: {0}" -f $made)
