# Nova 校园服务器模块化施工计划

> 目标：在**不改变现有行为**的前提下，把 12k 行的 `install_server.py` 逐步拆成可维护的模块。
> 原则：一次只搬一个功能、每个 release 可回滚、先有测试再搬、绝不混改表结构。
> 本文是施工看板：方向变了先改这里，再改代码。

## 1. 现状基线

| 项目 | 现状 |
| --- | --- |
| 源码 | `installer/server/app/install_server.py`，12,299 行 / 约 506 KB |
| 基线 SHA256 | `608d31964475f5d86d75efc09515039f235fbf8061ea355d4f6e952cb5b7df95` |
| 生产 release | `20261018-153725` |
| HTTP | `ThreadingHTTPServer` + `BaseHTTPRequestHandler` |
| 路由 | `do_GET` 50 条 + `do_POST` 100 条，共 150 条条件（见 `docs/server-routes.zh-CN.md`） |
| 数据库 | PostgreSQL（生产），SQLite（本地/测试） |
| 部署 | `scripts/deploy-server.ps1`：release 目录 + `current` 软链 + 健康检查 + 自动回滚 |
| 健康检查 | `/health`（含 DB 探测）、`/version`、`/nova/update` 冒烟 |
| 测试 | `installer/server/tests/smoke_local.py`（临时 SQLite，5 项只读冒烟） |

## 2. 目标与非目标

**目标**
- 入口文件只保留：启动参数、HTTP server、路由分发、少量兼容兜底。
- 每个功能一个模块，鉴权/审计/数据库访问有统一入口。
- 新功能不再往 `install_server.py` 里堆 if/elif。
- 每次迁移都能用一条命令回滚。

**非目标（本阶段不做）**
- 不换框架（不引入 FastAPI/Flask）。
- 不拆微服务。
- 不在搬代码的同一个 release 里改表结构或改业务行为。
- 暂不动 IM WebSocket（风险最高，放最后）。

## 3. 施工原则

1. **行为不变**：迁移前后同一请求的响应体、状态码、日志、审计记录一致。
2. **一次一个功能**：一个 release 只搬一个模块，观察后再搬下一个。
3. **测试先行**：搬之前先有该功能的冒烟；没有测试就不搬。
4. **可回滚**：任何一步失败，`deploy-server.ps1 -Rollback` 能回到上一个 release。
5. **共享状态显式化**：禁止 `from install_server import *`；模块只依赖 `core/`。
6. **不混改**：代码迁移、表结构迁移、行为优化分成不同 release。

## 4. 目标目录结构

```
installer/server/app/
  install_server.py          # 启动引导：参数、连接池、管理员令牌、serve/main（约 165 行）
  http_server.py             # HTTP 服务层：Handler、静态/更新文件、健康检查
  core/
    __init__.py
    accounts.py              # 口令哈希、登录限流、授权码、token、重置码
    db.py                    # 连接池、SQLite/PG 适配
    auth.py                  # token / 权限 / 组织校验 / 静态管理员令牌
    common.py                # meta、审计、时间、版本比较
    migrations.py            # 迁移执行器
    routes.py                # 路由注册表
    runtime.py               # 宿主绑定
    tables.py                # 建表、补列、种子数据（ensure_tables）
  features/
    __init__.py
    auth.py                  # /auth/*、/license/renew、/user/*
    parent.py                # /parent/register、/parent/bind
    update.py                # /nova/update、/admin/nova/update/set_latest、旧版更新槽位
    exam_share.py            # /nova/exam/share/*
    rosters.py
    scores.py
    im.py                    # IM HTTP + WebSocket
    installs.py              # /install/*、/admin/install/*
    marking.py               # 阅卷中转 + /admin/marking/config
    admin.py                 # 管理端 HTTP 分发（只做路由分支）
    admin_accounts.py        # 管理端账号/组织/授权码/用户/功能位/统计/审计
    admin_im.py              # 管理端 IM 房间/成员/消息/直播
  migrations/
    0001_baseline.sql
    ...
```

