param(
    [string]$Suite = "all",
    [int]$Explore = 6,
    [int]$Timeout = 420,
    [int]$AidTimeout = 720,
    [string]$Only = "",
    [string]$Model = "qwen4-35b-a3b",
    [string]$BaseUrl = "http://localhost:8000/v1",
    [string]$Out = "",
    [switch]$NoJudge,
    [switch]$NoRegression,
    [switch]$Verbose
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# 验收工程引用 Nova.Browser；构建时若 Nova.exe 正在运行会锁住 apphost，先结束再构建
$nova = Get-Process Nova -ErrorAction SilentlyContinue
if ($nova) {
    Write-Host "检测到 Nova 正在运行，先结束以便构建验收工程…" -ForegroundColor Yellow
    $nova | Stop-Process -Force
    Start-Sleep -Milliseconds 400
}

$argsList = @(
    "run", "--project", "tests\Nova.Acceptance\Nova.Acceptance.csproj", "--",
    "--suite", $Suite,
    "--explore", "$Explore",
    "--timeout", "$Timeout",
    "--aid-timeout", "$AidTimeout",
    "--model", $Model,
    "--base-url", $BaseUrl
)
if ($Only) { $argsList += @("--only", $Only) }
if ($Out) { $argsList += @("--out", $Out) }
if ($NoJudge) { $argsList += "--no-judge" }
if ($NoRegression) { $argsList += "--no-regression" }
if ($Verbose) { $argsList += "--verbose" }

& dotnet @argsList
exit $LASTEXITCODE
