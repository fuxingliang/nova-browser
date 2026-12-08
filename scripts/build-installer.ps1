# Nova 浏览器 · 一键构建安装包（版本号单一来源 = csproj 的 <Version>）
#
# 用法：
#   .\scripts\build-installer.ps1                # 取版本 → 发布目录版 → 编译安装包 → 生成 update.json
#   .\scripts\build-installer.ps1 -SkipPublish   # 跳过发布（dist\Nova-Dir 已就绪时）
#   .\scripts\build-installer.ps1 -Notes "本版修复…"  # 写入更新说明（进 update.json）
#
# 产物：
#   dist\NovaSetup-<版本>.exe      安装包（Inno Setup）
#   dist\update.json               发布清单（版本/文件名/sha256/size/说明），供 publish-update.ps1 上传
#
# 需要：Inno Setup 6（ISCC.exe）。未安装时脚本会给出提示。

param(
    [switch]$SkipPublish,
    [string]$Notes = "",
    # 允许包里不带讲题引擎（默认要求存在，避免发出去才发现“生成讲题课件”不可用）
    [switch]$AllowMissingEngine
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)   # scripts\.. => 仓库根
$csproj = Join-Path $root 'src\Nova.Browser\Nova.Browser.csproj'
$iss = Join-Path $root 'installer\NovaSetup.iss'
$dist = Join-Path $root 'dist'

# 1) 版本号（单一来源）
$m = Select-String -Path $csproj -Pattern '<Version>([^<]+)</Version>' | Select-Object -First 1
if (-not $m) { throw "未在 csproj 找到 <Version>：$csproj" }
$ver = $m.Matches[0].Groups[1].Value.Trim()
Write-Host "版本号：$ver" -ForegroundColor Cyan

# 1.5) 发布前检查：讲题引擎必须在 dist\lesson-engine，publish 才会带进安装包
$engine = Join-Path $dist 'lesson-engine\NovaLessonEngine.exe'
if (-not (Test-Path $engine)) {
    if ($AllowMissingEngine) {
        Write-Host '警告：未找到讲题引擎，本次安装包不含“生成讲题课件”能力' -ForegroundColor Yellow
    } else {
        throw "缺少讲题引擎：$engine`n请先运行：pwsh -File scripts\build-lesson-engine.ps1（或用 -AllowMissingEngine 明确跳过）"
    }
} else {
    $engineMb = [math]::Round((Get-Item $engine).Length / 1MB, 1)
    Write-Host "讲题引擎：NovaLessonEngine.exe（${engineMb} MB）" -ForegroundColor DarkGray
}

# 2) 发布目录版（安装包的数据源）
if (-not $SkipPublish) {
    Write-Host "发布目录版（self-contained 多文件）…" -ForegroundColor Cyan
    & (Join-Path $root 'publish.ps1') -Dir
} else {
    Write-Host "跳过发布（使用现有 dist\Nova-Dir）" -ForegroundColor Yellow
}

# 2.5) 确保引擎在发布目录里（-SkipPublish 复用的旧目录可能还没有）
$dirOut = Join-Path $dist 'Nova-Dir'
if ((Test-Path $engine) -and (Test-Path $dirOut)) {
    $engineTarget = Join-Path $dirOut 'NovaLessonEngine.exe'
    $needCopy = -not (Test-Path $engineTarget)
    if (-not $needCopy) {
        $needCopy = (Get-FileHash $engine).Hash -ne (Get-FileHash $engineTarget).Hash
    }
    if ($needCopy) {
        Copy-Item $engine $engineTarget -Force
        Write-Host '已把讲题引擎放入发布目录' -ForegroundColor DarkGray
    }
}

# 3) 定位 ISCC（优先仓库内置便携版 .tools\InnoSetup6）
$iscc = @(
    (Join-Path $root '.tools\InnoSetup6\ISCC.exe'),
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe'
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $hit = Get-ChildItem (Join-Path $root '.tools') -Recurse -Filter 'ISCC.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($hit) { $iscc = $hit.FullName }
}
if (-not $iscc) {
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) {
    throw "未找到 Inno Setup 6 的 ISCC.exe。安装 Inno Setup 6，或放到 <仓库>\.tools\InnoSetup6\ISCC.exe，或加入 PATH。"
}
Write-Host "ISCC：$iscc" -ForegroundColor DarkGray

