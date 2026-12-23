-- 家长可见课件：分享身份从「内容指纹 + 班级」改为「文件 file_id + 班级」，
-- 老师更新课件（内容变了、甚至改名）后，同一条分享会自动指向新版本，不会出现新旧两条。
ALTER TABLE nova_parent_files ADD COLUMN file_id TEXT NOT NULL DEFAULT ''
