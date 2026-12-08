# Nova · 把服务器上的每日备份拉到本机（异地副本）
#
# 做什么：
#   1) 列出服务器 /opt/yunxiang/backup/nova 里最新的 N 个备份包（名称 + 大小 + SHA256）
#   2) 本机没有的才下载，下载完逐个校验 SHA256，校验失败自动删除重来
#   3) 本机只保留最新 N 个包（默认 8 个，约每周一个、留两个月）
#
# 用法：
#   .\scripts\pull-server-backup.ps1                      # 拉到 %USERPROFILE%\Nova备份
#   .\scripts\pull-server-backup.ps1 -Dest 'D:\百度网盘同步\Nova备份'
#   .\scripts\pull-server-backup.ps1 -RegisterTask        # 注册每周日 20:00 的计划任务
#   .\scripts\pull-server-backup.ps1 -RegisterTask -Dest 'D:\百度网盘同步\Nova备份'
#
# 恢复：把包放回服务器后
#   tar -xzf nova-*.tar.gz -C /tmp/r
#   cp -a /tmp/r/files/. /opt/yunxiang/data/files/
#   pg_restore --dbname=yunxiang --clean /tmp/r/db/xxx.dump

param(
    [string]$SshTarget = 'root@110.42.242.125',
    [string]$RemoteDir = '/opt/yunxiang/backup/nova',
    [string]$Dest = (Join-Path $env:USERPROFILE 'Nova备份'),
    [int]$Keep = 8,
    [string]$TaskName = 'Nova-PullServerBackup',
    [datetime]$TaskTime = (Get-Date '20:00'),
    [switch]$RegisterTask
)

$ErrorActionPreference = 'Stop'

if ($RegisterTask) {
    $self = $MyInvocation.MyCommand.Path
    $arg = "-NoProfile -ExecutionPolicy Bypass -File `"$self`" -SshTarget '$SshTarget' -RemoteDir '$RemoteDir' -Dest `"$Dest`" -Keep $Keep"
    try {
        $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arg
        $trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek Sunday -At $TaskTime
        $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 30) -MultipleInstances IgnoreNew
        Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings `
            -Description '每周拉取 Nova 服务器备份到本机，形成异地副本' -Force | Out-Null
        Write-Host "已注册计划任务：$TaskName（每周日 $($TaskTime.ToString('HH:mm'))）" -ForegroundColor Green
        Write-Host "目标目录：$Dest"
    }
    catch {
        Write-Host "注册计划任务失败：$($_.Exception.Message)" -ForegroundColor Red
        Write-Host '请用管理员身份重新运行，或手动执行：' -ForegroundColor Yellow
        Write-Host "schtasks /create /tn `"$TaskName`" /sc weekly /d SUN /st $($TaskTime.ToString('HH:mm')) /tr `"powershell.exe $arg`""
        exit 1
    }
    return
}

function Fmt([long]$n) {
    if ($n -ge 1073741824) { return '{0:0.00} GB' -f ($n / 1073741824) }
    if ($n -ge 1048576) { return '{0:0.0} MB' -f ($n / 1048576) }
    if ($n -ge 1024) { return '{0:0} KB' -f ($n / 1024) }
    return "$n B"
}

New-Item -ItemType Directory -Force -Path $Dest | Out-Null

Write-Host '读取服务器备份列表…' -ForegroundColor DarkGray
$script = "cd '$RemoteDir' && for f in `$(ls -1t nova-*.tar.gz 2>/dev/null | head -n $Keep); do printf '%s %s %s\n' `"`$f`" `"`$(stat -c %s `"`$f`")`" `"`$(sha256sum `"`$f`" | cut -d' ' -f1)`"; done"
$lines = & ssh $SshTarget $script
if ($LASTEXITCODE -ne 0) { throw "读取服务器备份列表失败（exit $LASTEXITCODE）" }

$remote = @()
foreach ($line in @($lines)) {
    if ($line -match '^(nova-\d{4}-\d{2}-\d{2}_\d{6}\.tar\.gz)\s+(\d+)\s+([0-9a-f]{64})$') {
        $remote += [pscustomobject]@{ Name = $Matches[1]; Size = [long]$Matches[2]; Sha = $Matches[3] }
    }
}
if ($remote.Count -eq 0) { throw "服务器上还没有备份包：$RemoteDir" }

$sw = [Diagnostics.Stopwatch]::StartNew()
$downloaded = 0
$skipped = 0
[long]$newBytes = 0

foreach ($item in $remote) {
    $local = Join-Path $Dest $item.Name
    if (Test-Path $local) {
        if ((Get-Item $local).Length -eq $item.Size) {
            $skipped++
            continue
        }
        Remove-Item $local -Force
    }

    Write-Host ("下载 {0}（{1}）…" -f $item.Name, (Fmt $item.Size)) -ForegroundColor DarkGray
    & scp -q "${SshTarget}:${RemoteDir}/$($item.Name)" $local
    if ($LASTEXITCODE -ne 0) {
        if (Test-Path $local) { Remove-Item $local -Force }
        throw "下载失败：$($item.Name)"
    }

    $hash = (Get-FileHash $local -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $item.Sha) {
        Remove-Item $local -Force
        throw "校验失败（SHA256 不一致）：$($item.Name)"
    }
    $downloaded++
    $newBytes += $item.Size
}

# 只保留最新的 Keep 个：备份包名自带时间戳，按名称倒序即时间倒序
$all = Get-ChildItem -Path $Dest -File -Filter 'nova-*.tar.gz' | Sort-Object Name -Descending
foreach ($old in ($all | Select-Object -Skip $Keep)) {
    Remove-Item $old.FullName -Force
    Write-Host "清理本机旧包：$($old.Name)" -ForegroundColor DarkGray
}

$sw.Stop()
$kept = Get-ChildItem -Path $Dest -File -Filter 'nova-*.tar.gz' | Sort-Object Name -Descending
[long]$total = ($kept | Measure-Object -Property Length -Sum).Sum

if ($downloaded -eq 0) {
    Write-Host ("已是最新：{0} 个包都在本机（共 {1}，用时 {2:0} 秒）" -f $kept.Count, (Fmt $total), $sw.Elapsed.TotalSeconds) -ForegroundColor Green
}
else {
    $sec = [Math]::Max($sw.Elapsed.TotalSeconds, 0.1)
    $rate = $newBytes / $sec
    Write-Host ("已拉取 {0} 个（{1}），跳过 {2} 个；用时 {3:0} 秒 · 平均 {4}/s（约 {5:0.#} Mbps）" -f `
        $downloaded, (Fmt $newBytes), $skipped, $sec, (Fmt ([long]$rate)), ($rate * 8 / 1000000)) -ForegroundColor Green
}
Write-Host ("本机目录：{0}（{1} 个包，共 {2}）" -f $Dest, $kept.Count, (Fmt $total))
