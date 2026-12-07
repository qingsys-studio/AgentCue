<#
.SYNOPSIS
    生成 AgentCue 应用图标（多尺寸 .ico）。

.DESCRIPTION
    图标语言延续产品的深色 + 青色视觉：深色渐变圆底、细青色光环、
    居中一条发光胶囊（对应灵动岛的 pill 形态），左端带一个高亮圆点（对应待办徽标）。
    每个尺寸独立绘制而非缩放，保证 16px 下仍可辨识。

    用法：pwsh -File tools\generate-icon.ps1
    产物：src\AgentCue.App\Assets\AgentCue.ico
#>
[CmdletBinding()]
param(
    [string]$OutFile
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

# $PSScriptRoot 在 param 默认值里不可用，改在脚本体内解析默认输出路径。
if ([string]::IsNullOrWhiteSpace($OutFile)) {
    $scriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
    $OutFile = Join-Path $scriptDir '..\src\AgentCue.App\Assets\AgentCue.ico'
}

# ---- 配色 ----------------------------------------------------------------
$bgTop = [System.Drawing.Color]::FromArgb(255, 34, 46, 66)      # 深蓝灰
$bgBottom = [System.Drawing.Color]::FromArgb(255, 9, 13, 20)   # 近黑
$ringColor = [System.Drawing.Color]::FromArgb(110, 61, 220, 255)
$pillFrom = [System.Drawing.Color]::FromArgb(255, 61, 220, 255) # #3DDCFF
$pillTo = [System.Drawing.Color]::FromArgb(255, 168, 240, 255)  # #A8F0FF

function New-RoundedPill {
    param([System.Drawing.RectangleF]$Rect)
    $r = [float]($Rect.Height / 2)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    # 左半圆 + 右半圆（两端为半圆即标准胶囊）
    $path.AddArc($Rect.X, $Rect.Y, $d, $d, 90, 180)
    $path.AddArc($Rect.Right - $d, $Rect.Y, $d, $d, 270, 180)
    $path.CloseFigure()
    return $path
}

function New-IconBitmap {
    param([int]$Size)

    $bmp = New-Object System.Drawing.Bitmap $Size, $Size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # 1) 深色圆底
    $pad = [double]$Size * 0.03
    $diameter = [double]$Size - (2 * $pad)
    $bgRect = New-Object System.Drawing.RectangleF $pad, $pad, $diameter, $diameter
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $bgRect, $bgTop, $bgBottom, [System.Drawing.Drawing2D.LinearGradientMode]::Vertical)
    $g.FillEllipse($bgBrush, $bgRect)
    $bgBrush.Dispose()

    # 2) 细青色光环（小尺寸省略，否则会糊成一团）
    if ($Size -ge 24) {
        $ringWidth = [float][Math]::Max(0.9, $Size * 0.022)
        $inset = $ringWidth / 2
        $ringRect = New-Object System.Drawing.RectangleF `
            ($pad + $inset), ($pad + $inset), ($diameter - $ringWidth), ($diameter - $ringWidth)
        $ringPen = New-Object System.Drawing.Pen $ringColor, $ringWidth
        $g.DrawEllipse($ringPen, $ringRect)
        $ringPen.Dispose()
    }

    # 3) 胶囊主体（灵动岛形态）
    $pillW = [double]$Size * 0.60
    $pillH = [double]$Size * 0.19
    $pillX = ([double]$Size - $pillW) / 2
    $pillY = ([double]$Size - $pillH) / 2
    $pillRect = New-Object System.Drawing.RectangleF $pillX, $pillY, $pillW, $pillH

    # 3a) 外发光：同形状多层半透明叠加，避免依赖模糊滤镜
    if ($Size -ge 32) {
        for ($i = 3; $i -ge 1; $i--) {
            $grow = [double]$Size * 0.012 * $i
            $glowRect = New-Object System.Drawing.RectangleF `
                ($pillRect.X - $grow), ($pillRect.Y - $grow), ($pillRect.Width + 2 * $grow), ($pillRect.Height + 2 * $grow)
            $glowPath = New-RoundedPill -Rect $glowRect
            $alpha = [int](26 / $i)
            $glowBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb($alpha, 61, 220, 255))
            $g.FillPath($glowBrush, $glowPath)
            $glowBrush.Dispose()
            $glowPath.Dispose()
        }
    }

    # 3b) 胶囊本体：左亮右更亮的横向渐变
    $pillPath = New-RoundedPill -Rect $pillRect
    $pillBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $pillRect, $pillFrom, $pillTo, [System.Drawing.Drawing2D.LinearGradientMode]::Horizontal)
    $g.FillPath($pillBrush, $pillPath)
    $pillBrush.Dispose()
    $pillPath.Dispose()

    # 4) 左端高亮圆点（待办徽标），小尺寸省略以免糊掉
    if ($Size -ge 32) {
        $dotD = [double]$pillH * 1.55
        $dotX = $pillRect.X + ($pillH - $dotD) / 2 + ($pillH * 0.15)
        $dotY = ([double]$Size - $dotD) / 2
        $dotRect = New-Object System.Drawing.RectangleF $dotX, $dotY, $dotD, $dotD
        $dotBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 250, 253, 255))
        $g.FillEllipse($dotBrush, $dotRect)
        $dotBrush.Dispose()
    }

    $g.Dispose()
    return $bmp
}