部署脚本已经会打包整个 `installer/server/app` 目录，新增子目录不需要改部署流程。

## 5. 分阶段施工

### Phase 0：基线与安全网（不改行为）

- [x] 记录基线：文件 SHA256、行数、当前 release 号。
- [x] 路由清单：按 GET/POST 和功能域分类，落到 `docs/server-routes.zh-CN.md`（150 条条件）。
- [x] 新增本地接口冒烟脚本 `installer/server/tests/smoke_local.py`（临时 SQLite + 随机端口），覆盖：
  - `/health`、`/version`
  - `/nova/update?current=x.y.z`
  - `/auth/info` 无 token
  - `/nova/exam/share/list` 无 token
- [x] 本地跑通：5/5 PASS。
- [x] 发现并修复 `im_session_seq` 建表语句重复列 `from_user_no`（只影响全新 SQLite 库；生产 PG 已有表，无行为影响）。
- [x] 验收：冒烟全绿；生产 `/health`、`/nova/update` 不变（Phase 1 部署后已复核）。
- [x] 回滚：无代码变更，无需回滚。

### Phase 1：路由注册表骨架（不改行为）

- [x] 新增 `core/routes.py`：`ROUTES` + `route(method, *paths)` + `find`。
- [x] `do_GET/do_POST` 先查注册表，未命中再走现有 if/elif（兜底保留）。
- [x] 只注册 `/health`、`/version` 两个无状态路由，验证机制。
- [x] 验收：`/health`、`/version`、`/nova/update`、登录接口行为完全一致。
- [x] 部署 release `20261018-155139`；生产 `/api/health`、`/api/version`、`/api/nova/update` 正常。
- [x] 回滚：直接回上一个 release。

### Phase 2：搬 `update`

- [x] 新建 `features/update.py`，迁入：
  - `nova_update_info`
  - `nova_admin_set_update_latest`
  - `_normalize_release_version_str`、`_normalize_url_str`、`_nova_ver_*`、`NOVA_META_*`
- [x] 新增 `core/runtime.py`：主入口 `bind_host(globals())`，features 通过 `host("ensure_tables")` 等取用共享函数，避免反向 import 产生两份模块实例。
- [x] 注册 `GET /nova/update`、`POST /admin/nova/update/set_latest`（写接口内部保留 `_require_token`）。
- [x] 旧分支删除；共享 `update_latest` 仍留主文件，从 `features.update` 复用两个归一化函数。
- [x] 测试：冒烟扩到 8 项（空库 `no_release`、写接口无令牌 403、带令牌写入、写入后 `mandatory/size` 校验）。
- [x] 验收：生产 `/api/nova/update?current=1.5.7` 返回 1.5.7；无令牌 POST 返回 403。
- [ ] 验收：`publish-update.ps1` 端到端（会改写线上版本号，留到下次真实发布时顺带验证）。
- [x] 部署 release `20261018-155902`；回滚可用 `-Rollback`。

### Phase 3：搬 `exam_share`

- [x] 新建 `features/exam_share.py`，迁入 `_nova_exam_share_*` 与 6 个路由函数。
- [x] 依赖：`_campus_guard`、`_campus_license_info`、`_audit_append`、meta、`ensure_tables`（暂经 `core.runtime.host` 取用，Phase 4 后再改成直接 import）。
- [x] 注册 6 条路由：list/get/create/update/join/revoke。
- [x] 测试（临时库、两个测试用户，均为 admin 以跳过单位授权）：
  - 无 token 列表返回 401
  - 创建返回 `updated:false`，共享码 8 位
  - 同名再次创建返回 `updated:true`，`id`/`share_code` 不变
  - 非本人 update / revoke 返回 `not_owner`
  - get/join 能取回方案正文（1 页 1 题）
  - 列表包含该共享；撤销后 get 返回 `share_not_found`
- [x] 验收：生产 `/api/nova/exam/share/list` 无 token 返回 401；`/api/health` 正常。
- [x] 部署 release `20261018-160506`；回滚可用 `-Rollback`。

