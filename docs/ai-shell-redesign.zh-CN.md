# Nova 形态与界面重构 · 研究与实施计划

> 日期：2026-12-23 · 状态：**P1 进行中**（P0 / P1.1 教学 Shell 骨架 / P1.2 一键备课视图化 / P1.2.1 切换保活 / P1.2.2 任务层 M6 / P1.3 AI 单例化 / P1.4 写课件不弹窗 已完成并验证）
> 范围：Nova 的外壳形态、窗口体系、AI 助手入口与课堂边界。
> 关联：[courseware-agent-spec.zh-CN.md](./courseware-agent-spec.zh-CN.md)（助手 V1 规格）· [nova-update-release.zh-CN.md](./nova-update-release.zh-CN.md)（发版）
> 本文是施工看板：方向变了先改这里，再改代码。每完成一项就勾选，避免上下文丢失。

---

## 0. 一句话

把「一堆互相遮挡的工具窗口 + 6 份 AI 助手」改成「**一个主窗口 + 两种形态 + 一个助手**」：
启动默认是**浏览器**（Maxthon 式顺手全保留），教学是**进入才出现的形态**；教学形态内按工作区组织视图；AI 只有一份、只给产物卡、绝不自动跳窗。

---

## 1. 背景：现在为什么别扭（证据）

### 1.1 助手层：6 个入口 = 6 份助手

| 入口 | 位置 | 上下文 | 能力 |
|---|---|---|---|
| 浏览器全局侧栏 | `MainWindow.xaml:708`（Ctrl+Shift+A） | scope=global | 全量课件工具，会自动开整课窗口 |
| 整课课件 | `WholeLessonWindow.xaml:862` | `cw:<路径>` + 选中页 | 全量 |
| 课件编辑 | `CoursewareEditorWindow.xaml:62` | `cw:<路径>` | 全量 |
| 课件库 | `CoursewareLibraryWindow.xaml:616` | library + 选中课件 | 全量 |
| 教学工作台 | `TeachingWorkbenchWindow.xaml:282` | 与课件库共用 library | 全量 |
| 课堂播放器 | `LessonPlayerWindow.xaml:41` | 当前播放页题目答案 + 照片 | 额外 `classroom.*`；改/生成/回退/切课件**直接报错**（`LessonPlayerWindow.xaml.cs:2434-2444`） |

底层已共享（好消息）：会话按 `cw:<路径>` / `scope:<工作区>` 落盘（`AgentSessionStore.cs:32-39`）、跨窗口取磁盘较新版本（`:67-90`）、交接桥 `AgentDeckBridge.BindSessionAsync`（`:150`）+ `AdoptExternalSession`（`AgentChatPanel.xaml.cs:96`）、统一动态上下文块（`AgentLoop.cs:528-599`）、全局 `TeachingContext`、任务清单 `task.set`。

**根因**

1. 内存态各一份：每窗口一个 `CoursewareAgentService` + 一个 WebView2（会话指针、运行态、附件、模型、面板宽度、折叠）。
2. 能力按窗口类型切碎（5 个可选 host 接口），而用户目标跨窗口。
3. 入口挂在「页面」上，不是挂在「对象/任务」上。
4. 桥接是补丁式：AI 主动开窗 + 整课窗口接管会话；任务清单只给模型看，跨入口不连续。

### 1.2 窗口层：68 个 Window + 置顶打架

- 全项目 68 个 `Window` 类，教学相关约 40 个（整课/编辑/课件库/工作台/播放器/流水线/备课包/讲题/板书/白板/课堂工具/观察/点评/小考及十几个子窗口/成绩/题库/错题/作业/试卷分组/教材下载…）。
- 置顶没有制度：播放器 XAML `Topmost="True"`、课堂工具再置顶、AI 提示条置顶、便签置顶。
- 上课切板书是三连动作：激活浏览器里的板书标签 + 隐藏播放器 + 主窗口置顶（`MainWindow.xaml.cs:2108-2116`）。

### 1.3 会话不上云（关键约束）

`App.DataRoot/agent/sessions/<id>.json` 是**本机资产，从不联网**；课件是 cloud-first 且已支持离线补齐（`TeachingCloud.cs:28`）。
→ 任何要跨设备/跨形态可见的东西，**不能挂在会话上，必须挂在课件云上**。

---

## 2. 目标与非目标

**目标**

- 打开 Nova 就是浏览器；教学 UI 在浏览形态下完全不出现。
- 教学形态内单一主窗口：工作区 → 视图，视图可多开标签、可分屏、状态可恢复。
- AI 只有一份（单例运行时），焦点跟着当前对象/页走，产出物用产物卡呈现。
- 课堂稳定第一：上课时 AI 不改课件，只做讲评/出题/翻页/记建议。
- 一体机可用的触摸密度（触控目标 ≥ 48 DIP）。

**非目标（本轮不做）**

- 不做浮动停靠（tear-off）面板（沿用 V1 规格的边界）。
- 不重写业务逻辑：窗口 → 视图是「搬」，不是「重写」。
- 不做浏览器扩展系统、不做技能市场。
- 不改服务器业务语义（课堂建议走现有文件同步，不新增服务端接口）。

---

## 3. 已定决策（D1–D9）

