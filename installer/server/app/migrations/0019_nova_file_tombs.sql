-- 删除墓碑：某台电脑删掉的课件路径记在这里，其它电脑同步时据此把本地那份也删掉（移进回收站），
-- 否则多台电脑之间会「这边删了、那边又传上来」，永远删不干净。
CREATE TABLE IF NOT EXISTS nova_file_tombs (
    user_no INTEGER NOT NULL,
    path TEXT NOT NULL,
    sha256 TEXT NOT NULL DEFAULT '',
    deleted_at TEXT NOT NULL DEFAULT '',
    PRIMARY KEY (user_no, path)
);