### Phase 4：抽 `core`

- [x] `core/db.py`：`_DbOpenError`、`_PgConn`、`_AutoCloseSqliteConn`、`init_pool`、`db_connect`、SQL 方言翻译。`ensure_tables` 暂留主文件（建表清单与迁移写在一起，Phase 5 后单独搬）。
- [x] `core/auth.py`：`_CAMPUS_TOKEN_DAYS`、`_campus_token_row`、`_campus_license_info`、`_campus_features`、`_campus_profile`、`_campus_guard`。
- [x] `core/common.py`：`now_iso`、`_parse_iso`、`_iso_to_ts`、meta get/set、`_audit_append`、版本号/URL 归一化。
- [x] **关键**：`sqlite3.connect = db_connect` 的 monkey patch 仍留在入口，且 `core.db` 在打补丁前导入，`_SQLITE_CONNECT` 拿到标准库原始函数。
- [x] 测试：冒烟 15 项全部通过（SQLite）；生产 PG `/api/health`、`/api/version`、`/api/nova/update`、`/api/auth/info` 正常。
- [x] 部署 release `20261018-161016`；回滚可用 `-Rollback`。

### Phase 4.1（已并入）：`features` 去掉 host 间接

- `features/update.py`、`features/exam_share.py` 改为直接 import `core.common` / `core.auth`，仅 `ensure_tables` 仍走 `core.runtime.host`。

### Phase 5：搬其余 HTTP 功能（逐个 release）

顺序：`rosters` → `scores`/`parent` → `cloud` → `qr_login` → `recordings` → `admin`。
每个功能都走“测试 → 迁移 → 冒烟 → 观察 → 下一个”。

- [x] `features/rosters.py`：`GET/POST /nova/roster/classes`，release `20261018-161225`；冒烟 20/20。
- [x] `features/scores.py`：scores list/bindings/upload/bindcode + parent me/children/report，release `20261018-161554`；冒烟 27/27。
  - 家长注册/再绑定仍留在主文件（依赖登录限流与密码工具），复用本模块的 `_nova_redeem_code`、`_nova_children_of`。
- [x] `features/cloud.py`：`GET/POST /cloud/backup`，release `20261018-161807`；冒烟 28/28。
- [x] `features/qr_login.py`：`/auth/qr/create|confirm|poll`，release `20261018-162012`；冒烟 30/30（create → pending → confirm → confirmed → 用返回 token 访问 `/auth/info`）。
- [x] `features/recordings.py`：上传 / 分片续传 / 列表 / 目录增删改 / Range 下载全部迁出，release `20261018-162809`；冒烟 33/33（含 206 Range 内容校验）。
  - 修正历史 bug：原代码调用的 `_db_connect` 从未定义，NameError 被 `except` 吞掉，等于教师 IM token 永远授权失败；现改用 `core.db.db_connect`，仅管理员/符合角色的教师可操作。
- [x] `features/marking.py`：`/marking/v1/chat/completions`、`/marking/chat/completions`，release `20261018-163039`；冒烟 34/34（未配置上游时 503、无 token 401）。管理员配置接口仍留主文件，复用 `_marking_upstream_cfg`。
- [x] `admin`：迁入 `features/admin.py`（`handle_admin_get` / `handle_admin_post` 子分发器，65 条旧分支 + marking 配置），主文件只留两行委托，release `20261018-163907`；冒烟 37/37（含无令牌 403、只读 5 接口、写接口）。
  - 主文件 12,299 → 8,386 行；`features/admin.py` 612 行。
  - `tools/list_routes.py` 同步支持扫描 `features/admin.py` 的旧分支，路由总数仍为 150 条。

### Phase 6：IM 最后搬