| 编号 | 决策 |
|---|---|
| **D1** | **三形态 + 自由切换**：**上网**（老师电脑，默认启动）/ **备课**（老师电脑，Shell）/ **上课**（一体机，沉浸锁定）。三种形态可自由切换；启动记住上次形态；设置可固定「开机总是上网」 |
| **D10** | **切换不销毁、任务不打断**：形态切换 = 隐藏 / 显示（保活），**绝不取消后台任务**（生成课件时能切去上网）；只有显式关闭视图、点「停止」、退出程序才取消 |
| **D11** | **形态 = 配置**：可见入口 / 布局预设 / 密度 / 工具白名单 / 是否锁定各一份 Manifest，切换 = 换配置，不写硬编码分支 |
| **D2** | **浏览形态 AI 只读**：只做问答/总结/翻译，不注册课件工具、不写课件库、不开教学窗口；跨界走显式动作（工具栏「教学」按钮） |
| **D3** | **教学形态 Shell**：顶栏四工作区（备课 / 上课 / 阅卷 / 班级）+ 左导航 + 视图区（标签 + 分屏）+ 右 AI 助手栏 + 状态栏 |
| **D4** | **视图注册表 + ViewHost + 事件总线**：所有视图只能从注册表开；逐步替换 `MainWindow.Primary?.Xxx()` 静态调用 |
| **D5** | **密度双模**：`compact`（键鼠）/ `touch`（一体机大按钮），一键切换并持久化 |
| **D6** | **唯一置顶**：只有课堂层（播放器/板书/课堂工具）可置顶，其余教学窗口上课时自动让位 |
| **D7** | **课堂 AI 不改课件**：改/生成/回退/切课件一律禁止，改为「课堂建议」并落课件云 |
| **D8** | **一次性切换**，不保留经典布局；靠按账号灰度 + 反馈入口 + 云端旧包回滚兜底 |
| **D9** | **浏览器能力不回退**：手势、超级拖拽、"扔"标签、阅读模式、分屏、广告猎手、截图、嗅探、隔离模式、密码库、下载管理、主题、中英文全部保留 |

---

## 4. 目标结构：形态 → 工作区 → 视图

### 4.1 形态层（第一层概念）

```
Mode = browse | prep | class        （P1.1 已实现 Browse/Teach 两态，P2 加入上课形态）
  browse（上网）：现有浏览器外壳（地址栏 / 标签 / 分屏 / 手势 / 广告过滤 …）+ 只读 AI 侧栏
  prep （备课）：教学 Shell（见 4.2），工作区 = 备课 / 阅卷 / 班级
  class（上课）：一体机沉浸形态（P2）：播放器 · 板书 · 课堂工具 · 讲评；触摸优先；锁定防误触
切换契约：ShellModeManager.Apply(mode) → 持久化 → EventBus.Publish(ShellModeChangedEvent)
切换语义（D10）：切换 = 隐藏 / 显示（保活）——**不销毁视图、不取消后台任务**；
              只有显式关闭视图 / 点「停止」/ 退出程序才取消（IViewCancellable）
状态保持：浏览器标签、播放页码、编辑草稿、课堂建议、**在跑任务的进度**全部保留
启动规则：记住上次形态；首次默认 browse；设置可固定「开机总是上网」
上课形态：进入一键（可课表联动）；切走需长按 3 秒确认（防学生误触）；下课后回锁屏并清屏
```

### 4.2 教学形态 Shell 布局

```
┌ 顶栏：工作区（备课/上课/阅卷/班级）· Ctrl+K 命令面板 · 模型/账号/更新 ┐
├ 左导航（课件树 / 班级树） ┬ 视图区（标签 + 分屏，视图自带工具条） ┬ AI 助手栏 ┤
└ 状态栏：当前对象 · 教学上下文 · 同步状态 · 快捷提示 · 密度开关 ─────────┘
浮层（唯一允许的浮动）：popover · 抽屉 · toast · 拖拽幽灵 · 模态
上课沉浸：全屏独占 + 只有课堂层置顶 + 一键退出恢复布局
```

### 4.3 视图注册表与 ViewHost（契约草案，Phase 0 已落地骨架）

```csharp
public interface IViewDescriptor
{
    string Id { get; }              // "deck.whole" / "exam.small"
    string Title { get; }
    string Icon { get; }
    bool AllowMultiple { get; }     // 可否多开标签
    bool AllowSplit { get; }        // 可否分屏
    bool IsClassroomLayer { get; }  // 课堂层（上课可置顶）
    Func<object?> Factory { get; }  // 产出视图内容
}

public interface IViewPresenter   // Phase 1 的 Shell 实现
{
    void Present(ViewOpenRequest request);
    void Dismiss(string instanceKey);
    void Focus(string instanceKey);
}

ViewHost.Register(descriptor); ViewHost.Open(id, args, instanceKey);
ViewHost.SaveState(instanceKey, json); ViewHost.LoadState(instanceKey);
```

### 4.4 事件总线

`EventBus.Subscribe<T>(owner, handler)` / `Publish<T>(msg)`：订阅带 owner 弱引用，视图关掉自动失效。
事件样例：`ShellModeChangedEvent` · `DensityChangedEvent` · `ViewOpenedEvent` · `ViewClosedEvent` · `ViewFocusChangedEvent`。

### 4.5 密度 token

`Shell/Density.Compact.xaml` / `Shell/Density.Touch.xaml`，键名前缀 `Shell.*`（ControlHeight / TouchTarget / IconSize / FontSize.* / Padding.* / Spacing.* / Radius*）。
**放在 `Shell/` 而不是 `Theme/`**：`ThemeManager` 按 `/Theme/` 标记整本替换，密度字典不受影响，两套互不干扰。

---

## 5. AI：单例运行时 + 焦点 + 产物卡

**已实现（P1.3 单例化 §11.5 / P1.4 不自动跳窗 §11.6）**

