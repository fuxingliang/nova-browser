#!/usr/bin/env bash
# Nova 校园服务器 · 服务器端每日巡检
#
# 安装位置：/usr/local/bin/nova-daily-check.sh（由 scripts/deploy-server.ps1 上传）
# 定时：/etc/cron.d/nova-daily-check（每天 07:40，服务器本地时间）
# 产出：/opt/yunxiang/site/ops/status.json + index.html（https://<域名>/ops/）
#       日志追加到 /var/log/nova-daily-check.log
# 退出码：0 = 没有 FAIL（允许 WARN）；1 = 有 FAIL
#
# 为什么放在服务器上跑：Trae 的本地定时任务需要电脑开机，服务器端 cron 不依赖本机。

set -uo pipefail
umask 022

DOMAIN="${NOVA_DOMAIN:-www.novaxingsha.com}"
OPS_DIR="${NOVA_OPS_DIR:-/opt/yunxiang/site/ops}"
BACKUP_DIR="${NOVA_BACKUP_DIR:-/opt/yunxiang/backup/pg}"
SERVICES="${NOVA_SERVICES:-nginx yunxiang-install}"
CERT_WARN_DAYS="${NOVA_CERT_WARN_DAYS:-21}"
DISK_WARN_PCT="${NOVA_DISK_WARN_PCT:-85}"
BACKUP_WARN_HOURS="${NOVA_BACKUP_WARN_HOURS:-36}"
OPS_OWNER="${NOVA_OPS_OWNER:-yunxiang:yunxiang}"
LOG_FILE="${NOVA_CHECK_LOG:-/var/log/nova-daily-check.log}"

ROWS=()
OK_COUNT=0
WARN_COUNT=0
FAIL_COUNT=0

ok()   { ROWS+=("OK"$'\t'"$1"$'\t'"$2");   OK_COUNT=$((OK_COUNT + 1)); }
warn() { ROWS+=("WARN"$'\t'"$1"$'\t'"$2"); WARN_COUNT=$((WARN_COUNT + 1)); }
fail() { ROWS+=("FAIL"$'\t'"$1"$'\t'"$2"); FAIL_COUNT=$((FAIL_COUNT + 1)); }

py_field() { python3 -c "$1" 2>/dev/null; }