- [x] `features/im.py`：`_ImWsHub`、`start_im_ws`、`_im_*`/`im_*`/`friend_*`/`group_*`、redis/ES 辅助、`admin_im_set_level` 全部迁出；HTTP 路由通过 `handle_im_get` / `handle_im_post` 子分发器接管。
- [x] 共享状态：`_IM_WS_HUB` 重新绑定在 `features.im` 内，主入口管理端函数改用 `features.im.ws_hub()`；`ensure_tables` 等主入口函数通过 `attach()` 注入。
- [x] 冒烟新增 4 项（握手、房间/资料、建群→发消息→拉取→撤回、好友申请→接受→列表→删除），共 41/41 通过。
- [x] 本地验证 WS hub 可启动、`attach()` 注入生效。
- [ ] 生产上线后观察 IM 连接与消息收发（重启会断线，需通知）。

### Phase 7：收尾

- [x] 表结构版本化：`schema_migrations` + `migrations/NNNN_*.sql`，`db_init()` 启动时自动应用；`/health` 增加 `schema` 字段；基线 `0001_baseline.sql`。
- [x] 退役 `installer/server/patch_*.py`（10 个文件已删除；`publish-update.ps1` 注释同步）。
- [x] PostgreSQL 每日备份 + 恢复演练：`installer/server/tools/pg_backup.sh` → `/usr/local/bin/nova-pg-backup.sh`，cron 03:20，保留 14 天，含 `pg_restore --list` 校验；演练 30/30 表一致。
- [x] 更新运维手册与 AGENTS.md。
- [x] 加部署前自动冒烟（`deploy-server.ps1` 已内置）。

### Phase 8：账号主链路（2026-10-18 追加）

前置：用户确认“当前只有自己一个用户，是模块化的最好时机”。

- [x] Step 1：补账号链路冒烟（激活 + 一码一户、登录 + 会话信息、改密 + 注销其它会话、失败锁定、重置码、续期 + 同码复用、登出、扫码不踢手机）。
- [x] Step 2：抽 `core/accounts.py`（哈希/校验、登录限流、授权码消费、token 签发、重置码），主入口保留同名导入，行为不变；release `20261018-171734`。
- [x] Step 3：`/auth/*`、`/license/renew`、`/user/*` 迁入 `features/auth.py`，主文件只留委托；release `20261018-172005`。
- [x] 账户主链路不再依赖主入口的行号式逻辑；`ensure_tables`、`_campus_next_user_no` 等通过 `attach()` 注入。
- [x] Step 4：`/parent/register`、`/parent/bind` 迁入 `features/parent.py`（176 行，含 `handle_parent_post`）；主入口只留委托；冒烟新增 `/parent/bind`、共 50/50。

### Phase 9：入口收尾（2026-10-18 追加）

前置：Phase 8 完成后主文件仍有约 3,000 行 `admin_*` 业务函数与 740 行建表逻辑。

- [x] Step 1：`ensure_tables` 迁入 `core/tables.py`（760 行），建表参数由入口注入（房间成员上限、ES 索引初始化），避免 `core → features` 反向依赖；release `20261018-175725`。
- [x] Step 2：管理端冒烟从 3 项扩到 6 组（组织/功能位/用户/安装登记/IM 只读/IM 写操作），共 53/53；顺带发现并修复 `/install/*`、`/account/*` 未委托给 `features/admin.py` 导致线上 404 的回归；release `20261018-180134`。
- [x] Step 3：`admin_*` 业务函数拆入 `features/admin_accounts.py`（1,334 行）与 `features/admin_im.py`（1,482 行）；安装登记拆入 `features/installs.py`（257 行）；旧版更新槽位并入 `features/update.py`；阅卷配置并入 `features/marking.py`。
- [x] Step 4：`features/admin.py` 改为直接 import 业务模块，删除 `_sync()` 注入；`_require_token` 下沉到 `core/auth.py`；重置码常量归位 `core/accounts.py`；release `20261018-180911`（清理版 `20261018-181134`）。
- [x] 主入口降到 **665 行**，只保留参数解析、连接池初始化、管理员令牌、HTTP Handler、`serve()` / `main()`。

### Phase 10：HTTP 服务层（2026-10-18 追加）

