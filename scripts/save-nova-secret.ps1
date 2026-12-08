# Nova · 本机加密保存任意密钥（DPAPI / 当前 Windows 用户）
#
# 与 save-nova-admin-token.ps1 同一套加密方式（ConvertFrom-SecureString，Windows 上走 DPAPI）：
# 密文换台机器 / 换个 Windows 用户都解不开，也不会进版本库。
# 位置（按优先级）：
#   1) %LOCALAPPDATA%\Nova\secrets\<Name>.sec   ← 与 admin_token.sec 同目录
#   2) <仓库>\.secrets\<Name>.sec               ← 仅当上面不可写（如受限环境）时兜底，已在 .gitignore
#
# 用法：
#   .\scripts\save-nova-secret.ps1 -Name beian_secret -Value "xxxx"   # 直接给值
#   .\scripts\save-nova-secret.ps1 -Name beian_secret                # 交互输入（不回显）
#   .\scripts\save-nova-secret.ps1 -Name beian_secret -Read          # 校验能否解密（只打印长度/前 4 位）

param(
    [Parameter(Mandatory = $true)][string]$Name,
    [string]$Value = '',
    [switch]$Read
)

$ErrorActionPreference = 'Stop'
if ($Name -notmatch '^[A-Za-z0-9_-]{1,40}$') { throw 'Name 只能用字母/数字/下划线/连字符' }
$storeDirs = @(
    (Join-Path $env:LOCALAPPDATA 'Nova\secrets'),
    (Join-Path (Split-Path -Parent $PSScriptRoot) '.secrets')
)

function ConvertFrom-Secure([string]$path) {
    $sec = ConvertTo-SecureString (Get-Content $path -Raw).Trim()
    return [Runtime.InteropServices.Marshal]::PtrToStringBSTR(
        [Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
}

if ($Read) {
    $hit = $storeDirs | ForEach-Object { Join-Path $_ "$Name.sec" } | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $hit) { throw "未找到 $Name.sec（查过：$($storeDirs -join ' ; ')）" }
    $plain = ConvertFrom-Secure $hit
    $head = $plain.Substring(0, [Math]::Min(4, $plain.Length))
    Write-Host "已解密：$hit"
    Write-Host ("  长度 " + $plain.Length + "，前 4 位 " + $head + "…")
    return
}

if (-not $Value) {
    $secIn = Read-Host -Prompt "输入 $Name 的值" -AsSecureString
    $Value = [Runtime.InteropServices.Marshal]::PtrToStringBSTR(
        [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secIn))
}
if ([string]::IsNullOrWhiteSpace($Value)) { throw '值为空' }

$cipher = ConvertTo-SecureString $Value -AsPlainText -Force | ConvertFrom-SecureString
$saved = ''
foreach ($dir in $storeDirs) {
    try {
        if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        $target = Join-Path $dir "$Name.sec"
        Set-Content -Path $target -Value $cipher -NoNewline
        $saved = $target
        break
    } catch {
        Write-Host "跳过不可写目录：$dir" -ForegroundColor DarkYellow
    }
}
if (-not $saved) { throw '两个存储位置都不可写' }

Write-Host '已加密保存（仅当前 Windows 用户可解密）:' -ForegroundColor Green
Write-Host "  $saved"
Write-Host ("  长度: " + $Value.Length)
