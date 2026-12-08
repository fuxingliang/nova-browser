# 服务器日常巡检：HTTPS、证书、版本、磁盘、数据库备份
# 用法：pwsh -File scripts/check-server.ps1
# 退出码 0 = 全部正常（可有 WARN）；1 = 有 FAIL，需要处理。

param(
    [string]$Domain = "www.novaxingsha.com",
    [string]$SshTarget = "root@110.42.242.125",
    [int]$CertWarnDays = 14,
    [int]$DiskWarnPercent = 85,
    [int]$BackupWarnHours = 36
)

$ErrorActionPreference = 'Continue'
$fail = [System.Collections.Generic.List[string]]::new()
$warn = [System.Collections.Generic.List[string]]::new()
$ok = [System.Collections.Generic.List[string]]::new()

function Test-HttpsHealth {
    try {
        $r = Invoke-RestMethod -Uri "https://$Domain/api/health" -TimeoutSec 15
        if ($r.ok -and $r.db) {
            $ok.Add("健康检查：ok（schema=$($r.schema)，release=$($r.release)）")
        } else {
            $fail.Add("健康检查失败：$($r | ConvertTo-Json -Compress)")
        }
    } catch {
        $fail.Add("健康检查请求失败：$($_.Exception.Message)")
    }
}

function Get-CertDays {
    $tcp = $null
    $ssl = $null
    try {
        $tcp = [System.Net.Sockets.TcpClient]::new()
        $tcp.Connect($Domain, 443)
        $callback = [System.Net.Security.RemoteCertificateValidationCallback] { param($s, $c, $ch, $e) return $true }
        $ssl = [System.Net.Security.SslStream]::new($tcp.GetStream(), $false, $callback)
        $ssl.AuthenticateAsClient($Domain)
        $cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($ssl.RemoteCertificate)
        $days = [math]::Floor(($cert.NotAfter.ToLocalTime() - (Get-Date)).TotalDays)
        $line = "证书：$($cert.Subject) 到期 $($cert.NotAfter.ToString('yyyy-MM-dd'))（剩 $days 天）"
        if ($days -lt 0) { $fail.Add("证书已过期：$line") }
        elseif ($days -lt $CertWarnDays) { $warn.Add("证书即将到期：$line") }
        else { $ok.Add($line) }
    } catch {
        $fail.Add("证书检查失败：$($_.Exception.Message)")
    } finally {
        if ($ssl) { $ssl.Dispose() }
        if ($tcp) { $tcp.Dispose() }
    }
}

function Test-UpdateChannel {
    try {
        $u = Invoke-RestMethod -Uri "https://$Domain/api/nova/update?current=0.0.0" -TimeoutSec 15
        if ($u -and $u.version) {
            $ok.Add("更新通道：最新 $($u.version)（$($u.published_at)）")
        } else {
            $warn.Add("更新通道返回异常：$($u | ConvertTo-Json -Compress)")
        }
    } catch {
        $warn.Add("更新通道请求失败：$($_.Exception.Message)")
    }
}

function Test-Homepage {
    try {
        $r = Invoke-WebRequest -Uri "https://$Domain/" -TimeoutSec 15 -UseBasicParsing
        if ($r.StatusCode -eq 200 -and $r.Content -match 'Nova') {
            $ok.Add("官网首页：200（$([math]::Round($r.RawContentLength / 1kb))KB）")
        } else {
            $warn.Add("官网首页异常：HTTP $($r.StatusCode)")
        }
    } catch {
        $warn.Add("官网首页请求失败：$($_.Exception.Message)")
    }
}

function Test-ServerBox {
    $cmd = "df -P / | tail -1; echo '---BACKUP---'; find /opt/yunxiang/backup/pg -type f -name '*.dump' -printf '%T@ %p\n' 2>/dev/null | sort -n | tail -1; echo '---SVC---'; systemctl is-active nginx; systemctl is-active yunxiang-install"
    try {
        $out = ssh -o BatchMode=yes -o ConnectTimeout=10 $SshTarget $cmd 2>&1
        if ($LASTEXITCODE -ne 0) {
            $fail.Add("SSH 连接失败：$($out -join ' ')".Trim())
            return
        }
        $lines = @($out)
        $df = ($lines | Where-Object { $_ -match '^\S+\s+\d+' } | Select-Object -First 1)
        if ($df) {
            $cols = ($df -split '\s+') | Where-Object { $_ -ne '' }
            if ($cols.Count -ge 5) {
                $pct = [int]($cols[4].TrimEnd('%'))
                $line = "磁盘：已用 $($cols[4])（$($cols[2]) / $($cols[1])）"
                if ($pct -ge $DiskWarnPercent) { $warn.Add("磁盘接近写满：$line") } else { $ok.Add($line) }
            }
        }
        $backupLine = $null
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -eq '---BACKUP---' -and $i + 1 -lt $lines.Count) { $backupLine = $lines[$i + 1]; break }
        }
        if ($backupLine -and $backupLine -match '^(\d+(?:\.\d+)?)\s+(\S+)') {
            $ts = [double]$Matches[1]
            $ageHours = [math]::Round(((Get-Date).ToUniversalTime() - [DateTimeOffset]::FromUnixTimeSeconds([long]$ts).UtcDateTime).TotalHours, 1)
            if ($ageHours -gt $BackupWarnHours) { $warn.Add("数据库备份已 $ageHours 小时未更新：$($Matches[2])") }
            else { $ok.Add("数据库备份：$ageHours 小时前") }
        } else {
            $warn.Add("未找到 PostgreSQL 备份文件（/opt/yunxiang/backup/pg）")
        }
        $svc = ($lines | Select-Object -Last 2)
        if ($svc -contains 'inactive' -or $svc -contains 'failed') { $fail.Add("服务未运行：$($svc -join ', ')") }
        else { $ok.Add("服务：nginx、yunxiang-install 运行中") }
    } catch {
        $fail.Add("远程检查失败：$($_.Exception.Message)")
    }
}

Write-Host "Nova 服务器巡检 · $(Get-Date -Format 'yyyy-MM-dd HH:mm')" -ForegroundColor Cyan
Test-HttpsHealth
Get-CertDays
Test-UpdateChannel
Test-Homepage
Test-ServerBox

Write-Host ""
foreach ($x in $ok) { Write-Host "  OK   $x" -ForegroundColor Green }
foreach ($x in $warn) { Write-Host "  WARN $x" -ForegroundColor Yellow }
foreach ($x in $fail) { Write-Host "  FAIL $x" -ForegroundColor Red }

if ($fail.Count -gt 0) { exit 1 }
exit 0