- 进程级单例 `AgentRuntime`（`Agent/AgentRuntime.cs`）持有唯一 `CoursewareAgentService`（`EnableSharedMode()`）：**会话指针、运行态/停止、权限闸、模型、待发附件、任务清单只一份**。
- 原 6 个入口（浏览器全局侧栏、整课、编辑、课件库、工作台、课堂播放器）+ **教学 Shell 新增右侧 AI 栏**（`TeachShellWindow` 实现 `IAgentHost`，顶栏「AI 助手」开关 + 宽度预设/收起）全部挂到同一实例；`AgentChatPanel` 公共 API 保持兼容。
- 事件多播 + 归属通知：同一段流式输出、确认卡（`gate_pending` / `gate_done`）、提问、任务清单同步到所有存活面板；任一可见面板点确认/回答都会同步关闭其他面板的卡片；完成/出错通知只弹一次（隐藏窗口不弹），点击回到本轮发起窗口；草稿直播 `IAgentLiveHost` 只发给本轮宿主。
- **焦点只换上下文、不换会话、不打断任务（D10）**：`Attach` 只上报宿主；最后获焦窗口或用户发消息所在面板成为 `ActiveHost`；本轮执行 `runHost` 在发送时固定，切窗口/切形态后任务继续在原宿主上跑完。
- 工具与提示词**按形态过滤**（`AgentLoop.ToolSetProvider` / `PromptModeProvider`，同时约束模型 schema、文本协议目录与实际执行）：
  - 浏览形态 + 全局侧栏 → 只读问答（D2 提前落地）：只保留只读工具，顶栏显示 `[只读]`、输入框提示与空对话文案切到只读口径，跨界引导点「教学」（Ctrl+Shift+E）。
  - 课堂播放器 → 课堂限定（D7 工具层落地）：只给 `classroom.*`（按宿主能力）与只读查看工具，关闭改课件 / 切课件 / 写文件工具；改课件想法引导写成建议（课堂建议落云仍属 §6 后续）。
  - 教学 Shell / 备课形态 / 教学窗口 → 全量课件工具（同一课件在不同入口就是同一段对话）。
- **AI 写课件不弹窗、产物卡点击才开（P1.4）**：`AgentDeckBridge` 后台读写（生成 / 应用 / 读取 / 回退）复用已开的整课窗口；没有就建一个**不可见、不占任务栏、放到屏幕外**的窗口执行，完成后仍走原有产物卡；只有老师显式动作（点产物卡、`courseware.open`、`deck.play`）才把窗口显示出来（后台建的窗口按整课默认习惯最大化）。退出程序 / 关主窗口时自动收尾后台隐藏窗口，进程不会被隐藏窗口卡住。

**目标态里尚未做的部分（留待后续迭代，别当成已完成）**

- 会话 key **落盘格式未改**（仍为 `AgentSessionStore` 的 `cw:<路径>` / `scope:<工作区>`，保护既有会话索引）；只是进程内 `CurrentSession` 只有一份、跨入口共享。
- 面板宽度仍按窗口各自记忆（`AgentUiPrefs.GetPanelWidth`），未全局统一。
- **课堂建议落课件云未做（M1）**：课堂里改/生成/回退/切课件目前表现为工具不可用（模型收到受限提示）或播放器原有拒绝文案，尚未改成「已记为课堂建议」并落 `notes/`。
- 「另一窗口进行中 + 一键接管」未做专门横幅：当前是所有存活面板共享同一段实时输出，任一可见面板可直接点「停止」或继续操作。

---

## 6. 课堂边界与课堂建议（D7 落地）

**课堂中 AI 可以做**：拍照批改 → 临时讲评课件（不进课件库）、现场出变式题/随堂练习、翻页/跳页/定时翻页、讲解当前页、调讲题课件模块、**记课堂建议**。

**课堂中 AI 不能做**：改课件任何一页、生成正式课件、回退版本、切换课件库文件、写工作区文件/动教材素材。

**越界时不说「错误」**：「已记为课堂建议，下课后在备课里一键应用」。

**课堂建议载体**（关键：不能挂在会话上）

- 课件云目录下 `notes/<时间戳>-<guid>.json`，**一条一个文件**（避免整份覆盖丢条）。
- 内容：`{课件路径, 课时, 班级, 第几页, 老师原话意图, AI 建议(可选), 状态}`；**不存学生照片/作业内容**。
- 写入后交现有同步队列（离线记、联网补传）；同账号备课端打开课件时扫 `notes/` 提示「上节课 N 条课堂建议」。
- 应用走现有 `MergeConflictWindow`；冲突按 `id + updatedAt` 取新。
- 下课门挂在现有「课堂表现榜单」时刻（`LessonPlayerWindow.xaml.cs:795`），不新弹窗。
- 兜底（不进一期）：二维码一次性中转 / 导出文件。

---

## 7. 必须项（M1–M5，不做会出事）

| 编号 | 内容 |
|---|---|
| **M1** | 课堂边界 + 课堂建议（落盘、按课时+班级归档、下课门） |
| **M2** | 临时课件（讲评/变式题）过校验闸 `DeckPlan.Check` + 界面标「AI 生成 · 请核对」 |
| **M3** | 模型不可达时的降级：上课本地优先；不可达时降级为只读/离线讲评并在界面说人话 |
| **M4** | 上课前预检：课件是否已下载到本地、模型是否可达、麦克风/摄像头权限、内存余量、账号是否有效 |
| **M5** | 按账号灰度 + 反馈入口（截图 + 日志一键提交，复用 `ErrorClinic`） |
| **M6** | **跨形态后台任务**：任务生命周期独立于形态与视图（`TaskRunner`）；切换形态**不打断**；其它形态能看到进度（状态栏 / 角标）+ 完成通知 + 一键切回；挂起策略必须排除"有任务在跑"的视图 |