# 4) 编译安装包（版本号注入）
Write-Host "编译安装包…" -ForegroundColor Cyan
& $iscc "/DAppVersion=$ver" $iss
if ($LASTEXITCODE -ne 0) { throw "ISCC 编译失败（exit $LASTEXITCODE）" }

$setup = Join-Path $dist "NovaSetup-$ver.exe"
if (-not (Test-Path $setup)) { throw "未找到产物：$setup" }

# 5) 生成发布清单 update.json
$hash = (Get-FileHash -Algorithm SHA256 $setup).Hash.ToLower()
$size = (Get-Item $setup).Length
$fileName = "NovaSetup-$ver.exe"
$manifest = [ordered]@{
    version      = $ver
    # 服务器相对地址：客户端会用“校园服务器地址 + 该路径”拼接下载
    url          = "/api/update/file/$fileName"
    sha256       = $hash
    size         = $size
    notes        = $Notes
    published_at = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ssK')
}
$manifestPath = Join-Path $dist 'update.json'
($manifest | ConvertTo-Json -Depth 5) | Set-Content -Path $manifestPath -Encoding utf8

# 6) 生成「清单 + 内容寻址 blob」：客户端按清单比对本地文件，只下载缺失/变更的文件
#    - dist\manifests\<版本>.json  发布清单（path→sha256），客户端据此算差异
#    - dist\blobs\<sha256>          内容寻址存储（同名即同内容，跨版本自动去重、持久累积）
#    - dist\releases\<版本>.files.json  兼容旧的 latest-1 补丁流程（build-patch.ps1）
$srcDir = Join-Path $dist 'Nova-Dir'
$manifestsDir = Join-Path $dist 'manifests'
$blobsDir = Join-Path $dist 'blobs'
$relDir = Join-Path $dist 'releases'
foreach ($d in @($manifestsDir, $blobsDir, $relDir)) { New-Item -ItemType Directory -Force -Path $d | Out-Null }

Write-Host "生成清单与内容寻址 blob（去重存储）…" -ForegroundColor Cyan
$entries = New-Object System.Collections.Generic.List[object]
$newBlobs = 0
foreach ($f in Get-ChildItem $srcDir -Recurse -File) {
    $h = (Get-FileHash -Algorithm SHA256 $f.FullName).Hash.ToLower()
    $entries.Add([ordered]@{
        path   = $f.FullName.Substring($srcDir.Length + 1).Replace('\', '/')
        sha256 = $h
        size   = $f.Length
    })
    $blob = Join-Path $blobsDir $h
    if (-not (Test-Path $blob)) { Copy-Item $f.FullName $blob; $newBlobs++ }
}
$filesManifest = [ordered]@{ version = $ver; files = $entries }
$manifestJson = $filesManifest | ConvertTo-Json -Depth 5
$filesManifestPath = Join-Path $manifestsDir "$ver.json"
$manifestJson | Set-Content -Path $filesManifestPath -Encoding utf8
$manifestJson | Set-Content -Path (Join-Path $relDir "$ver.files.json") -Encoding utf8

Write-Host ''
Write-Host '========== 构建完成 ==========' -ForegroundColor Green
Write-Host ("安装包 : {0}  ({1:N1} MB)" -f $setup, ($size / 1MB))
Write-Host ("SHA256 : {0}" -f $hash)
Write-Host ("发布清单: {0}  ({1} 个文件)" -f $filesManifestPath, $entries.Count)
Write-Host ("blob 库 : {0}  （本次新增 {1} 个）" -f $blobsDir, $newBlobs)
Write-Host ("update.json : {0}" -f $manifestPath)
Write-Host ''
Write-Host '下一步：用 scripts\publish-update.ps1 上传到腾讯云并登记为最新版本。'
Write-Host '（可选）若要兼容旧版 latest-1 补丁：scripts\build-patch.ps1 -From <上一版本>。' -ForegroundColor Cyan
