-- 0015：按学生所属学校回填历史家长绑定的学校归属（找不到的保持空，不影响绑定关系）
UPDATE nova_parent_students
SET org_code = COALESCE(
    (SELECT s.org_code FROM nova_org_students s WHERE s.student_key = nova_parent_students.student_key),
    ''
)
WHERE COALESCE(org_code, '') = ''
