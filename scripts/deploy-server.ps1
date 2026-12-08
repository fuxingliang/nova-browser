# Nova 校园服务器 · 可回滚部署（release 目录 + current 软链 + 健康检查）
#
# 做什么：
#   1) 本地 py_compile 检查 installer\server\app\install_server.py
#   2) 打包上传到 /opt/yunxiang/releases/<时间戳>/
#   3) 原子切换 /opt/yunxiang/current -> 新 release
#   4) 首次部署时把 systemd 的 ExecStart 指到 current/install_server.py
#   5) 重启服务并轮询 /health；失败自动切回上一个 release
#   6) 只保留最近 N 个 release
#
# 用法：
#   .\scripts\deploy-server.ps1 -SshTarget root@110.42.242.125
#   .\scripts\deploy-server.ps1 -SshTarget root@110.42.242.125 -KeepReleases 8
#   .\scripts\deploy-server.ps1 -SshTarget root@110.42.242.125 -Rollback   # 切回上一个 release
#
# 说明：脚本不改业务代码；/health 由 install_server.py 提供（含数据库探测、release 号）。

param(
    [Parameter(Mandatory = $true)][string]$SshTarget,
    [string]$Service = 'yunxiang-install',
    [string]$RemoteRoot = '/opt/yunxiang',
    [int]$KeepReleases = 5,
    [int]$HealthTimeoutSec = 20,
    [switch]$Rollback
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)

if ($Rollback) {
    $bash = @'
set -euo pipefail
ROOT="$1"; SERVICE="$2"; TIMEOUT="$3"
CUR="$(readlink -f "$ROOT/current" 2>/dev/null || true)"
[ -n "$CUR" ] || { echo "NO_CURRENT"; exit 11; }

PREV=""
FALLBACK=""
while read -r d; do
    d="${d%/}"
    [ "$d" = "$CUR" ] && continue
    [ -f "$d/install_server.py" ] || continue
    case "$(basename "$d")" in
        *-prev) [ -n "$FALLBACK" ] || FALLBACK="$d"; continue ;;
    esac
    PREV="$d"
    break
