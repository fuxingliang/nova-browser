# Nova 校园版：账号登录 + 阅卷权限门禁 — 实施计划

> 状态：**待评审**（尚未动手）
> 目标：把 Nova 浏览器发放给学校老师使用，浏览器内「**整个教学平台**」「**云端收藏同步**」与「**AI 阅卷**」**仅对已登录的合法授权用户开放**；未登录/未授权者仍可正常使用浏览器的基础功能。
> 参考：另一模型给出的《自研浏览器授权与账号系统架构设计文档》。本计划**采纳其业务模型**，但在技术选型上做了修订（见第 2 节），并**优先复用腾讯云上已有的账号服务**。
>
> **2026-10-25 授权范围调整**：原范围只把「AI 阅卷」「云端收藏同步」列入门禁，教学平台其余模块未登录也能打开；现**把整个教学平台纳入登录门禁**（教学 ▾ 菜单、教学工作台及其全部模块），浏览器基础功能仍不拦截。

---

## 0. 需求与范围

| 场景 | 期望行为 |
| --- | --- |
| 未登录 / 未注册 | 浏览器基本功能全部可用（多标签、手势、广告过滤、截图录屏、阅读模式、翻译…）；**不可用**「教学平台」（含讲题 / 整课课件、教案、练习单、课堂讲评、课件库、课堂工具、白板、成绩、题库、错题、作业、名单、资源嗅探）、「云端收藏同步」与「AI 阅卷」 |
| 合法授权用户登录 | 上述功能可用 |
| 授权到期 | 拦截并弹出「续期页」，输入续期码后恢复 |
| 账号来源 | **授权码 + 手机号 + 密码**（一码一户，无短信验证码，零短信成本） |
| 单位 | 如「长沙县一中」「一中泉塘」，不同单位可配置不同功能权限 |
| 管理 | 提供**独立 Web 管理页**：超管/学校管理员登录后批量发码、管用户与授权、按单位授权功能（见 4.7） |

**范围**：腾讯云后端改造 + Nova 客户端改造 + 部署运维。**不含**：短信通道、第三方登录、支付。

---

## 1. 现状盘点

### 1.1 Nova 客户端（现有）

