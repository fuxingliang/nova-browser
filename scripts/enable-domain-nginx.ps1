# Nova 校园服务器 · 域名 vhost + 受信任证书（备案通过后执行）
#
# 做什么：
#   1) 预检：DNS 是否指向本机、域名是否仍被腾讯云备案拦截
#   2) 安装 certbot（如未安装）
#   3) 先装 HTTP 版 vhost，用 webroot 申请 Let's Encrypt 证书
#   4) 切到 HTTPS 版 vhost（HTTP 301 → HTTPS），reload nginx
#   5) 安装续期 deploy hook（证书续期后自动 reload nginx）
#   6) 校验 https://<域名>/api/health
#
# 不改动 sites-enabled/default：IP 直连仍走自签证书 + Nova 客户端指纹 pinning。
#
# 用法：
#   .\scripts\enable-domain-nginx.ps1 -SshTarget root@110.42.242.125 -Email admin@novaxingsha.com -CheckOnly
#   .\scripts\enable-domain-nginx.ps1 -SshTarget root@110.42.242.125 -Email admin@novaxingsha.com
#
# 可选参数：-Domain novaxingsha.com -WwwDomain www.novaxingsha.com

param(
    [Parameter(Mandatory = $true)][string]$SshTarget,
    [string]$Domain = 'novaxingsha.com',
    [string]$WwwDomain = 'www.novaxingsha.com',
    [Parameter(Mandatory = $true)][string]$Email,
    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$nginxDir = Join-Path $root 'installer\server\nginx'
$httpTemplate = Join-Path $nginxDir 'novaxingsha.http.conf'
$finalTemplate = Join-Path $nginxDir 'novaxingsha.conf'

foreach ($p in @($httpTemplate, $finalTemplate)) {
    if (-not (Test-Path $p)) { throw "缺少模板：$p" }
}
if ($Email -notmatch '@') { throw "Email 不合法：$Email" }

# 备案拦截只能在公网视角检测（服务器自己访问域名会被 nginx 直接接住）。
function Get-HttpProbe([string]$Url) {
    try {
        $handler = [System.Net.Http.HttpClientHandler]::new()
        $handler.AllowAutoRedirect = $false
        $client = [System.Net.Http.HttpClient]::new($handler)
        $client.Timeout = [TimeSpan]::FromSeconds(10)
        $resp = $client.GetAsync($Url).GetAwaiter().GetResult()
        return [pscustomobject]@{ Status = [int]$resp.StatusCode; Location = [string]$resp.Headers.Location }
    }
    catch {
        return [pscustomobject]@{ Status = 0; Location = "" }
    }
}

Write-Host '预检（公网视角）…' -ForegroundColor DarkGray
$blocked = $false
foreach ($d in @($Domain, $WwwDomain)) {
    $probe = Get-HttpProbe "http://$d/"
    Write-Host ("  http://{0}/ -> {1} {2}" -f $d, $probe.Status, $probe.Location)
    if ($probe.Location -match 'webblock') { $blocked = $true }
    if ($probe.Status -eq 0) { $blocked = $true }
}
if ($blocked) {
    Write-Host '域名仍被腾讯云备案拦截（ICP 未通过）或 80 端口不可达，本次不做任何改动。' -ForegroundColor Yellow
    exit 20
}

$httpConf = (Get-Content -Raw $httpTemplate).Replace('__DOMAIN__', $Domain).Replace('__WWW__', $WwwDomain)
$finalConf = (Get-Content -Raw $finalTemplate).Replace('__DOMAIN__', $Domain).Replace('__WWW__', $WwwDomain)

$tmp = Join-Path $env:TEMP ("nova-nginx-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
Set-Content -Path (Join-Path $tmp 'novaxingsha.http.conf') -Value $httpConf -Encoding utf8NoBOM
Set-Content -Path (Join-Path $tmp 'novaxingsha.conf') -Value $finalConf -Encoding utf8NoBOM

$check = if ($CheckOnly) { 'True' } else { 'False' }

try {
    Write-Host "上传 vhost 模板…" -ForegroundColor DarkGray
    & ssh $SshTarget "mkdir -p /tmp/nova-nginx && rm -f /tmp/nova-nginx/*.conf"
    if ($LASTEXITCODE -ne 0) { throw '创建远端临时目录失败' }
    & scp -q (Join-Path $tmp 'novaxingsha.http.conf') "${SshTarget}:/tmp/nova-nginx/novaxingsha.http.conf"
    if ($LASTEXITCODE -ne 0) { throw '上传 HTTP 模板失败' }
    & scp -q (Join-Path $tmp 'novaxingsha.conf') "${SshTarget}:/tmp/nova-nginx/novaxingsha.conf"
    if ($LASTEXITCODE -ne 0) { throw '上传 HTTPS 模板失败' }

    $bash = @'
set -euo pipefail
DOMAIN="$1"; WWW="$2"; EMAIL="$3"; CHECK_ONLY="$4"
SRC="/tmp/nova-nginx"
CONF="/etc/nginx/sites-available/novaxingsha.conf"
LINK="/etc/nginx/sites-enabled/novaxingsha.conf"

echo "── 预检 ─────────────────────────────────────"
PUBIP=""
for u in https://api.ipify.org https://ifconfig.me/ip; do
    PUBIP="$(curl -4 -fsS --max-time 8 "$u" 2>/dev/null | tr -d '[:space:]' || true)"
    [ -n "$PUBIP" ] && break
done
echo "server_public_ip=${PUBIP:-unknown}"

FAIL=0
for d in "$DOMAIN" "$WWW"; do
    IPS="$(getent ahostsv4 "$d" 2>/dev/null | awk '{print $1}' | sort -u | tr '\n' ' ' || true)"
    echo "dns $d -> ${IPS:-none}"
    if [ -z "$IPS" ]; then
        echo "ERROR: $d 没有 A 记录"
        FAIL=1
    elif [ -n "$PUBIP" ] && ! echo " $IPS " | grep -q " $PUBIP "; then
        echo "ERROR: $d 未解析到本机 $PUBIP"
        FAIL=1
    fi
done

PROBE="$(curl -sS -o /tmp/nova_domain_probe.html -w '%{http_code} %{redirect_url}' --max-time 10 "http://$DOMAIN/" 2>/dev/null || true)"
echo "server_local_http=$PROBE"
if echo "$PROBE" | grep -q '^000'; then
    echo "ERROR: 服务器本机 80 端口不可达（检查 nginx）"
    FAIL=1
fi

if [ "$FAIL" != "0" ]; then
    echo "PRECHECK_FAILED"
    exit 20
fi
echo "PRECHECK_OK"
if [ "$CHECK_ONLY" = "True" ]; then
    exit 0
fi

echo "── 安装 certbot ─────────────────────────────"
export DEBIAN_FRONTEND=noninteractive
if ! command -v certbot >/dev/null 2>&1; then
    apt-get update -qq
    apt-get install -y -qq certbot
fi
certbot --version

BACKUP=""
if [ -f "$LINK" ] || [ -f "$CONF" ]; then
    BACKUP="$(mktemp)"
    if [ -f "$CONF" ]; then cp -a "$CONF" "$BACKUP"; fi
fi

cleanup_on_fail() {
    rc=$?
    if [ "$rc" -ne 0 ]; then
        echo "FAILED rc=$rc，恢复 nginx 配置"
        if [ -n "$BACKUP" ] && [ -s "$BACKUP" ]; then
            cp -a "$BACKUP" "$CONF"
            ln -sfn "$CONF" "$LINK"
        else
            rm -f "$LINK" "$CONF"
        fi
        nginx -t && systemctl reload nginx || true
    fi
    rm -f "$BACKUP" /tmp/nova_domain_probe.html
    exit "$rc"
}
trap cleanup_on_fail EXIT

echo "── 第一阶段：HTTP vhost（ACME 验证）────────"
install -m 644 "$SRC/novaxingsha.http.conf" "$CONF"
ln -sfn "$CONF" "$LINK"
nginx -t
systemctl reload nginx

echo "── 申请证书（Let's Encrypt）─────────────────"
certbot certonly --webroot -w /var/www/html \
    -d "$DOMAIN" -d "$WWW" \
    --email "$EMAIL" --agree-tos --no-eff-email \
    --keep-until-expiring --non-interactive

echo "── 第二阶段：HTTPS vhost ───────────────────"
install -m 644 "$SRC/novaxingsha.conf" "$CONF"
nginx -t
systemctl reload nginx

echo "── 续期 hook ───────────────────────────────"
mkdir -p /etc/letsencrypt/renewal-hooks/deploy
cat > /etc/letsencrypt/renewal-hooks/deploy/reload-nginx.sh <<'HOOK'
#!/bin/sh
systemctl reload nginx
HOOK
chmod 755 /etc/letsencrypt/renewal-hooks/deploy/reload-nginx.sh
if systemctl list-timers --all 2>/dev/null | grep -q certbot; then
    echo "certbot timer: OK"
else
    echo "WARN: 未发现 certbot timer，请检查 systemctl status certbot.timer"
fi

echo "── 校验 ────────────────────────────────────"
# reload 是优雅重载：旧 worker 会短暂继续用旧配置（没有域名 vhost 时回落到自签证书）。
# 所以这里要等新 worker 接管后再判定，否则会误报「self-signed certificate」并把配置回滚。
ok=""
for i in $(seq 1 15); do
    if curl -fsS --max-time 10 "https://$DOMAIN/api/health" >/dev/null 2>&1; then ok=1; break; fi
    sleep 1
done
if [ -z "$ok" ]; then
    echo "HTTPS 校验失败（15 秒内未生效）："
    curl -v --max-time 10 "https://$DOMAIN/api/health" 2>&1 | tail -n 20 || true
    exit 1
fi
curl -fsS --max-time 10 "https://$DOMAIN/api/health"
echo
curl -fsS --max-time 10 "https://$WWW/api/health" >/dev/null && echo "www: OK"
rm -rf "$SRC"
echo "DOMAIN_NGINX_OK https://$DOMAIN"
'@
    $bash = $bash -replace "`r`n", "`n"
    $bash | & ssh $SshTarget "bash -s -- '$Domain' '$WwwDomain' '$Email' '$check'"
    if ($LASTEXITCODE -ne 0) { throw "远端执行失败（exit $LASTEXITCODE）" }
}
finally {
    if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

if ($CheckOnly) {
    Write-Host '预检通过（未改动服务器配置）。' -ForegroundColor Green
} else {
    Write-Host "完成：https://$Domain" -ForegroundColor Green
}