- [x] Step 1：`Handler`、`InstallServer`、`/health`、`/version`、静态/更新文件服务迁入 `http_server.py`（524 行）；主入口只保留启动参数、数据库初始化、令牌解析与 `serve()` / `main()`。
- [x] 分层约定：`core/*` 不依赖 `features/*`；`http_server.py` 与 `features/*` 同属业务层，允许互相引用。
- [x] 主入口从 665 行降到 **165 行**；路由清单工具改为扫描 `http_server.py` 的 `do_GET/do_POST`，路由总数保持 169 条。
- [x] 本地冒烟 53/53；部署后生产验证健康检查、管理端、IM、安装登记、家长注册全部正常。

## 6. 验收与回滚命令

```powershell
# 部署（自动 py_compile → 上传 → 切软链 → 重启 → health/smoke → 失败回滚）
.\scripts\deploy-server.ps1 -SshTarget <server>

# 回滚到上一个真实 release
.\scripts\deploy-server.ps1 -SshTarget <server> -Rollback
```

每次部署后记录：

- release 号
- `/api/health` 返回（release、db）
- `/api/version`
- `/api/nova/update?current=...`
- 相关功能冒烟结果

## 7. 风险清单

| 风险 | 影响 | 应对 |
| --- | --- | --- |
| 循环导入 | 服务起不来 | `core` 不反向依赖 `features`；入口最后导入 features |
| monkey patch 顺序 | SQLite/PG 连接异常 | patch 留在入口最前；或改用显式 `db_connect` |
| 路由遗漏 | 某接口 404 | Phase 0 路由清单 + 每个功能冒烟 |
| 鉴权/审计遗漏 | 数据越权/无审计 | 迁移时对照原函数逐行检查；写接口必须有审计 |
| 一次改太多 | 难定位 | 一个 release 只做一件事 |
| 回滚覆盖数据 | 新旧代码表结构不兼容 | 本阶段不改表结构；将来迁移单独 release |

## 8. 进度看板

| Phase | 内容 | Release | 状态 | 备注 |
| --- | --- | --- | --- | --- |
| 0 | 基线与安全网 | - | 已完成 | 冒烟 5/5；修复 SQLite 建表重复列 |
| 1 | 路由注册表 | 20261018-155139 | 已完成 | health/version 已走注册表，其余仍走旧分支 |
| 2 | 搬 update | 20261018-155902 | 已完成 | 冒烟 8/8；新增 `core/runtime.py` |
| 3 | 搬 exam_share | 20261018-160506 | 已完成 | 冒烟 15/15；6 条路由 |
| 4 | 抽 core | 20261018-161016 | 已完成 | `core/db.py`、`core/auth.py`、`core/common.py`；`ensure_tables` 暂留主文件 |
| 5 | 其余 HTTP 功能 | 20261018-163907 | 已完成 | rosters/scores/parent/cloud/qr/recordings/marking/admin 全部搬完；冒烟 37/37 |
| 6 | IM | 20261018-165129 | 已完成 | `features/im.py` 3,470 行；主文件降到 4,977 行；冒烟 41/41；生产 WS 已监听 |
| 7 | 收尾 | 20261018-165752 | 已完成 | patch 退役、PG 每日备份+演练、表结构版本化（schema=1） |
| 8 | 账号主链路 + 家长 | 20261018-173014 | 已完成 | `core/accounts.py` + `features/auth.py` + `features/parent.py`；冒烟 50/50；主文件 4,634 行 |
| 9 | 入口收尾 | 20261018-181134 | 已完成 | `core/tables.py`、`features/admin_accounts.py`、`features/admin_im.py`、`features/installs.py`；冒烟 53/53；主文件 665 行 |
| 10 | HTTP 服务层 | 20261018-181738 | 已完成 | `Handler`/`InstallServer`/健康检查 → `http_server.py`（524 行）；主文件 165 行；冒烟 53/53；路由 169 条 |

## 9. 施工日志

