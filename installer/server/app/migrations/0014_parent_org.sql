-- 0014：家长学校归属（绑定孩子时写入；历史数据在 0015 回填）
ALTER TABLE nova_parent_students ADD COLUMN org_code TEXT NOT NULL DEFAULT ''