**已识别的连带风险（待办）**

- 多个 WebView2 同时开（课件/播放器/板书/AI/渲染量测）→ 视图级懒创建与后台挂起（复用 `TrySuspend/Resume` 经验）。
- 崩溃/断电恢复：课堂建议与上课状态（页码、揭示进度）必须落盘自愈。
- 多老师共用一体机：换账号要清屏（成绩、照片、家长码）；偏好按账号存。
- 隐私：统一「哪些数据出本机」策略与开关（现有课堂 `SkipCloudModelGate` 需复核）。
- 教材版权：高风险确认清单不能被「默认全自动」覆盖。
- 投影可读性：上课形态建议默认高对比/浅色。
- 无键盘场景：保留翻页笔契约（方向键 / PageUp / PageDown 转发，教具不得拦截这些键）。
- 国际化：新 UI 文案必须走 `LocaleManager` 资源。
- 录屏：AI 改动是否进录像要定。

---

## 8. 窗口迁移归类（方法）

68 个 `Window` 逐个归入四类：

| 类别 | 处理 | 首批 |
|---|---|---|
| **转视图** | XAML 根 `Window` → `UserControl`，注册进 `ViewHost` | 整课课件、课件编辑、课件库、教学工作台 |
| **降级 popover / 抽屉** | 选人、裁剪、标签、放大、手机输入等小工具 | 课堂选人、标签选择 |
| **保留浮层** | toast、拖拽幽灵、模态确认、便签、录屏控制条 | — |
| **删除** | 被新结构取代的窗口 | 迁移完成后统一清理 |

**迁移最大阻力不是 XAML**，而是三类耦合：跨窗口静态调用（`MainWindow.Primary?.Xxx()`）、模态 `Owner` 依赖、窗口尺寸/位置记忆。
→ 必须先有 `ViewHost` + 事件总线，再按工作区分批迁，不做大爆炸。

---

## 9. 分阶段路线与验收（每阶段可发版）

| 阶段 | 内容 | 验收 |
|---|---|---|
| **P0 地基**（本次） | Shell 基建：偏好存储、形态/密度状态、事件总线、视图注册表与 ViewHost 骨架、密度 token；**不动任何现有窗口** | Release 构建通过；DEBUG 自检通过；现有行为零变化 |
| **P1 备课工作区** | 课件库 / 整课 / 编辑 / 备课流水线 → 4 视图；~~AI 单例化~~（已完成 §11.5）；~~产物卡不自动跳窗~~（已完成 §11.6） | 同一课件在各入口是同一段对话（已达成）；AI 写课件不弹窗、点产物卡才开（已达成） |
| **P2 上课工作区** | 播放器 / 板书 / 课堂工具 → 视图；沉浸模式；唯一置顶；课堂边界 + 课堂建议（M1）；预检（M4） | 课堂建议跨设备可见；下课门可用；翻页笔不失灵 |
| **P3 阅卷 · 班级** | 小考 / 成绩 / 错题 / 题库 / 家长 → 视图 | 批改结果一键变讲评任务并回到上课工作区 |
| **P4 浏览形态收尾** | 网页视图与只读 AI 侧栏；形态切换与状态保持；D9 能力核对 | 浏览器能力无回退；切换不丢状态 |
| **P5 清理** | 删旧窗口类、更新引导（`GuidedTour`）、全量回归 | 业务窗口清零；触摸/一体机回归全绿 |

### 9.1 形态切换验收（每次发版都跑）

| 验收 | 标准 |
|---|---|
| 切换耗时 | < 1 秒 |
| 状态零丢失 | 标签、页码、填到一半的表单、已开的视图标签都还在 |
| **在跑任务不被打断** | 生成中途切形态再切回，任务继续、结果完整 |
| 退出收尾 | 关主窗口 / 退出程序时，（可能隐藏的）教学窗口被强制收尾，进程正常退出 |
| 资源 | 切走的形态挂起后内存不持续上涨 |

---

## 10. 风险与对策

| 风险 | 对策 |
|---|---|
| 一次性切换无退路 | 按账号灰度（M5）；云端保留旧包可回滚（`publish-update.ps1` 重登记旧版）；引导 + 一页新旧对照表 |
| 静态引用大爆炸 | 先建 `ViewHost`/事件总线，再按工作区分批迁；小工具优先降级 popover |
| 边讲边改的诱惑 | D7 已封死；未来如需放开，只做「仅本场临时层 + 默认关闭」开关，不写回课件库 |
| 68 窗口回归 | 视图冒烟自动化（能开/能关/状态恢复/无异常）+ 触摸回归清单；扩展 `Nova.Acceptance` / `Nova.DeckRegression` |
| 隐私与版权 | 统一出本机策略；教材片段上传保留高风险确认 |

---

## 11. Phase 0 交付清单（本次开工）

新增（全部为新增文件，零行为变更）：