- 2026-10-18：Phase 0 完成。路由清单生成（50 GET + 100 POST），本地临时 SQLite 冒烟 5/5 PASS；顺带发现并修复 `im_session_seq` 重复列 `from_user_no`（生产 PG 无影响）。
- 2026-10-18：Phase 1 完成，release `20261018-155139`。`/health`、`/version` 改走 `core/routes.py`，其余 148 条路由仍走旧 if/elif；生产健康检查、版本、更新接口、登录接口验证通过。部署脚本同步增强：本地先跑冒烟、远端 `compileall` 全量编译、release 权限收紧为 `644/755`。
- 2026-10-18：Phase 2 完成，release `20261018-155902`。`update` 迁入 `features/update.py`（2 条路由 + 版本/URL 归一化 + 版本比较）；新增 `core/runtime.py` 做宿主绑定，避免 features 反向 import 主入口；冒烟扩到 8 项并全部通过；生产 `/api/nova/update` 仍返回 1.5.7，写接口无令牌 403。
- 2026-10-18：Phase 3 完成，release `20261018-160506`。`exam_share` 迁入 `features/exam_share.py`（6 条路由 + 归属/同单位校验），主文件再减约 460 行；冒烟扩到 15 项（创建/同名更新/非本人/加入/列表/撤销）全部通过；生产无 token 列表返回 401。
- 2026-10-18：Phase 4 完成，release `20261018-161016`。抽出 `core/common.py`（时间/meta/审计/版本归一化）、`core/db.py`（连接池、SQLite/PG 适配、SQL 方言翻译）、`core/auth.py`（token/授权/功能位/门禁）；主文件再减约 350 行。`db_init()` 改为 `init_pool()` + `ensure_tables()` 的薄封装；补丁顺序保持“core.db 先导入、入口再 patch”。
- 2026-10-18：Phase 5 第一批完成，release `20261018-161225`。`features/rosters.py`（2 条路由）；冒烟 20/20。
- 2026-10-18：Phase 5 第二批完成，release `20261018-161554`。`features/scores.py`（老师上传/列表/绑定码/绑定情况 + 家长 me/children/report，共 7 条路由）；冒烟 27/27（含家长注册 → 绑定 → 查成绩全链路）。
- 2026-10-18：Phase 5 第三批完成，release `20261018-161807`。`features/cloud.py`（2 条路由）；冒烟 28/28。主文件从 12,299 行降到 10,513 行。
- 2026-10-18：Phase 5 第四批完成，release `20261018-162012`。`features/qr_login.py`（3 条路由，create/confirm/poll 全链路冒烟）；冒烟 30/30。主文件 10,302 行。
- 2026-10-18：Phase 5 第五批完成，release `20261018-162809`。`features/recordings.py`（上传/分片/列表/目录/ Range 下载，共 9 条路由 + 文件前缀处理器）；冒烟 33/33。修正 `_db_connect` 未定义导致教师上传授权永远失败的老 bug。主文件 9,694 行。
- 2026-10-18：Phase 5 第六批完成，release `20261018-163039`。`features/marking.py`（阅卷中转 2 条路由）；冒烟 34/34。主文件 9,609 行。
- 2026-10-18：Phase 5 第七批（收官）完成，release `20261018-163907`。`features/admin.py`（`handle_admin_get` / `handle_admin_post`，65 条旧分支 + marking 配置），主文件只保留两行委托；冒烟 37/37。主文件 9,609 → 8,386 行。生产验证：`/api/health` 正常（release 20261018-163907）；真实管理令牌访问 `/api/admin/auth/info`（superadmin）、`/api/admin/stats`、`/api/admin/org/list`（YZQT）全部 200，`POST /api/admin/org/create` 空参返回 `missing_fields`，`/api/admin/marking/config` 正常。路由清单工具同步扫描 admin 模块，缺失路由为 0。
- 2026-10-18：Phase 7 部分完成。删除 10 个已退役的 `installer/server/patch_*.py`；新增 `installer/server/tools/pg_backup.sh` 并部署为 `/usr/local/bin/nova-pg-backup.sh`，`/etc/cron.d/yunxiang-backup` 改为每日 03:20 PostgreSQL 备份（保留 14 天、`pg_restore --list` 完整性检查）；首次手动备份 108 KB，恢复演练生产 30 表 / 恢复库 30 表一致；运维手册与 AGENTS.md 同步。
- 2026-10-18：Phase 6 完成，release `20261018-165129`。IM 全部迁入 `features/im.py`（3,470 行：`_ImWsHub`、`start_im_ws`、profile/消息/好友/群组/长轮询、redis/ES 辅助、`admin_im_set_level`），HTTP 由 `handle_im_get` / `handle_im_post` 接管；主文件 8,386 → 4,977 行。`_IM_WS_HUB` 改由 `features.im.ws_hub()` 暴露给管理端，`ensure_tables` 等通过 `attach()` 注入。冒烟新增 4 项、共 41/41 通过。生产验证：`/api/health` 正常（release 20261018-165129）、9002 WS 已监听、WS 未授权连接返回 `unauthorized`、`/api/im/*` 未授权返回 401、`/api/admin/im/rooms` 与 `/api/admin/stats` 正常。
- 2026-10-18：Phase 7 完成，release `20261018-165752`。新增 `core/migrations.py` + `migrations/0001_baseline.sql`：启动时自动应用未执行的迁移并写入 `schema_migrations`，重复启动幂等；`/health` 增加 `schema` 字段。本地冒烟验证首次 `applied=[1]`、二次 `applied=[]`、`schema=1`，41/41 通过。生产 `schema_migrations` 仅 1 行基线，`/health` 返回 `schema=1`。模块化 Phase 0–7 全部完成。
- 2026-10-18：Phase 8 完成（账号主链路），分三步：
  - Step 1（仅测试）：账号链路冒烟 +7 项，含激活与一码一户、登录、改密注销其它会话、5 次失败锁定、管理员重置码、续期同码复用、登出；另加“扫码不踢手机”断言。
  - Step 2：release `20261018-171734`。抽 `core/accounts.py`（PBKDF2 哈希、密码/实名校验、登录限流、授权码原子消费、token 签发、重置码），主入口同名导入，行为不变。
  - Step 3：release `20261018-172005`。`/auth/*`、`/license/renew`、`/user/*` 与 8 个业务函数迁入 `features/auth.py`，主文件只留委托；新增/admin 跨模块调用冒烟。
  - 清理 release `20261018-172259`：移除主入口无用导入、删除被遮蔽的旧 `admin_stats` 与 admin 分发表中的死分支。
  - 结果：冒烟 49/49；主文件 4,437 行；生产健康检查正常，`/auth/info`、`/user/*`、`/license/renew` 鉴权返回符合预期，管理端静态令牌与 `/admin/stats` 正常，IM WS 仍监听。
