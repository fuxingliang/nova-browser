# Nova 浏览器 · 上传安装包/清单/blob 并登记为服务器最新版本
#
# 前置：
#   1) 先跑 scripts\build-installer.ps1 生成 dist\NovaSetup-<版本>.exe、dist\update.json、dist\manifests\<版本>.json、dist\blobs\
#   2) 服务器代码已通过 installer\server\app\install_server.py + scripts\deploy-server.ps1 部署（不再使用 patch 脚本），且 update_dir 存在
#   3) 本机能 ssh/scp 到服务器（免密或已配置密钥）
#
# 用法：
#   .\scripts\publish-update.ps1 -SshTarget root@110.42.242.125 -AdminToken <管理员令牌>
#   .\scripts\publish-update.ps1 -SshTarget root@110.42.242.125 -AdminToken $env:NOVA_ADMIN_TOKEN -MinSupported 1.0.0
#   .\scripts\publish-update.ps1 -SshTarget root@110.42.242.125 -ReuploadBlobs     # 强制重传全部 blob
#
# 说明：
#   - 安装包 scp 到 update_dir（供 /api/update/file/<文件名> 下载，全量兜底）；
#   - 发布清单 scp 到 update_dir\manifests\（客户端按清单+blob 做增量）；
#   - blob 按 sha256 内容寻址，**只上传新增的**（本地记录 dist\blobs\.uploaded.txt 去重，用 tar 批量传）；
#   - 调 /api/admin/nova/update/set_latest 登记版本（Nova 专用槽位，含 sha256/size/说明/最低支持版本）。
#   - 服务器是自签证书：调用用 -SkipCertificateCheck（PowerShell 7+）。

