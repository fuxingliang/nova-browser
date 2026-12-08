-- 0004 登录设备标记：老师可在手机端把某台电脑标为「个人电脑 / 公共电脑」。
-- 与 auth_tokens 分开存：会话会随登录/下线被替换，标记要长期保留。
CREATE TABLE IF NOT EXISTS user_devices (
    user_no INTEGER NOT NULL,
    device_id TEXT NOT NULL,
    label TEXT NOT NULL DEFAULT '',
    updated_at TEXT NOT NULL,
    PRIMARY KEY(user_no, device_id)
);
