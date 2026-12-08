-- 板书「云端习题」：老师在「＋题目」里识别 / 粘贴的题目，云端只留最近 30 道。
-- 题目本身是带 LaTeX 的纯文本（body），不存图片；图片走 nova_board_images。
CREATE TABLE IF NOT EXISTS nova_board_questions (
    user_no INTEGER NOT NULL,
    qid TEXT NOT NULL,
    body TEXT NOT NULL DEFAULT '',
    created_at TEXT NOT NULL DEFAULT '',
    PRIMARY KEY (user_no, qid)
);
