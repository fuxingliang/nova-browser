# Nova 浏览器 · 生成增量更新补丁（文件级）
#
# 原理：对比「上一版本的文件清单」(dist\releases\<From>.files.json) 与当前 dist\Nova-Dir，
#       只打包新增/变更的文件，并记录需要删除的文件；产出 ZIP：
#         payload/...        改动文件（相对路径）
#         nova-patch.json    {from,to,files:[{path,sha256,size}],delete:[...]}
#         deletes.txt        每行一个“需删除的相对路径”
#       服务端 patch_url 指向该 ZIP、base_version=From；客户端据此做增量更新（版本不符自动回退全量）。
#
# 用法：先 build-installer.ps1 产出目标版本的 dist\Nova-Dir 与 dist\releases\<目标>.files.json，再：
#   .\scripts\build-patch.ps1 -From 1.0.0
# 结果把 patch_url/patch_sha256/patch_size/base_version 合并进 dist\update.json（publish-update.ps1 会一并上传/登记）。

param(
    [Parameter(Mandatory = $true)][string]$From   # 基线版本（上一发布版本），如 1.0.0
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$csproj = Join-Path $root 'src\Nova.Browser\Nova.Browser.csproj'
$dist = Join-Path $root 'dist'
$srcDir = Join-Path $dist 'Nova-Dir'

# 目标版本 = 当前 csproj 版本
$m = Select-String -Path $csproj -Pattern '<Version>([^<]+)</Version>' | Select-Object -First 1
if (-not $m) { throw "未在 csproj 找到 <Version>：$csproj" }
$to = $m.Matches[0].Groups[1].Value.Trim()
if ($From -eq $to) { throw "From 与当前版本相同（$to），无需补丁。" }

if (-not (Test-Path $srcDir)) { throw "缺少 dist\Nova-Dir，请先运行 build-installer.ps1。" }
$oldManifestPath = Join-Path $dist "releases\$From.files.json"
if (-not (Test-Path $oldManifestPath)) {
    throw "缺少基线清单：dist\releases\$From.files.json（需先用 build-installer.ps1 构建过该版本）"
}

Write-Host "生成增量补丁：$From → $to" -ForegroundColor Cyan
$old = (Get-Content $oldManifestPath -Raw | ConvertFrom-Json).files
$oldMap = @{}
foreach ($f in $old) { $oldMap[$f.path] = $f.sha256 }

$changed = New-Object System.Collections.Generic.List[object]
$delete = New-Object System.Collections.Generic.List[string]
$newPaths = @{}
foreach ($f in Get-ChildItem $srcDir -Recurse -File) {
    $rel = $f.FullName.Substring($srcDir.Length + 1).Replace('\', '/')
    $newPaths[$rel] = $true
    $h = (Get-FileHash -Algorithm SHA256 $f.FullName).Hash.ToLower()
    if (-not $oldMap.ContainsKey($rel) -or $oldMap[$rel] -ne $h) {
        $changed.Add([ordered]@{ rel = $rel; full = $f.FullName; sha256 = $h; size = $f.Length })
    }
}
foreach ($p in $oldMap.Keys) { if (-not $newPaths.ContainsKey($p)) { $delete.Add($p) } }
Write-Host ("变更 {0} 个文件，删除 {1} 个" -f $changed.Count, $delete.Count)

# 组装 stage（payload/ + nova-patch.json + deletes.txt）
$stage = Join-Path $dist 'patch-tmp'
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
$payload = Join-Path $stage 'payload'
New-Item -ItemType Directory -Force -Path $payload | Out-Null
foreach ($c in $changed) {
    $dest = Join-Path $payload ($c.rel -replace '/', '\')
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
    Copy-Item $c.full $dest -Force
}
$patchJson = [ordered]@{
    from   = $From
    to     = $to
    files  = @($changed | ForEach-Object { [ordered]@{ path = $_.rel; sha256 = $_.sha256; size = $_.size } })
    delete = @($delete)
}
($patchJson | ConvertTo-Json -Depth 6) | Set-Content -Path (Join-Path $stage 'nova-patch.json') -Encoding utf8
$delete | Set-Content -Path (Join-Path $stage 'deletes.txt') -Encoding ascii

# 打包
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipName = "NovaPatch-$From-to-$to.zip"
$zipPath = Join-Path $dist $zipName
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stage, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item -Recurse -Force $stage

$patchHash = (Get-FileHash -Algorithm SHA256 $zipPath).Hash.ToLower()
$patchSize = (Get-Item $zipPath).Length

# 合并进 dist\update.json
$upd = Join-Path $dist 'update.json'
if (-not (Test-Path $upd)) { throw "缺少 dist\update.json（请先运行 build-installer.ps1）" }
$u = Get-Content $upd -Raw | ConvertFrom-Json
foreach ($kv in @{ base_version = $From; patch_url = "/api/update/file/$zipName"; patch_sha256 = $patchHash; patch_size = $patchSize }.GetEnumerator()) {
    $u | Add-Member -NotePropertyName $kv.Key -NotePropertyValue $kv.Value -Force
}
($u | ConvertTo-Json -Depth 5) | Set-Content -Path $upd -Encoding utf8

Write-Host ''
Write-Host '========== 增量补丁完成 ==========' -ForegroundColor Green
Write-Host ("补丁   : {0}  ({1:N2} MB)" -f $zipPath, ($patchSize / 1MB))
Write-Host ("SHA256 : {0}" -f $patchHash)
Write-Host ("基线   : {0}（仅当前版本等于它的客户端走增量，否则回退全量）" -f $From)
Write-Host ''
Write-Host '下一步：scripts\publish-update.ps1 …（会一并上传补丁并登记 patch_* 字段）' -ForegroundColor Cyan
