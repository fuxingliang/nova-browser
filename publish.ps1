# Nova 浏览器 · 一键发布脚本
# 用法：
#   .\publish.ps1            便携版（self-contained 单文件，自带 .NET 运行时，目标机器无需预装 .NET）
#   .\publish.ps1 -Fw        框架依赖版（单文件，需目标机器装有 .NET 9 Desktop Runtime，体积小约 10MB）
#   .\publish.ps1 -Dir       目录版（self-contained 多文件）：供安装程序打包；运行时不再解压到系统临时目录
# 输出目录：g:\Nova\dist\
# 现在的 Nova 以安装包分发，正常运行的是安装目录里的副本，发布产物不会被占用：
# 只有当 Nova 恰好运行在本次要覆盖的输出目录里（例如直接跑 dist\Nova-Dir\Nova.exe），才会自动关闭它。

param(
    [switch]$Fw,   # 框架依赖版（单文件）
    [switch]$Dir   # 目录版（自包含、非单文件）
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root 'src\Nova.Browser'
$dist = Join-Path $root 'dist'

# 0) 目标目录
if ($Dir) {
    $out = Join-Path $dist 'Nova-Dir'
    $label = '目录版（self-contained，多文件；供安装程序打包）'
} elseif ($Fw) {
    $out = Join-Path $dist 'Nova-Fw'
    $label = '框架依赖版（需 .NET 9 Desktop Runtime）'
} else {
    $out = Join-Path $dist 'Nova'
    $label = '便携版（self-contained，无需预装 .NET）'
}

# 1) 仅当 Nova 正从即将覆盖的目录运行时才关闭（否则保持运行，不影响老师的安装版）
$prefix = $out.TrimEnd('\') + '\'
$running = @(Get-Process -Name 'Nova' -ErrorAction SilentlyContinue)
$locked = @($running | Where-Object {
    try { $_.Path -and $_.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) } catch { $false }
})
if ($locked.Count -gt 0) {
    Write-Host "Nova 正在从发布目录运行，先关闭以免文件被占用…" -ForegroundColor Yellow
    $locked | Stop-Process -Force
    Start-Sleep -Milliseconds 800
} elseif ($running.Count -gt 0) {
    Write-Host "Nova 正在运行（不在发布目录），保持不动。" -ForegroundColor DarkGray
}

# 2) 清理旧产物（避免残留文件）
if (Test-Path $out) { Remove-Item -Recurse -Force $out }

# 3) 发布
Write-Host "正在发布：$label" -ForegroundColor Cyan
Write-Host "输出目录：$out" -ForegroundColor Cyan

if ($Dir) {
    dotnet publish $proj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=false -o $out
} elseif ($Fw) {
    dotnet publish $proj -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true -o $out
} else {
    dotnet publish $proj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $out
}
if ($LASTEXITCODE -ne 0) { Write-Host '发布失败！' -ForegroundColor Red; exit $LASTEXITCODE }

# 4) 校验 exe 与图标
$exe = Join-Path $out 'Nova.exe'
if (-not (Test-Path $exe)) { Write-Host '未找到 Nova.exe，发布异常！' -ForegroundColor Red; exit 1 }

Add-Type -AssemblyName System.Drawing
$icon = [System.Drawing.Icon]::ExtractAssociatedIcon($exe)
if ($null -eq $icon) {
    Write-Host '警告：exe 未提取到图标！' -ForegroundColor Yellow
} else {
    $size = $icon.Width
    Write-Host "图标校验通过：$size x $size (n 形 Nova 图标已嵌入 exe)" -ForegroundColor Green
}

# 4) 讲题引擎（可选随包分发）：放在 Nova.exe 同一目录，Nova 会自动拉起
$engine = Join-Path $dist 'lesson-engine\NovaLessonEngine.exe'
if (Test-Path $engine) {
    Copy-Item $engine -Destination $out -Force
    Write-Host '已附带讲题引擎：NovaLessonEngine.exe' -ForegroundColor Green
} else {
    Write-Host '提示：未找到 dist\lesson-engine\NovaLessonEngine.exe，本包不含讲题课件生成能力' -ForegroundColor Yellow
    Write-Host '      需要时先运行：pwsh -File scripts\build-lesson-engine.ps1' -ForegroundColor DarkGray
}

# 5) 汇总
$mb = [math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host ''
Write-Host '========== 发布完成 ==========' -ForegroundColor Green
Write-Host "exe : $exe"
Write-Host "exe 大小: ${mb} MB"
if ($Dir) {
    $dirMb = [math]::Round(((Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
    Write-Host "目录总大小: ${dirMb} MB（供安装程序打包）"
    Write-Host '说明: 程序与数据（data 子目录）同盘，运行时不再解压到系统临时目录，几乎不占 C 盘'
} else {
    Write-Host '用法: 双击 Nova.exe 即可启动（首次启动会自动加载 WebView2 运行时）'
}
Write-Host '===============================' -ForegroundColor Green