done < <(ls -1dt "$ROOT"/releases/*/ 2>/dev/null)
[ -n "$PREV" ] || PREV="$FALLBACK"
[ -n "$PREV" ] || { echo "NO_PREV"; exit 12; }

echo "ROLLBACK $CUR -> $PREV"
ln -sfnT "$PREV" "$ROOT/current"
systemctl restart "$SERVICE"

OK=0
DEADLINE=$(( $(date +%s) + TIMEOUT ))
while [ "$(date +%s)" -lt "$DEADLINE" ]; do
    if curl -fsS --max-time 2 "http://127.0.0.1:9001/health" > /tmp/nova_health.json 2>/dev/null; then
        OK=1
        break
    fi
    sleep 0.5
done

# 冒烟：除 health 外，再确认版本接口和更新接口真的可用（失败同样触发回滚）
if [ "$OK" = "1" ] && ! curl -fsS --max-time 3 "http://127.0.0.1:9001/version" > /dev/null 2>&1; then
    echo "SMOKE_FAILED /version"
    OK=0
fi
if [ "$OK" = "1" ] && ! curl -fsS --max-time 3 "http://127.0.0.1:9001/nova/update?current=0.0.0" | grep -qE '"ok":[[:space:]]*true'; then
    echo "SMOKE_FAILED /nova/update"
    OK=0
fi

if [ "$OK" != "1" ]; then
    echo "ROLLBACK_HEALTH_FAILED"
    journalctl -u "$SERVICE" -n 40 --no-pager || true
    echo "RESTORE $CUR"
    ln -sfnT "$CUR" "$ROOT/current"
    systemctl restart "$SERVICE"
    exit 20
fi

cat /tmp/nova_health.json; echo
echo "ROLLBACK_OK release=$(basename "$PREV")"
'@
    $bash = $bash -replace "`r`n", "`n"
    $bash | & ssh $SshTarget "bash -s -- '$RemoteRoot' '$Service' '$HealthTimeoutSec'"
    if ($LASTEXITCODE -ne 0) { throw "回滚失败（exit $LASTEXITCODE）" }
    return
}

$appDir = Join-Path $root 'installer\server\app'
$entry = Join-Path $appDir 'install_server.py'
if (-not (Test-Path $entry)) { throw "缺少服务器源码：$entry" }

Write-Host '本地语法检查…' -ForegroundColor DarkGray
& python -m py_compile $entry
if ($LASTEXITCODE -ne 0) { throw 'py_compile 失败，终止部署' }

Write-Host '本地冒烟测试…' -ForegroundColor DarkGray
& python (Join-Path $root 'installer\server\tests\smoke_local.py')
if ($LASTEXITCODE -ne 0) { throw '本地冒烟失败，终止部署' }

$release = Get-Date -Format 'yyyyMMdd-HHmmss'
$remoteDir = "$RemoteRoot/releases/$release"
$tarLocal = Join-Path $env:TEMP "nova-server-$release.tar"
$tarRemote = "/tmp/nova-server-$release.tar"

Write-Host "部署 $release → $SshTarget`:$remoteDir" -ForegroundColor Cyan

& tar -C $appDir --exclude=__pycache__ --exclude=*.pyc -cf $tarLocal .
if ($LASTEXITCODE -ne 0) { throw '本地打包失败' }

try {
    & ssh $SshTarget "mkdir -p '$remoteDir'"
    if ($LASTEXITCODE -ne 0) { throw '创建远端 release 目录失败' }

    & scp -q $tarLocal "${SshTarget}:${tarRemote}"
    if ($LASTEXITCODE -ne 0) { throw '上传 release 包失败' }

    $bash = @'
set -euo pipefail
ROOT="$1"; SERVICE="$2"; RELEASE="$3"; KEEP="$4"; TIMEOUT="$5"; TAR="$6"
REL="$ROOT/releases/$RELEASE"
ENTRY="$REL/install_server.py"

tar -C "$REL" -xf "$TAR"
rm -f "$TAR"
printf '%s\n' "$RELEASE" > "$REL/RELEASE"
[ -f "$ENTRY" ] || { echo "MISSING_ENTRY"; exit 10; }
python3 -m compileall -q "$REL" || { echo "COMPILE_FAILED"; exit 13; }

APP_USER="$(systemctl show -p User --value "$SERVICE" 2>/dev/null || true)"
[ -n "${APP_USER:-}" ] || APP_USER="yunxiang"
chown -R "$APP_USER:$APP_USER" "$REL"
chmod -R u=rwX,go=rX "$REL"

PREV=""
if [ -L "$ROOT/current" ]; then PREV="$(readlink -f "$ROOT/current")"; fi
if [ -z "$PREV" ]; then
    # 首次部署：把现在的单文件保留成一个可回滚的 release
    PREV="$ROOT/releases/${RELEASE}-prev"
    mkdir -p "$PREV"
    if [ -f "$ROOT/install_server.py" ] && [ ! -L "$ROOT/install_server.py" ]; then
        cp -a "$ROOT/install_server.py" "$PREV/install_server.py"
        printf '%s\n' "legacy-before-$RELEASE" > "$PREV/RELEASE"
        chown -R "$APP_USER:$APP_USER" "$PREV"
    fi
fi

ln -sfnT "releases/$RELEASE" "$ROOT/current"

UNIT="/etc/systemd/system/$SERVICE.service"
if [ -f "$UNIT" ] && ! grep -q "ExecStart=/usr/bin/python3 $ROOT/current/install_server.py" "$UNIT"; then
    cp -a "$UNIT" "$UNIT.bak-$RELEASE"
    sed -i "s#ExecStart=/usr/bin/python3 $ROOT/install_server.py#ExecStart=/usr/bin/python3 $ROOT/current/install_server.py#" "$UNIT"
    systemctl daemon-reload
fi

systemctl restart "$SERVICE"
OK=0
DEADLINE=$(( $(date +%s) + TIMEOUT ))
while [ "$(date +%s)" -lt "$DEADLINE" ]; do
    if curl -fsS --max-time 2 "http://127.0.0.1:9001/health" > /tmp/nova_health.json 2>/dev/null; then
        OK=1
        break
    fi
    sleep 0.5
done

# 冒烟：除 health 外，再确认版本接口和更新接口真的可用（失败同样触发回滚）
if [ "$OK" = "1" ] && ! curl -fsS --max-time 3 "http://127.0.0.1:9001/version" > /dev/null 2>&1; then
    echo "SMOKE_FAILED /version"
    OK=0
fi
if [ "$OK" = "1" ] && ! curl -fsS --max-time 3 "http://127.0.0.1:9001/nova/update?current=0.0.0" | grep -qE '"ok":[[:space:]]*true'; then
    echo "SMOKE_FAILED /nova/update"
    OK=0
fi

if [ "$OK" != "1" ]; then
    echo "HEALTH_FAILED"
    journalctl -u "$SERVICE" -n 40 --no-pager || true
    if [ -n "$PREV" ] && [ -f "$PREV/install_server.py" ]; then
        echo "ROLLBACK -> $PREV"
        ln -sfnT "$PREV" "$ROOT/current"
        systemctl restart "$SERVICE"
        sleep 2
        curl -sS --max-time 2 "http://127.0.0.1:9001/health" || true
        echo
    fi
    exit 20
fi

cat /tmp/nova_health.json; echo
if [ -f "$ROOT/install_server.py" ] && [ ! -L "$ROOT/install_server.py" ]; then
    mv "$ROOT/install_server.py" "$ROOT/install_server.py.legacy-$RELEASE"
fi

CUR="$(readlink -f "$ROOT/current")"
ls -1dt "$ROOT"/releases/*/ 2>/dev/null | tail -n +$((KEEP+1)) | while read -r d; do
    d="${d%/}"
    [ "$d" = "$CUR" ] && continue
    rm -rf "$d"
done

echo "DEPLOY_OK release=$RELEASE prev=$PREV"
'@
    $bash = $bash -replace "`r`n", "`n"
    $bash | & ssh $SshTarget "bash -s -- '$RemoteRoot' '$Service' '$release' '$KeepReleases' '$HealthTimeoutSec' '$tarRemote'"
    if ($LASTEXITCODE -ne 0) { throw "远端部署失败（exit $LASTEXITCODE）" }

    # 管理端静态页随服务端一起发布：否则只更新了 API，页面仍是旧版。
    # index.html / style.css / app.js 三个文件一起上传（管理台已拆分，仍为零依赖静态页）。
    $adminDir = Join-Path $root 'installer\server\admin'
    $adminIndex = Join-Path $adminDir 'index.html'
    if (Test-Path $adminIndex) {
        Write-Host '上传管理端页面…' -ForegroundColor DarkGray
        & ssh $SshTarget "mkdir -p '$RemoteRoot/admin'"
        foreach ($f in @('index.html', 'style.css', 'app.js', 'qrcode.min.js')) {
            $src = Join-Path $adminDir $f
            if (-not (Test-Path $src)) { continue }
            & scp -q $src "${SshTarget}:$RemoteRoot/admin/$f"
            if ($LASTEXITCODE -ne 0) { throw "上传管理端 $f 失败" }
            & ssh $SshTarget "chown yunxiang:yunxiang '$RemoteRoot/admin/$f'; chmod 644 '$RemoteRoot/admin/$f'"
        }
    }

    # 老师自助页（/t/，手机扫码登录页）：以前只存在于服务器，纳入发布避免被覆盖丢改动
    $teacherIndex = Join-Path $root 'installer\server\teacher\index.html'
    if (Test-Path $teacherIndex) {
        Write-Host '上传老师自助页…' -ForegroundColor DarkGray
        & ssh $SshTarget "mkdir -p '/opt/yunxiang/teacher'"
        & scp -q $teacherIndex "${SshTarget}:/opt/yunxiang/teacher/index.html"
        if ($LASTEXITCODE -ne 0) { throw '上传老师自助页失败' }
        & ssh $SshTarget "chown yunxiang:yunxiang '/opt/yunxiang/teacher/index.html'; chmod 644 '/opt/yunxiang/teacher/index.html'"
    }

    # 家长 H5（/p/）：以前只存在于服务器，纳入发布避免被覆盖丢改动
    $parentDir = Join-Path $root 'installer\server\parent'
    $parentIndex = Join-Path $parentDir 'index.html'
    if (Test-Path $parentIndex) {
        Write-Host '上传家长页…' -ForegroundColor DarkGray
        & ssh $SshTarget "mkdir -p '/opt/yunxiang/parent'"
        & scp -q $parentIndex "${SshTarget}:/opt/yunxiang/parent/index.html"
        if ($LASTEXITCODE -ne 0) { throw '上传家长页失败' }
        # 邀请家人二维码：本地生成，不依赖任何外网服务
        $parentQr = Join-Path $parentDir 'qrcode.min.js'
        if (Test-Path $parentQr) {
            & scp -q $parentQr "${SshTarget}:/opt/yunxiang/parent/qrcode.min.js"
            if ($LASTEXITCODE -ne 0) { throw '上传二维码脚本失败' }
            & ssh $SshTarget "chown yunxiang:yunxiang '/opt/yunxiang/parent/qrcode.min.js'; chmod 644 '/opt/yunxiang/parent/qrcode.min.js'"
        }
        & ssh $SshTarget "chown yunxiang:yunxiang '/opt/yunxiang/parent/index.html'; chmod 644 '/opt/yunxiang/parent/index.html'"
    }

    # 更新日志（单一来源）：客户端内嵌同一份 JSON，官网 /#updates 由 /api/nova/changelog 读取
    $changelog = Join-Path $root 'src\Nova.Browser\Changelog.json'
    if (Test-Path $changelog) {
        Write-Host '上传更新日志…' -ForegroundColor DarkGray
        & scp -q $changelog "${SshTarget}:/opt/yunxiang/changelog.json"
        if ($LASTEXITCODE -ne 0) { throw '上传更新日志失败' }
        & ssh $SshTarget "chown yunxiang:yunxiang '/opt/yunxiang/changelog.json'; chmod 644 '/opt/yunxiang/changelog.json'"
    }

    # 官网首页（/）随服务端一起发布（含 img 等静态资源）
    $siteDir = Join-Path $root 'installer\server\site'
    if (Test-Path $siteDir) {
        Write-Host '上传官网首页…' -ForegroundColor DarkGray
        & scp -q -r $siteDir "${SshTarget}:/opt/yunxiang/"
        if ($LASTEXITCODE -ne 0) { throw '上传官网首页失败' }
        & ssh $SshTarget "chown -R yunxiang:yunxiang '/opt/yunxiang/site'; find '/opt/yunxiang/site' -type d -exec chmod 755 {} +; find '/opt/yunxiang/site' -type f -exec chmod 644 {} +"
    }
    # 静态资源（课件外置公式库的第二兜底：/api/static/mathjax/tex-svg.js）
    $staticDir = Join-Path $root 'installer\server\static'
    if (Test-Path $staticDir) {
        Write-Host '上传静态资源（公式库）…' -ForegroundColor DarkGray
        & scp -q -r $staticDir "${SshTarget}:/opt/yunxiang/"
        if ($LASTEXITCODE -ne 0) { throw '上传静态资源失败' }
        & ssh $SshTarget "chown -R yunxiang:yunxiang '/opt/yunxiang/static'; find '/opt/yunxiang/static' -type d -exec chmod 755 {} +; find '/opt/yunxiang/static' -type f -exec chmod 644 {} +"
    }
    # 服务器端每日巡检（不依赖本机开机）：脚本装到 /usr/local/bin，cron 每天 07:40 跑一次
    $dailyCheck = Join-Path $root 'installer\server\tools\nova_daily_check.sh'
    if (Test-Path $dailyCheck) {
        Write-Host '安装服务器端每日巡检…' -ForegroundColor DarkGray
        & scp -q $dailyCheck "${SshTarget}:/usr/local/bin/nova-daily-check.sh"
        if ($LASTEXITCODE -ne 0) { throw '上传巡检脚本失败' }
        $cron = @'
set -euo pipefail
chmod 755 /usr/local/bin/nova-daily-check.sh
cat > /etc/cron.d/nova-daily-check <<'CRON'
SHELL=/bin/bash
PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
40 7 * * * root /usr/local/bin/nova-daily-check.sh >/dev/null 2>&1
CRON
chmod 644 /etc/cron.d/nova-daily-check
mkdir -p /opt/yunxiang/site/ops
chown yunxiang:yunxiang /opt/yunxiang/site/ops
/usr/local/bin/nova-daily-check.sh || true
tail -n 3 /var/log/nova-daily-check.log 2>/dev/null || true
'@
        $cron = $cron -replace "`r`n", "`n"
        $cron | & ssh $SshTarget 'bash -s'
        if ($LASTEXITCODE -ne 0) { throw '安装巡检 cron 失败' }
    }

    # 课件文件 + 数据库转储每日打包备份（本机副本，异地副本由本机 pull-server-backup.ps1 拉取）
    $backupScript = Join-Path $root 'installer\server\tools\nova_backup.sh'
    if (Test-Path $backupScript) {
        Write-Host '安装每日备份…' -ForegroundColor DarkGray
        & scp -q $backupScript "${SshTarget}:/usr/local/bin/nova-backup.sh"
        if ($LASTEXITCODE -ne 0) { throw '上传备份脚本失败' }
        $cron = @'
set -euo pipefail
chmod 755 /usr/local/bin/nova-backup.sh
mkdir -p /opt/yunxiang/backup/nova
chown yunxiang:yunxiang /opt/yunxiang/backup/nova
chmod 700 /opt/yunxiang/backup/nova
cat > /etc/cron.d/nova-backup <<'CRON'
SHELL=/bin/bash
PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
40 3 * * * root /usr/local/bin/nova-backup.sh >> /var/log/nova-backup.log 2>&1
CRON
chmod 644 /etc/cron.d/nova-backup
[ -f /opt/yunxiang/backup/nova/nova-*.tar.gz ] 2>/dev/null || /usr/local/bin/nova-backup.sh || true
tail -n 2 /var/log/nova-backup.log 2>/dev/null || true
'@
        $cron = $cron -replace "`r`n", "`n"
        $cron | & ssh $SshTarget "tr -d '\r' | bash -s"
        if ($LASTEXITCODE -ne 0) { throw '安装备份 cron 失败' }
    }
}
finally {
    if (Test-Path $tarLocal) { Remove-Item $tarLocal -Force -ErrorAction SilentlyContinue }
}

Write-Host "完成：http://127.0.0.1:9001/health（release $release）" -ForegroundColor Green