check_health() {
    local body parsed state schema release
    if ! body=$(curl -fsS --max-time 12 "https://${DOMAIN}/api/health?t=$(date +%s)" 2>/dev/null); then
        fail "接口健康" "请求失败：https://${DOMAIN}/api/health"
        return
    fi
    parsed=$(printf '%s' "$body" | py_field 'import json,sys
d=json.load(sys.stdin)
print("ok" if d.get("ok") and d.get("db") else "bad", d.get("schema",""), d.get("release",""), sep="\t")')
    if [ -z "$parsed" ]; then
        fail "接口健康" "返回不是合法 JSON"
        return
    fi
    IFS=$'\t' read -r state schema release <<<"$parsed"
    if [ "$state" = "ok" ]; then
        ok "接口健康" "ok（schema=${schema}，release=${release}）"
    else
        fail "接口健康" "ok/db 为 false（schema=${schema}，release=${release}）"
    fi
}

check_cert() {
    local end ts days date_str
    end=$(echo | timeout 12 openssl s_client -servername "$DOMAIN" -connect "${DOMAIN}:443" 2>/dev/null \
        | openssl x509 -noout -enddate 2>/dev/null | sed -n 's/^notAfter=//p')
    if [ -z "$end" ]; then
        fail "TLS 证书" "无法读取证书（${DOMAIN}:443 连接失败）"
        return
    fi
    ts=$(date -d "$end" +%s 2>/dev/null || true)
    if [ -z "$ts" ]; then
        fail "TLS 证书" "无法解析到期时间：$end"
        return
    fi
    days=$(( (ts - $(date +%s)) / 86400 ))
    date_str=$(date -d "$end" +%Y-%m-%d 2>/dev/null || echo "$end")
    if [ "$days" -lt 0 ]; then
        fail "TLS 证书" "已过期（到期 $date_str）"
    elif [ "$days" -lt "$CERT_WARN_DAYS" ]; then
        warn "TLS 证书" "剩 ${days} 天（到期 $date_str）"
    else
        ok "TLS 证书" "剩 ${days} 天（到期 $date_str）"
    fi
}

check_update() {
    local body fields ver pub
    if ! body=$(curl -fsS --max-time 12 "https://${DOMAIN}/api/nova/update?current=0.0.0&t=$(date +%s)" 2>/dev/null); then
        warn "更新通道" "请求失败：https://${DOMAIN}/api/nova/update"
        return
    fi
    fields=$(printf '%s' "$body" | py_field 'import json,sys
d=json.load(sys.stdin)
print(d.get("version",""), d.get("published_at",""), sep="\t")')
    if [ -z "$fields" ]; then
        warn "更新通道" "返回不是合法 JSON"
        return
    fi
    IFS=$'\t' read -r ver pub <<<"$fields"
    if [ -n "$ver" ]; then
        ok "更新通道" "最新 ${ver}（${pub}）"
    else
        warn "更新通道" "返回缺少 version"
    fi
}

check_home() {
    local code
    code=$(curl -sS -o /dev/null -w '%{http_code}' --max-time 12 "https://${DOMAIN}/" 2>/dev/null)
    if [ "$code" = "200" ]; then
        ok "官网首页" "HTTP 200"
    else
        warn "官网首页" "HTTP ${code:-无响应}"
    fi
}

check_disk() {
    local line pct used total human
    line=$(df -P / | awk 'NR==2 {print $5" "$3" "$2}')
    pct=${line%% *}
    read -r _ used total <<<"$line"
    pct=${pct%\%}
    human=$(awk -v u="${used:-0}" -v t="${total:-0}" 'BEGIN{printf "%.1fGB / %.1fGB", u/1048576, t/1048576}')
    if [ "${pct:-100}" -ge "$DISK_WARN_PCT" ]; then
        warn "磁盘 /" "已用 ${pct}%（${human}）"
    else
        ok "磁盘 /" "已用 ${pct}%（${human}）"
    fi
}

check_backup() {
    local newest ts path age name
    newest=$(find "$BACKUP_DIR" -type f -name '*.dump' -printf '%T@ %p\n' 2>/dev/null | sort -n | tail -1)
    if [ -z "$newest" ]; then
        warn "数据库备份" "未找到备份文件（${BACKUP_DIR}）"
        return
    fi
    ts=${newest%% *}
    path=${newest#* }
    name=$(basename "$path")
    age=$(awk -v t="$ts" -v n="$(date +%s)" 'BEGIN{printf "%.1f", (n - t) / 3600}')
    if awk -v a="$age" -v l="$BACKUP_WARN_HOURS" 'BEGIN{exit !(a > l)}'; then
        warn "数据库备份" "已 ${age} 小时未更新（${name}）"
    else
        ok "数据库备份" "${age} 小时前（${name}）"
    fi
}

check_services() {
    local s state bad=""
    for s in $SERVICES; do
        state=$(systemctl is-active "$s" 2>/dev/null || true)
        [ "$state" = "active" ] || bad="${bad} ${s}(${state:-未知})"
    done
    if [ -n "$bad" ]; then
        fail "服务状态" "未运行：${bad# }"
    else
        ok "服务状态" "${SERVICES} 运行中"
    fi
}

check_enabled() {
    local s state bad=""
    for s in $SERVICES; do
        state=$(systemctl is-enabled "$s" 2>/dev/null || true)
        [ "$state" = "enabled" ] || bad="${bad} ${s}(${state:-未知})"
    done
    if [ -n "$bad" ]; then
        warn "开机自启" "未设为开机自启：${bad# }"
    else
        ok "开机自启" "${SERVICES} 均已 enabled"
    fi
}

check_renew_timer() {
    local state
    state=$(systemctl is-active certbot.timer 2>/dev/null || true)
    if [ "$state" = "active" ]; then
        ok "证书自动续期" "certbot.timer active"
    else
        warn "证书自动续期" "certbot.timer ${state:-未知}"
    fi
}

render() {
    mkdir -p "$OPS_DIR" 2>/dev/null || true
    local rows_file
    rows_file=$(mktemp)
    printf '%s\n' "${ROWS[@]}" > "$rows_file"
    python3 - "$DOMAIN" "$OPS_DIR" "$rows_file" <<'PY'
import datetime
import html
import json
import os
import sys
import tempfile

domain, ops_dir, rows_file = sys.argv[1], sys.argv[2], sys.argv[3]

rows = []
with open(rows_file, encoding="utf-8") as fh:
    for line in fh:
        line = line.rstrip("\n")
        if not line:
            continue
        parts = line.split("\t")
        if len(parts) < 3:
            continue
        rows.append({"status": parts[0], "item": parts[1], "detail": parts[2]})

ok_n = sum(1 for r in rows if r["status"] == "OK")
warn_n = sum(1 for r in rows if r["status"] == "WARN")
fail_n = sum(1 for r in rows if r["status"] == "FAIL")
now = datetime.datetime.now().astimezone()

if fail_n:
    headline, tone = "需要处理", "#c0392b"
elif warn_n:
    headline, tone = "有需要注意的项目", "#b7791f"
else:
    headline, tone = "全部正常", "#1e8449"

payload = {
    "ok": ok_n,
    "warn": warn_n,
    "fail": fail_n,
    "headline": headline,
    "domain": domain,
    "generated_at": now.isoformat(timespec="seconds"),
    "items": rows,
}

label = {"OK": "正常", "WARN": "注意", "FAIL": "异常"}
color = {"OK": "#1e8449", "WARN": "#b7791f", "FAIL": "#c0392b"}

body = "\n".join(
    '      <tr><td style="color:%s;font-weight:600;white-space:nowrap">%s</td>'
    '<td style="white-space:nowrap">%s</td><td>%s</td></tr>'
    % (color[r["status"]], label[r["status"]], html.escape(r["item"]), html.escape(r["detail"]))
    for r in rows
)

page = """<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<meta name="robots" content="noindex,nofollow">
<title>Nova 服务器状态</title>
<style>
body{{margin:0;padding:24px 16px;font:15px/1.6 -apple-system,BlinkMacSystemFont,"Segoe UI","PingFang SC","Microsoft YaHei",sans-serif;background:#f6f7f9;color:#1f2329}}
main{{max-width:760px;margin:0 auto;background:#fff;border-radius:12px;padding:20px 22px;box-shadow:0 1px 3px rgba(0,0,0,.08)}}
h1{{font-size:18px;margin:0 0 4px}}
.summary{{color:{tone};font-weight:600;margin:0 0 2px}}
.meta{{color:#8a919e;font-size:13px;margin:0 0 16px}}
table{{border-collapse:collapse;width:100%}}
th,td{{text-align:left;padding:8px 10px;border-bottom:1px solid #eceef1;vertical-align:top}}
th{{font-size:13px;color:#8a919e;font-weight:500}}
tr:last-child td{{border-bottom:none}}
footer{{color:#a0a6b0;font-size:12px;margin-top:16px}}
</style>
</head>
<body>
<main>
  <h1>Nova 服务器每日巡检</h1>
  <p class="summary">{headline}</p>
  <p class="meta">{domain} · 生成于 {gen} · 正常 {ok_n} / 注意 {warn_n} / 异常 {fail_n}</p>
  <table>
    <thead><tr><th>状态</th><th>检查项</th><th>详情</th></tr></thead>
    <tbody>
{body}
    </tbody>
  </table>
  <footer>由服务器端 cron 每天 07:40 自动生成（/usr/local/bin/nova-daily-check.sh）。</footer>
</main>
</body>
</html>
""".format(headline=headline, tone=tone, domain=html.escape(domain),
           gen=now.strftime("%Y-%m-%d %H:%M"), ok_n=ok_n, warn_n=warn_n,
           fail_n=fail_n, body=body)

def write_atomic(path, text):
    fd, tmp = tempfile.mkstemp(dir=os.path.dirname(path), prefix=".tmp-")
    with os.fdopen(fd, "w", encoding="utf-8") as fh:
        fh.write(text)
    os.chmod(tmp, 0o644)
    os.replace(tmp, path)

write_atomic(os.path.join(ops_dir, "status.json"),
             json.dumps(payload, ensure_ascii=False, indent=2) + "\n")
write_atomic(os.path.join(ops_dir, "index.html"), page)

print("%s %s %s" % (ok_n, warn_n, fail_n))
PY
    rm -f "$rows_file"
}

check_health
check_cert
check_update
check_home
check_disk
check_backup
check_services
check_enabled
check_renew_timer

render || true

if [ -e "$OPS_DIR/status.json" ] && [ -n "$OPS_OWNER" ] && [ "$(id -u)" = "0" ]; then
    chown "$OPS_OWNER" "$OPS_DIR/status.json" "$OPS_DIR/index.html" 2>/dev/null || true
    chmod 644 "$OPS_DIR/status.json" "$OPS_DIR/index.html" 2>/dev/null || true
fi

if [ "$FAIL_COUNT" -gt 0 ]; then
    summary="FAIL"
elif [ "$WARN_COUNT" -gt 0 ]; then
    summary="WARN"
else
    summary="OK"
fi

line="$(date '+%F %T') ${summary} ok=${OK_COUNT} warn=${WARN_COUNT} fail=${FAIL_COUNT}"
if [ "$(id -u)" = "0" ]; then
    printf '%s\n' "$line" >> "$LOG_FILE" 2>/dev/null || true
fi
printf '%s\n' "$line"

[ "$FAIL_COUNT" -eq 0 ] || exit 1
exit 0
