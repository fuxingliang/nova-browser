-- 成绩场次补「年级」：老师按 学校 / 年级 / 科目 / 班级 管理成绩与看板。
ALTER TABLE nova_exams ADD COLUMN grade TEXT NOT NULL DEFAULT '';
