-- 0013：绑定码存明文，支持"重开窗口/补打条子"复用同一张码
-- 0013 之前的旧码只有摘要、没有明文，无法回溯，按不可复用处理（到期自然淘汰）。
ALTER TABLE nova_bind_codes ADD COLUMN code TEXT NOT NULL DEFAULT ''