- [x] `src/Nova.Browser/Shell/ShellPrefs.cs` —— 形态/密度/布局/视图状态持久化（原子写，独立于 `settings.json`）
- [x] `src/Nova.Browser/Shell/EventBus.cs` —— 带 owner 弱引用的事件总线
- [x] `src/Nova.Browser/Shell/IViewDescriptor.cs` —— 视图描述契约
- [x] `src/Nova.Browser/Shell/ViewHost.cs` —— 注册表 + Presenter 契约 + 视图状态
- [x] `src/Nova.Browser/Shell/ShellMode.cs` —— 形态状态与切换契约（Phase 1 接窗口）
- [x] `src/Nova.Browser/Shell/DensityManager.cs` —— 密度切换（资源字典）
- [x] `src/Nova.Browser/Shell/Density.Compact.xaml` / `Density.Touch.xaml` —— 密度 token
- [x] `src/Nova.Browser/Shell/ShellSelfCheck.cs` —— DEBUG 启动自检（总线/注册表/状态/密度读写）
- [x] `App.xaml.cs` 启动钩子：加载 Shell 偏好 + 形态 + 密度（3 行）

不改：任何现有窗口、现有设置读写路径、服务器代码。

**当前状态（2026-12-23）**

- Release 与 Debug 构建均通过（0 错误，仅原有 8 个 nullable 警告）。
- 运行时自检（`ShellSelfCheck`）**尚未执行**：Nova 正在运行（单实例），未替用户启动；Debug 下跑一次后看 `App.DataRoot/shell/selfcheck.log`。
- 过程中修掉两处：`x:Double` 在 WPF 不识别 → 改 `sys:Double`；`ViewHost` 字段名与 `Open` 方法冲突 → 字段改 `_open`。

---

## 11.1 P1.1 交付（2026-12-23）：教学形态 Shell 骨架

**新增**

- [x] `Shell/TeachShellWindow.xaml(.cs)` —— 教学形态主窗口：顶栏四工作区 + 密度开关 + 返回浏览；左导航（当前工作区已注册视图）；视图区（TabControl）；状态栏（教学上下文）
- [x] `Shell/TeachShellPresenter.cs` —— `IViewPresenter` 实现：标签承载、关闭、切焦点、视图状态保存/恢复
- [x] `Shell/ShellHost.cs` —— 形态切换：进入教学 / 返回浏览（浏览器主窗口不销毁，状态天然保留）
- [x] `Shell/ViewRegistry.cs` —— 工作区 id + 视图登记入口（**P1 当前故意为空**，避免出现"能点没内容"的假界面）

**改动（各 1–2 行）**

- [x] `App.xaml.cs`：启动登记 `ViewRegistry.RegisterDefaults()`
- [x] `MainWindow.xaml.cs`：`Ctrl+Shift+E` 进入教学形态（返回 `Ctrl+Shift+B`）

**契约扩展**

- `IViewDescriptor` 增加 `Workspace`；新增 `IViewStateful`（视图状态存取）；`ViewHost` 增加 `Descriptors` / `ClearPresenter`。

**状态（已实机验收）**

- Release + Debug 构建均通过（0 错误）。
- DEBUG 自检 7/7 PASS：EventBus 分发 / 退订、ViewHost 注册与查询、无容器不创建界面、视图状态读写、密度字典加载、形态往返。
- 界面实机验收（Computer Use，Debug 版）：
  - `Ctrl+Shift+E` → 教学形态窗口打开，顶栏四工作区 + 密度开关 + 返回浏览齐全；
  - 切「上课」→ 导航标题变「视图 · 上课」，空态提示「该工作区的视图尚未迁入（P1 进行中）」；
  - 密度开关 → 文案变「大按钮：开」，字号即时放大；
  - 状态栏教学上下文正确（学期 / 年级 / 学科 / 教材 / 章节）；
  - `Ctrl+Shift+B` → 教学窗口关闭，浏览器回到前台，两个标签与地址都还在（**状态不丢**）。
- 验收中发现并已修两处：
  1. DEBUG 自检把 `selfcheck.view` 留在真实注册表 → 导航冒出「自检」条目；已加 `ViewHost.Unregister`，自检结束同时清理写进偏好的状态。
  2. 密度只绑了字号 / 内边距、按钮高度不变 → 顶栏按钮补绑 `Shell.ControlHeight`。
- 验收后环境已复原：关闭测试实例，删除测试产生的 `shell/prefs.json` 与 `selfcheck.log`，用户数据目录保持干净。

---

## 11.2 P1.2 交付（2026-12-23）：第一个视图迁入——一键备课

**做法：复制 + 定点改写（不手抄 1100 行）**

- [x] 新增 `LessonPipelineView.xaml(.cs)`：原窗口内容整体搬成 `UserControl`
  - 去掉 `WindowChrome` / 尺寸 / `Owner` / `Closed`（改为 `Unloaded` 时停掉生成）；
  - `Close()` → `CloseRequested` 事件（宿主决定"关闭"意味着什么）；
  - 新增 `ShowTitleBar`（独立窗口要，教学形态标签里不要）；
  - 实现 `IViewStateful`（年级 / 学科 / 章节 / 课题 / 课时 / 三个开关）；
  - `new TeachingDocWindow(this…)` → `Window.GetWindow(this) ?? MainWindow`，并补空值保护。
- [x] `LessonPipelineWindow.xaml(.cs)` 改成薄外壳：保留标题 / 尺寸 / `WindowChrome` / `Owner`，内容就是同一个视图；现有入口（备课包 → 一键备整章）**一行未改**。
- [x] `Shell/ViewRegistry.cs` 登记 `deck.pipeline`（工作区 prep，单实例）。

**验证（实机）**

- DEBUG 自检 **9/9 PASS**（新增两项：已注册视图工厂可创建、一键备课独立窗口外壳可创建）。
- 教学形态导航出现「一键备课」→ 点开在标签里完整渲染（教材 / 章节 / 课题 / 课型 / 模型 / 动作卡 / 日志），自带标题栏已隐藏。
- 状态恢复：改「课题」→ 关标签 → 重开，值仍在。
- 过程中修掉两处：自检把探针视图算进工厂校验（跳过探针）；`TeachingDocWindow` owner 可能为 null 的警告（补保护）。