- **目前没有任何账号/登录体系**：`settings.json`、`bookmarks.json`、`ntp-cards.json` 全在本机，凭据走 [SecretStore.cs](file:///g:/Nova/src/Nova.Browser/SecretStore.cs)（DPAPI）。
- **「云端记忆收藏的网址」= WebDAV 云同步**（坚果云）：把 设置 + 书签 + NTP 卡片打包成 `nova-backup.nova` 上传/下载。相关文件：[WebDavClient.cs](file:///g:/Nova/src/Nova.Browser/WebDavClient.cs)、[DataBackup.cs](file:///g:/Nova/src/Nova.Browser/DataBackup.cs)、[Bookmarks.cs](file:///g:/Nova/src/Nova.Browser/Bookmarks.cs)、[NtpCards.cs](file:///g:/Nova/src/Nova.Browser/NtpCards.cs)，入口在 [SettingsWindow.xaml.cs](file:///g:/Nova/src/Nova.Browser/SettingsWindow.xaml.cs#L649-L760)。
- **AI 阅卷**：[AutoMarkingService.cs](file:///g:/Nova/src/Nova.Browser/AutoMarkingService.cs) 循环「抓答题卡图 → 调大模型判分 → 填分提交」，模型端点由 [MarkingModelWindow.xaml.cs](file:///g:/Nova/src/Nova.Browser/MarkingModelWindow.xaml.cs) 手填，调用入口 [LlmClient.ChatWithImageAsync](file:///g:/Nova/src/Nova.Browser/LlmClient.cs#L270-L339)。

### 1.2 腾讯云已有服务（**可复用，本计划的基座**）

- 服务：systemd `yunxiang-install`；Python 单文件 `/opt/yunxiang/install_server.py`；SQLite `/opt/yunxiang/install.db`。
- 端口：`127.0.0.1:9001`（HTTP）+ `127.0.0.1:9002`（WebSocket）；Nginx `/api/`→9001、`/im/ws`→9002。
- **已有认证资产**：
  - `users(user_no PK, username UNIQUE, password_hash, salt, created_at, updated_at)`
  - `im_tokens(token, device_id, user_no, created_at, expires_at)` —— 不透明 token，有效期 7 天，登录时生成（`uuid4().hex`）
  - `meta(admin_token)` —— 管理员 token（`secrets.token_urlsafe(32)`）
  - `admin_audit_log` —— 审计日志
- **已有账号接口**：`POST /account/register`、`POST /account/login`；会话 `im/auth/handshake`（发 token）。
- **已有管理接口**：`/admin/member/*`、`/admin/user/update`（建/改用户，密码 8-64 且含字母+数字）、`/admin/user/renumber`、`/admin/audit/list`、房间管理等；并有配套管理端 GUI。
- **口令哈希现状**：`sha256(password + salt)`（自定义盐，无 KDF/迭代）—— **安全性不足，需升级**。

### 1.3 结论

以**扩展现有 Python/SQLite 服务**为主，新增少量表与接口；**不引入新的技术栈/数据库**。客户端新增账号模块并做功能门禁。

---

## 2. 关键设计决策（对建议稿的修订）

| 建议稿做法 | 本计划做法 | 理由 |
| --- | --- | --- |
| 新建 MySQL + 8 张表 | **复用现有 SQLite**，新增 5~6 张表 | 2C4G 机器、已有运维/备份/cron；避免双库双份维护 |
| JWT Token | **复用「不透明 token 存库」模式**（新增 `auth_tokens` 表） | 可即时撤销、无需管理签名密钥、贴合现有 `im_tokens` |
| Bcrypt 哈希 | **PBKDF2-HMAC-SHA256**（Python stdlib），加 `algo` 字段 | 零新依赖；现有 sha256 用户可平滑迁移（登录时升级） |
| `SELECT ... FOR UPDATE` | SQLite：`BEGIN IMMEDIATE` + 条件 `UPDATE ... WHERE status='UNUSED'` 校验 `changes()` | SQLite 无行级锁，此写法保证「一码一户」原子性 |
| 存储 `license_status` 字段 | **只存 `license_expire_at`，状态实时推导** | 避免脏状态与定时刷新任务 |
| 前隐藏按钮 + 后端校验接口 | **阅卷模型调用必须经服务端鉴权转发** | 这是唯一有效防线：不给 token 就调不到模型 |
| 云端收藏继续用 WebDAV（坚果云） | 新增**服务端按用户存储**；WebDAV 降级为可选 | 学校统一管控、可审计、老师零配置 |

---

## 3. 总体架构与数据流

```
                         ┌──────────────── 腾讯云 110.42.242.125 ────────────────┐
  Nova 客户端            │  Nginx :80/:443                                       │
  （学校各老师电脑）      │   /api/  ──►  127.0.0.1:9001  yunxiang-install (Python)│
  │                     │                    ├─ 账号/授权/续期/权限             │
  ├─ 登录/激活/续期 ─────┼──►                 ├─ 云端收藏存储（按 user_no）      │
  ├─ 云端收藏同步 ───────┼──►                 ├─ 阅卷请求鉴权转发 ──┐           │
  └─ AI 阅卷 ───────────┼──►                 └─ SQLite install.db   │           │
                         │   /im/ws ──► 127.0.0.1:9002（现有 IM，不动）          │
                         └──────────────────────────────────────────┼──────────┘
                                                                     ▼
                                    阅卷上游（二选一，服务端持有密钥/地址，老师不可见）
                                    A) 反向隧道 → 本机 RTX 5090 大模型（见 local-llm-cloud-relay.zh-CN.md）
                                    B) 云端 OpenAI 兼容视觉大模型 API
```

要点：
- **只有登录鉴权通过、且授权未过期**，服务端才会替客户端去调阅卷模型 / 读写云端收藏。
- token 存客户端（DPAPI 加密），随请求带 `Authorization: Bearer <token>`。

---

## 4. 后端设计（扩展现有 `install_server.py`）

### 4.1 数据模型（SQLite 新增表）

```sql
-- 单位
CREATE TABLE IF NOT EXISTS organizations (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    org_code    TEXT UNIQUE NOT NULL,        -- 如 YZQT / YZQT_TT
    org_name    TEXT NOT NULL,               -- 如 长沙县一中泉塘
    status      TEXT NOT NULL DEFAULT 'active',  -- active / disabled
    created_at  TEXT NOT NULL,
    updated_at  TEXT NOT NULL
);

-- 授权码（一码一户，用完即焚）
CREATE TABLE IF NOT EXISTS registration_codes (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    code        TEXT UNIQUE NOT NULL,        -- 如 YZQT-2026-8K3M9F2Q
    org_id      INTEGER NOT NULL,
    code_type   TEXT NOT NULL,               -- REGISTER / RENEWAL
    duration_days INTEGER NOT NULL DEFAULT 365,
    status      TEXT NOT NULL DEFAULT 'UNUSED', -- UNUSED / USED / DISABLED
    used_by_user_no INTEGER,
    used_at     TEXT NOT NULL DEFAULT '',
    expire_at   TEXT NOT NULL DEFAULT '',    -- 码本身有效期，空=永久
    batch_no    TEXT NOT NULL DEFAULT '',    -- 批次号，便于按批导出/作废
    created_at  TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_reg_codes_status ON registration_codes(status);
CREATE INDEX IF NOT EXISTS idx_reg_codes_org    ON registration_codes(org_id);

-- 用户 ↔ 单位 授权关系（到期时间）
CREATE TABLE IF NOT EXISTS user_orgs (
    id                INTEGER PRIMARY KEY AUTOINCREMENT,
    user_no           INTEGER NOT NULL,
    org_id            INTEGER NOT NULL,
    license_expire_at TEXT NOT NULL,          -- 授权到期时间（ISO）
    last_renew_at     TEXT NOT NULL DEFAULT '',
    created_at        TEXT NOT NULL,
    UNIQUE(user_no, org_id)
);

-- 功能字典与单位功能授权
CREATE TABLE IF NOT EXISTS features (
    code        TEXT PRIMARY KEY,            -- marking / cloud_sync
    name        TEXT NOT NULL,
    description TEXT NOT NULL DEFAULT ''
);
CREATE TABLE IF NOT EXISTS org_features (
    org_id       INTEGER NOT NULL,
    feature_code TEXT NOT NULL,
    enabled      INTEGER NOT NULL DEFAULT 1,
    PRIMARY KEY(org_id, feature_code)
);

-- 登录会话（老师端与管理员端共用；scope 区分）
CREATE TABLE IF NOT EXISTS auth_tokens (
    token      TEXT PRIMARY KEY,
    user_no    INTEGER NOT NULL,
    device_id  TEXT NOT NULL DEFAULT '',
    scope      TEXT NOT NULL DEFAULT 'user',   -- user / admin
    created_at TEXT NOT NULL,
    expires_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_auth_tokens_user ON auth_tokens(user_no);

-- 云端收藏（每用户一份）
CREATE TABLE IF NOT EXISTS cloud_backups (
    user_no    INTEGER PRIMARY KEY,
    payload    BLOB NOT NULL,                -- 加密的 nova-backup.nova（沿用现有 AES-256 加密）
    updated_at TEXT NOT NULL
);
```

> `users` 复用现有表；用 `_add_column` 平滑扩展：
> - `phone TEXT NOT NULL DEFAULT ''`（手机号登录用，非空值建唯一索引；首次激活时写入）
> - `role TEXT NOT NULL DEFAULT 'user'`（`user` / `admin` / `superadmin`，供 4.7 管理页使用）
> - `admin_org_id INTEGER NOT NULL DEFAULT 0`（0=超管可管全部单位；非 0=仅管该单位，做数据隔离）

### 4.2 接口契约（客户端经 Nginx `/api/` 访问）

| 方法 | 路径 | 入参 | 出参 | 鉴权 |
| --- | --- | --- | --- | --- |
| POST | `/api/auth/activate` | `phone, password, code, device_id` | `token, license_status, expire_at, org` | 无 |
| POST | `/api/auth/login` | `phone, password, device_id` | `token, license_status, expire_at, org` | 无 |
| GET | `/api/auth/info` | — | `user_no, phone, org, license_status, expire_at, features[]` | token |
| POST | `/api/auth/logout` | — | `ok` | token |
| POST | `/api/license/renew` | `code` | `expire_at, license_status` | token |
| GET | `/api/user/permissions` | — | `features[]` | token |
| GET | `/api/cloud/backup` | — | `payload`(二进制) | token |
| PUT | `/api/cloud/backup` | `payload`(二进制) | `updated_at` | token |
| POST | `/api/marking/v1/chat/completions` | OpenAI 兼容 body（含答题卡图） | 透传上游响应 | token + feature |

**统一错误码**（HTTP 200 + body `ok:false`，沿用现有风格）：

| code | 含义 | 客户端动作 |
| --- | --- | --- |
| 40100 | 未登录 / token 失效 | 清除本地 token，弹登录页 |
| 40301 | 授权已过期 | 弹续期页（全屏覆盖） |
| 40302 | 无该功能权限 | 提示「该功能未对本单位开放」 |
| 40400 | 授权码无效或不可用 | 统一文案（不区分「已用/不存在/单位不符」，防枚举） |
| 42900 | 频率过高 | 退避重试 |

### 4.3 鉴权与权限校验（中间件）

1. 取 `Authorization: Bearer <token>` → 查 `auth_tokens` → 得 `user_no`，校验 `expires_at > now`。
2. 查 `user_orgs.license_expire_at`：`> now` 则 `ACTIVE`，否则 `EXPIRED`。
3. `GET /api/user/permissions` / `/api/marking/*` 再查 `org_features` 是否 `enabled`。
4. **前端隐藏按钮仅为体验**；所有受保护接口**每次**做上述校验（关键：阅卷、云端收藏）。

### 4.4 「一码一户」的并发安全（SQLite 写法）

```python
with sqlite3.connect(db_path) as conn:
    conn.execute("PRAGMA busy_timeout=5000;")
    conn.execute("BEGIN IMMEDIATE;")            # 立即取写锁，防并发抢码
    cur = conn.execute(
        "UPDATE registration_codes SET status='USED', used_by_user_no=?, used_at=? "
        "WHERE code=? AND status='UNUSED' "
        "  AND (expire_at='' OR expire_at > ?)",
        (user_no, now_iso(), code, now_iso()),
    )
    if cur.rowcount != 1:                       # 0 行 = 已被用/不存在/已过期
        conn.rollback()
        return {"ok": False, "code": 40400}
    # 同事务内：写 user_orgs（存在则按「未过期则累加、已过期则从现在起算」更新）
    conn.commit()
```

### 4.5 安全

- **口令哈希升级**：新口令用 `hashlib.pbkdf2_hmac('sha256', pwd, salt, 210_000)`，`users` 增加 `algo` 字段（`sha256`/`pbkdf2`）；登录时若判定为旧 `sha256` 且校验通过，则**就地升级**为 pbkdf2；比较用 `hmac.compare_digest`（防时序）。
- **错误脱敏**：授权码相关一律返回 `40400`「授权码无效或不可用」。
- **限流**：Nginx `limit_req_zone` 对 `/api/auth/*`、`/api/license/*` 限速，防口令/授权码爆破与遍历。
- **审计**：发码、激活、续期、登出、阅卷调用 写 `admin_audit_log`。
- **全链路 HTTPS**：见第 8 节（token 与答题卡图绝不明文过公网）。

### 4.6 管理端接口（admin API）

沿用现有 `X-Admin-Token` / `?token=` 鉴权与 `admin_audit_log` 审计；**新增管理员会话鉴权**（见 4.7），与静态 `admin_token`（超级令牌，保留兼容）并存。外部路径统一为 `/api/admin/*`（Nginx 剥掉 `/api/` 后由 9001 处理）。

- **单位**：`GET /api/admin/org/list`、`POST /api/admin/org/create|update`（启停、改资料）
- **授权码**：
  - `POST /api/admin/code/generate`（`org_id, code_type, duration_days, count, batch_no, expire_at`）→ 批量生成，返回码表
  - `GET  /api/admin/code/list`（过滤 `org_id/batch_no/status`）
  - `POST /api/admin/code/disable`（按码/按批次作废）
  - `GET  /api/admin/code/export`（CSV，可打印成码卡）
- **用户/授权**：`GET /api/admin/user/list`、`GET /api/admin/user/license`、`POST /api/admin/user/reset_password`、`POST /api/admin/user/disable`、`POST /api/admin/user/set_license`（改到期时间/手动续期）
- **功能授权**：`POST /api/admin/feature/grant`（`org_id, feature_code, enabled`）
- **统计与审计**：`GET /api/admin/stats`（各单位用户数、到期分布、激活/续期/阅卷次数）、`GET /api/admin/audit/list`（现有）

### 4.7 管理端 Web 页面（独立管理员页面）✅ 结论：需要

现有管理端只有一个 Python 桌面 GUI（`admin_stats_gui.py`）和静态 `admin_token`，不适合学校场景。**建议新增独立的 Web 管理页**：教务处用浏览器即可访问、零安装、可多人协作。

**形态与部署**
- 纯静态单页（HTML+CSS+JS）放 `/opt/yunxiang/admin/`，Nginx 托管：`location /admin/ { alias /opt/yunxiang/admin/; }`；数据全部走 `/api/admin/*`。
- 安全加固：管理页建议放**独立子域**或做 **IP 白名单**（学校出口 IP）+ 限流，与面向老师的接口隔离。

**管理员身份（关键：不要用静态 admin_token）**
- `users` 的 `role` 列区分 `user` / `admin` / `superadmin`；`admin_org_id` 决定管理范围（0=全部，非 0=本单位）。
- 管理员登录：用户名/手机号 + 密码 → 校验 `role ∈ {admin, superadmin}` → 签发**管理员会话 token**（存 `auth_tokens`，加 `scope='admin'`）。
- admin API 鉴权链：静态 `admin_token`（超管，保留兼容）→ 否则校验 `auth_tokens` 中 `scope='admin'` 且未过期 → 再按 `admin_org_id` 做**数据范围隔离**（学校管理员只能看/管本单位的数据，越权返回 403）。

**页面功能（建议 6 个一级 Tab）**
1. **总览**：用户总数、本月新增、7 天内到期、已过期、阅卷次数；单位到期分布。
2. **单位管理**：增删改查单位、启停、查看各单位功能授权。
3. **授权码**：选单位 → 选类型（注册/续期）→ 填天数/数量/批次 → **批量生成**；列表（状态/使用者/批次）；**作废**；**导出 CSV / 打印**。
4. **用户管理**：列表（按单位/授权状态/关键字）；详情（手机号、单位、到期时间）；**重置密码、禁用、手动改/续授权**。
5. **功能授权**：按单位勾选 `marking` / `cloud_sync` 等。
6. **审计日志**：过滤动作/操作人/时间（复用 `/api/admin/audit/list`）。

**与现有桌面 GUI 的关系**：`admin_stats_gui.py` 可作过渡，Web 管理页上线后弃用；两者共用同一套 admin API，后端只实现一次。

**发码流程（页面内）**：选单位 → 选类型（注册/续期）→ 填天数 → 生成数量 → 导出可打印码表。

---

## 5. 阅卷模型访问的落地方式（服务端持有上游，二选一/可切换）

服务端只对外暴露 `/api/marking/v1/chat/completions`，**上游地址与密钥放在服务端配置**（老师零配置、也拿不到密钥）：

- **方案 A（推荐，成本最低）**：腾讯云 → SSH 反向隧道 → 本机 RTX 5090 本地大模型。完全复用 [local-llm-cloud-relay.zh-CN.md](file:///g:/Nova/docs/local-llm-cloud-relay.zh-CN.md) 的隧道 + 网关方案，只是入口从 Nginx `location` 改为先过 9001 的鉴权转发。约束：本机需常开、模型需加载、单路串行会排队。
- **方案 B（免运维本机）**：腾讯云 → 云端 OpenAI 兼容视觉大模型 API（如智谱 GLM-4V 系，选带免费额度的）。服务端持 Key、按单位配额/限流。

上游相关 Nginx 参数（无论 A/B，转发大图都需）：`client_max_body_size 32m`、`proxy_read_timeout 600s`。

---

## 6. Nova 客户端改造

### 6.1 新增账号模块
- `AuthSession`（单例）：持有 `token / user_no / phone / org / licenseStatus / expireAt / features`，暴露 `LoginStateChanged` 事件；token 经 [SecretStore.cs](file:///g:/Nova/src/Nova.Browser/SecretStore.cs)（DPAPI）保存，不落明文。
- `AuthClient`：用 `HttpClient` 封装第 4.2 节接口；统一处理错误码（40100→登录、40301→续期、40302→无权限）。

### 6.2 新增窗口
- `LoginWindow`：两个 Tab「登录」「激活（首次）」；字段=手机号+密码（激活再加授权码+确认密码）。
- `LicenseRenewWindow`：续期码输入 + 剩余天数展示。
- 主窗 [MainWindow.xaml.cs](file:///g:/Nova/src/Nova.Browser/MainWindow.xaml.cs)：菜单/标题区显示当前用户与授权状态；退出登录入口。

### 6.3 功能门禁（要登录/授权才能用的功能）
| 功能 | 门禁 |
| --- | --- |
| **整个教学平台**（教学 ▾ 菜单、教学工作台及其全部卡片） | **登录**（未登录先弹登录；取消则不打开） |
| AI 阅卷（`AutoMarkingWindow`） | 登录 **且** 单位已授权 `marking` |
| 云端收藏同步（`SettingsWindow` 云同步按钮） | 登录（是否再要 feature 待确认） |
| 其余（浏览、标签、手势、广告过滤、截图录屏、阅读、翻译、下载…） | **不拦截** |

拦截点：菜单项 `Click` 前判断 + 窗口构造前判断；教学平台统一走 `TeachingGate.EnsureLogin`（[TeachingWorkbenchWindow.xaml.cs](file:///g:/Nova/src/Nova.Browser/TeachingWorkbenchWindow.xaml.cs)），主窗「教学 ▾」与工作台卡片两处入口都会拦；**并以服务端校验为准**（前端只是提前拦）。

### 6.4 阅卷的门禁方式（每位老师自备云端大模型）
> 决策：**每位老师自行购买/配置云端大模型（自己的地址 + Key）**，浏览器沿用现有「管理模型…」与 DPAPI 密钥存储，不强制走学校共享 Key。
- 因此**不做阅卷请求转发**：门禁放在「开始阅卷」前的服务端核验——已登录 + 授权未过期 + 单位已开放 `marking`；不满足则弹登录/续期/提示，且**不产生任何模型请求**。
- [AutoMarkingWindow.xaml.cs](file:///g:/Nova/src/Nova.Browser/AutoMarkingWindow.xaml.cs)：`StartButton_Click` 前调 `CampusAuth.RefreshAsync()` 核验；[MainWindow.xaml.cs](file:///g:/Nova/src/Nova.Browser/MainWindow.xaml.cs)：工具栏阅卷入口同样先核验。
- 服务端 `/api/marking/v1/chat/completions`（P3）**保留为可选**：若将来某校想用学校统一 Key、不向教师机下发密钥，可直接启用，无需再改客户端结构。
- 说明：老师自备 Key 时，模型调用发生在客户端，服务端无法在调用瞬间拦截；门禁是「配合度的软约束 + 用前服务端核验」，这是该模式固有的边界。

### 6.5 云端收藏改走服务端
- 新增 `CloudClient`：`GET/PUT /api/cloud/backup`，直接把现有 `nova-backup.nova`（已是 AES-256 加密）整包上传/下载，复用 [DataBackup.cs](file:///g:/Nova/src/Nova.Browser/DataBackup.cs) 的加解密。
- [SettingsWindow.xaml.cs](file:///g:/Nova/src/Nova.Browser/SettingsWindow.xaml.cs)：云同步入口默认指向学校服务端；保留「WebDAV（坚果云）」作为可选模式。
- 未登录点云同步 → 弹登录。

### 6.6 客户端状态机
| 本地状态 | 触发 | 行为 |
| --- | --- | --- |
| 无 token / token 失效 | 启动或请求返回 40100 | 静默停留；用到门禁功能时弹登录页 |
| 有 token，`ACTIVE` | `/api/auth/info` | 放行 features 内功能 |
| 有 token，`EXPIRED` | 登录后 / 请求返回 40301 | 全屏覆盖续期页；续期成功后刷新 |
| 无 feature 权限 | 请求返回 40302 | 提示「未对本单位开放」 |
| 网络不可达 | 任意请求超时 | 不影响浏览；门禁功能提示稍后再试 |

### 6.7 未登录体验
启动**不强制登录**，直接进入浏览器主界面（满足「不登录也能用基础功能」）。
点「教学 ▾」或任何教学平台入口时弹出登录窗；取消登录则菜单不展开、窗口不打开，浏览器本身不受影响。

---

## 7. 分阶段实施步骤（含验收）

| 阶段 | 内容 | 交付物 | 验收 |
| --- | --- | --- | --- |
| **P0 准备** | SSH 登服务器，备份 `install.db` 与 Nginx 配置；确认 admin_token | 备份文件 | `curl /api/health` 正常 |
| **P1 后端账号+授权码** | 建表；`/api/auth/activate|login|info|logout`、`/api/license/renew`、`/api/user/permissions`；口令哈希升级；限流 | 接口可测 | 授权码激活→登录→查权限→续期 全链路通过；重复用码返回 40400 |
| **P2 后端云端收藏** | `/api/cloud/backup` GET/PUT（按用户） | 接口可测 | 同一用户不同设备可拉回同一份书签 |
| **P3 后端阅卷转发** | `/api/marking/v1/chat/completions`；接入上游（先 A 或 B） | 转发可用 | 带合法 token 能判分；无 token/过期返回 40100/40301 |
| **P4 管理端（Web 管理页）** | 4.6 admin 接口 + 4.7 独立管理页（管理员登录、单位、发码、用户、功能授权、审计、统计） | 管理页可访问 | 管理员登录 → 建单位 → 批量发码 → 导出 CSV；能重置用户密码、改授权到期 |
| **P5 客户端账号模块** | `AuthSession`/`AuthClient`/`LoginWindow`/`LicenseRenewWindow`；主窗状态显示 | 可登录 | 登录后主窗显示用户与状态；重启保持登录 |
| **P6 客户端门禁** | 阅卷、云同步 的入口拦截 | 门禁生效 | 未登录点击 → 弹登录；登录后放行 |
| **P7 阅卷门禁核验** | 阅卷前服务端核验（老师自备模型，不改端点） | 阅卷受门禁 | 未登录/过期/无功能 → 弹登录或续期，且不发模型请求 |
| **P8 云端收藏改走服务端** | CloudClient + 设置页切换 | 同步走服务端 | 上传/恢复经学校服务器 |
| **P9 上线加固** | HTTPS（域名+certbot）、限流、审计核对、压测、异地备份 | 上线 | 全链路 HTTPS；限流生效；备份可回滚 |

> 建议 P1–P4 先在服务器上小步验证（curl），再动客户端（P5 起）。

---

## 8. 部署与运维

- **Nginx**：在现有 `server{}` 内**新增** `location`，不动 `/api/`、`/im/ws` 既有规则：
  ```nginx
  # 限流区（http{} 层）
  limit_req_zone $binary_remote_addr zone=nova_auth:10m rate=10r/m;

  # server{} 内：账号接口限流
  location /api/auth/    { limit_req zone=nova_auth burst=5 nodelay; proxy_pass http://127.0.0.1:9001/; proxy_set_header Host $host; }
  location /api/license/ { limit_req zone=nova_auth burst=5 nodelay; proxy_pass http://127.0.0.1:9001/; proxy_set_header Host $host; }

  # 阅卷大图 + 慢推理
  location /api/marking/ { client_max_body_size 32m; proxy_read_timeout 600s; proxy_send_timeout 600s;
                           proxy_pass http://127.0.0.1:9001/; proxy_set_header Host $host; proxy_http_version 1.1; }

  # 独立管理页（静态）；其数据走既有 /api/ → /api/admin/*，无需新增反代
  location /admin/ { alias /opt/yunxiang/admin/; index index.html; }
  ```
  > 注意 `proxy_pass` 结尾斜杠语义（`/api/x/` → 9001 收到 `/x/`），与现有配置保持一致。
- **隧道保活（方案 A）**：autossh 或 Windows 计划任务 + `ServerAliveInterval 30` / `ExitOnForwardFailure yes`；关掉本机睡眠。
- **备份**：现有 cron 每天备份 `install.db` 与 Nginx 配置；新增表后自动纳入；建议再加异地备份（scp 到本机）。
- **HTTPS**：需域名解析到 110.42.242.125 后用 `certbot --nginx`；无域名则暂无法签发证书（token/图片明文风险，见风险表）。
- **应用更新通道（安装版）**：复用服务端**已有**的 `/update/file/<rel>` 静态下载（`manifests/…`、`blobs/…` 走同一接口），并**新增 Nova 专用元数据槽位**——该服务器上共享的 `update_latest` 已被另一个应用（`YunXiangMingli`）占用，故 Nova 用独立键，二者互不干扰：
  - **服务端补丁**（幂等追加，自动备份）：用 [patch_install_server.py](file:///g:/Nova/installer/server/patch_install_server.py) 打进 `/opt/yunxiang/install_server.py`：
    ```bash
    python patch_install_server.py /opt/yunxiang/install_server.py
    systemctl restart yunxiang-install
    ```
    新增 `GET /api/nova/update?current=<ver>`（**需登录会话**，`Authorization: Bearer <token>`）：读 Nova 专用键 `nova_update_*`，返回发布信息 + `min_supported` + `mandatory`；**只验 token、不卡授权到期**（保证到期用户也能升级修复）。新增 `POST /api/admin/nova/update/set_latest`（`X-Admin-Token`）只写 `nova_update_*`；**不改动共享的 `update_latest` / `/admin/update/set_latest`**（避免影响另一应用的更新指针）。
  - **安装包目录**：`/opt/yunxiang/yx_update/`（服务端 `YX_UPDATE_DIR` 或该默认值）；文件经 `/api/update/file/<文件名>` 下载，**无需改 Nginx**。
  - **客户端**：设置 → 关于 → 「检查更新」；**启动时静默检查**（仅已登录）；当前版本低于 `min_supported` 则**强制升级**。下载后校验 SHA-256 → 静默运行 `NovaSetup-<版本>.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART`，安装保留 `data` 目录（安装器已被 `CloseApplications=yes` 接管）。
  - **发布流水线**：
    ```powershell
    .\scripts\build-installer.ps1 -Notes "本版修复…"     # 取版本→发布目录版→编译→生成 dist\update.json
    .\scripts\publish-update.ps1 -SshTarget root@110.42.242.125 -AdminToken <令牌> [-MinSupported 1.0.0]
    ```
  - **版本号单一来源**：`src/Nova.Browser/Nova.Browser.csproj` 的 `<Version>`；安装脚本 [NovaSetup.iss](file:///g:/Nova/installer/NovaSetup.iss) 用 `/DAppVersion=` 注入，产物 `NovaSetup-<版本>.exe`。
  - **带宽**：全量包 55–100MB，2C4G 出口有限，几十人规模够用；规模化再上 COS/CDN。
  - **增量更新（已实现）：清单 + 内容寻址 blob（通用，与旧版本无关）**
    - 构建：`build-installer.ps1` 产出 `dist\manifests\<版本>.json`（path→sha256）与 `dist\blobs\<sha256>`（内容寻址，跨版本去重、只存一份）；`publish-update.ps1` 上传清单与**新增** blob（本地 `dist\blobs\.uploaded.txt` 去重、tar 批量）。**服务端零改动**——复用现有 `/api/update/file/` 静态接口（`manifests/…`、`blobs/…`）。
    - 客户端 [UpdateService.cs](file:///g:/Nova/src/Nova.Browser/UpdateService.cs)：优先 `PlanAsync`（拉目标版本清单 → 逐文件比对本地 SHA-256 → 只下缺失/变更的 blob；升级时按"旧清单有、新清单无"删除多余文件）→ `ApplyAsync`（下到暂存并校验 → 落地器 `apply-update.cmd` 覆盖 → **重启 Nova**）。**任意旧版本都能一步到最新**，无 `base_version` 概念。失败依次回退：latest-1 补丁 → 全量安装包。
    - **「验证并修复」（Steam 式完整性检查）**：关于页按钮——用**当前版本**清单逐一比对本地文件，缺失/损坏的从 blob 重下覆盖（不删任何文件），修好即重启。
    - 收尾行为：全量静默安装后**也会自动重启 Nova**（[NovaSetup.iss](file:///g:/Nova/installer/NovaSetup.iss) 的 `[Run]` 不加 `skipifsilent`）；增量更新不更新注册表，故启动时按 `InstallLocation` 定位卸载项、把「应用和功能」里的版本号同步为当前版本（[UpdateService.SyncUninstallDisplayVersion](file:///g:/Nova/src/Nova.Browser/UpdateService.cs)）。
    - 日常改功能的增量约 1–3MB（实测 1.0.0→1.0.1：**1.57MB / 4 个文件**）。
    - （兼容保留）旧的 latest-1 补丁：`build-patch.ps1 -From <版本>` 产出 `NovaPatch-*.zip` 并在服务端登记 `patch_*`；仅在清单不可用时兜底。
  - 完整发版/更新步骤见 → [Nova 发布与更新 · 操作手册](file:///g:/Nova/docs/nova-update-release.zh-CN.md)。

---

## 9. 测试与验收清单

- [ ] 未登录：浏览/标签/手势/广告过滤/截图录屏/阅读/翻译/下载 全部正常。
- [ ] 未登录：点「教学 ▾」→ 弹登录，取消后菜单不展开；从工作台卡片进入任一模块同样先弹登录。
- [ ] 未登录：点「AI 阅卷」「云同步」→ 弹登录，不产生任何模型请求。
- [ ] 授权码激活：成功建号并自动登录；同一码二次使用 → 40400。
- [ ] 登录：正确/错误口令；错误口令不区分用户是否存在（防枚举）。
- [ ] 权限：`active` 单位可阅卷；未授权单位的 token 调阅卷 → 40302。
- [ ] 到期：把 `license_expire_at` 置为过去 → 登录后弹续期页；续期成功后恢复。
- [ ] 续期叠加：未过期续期在旧到期日累加；已过期从现在起算。
- [ ] 阅卷：带 token 判分成功；无 token/伪造 token → 40100；过期 → 40301。
- [ ] 云同步：A 设备上传，B 设备（同账号）恢复一致。
- [ ] 并发：多请求同时抢同一授权码，只有 1 个成功。
- [ ] 管理页：管理员登录成功；学校管理员只能管本单位（越权访问其他单位 → 403）。
- [ ] 管理页：批量发码并导出 CSV；用其中一个码完成激活；作废后可正常拒绝。
- [ ] 管理页：重置用户密码后新密码可登录；改授权到期后老师端状态随之变化。
- [ ] 管理页安全：未登录访问 `/admin/` 或 `/api/admin/*` → 401；非管理员 token → 401。
- [ ] 审计：发码/激活/续期/阅卷 均有日志。
- [ ] 断网：不影响浏览；门禁功能有明确提示而非崩溃。
- [ ] 更新：未登录点「检查更新」→ 提示先登录；已登录 → 返回最新版本信息。
- [ ] 更新：有新版本 → 下载并静默安装成功，重装后版本号更新、`data` 目录与设置保留。
- [ ] 更新：`min_supported` 高于当前版本 → 启动时强制升级（不可「稍后」）；过期授权用户仍可拿到更新。
- [ ] 更新：`/api/nova/update` 无 token/伪造 token → `invalid_token`；SHA-256 不匹配 → 明确报错且不安装。
- [ ] 增量更新（清单+blob）：任意旧版本 → 只下载变更文件（几 MB）→ 落地后版本更新、旧版本多余文件被删、`data` 保留；清单/网络失败 → 自动回退补丁或全量安装。
- [ ] 验证并修复：手工破坏/删除安装目录里的文件 → 关于页「验证并修复」能检出并复原（不删数据）。
- [ ] 更新收尾：全量静默安装后 Nova 自动重启；更新完成后「Windows 应用和功能」与「关于页」显示的版本一致。

---

## 10. 风险与约束

| 风险 | 说明 | 缓解 |
| --- | --- | --- |
| 无域名 → 无 HTTPS | certbot 不支持裸 IP；否则 token 与答题卡图明文过公网 | 尽快上域名；否则限流+强口令，风险自负 |
| 服务器 2C4G 无 GPU | 只能中转，不能承载模型 | 阅卷走方案 A/B |
| 单路串行（方案 A） | 预设 `maxNumSeqs: 1`，多老师会排队 | 调大并发（吃显存）或改方案 B |
| 口令哈希历史包袱 | 现有 `sha256+salt` 弱 | 登录时升级为 PBKDF2；`compare_digest` 比较 |
| 隧道单点 | 本机重启/断网/休眠即断 | 保活 + 监控 |
| 一码多设备 | 现有 `im_handshake` 登录会踢掉旧 token | 浏览器用独立 `auth_tokens`，是否允许多设备待定 |
| 授权码被转卖/共用 | 「一码一户」= 一账号，但账号可多人共享 | 可加设备数限制/风控（后续） |

---

## 11. 待确认事项

1. **域名与 HTTPS**：是否已有域名可解析到 110.42.242.125？（决定 token/图片是否明文）
2. **阅卷上游**：走方案 A（本机 5090 隧道）还是方案 B（云端 API）？若 A，本机能否长期开机？
3. **多设备**：同一老师能否同时在多台电脑登录？（决定 `auth_tokens` 是否单会话）
4. **云同步权限**：云端收藏同步仅需「登录」，还是也需单位 feature 授权？
5. **单位与命名**：首批有哪些单位、`org_code` 怎么定？功能是否除 `marking`/`cloud_sync` 外还有预留？
6. **发码方式**：由你/管理员用脚本批量发，还是需要学校自助的管理界面？
7. **忘记密码**：无短信时如何找回？（建议：由管理员重置，复用现有 `/admin/user/update` 改密）
8. **账号体系关系**：学校账号是否要与现有 IM 账号体系共用 `users` 表（推荐共用，手机号=username/phone）？
9. **管理员分级**：是否需要「超管（你）+ 学校管理员（仅管本单位）」两级？各校管理员账号如何创建（由超管在管理页添加）？
10. **管理页访问限制**：是否用独立子域，或按学校出口 IP 做白名单？

---

## 附：证据与相关文件

| 结论 | 位置 |
| --- | --- |
| 现有账号表/口令哈希/登录发 token | `G:\pycharmFiles\...\yun_pc\install_server.py`（users/im_tokens/im_handshake/account_login） |
| 管理端接口 | `G:\pycharmFiles\...\yun_pc\ADMIN_API.md` |
| 多账号隔离设计 | `G:\pycharmFiles\...\yun_pc\MULTI_ACCOUNT_DESIGN.md` |
| 服务器运维（Nginx/备份/HTTPS） | `G:\pycharmFiles\...\yun_pc\腾讯云服务器.md` |
| 本地大模型云中转（阅卷上游方案 A） | [local-llm-cloud-relay.zh-CN.md](file:///g:/Nova/docs/local-llm-cloud-relay.zh-CN.md) |
| 客户端云同步/阅卷现有实现 | [WebDavClient.cs](file:///g:/Nova/src/Nova.Browser/WebDavClient.cs) · [DataBackup.cs](file:///g:/Nova/src/Nova.Browser/DataBackup.cs) · [AutoMarkingService.cs](file:///g:/Nova/src/Nova.Browser/AutoMarkingService.cs) · [LlmClient.cs](file:///g:/Nova/src/Nova.Browser/LlmClient.cs) |
| 服务端**已有**更新机制（共享，Nova 不占用） | `install_server.py` 的 `update_latest` / `admin_set_update_latest` / 路由 `/update/latest`、`/update/file/<rel>`（该服务器上被 `YunXiangMingli` 使用，故 Nova 改用独立键 `nova_update_*`） |
| Nova 更新通道实现 | 服务端补丁 [patch_install_server.py](file:///g:/Nova/installer/server/patch_install_server.py) · 客户端 [UpdateService.cs](file:///g:/Nova/src/Nova.Browser/UpdateService.cs) · [UpdateWindow.xaml](file:///g:/Nova/src/Nova.Browser/UpdateWindow.xaml) · 发布 [build-installer.ps1](file:///g:/Nova/scripts/build-installer.ps1) / [publish-update.ps1](file:///g:/Nova/scripts/publish-update.ps1) |

---

> 变更记录：
> - 2026-10-14 补充「应用更新通道」：复用服务端已有更新机制，新增 `/api/nova/update` 鉴权接口与 `min_supported` 强制升级；客户端接入检查/下载/校验/静默安装与启动静默检查；版本号单一来源 + 发布/上传脚本。见第 8 节。
> - 2026-10-14 更新：新增「清单 + 内容寻址 blob」增量与「验证并修复」；发现服务器共享槽位 `update_latest` 被 `YunXiangMingli` 占用，故 Nova 改用**专用元数据键 `nova_update_*`**（读 `GET /api/nova/update`、写 `POST /api/admin/nova/update/set_latest`），互不影响；1.0.0→1.0.1 端到端实测通过。
