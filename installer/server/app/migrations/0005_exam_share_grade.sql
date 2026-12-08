-- 共享考试补「年级」：便于按 学校 / 年级 / 科目 归档与筛选。
-- 老数据留空（界面显示为「未填年级」），不影响已有共享。
ALTER TABLE nova_exam_shares ADD COLUMN grade TEXT NOT NULL DEFAULT '';
