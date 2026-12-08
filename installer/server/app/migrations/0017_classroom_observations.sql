-- 0017：课堂观察（点名后的表扬 / 待改进 / 违纪），班主任与家长按周月查看
-- 索引由 core/tables.py 的 ensure_tables 一并创建（迁移只允许单条语句）
CREATE TABLE IF NOT EXISTS nova_classroom_observations (
    obs_id          TEXT PRIMARY KEY,
    org_code        TEXT NOT NULL DEFAULT '',
    class_id        TEXT NOT NULL DEFAULT '',
    class_name      TEXT NOT NULL DEFAULT '',
    student_no      TEXT NOT NULL DEFAULT '',
    student_name    TEXT NOT NULL DEFAULT '',
    kind            TEXT NOT NULL DEFAULT 'praise',
    tag             TEXT NOT NULL DEFAULT '',
    note            TEXT NOT NULL DEFAULT '',
    subject         TEXT NOT NULL DEFAULT '',
    teacher_user_no INTEGER NOT NULL DEFAULT 0,
    teacher_name    TEXT NOT NULL DEFAULT '',
    lesson_id       TEXT NOT NULL DEFAULT '',
    at              TEXT NOT NULL DEFAULT '',
    created_at      TEXT NOT NULL DEFAULT ''
)
