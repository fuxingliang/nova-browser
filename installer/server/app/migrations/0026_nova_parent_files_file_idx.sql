CREATE INDEX IF NOT EXISTS idx_nova_parent_files_file
    ON nova_parent_files(org_code, owner_user_no, file_id, active)
