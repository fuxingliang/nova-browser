# Nova 浏览器 · 打包讲题引擎（单文件 exe）
#
# 产物：dist\lesson-engine\NovaLessonEngine.exe
# 运行：NovaLessonEngine.exe --port 8765   （默认 127.0.0.1:8765，与 Nova 设置里的“讲题引擎地址”一致）
# 数据：%LOCALAPPDATA%\NovaLessonEngine\{lessons,out}   可用 NOVA_ENGINE_DATA 覆盖
#
# 依赖：Python 3.12 + pip install pyinstaller edge-tts sympy
# 用法：pwsh -File scripts/build-lesson-engine.ps1
#       pwsh -File scripts/build-lesson-engine.ps1 -Python C:\Python312\python.exe

param(
    [string]$Python = 'python',
    [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$spec = Join-Path $root 'research\video-lesson\engine.spec'
if (-not (Test-Path $spec)) { throw "缺少 spec：$spec" }
if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $root 'dist\lesson-engine' }

Write-Host "检查 Python 依赖…" -ForegroundColor Cyan
& $Python -c "import PyInstaller, edge_tts, sympy; print('pyinstaller', PyInstaller.__version__, '| edge-tts ok | sympy', sympy.__version__)"
if ($LASTEXITCODE -ne 0) {
    throw "Python 依赖缺失：pip install pyinstaller edge-tts sympy"
}

Write-Host "打包讲题引擎 → $OutDir" -ForegroundColor Cyan
& $Python -m PyInstaller --noconfirm --clean `
    --distpath $OutDir `
    --workpath (Join-Path $root 'build\lesson-engine') `
    $spec
if ($LASTEXITCODE -ne 0) { throw "PyInstaller 失败（退出码 $LASTEXITCODE）" }

$exe = Join-Path $OutDir 'NovaLessonEngine.exe'
if (-not (Test-Path $exe)) { throw "未生成 $exe" }
$size = (Get-Item $exe).Length / 1MB
Write-Host ("完成：{0}（{1:N1} MB）" -f $exe, $size) -ForegroundColor Green
Write-Host "自检：启动后访问 http://127.0.0.1:8765/health" -ForegroundColor DarkGray