param(
    [Parameter(Mandatory = $true)][string]$SshTarget,          # 如 root@110.42.242.125
    [string]$AdminToken = $env:NOVA_ADMIN_TOKEN,               # 管理员令牌（或环境变量 NOVA_ADMIN_TOKEN）
    [string]$ServerBase = 'https://110.42.242.125',            # 校园服务器根地址（不含 /api）
    [string]$UpdateDir = '/opt/yunxiang/yx_update',            # 服务器更新文件目录
    [string]$MinSupported = "",                                # 最低支持版本（低于它的客户端强制升级）
    [int]$KeepSetups = 3,                                      # 服务器上保留最近几个完整安装包（0 = 不清理）
    [switch]$ReuploadBlobs,                                    # 忽略本地已传记录，重传全部 blob
    [switch]$SkipUpload                                        # 只登记、不重复上传
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$dist = Join-Path $root 'dist'
$manifestPath = Join-Path $dist 'update.json'

if (-not (Test-Path $manifestPath)) { throw "缺少 dist\update.json，请先运行 scripts\build-installer.ps1" }
$m = Get-Content $manifestPath -Raw | ConvertFrom-Json
$fileName = Split-Path -Leaf $m.url
$setup = Join-Path $dist $fileName
if (-not (Test-Path $setup)) { throw "缺少安装包：$setup" }

# 增量补丁（可选；由 build-patch.ps1 写进 update.json 的 patch_* 字段）
$patchFile = $null
if ($m.patch_url) {
    $patchName = Split-Path -Leaf $m.patch_url
    $patchFile = Join-Path $dist $patchName
    if (-not (Test-Path $patchFile)) { throw "update.json 声明了补丁但文件缺失：$patchFile（请先运行 build-patch.ps1）" }
}

# 发布清单 + 内容寻址 blob 库（由 build-installer.ps1 生成）
$manifestsDir = Join-Path $dist 'manifests'
$blobsDir = Join-Path $dist 'blobs'
$manifestFile = Join-Path $manifestsDir "$($m.version).json"
if (-not (Test-Path $manifestFile)) { throw "缺少发布清单：$manifestFile（请先运行 build-installer.ps1）" }
if (-not (Test-Path $blobsDir)) { throw "缺少 blob 库：$blobsDir（请先运行 build-installer.ps1）" }

# 令牌来源（优先级）：-AdminToken 参数 → 环境变量 NOVA_ADMIN_TOKEN → 本机加密存储
# （本机存储由 scripts\save-nova-admin-token.ps1 写入，DPAPI/当前用户，位于仓库之外）
if (-not $AdminToken) {
    $secFile = Join-Path $env:LOCALAPPDATA 'Nova\secrets\admin_token.sec'
    if (Test-Path $secFile) {
        try {
            $sec = ConvertTo-SecureString (Get-Content $secFile -Raw).Trim()
            $AdminToken = [Runtime.InteropServices.Marshal]::PtrToStringBSTR(
                [Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
            Write-Host '管理员令牌：取自本机加密存储' -ForegroundColor DarkGray
        } catch {
            Write-Host "本机加密令牌无法解密（忽略）：$_" -ForegroundColor Yellow
        }
    }
}
if (-not $AdminToken) { throw "未提供管理员令牌：请用 -AdminToken、设置环境变量 NOVA_ADMIN_TOKEN，或先运行 scripts\save-nova-admin-token.ps1" }

# 1) 上传：安装包 / 补丁 / 发布清单 / 新增 blob
if (-not $SkipUpload) {
    # 远端目录
    & ssh $SshTarget "mkdir -p '$UpdateDir/manifests' '$UpdateDir/blobs'"
    if ($LASTEXITCODE -ne 0) { throw "ssh 建立远端目录失败（exit $LASTEXITCODE）" }

    Write-Host "上传 $fileName → $SshTarget`:$UpdateDir …" -ForegroundColor Cyan
    & scp $setup "$SshTarget`:$UpdateDir/"
    if ($LASTEXITCODE -ne 0) { throw "scp 上传失败（exit $LASTEXITCODE）" }

    if ($patchFile) {
        Write-Host ("上传 {0}（latest-1 补丁）…" -f (Split-Path -Leaf $patchFile)) -ForegroundColor Cyan
        & scp $patchFile "$SshTarget`:$UpdateDir/"
        if ($LASTEXITCODE -ne 0) { throw "scp 上传补丁失败（exit $LASTEXITCODE）" }
    }

    Write-Host "上传发布清单 $($m.version).json …" -ForegroundColor Cyan
    & scp $manifestFile "$SshTarget`:$UpdateDir/manifests/"
    if ($LASTEXITCODE -ne 0) { throw "scp 上传发布清单失败（exit $LASTEXITCODE）" }

    # 新增 blob（内容寻址；已传过的跳过）
    $uploadedRecord = Join-Path $blobsDir '.uploaded.txt'
    $already = @{}
    if ((Test-Path $uploadedRecord) -and (-not $ReuploadBlobs)) {
        foreach ($x in (Get-Content $uploadedRecord)) { if ($x) { $already[$x.Trim()] = $true } }
    }
    $newBlobs = @(Get-ChildItem $blobsDir -File | Where-Object { $_.Name -ne '.uploaded.txt' -and (-not $already.ContainsKey($_.Name)) })
    if ($newBlobs.Count -gt 0) {
        # tar 选型：优先 Windows 自带的 bsdtar（System32）。
        # Git 的 GNU tar 会把归档名 "C:\…" 里的 C: 当成远程主机（Cannot connect to C:），
        # 从 Git Bash 派生环境跑发布时 PATH 里它排在前面，必踩。
        $tarExe = Join-Path $env:SystemRoot 'System32\tar.exe'
        $tarArgs = @()
        if (Test-Path $tarExe) {
            Write-Host "  打包用 Windows 自带 tar（bsdtar）" -ForegroundColor DarkGray
        } else {
            $cmd = Get-Command tar -ErrorAction SilentlyContinue
            if (-not $cmd) { throw "未找到 tar.exe，无法批量上传 blob（Windows 10 1803+ 自带）" }
            $tarExe = $cmd.Source
            $tarArgs += '--force-local'   # 只有 GNU tar 需要：别把盘符当远程主机
            Write-Host "  打包用 $tarExe（GNU tar，加 --force-local）" -ForegroundColor DarkGray
        }
        Write-Host ("上传 blob：{0} 个（内容寻址去重，tar.gz 批量）…" -f $newBlobs.Count) -ForegroundColor Cyan
        $tmpTar = Join-Path $env:TEMP "nova-blobs-$($m.version).tar.gz"
        $listFile = Join-Path $env:TEMP "nova-blobs-$($m.version).list"
        $names = @($newBlobs | ForEach-Object { $_.Name })
        # 清单必须 LF 结尾：Set-Content 在 Windows 上写 CRLF，GNU tar 会把 \r 读进文件名（Cannot stat: …\r）
        [IO.File]::WriteAllText($listFile, (($names -join "`n") + "`n"), [Text.Encoding]::ASCII)
        # blob 里多是托管 DLL / PDB，gzip 能再省 60% 左右，开发机上行也能快不少
        & $tarExe @tarArgs -czf $tmpTar -C $blobsDir -T $listFile
        if ($LASTEXITCODE -ne 0) { throw "打包 blob 失败（tar exit $LASTEXITCODE）" }
        & scp $tmpTar "$SshTarget`:$UpdateDir/blobs/_batch.tar.gz"
        if ($LASTEXITCODE -ne 0) { throw "scp 上传 blob 包失败（exit $LASTEXITCODE）" }
        & ssh $SshTarget "cd '$UpdateDir/blobs' && tar -xzf _batch.tar.gz && rm -f _batch.tar.gz"
        if ($LASTEXITCODE -ne 0) { throw "远端解包 blob 失败（exit $LASTEXITCODE）" }
        Remove-Item $tmpTar, $listFile -Force -ErrorAction SilentlyContinue
        $names | Add-Content -Path $uploadedRecord -Encoding ascii
        Write-Host ("  已上传 {0} 个 blob，总 {1:N1} MB" -f $newBlobs.Count, (($newBlobs | Measure-Object Length -Sum).Sum / 1MB)) -ForegroundColor DarkGray
    } else {
        Write-Host "无新增 blob（全部命中已有内容）" -ForegroundColor DarkGray
    }
} else {
    Write-Host "跳过上传（-SkipUpload）" -ForegroundColor Yellow
}

# 2) 登记最新版本
$body = @{
    version      = $m.version
    url          = $m.url
    sha256       = $m.sha256
    size         = $m.size
    notes        = "$($m.notes)"
    published_at = $m.published_at
}
if ($m.base_version) {
    $body.base_version = $m.base_version
    $body.patch_url    = $m.patch_url
    $body.patch_sha256 = $m.patch_sha256
    $body.patch_size   = $m.patch_size
}
if ($MinSupported) { $body.min_supported = $MinSupported }

$uri = "$($ServerBase.TrimEnd('/'))/api/admin/nova/update/set_latest"
Write-Host "登记最新版本 → $uri" -ForegroundColor Cyan
try {
    $resp = Invoke-RestMethod -Method Post -Uri $uri -Headers @{ 'X-Admin-Token' = $AdminToken } `
        -ContentType 'application/json' -Body ($body | ConvertTo-Json -Depth 5) -SkipCertificateCheck
} catch {
    throw "登记失败：$($_.Exception.Message)"
}

if ($null -eq $resp.ok -or $resp.ok -ne $true) {
    throw "服务器拒绝登记：$($resp | ConvertTo-Json -Compress)"
}

# 3) 轮转旧安装包：只保留最近 N 个（默认 3）。
# 客户端升级只用「最新清单 + blob」或最新全量包，不会回头下载历史安装包；
# 发布清单按版本保留，所以老客户端算「需要删除的多余文件」仍能正常工作。
if ($KeepSetups -gt 0) {
    $ls = & ssh $SshTarget "cd '$UpdateDir' && ls -1 NovaSetup-*.exe 2>/dev/null | sort -V"
    if ($LASTEXITCODE -eq 0 -and $ls) {
        $all = @($ls | Where-Object { $_ -like 'NovaSetup-*.exe' })
        $keep = @($all | Select-Object -Last $KeepSetups)
        if ($keep -notcontains $fileName) { $keep += $fileName }   # 绝不删刚发布的这个
        $toDelete = @($all | Where-Object { $keep -notcontains $_ })
        if ($toDelete.Count -gt 0) {
            $delArgs = ($toDelete | ForEach-Object { "'$UpdateDir/$_'" }) -join ' '
            & ssh $SshTarget "rm -f -- $delArgs"
            if ($LASTEXITCODE -eq 0) {
                Write-Host ("  已清理 {0} 个旧安装包（保留 {1} 个：{2}）" -f $toDelete.Count, $keep.Count, ($keep -join ', ')) -ForegroundColor DarkGray
            } else {
                Write-Host "  旧安装包清理失败（不影响本次发布）" -ForegroundColor Yellow
            }
        }
    }
}

Write-Host ''
Write-Host '========== 发布完成 ==========' -ForegroundColor Green
Write-Host ("版本   : {0}" -f $m.version)
Write-Host ("全量   : {0}{1}" -f $ServerBase.TrimEnd('/'), $m.url)
Write-Host ("清单   : {0}/api/update/file/manifests/{1}.json" -f $ServerBase.TrimEnd('/'), $m.version)
Write-Host ("增量   : 客户端按清单+blob 只下载变更文件（无需登记 base_version）")
Write-Host ("最低支持: {0}" -f ($(if ($MinSupported) { $MinSupported } else { '（未变更）' })))
Write-Host ''
Write-Host '客户端：设置 → 关于 → 检查更新；或重启 Nova 触发启动静默检查。' -ForegroundColor Cyan
