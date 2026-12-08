#!/usr/bin/env bash
# Nova 校园服务器 · 课件文件 + 数据库转储，每日打包备份
# 安装位置：/usr/local/bin/nova-backup.sh（由 root 的 cron 调用，默认 03:40）
# 用法：nova-backup.sh [保留天数]
#
# 产物：$NOVA_BACKUP_DIR/nova-YYYY-MM-DD_HHMMSS.tar.gz
#   files/        ← 课件、共享文件原件（保持目录结构）
#   db/           ← 当天最新的 PostgreSQL 转储（与 files 同包，恢复时是一套）
#   MANIFEST.txt  ← 生成时间、文件数、字节数，便于核对
#
# 恢复：tar -xzf nova-*.tar.gz -C /tmp/r && cp -a /tmp/r/files/. /opt/yunxiang/data/files/
#       pg_restore --dbname=yunxiang --clean /tmp/r/db/xxx.dump
set -euo pipefail

SRC="${NOVA_FILES_DIR:-/opt/yunxiang/data/files}"
DIR="${NOVA_BACKUP_DIR:-/opt/yunxiang/backup/nova}"
PG_DIR="${NOVA_PG_BACKUP_DIR:-/opt/yunxiang/backup/pg}"
KEEP_DAYS="${1:-${NOVA_BACKUP_KEEP_DAYS:-14}}"
TS="$(date +%F_%H%M%S)"
OUT="$DIR/nova-$TS.tar.gz"

STAGE="$(mktemp -d /tmp/nova-backup.XXXXXX)"
trap 'rm -rf "$STAGE"' EXIT

mkdir -p "$DIR" "$STAGE/files"
chmod 700 "$DIR"

# 磁盘余量守卫：不足 2GB 就停下，避免备份把服务器写满
AVAIL_KB="$(df -Pk "$DIR" | awk 'NR==2 {print $4}')"
if [ "$AVAIL_KB" -lt 2097152 ]; then
    echo "$(date -Is) ABORT 磁盘可用空间不足 2GB（${AVAIL_KB}KB），跳过本次备份" >&2
    exit 13
fi

# 1) 课件原件：优先硬链接（同一文件系统内秒级完成，不占额外空间），失败再实体复制
if [ -d "$SRC" ]; then
    cp -al "$SRC/." "$STAGE/files/" 2>/dev/null || cp -a "$SRC/." "$STAGE/files/"
fi
FILE_COUNT="$(find "$STAGE/files" -type f | wc -l)"
FILE_BYTES="$(du -sb "$STAGE/files" | cut -f1)"

# 2) 当天最新的数据库转储
PG_DUMP="$(ls -1t "$PG_DIR"/*.dump 2>/dev/null | head -n1 || true)"
if [ -n "$PG_DUMP" ]; then
    mkdir -p "$STAGE/db"
    cp -a "$PG_DUMP" "$STAGE/db/"
fi

# 3) 清单
{
    echo "created=$(date -Is)"
    echo "files_dir=$SRC"
    echo "file_count=$FILE_COUNT"
    echo "file_bytes=$FILE_BYTES"
    echo "pg_dump=${PG_DUMP:-none}"
} > "$STAGE/MANIFEST.txt"

tar -C "$STAGE" -czf "$OUT.tmp" .
mv -f "$OUT.tmp" "$OUT"
chmod 600 "$OUT"

# 完整性检查：整包能被完整解压列出，且包内文件数不少于源目录，才算备份成功
ENTRIES="$(tar -tzf "$OUT" | grep -c '^\./files/' || true)"
if [ "$ENTRIES" -lt "$FILE_COUNT" ]; then
    rm -f "$OUT"
    echo "$(date -Is) FAIL 包内文件数不符（${ENTRIES} < ${FILE_COUNT}）" >&2
    exit 14
fi

# 清理过期备份
find "$DIR" -maxdepth 1 -type f -name 'nova-*.tar.gz' -mtime +"$KEEP_DAYS" -delete

echo "$(date -Is) OK ${OUT} $(stat -c %s "$OUT") bytes files=${FILE_COUNT} src=${FILE_BYTES}B keep=${KEEP_DAYS}d"