**已知限制**

- 独立窗口入口（备课包 → 一键备整章）本次只做了创建校验，未做人工点击验收。
- 视图状态只存文本与开关；下拉（教材 / 章节选择 / 模型 / 课型）不存，重开按上下文重建。

---

## 11.3 P1.2.1 交付（2026-12-23）：形态自由切换 + 不打断后台任务

**背景**：老师生成课件时只能干等，必须能切去浏览器（上网形态）——切换绝不能取消在跑的任务。

**修掉的隐患（原实现会咬人）**

- 原「切形态」= 关闭教学窗口，而视图把取消挂在 `Unloaded` 上 → **切走就把正在跑的生成取消了**。

**改法**

- [x] `ShellHost.ExitToBrowse()` 改为 `Hide()`（不销毁），`EnterTeach()` 改为 `Show()`；隐藏前 `SaveViewStates()`。
- [x] 新增 `IViewCancellable`（`IsRunning` / `CancelRunning`）；`LessonPipelineView` 实现它，**取消不再挂 `Unloaded`**。
- [x] 取消只在三处触发：显式关标签（`TeachShellPresenter.Dismiss`）、关独立窗口（外壳 `Closed`）、退出程序（`CancelAllRunning`）。
- [x] `TeachShellWindow`：关窗口前若有任务在跑 → `ConfirmDialog` 二次确认（"中止并关闭 / 继续等待"）；`ForceClose()` 供退出时跳过确认。
- [x] `ShellHost.Install(mainWindow)`：主窗口关闭 / 应用退出时强制收尾隐藏的教学窗口（否则进程不退）。
- [x] 自检挪到主窗口显示之后执行（否则它创建并关闭的窗口会成为"最后一个窗口"，导致启动即退出）。

**验证（实机）**

- 切走 → 枚举窗口确认教学窗口**存在且隐藏**（不是关闭）；切回 → **标签仍在、填的值仍在**（标签是运行时状态，证明实例存活而非状态恢复）。
- 自检 9/9 PASS；关主窗口 → **进程正常退出**。
- 过程中修掉：自检创建的窗口未关闭导致进程不退；随后又因关闭时机过早导致启动即退出（已挪到主窗口之后）。

**M6 剩余部分已在 §11.4 落地。**

---

## 11.4 P1.2.2 交付（2026-12-23）：M6 剩余部分——任务层 + 跨形态进度指示 + 挂起排除

**新增**

- [x] `Shell/TaskRunner.cs` —— 任务层：登记 / 进度 / 完成 / 取消（线程安全，事件走 `EventBus`）；`HasActive` / `Active` / `LastFinished`；`CancelOwnedBy(viewKey)`；`RunFakeAsync`（开发自测）。
- [x] `Shell/TaskIndicatorWindow.xaml(.cs)` + `Shell/TaskIndicatorHost.cs` —— 跨形态进度指示：教学形态隐藏（切到上网）时在右下角显示后台任务；结束后提示并 6 秒自动收起；点「查看」→ 切回教学形态并 `ViewHost.FocusInstance(owner)`。
- [x] `IViewTaskOwner`（视图登记任务的归属键）+ `ViewHost.FocusInstance(instanceKey)`。
- [x] `TeachShellPresenter`：打开视图时赋 `TaskOwnerKey`；显式关标签时 `TaskRunner.CancelOwnedBy(key)`（切换隐藏不会走到这里）。

**接线**

- [x] `LessonPipelineView`：`SetBusy` 同步任务开始/结束（被取消记为已取消）；`Step` 上报状态与估算进度；实现 `IViewTaskOwner`。
- [x] `MainWindow.ThrottleBackgroundTabs`：**有任务在跑时一律不挂起**（挂起会冻住渲染量测/轮询）。
- [x] `App.xaml.cs`：启动安装 `TaskIndicatorHost`；DEBUG 下 `NOVA_SHELL_FAKE_TASK=1` 或 `Ctrl+Shift+F12` 跑假任务自测。

**验证（实机）**

- 自检 **12/12 PASS**（新增：任务层生命周期、按视图归属取消、进度指示窗口可创建）。
- 假任务运行中：上网形态右下角出现指示器（`● 一键备课（自测） · 进行中 · 查看`）；结束后变「已结束」，6 秒后自动隐藏；点「查看」→ 教学形态窗口打开。
- 挂起排除为代码级改动（未做运行时验证）。

**已知限制**

- 任务结束状态只区分「成功 / 失败 / 已取消」，而视图侧统一按"未取消即成功"上报——长任务里抛异常时指示器会显示「已结束」（中性文案，不谎报成功），细节看视图内日志。
- 指示器只在上网形态显示；教学形态内不显示（P2 上课形态再定）。

---

## 11.5 P1.3 交付（2026-12-23）：AI 单例化——全进程一个助手运行时

**目标**：把原先 6 个入口各自 `new CoursewareAgentService`（6 份会话指针 / 运行态 / 模型 / 附件）改成**进程内只有一份**，并先把 D2（浏览只读）与 D7（课堂不改课件）的工具边界落到共享运行时上。

**新增 / 改动**

