# Nova 发布 · 管理员令牌的「加密保存」（本机、当前 Windows 用户）
#
# 用途：publish-update.ps1 需要管理员令牌才能把版本登记为「最新」（set_latest）。
#       与其每次手动贴、或每次 ssh 去服务器日志里捞，不如在本机加密存一份。
#
# 加密：PowerShell 的 ConvertFrom-SecureString（Windows 上走 DPAPI，绑定「当前用户」）——
#       密文换台机器 / 换个 Windows 用户都解不开，也不宜放进版本库。
# 位置：%LOCALAPPDATA%\Nova\secrets\admin_token.sec（**在仓库之外**，不会被 git 跟踪）。
#
# 用法：
#   .\scripts\save-nova-admin-token.ps1                    # 从服务器 service 日志自动取回后保存
#   .\scripts\save-nova-admin-token.ps1 -SshTarget root@x  # 指定服务器
#   .\scripts\save-nova-admin-token.ps1 -Prompt            # 本机交互输入（不回显）
#   .\scripts\save-nova-admin-token.ps1 -Token "xxx"       # 直接给定（会留在命令历史，不推荐）

param(
    [string]$SshTarget = 'root@110.42.242.125',
    [string]$Token = '',
    [switch]$Prompt
)

$ErrorActionPreference = 'Stop'
$store = Join-Path $env:LOCALAPPDATA 'Nova\secrets\admin_token.sec'

# 1) 取令牌
if ($Prompt) {
    $sec = Read-Host -Prompt '粘贴管理员令牌' -AsSecureString
    $Token = [Runtime.InteropServices.Marshal]::PtrToStringBSTR(
        [Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
} elseif (-not $Token) {
    Write-Host "从 $SshTarget 的 service 日志取回管理员令牌…" -ForegroundColor Cyan
    $line = ((ssh -o BatchMode=yes -o StrictHostKeyChecking=no $SshTarget `
        "journalctl -u yunxiang-install --no-pager 2>/dev/null | grep -oE 'admin_token=[A-Za-z0-9_.-]+' | tail -1") -join '').Trim()
    if ($line -match '^admin_token=(.+)$') { $Token = $Matches[1] }
    else { throw '未能从服务器取回令牌（检查 ssh 免密登录与 service 名 yunxiang-install）' }
}

if ([string]::IsNullOrWhiteSpace($Token)) { throw '未取得令牌' }

# 2) 加密存盘（DPAPI / 当前用户）
$dir = Split-Path -Parent $store
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
ConvertTo-SecureString $Token -AsPlainText -Force |
    ConvertFrom-SecureString |
    Set-Content -Path $store -NoNewline

Write-Host '已加密保存（仅当前 Windows 用户可解密）:' -ForegroundColor Green
Write-Host "  $store"
Write-Host ("  令牌长度: " + $Token.Length)