- 2026-10-18：Phase 8 Step 4 完成，release `20261018-173014`。`/parent/register`、`/parent/bind` 迁入 `features/parent.py`（176 行），主入口 `do_POST` 只留一行委托，`serve()` 调 `features.parent.attach()`；冒烟新增“再绑第二个孩子”共 50/50。生产验证：`/api/health` 返回 release `20261018-173014`、`schema=1`；`POST /api/parent/register` 无效码返回 `invalid_code`；`POST /api/parent/bind` 无 token 返回 `invalid_token`；`/api/admin/stats`、`/api/admin/auth/info` 正常；`/api/im/*` 未授权 401；9002 WS 未授权返回 `unauthorized`。路由清单工具修正 `path.startswith(` 无空格时漏统计的问题，现共 167 条。
- 2026-10-18：Phase 9 Step 1 完成，release `20261018-175725`。`ensure_tables`（含建表锁与初始化标记）迁入 `core/tables.py`（760 行）；房间成员上限与 ES 索引初始化改为 `db_init()` 注入参数，`core` 不反向依赖 `features`。冒烟 50/50，生产 `/api/health` 与 `/api/admin/stats` 正常。
- 2026-10-18：Phase 9 Step 2 完成，release `20261018-180134`。管理端冒烟扩到 53 项（组织更新、功能位授权、用户授权/禁用/改密/批量改密/改名、管理员创建、账号注册登录、安装登记全链路、IM 管理端只读与写操作）。冒烟发现 `/install/register`、`/install/ping`、`/account/*` 在 Phase 5 后未被主入口委托，线上返回 404；已改为 `/admin/`、`/install/`、`/account/` 前缀统一交给 `features/admin.py`。生产验证 `/install/register` + `/install/ping` + `/admin/install/delete` 全链路通过。
- 2026-10-18：Phase 9 Step 3/4 完成，release `20261018-180911`（清理版 `20261018-181134`）。剩余约 3,000 行 `admin_*` 业务函数拆入 `features/admin_accounts.py`（1,334 行）与 `features/admin_im.py`（1,482 行）；安装登记迁入 `features/installs.py`（257 行）；旧版更新槽位并入 `features/update.py`；阅卷配置并入 `features/marking.py`。`features/admin.py` 改为直接 import 业务模块，彻底删除 `_sync()` 注入；`_require_token` 下沉 `core/auth.py`，重置码常量归位 `core/accounts.py`。主文件 4,301 → **665 行**。冒烟 53/53；生产验证：`/api/health`、`/api/admin/stats`、`/api/admin/auth/info`、`/api/admin/org/list`、`/api/admin/im/rooms`、`/api/admin/auth/login`（hmac 静态令牌路径）、`/api/install/register`、`/api/parent/register`、`/api/auth/info`、9001/9002 监听全部正常。