- 新增 `src/Nova.Browser/Agent/AgentRuntime.cs`：进程级单例 `AgentRuntime.Shared`，持有唯一 `CoursewareAgentService`；维护存活面板弱引用表与通知归属面板（`NotifyPanel`），把 `SharedStateChanged` 广播到所有存活面板；订阅 `ShellModeChangedEvent`，形态切换时立即刷新所有面板（含后台隐藏面板）的只读状态。
- `CoursewareAgentService.cs`：
  - 新增 `EnableSharedMode()`（仅 `AgentRuntime` 调用）：开启事件多播 `Subscribe` / `EmitToAll`、焦点宿主 `SetActiveHost`、本轮宿主固定 `CurrentRunHost`、`PromptModeForHost` / `ToolsForHost` 过滤。
  - 共享模式下 `EnsureSession` / `SyncContext` 不再因切窗口而替换非空 `CurrentSession`；会话只随显式动作（新建 / 切换 / 删除当前 / 采纳 / 绑定）改变。共享模式下任意面板可直接切换到任意历史会话（在课件窗口切到其它课件会话时顺带切窗口；浏览器 / 课堂不强开不强切）。
  - `SendAsync(userText, externalCt, originHost)` 增加可选 `originHost`：本轮 `ctx.Host` 固定为发起面板的宿主，焦点切走不影响本轮工具目标与宿主确认回调。
  - **独立 `new CoursewareAgentService(...)` 行为完全不变**（`Nova.Acceptance` / `Nova.DeckRegression` 继续使用原逻辑与提示词）。
- `AgentLoop.cs`：新增可选 `ToolSetProvider` / `PromptModeProvider`（默认 `null`，未设置时与原先逐字节一致）；每轮用当轮 `tools` 下发 schema、生成工具目录、查找并执行工具（未列出的工具执行层同样拦截）；`promptMode == "browse_ro"` 使用独立只读系统提示词，`browse_ro` / `classroom` 不注入备课任务催办块。
- `AgentChatPanel.xaml.cs`：`Attach` 改为连接 `AgentRuntime.Shared.Service`（保留原方法签名与所有公共 API）；窗口 `Activated` / `RefreshContext` 只上报焦点宿主；订阅 `SharedStateChanged` 同步历史 / 会话列表 / 附件 / 模型；`ConfirmAsync` 即使面板未 Attach 也走共享权限闸；`_sawRunStart` 让中途才初始化的面板在 `run_end` 后用完整历史对齐。
- `Web/Agent/app.js`：确认卡按 `permitId` 去重（配合 `gate_done` 多面板同步关闭）；`user_replied` 事件同步关闭各面板的等待提问卡；`state.running` 同步运行/停止按钮；`readOnlyMode` 驱动 `[只读]` 前缀、只读提示 tooltip、输入框 placeholder 与空对话提示。
- `TeachShellWindow.xaml(.cs)`：右侧新增 AI 助手栏（默认宽 400，顶栏「AI 助手」开关，支持预设宽度与收起），实现 `IAgentHost`（`Scope = "teach"`，课件读写走 `AgentDeckBridge`）。

**工具与提示词边界**

| 场景 | 判定 | 可用工具（除模型直接问答外） | 行为 |
|---|---|---|---|
| 浏览只读 `browse_ro` | `ShellMode == Browse` 且宿主 `Scope == global`（或 `MainWindow`） | `context.get` / `web.search` / `memory.read` / `user.ask` / `file.list` / `file.read` / `file.search` / `file.hash` | 不改课件、不写课件库、不开教学窗口；提示点「教学」（Ctrl+Shift+E）跨界 |
| 课堂 `classroom` | 宿主实现 `IAgentReviewHost` 或 `IAgentPlaybackHost` | `classroom.review/show/lecture`（需 `IAgentReviewHost`）、`classroom.page`（需 `IAgentPlaybackHost`）+ `context.get` / `deck.read` / `deck.page` / `sleep` / `user.ask` / `web.search` / `memory.read` / 只读文件工具 | 工具层不提供改/生成/回退/切课件/写文件；播放器原有硬拒绝保留作第二道防线 |
| 教学全量 | 其余（教学 Shell、备课形态、整课/编辑/课件库/工作台窗口） | 全量课件/教具/文件/联网/记忆/任务工具（不含未对应的 `classroom.*`） | 与原先课件助手能力一致 |

**验证**

- 构建：Debug / Release 均 **0 错误、8 个既有 nullable 警告**（无新增警告）。
- 回归：`tests/Nova.DeckRegression` **全部通过**（覆盖独立服务会话粘性 / 跨课件切换提示 / 系统提示词稳定性与全局侧栏课件提示词）。
- 启动自检：15/15 PASS（新增 3 项：多面板共享同一运行时与 Service 且不改 `CurrentSession`、焦点切换只改宿主不改会话、三种形态工具过滤正确）。
- 实机（隔离便携数据目录，零 LLM token 消耗；测试后已原样还原会话目录、`ui.json` 与 shell 偏好）：
  1. 主窗口打开 AI 侧栏 → 显示 `[只读] 当前网页：…`、只读输入提示与只读空态文案。
  2. `Ctrl+Shift+E` 进教学形态 → 右侧 AI 栏自动出现（`教学：教学 Shell`），模型与主窗口侧栏一致；主窗口在后台未点击的情况下也立即摘掉 `[只读]`（事件广播生效）。
  3. 在教学窗口侧栏把模型从 `Qwen3.8-27B…` 切为 `deepseek v4.1 flash`（不发请求）→ 主窗口侧栏模型按钮立即同步为 `deepseek v4.1 flash`（未触碰主窗口）。
  4. 点「返回浏览」→ 教学窗口隐藏保活（`list_apps` 中不再可见、进程仍同 pid），主窗口立即激活并恢复 `[只读]` 与只读输入提示。

