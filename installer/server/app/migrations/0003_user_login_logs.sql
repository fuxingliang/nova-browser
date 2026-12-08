-- 0003 账号安全：登录 / 激活 / 打开浏览器 记录（IP、登录地点、设备、时间）。
-- 只追加不修改；管理端按用户查看最近记录，用于异常登录排查。
-- 地点由服务端按 IP 解析；内网地址显示为「内网」。
CREATE TABLE IF NOT EXISTS user_login_logs (
    id BIGSERIAL PRIMARY KEY,
    user_no INTEGER NOT NULL,
    event TEXT NOT NULL,
    ip TEXT NOT NULL DEFAULT '',
    location TEXT NOT NULL DEFAULT '',
    device_id TEXT NOT NULL DEFAULT '',
    user_agent TEXT NOT NULL DEFAULT '',
    created_at TEXT NOT NULL
);
