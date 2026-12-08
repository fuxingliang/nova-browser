-- 板书「云端题图」：拍照 / 截图用过的题目图，云端只留最近 30 张（超出自动淘汰，见 board_images._KEEP）。
-- 图片文件放在 NOVA_BOARD_DIR（默认 /opt/yunxiang/data/board/<user_no>/<image_id>.jpg）。
CREATE TABLE IF NOT EXISTS nova_board_images (
    user_no INTEGER NOT NULL,
    image_id TEXT NOT NULL,
    kind TEXT NOT NULL DEFAULT '',
    width INTEGER NOT NULL DEFAULT 0,
    height INTEGER NOT NULL DEFAULT 0,
    bytes INTEGER NOT NULL DEFAULT 0,
    created_at TEXT NOT NULL DEFAULT '',
    PRIMARY KEY (user_no, image_id)
);
