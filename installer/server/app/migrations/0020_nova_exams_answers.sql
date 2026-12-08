-- 家长端「参考答案」：整份答案（含解答题演算过程）由老师上传成绩时一并带上，
-- 存成 JSON 数组 [{no,kind,max,answer}]；空串 = 这场不向家长展示答案。
ALTER TABLE nova_exams ADD COLUMN answers TEXT NOT NULL DEFAULT ''
