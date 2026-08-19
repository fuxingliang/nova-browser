# ============================================================
# Nova (女娲) 图标生成脚本
# 用法: powershell -NoProfile -Sta -ExecutionPolicy Bypass -File tools/make-icon.ps1
# 产物:
#   src/Nova.Browser/Assets/Nova.png  (256px, 窗口/任务栏图标)
#   src/Nova.Browser/Assets/Nova.ico  (16~256 多尺寸, exe 图标)
# 改 logo 设计只改下面的 $Xaml，重新跑一遍即可。
# ============================================================

$ErrorActionPreference = 'Stop'

$Xaml = @'
<Canvas xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        Width="128" Height="128">
    <!-- 圆角底板：深夜蓝灰渐变 -->
    <Rectangle Width="128" Height="128" RadiusX="26" RadiusY="26">
        <Rectangle.Fill>
            <LinearGradientBrush StartPoint="0,0" EndPoint="1,1">
                <GradientStop Color="#FF0C1117" Offset="0"/>
                <GradientStop Color="#FF172330" Offset="1"/>
            </LinearGradientBrush>
        </Rectangle.Fill>
    </Rectangle>
    <!-- 细描边 -->
    <Rectangle Width="127" Height="127" RadiusX="25" RadiusY="25"
               Stroke="#FF2A3644" StrokeThickness="1" Canvas.Left="0.5" Canvas.Top="0.5"/>

    <!-- 霓虹 N 的光晕 -->
    <Path Data="M 34 92 L 34 36 L 94 92 L 94 36"
          Stroke="#FF2E6F8F" StrokeThickness="16"
          StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"
          Opacity="0.5">
        <Path.Effect><BlurEffect Radius="8"/></Path.Effect>
    </Path>
    <!-- 霓虹 N 主体：青 → 紫 渐变 -->
    <Path Data="M 34 92 L 34 36 L 94 92 L 94 36"
          StrokeThickness="13"
          StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round">
        <Path.Stroke>
            <LinearGradientBrush StartPoint="0,0" EndPoint="1,1">
                <GradientStop Color="#FF55D8FF" Offset="0"/>
                <GradientStop Color="#FF9A6BFF" Offset="1"/>
            </LinearGradientBrush>
        </Path.Stroke>
    </Path>

    <!-- 右上角星芒（女娲补天/新星爆发） -->
    <Path Data="M 108 12 L 110.5 25.5 L 124 28 L 110.5 30.5 L 108 44 L 105.5 30.5 L 92 28 L 105.5 25.5 Z"
          Fill="#FF7FD4FF" Opacity="0.7">
        <Path.Effect><BlurEffect Radius="3"/></Path.Effect>
    </Path>
    <Path Data="M 108 12 L 110.5 25.5 L 124 28 L 110.5 30.5 L 108 44 L 105.5 30.5 L 92 28 L 105.5 25.5 Z"
          Fill="#FFEAF6FF"/>
</Canvas>
'@

$outDir = Join-Path $PSScriptRoot '..\src\Nova.Browser\Assets'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

function New-Canvas([string]$xaml) {
    $reader = [System.Xml.XmlReader]::Create([System.IO.StringReader]::new($xaml))
    $canvas = [System.Windows.Markup.XamlReader]::Load($reader)
    $canvas.Measure([System.Windows.Size]::new(128, 128))
    $canvas.Arrange([System.Windows.Rect]::new(0, 0, 128, 128))
    $canvas.UpdateLayout()
    return $canvas
}

function Render-PngBytes([System.Windows.UIElement]$canvas, [int]$size) {
    # 128 逻辑单位按 dpi = size*96/128 渲染出精确的 size 像素
    $dpi = $size * 96 / 128
    $rtb = [System.Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, $dpi, $dpi, [System.Windows.Media.PixelFormats]::Pbgra32)
    $rtb.Render($canvas)
    $enc = [System.Windows.Media.Imaging.PngBitmapEncoder]::new()
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($rtb))
    $ms = [System.IO.MemoryStream]::new()
    $enc.Save($ms)
    # 关键：NoEnumerate 防止 byte[] 被 PowerShell 拆成单个字节
    Write-Output -NoEnumerate ($ms.ToArray())
}

$canvas = New-Canvas $Xaml

# ---------- 窗口图标 PNG (256) ----------
$pngPath = Join-Path $outDir 'Nova.png'
[System.IO.File]::WriteAllBytes($pngPath, (Render-PngBytes $canvas 256))
Write-Host "OK  $pngPath ($([math]::Round((Get-Item $pngPath).Length/1KB,1)) KB)"

# ---------- exe 图标 ICO (16~256 多尺寸, PNG 压缩格式) ----------
$icoPath = Join-Path $outDir 'Nova.ico'
$sizes = @(16, 24, 32, 48, 64, 128, 256)
# 必须用 List[byte[]]：PowerShell 的 `+=` 会把 byte[] 展开成单个字节追加，
# 导致 $pngs[$i] 取到的是 PNG 字节流里的第 i 个字节而不是第 i 张图（ico 损坏、exe 无图标）。
$pngs = [System.Collections.Generic.List[byte[]]]::new()
foreach ($s in $sizes) { $pngs.Add((Render-PngBytes $canvas $s)) }

$ms = [System.IO.MemoryStream]::new()
$bw = [System.IO.BinaryWriter]::new($ms)
$bw.Write([UInt16]0)                       # reserved
$bw.Write([UInt16]1)                       # type: icon
$bw.Write([UInt16]$sizes.Count)            # image count
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $png = $pngs[$i]
    $bw.Write([Byte]$(if ($s -ge 256) { 0 } else { $s }))  # width (0 = 256)
    $bw.Write([Byte]$(if ($s -ge 256) { 0 } else { $s }))  # height
    $bw.Write([Byte]0)                     # palette
    $bw.Write([Byte]0)                     # reserved
    $bw.Write([UInt16]1)                   # color planes
    $bw.Write([UInt16]32)                  # bits per pixel
    $bw.Write([UInt32]$png.Length)         # image size
    $bw.Write([UInt32]$offset)             # image offset
    $offset += $png.Length
}
foreach ($png in $pngs) { $bw.Write([byte[]]$png) }
$bw.Flush()
[System.IO.File]::WriteAllBytes($icoPath, $ms.ToArray())
Write-Host "OK  $icoPath ($([math]::Round((Get-Item $icoPath).Length/1KB,1)) KB, $($sizes.Count) sizes)"
