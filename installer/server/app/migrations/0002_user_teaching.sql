-- 0002 教师任教信息：年级 + 科目 多行（同一位老师可跨年级、跨科目任教）
-- 学校不单独存字段：账号激活时绑定 organizations（user_orgs.org_code），学校名从那里取，避免两份数据不一致。
CREATE TABLE IF NOT EXISTS user_teaching (
    user_no INTEGER NOT NULL,
    grade TEXT NOT NULL,
    subject TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT '',
    PRIMARY KEY(user_no, grade, subject)
);
