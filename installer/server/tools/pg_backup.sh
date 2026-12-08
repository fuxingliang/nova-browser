#!/usr/bin/env bash
# Nova 校园服务器 · PostgreSQL 每日备份
# 安装位置：/usr/local/bin/nova-pg-backup.sh（由 root 的 cron 调用）
# 用法：nova-pg-backup.sh [保留天数]
set -euo pipefail

DB="${NOVA_PG_DB:-yunxiang}"
OWNER="${NOVA_PG_OWNER:-yunxiang}"
DIR="${NOVA_PG_BACKUP_DIR:-/opt/yunxiang/backup/pg}"
KEEP_DAYS="${1:-${NOVA_PG_KEEP_DAYS:-14}}"
TS="$(date +%F_%H%M%S)"
OUT="$DIR/${DB}-${TS}.dump"

mkdir -p "$DIR"
chown "$OWNER" "$DIR"
chmod 700 "$DIR"

# 以服务账号执行，走本地 socket 的 peer 认证
runuser -u "$OWNER" -- pg_dump --format=custom --no-owner --no-privileges --dbname="$DB" --file="$OUT"
chmod 600 "$OUT"

# 完整性检查：能被 pg_restore 读出目录即视为可用
pg_restore --list "$OUT" > /dev/null

# 清理过期备份
find "$DIR" -type f -name "${DB}-*.dump" -mtime +"$KEEP_DAYS" -delete

echo "$(date -Is) OK ${OUT} $(stat -c %s "$OUT") bytes"