**本轮明确未做**：产物卡点击才开（`AgentDeckBridge` 自动打开/复用整课窗口仍保留）、课堂建议落 `notes/` 上云（改/切课件仍返回拒绝而非记待办）、面板宽度跨窗口统一、「另一窗口进行中」横幅。未 git 提交。

---

## 11.6 P1.4 交付（2026-12-23）：AI 写课件不弹窗 + 产物卡点击才开

**问题**：AI 产出 / 修改课件时，`AgentDeckBridge` 会确保存在一个整课窗口再委托执行——没有就**新建并显示**，老师正在上网或备课时会被突然出现的窗口打断。

**改动**

- [x] `Agent/AgentDeckBridge.cs`：后台读写（`GenerateAsync` / `ApplyAsync` / `GetYamlAsync` / `RevertAsync`）改为 `show: false`——已有整课窗口就复用，没有就建一个**不可见、不占任务栏、放到屏幕外**的窗口执行，建好立刻 `Hide()`；显式动作（`OpenAsync` / `PlayAsync`）仍显示窗口。
- [x] 新增 `OpenForUserAsync`：老师点产物卡时走这条（允许显示窗口），`AgentChatPanel.OpenArtifactAsync` 改用它；AI 工具路径不会走到。
- [x] 记录后台隐藏窗口集合：显式打开时还原成可见、居中、最大化；退出程序 / 关主窗口时自动关闭隐藏窗口，避免进程退不出去。
- [x] **修掉一个已存在的缺陷**：整课窗口 XAML 改成默认 `WindowState="Maximized"` 后，桥接层 `ShowActivated=false` + `Show()` 会抛「ShowActivated 为 false 且 WindowState 设置为 Maximized 时无法显示窗口」——也就是 AI 在没有已开整课窗口时自动开窗本来就会失败。现在创建时先置 `Normal` 再 `Show()`，显示路径在 `Loaded` 之后再恢复最大化。

**验证（隔离环境，不碰真实数据）**

- 用独立 `NOVA_DATA_DIR` 起干净实例（不登录、不碰课件库与云端），DEBUG 入口 `NOVA_BRIDGE_CHECK_YAML` 用仓库里的金标准 `lesson-5.1.1.yaml` 走一遍后台生成，结果写 `shell/bridge-check.log`：
  - 后台生成：`outcome.Ok=True`，课件正确落到 `cloud/local/第5章 一元一次方程/整课-5.1.1 从算式到方程（第1课时·方程）.html`，**整课窗口数=1、其中可见=0**（没有弹窗）。
  - 显式打开：`Ok=True`，**窗口数仍为 1（复用而非新开）、可见=1、窗口状态=Maximized**。
  - 退出收尾：关闭主窗口后进程正常退出（隐藏窗口被收尾）。
- 回归：`Nova.DeckRegression` 全部通过；Debug / Release 均 0 错误、8 个既有警告。验证用的隔离数据目录已删除。

**边界（有意保留）**

- 「显式打开 / 播放」仍会显示窗口：`courseware.open`、`deck.play`、点产物卡都属于老师明确要「打开这份课件」的语义，不算自动跳窗。
- 产物卡本身沿用现有实现（关键产物才出卡、点击在 Nova 内打开），本轮没有改卡片样式。

---

## 12. 变更记录

- 2026-12-23 初稿：背景证据、目标与决策 D1–D9、形态/Shell/视图契约、课堂边界与课堂建议、必须项 M1–M5、迁移归类、P0–P5 路线与验收、风险对策；Phase 0 开工。
- 2026-12-23 P1.1：教学形态 Shell 骨架（顶栏四工作区 / 导航 / 视图区 / 状态栏 / 密度开关）+ `ViewHost` 容器 + 形态切换；实机验收通过。
- 2026-12-23 P1.2：第一个视图迁入（一键备课）——内容视图化、独立窗口改薄外壳、登记 `deck.pipeline`；状态保存/恢复实机验收通过。
- 2026-12-23 决策更新：形态由两态改**三态**（上网 / 备课 / 上课），并定为**自由切换**（D1 修订 + D10 切换不销毁/任务不打断 + D11 形态即配置）；新增必须项 M6 与「§9.1 形态切换验收」。
- 2026-12-23 P1.2.1：修掉"切形态会取消在跑任务"的隐患（切换改隐藏保活 + `IViewCancellable` + 退出收尾 + 关窗确认）；实机验收通过。
- 2026-12-23 P1.2.2：M6 剩余部分落地——`TaskRunner` 任务层 + 跨形态进度指示（右下角浮窗 + 一键切回）+ 有任务在跑时不挂起；自检 12/12，实机验证通过。
- 2026-12-23 P1.3（提前插入 AI 单例化）：`AgentRuntime` 进程级单例运行时，6 个 AI 入口 + 教学 Shell 右 AI 栏共用同一会话/模型/附件/运行态；事件多播与确认卡同步、焦点切换不换会话不打断本轮、浏览形态只读（D2）与课堂工具受限（D7）落地；产物卡禁止自动跳窗与课堂建议落云留待后续。自检 15/15，回归全过，实机验证通过。
- 2026-12-23 P1.4：AI 写课件不再弹窗——后台读写用不可见窗口执行，显式打开/播放才显示；顺带修掉「整课窗口默认最大化 + ShowActivated=false 导致 AI 自动开窗必失败」的既有缺陷。隔离环境验证通过（后台生成可见窗口=0、显式打开复用窗口并最大化、退出正常收尾），回归全过。