# ---- 生成各尺寸并编码 ----------------------------------------------------
# 256 用 PNG（Vista+ 标准，体积小）；其余用 32 位 DIB。
# 为什么不全用 PNG：.NET 的 Icon.ToBitmap() 解析 PNG 帧会抛
# "请求的范围扩展超过了数组的结尾"，第三方工具也常不兼容。
# 为什么 256 不也用 DIB：256x256 的 DIB 未压缩约 256KB，PNG 仅约 12KB。
$sizes = @(256, 128, 64, 48, 40, 32, 24, 20, 16)
$entries = New-Object System.Collections.Generic.List[object]

function Get-BmpDibBytes {
    param([System.Drawing.Bitmap]$Bitmap)

    $w = $Bitmap.Width
    $h = $Bitmap.Height
    $xorSize = $w * $h * 4
    $andStride = [int][Math]::Ceiling($w / 32.0) * 4
    $andSize = $andStride * $h

    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter $ms

    # BITMAPINFOHEADER（高度为 2 倍：XOR + AND 掩码）
    $bw.Write([UInt32]40)
    $bw.Write([Int32]$w)
    $bw.Write([Int32]($h * 2))
    $bw.Write([UInt16]1)      # planes
    $bw.Write([UInt16]32)     # bpp
    $bw.Write([UInt32]0)      # compression = BI_RGB
    $bw.Write([UInt32]($xorSize + $andSize))
    $bw.Write([Int32]0); $bw.Write([Int32]0)   # ppm
    $bw.Write([UInt32]0); $bw.Write([UInt32]0) # clrUsed / clrImportant

    # XOR 位图：自下而上，每像素 BGRA
    for ($y = $h - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $w; $x++) {
            $c = $Bitmap.GetPixel($x, $y)
            $bw.Write([Byte]$c.B); $bw.Write([Byte]$c.G); $bw.Write([Byte]$c.R); $bw.Write([Byte]$c.A)
        }
    }

    # AND 掩码：全 0 = 不透明（透明度由 alpha 通道负责）
    $zeroRow = New-Object byte[] $andStride
    for ($y = 0; $y -lt $h; $y++) {
        $bw.Write($zeroRow)
    }

    $bw.Flush()
    $bytes = $ms.ToArray()
    $bw.Dispose(); $ms.Dispose()
    return $bytes
}

foreach ($size in $sizes) {
    $bmp = New-IconBitmap -Size $size
    if ($size -ge 256) {
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $data = $ms.ToArray()
        $ms.Dispose()
    }
    else {
        $data = Get-BmpDibBytes -Bitmap $bmp
    }
    $bmp.Dispose()
    $entries.Add([pscustomobject]@{ Size = $size; Bytes = $data })
}

# ---- 组装 ICO（Vista+ 支持 PNG 压缩条目）--------------------------------
$ms = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $ms

$writer.Write([UInt16]0)                 # reserved
$writer.Write([UInt16]1)                 # type: icon
$writer.Write([UInt16]$entries.Count)    # 条目数

$offset = 6 + (16 * $entries.Count)
foreach ($entry in $entries) {
    # 256 在 ICONDIRENTRY 里用 0 表示
    $dim = [Byte]($(if ($entry.Size -ge 256) { 0 } else { $entry.Size }))
    $writer.Write($dim)                     # width
    $writer.Write($dim)                     # height
    $writer.Write([Byte]0)                  # palette count
    $writer.Write([Byte]0)                  # reserved
    $writer.Write([UInt16]1)                # color planes
    $writer.Write([UInt16]32)               # bits per pixel
    $writer.Write([UInt32]$entry.Bytes.Length)
    $writer.Write([UInt32]$offset)
    $offset += $entry.Bytes.Length
}

foreach ($entry in $entries) {
    # 必须显式转成 byte[]：BinaryWriter.Write(object[]) 会逐元素写，
    # 而 List<T>.ToArray() 得到的可能是 object[]，长度对不上。
    [byte[]]$raw = $entry.Bytes
    $writer.Write($raw)
}

$writer.Flush()
$bytes = $ms.ToArray()
$writer.Dispose()
$ms.Dispose()

$resolved = [System.IO.Path]::GetFullPath($OutFile)
$dir = [System.IO.Path]::GetDirectoryName($resolved)
if (-not (Test-Path $dir)) {
    New-Item -ItemType Directory -Force $dir | Out-Null
}
[System.IO.File]::WriteAllBytes($resolved, $bytes)

Write-Host ("已生成: {0}" -f $resolved)
Write-Host ("尺寸: {0}" -f ($sizes -join ', '))
Write-Host ("大小: {0} 字节" -f $bytes.Length)
