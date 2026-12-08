CREATE TABLE IF NOT EXISTS nova_class_teachers (
    org_code TEXT NOT NULL,
    class_id TEXT NOT NULL,
    grade TEXT NOT NULL DEFAULT '',
    class_name TEXT NOT NULL DEFAULT '',
    user_no INTEGER NOT NULL,
    subject TEXT NOT NULL DEFAULT '',
    granted_by INTEGER NOT NULL DEFAULT 0,
    created_at TEXT NOT NULL DEFAULT '',
    PRIMARY KEY(org_code, class_id, user_no, subject)
)
