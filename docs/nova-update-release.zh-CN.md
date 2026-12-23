# Nova 发布与更新 · 操作手册

> 用途：Nova 安装版的**发版**与**更新**（全量 + 增量）。当用户说「发布新版本 / 发布补丁 / 更新一下」时，照本手册执行。
> 关联：[学校账号登录与阅卷门禁实施计划](file:///g:/Nova/docs/school-auth-and-marking-plan.zh-CN.md)（§8 部署与运维）

---

## 0. 一句话流程

改代码 → 改版本号 + 补更新日志 → 构建安装包(含文件清单) → 生成增量补丁 → 上传并登记 → 客户端检查更新

---

## 1. 前置条件（一次性已就绪，做新机时核对）

| 项 | 内容 |
|---|---|
| 服务器补丁 | 已用 [patch_install_server.py](file:///g:/Nova/installer/server/patch_install_server.py) 给 `/opt/yunxiang/install_server.py` 打上 `GET /api/nova/update`（读）与 `POST /api/admin/nova/update/set_latest`（写），并重启服务。采用 **Nova 专用元数据键 `nova_update_*`**——该服务器上共享的 `update_latest` 已被另一应用（`YunXiangMingli`）占用，二者互不影响 |
| 服务器目录 | 更新文件目录 `/opt/yunxiang/yx_update/` 存在（服务端 `YX_UPDATE_DIR`） |
| 本机工具 | 已装 **Inno Setup 6**（`ISCC.exe`）；`ssh`/`scp` 可免密登录服务器；`tar`（Windows 10 1803+ 自带，发布时批量传 blob 用） |
| 管理员令牌 | 服务器管理员令牌。推荐用 [save-nova-admin-token.ps1](file:///g:/Nova/scripts/save-nova-admin-token.ps1) **加密保存到本机**（DPAPI/当前 Windows 用户，密文在 `%LOCALAPPDATA%\Nova\secrets\admin_token.sec`，**位于仓库之外**）；也可用环境变量 `NOVA_ADMIN_TOKEN`。发布脚本按 **`-AdminToken` → 环境变量 → 本机加密存储** 依次取用 |
| 服务器地址 | `110.42.242.125`（HTTPS 自签 + 客户端指纹校验） |

服务器首次部署补丁（如未做）：

```bash
python patch_install_server.py /opt/yunxiang/install_server.py   # 自动备份 .bak-<时间>，幂等
systemctl restart yunxiang-install
```

本机首次保存管理员令牌（推荐，一次性）：

```powershell
.\scripts\save-nova-admin-token.ps1          # 从服务器 service 日志取回「admin_token=…」并加密存到本机
.\scripts\save-nova-admin-token.ps1 -Prompt  # 或本机交互输入（不回显、不进命令历史）
```

保存后，后续 `publish-update.ps1` **无需再传 `-AdminToken`**（会从本机加密存储自动读取）。

---

## 2. 版本号管理

**单一来源**：[Nova.Browser.csproj](file:///g:/Nova/src/Nova.Browser/Nova.Browser.csproj) 的 `<Version>`（当前 **2.0.0**，2026-12-20 起采用「主版本.次版本.修订号」语义化版本）。关于页显示、更新比对、安装包文件名都由它派生；安装脚本 [NovaSetup.iss](file:///g:/Nova/installer/NovaSetup.iss) 用 `/DAppVersion=` 注入，**不要手改两处**。

**规则**（从 2.0.0 起按改动性质决定加哪一位，参照版本号直觉：大改版 / 新功能 / 修复）：

| 场景 | 版本号 | 例子 |
|---|---|---|
| 只修 bug、小优化、文案/体验微调等常规迭代 | 修订号 +1：`X.Y.Z → X.Y.Z+1` | `2.0.0 → 2.0.1 → 2.0.2` |
| 新增用户可感知的功能模块或明显增强（如新增一个助手能力 / 一套新工具） | 次版本 +1，修订号归零：`X.Y.Z → X.(Y+1).0` | `2.0.x → 2.1.0 → 2.2.0` |
| 平台级里程碑、大改版或存在不兼容变更（如这次上线课件助手 AI） | 主版本 +1，次版本与修订号归零：`X.Y.Z → (X+1).0.0` | `1.9.268 → 2.0.0 → 3.0.0` |

补充约定：
- 一次发版里既有新功能又有修复时，**按最高级别取值**（有功能增强就升次版本；只有修复才升修订号）。
- 不再按「每次发版末位 +1 / 满 9 进位」的老规则逐条递增，也不限制个位为 0–9；按实际改动攒成一批再发，版本号与更新日志（`Changelog.json` 置顶条目）一一对应。
- 版本号决定「用户看到的新旧排序」，具体改了什么以更新日志为准；同一版本重复构建仍用 `sha256` 区分（见下文）。
- 云端每次发布只需在 `csproj` 改一处版本号 + 在 `Changelog.json` 最前面加一条，然后照 §3.2 构建、发布。

**为什么不用时间戳做版本号**：
- 客户端判断"有没有新版本"是按**数字段比较**（`1.10.0 > 1.9.0`）。版本号里塞时间戳（`1.0.0.20261014`）会让形状变、语义混乱，也一眼看不出"这版加了什么"。
- Windows 文件属性与 Inno 的版本比较同样按数字段，段数过多或含非数字易出问题。
- 同一版本重复构建的区分**靠 sha256**（`update.json` 已记录，服务端按它登记），不靠版本号。

**时间戳放哪里**（要"更容易区别"就这么做）：
- `update.json` 的 `published_at`（发布脚本已自动写入）；
- **"关于"页版本号已带构建日期**：显示为 `版本 1.0.0 (build 2026-10-14)`——`csproj` 的 `<InformationalVersion>` 在编译时烘焙日期，仅用于展示、不参与版本比较；
- 文件名保持 `NovaSetup-<版本>.exe`，不掺时间戳——否则 `build-patch.ps1 -From` 的基线比对与下载地址都会不稳定。

> 结论：**版本号语义化、时间戳进元数据**，比"版本号带时间戳"更清晰，且不影响自动更新。

---

## 3. 打包安装版与发布

### 3.1 打包安装版（只打包，不发布）

> 场景：本机出安装包测试、或制作引导版，不上传服务器。

```powershell
.\scripts\build-installer.ps1 -Notes "本版更新内容说明…"   # 发布目录版 → 编译安装包 → 生成 update.json 与文件清单
.\scripts\build-installer.ps1 -SkipPublish                # 跳过“发布目录版”（dist\Nova-Dir 已最新时省时间）
```

- **编译器**：Inno Setup **6.7.3**，本机为仓库内置便携版 `G:\Nova\.tools\InnoSetup6\ISCC.exe`（脚本会优先用它，其次 `Program Files`、再 `PATH`）。
- **前置**：安装包数据源是 `dist\Nova-Dir`（由 `publish.ps1 -Dir` 生成的自包含多文件目录）。
- **产物**（都在 `dist\`）：
  - `NovaSetup-<版本>.exe` —— 安装包（全量兜底，约 80–100MB）
  - `manifests\<版本>.json` —— 发布清单（path→sha256），客户端据此算增量
  - `blobs\<sha256>` —— **内容寻址**文件库（跨版本去重、持续累积；发布时只上传新增）
  - `update.json` —— 版本登记信息（version/url/sha256/size/notes）
  - `releases\<版本>.files.json` —— 同一清单的副本（兼容旧的 latest-1 补丁流程）
- **本地安装测试**：直接双击 `dist\NovaSetup-<版本>.exe`，覆盖 `D:\Nova`，`data` 保留。

**讲题引擎随包分发**

- 引擎是独立的单文件 `dist\lesson-engine\NovaLessonEngine.exe`（约 34MB），必须先构建：
  ```powershell
  pwsh -File scripts\build-lesson-engine.ps1
  ```
- `publish.ps1` 会把引擎复制到发布目录（与 `Nova.exe` 同级）；`build-installer.ps1` 在打包前会检查它是否存在，缺失时默认拒绝打包（可用 `-AllowMissingEngine` 明确跳过）。
- 安装包数据源 `dist\Nova-Dir` 里带上引擎后，安装包与增量清单都会包含它；客户端不需要额外安装 Python。
- 引擎数据（生成的课件缓存）在 `%LOCALAPPDATA%\NovaLessonEngine`，卸载 Nova 不会删除；需要彻底清理时手动删除该目录。
- Nova 首次点「生成讲题课件」会自动拉起引擎（约 5 秒），日志在 `data\lesson-engine.log`。

### 3.2 常规发布：全量 + 增量 ★ 最常用

> 场景：改了功能，要发一版，且希望老用户只下几 MB 的补丁。

```powershell
# 0) 先改版本号：src\Nova.Browser\Nova.Browser.csproj 的 <Version>
#    并在 src\Nova.Browser\Changelog.json 的 items 最前面加一条（设置 → 关于 / 官网更新日志共用同一份）
#    注意：Changelog 不会随 update.json 的 notes 自动更新；漏加就会停在旧版本

# 1) 构建安装包 + 发布清单 + 内容寻址 blob
.\scripts\build-installer.ps1 -Notes "本版更新内容说明…"

# 2) 上传（安装包 + 清单 + 新增 blob）并登记为最新版本
.\scripts\publish-update.ps1 -SshTarget root@110.42.242.125   # 令牌自动取自本机加密存储（见 §1）
```

> **增量（清单 + 内容寻址 blob）自动完成**：客户端拉 `manifests\<版本>.json` → 比对本地文件哈希 → 只下载缺失/变更的 blob → 落地器覆盖（并删多余）→ 自动重启。**与旧版本无关**，任意旧版本都能一步到最新。
> 登记写入 **Nova 专用槽位**（`POST /api/admin/nova/update/set_latest`），不影响该服务器上其它应用（如 `YunXiangMingli`）的更新指针。
> （可选）兼容旧设备的 latest-1 补丁：先 `.\scripts\build-patch.ps1 -From <上一版本>` 再发布，会一并上传并登记 `patch_*`。
> 首次发布会上传全部 blob（约 290MB，一次性）；之后每次只上传新增的几 MB（本地记录 `dist\blobs\.uploaded.txt` 去重，`-ReuploadBlobs` 可强制重传）。

---

## 4. 只发全量（不发增量）

```powershell
.\scripts\build-installer.ps1 -Notes "…"
.\scripts\publish-update.ps1 -SshTarget root@110.42.242.125 -AdminToken $env:NOVA_ADMIN_TOKEN
```

> 客户端一律走整包安装；服务端不会登记 `patch_*`，增量自然不启用。

---

## 5. 强制升级（低于某版本必须升级）

在发布时加 `-MinSupported`（此外参数只在登记时生效，不需重新构建）：

```powershell
.\scripts\publish-update.ps1 -SshTarget root@110.42.242.125 -AdminToken $env:NOVA_ADMIN_TOKEN -MinSupported 1.0.0
```

> 客户端 `current < min_supported` 时启动强制升级（不可「稍后」）。**过期授权用户仍可拿到更新**（此项只验会话 token）。

---

## 6. 首次引导版（重要）

任何"自动更新"都有引导问题：**第一个带更新器的版本必须手动装一次**。
即：先手动把当前版本（如 `dist\NovaSetup-1.0.0.exe`）发给老师装一次；此后他们就能"检查更新/启动静默检查"自动升级。

---

## 7. 验证

```powershell
# 服务端直连自检（需有效会话 token）
# GET https://110.42.242.125/api/nova/update?current=1.0.0   （Header: Authorization: Bearer <token>）
# 预期返回 { ok:true, version, url, sha256, size, patch_url, base_version, patch_sha256, patch_size, min_supported, mandatory, notes }
```

客户端：**设置 → 关于 → 检查更新**；或重启 Nova 触发启动静默检查。

---

## 8. 回滚

1. 重新登记旧版本为最新：把上一版安装包重新 `publish-update.ps1`（或用管理员接口 `set_latest` 指回旧包）；或
2. 客户端手动装回旧安装包（`NovaSetup-<旧版本>.exe`），`data` 目录不受影响。

---

## 9. 产物一览（`dist\`）

| 文件 | 说明 |
|---|---|
| `NovaSetup-<版本>.exe` | 全量安装包（客户端兜底/首次安装） |
| `manifests\<版本>.json` | 发布清单（path→sha256），客户端据此算增量 |
| `blobs\<sha256>` | 内容寻址文件库（跨版本去重、持续累积） |
| `update.json` | 版本登记：version/url/sha256/size/notes（+ 可选 patch_*） |
| `releases\<版本>.files.json` | 同一清单副本（兼容旧 latest-1 补丁） |
| `NovaPatch-<from>-to-<to>.zip` | （可选）latest-1 补丁 |

服务器端（`/opt/yunxiang/yx_update/`）：`NovaSetup-*.exe` + `manifests/` + `blobs/`（+ 可选补丁 zip）。

---

## 10. 排错

| 现象 | 处理 |
|---|---|
| `未找到 Inno Setup 6 的 ISCC.exe` | 装 Inno Setup 6 或把 `ISCC.exe` 加入 PATH |
| `缺少基线清单 dist\releases\<From>.files.json` | `-From` 版本当初未用新版 build-installer 构建 → 改用只发全量 |
| 客户端报「请先登录校园账号」 | 更新走鉴权，需登录会话 |
| 客户端报 `invalid_token` | 会话失效，重新登录 |
| 增量失败提示「安装目录不可写」 | 装在 Program Files 的机器 → 自动回退全量（会弹 UAC） |
| 服务端 `invalid_token` / 404 | 确认已打补丁并重启；确认带 Bearer token |
| 发布报「未提供管理员令牌」 | 先 `.\scripts\save-nova-admin-token.ps1` 存一次；或临时用 `-AdminToken` |
| 发布报 `forbidden`（403） | 令牌不对/已在服务器上改过：重新 `save-nova-admin-token.ps1` 覆盖本机存储 |

---

## 11. 相关文件

| 内容 | 位置 |
|---|---|
| 服务端补丁（一次性） | [patch_install_server.py](file:///g:/Nova/installer/server/patch_install_server.py) |
| 客户端更新逻辑 | [UpdateService.cs](file:///g:/Nova/src/Nova.Browser/UpdateService.cs) · [UpdateWindow.xaml](file:///g:/Nova/src/Nova.Browser/UpdateWindow.xaml) · [App.xaml.cs](file:///g:/Nova/src/Nova.Browser/App.xaml.cs) |
| 构建/发布脚本 | [build-installer.ps1](file:///g:/Nova/scripts/build-installer.ps1) · [build-patch.ps1](file:///g:/Nova/scripts/build-patch.ps1) · [publish-update.ps1](file:///g:/Nova/scripts/publish-update.ps1) |
| 管理员令牌（本机加密保存） | [save-nova-admin-token.ps1](file:///g:/Nova/scripts/save-nova-admin-token.ps1) |
| 版本号 | [Nova.Browser.csproj](file:///g:/Nova/src/Nova.Browser/Nova.Browser.csproj) · [NovaSetup.iss](file:///g:/Nova/installer/NovaSetup.iss) |

---

> 变更记录：
> - 2026-10-14 初稿：全量 + 增量发布流程、强制升级、引导版、校验与回滚、排错速查。
> - 2026-10-14 补：新增「§2 版本号管理」（语义化规则、时间戳进元数据而非版本号）与「§3.1 打包安装版」（Inno 位置、参数、产物、本地安装测试）。
> - 2026-10-14 补：「关于」页版本号改为带构建日期（形如 `1.0.0 (build 2026-10-14)`，编译时烘焙）；「关于」页移除 Maxthon 相关措辞，补作者/联系方式。
> - 2026-10-14 定稿：版本号从 `1.0.0` 起步（此前草稿为 1.2.0）。
> - 2026-10-14 实测：1.0.0→1.0.1 端到端走通（增量 1.57MB/4 文件、静默安装并自动重启）。登记改用 **Nova 专用槽位**（`nova_update_*` + `POST /api/admin/nova/update/set_latest`），避免与该服务器上 `YunXiangMingli` 共用的 `update_latest` 冲突。
> - 2026-10-15 新增「管理员令牌本机加密保存」：`scripts\save-nova-admin-token.ps1` 用 **DPAPI（当前 Windows 用户）** 把令牌加密存到 `%LOCALAPPDATA%\Nova\secrets\admin_token.sec`（**仓库之外**，不进版本库、不进日志）；`publish-update.ps1` 的令牌来源改为 **`-AdminToken` → 环境变量 `NOVA_ADMIN_TOKEN` → 本机加密存储** 依次取用 —— 日常发布不必再显式传令牌，也不必每次 ssh 去服务器日志里捞。
> - 2026-12-20 版本号规则升级为「主版本.次版本.修订号」语义化版本：从 `1.9.268` 发布 `2.0.0`（课件助手 AI 正式上线）；以后修复升修订号、新增功能升次版本（修订归零）、平台级大改版升主版本（次版本与修订归零）。同步修正 §3.2 的更新日志来源说明（`Changelog.json`）。



