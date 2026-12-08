CREATE TABLE IF NOT EXISTS nova_llm_profiles (
    user_no INTEGER PRIMARY KEY,
    payload TEXT NOT NULL,
    updated_at TEXT NOT NULL
)
