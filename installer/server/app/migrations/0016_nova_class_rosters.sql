-- 0016：校级班级花名册（每校每班一份，同班各科老师共享；班主任为唯一写权限）
CREATE TABLE IF NOT EXISTS nova_class_rosters (
    org_code   TEXT NOT NULL,
    class_id   TEXT NOT NULL,
    version    INTEGER NOT NULL DEFAULT 0,
    term       TEXT NOT NULL DEFAULT '',
    students   TEXT NOT NULL DEFAULT '[]',
    updated_by INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NOT NULL DEFAULT '',
    PRIMARY KEY(org_code, class_id)
)