- 2026-10-18：Phase 10 完成，release `20261018-181738`。`Handler`、`InstallServer`、`/health`、`/version`、静态/更新文件服务迁入 `http_server.py`（524 行）；主入口只剩启动参数、连接池初始化、管理员令牌与 `serve()` / `main()`，降到 **165 行**。路由清单工具改为扫描 `http_server.py` 的 `do_GET/do_POST`，路由总数保持 169 条。冒烟 53/53；生产验证：`/api/health`（release `20261018-181738`、schema=1）、`/api/version`、`/api/admin/stats`、`/api/admin/im/rooms`、`/api/install/register` + 删除、`/api/parent/register`、9001/9002 监听全部正常。

## 10. 决策记录

- 2026-10-18：确定“不换框架、单服务、release + 软链 + 自动回滚”的路线。
- 2026-10-18：确定先做 Phase 0/1，再搬 `update`，最后动 IM。
- 2026-10-18：features 模块不反向 import 主入口（生产 `__main__`、冒烟按模块名加载，会得到两份实例），统一通过 `core/runtime.py` 的 `bind_host`/`host` 取用共享函数；等 Phase 4 抽出 `core/db.py`、`core/common.py` 后，逐步去掉这层间接。
- 2026-10-18：`admin` 迁移采用“子分发器”方案：`features/admin.py` 暴露 `handle_admin_get/handle_admin_post`，主文件只保留一行委托；内部沿用现有 if/elif 与 `_admin_auth`，避免一次性把 70 条路由改成装饰器带来的鉴权风险。按 `auth/org/code/user/feature/im` 分模块提交。

## 附录 A：路由清单

完整清单（自动生成）：[`docs/server-routes.zh-CN.md`](./server-routes.zh-CN.md)

- 共 169 条路由条件（install_server 分发 9 + features 旧分支 124 + 注册表 36），详见自动生成清单
- 生成命令：

```powershell
python installer\server\tools\list_routes.py installer\server\app\install_server.py docs\server-routes.zh-CN.md
```

## 附录 B：本地冒烟

```powershell
python installer\server\tests\smoke_local.py
```

使用临时 SQLite 和随机端口，不连接生产库、不写生产数据。Phase 2/3 会在此基础上增加 update、exam_share 的用例。
