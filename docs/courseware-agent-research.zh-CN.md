# 课件智能体研究记录（灵犀样式 → Nova 内嵌）

> 日期：2026-12-19 · 状态：**方向已确认，实施规格见 [courseware-agent-spec.zh-CN.md](./courseware-agent-spec.zh-CN.md)（未实施）** · 范围：为 Nova 浏览器设计"课件制作与修改智能体"
> 一句话：**在 Nova 内做一个"课件专员"**——嵌入、不独立成 App；复用现有契约/编译器/修订闭环；本地模型优先、无排队、离线可用；借鉴灵犀与本地已有 agent 资产，不照搬其沙盒与插件市场。

---

## 0. 一页纸结论

| 问题 | 结论 |
|---|---|
| 做不做？ | 做，但**只做课件域**，不做通用全能智能体 |
| 形态 | 嵌入 Nova（三栏全屏工作区）；内核与 UI 解耦，未来可拆本地服务 |
| 要不要 fork 开源 coding IDE | **不要**。当设计参考（交互/loop/审批/回滚），不移植代码、不引入 Node/Python 运行时 |
| 灵犀怎么参考 | 参考其"对话 + 工具 + 技能 + 沙盒 + 产物预览"体验；**不复刻**云端决策回路、ACL 沙盒、技能市场 |
| 本地模型慢/受限怎么解 | 自持 agent loop；大部分校验走确定性代码（0 token）；本地模型三级降级；页级补丁而非整份重写 |
| 起点 | 复用 Nova 现有 `contract/` + `DeckPlan` + `DeckRevisions` + `LessonMerge` + 编辑器 sidecar；参考本地 Nova Game Studio / Nova Studio 的 agent 内核 |
| 量级（粗估） | MVP 约 2–4 人周；可用版约 1–2 人月；完整灵犀式体验 3–6 人月起 |

### 0.1 已确认决策（2026-12-19，详见实施规格 §0）

- **UI**：WebView2 承载对话区；WPF 管全屏三栏（默认最大化 + F11 真全屏，三栏可拖可折叠、记布局）；「新建整课」长表单收进抽屉保留入口。
- **范围**：MVP **生成 + 修订一起上**；V1 保留整课生成页与课件编辑页两个窗口、**会话按课件路径共享**（编辑页 V2 再收进中间画布视图）。
- **生成**：**模型直接写 `lesson.yaml`**，复用现有 `LessonPipeline` 提示词、教材约束、双闸与自动修复。
- **教材**：**索引优先 + 缺索引时从 PDF 提取**（当前 `source.pdf` 为**有文字层**；可按需截图/裁切图形）；原稿 > 教材 > 模型知识；教材原文只存本地。
- **目录**：Nova 课件库 + 指定工作区（桌面灵犀工作区）双支持。
- **外部教具**：V1 做到**从零写 HTML**；验收 = 确定性检查（`aid.lint` + WebView2 渲染矩阵/DOM 量测）为主 + 识图辅助（本地模型按多模态对待）。
- **模型**：**本地默认 + 云端手动切换**；向云端发送教材/课件片段先确认。
- **权限**：**默认全自动，仅高风险确认**；普通修改自动应用 + 变更卡 + 可回退。高风险 = 删除页/整课、覆盖老师编辑、写文件/换教具素材、导出/共享/上云、向云端发送教材/课件片段。
- **入口**：整课窗口、编辑窗口、课件库/工作台、浏览器全局侧栏；全局侧栏是**同一助手按上下文切换**（普通网页只做通用问答，不碰课件数据）。
- **下一步**：已出实施规格 [courseware-agent-spec.zh-CN.md](./courseware-agent-spec.zh-CN.md)（架构/数据结构/工具接口/生成修订教材教具流程/UI/里程碑/验收评测集）。

---

## 1. 起点与痛点（为什么自建）

灵犀（WPS 灵犀）用起来不错，但：

1. **不充值不友好**（额度/智点/排队）；
2. **对本地大模型限制大、估计排队模式**，一个任务要很久；
3. 换用其云端大模型快很多；
4. 由此萌生**自建课件智能体**的念头。

目标：不充值、本地模型可控、无排队、教室离线可用、与 Nova 课件体系深度耦合。

---

## 2. 灵犀解剖（参考，不是照搬）

安装目录：`D:\lingxi-desktop`（v2.0.0 / app-server 7.7.0）。运行数据：`%APPDATA%\WPS 灵犀\`。

### 2.1 组成

| 层 | 形态 | 说明 |
|---|---|---|
| 壳 | Electron | `resources/app.asar`：主进程 + 对话/画布/任务中心等大量渲染层组件 |
| 大脑 | `app-server`（`lingxi.exe`，约 128MB） | Go 编写；会话、工具循环、技能、连接器 |
| 技能 | `app-server/skills/*`、`builtin_skill/*`、`skills_cloud/*.sandbox` | `SKILL.md + scripts/ + references/ + assets/`；`serverdir/target_skills` 用符号链接按需挂载；`skill-creator` 教模型新建技能 |
| 连接器 | `connectors/catalog.json` + `@modelcontextprotocol/sdk` | 邮箱、飞书、钉钉、GitLab、地图等；`browser_plugin_enabled` 开关 |
| 沙盒 | `lingxi-sandbox-setup.exe` / `lingxi-sandbox-runner.exe` | 见 2.2 |

### 2.2 沙盒与"自己写工具"

- 不是虚拟机/容器，而是**Windows 本地专用账户 + 文件系统 ACL 白名单 + 在线/离线双身份**：
  - `app-server-data\state\sandbox-runtime\.sandbox\setup_marker.json` 显示创建了 `LingxiOffline` / `LingxiOnline` 账户、`allow_local_binding:false`、`proxy_ports`、`read_roots` / `write_roots`；
  - `sandbox.*.log` 可见每次执行前 `granting read ACE ... for sandbox users`、`setup refresh: processed N write roots`、拉起 `lingxi-sandbox-setup.exe` / `lingxi-sandbox-runner.exe`；
  - 运行态目录有 `.sandbox`、`.sandbox-bin`、`.sandbox-secrets`、`cap_sid`。
- 本质是**通用 coding agent 的壳**（bash + 文件读写 + todo + 记忆 + skills）套到办公文件上。课件会话 `sessions\12296458517348584\rollout.jsonl`（约 51MB）里工具调用统计（约）：

  | 工具 | 次数 | 用途 |
  |---|---|---|
  | `bash` | 2865 | 探测文件、临时写 `python -c` 解析/校验/渲染 |
  | `file`（read/write/edit） | 692 | 读写 `lesson.yaml`、教具 HTML、记忆 |
  | `view_image` | 409 | 看渲染截图做目检 |
  | `create_widget` | 186 | 产物卡片/画布 |
  | `todo_write` | 176 | 任务清单 |
  | `memory_edit` | 80 | 长期记忆 |
  | `python_cell_exec` | 47 | 沙盒 Python 片段 |
  | `web` | 21 | 联网检索 |

- 实际行为：在 `lingxi-claw\<时间戳>` 或桌面课件工作区里写 `_inspect/`、`work/` 与临时脚本；用 Python 读 `D:\Nova\data\cloud\...\整课课件\*.json/.html`；用 Playwright/node-canvas 截图矩阵验收教具；甚至 `pip install pywin32`、`playwright install`、`npm install canvas` 来补齐验证能力。
- "下载插件"实际分三类：**技能包挂载**（预置/云端/内置）、**沙盒里 pip/npm 装依赖**、**MCP/连接器**。不是运行时从市场下载第三方代码。

### 2.3 云边分工（重要）

`G:\vllm_5090D\lingxi-mcp-research.md` 的逆向结论：**MCP/连接器的配置与进程管理在本地，Agent 决策回路在云端**（会话/消息/custom_model 载荷上行）。这解释了本地模型在灵犀里为何受限/慢。自建把 loop 放本地才有解。

---

## 3. Nova 现状（可复用底座）

| 能力 | 位置 | 说明 |
|---|---|---|
| 写作/装配契约 | `src/Nova.Browser/Contract/ContractPack.cs`、安装目录 `contract/` | schema + 字段说明 + 提示词规则 + 示例；外部灵犀也读它 |
| yaml → 课件编译/校验 | `DeckPlan.cs`、`DeckPlan.Build/Check/Warnings.cs` | `BuildLessonFromYaml(trustPlan:true)`；双闸、版面预算提示、自动修复；880+ 条回归 |
| 修订闭环 | `DeckRevision.cs`、`WholeLessonWindow.xaml` 的 `RevPanel` | 意见 → 模型改 yaml → 双闸 → diff → 接受才保存；含页面级补丁 `PageTurnPrompt/MergePagePatch`、自动打磨、历史回退 |
| 生成管线 | `LessonPipeline.cs`、`WholeLessonWindow.xaml.cs` | 教案 → 动作卡 → 整课课件；教材索引、联网参考、自检 |
| 课件编辑与 sidecar | `CoursewareEditorWindow.xaml.cs`、`DeckEditorHtml.cs`（约 389KB） | 改字、换图、自由图形/图片、分栏、裁剪、组合锁定、调序、环节调整；保存写 sidecar |
| 数据真源与合并 | `LessonMerge.cs`、`DeckSources.cs` | **sidecar 是唯一真源**，`lesson.yaml` 是作者侧源；yaml 重装/修订走三方合并（base/old/fresh），冲突默认保留老师、可按页选 yaml；`MergePending` 角标 |
| 外部教具 embed | `ContractPack.cs`、`DeckPlan.Check.cs`、`docs/lingxi-output-contract.zh-CN.md §2.12` | 自包含 HTML，单文件、零外链、≤5MB，构建时内联进 `sandbox iframe srcdoc`；亮暗主题、操作/批注切换；缺包间/参数有校验 |
| LLM 客户端 | `LlmClient.cs`、`AppSettings.cs` | OpenAI 兼容流式对话；多端点 `LlmEndpoints`、本地/云端独立 key、并发/输出上限等设置；**尚无 tool calling** |
| 插件先例 | `src/Nova.Browser/renderers/journey.js`、`journey.editor.json` | 渲染器插件协议，可作为"教具模板库"的形态参考 |
| 窗口布局 | `WholeLessonWindow.xaml` | 现状 1180×800 两栏：左 340 课件库，右"新建整课"长表单 + 固定底栏 + 折叠修订面板 |

---

## 4. 本地已有参考资产（比开源 IDE 更贴近）

| 项目 | 可用资产 | 对 Nova 的用法 |
|---|---|---|
| `G:\fxl\nova-game-studio` | `core/nova_core/agent.py`（三端共用 agent loop：流式、tool_calls 分片归位、assistant/tool 成对、空回复判定、截断续写 1 次、问句收尾续做 1 次、stop/steer、上下文裁剪）；`gate.py`（审批闸：off/safe/all、allow/always/trust/deny、SSE 事件、挂起无超时）；`ctxbudget.py`、`fsguard.py`、`skills.py`、`chat_log.py`、`llm.py`；`web/` + `panel/shell.py`（共享 Web 对话 UI + 可选悬浮窗，"只是一张脸"）；`orchestrator/chat.py`、`board.py`（总管派活/交付看板） | **Agent 内核与审批闸的首要搬运蓝本**；Web 面板可作 WebView2 侧栏参考 |
| `G:\vllm_5090D`（Nova Studio） | `launcher/api/services/assistantService.ts`（会话持久化、token 预算裁剪、工具循环，**本地模型三级降级**：原生 tool-calling → 文本工具调用解析 `assistantTextTools.ts` → 退化 RAG 预检索）；`contextCompressor.ts`、`reasoningStreamProcessor.ts`、`webSearch.ts`、`skillService`/`mcpService`；前端 `AssistantPanel.tsx`（46KB）、`lib/assistantApi.ts`、`pages/Extensions.tsx`、`settings/AssistantSection.tsx` | 解决"本地模型限制大"的现成方案；侧栏信息架构参考 |
| `G:\pycharmFiles\SiZhu_BaZi`、`G:\bazimingli`、`G:\build\云襄命理 测试版` | `ai_agent_interactive_demo.py`、`character_interaction.py`、`personality_traits.py`、`bazi_assistant_main_window.py`、`lLM_studio_client_messenger.py`、`message_center.py`（事件总线）、`chat_history.json` | 参考"消息中心 + 人格/记忆 + 会话历史"；业务不要带。云襄命理云端源码不在本机（桌面只有知识点资料），如需 QQ 式多会话再取 |
| `G:\vllm_5090D\lingxi-mcp-research.md` | 灵犀 MCP/连接器逆向底稿 | 云边分工、连接器/加密配方参考 |

---

## 5. 设计决策

### 5.1 形态：嵌入 Nova，内核可拔插

- **产品形态**：Nova 内的对话式助手（侧栏/助手窗口），**不做独立 App**；因为价值在与课件库、编译器、编辑器 sidecar、教学工作台深度耦合，且模型配置/密钥统一。
- **实现分层**：
  - MVP：同进程 `CoursewareAgent`（工具注册 + 对话循环 + 流式事件），WPF 侧栏消费事件流；
  - 预留边界：内核与工具/事件协议不粘在窗口里，未来可原样迁到本地 helper 进程（命名管道/回环 HTTP + token），供沙盒、定时任务、手机端、CLI/批量复用；
  - 参考 Game Studio 的"插件后端 + 可选悬浮窗"形态。
- **不引入 Node/Python 运行时**进 Nova 安装包；把 Python/TS 资产按设计**移植成 C#**，事件名/状态机保持一致以便对照单测。

### 5.2 界面：默认最大化 + 三栏可拖 + IDE 交互范式

- 窗口：**默认最大化**（`WindowState=Maximized`），`F11` 真全屏；记住上次窗口状态/位置/各栏宽度；小屏自动回退。
- 布局（左库 / 中画布 / 右对话）：

```
┌──────────────────────────────────────────────────────────────┐
│ 顶栏：课件库 · 当前课件 · [生成][修订][问答] · 模型 ▾ · ▶播放 │
├──────────┬───────────────────────────────────┬───────────────┤
│ 课件库    │  中间画布                          │  对话侧栏      │
│ (240~420)│  · 页缩略图栅格 / 选中页大图预览      │  · 消息流      │
│ 可收起    │  · 点页选中 → 自动成为 @第N页        │  · 计划/工具卡 │
│          │  · 生成中进度 / 空态新建向导          │  · 变更集卡    │
│          │  · 可切「预览 / 精细编辑 / 生成参数」  │  · composer    │
└──────────┴───────────────────────────────────┴───────────────┘
```

- "可拖动"分三层：L1 三栏 `GridSplitter` 可拖宽/折叠/双击复位/布局持久化；L2 页缩略图拖拽排序、预览缩放平移、输入区可拖高；L3 面板浮动停靠（后置，必要时引轻量 docking 库）。
- 借鉴 AI 编程 IDE 的交互模式：
  - 流式消息；`@当前课件` / `@第3页` / `@这份教案` / `@教具` 上下文 chip；
  - 模式：对话 / 修订 / 生成；多步任务先出**计划卡**（提纲→各环节→校验→打磨→保存）；
  - **工具调用折叠卡**（`读取课件(19页)`、`校验(0错2警告)`、`渲染预览`）；
  - **变更集卡片**：按页显示 +新增 / −删除 / 改字段，支持按页勾选接受/拒绝，技术细节（yaml）默认折叠；
  - checkpoint/回滚（对应 `DeckRevisions` 历史）；slash 命令（`/生成整课`、`/打磨到全绿`、`/校验`…）；模型选择器；停止/取消；校验失败卡片带"让 AI 修复"；
  - `WholeLessonWindow` 的开窗"新建整课"长表单**降级为向导/抽屉**，现有控件与业务逻辑复用，不重写。
- 课件域差异：老师不是程序员（弱化工具/路径/日志术语）；必须能预览/播放该页；保留老师接受权。

### 5.3 生成页与编辑页的关系

**要处理**，以数据层规则为准：

| 老师/智能体要做的 | 写哪一层 | 走什么 |
|---|---|---|
| 换例题、改答案/揭示、加页删页、改页型、几何、卡片、环节、分钟 | `lesson.yaml`（语义层） | `DeckRevisions` 补丁 → 双闸 → `LessonMerge` 合并进 sidecar |
| 自由画布、自由图形/图片、分栏、裁剪、组合锁定、拖拽排版 | sidecar（版式层） | 编辑器 sidecar 结构化命令 |
| 只查看/播放 | 不写 | — |

- **sidecar 为唯一真源，`LessonMerge` 为唯一合并入口**；不允许智能体绕过合并直接重编覆盖。
- **单写入者**：生成/接受修订时锁住该课件编辑；编辑页未保存时阻止重装覆盖；冲突按页让老师选。
- **会话按课件路径共享**（不按窗口）：从整课页进入编辑后对话历史可延续。
- **统一修订历史**：每轮保存 sidecar 快照 + 来源（生成/对话/手动编辑），无论从哪改都能回退。
- 中期把 `CoursewareEditorWindow` 收成中间画布的"精细编辑"视图；生成/编辑两个窗口逐步收敛为一个工作区 + 一个助手。

### 5.4 Agent 运行时与本地模型策略

- 移植 `agent.py` 的关键规则：`assistant(tool_calls)` 后必须紧跟对应 `tool` 结果；流式工具分片按 index 归位；空回复视为故障；截断续写/问句续做各限一次；可 steer/abort；按 token 预算裁剪历史。
- 工具结果用**结构化** `{ok, summary, data}`（改掉 Game Studio 用"失败词"判红绿的约定弱点）。
- 审批闸移植 `gate.py`：`off/safe/all`；`allow/always/trust/deny`；SSE 事件统一（建议事件名沿用 `delta/tool_start/tool_done/pending/permit_done/tool_rejected/allowed_changed/run_end`）；只读自动、修改确认、会话内 always、落盘 trust；挂起不超时。
- **本地模型三级降级**（参考 Nova Studio）：
  1. 原生 tool_calls；
  2. 模型输出文本工具块 → Nova 解析执行；
  3. 退化单轮结构化输出（例如只输出页级 yaml 补丁）+ 校验报错重试 1–2 次。
  课件修改大多数只需第 3 档：轮次少、输出短、校验确定性。
- 上下文工程：只送相关页/选区 + 结构摘要，不送整份 HTML；稳定前缀（契约 + 工具 schema）复用 KV cache；版面校验先用 DOM/几何测量，必要时才用识图模型。
- 模型路由：`LlmEndpoints` 多端点；本地默认，困难创作可手动切云端；按阶段可选模型。

### 5.5 工具清单（白名单，MVP）

- `read_deck`：课件列表/元数据/页级摘要/yaml；
- `patch_pages`：页级 yaml 补丁（复用 `DeckRevisions.PageTurnPrompt/MergePagePatch`）；
- `validate_deck`：双闸 `Check` + 版面预算提示；
- `auto_polish`：把报错喂回模型打磨（现有"自动打磨到全绿"）；
- `render_preview`：渲染单页/整课预览与版面量测；
- `accept / reject / undo`：变更集与修订历史；
- `import_source`：教案/原稿/页级规划/已有 yaml（复用现有导入）；
- 后期：`search_textbook`、`sidecar_edit`（结构化命令）、`aid_*`。

### 5.6 外部教具（embed）撰写

- **三档，模板优先**：
  1. 参数化教具模板（正方体展开图折叠、拖拽卡片、滑块联动、相交线/角平分线实验室、数轴、天平方程、三视图…）：模型只填配置；
  2. 模板修改/组合；
  3. 从零写 HTML/SVG/Canvas/JS（强模型可行，本地模型作兜底，需自动验收+多轮修复）。
- 决策规则：能用内置 `geo` / `widget` / 卡片表格解决的不写 `embed`；仅重交互（自由拖点、3D、仿真）才走教具。
- 验收工具链（缺一不可）：
  - `aid_lint`：单文件、零外链、≤5MB、无 `eval`、Pointer Events + `touch-action:none`、命中区 ≥44px、无 hover 依赖、可重置、响应 `data-theme`/`proj`；
  - `aid_render_matrix`：用 Nova 自己的 WebView2 在宽矮/窄高/投影/亮暗 × 初始/交互后/重置 下截图 + DOM 越界/溢出/重叠量测（无需 Playwright，离线）；
  - `aid_import`：拷入 `assets/教具/`，写回 `embed`，触发双闸 `Check`。
- 安全：教具代码是模型生成的，lint 强制约束，保留可回退/审批。

### 5.7 明确不做的事

- 不 fork/嵌入开源 coding IDE 或其运行时；
- 不做独立桌面 App（除非未来目标变成通用办公智能体）；
- 不做"全能智能体"（办公/IM/浏览器自动化/技能市场）；
- MVP 不开放 bash / 任意脚本沙盒；确实需要时再作为独立受限能力另立项；
- 不运行时从市场下载第三方技能代码；技能/教具模板优先内置、签名/校验。

---

## 6. 路线图与量级（粗估）

| 阶段 | 内容 | 量级 |
|---|---|---|
| **V1 / MVP** | 右栏改对话流；空态挂现有新建表单；生成/修订以消息卡呈现；迁移最小 agent loop + 审批闸；页级补丁 + 双闸 + 接受/回退；本地模型三级降级 | 约 2–4 人周 |
| **V2 / 可用版** | 结构化变更集卡（按页接受）、`@第N页` 上下文、预览缩略图、修订历史切换、三栏可拖/布局持久化、常用 sidecar 编辑命令 | 约 1–2 人月 |
| **V3 / 完整** | 抽通用 `AgentChatPanel` 复用进课件编辑器；教具模板库 + `aid_lint/aid_render_matrix/aid_import`；从零生成+视觉自检；计划卡/断点恢复；批量任务 | 3–6 人月起，持续迭代 |

（量级为粗估，重点看范围而非日历时间；实施前先用 10–20 条真实老师意见测本地模型首轮速度与成功率。）

---

## 7. 红线与验收

1. 任何修改走 sidecar + `LessonMerge` 链路，不丢老师编辑；冲突按页可选。
2. 老师接受权不可绕过（模型只提议，接受才落盘）。
3. 教室**断网可用**；课件单文件；教具零外链。
4. 同一课件同一时刻只有一个写入者；跨窗口检测变更并重载。
5. 提示词/契约以 `contract/` 为只读真源，不散落重复规则。
6. 验收指标建议：生成到可上课时间、修订轮次与接受率、本地模型响应/成功率、课件播放无空白/无越界。

---

## 8. 关键路径索引

- Nova：`src/Nova.Browser/Contract/ContractPack.cs`、`DeckPlan*.cs`、`DeckRevision.cs`、`LessonMerge.cs`、`DeckSources.cs`、`LessonPipeline.cs`、`WholeLessonWindow.xaml(.cs)`、`CoursewareEditorWindow.xaml.cs`、`DeckEditorHtml.cs`、`LlmClient.cs`、`AppSettings.cs`、`renderers/journey.js`、`docs/lingxi-output-contract.zh-CN.md`、`docs/whole-lesson-experience-plan.zh-CN.md`。
- 本地参考：`G:\fxl\nova-game-studio\core\nova_core\{agent,gate,ctxbudget,fsguard,skills,chat_log,llm}.py`、`panel/`、`web/`、`orchestrator/chat.py`；`G:\vllm_5090D\launcher\api\services\assistantService.ts`、`vllm-launcher/frontend/src/components/AssistantPanel.tsx`；`G:\pycharmFiles\SiZhu_BaZi\`；`G:\vllm_5090D\lingxi-mcp-research.md`。
- 灵犀证据：`D:\lingxi-desktop\resources\app-server\app-server-windows-amd64.zip`（`builtin_skill/*`、`skills/*`、`connectors/*`、`service/*.exe`）；`%APPDATA%\WPS 灵犀\app-server-data\state\sandbox-runtime\.sandbox\setup_marker.json`；`...\sandbox-runtime\.sandbox\sandbox.*.log`；`...\state\accounts\<uid>\sessions\12296458517348584\rollout.jsonl`。

---

## 9. 待定问题 / 下一步

方向类问题已在 2026-12-19 问询中收敛（见 §0.1 与实施规格 §0）。仍待实施前确认的细节统一记在
[courseware-agent-spec.zh-CN.md](./courseware-agent-spec.zh-CN.md) §13，包括：默认本地模型名/端点与
原生 tool calling、多模态识图实测（默认模型直接跟随 Nova「设置 → 本地 AI」）；多会话列表形态；全局侧栏快捷键/位置；课件库批量任务；
sidecar 常用命令范围；PDF 文本抽取选型（PdfPig vs 预构建索引）；联网参考开关。

---

## 10. 变更记录

- 2026-12-19：initial，记录灵犀解剖、Nova 现状、本地参考资产、设计决策与路线图。
- 2026-12-19（二轮）：完成需求问询并锁定决策（§0.1）；新增实施规格 `courseware-agent-spec.zh-CN.md`。
- 2026-12-19（三轮）：动工 V1 首版（M1 最小闭环），详见 §11。
- 2026-12-19（四轮）：教材 PDF 提取（`textbook.ensure_index`）、`deck.render`（离屏渲染 + 版面量测）、外部教具 `aid.*` 工具链落地。
- 2026-12-19（五轮）：多入口接入（课件编辑窗口、课件库、浏览器全局侧栏 Ctrl+Shift+A）与共享会话/历史恢复。
- 2026-12-19（六轮）：`deck.page`、`textbook.figure` 落地；切云端模型发送课件数据前弹确认卡。
- 2026-12-19（七轮）：整课窗口 F11 真全屏、助手分栏布局持久化；回归补 Agent 核心逻辑测试 19 项。
- 2026-12-19（八轮）：整课窗口中间区改为「画布（页缩略图 + 选中页大图）+ 新建整课表单」双层，接入离屏渲染缩略图与 `@当前页` 联动。
- 2026-12-19（九轮）：助手修订遇到老师编辑冲突改走对话确认卡（`deck.conflict`，替代模态窗）；教学工作台接入右侧助手（`scope=workbench`，与课件库共享只读会话）。
- 2026-12-19（十轮）：`deck.play`（播放器定位到指定页）与 `user.ask`（对话追问卡 + 可点选项）落地。
- 2026-12-19（十一轮）：用七上数学 1.1《正数和负数》做真实评测；修复教材索引分节与文本提取、教材正文依据、生成提示词（范围/顺序/版面/类型）、修复轮保留任务参考、生成后版面自检。
- 2026-12-19（十二轮）：治理 `define` 定义卡滥用——契约升 v1.1.0（`boxCaption` 进 schema、guide/硬规则写明 define 只放教材原话定义）；`DeckPlan.Check` 新增装配/校验期自动纠正（提问/辨析自动改练习页、非定义框题改提示/要点）；四处生成提示词同步约束；回归补 12 项。
- 2026-12-19（十三轮）：对话区新增对话管理与维护（借鉴 Trae 侧栏）——多会话、新建/切换/重命名/删除/清空当前对话/清理空对话、搜索、加载更多；会话存储补上下文 active 索引与列表摘要；回归补 11 项。
- 2026-12-19（十四轮）：对话区支持图片输入（点选 / Ctrl+V 粘贴 / 拖入）——会话仍是 JSON，图片作为附件文件存 `DataRoot/agent/attachments/` 并在消息里只存引用；模型侧按 OpenAI 多模态 content 数组发送；云端发送图片走确认卡；回归补 11 项。
- 2026-12-19（十五轮）：给大模型松绑——生成入口改为主 Agent 可自主调用的工具链：`deck.contract / deck.draft / deck.review / deck.edit_page / deck.apply_yaml / deck.save_draft` + 草稿区（`DataRoot/agent/drafts/`）；`deck.review` 离屏截图 + DOM 量测 + 多模态识图 + 双闸校验统一返回 issues；`deck.generate` 退为「一键快捷方式」；Agent 最大工具轮次 8→12；回归补 9 项。
- 2026-12-19（十六轮）：工具轮次上限 12→200（真正松绑，适配多轮自主迭代）；新增长期记忆 `memory.read / memory.write`（`DataRoot/agent/memory/memory.json`，去重、关键词/标签检索、200 条上限），系统提示引导模型自主沉淀老师偏好与教学经验；回归补 8 项。
- 2026-12-19（十七轮）：记忆容量与压缩——单条 600 字→6000 字、上限 200→1000 条、标签 8→16 个、新增活跃总量预算 20 万字；超出预算不再静默删除，改为归档到 `memory-archive.jsonl`；新增 `memory.compact`（LLM 合并压缩旧条目，原条目归档）与命中计数 `uses`；回归补 4 项。
- 2026-12-19（十八轮）：修改目标寻址与章节产出规划——`IAgentHost` 新增 `OpenCoursewareAsync`（整课窗口 / 编辑器 / 课件库 / 工作台 / 浏览器各自实现），整课窗口点选列表自动同步 Agent 目标；新增 `courseware.list`（搜索课件库，默认整课，支持年级/学科/章节过滤）、`courseware.open`（按 path/标题切换修改目标，多候选不切换）、`courseware.plan`（按教材章节列课时并对照已有整课课件，输出 existing/missing 清单；支持章节名、章节 id、小节名、课题及「第1章」章号）；`context.get` 暴露教学上下文，系统提示补「先确认改哪份」「先查章节缺口再逐份生成」两条规则；回归补 11 项（真实数据探针：第1章 有理数 5 课时，识别 1 份已有、4 份缺口）。
- 2026-12-20（十九轮）：重命名修复 + 进度居中 + 通用文件工具——① 重命名：`CoursewareStore.RenameAsync` 整课课件保留「整课-」前缀并同步写回标题；`deck.apply_yaml` 改当前课件标题时原地改名（不再另存一份留下旧文件）；新增 `courseware.rename`（确认卡放行，改当前课件后自动切目标）；`deck.save_draft` 明确仅用于新建。② 课件库列表列宽改自适应（课件名列不再被章节/时间/大小挤没，默认宽 1320），左侧整课列表与课件库标题显示一致。③ 整课画布的分析 / 预览进度改为画布内容区正中遮罩，显示「正在分析课件页面 N/M」；`DeckRenderService.RenderAsync` 新增 `onProgress`。④ 文件工具（对标 coding IDE）：`file.list / file.read / file.search / file.write / file.edit`，可读课件库（courseware/）、工作区（workspace/）、agent、契约规范包（contract/）与教材目录（textbook/）；写入仅限工作区与课件库且过确认卡；工作区 `DataRoot/agent/workspace/`；系统提示补文件工具规则。回归补 18 项。
- 2026-12-20（二十轮）：① 离屏渲染窗口创建后立即 `Hide()`（窗口在屏幕外时 WebView2 合成层仍可能在左上角露出课件页面；隐藏窗口配合防遮挡节流参数仍可正常排版与截图，已实测 960×540 与 1600×900 均正常出图）。② 整课画布中间大图改为后台按 1600×900 视口单独渲染高清页并缓存（先用 960×540 缩略图放大占位），模板字号/版式按全屏课件比例自适应，不再出现相对超大的字；切换页面时取消上一张高清渲染。
- 2026-12-20（二十一轮）：分析本地模型修改第 1 章第 1 课时的真实会话（`s_08ee183ca6c8.json`）并优化——① 定义卡往返修复：`DeckYaml.StemOf` 不再把 `box.Caption` 拼进 `stem`，`boxCaption` 仅非默认值写回；`DeckPlan.Build` 装配时 `StripLeadingBoxCaption` 清理旧 yaml 里重复的「定义」；`ApplySlideEdit` 保留自定义框题。② 教材索引：`TextbookIndex` 新增 `ChapterMatches` / `MatchScore`（「第1章」「有理数」或节内数字 token 均可命中），`textbook.lookup` 支持 `topic`（缺省用当前课件标题）。③ 系统提示反浪费：改单页优先 `deck.edit_page`、审查/优化直接围绕当前课件改（不另生成、不反问是否新建）、少读 9 万字 schema / 不用 file.search 扫 HTML / `deck.review` 只复验改过的页、最终汇报要有结构。④ 并发：`AgentLoop.ParallelReadTools` 同轮多个只读工具并行（信号量限 `AgentApproval.Concurrency`，默认 4、上限 12）；`VisionReviewAsync` 多批识图并行；写工具仍串行。⑤ 审批：新增 `AgentApproval`（manual / auto / full / custom，分类 delete / conflict / cloud / rename / rawfile），默认「自动审批」只问删除 / 覆盖老师编辑 / 上云 / 直接改写课件库文件，工作区读写与改名自动放行；`AgentGate.RequestAsync` 统一先过 `ShouldAsk`；对话区底部左侧新增 Trae 风格审批选择器（含自定义逐项与并发数）。⑥ 执行过程折叠：对话区把工具卡与中间叙述收进 `<details class="process">`，运行中显示「执行中 · N 步」，完成后折叠为「已完成 · N 步 · X 秒（失败 F）」，最终回答与产物留在外面。⑦ 草稿直播：`LlmClient.ChatAsync(…, onDelta)` → `deck.draft` 发 `draft_start / draft_delta / draft_done` 直播事件 → `WholeLessonWindow` 中间 `AgentLiveLayer` 实时显示标题、进度条、已成形页面标签与流式 yaml 尾部；`deck.edit_page / deck.apply_yaml` 发 `page_editing / page_edited`，顶部 `CanvasEditBanner` 提示「正在修改第 N 页《…》」。回归补审批/并发/定义卡/教材索引等断言。
- 2026-12-20（二十二轮）：分析本地模型「补齐第 1 章 1.2.1～1.2.5」会话（`s_17e0817b1b46.json`，39 步 / 1 分 54 秒）——真实根因是对话变长后 40 条 / 3.2 万字上下文裁剪把原始任务挤掉，叠加系统提示「审查当前课件」规则，模型建完 5 份草稿后转去改 1.1，5 份草稿一份未保存（算未完成任务）。修复：① 任务清单 `task.set`（新文件 `Agent/Tools/DeckTools.Tasks.cs`）：`AgentSession.Tasks` 持久化（id/title/status todo·doing·done·blocked/note），`task_update` 事件；系统提示常驻「当前任务清单」块（有未完成项即注入，对话裁剪也不会丢任务）；`AgentLoop` 结束前若清单仍有未完成项且本轮未 `user.ask`，最多 2 次系统提醒继续或标 blocked；批量任务提示改为「逐份闭环：deck.draft 一次一份 → 校验/评审 → 改页 → deck.save_draft 立即保存 → task.set 标 done」「不保存不算完成」「不改当前无关课件、不反复问是否继续」；审查规则加适用范围限定。② 决策卡醒目化：`ask` / `gate` 卡片加渐变脉冲高亮边框、顶部「⏸ 需要您决定 · 任务已暂停」徽标、选项改整行大按钮（首项主色）；消息区与输入框之间新增等待条（闪烁圆点 + 摘要 + 前往选择/确认，点击滚动并高亮卡片）；过程摘要与回合统计在等待态显示「⏸ 等待您的选择/确认」。③ 时间统计：运行中过程摘要实时计时（分:秒）；每个工具卡显示耗时；回合结束在最终回答下方显示「⏱ 用时 X · N 步（失败 F） · HH:mm 完成/暂停」；用户气泡显示发送时间；历史恢复带时间。④ 任务清单卡片显示在对话区（不随执行过程折叠，恢复历史时也显示）。回归补 task.set 5 项，全部通过。
- 2026-12-20（二十三轮）：去掉上下文硬裁剪，改为「大窗口 + 80% 自动摘要压缩」（对标 Trae / Qoder 等主流 Agent）——① `AgentLoop.BuildModelMessages` 不再按「最多 40 条 / 约 3.2 万字」截断，默认把压缩摘要之后的所有可见消息都发给模型。② `AgentContextBudget` 默认窗口 32K→1M（本地 Nova Studio 网关仍优先用 `/api/health` 的 `max_context`）；新增 `EstimatePromptTokens`（system + 消息 + tools）与 `ShouldCompress`（达到窗口 80% 触发）。③ 新增 `AgentContextCompressor`：切点保留最近约 15% 窗口的原文（至少 4 条，对齐到 user/assistant，不拆散 assistant(tool_calls) 与 tool 结果），把更早的消息（连同旧摘要）转成文本记录分片交给当前模型总结成事实摘要（≤6000 字，保留目标/决定、任务清单进度、课件标题路径与草稿 id、校验结论、未完成步骤），写回 `AgentSession.ContextSummary / ContextCompactedCount`；摘要失败时退化为确定性摘录，不卡死任务。完整消息保留在会话里供界面回看。④ `AgentLoop` 每轮请求前检查用量（估算与上次 usage 取大）≥80% 即自动压缩并续跑，发 `context_compressed` 事件（对话区提示「🧠 上下文接近上限，已自动压缩…」并刷新用量条）；模型报上下文超限错误时压缩后重试本回合（最多 2 次）。⑤ 手动「压缩」按钮改为同一套摘要机制。⑥ 用量条默认 1M、80% 变红；清空会话时重置摘要与压缩计数。回归补 9 项，全部通过。
- 2026-12-20（二十四轮）：抓现场查「缓存命中率低、每轮像重新算上下文、非常慢」——查 `G:\vllm_5090D\vllm-launcher-release\launcher-data\logs\mistral5-basalt-test.log`（Basalt 引擎 4 槽 `s1..s4`，每槽各自保存 KV 前缀缓存）：会话 s_357a（补齐第 1 章，126k token）多次 `cached=0` 全量重算，单次 prefill 28–221 秒；12:29:50 更因冷 prefill 131k token 报 `mistral5: no room on the card for the prompt path (96 MiB short)` 失败（当时已保存 1.1～1.2.3，停在做 1.2.4 草稿）。根因与修复：① 系统提示里放了动态内容（当前课件 / 路径 / 选中页 / 教学上下文 / 任务清单），每次 `task.set` 更新任务或 `deck.save_draft` 让宿主切换当前课件后，系统提示（消息第 0 位）变化 → 整段前缀缓存失效。改为系统提示只放静态规则 + 工具清单；动态上下文由 `AgentLoop.BuildDynamicContextBlock` 追加在**消息末尾**（每轮刷新），系统提示 + 历史保持只追加，改任务 / 切课件都不再失效。② `deck.review` 识图原本 4 路并行，占满 Basalt 4 个槽并把主对话槽的 KV 缓存顶掉；改为本地端点（loopback）识图串行、云端仍按并发数并行。③ `AgentContextCompressor.IsOverflowError` 扩展识别 `no room on the card` / OOM / 显存不足，命中后自动压缩并重试本回合。④ 顺手修复 `CoursewareAgentService.IsRunning`（原判 `_cts` 永不回 false）+ 运行中 `SyncContext/EnsureSession` 不再切会话（保存新课件时宿主会切换选中项，之前会把界面会话切到空会话、下一轮丢上下文）；本轮结束把会话绑定到宿主最新目标，并把本次遗留的空会话 s_5a0b 清掉。回归补 2 项（系统提示稳定 / 动态块在末尾、OOM 错误识别），全部通过。
- 2026-12-20（二十五轮）：修复「关闭 Nova 后前面对话消失」——根因是 `CoursewareAgentService.SyncContext` 把「当前会话为空（Messages.Count == 0）」也当成还没绑定课件，于是重启后切换浏览课件时，同一个空会话被反复 `BindCourseware` 到新路径，把 1.1（以及第 8 章等）原本指向真实会话 `s_357a` 的 key 索引全部覆盖成那个空会话 `s_6e17`；真实会话文件本身一直完整（257 条消息、任务清单都在）。修复：① `SyncContext` 仅在 `CoursewarePath` 为空时才收编绑定；已绑定某课件的会话（即使为空）切到另一课件时走 `GetOrCreateForCourseware`，不再改写别的课件 key。② 历史恢复：上限 40→200 条，并且回放助手的中间文字叙述（带工具调用的叙述也保留），重开后能继续看到任务过程而不只是一问一答。③ 数据修复：删除空会话 s_6e17，把 1.1 的 key 恢复指向 s_357a（会话「第1章 整课课件补齐（1.1-1.2.5）」）、第 8 章数学活动的 key 恢复指向原会话 s_ca87，清除被错误新建的 1.2.1～1.2.3 空索引。
- 2026-12-20（二十六轮）：识图（`deck.review` 截图评审）提速 + 修复主对话缓存又掉到 14k 的问题——现场日志：单个识图批次（3–4 图）prefill 约 2.6–4.7s、思考+输出约 1900–2100 token（约 170t/s）≈ 11–12s，14–16 页整课要 4 批 ≈ 60–70s；对比 `deck.draft` 一堂课 31k 输入 + 15k 输出 ≈ 90–110s，是最大的单项耗时。① 修复 `AgentLoop` 动态上下文用 `system` 角色被引擎/模板提到最前面、导致动态块一变只剩 14k 系统提示命中（主对话每步 50s）：改为 **user 角色追加在消息末尾**（`【系统注入 · 当前上下文…】`），系统提示 + 历史只追加，恢复高命中。② 识图每批 4→8 页（14–16 页只需 2 次调用，少烧固定思考 token、少碰引擎槽位）。③ 单页识图结果内容寻址缓存 `DataRoot/agent/vision-cache/`（key = 模型+提示词版本+页码/标题+截图字节哈希）：没改动的页直接复用上次结论，复验只识图改过的页；没问题也写空数组做负缓存。④ 本地端点识图保持串行、云端按并发；识图输出预算维持 2500（引擎约 1875 花在思考上，压低会让多问题批次 JSON 被截断）。回归补识图缓存键 1 项，全部通过。
- 2026-12-20（二十七轮）：继续查上下文设置，抓到关键问题——**本地 Basalt 的上下文预算虚高**：`/api/health` 报 `max_context=921600`，但现场实测显卡 KV 到约 13 万 token 就顶满（126k 时前缀缓存仍 99% 命中；131k+ 冷启动报 `no room on the card for the prompt path`，且超过后每轮只剩 ~14k 系统前缀可复用、主对话整段重算 50–90 秒，直到会话降到限额以下）。之前按 80%×921600=737k 才触发压缩永远不会发生，压缩后保留 15%×921600=138k 的尾巴也超过悬崖。修复：① `AgentContextBudget` 解析 `/api/health` 的 `service`，本地 `basalt` 窗口钳制为 `BasaltSafeMaxTokens=120000`（80%=96k 触发压缩，保留尾巴 18k），其他引擎（云端等）仍按配置窗口/1M；探测失败不缓存默认值避免网关刚启动时固化 1M。② 摘要分片 60k→40k 字符，避免摘要请求自身把显存/上下文顶满。③ 现场会话当时 147k：重启后下一轮会自动压缩一次降到 ~20k 再继续，之后主对话前缀缓存应恢复高命中（待下一轮日志验证）。回归补 Basalt 钳制/health 解析 1 项，全部通过。
- 2026-12-20（二十八轮，换到 Qwen4 35B A3B / SGLang 512K）：① 对话框 Markdown 渲染升级——`Web/Agent/app.js` 的 `renderText` 重写为离线轻量 Markdown（表格 GFM / 标题 / 段落 / 粗体斜体删除线 / 行内代码 / 带语言与复制按钮的代码块 / 有序无序列表 / 引用 / 链接 / 分隔线；先转义再生成标签），`style.css` 补对应样式（`.msg.assistant` 改 normal，表格横向滚动、代码块等），历史恢复同样走新渲染。② 模型选择器升级为「模型与上下文设置」面板（输入框右侧）：显示当前模型易读名（本地网关 `/v1/models` 别名，如 `Qwen4 35B A3B NVFP4 (SGLang)`）、模型 id、端点、本地/云端标签、上下文上限与来源（自动探测/手动/未探测告警）；模型列表来自网关目录（过滤 mock/debug）+ 云端端点；可直接设置上下文长度（自动探测 / 32K / 64K / 128K / 256K / 512K / 1M / 自定义 token 数），保存到 `AgentUiPrefs.ContextLimits`（key=baseUrl|model），并支持「重新探测」。③ 上下文自动探测修复：新版网关 `/api/health` 只返回 OK（导致之前一直用默认 1M、80% 永不触发）；`AgentContextBudget` 增加 `/api/models`（取 `max_model_len`/`owned_by`）与 `{baseUrl}/models` 兜底，实测自动探测到 Qwen4 `max_model_len=524288`（512K，sglang 不套用 Basalt 的 120k 钳制）；手动设置优先于自动探测。`AgentChatPanel` 状态模型项带 context 元数据、上下文悬浮卡显示上限来源；新增消息 `set_model_context` / `refresh_model_context`；`CoursewareAgentService.RefreshModelCatalogAsync` 刷新本地模型目录与显示名。回归补模型目录解析、手动上下文覆盖 2 项，全部通过。
- 2026-12-20（二十九轮，历史对话全局自动分组）：修复「点了别的课件后，原来几百条消息的对话在抽屉里看不见」——抽屉原来只列当前课件上下文下的会话（`ListForContext`）。改为全局历史：① `AgentSessionStore.ListAll` 列出全部非空会话（按最近更新倒序）；`CoursewareAgentService.ListAllSessions` 过滤临时回归路径。② `AgentChatPanel.SendSessions` 发全局列表并附 `groupKey/groupLabel/coursewareName`：同一章节（课件所在目录）的对话自动归为一组（如「第1章 有理数」），非课件分为「通用助手」「课件库与工作台」。③ 前端 `renderSessions` 按组渲染（`session-group-head` 可折叠、当前组置顶并标「当前」、条目 meta 显示所属课件名、搜索跨标题/课件名/组名），`style.css` 补分组样式。④ `CoursewareAgentService.SwitchSessionAsync` 取代同步切换：点击其它课件的对话时先激活目标会话再让宿主 `OpenCoursewareAsync` 打开目标课件（打开失败回退原会话）；课件库 / 通用助手窗口（无当前课件上下文）给出「请到整课课件或课件编辑窗口打开」提示，不改变当前会话。回归补 7 项，全部通过。
- 2026-12-20（三十轮，整课画布预览提速）：修复「模型修改课件时整堂课件页反复出现『正在分析课件 4/16』要等好几秒」——原 `ShowCanvasAsync` 按 `文件路径+修改时间` 缓存，每次保存（哪怕只改一页、甚至模型分多步改页）都视为新版本，清空画布后把 16 页全部重新离屏渲染（约 5–8 秒）。改为**按页内容寻址缓存 + 旧画面即时占位**：① `DeckRenderService.PlanCanvasThumbs` / `RenderCanvasThumbsAsync`：每页 PNG 缓存到 `DataRoot/agent/render-cache/pages/<hash>.png`，哈希 = 模板版本 + 视口尺寸 + 课件级共享字段（标题/年级/学科/封面六要素/环节列表等）+ 页码/总页数 + 该页 slide JSON；只渲染缓存未命中的页（一页没变时不启动 WebView2）；缓存超过 14 天自动清理。② `WholeLessonWindow.ShowCanvasAsync`：先按缓存槽构建缩略图，未命中的页先用同一份课件的旧缩略图占位，立即绑定上屏（不再盖全屏 loading），后台只补渲染变化的页，完成后原地换新（顶部 `CanvasMeta` 轻提示「正在更新预览 x/y…」）；首次打开且无缓存时才显示加载遮罩。③ 中间大图高清预览（1600×900）同样走按页缓存（换页回看即时出图，只渲染改过的页）。回归补 4 项（缓存槽/命中/单页改动换键/视口隔离），全部通过。
- 2026-12-20（三十一轮，预览隐藏板书区）：整课画布缩略图/大图预览里右侧板书区默认占 31vw（约三分之一宽），上课时板书可收起并不占这么多，预览里是一块空白黑板很浪费。离屏画布渲染（`RenderCanvasThumbsAsync`）在页面就绪后给 `body` 加 `render-preview` 类：`aside.board` 与两侧 `.edge` 工具条隐藏，`.stage` 占满（投影视角）；`TemplateVersion` 161→162 使旧预览缓存失效重出。`deck.render` / `deck.review` 不受影响。
- 2026-12-20（三十二轮，正文工具调用兜底）：修复「模型把 `aid.write` 写成正文 XML 后对话显示出来、任务停在半路」——Qwen4/SGLang 偶尔不走原生 `tool_calls`，而是把 Qwen XML 格式（`<tool_call><function=aid.write><parameter=html>…</parameter></function></tool_call>`）当正文输出；`AgentLoop` 原来只在模型不支持原生工具时才解析文本工具调用，原生模式下 `calls=0` 被当作最终回答直接结束本轮。修复：① `ParseTextToolCalls` 新增 Qwen XML 解析（`<function=…>` + `<parameter=…>`，参数按布尔/数字/JSON 类型转换，保留失败原文）；② 原生工具模式下 `ToolCalls` 为空且正文疑似含 `<tool_call>`/```tool_call``` 时同样走解析兜底并剥离正文；③ 流式正文加 `ToolCallTextFilter`，不把工具调用 XML 直播到对话框（保留前后普通文字）；④ 修复当前会话 `s_357a` 末尾那条未执行的 XML 消息（剥离原文并提示重试）。回归补 3 项，全部通过。
- 2026-12-20（三十三轮，卡片/元素字号字体开放给模型）：老师反馈「模型说对比卡不能改字号」——渲染器、编辑器、模型（`WholeSlide`）其实早有 `compareScale/compareFont`、`cardGridScale/cardGridFont`、`itemsScale/itemsFont`、`footerScale/footerFont`、`stepsScale/stepsFont`、`tableScale/tableFont`、`distributeScale/distributeFont`、`errorPairScale/errorPairFont` 以及 reveal 的 `scale/font/color`，但 YAML 链路没接上：`DeckPlan` 解析不认、`DeckYaml.Write` 不写、契约 schema 把它们当未知键拒掉，模型看不到也写不了。修复：① `DeckPlan.YamlPage` 解析 8 组元素的 `*Scale`（0.6–2，0=未写）与 `*Font`，以及 `reveals[].scale/font/color`，`FillCycle` 落到页上；② `DeckYaml.Write` 把非默认字号/字体与揭示样式写出（`deck.page` / `deck.read` 可见，往返稳定）；③ `ContractPack` 把 16 个 page 字段加入 schema/说明、卡片 `tone` 标出 blue/green/red/amber 枚举、硬规则与 guide 增加排版微调说明；④ `AgentLoop` 系统提示增加「排版微调」规则（告知模型可放大字号 / 换字体 / 调配色）；⑤ `deck.edit_page` 单页修改时若模型没写字号字体，按旧页保留（老师编辑器里调好的不被重置），揭示按相同文字沿用旧样式。回归补 5 项，全部通过。
- 2026-12-20（三十四轮，对话框科技感 / 文字缩放 / 右上角任务进度）：① 任务清单与执行过程视觉升级：任务卡加渐变顶线、完成进度条与百分比、霓虹进度胶囊、圆徽章状态（✓/◐/○/!）、全完成变绿发光；执行过程面板加深色渐变、运行流光动画、运行/完成状态胶囊与工具卡左侧青色高亮；② Ctrl+滚轮不再整页缩放：关闭 WebView2 自带 zoom（`IsZoomControlEnabled=false`），`app.js` 接管 `wheel(ctrlKey)` 与 `Ctrl + / - / 0`，只调 `--ts` 文本缩放变量（0.8–1.8，localStorage 记忆），正文消息 / 标题 / 代码 / 表格 / 任务文字跟随缩放，按钮与工具栏保持固定尺寸；③ 右上角新增「任务进度」快捷按钮：显示已完成/总数徽章（全完成变绿、受阻变红、运行中带蓝点），悬停显示带进度条与逐项状态的弹层，点击按钮可固定；④ 统一悬停弹层控制器 `setupHoverPopover`：280ms 关闭延迟 + 弹层 pointerenter 恢复 + 12px 悬停桥 + 点击固定/外部点击关闭，同步修复上下文快捷按钮鼠标移动就消失的问题。
- 2026-12-20（三十五轮，任务按钮移位 / 跨课件连续对话 / 整课状态自动恢复）：① 任务进度快捷按钮从顶栏右上角移到输入框右上角（输入行右侧独立一列，不覆盖输入文字；弹层从输入框上方向上展开，不再干扰对话主区域）；② 取消「点选左侧课件就自动新建/切换空对话」：`CoursewareAgentService.EnsureSession/SyncContext` 在课件窗口保持当前会话（无论它绑定哪份课件），`SendAsync` 收尾只在会话尚未绑定或原文件被改名/删除时重绑；工具仍按宿主当前课件路径执行，因此同一段对话可以跨课件连续做任务；用户仍可手动「新建对话」或在历史抽屉切换；③ 增加课程对话粘性索引（`AgentSessionStore` `last:courseware` key）：切换/新建/激活会话时记住，重开整课/编辑窗口或重启 Nova 自动恢复上次停留的对话；删除会话时索引一并清理；④ 整课课件窗口自动保存离开状态（`AgentUiPrefs` `WholeLessonPath/WholeLessonPage`）：选课件、切页、关闭窗口时保存，重开窗口恢复上次选中的课件与页面（文件改名按文件名兜底；从「重新生成 / 模型修订 / 备课包」进入时不覆盖）。回归补 2 项（跨课件点选保持对话 / 重开恢复粘性对话），全部通过。
- 2026-12-20（三十六轮，无边框窗口按钮 + 最小化任务通知）：① 新增共享控件 `Controls/WindowButtons.xaml(.cs)`：自绘最小化 / 最大化（还原）按钮（Segoe MDL2 图标、主题悬停/按下反馈、`StateChanged` 同步还原图标、`ResizeMode=NoResize` 自动隐藏最大化）；针对 WPF 无边框窗口的经典坑，在样式和 `Loaded` 中两次声明 `shell:WindowChrome.IsHitTestVisibleInChrome=True`（标题栏位于 WindowChrome Caption 区域，不声明点击会被当成拖动标题栏）；最小化前把原状态记入 `WindowMinimizeMemory`（`ConditionalWeakTable`），还原时可回到最大化的原尺寸。为 45+ 个无边框教学窗口接入：普通窗口直接插在关闭按钮左侧（`Margin=0,0,46,0`）；整课 / 课件库 / 教学工作台把「AI 助手」按钮右移让位；课堂表现榜单（白色渐变标题栏，56px 按钮）、自动阅卷、课堂工具、成绩与学情（原 MaxButton 替换为共享控件）、白板、共享考试、手机连接、课堂观察/选学生/记表现等特殊标题栏单独适配；已有最小化/最大化的主窗口、小考线、切图核对、图片查看、人工复阅、按题号修改切割、题框确认、切割方案制作保持原样。② 新增置顶通知条 `Controls/AgentToastWindow.xaml(.cs)`（主屏右下角、不抢焦点、20 秒淡出、鼠标悬停暂停、显示剩余可点击区域与关闭按钮、图标底色按完成蓝 / 需决策琥珀 / 出错红区分）。`AgentChatPanel.EmitEvent` 接入：`run_end`（ok/error）与 `ask` / `gate_pending` 时，若调用者窗口已最小化或不在前台（`!IsActive`），弹出通知并显示课件名 + 耗时/最终回答摘要或问题/确认摘要；同一轮已有决策通知时不再被完成通知覆盖；老师自己切回窗口或关闭窗口时自动收起。点击通知：`WindowMinimizeMemory.Recall` 还原窗口（最小化→原 Normal/Maximized，必要时短暂置顶拉回前台），并向对话前端发送 `focus` 消息——`app.js` 滚动到对应决策/确认卡片并高亮（无则回到底部），输入框聚焦。
- 2026-12-20（三十七轮，课堂播放器最小化）：课堂全屏播放器 `LessonPlayerWindow` 支持最小化以便老师上课中途切去处理别的工作：① 窗口改为显示任务栏按钮（`ShowInTaskbar=True`，叠在上面的讲评层不占任务栏），标题设为「课堂播放 · 课件名」，并用 `WM_SETICON` 给无边框窗口挂上 Nova 图标，最小化后能从任务栏一眼找到；② 播放页底部控制栏右侧、以及控制栏收起后的浮动条都增加「最小化」按钮（`minimize` 消息 → `WindowState=Minimized`），叠层讲评不显示该按钮；③ 最小化时课件继续播放（音视频不中断），`ReassertTopmost` 与贴图置顶计时器在最小化期间跳过，避免干扰其他软件；从任务栏还原时重新 `FitToMonitor` 铺满所在显示器并压回最上层、保持原页；从板书返回时也会先解除最小化。
- 2026-12-20（三十八轮，残缺工具调用兜底 + 空回复自动重试）：分析现场会话 `s_357a`（本地 Qwen/SGLang）：模型偶发把工具调用截成只剩 YAML 参数片段 + `</parameter></function></tool_call>`（缺 `<tool_call>`/`<function>` 开头），旧逻辑把它当最终回答写入历史并显示在对话框；另模型偶发空回复（`finish_reason=stop`）直接报错停住。修复：① `AgentLoop` 新增 `LooksLikeMalformedToolText` / `IsEmptyReplyError`：残缺工具调用文本不写入历史、不执行，发 `discard_delta` 事件让前端移除已流式显示的气泡，并用瞬态提醒让模型重新发起工具调用（每轮最多重试 2 次）；② 空回复自动重试（最多 2 次，瞬态提醒只随下一次请求发送、成功即清空），仍为空时给出明确提示；③ `AgentLlmClient.BuildMessages` 跳过历史中残留的残缺助手消息，避免把畸形输出再喂给模型诱发同样问题；④ 前端 `app.js` 处理 `discard_delta` 移除当前助手气泡；清理现场会话 `s_357a` 中 2 条残缺助手消息并重置错误状态（原文件已备份）。回归补 6 项，全部通过。
- 2026-12-20（三十九轮，授权工作目录）：模仿主流智能体（Trae / Qoder）给课件助手增加「工作目录」授权——老师可在输入框左下角审批菜单里添加 / 移除资料目录、逐项勾选是否可写。① `AgentUiPrefs` 新增 `AgentAuthorizedDir { Path, Label, Writable }` 与 `AuthorizedDirs`（落盘 `ui.json`），提供规范化路径、添加（校验存在 / 去重 / 自动命名、保留别名防冲突）、移除、切换可写、按名称或路径查找、给前端的 JSON 状态（path / label / writable / exists）。② `DeckTools.Files`：授权目录全部纳入读根（`dir:<名称>`，别名前缀 `dir/<名称>/…`，也接受绝对路径），只有勾选「可写」的才纳入写根且写入 / 编辑仍走 `AgentGate` 确认卡（风险文案区分授权目录与课件库）；`ReadTextFile` 支持 `.docx`（复用内置 `DocxReader.ReadText`，无需第三方库）。③ `AgentLoop` 系统提示与每轮动态上下文块注入授权目录清单（名称 / 路径 / 只读或可读写 / 当前是否存在），模型可直接 `file.list / file.read / file.search` 读取老师资料。④ `AgentChatPanel` 状态增加 `dirs` 并处理 `add_authorized_dir`（系统文件夹选择框）/ `remove_authorized_dir` / `set_authorized_dir_writable`；前端审批菜单新增「工作目录」区块（列表、可写勾选、移除、添加按钮，空态提示默认只读）。回归补 14 项（不存在拒绝、重复拒绝、默认只读、JSON 状态、`dir/<名称>/` 解析、只读拒写、越界拒绝、未授权拒绝、上下文注入、真实 `file.read`、可写后写入走确认卡、可写状态同步），全部通过。
- 2026-12-20（四十轮，文件整理工具）：补齐大模型做资料整理需要的文件操作工具（`DeckTools.Files`）：① `file.copy`：按字节复制文件 / 递归复制目录（含空目录），二进制安全（`.docx` / 图片 / 课件 HTML 原样复制）；源可为任意可读目录，目标仅限工作区（自动放行）、课件库 / 可写授权目录（弹确认卡）；默认不覆盖（`overwrite=true` 才覆盖），目录复制目标须不存在（不合并）。② `file.move`：移动 / 重命名文件或目录，源和目标都须在可写目录；涉及课件库或可写授权目录弹确认卡，工作区内自动放行；不能移动根目录本身或当前打开的课件。③ `file.delete`：删除文件或目录（非空目录须 `recursive=true`），每次必弹确认卡并归入「删除」类（`AgentApproval.Category("file.delete") = "delete"`，自动审批也会问）；不能删根目录本身或当前打开的课件，防误删。④ `file.mkdir`：新建目录（含上级），工作区自动放行，课件库 / 授权目录弹确认卡。⑤ `file.hash`：计算文件 SHA-256 或目录整体 digest（按相对路径排序的 `路径|大小|sha256` 再哈希），`compareWith` 可对比两个文件 / 目录是否完全一致（返回 `same`、两边 digest 与明细）；只读不弹卡，用于核对复制 / 下载文件一致性。系统提示「文件工具」条目同步说明这些工具的权限与用法。回归补 19 项（工具注册、删除分类、mkdir/copy/move/hash 工作区自动放行、覆盖保护、递归复制 / 目录 digest 对比、非空目录与根目录删除保护、删除走确认卡、复制到课件库 / 课件库建目录走确认卡等），全部通过。
- 2026-12-20（四十一轮，外部教具写入与测试能力增强）：结合现场会话 `s_357a`（模型为 1.2.5 写「温度计与数轴」教具，经历 3 次重写 / 6 次导入）与老师真机反馈（全屏按钮、按钮位置固定、关键文字 ≥28px），补齐大模型写 / 测外部教具的工具与能力：① 新增 `aid.guide`（`Agent/Aid/AidGuide.cs`）：返回规范全文（交付形态、Nova 主题契约 data-theme/nova-theme 与调色板变量、Pointer Events / touch-action / 命中区、投影字号 ≥24–28px、右下角全屏按钮、按钮位置固定且提示不夹在按钮间、矩阵测试流程、常见返工清单）+ 一份通过 lint 与矩阵检查的最小骨架模板（含 CSS 变量亮暗主题、canvas DPR 自适应、Pointer 拖拽、重置 + 全屏按钮）。② `aid.write` 写入后自动附带 `lint{errors,warnings,issues}` 摘要，减少往返。③ `aid.lint` 新增 `no_fullscreen`（缺全屏按钮）、`theme_contract`（只写 prefers-color-scheme 而未按 data-theme / nova-theme 适配——正是现场暗色失效的根因）、`small_font`（CSS 小于 18px 字号）告警。④ `aid.render_matrix` 增强：支持 `actions` 自定义真实交互序列（click / set / drag / key / eval / wait，最多 20 条，替代默认探测）；探针新增状态指纹（DOM 文本 + 表单值 + 画布像素抽样）与亮暗计算色采集，metrics 新增 `interactionIssues`（交互后状态无变化）、`resetIssues`（重置未恢复初始）、`themeIssues`（暗色背景/文字与亮色完全相同）、`actionErrors`；矩阵清单落盘 `matrix.json`。⑤ `aid.verify_visual` 支持直接传 `htmlPath`，自动挑选最近一次矩阵的代表截图（各尺寸亮色初始 + 前两尺寸暗色初始 + 首个尺寸亮/暗交互后，≤8 张），无需模型手抄路径。⑥ `aid.import` 同一页已有教具时原地替换 `assets/教具/` 下的旧教具文件并保留原 caption / layout / height（显式传 embed 才覆盖），不再生成 `-2` / `-3` 副本（旧文件被多页共用时仍新建）。系统提示与 `ContractPack.PromptRules` 同步引导先用 `aid.guide`、遵守投影排版规则并走完质检流程。回归补 8 项（新 lint 告警、模板 0 错误 0 警告、规范要点、aid.guide 注册/返回/非法参数、aid.write 自动 lint）全部通过；另用真实离屏 WebView2 验证：模板矩阵 12 张 0 问题、manifest 12 条、自定义 actions 生效，坏教具能检出 resetIssues / interactionIssues / themeIssues。
- 2026-12-20（四十二轮，测试反馈四项）：① 确认 / 追问卡折叠：`app.js` `resolveCard` 选择后加 `.collapsed`，隐藏正文与按钮、只显示一行 `✓ 需要确认：新建目录 · 已选择：允许本次`（拒绝变红；`closeGate` 外部裁决同样折叠，输入框文字回复记为「已回复：…」），不再整卡常驻占屏。② 课件目录与素材摆放约定：梳理 `cloud/uXXXX` 是云端唯一标准的离线缓存（`TeachingCloud` 同步 `.html/.json/png/jpg...`，不同步 `.yaml/.md`），约定章节目录只放 `整课-*.html` + sidecar `.json` + `assets/教具/` + `assets/教材/`；yaml/md 留老师本机源目录或 workspace，快照由 sidecar 保存；外部教具只走 `aid.write → aid.import`（老师已有 HTML 可直接作为 `aid.import.htmlPath`），禁止手工 `file.mkdir/file.copy` 把教具搬进 `cloud/uXXXX`。规则写入系统提示与 `aid.guide`。③ 联网搜索：新增 `web.search` 工具（`DeckTools.Web.cs`，复用 `WebResearch` DeepSeek Search API，返回摘要 + 来源）；`AgentUiPrefs.WebSearch` 默认关闭，输入框下方新增「联网搜索」开关按钮，状态注入当前上下文；关闭时调用报错提示，开启时本地模型负责整理结果；全局侧栏同样注册。④ 拍照到输入框：输入框图片按钮旁新增「拍照」按钮，点击后 WebView2 右下角弹出二维码卡片（`photo_qr` 消息）；`SmallExamServer` 新增 `/agentphoto` 手机页与 `/agentphoto/upload`（`AgentPhotoToken` + `AgentPhotoReceived`，落盘 `agent-photos/`），同网直连；登录校园账号时复用 `LessonRelay` 外网中继（拍题中继页）；收到的照片经 `BoardPhoneWindow.EncodeJpeg` 压缩后自动加入待发送图片（可连续拍多张、受 4 张上限约束），状态回传卡片（已收到 N 张）。回归新增 `web.search` 注册 / 默认关闭报错 / 上下文状态 / `DeliverAgentPhoto` 落盘事件断言，全部通过。
- 2026-12-20（四十三轮，联网搜索按钮位置 / 拍照裁剪与手机打字）：① 联网搜索开关从输入框下方移到输入框底部、紧挨「自动审批」的同一行，去掉「联网搜索」文字只留地球图标 + 开/关状态胶囊，修掉换行占高。② 助手拍照手机页 `/agentphoto` 补上板书拍照同款**框选 / 旋转裁剪**（拖动四角、旋转 90°、用整张 / 用这个区域，导出 JPEG 再上传）；补上**手机打字 → 电脑输入框**卡片：新增 `/agentphoto/text?t=<口令>` POST 端点（校验 `AgentPhotoToken` 后抛 `AgentPhotoTextReceived`），`AgentChatPanel` 收到后向 WebView2 发 `insert_text`，前端把文字插入当前助手输入框光标 / 选区处并聚焦（运行中也允许先填入，提示本轮结束后再发送）。离线 WebView2 端到端实测：手机页含裁剪与打字、`/agentphoto/text` 200 且事件收到文字、错误口令 401。
- 2026-12-20（四十四轮，拍照会话保持连接）：收起二维码不再断开手机端——前端 `×` / 再点「拍照」只隐藏卡片并发送 `hide_camera`（后端只置 `_photoQrVisible=false`），`AgentPhotoToken`、`AgentPhotoReceived`、`AgentPhotoTextReceived`、拍题外网中继都保持运行；再次点「拍照」用缓存的二维码地址重新显示（外网中继就绪后会自动更新地址），关闭期间收到的照片仍加入输入框并给一条通知（不重新弹出卡片），手机打字仍直接填入输入框。按钮在会话存活时保持高亮并提示「已连接，点击显示/隐藏二维码」；只有面板销毁/窗口关闭才 `StopCamera()` 真正断开。拍照按钮在模型运行中也可点开，方便边生成边拍下一张。
- 2026-12-20（四十五轮，AI 融入课堂 / 课堂讲评）：① 入口：课堂播放器底部控制栏与收起浮动条在「最小化」左侧新增「AI」按钮（`ai` 消息），点击展开 / 收起播放器右侧内嵌 AI 助手侧栏（`LessonPlayerWindow` 改为三列布局避开 WebView2 airspace，延迟到首次展开才 `Attach` `AgentChatPanel`）；播放器实现 `IAgentHost`（只读：`GetCurrentYamlAsync` 可用，`ApplyYaml/GenerateYaml/Revert/OpenCourseware` 明确拒绝，`PlayAsync` 在当前播放器定位页）并保持与课件共享会话。② 当前页上下文：注入页面脚本监视 `location.hash` 变化回报 `page:#N`，宿主用 `ClassroomReviewDeck.ReadPage` 提取当前页题面 / 答案 / 页面描述（实现 `IAgentPageContextHost`），`AgentLoop.BuildDynamicContextBlock` 追加「当前播放页：题目与答案」及本轮照片附件 id；翻页时自动刷新侧栏上下文。③ 批改与临时讲评课件：系统提示新增「课堂讲评模式」；新工具 `classroom.review`（仅播放器宿主注册）由 `ClassroomReviewDeck` 把对错结论、整体评价、步骤点评（错步标红）、正确解法分步、答案、同类变式、学生照片编成标准 `WholeLesson`（照片内嵌 `WholeFigure.Data`，解法走 `Reveal` 按步揭示），编译为单文件 HTML 落本机 `DataRoot/classroom-review/`（不污染课件库，保留最近 8 份），交给播放器内立即导航播放；播放时支持正常课件的批注 / 手写 / 翻页 / 字号与版式控制。④ 讲评中记住原课件与原页快照（题目 / 答案），顶部与浮动条出现「返回原课件」，讲完点一下回到原课件原页；讲评期间继续拍照批改下一份仍按原题上下文；连播换份 / `deck.play` 会离开讲评。⑤ 隐私放行：播放器宿主实现 `IAgentCloudPolicy.SkipCloudModelGate=true`，`CoursewareAgentService.SendAsync` 对其跳过 `cloud.model` 确认卡（老师明确允许直接发云端模型，手写解题截图几乎不含隐私）。回归新增 8 项（当前页题 / 答提取、临时课件生成与内容校验、上下文注入、`classroom.review` 播放与非播放器报错、附件 id 注入），全部通过。
- 2026-12-20（四十六轮，课堂助手去写死 + sleep 定时 / 翻页 / 讲题课件模块）：① 去掉「课堂只拍照讲评」的写死提示，改为「课堂播放器模式」通用助手：按老师意图灵活选择——拍照批改讲评、现场出变式题 / 随堂练习 / 小结、调用讲题课件模块、翻页 / 定时翻页、直接口头讲解。② 新增 `classroom.show`（`ClassroomReviewDeck.Build` 支持 `pages` 数组、每页 `title / question / notes / solution / answer / photos`，并新增 `autoAttachments=false` 仅讲评自动贴本轮照片；`photos: []` 可显式不要照片），生成临时演示课件并在播放器播放（不保存到课件库）。③ 新增 `classroom.lecture`：调用 Nova「讲题课件」模块（`LessonEngineLauncher.EnsureRunningAsync` + `LessonEngineClient.GenerateAsync` + `SaveLesson`，题目 / 答案缺省取当前播放页，数理化生自动 `MathText.ToTex`），生成讲题课件保存到课件库并在播放器内立即播放（`play=false` 只生成）。④ 新增 `classroom.page`（`IAgentPlaybackHost`）：`next / prev / first / last / goto` 精确翻页；整课课件（含临时讲评 / 演示）走 `#N` 定位刷新（揭示不提前展开）并等页号回报，非整课课件（如讲题课件）派发方向键；页面脚本回报 `page:#N|总页数`，返回结果带当前页与总页数（到头明确提示）。⑤ 新增 `sleep` 工具（`seconds` 0.2–60 秒，可解析 `"5s"` / `"5秒"`，取消立即中断），注册到课件范围与全局侧栏；配合 `classroom.page` 可实现「每 5 秒翻下一页」的循环（`sleep(5) → classroom.page(next)`，到最后一页自动提示）。回归新增 12 项全部通过。
- 2026-12-21（四十七轮，对话区按钮合并 + DeepSeek DSML + 参数剥壳）：① AI 对话框发送 / 停止合并为同一按钮（空闲 `↑` 发送、运行中 `■` 停止，主流智能体交互），窄宽度断点（≤520/460/400/350px）逐级隐藏 / 压缩提示、模型名、审批文字、上下文百分比、模型与联网按钮，保证发送按钮完整可见（随 2.1.1 发布）。② DeepSeek 新模型把工具调用按 DSML 文本标签（`<｜｜DSML｜｜ calls>` / `invoke name="…"` / `parameter name="…" string="true|false"`）写进正文：`AgentLoop` 新增 DSML 解析、`ToolCallTextFilter` 标记过滤、`LooksLikeMalformedToolText` 残缺识别，`ParseTextToolCalls` 支持 calls 块与裸 invoke。③ 工具参数被模型多包一层 `{"arguments": …}`（对象或 JSON 字符串）时，统一在原生 JSON / SSE / 文本协议入口经 `AgentToolCall.NormalizeArguments` 剥壳，修复「缺少 query / 缺少 path」反复报错。④ 询问 / 确认卡选择后不折叠的 CSS 修复：`.card.ask.collapsed > .actions, .card.gate.collapsed > .actions { display: none; }` 压住后出现的 `.actions { display: flex }`。回归新增 DSML / 参数剥壳等断言，全部通过。
- 2026-12-21（四十八轮，大模型修改封面出错修复）：现场会话（`s_5c9f2f86191b.json`，deepseek-flash，老师要求「把当前页版式都居中显示」而当前页是 `type: cover`）暴露四处叠加问题——`deck.page` 的 pageYaml 没带封面 meta、`DeckYaml.Write` 丢掉封面字段、`deck.edit_page` 替换单页时丢弃整课 meta、没有专门的封面工具，导致模型反复 `file.search` 扫 HTML 模板（甚至越权搜程序安装目录）。修复：① `DeckYaml.Write` 回写整课级封面字段（`brand / edition / lesson_no / lesson_name / period / org / cover_variant / cover_watermark / cover_scales`）；`DeckPlan.BuildLessonFromYaml` 解析同时兼容 snake_case 与契约 camelCase（`lessonNo / coverVariant / coverScales …`）及 `cover_scales` 映射（`YamlCoverScales`）。② `deck.page` 的 `pageYaml` 带上全部封面字段；`deck.edit_page` 的 `ApplySlideEdit` 从 slideYaml 的 meta 顶层键合并封面字段（`ApplyCoverMeta` + `MetaTopKeys` 只认 meta 直接键，`cover_scales` 里的 `brand` 等同名子键不会误清各行文字），未写的字段保留。③ 新增 `deck.cover` 工具：只改传入字段（`variant` A 左对齐 / B 居中对称 / 空=自动、`watermark`、`scales` 0.5–2.5 合并、`brand / edition / lessonNo / lessonName / period / org`），自动校验、checkpoint、直播事件并保存；非法 variant / 非数字 scales 明确报错。④ `ContractPack` 的 meta 说明与 schema 说明补 `cover_scales` / 别名，`BuildGuide` 新增「封面（type: cover）调整」章节，`PromptRules` / 系统提示 / `RepairPrompt` 同步写明「封面是整课级 meta 字段，优先 `deck.cover`，不要去翻 HTML 模板」。回归新增 15 项（封面往返、camelCase 兼容、pageYaml 带封面、edit_page 合并与保留、同名子键防误清、`deck.cover` 改版式 / 字号钳制 / 非法值、参数剥壳），全部通过。
- 2026-12-21（五十一轮，DeepSeek 原生工具调用修复）：用真实 DeepSeek API 验证发现 `deepseek-flash` 下我们下发的原生 tools 被 400 拒绝——`Invalid 'tools[0].function.name': string does not match pattern ^[a-zA-Z0-9_-]+$`（工具名带 `.`）；`AgentLlmClient` 随即标记 tools 不支持并降级成文本协议，DeepSeek 在文本协议下又输出 DSML / 参数再包一层，于是前面各种「工具调用格式」怪象反复出现。修复：原生 tools 下发时 `EncodeToolName` 把 `.` 编成 `__`（`deck.edit_page → deck__edit_page`），SSE / 非流式响应与回灌历史的 `tool_calls` 用 `DecodeToolName` 还原（`ToolRegistry.Definitions` 同步编码）；已验证 `deck.page` 400 / `deck__page` 200，DeepSeek 可直接走标准原生 tool calling，不再依赖文本协议兜底。回归新增工具名编码与 definitions 字符集校验 2 项，全部通过。
- 2026-12-21（五十轮，改表格字号报错 + 工具参数包裹兜底）：现场会话 `s_9cab08069569.json`（deepseek-flash，老师「把当前页的表格字号调小一点点」）暴露两处问题：① DeepSeek 把 `deck.edit_page` 参数又包了一层 `{"arguments":{page,slideYaml}}`（XML / DSML 单参数形式），`TryAddXmlCall` / `TryAddDsmlInvoke` 没剥壳导致「缺少 slideYaml」；修复为两处构造后统一 `NormalizeArguments`，并在 `AgentLoop` 工具执行前对全部调用再做一次规整兜底。② 单页修改校验把整课原有的 Check 质量提示（旧 define 页「定义卡被误用为提问」等，且被算了两遍）当成阻塞错误导致「校验未通过（2 条），未保存」；`DeckTools.Validate` 改为 `ValidateStructure` + `Check` 分开（不再重复），`FilterPreexistingErrors` 对比修改前 / 后的校验结果，只拦本次新引入的错误（原课件已有的契约 / 质量项不挡改字号、改封面），`deck.edit_page / deck.cover / deck.apply_yaml` 均接入；失败摘要同时带出前两条错误详情。回归新增 XML / DSML 参数剥壳、单页修改放行旧提示 + 新问题仍拦截 5 项，全部通过。
- 2026-12-21（五十四轮，教材索引新旧版防串册）：补齐六册数学教材索引（七上/七下/八上/八下/九上为 2024 版，九下为旧人教版）后发现新旧教材章号会重叠（九上第 26 章二次函数 / 第 27 章反比例函数 / 28 旋转 / 29 圆 vs 旧九下第 26 章反比例函数 / 27 相似 / 28 锐角三角函数 / 29 投影与视图），`TextbookIndex.Find` 只按节号打分、先扫到谁就命中谁，生成九上 26–29 章时可能串到旧九下教材。修复：① `TextbookIndex.Find` 新增可选 `textbook` 参数，命中时按索引根 `textbook` 字段加权（完全一致 +10，新旧版年份不同 -6）；`textbook.lookup` 增加 `textbook` 入参（九下旧教材传「人教版」）；`deck.draft / deck.generate / LessonPipeline / WholeLessonWindow` 全部调用传入当前教材版本。② `MatchScore` 把节名匹配改为与节号匹配叠加计分（同号不同节靠节名区分）。实测九上 26.1 二次函数 / 27.1 反比例函数与旧九下 26.1 / 27.1 分别命中正确册别；回归新增 2 项全部通过。
- 2026-12-21（五十三轮，Qwen4 / Qwen3-Coder XML 工具调用格式兜底）：上网核对确认 Qwen3-Coder / Qwen3.5 / Qwen4 使用专属 XML 工具调用格式（`<tool_call><function=name><parameter=key>值</parameter></function></tool_call>`），与 Qwen3 标准版的 Hermes JSON（`<tool_call>{"name":…,"arguments":{…}}</tool_call>`）不同；社区已知该系列模型高频「省略外层 `<tool_call>` 标签、只输出裸 `<function=…>…</function>` 并残留孤立 `</tool_call>`」，服务端解析不了时整段 XML 落进正文，Nova 旧逻辑会当成最终回答让任务停在半路。补齐兜底：① `LooksLikeTextToolCall` 识别裸 `<function=…>` 开头；`ParseTextToolCalls` 在 `<tool_call>` 包装解析之后增加裸 function 块解析，并清理残留的 `<tool_call>` / `</tool_call>` 标签；缺 `</tool_call>` 闭合但 `<function>` 完整也能解析。② `TryAddXmlCall` 参数正则泛化为支持属性（`<parameter name="k" string="true">123</parameter>` 按字符串原样保留，`string="false"` / 缺省仍做数字 / 布尔 / JSON 类型推断），兼容 Qwen3.5 等变体。③ `ToolCallTextFilter` 增加裸 `<function` 开始标记与孤立 `</tool_call>` 清理，流式时不把 XML 直播到对话框。④ `LooksLikeMalformedToolText` 识别只有 `<function=…>` 开头的截断调用，走丢弃 + 重试。⑤ Hermes JSON 兼容 `parameters` 字段；正文清理服务器未截断的 `<|im_end|>` / `<|endoftext|>` 等 Qwen 结束符。用本地 Qwen4（127.0.0.1:8000）实测原生 tool calling 正常（`deck__page → {"page":3}`），回归新增 6 项全部通过。
- 2026-12-21（五十二轮，等待决策卡滚动修复 + 删除快捷标签 + 一体机助手宽度预设）：老师反馈「用户决策卡在对话里上一下下移动、被『改第 3 页』那排快捷标签挡住」与「一体机上助手宽度拖不动」。修复：① 删除输入框上方 `.hints` 四个快捷 chip（`改第 3 页 / 打磨到全绿 / 校验 / 回退上一版`）及对应 CSS / 点击绑定，示例语句改入输入框 placeholder（「说说想怎么改… 例：把第 3 页改成拖拽分类 / 打磨到全绿 / 校验一下 / 回退到上一版」）。② 等待决策卡不再被底栏 / 标签遮挡来回移动：`app.js` `scrollBottom()` 在存在等待卡（`waitingTargetEl`）时优先把它完整滚入消息可视区；`refreshWaitingBar()` 末尾用 `revealWaitingCard()`（rAF 后按真实布局复查卡片底边）滚动。③ 助手宽度不再只能拖 4px 分隔条：新增 `Controls/AgentPanelLayout.cs`（窄 360 / 标准 460 / 宽 640 / 半屏 50% / 收起，`ResolveWidth` + `ClampWidth` 限制 300 至窗口宽-420，默认下限 300 起，窗口太窄仍 ≥300）；对话顶栏新增 `⇔` 宽度按钮与 `.width-menu` 菜单（触屏最小 42px 行高，localStorage 记忆选中预设），`AgentChatPanel.WidthRequested` 事件 + `agent_width` 消息发给宿主；`AgentUiPrefs.PanelWidths` 按窗口 key（whole / editor / library / workbench / player / browser）落盘恢复宽度；七个宿主窗口（整课 / 编辑器 / 课件库 / 工作台 / 主窗口 / 播放器）接线 `AgentWidth_Requested`；全部窗口 GridSplitter 4px→12px（透明热区 + 4px 可见条，触屏好按）。
- 2026-12-21（四十九轮，对话框 / 产物 / 记住模型 / 跨网手机打字四项反馈）：① 输入框：把「Enter 发送 · Shift+Enter 换行」从底栏移进输入框内部（`.composer-tip`），修复模型按钮因父容器被压缩仍按内容宽度绘制、文字压到发送按钮上的问题（`.model-btn { max-width: 100% }` + `.model-picker` 约束宽度）。② 产物只展示关键产物：`AgentLoop.IsKeyArtifact` 只放行 `deck / review / lecture`；`deck.render / deck.review / textbook.figure / aid.render_matrix` 不再上报截图产物（数据仍留在工具结果里给模型）；产物改为单行紧凑可点击卡片（按 kind + path 去重），点击发送 `open_artifact`，`AgentChatPanel.OpenArtifactAsync` 优先经宿主 `OpenCoursewareAsync` 在 Nova 中打开 HTML 课件，失败退回默认程序打开。③ 记住老师选择的模型：`AgentUiPrefs` 新增 `SelectedModelBaseUrl / SelectedModelId / SelectedModelLabel`，`UseModel` 落盘，`AgentModelConfig.FromSettings` 启动 / 新窗口时恢复（端点已删则回退默认本地模型）。④ 跨网手机打字：`LessonRelay` 支持 `agentphoto` 快照类型与文字回传，服务端 `relay.py` 的助手拍照外网页新增「手机打字 → 电脑输入框」卡片（`/ingest` 的 `text` 字段存为 `kind=text` 条目，`pull/state` 带 `kind`），电脑拉取后 `DeliverAgentPhotoText` 填进助手输入框；服务端已部署并补冒烟用例。回归新增产物过滤与模型记忆 4 项，全部通过。
- 2026-12-22（五十五轮，工具执行动效 / 改动记录压缩 / file.edit 教具诊断）：测试反馈三项 + 教具编辑诊断。① 工具执行动效：`Web/Agent/app.js` 工具卡片渲染为 `.card.tool.running`（`.tool-title` 流光 + 跳动点 `.tool-dots`、`.status` 旋转光环 + 「执行中 · 已用时 N 秒」每 500ms 刷新），`tool_done` 收成 `.done / .fail` 并显示结果摘要与耗时；`endRun` 调 `settleToolCards()` 收掉未回执卡片（标「已停止」、清计时器）；`style.css` 复用 `nova-flow / nova-think-pulse / nova-scan / nova-shimmer / nova-dot / nova-spin`。② 改动记录压缩：`addChangeSet` 将连续非 pending changeset 合并为一张 `.card.changeset.compact`，默认单行（实测 23px）「▸ 本轮改动 · N 步 · N 项 · 共 N 页」，点 `.cs-head` 展开 `.cs-body` 看每次 `.cs-step` 明细；「回退本轮」改为右侧 `.cs-revert` 兜底小按钮（取首个 checkpointId）；pending 改动不合并、默认展开。③ `file.edit` 改外部教具反复出错诊断（本地模型）：根因——草稿在 `DataRoot/agent/aid-drafts/` 不在 `FileWriteRoots`（传 `agent/aid-drafts/…` 或绝对路径被拒「只能写入工作区」）；裸文件名解析到 `workspace/` 下不存在；`file.edit` 精确匹配模型自写的长 HTML 经常 0 命中；`ResolveAidPath` 不识别 `agent/aid-drafts/` 前缀/裸文件名导致后续 `aid.lint / render_matrix / verify_visual / import` 找不到草稿。修复：`DeckTools.Files` 加 `aid-drafts / aid / draft / drafts / 教具草稿` 别名、裸文件名回退草稿目录、草稿目录写入视同 workspace 自动放行、`file.edit` 未命中提示改用 `aid.write`；`ResolveAidPath` 多级解析（绝对路径 / `agent/aid-drafts/` 或 `aid-drafts/` 前缀 / aid-drafts 目录 / cwd / 裸文件名按文件名兜底搜索）；`SafeAidFileName` 去掉 `.html/.htm` 后缀（修复 `aid.write` 传 `name="xxx.html"` 生成 `xxx.html.html`）；`aid.write` 描述/返回/系统提示统一要求改教具用 `aid.write` 传相同 name 整份覆盖；`AgentLoop` 排版提示补 reveals 字段并禁止 file.search/file.read 翻生成的 HTML/CSS。④ 验收扩展：`core_agent_ui_thinking` 新增工具动效（running / 已用时 ≥1 秒 / done + 耗时）与改动压缩（5 次合并为 1 张、≤36px、展开 5 步、回退按钮发 `{type:'revert', checkpointId:'ckpt1'}`）断言；新增 `core_aid_paths`（4 种路径解析 root=workspace、`aid.lint` 3 种路径、草稿 `file.edit` 自动放行、未命中提示含 aid.write）。

---

## 11. 实现进度（2026-12-19，进行中）

**验证状态**：`dotnet build` 通过；`tests/Nova.DeckRegression` 全绿；本地模型 `mistral-5-nano`（127.0.0.1:8000）冒烟通过：SSE 流式解析、原生 tool_calls 调用、`AgentLoop` 完整「模型→工具→结果→最终回答」（约 3.7 秒）。

**已完成（代码）**

| 模块 | 文件 |
|---|---|
| Agent 模型/事件/宿主接口 | `src/Nova.Browser/Agent/AgentModels.cs` |
| Agent 循环（工具调度/文本工具协议/取消/历史裁剪） | `src/Nova.Browser/Agent/AgentLoop.cs` |
| Agent LLM 客户端（流式、原生 tools、降级文本协议） | `src/Nova.Browser/Agent/AgentLlmClient.cs` |
| 权限闸（高风险确认卡：allow/always/trust/deny） | `src/Nova.Browser/Agent/AgentGate.cs` |
| 工具注册 | `src/Nova.Browser/Agent/ToolRegistry.cs` |
| 会话存储（按课件路径共享 + BindCourseware） | `src/Nova.Browser/Agent/AgentSessionStore.cs` |
| 快照/回退（HTML + sidecar） | `src/Nova.Browser/Agent/AgentCheckpointStore.cs` |
| 服务外壳 | `src/Nova.Browser/Agent/CoursewareAgentService.cs` |
| 工具（context.get / deck.read / deck.validate / deck.generate / deck.patch / deck.polish / deck.revert / deck.render / textbook.lookup / textbook.ensure_index） | `src/Nova.Browser/Agent/Tools/DeckTools.cs` |
| 外部教具工具（aid.write / aid.lint / aid.render_matrix / aid.verify_visual / aid.import） | `src/Nova.Browser/Agent/Tools/DeckTools.Aid.cs` |
| 外部教具静态检查 | `src/Nova.Browser/Agent/Aid/AidLint.cs` |
| 离屏渲染（隐藏 WebView2 宿主 / 课件渲染 / 教具矩阵） | `src/Nova.Browser/Agent/Render/{OffscreenWebHost.cs,DeckRenderService.cs,AidRenderService.cs}` |
| 教材 PDF 索引提取 | `src/Nova.Browser/TextbookIngest.cs`（PdfPig 宽松解析，索引 + 抽图） |
| 对话区（WebView2 + HTML/JS/CSS，事件/工具卡/变更卡/确认卡/主题变量） | `src/Nova.Browser/Controls/AgentChatPanel.xaml(.cs)`、`src/Nova.Browser/Web/Agent/{index.html,style.css,app.js}` |
| 整课窗口接入 | `WholeLessonWindow.xaml(.cs)`：默认最大化、右侧 400px 对话栏 + GridSplitter +「AI 助手」开关、`IAgentHost` 实现（当前 yaml / 应用 yaml / 生成 yaml / 回退）、`_agentSaveMode` 避免无弹窗阻塞 |

**行为要点**

- 修订（`deck.patch`）：`DeckRevisions.PageTurnPrompt` 页级补丁 → `MergePagePatch` → 校验/修复 ≤2 → 自动应用（`AssembleFromPlanAsync(openPlayer:false)`，覆盖当前课件并走 `LessonMerge`）→ 变更卡 + checkpoint；含删除页会先弹确认卡。
- 生成（`deck.generate`）：复用 `BuildSpecPrompt`（含 `ContractPack.SpecContext()`）+ 教材索引命中注入 → 直写 yaml → 校验/修复 ≤2 → `GenerateYamlAsync`（新文件，不覆盖当前）。
- 权限：默认自动放行；目前弹确认卡的只有「删除页」；覆盖老师编辑的冲突仍走现有 `MergeConflictWindow`（后续换成对话确认卡）。
- 会话：按课件路径共享；首轮生成后自动绑定新课件路径。

**多入口与共享会话（2026-12-19 续）**

- **课件编辑窗口** `CoursewareEditorWindow`：右侧 380px 助手栏（可拖宽 / 顶部「AI 助手」收起）+ `IAgentHost`；读取当前编辑态（含未保存修改，从 `window.__novaEd.D` 取）、落盘后重载编辑页并刷新上下文；`GenerateYamlAsync` 在编辑窗口拒绝并提示去整课窗口；回退走 checkpoint 并重载编辑页。
- **课件库** `CoursewareLibraryWindow`：右侧助手栏；`scope=library`（只读），选中整课课件时 `CoursewarePath` 指向该课件（与编辑/整课窗口共享同一课件会话），选中项变化自动 `RefreshContext`；修改/生成/回退在库上下文明确拒绝。
- **浏览器全局侧栏** `MainWindow`：工具栏「AI」按钮 + `Ctrl+Shift+A`（全局键盘钩子，WebView2 聚焦时也生效）；`scope=global` 只注册 `context.get`（不加载课件工具、不碰课件数据），系统提示词切换为通用问答；切换标签时刷新上下文；侧栏延迟到第一次打开时才创建 WebView2，避免每个主窗口都起一个空面板。
- **共享会话**：`AgentSessionStore` 按会话文件 mtime 自动重载另一端窗口刚写入的会话；`AgentChatPanel` 在页面就绪 / 会话切换时下发 `history` 事件，前端回放最近 40 条用户输入与助手最终回答；`CoursewareAgentService.EnsureSession` 在没有当前课件时按宿主 `scope` 取会话（从选中课件切回库/全局不再沿用上一份课件会话）。

**工具补全与云端确认（2026-12-19 续）**

- `deck.page`：只读单页（`page` / `pageTitle`），返回单页 yaml 片段 + 摘要（页型/环节/分钟/揭示数/块数/图数/几何/教具/交互件）。实测：命中第 3 页《算术法 VS 方程法》，`pageYaml` 494 字；不存在的标题返回可用页标题清单。
- `textbook.figure`（`Agent/TextbookFigure.cs`）：`Windows.Data.Pdf` 渲染指定页 + 0–1000 归一化 `bbox` 裁切（WPF `CroppedBitmap`），落 `DataRoot/agent/textbook-figures/<bookKey>/`；`bookId`（书名包含）/`pdfPath`/年级学科章节自动定位 PDF。实测七年级上册 `source.pdf` 第 1 页：整页 2520×3561（1.29MB，737ms）、裁切 1261×1568（151KB，206ms）；页码越界报「共 202 页」。
- **云端模型确认**：`CoursewareAgentService.SendAsync` 在非本地端点（`Uri.IsLoopback=false`）且会话带课件上下文时，先经 `AgentGate("cloud.model")` 弹确认卡；拒绝则不发请求、写入一轮说明并正常结束事件流（`gate_pending → gate_done → run_start → delta → run_end`）；选择「本会话总是允许」后不再询问。实测假云端端点拒绝路径通过。
- `textbook.ensure_index` / `deck.render` / `aid.*` 已在前述落地；`deck.read`/`textbook.*` 的说明字样同步更新进系统提示词。

**整课窗口体验与自动化测试（2026-12-19 续）**

- 整课窗口 `F11` 真全屏（铺满所在显示器含任务栏、退出还原窗口状态 / 位置 / 置顶）。
- 助手分栏宽度与折叠状态持久化到 `DataRoot/agent/ui.json`（`AgentUiPrefs`）；拖动分隔条结束后保存，双击分隔条复位 400px。
- `tests/Nova.DeckRegression` 末尾新增「课件助手：核心逻辑」回归（19 项全过）：文本工具协议三段解析、`AidLint` 正反例（外链 / 联网 / 危险 API / 越权 / 自适应 / 重置 / 主题 / >5MB）、`AgentGate` allow/always/deny/取消 + 事件顺序、`AgentContextBudget` 估算与 usage 优先、`AgentSessionStore` 课件共享 / 磁盘重载 / global 独立。

**整课窗口中间画布（2026-12-19 续）**

- `WholeLessonWindow` 中间区拆成 `CanvasLayer` / `FormLayer` 双层：左侧选中课件即切到画布，`FormLayer` 保留原长表单与固定底栏（表单头加「画布预览」按钮可切回）。
- 画布：顶栏显示课题 / 年级·学科·环节·页数·文件名 + 「新建整课」（切回表单）/「✎ 编辑」（打开 `CoursewareEditorWindow`，共享会话）/「▶ 播放」；主体左 210px `CanvasPageList`（168×94 缩略图 + 序号标题），右 `CanvasPreview` 大图（1600px 解码）。
- 缩略图来自 `DeckRenderService.RenderAsync(960×540, measure:false, proj:false)`，缓存 key = `path|mtime ticks`，内存最多 6 份；渲染中切课件/回退会取消旧任务并重渲染。
- 交互联动：点页即更新 `_agentSelectedPage` → `AgentPanel.RefreshContext()` 作为 `@当前页`；Agent 应用 yaml / 回退 / 重新生成后画布自动刷新；删除当前课件时退回表单层。
- UI 构造探针（STA + 离屏 owner 窗口）：`WholeLessonWindow` / `CoursewareEditorWindow` / `CoursewareLibraryWindow` 三个窗口 XAML 与构造均通过。
- 画布实测（用 `D:\nova\data` 的 `整课-总第 01 课时 · 5.1.1 从算式到方程`）：18 页缩略图首次渲染 7.8s，选中页标题/元信息/大图正常；`CanvasPageList.SelectedIndex=1` 后大图刷新且 `_agentSelectedPage` 更新为「登山追及：先估后算」（`@当前页` 联动生效）。

**冲突确认卡与教学工作台助手（2026-12-19 续）**

- **覆盖老师编辑的冲突确认卡**：`IAgentHost` 新增 `ConfirmAsync`，各宿主转给 `AgentChatPanel.ConfirmAsync` → `CoursewareAgentService.RequestGateAsync`（与工具共用同一 `AgentGate`）；`SaveLesson` 改为 async 并在 `_agentSaveMode` 下遇到合并冲突时弹 `deck.conflict` 确认卡而不是 `MergeConflictWindow` 模态窗：
  - 允许 / 本会话总是允许 / 以后信任 → `MergeChoice { AllUseYaml = true }`，冲突字段采用本次 yaml（覆盖老师修改），未冲突内容照常合并；
  - 拒绝 → `MergeChoice()`，冲突字段保留老师修改，其余更新照常合并，并在 sidecar 记录 `mergePending`；
  - 取消本轮 → `OperationCanceledException` → `ApplyYamlAsync` 返回「已取消：本次修改没有写入课件」。
  - 手工生成 / 重新生成仍走原 `MergeConflictWindow` 弹窗。
- **教学工作台助手入口**：`TeachingWorkbenchWindow` 右侧加 380px 助手栏 + 拖动分隔条、标题栏「AI 助手」折叠钮；实现 `IAgentHost`（`Scope="workbench"`，只读拒绝修改 / 生成 / 回退）；`CoursewareAgentService.EnsureSession` 将 `workbench` 归一到 `library`，与课件库共用同一份只读库会话；系统提示词与前端上下文前缀分别补 `workbench` 分支。
- 回归：新增 4 项「合并冲突」测试（同一字段双方都改识别冲突、allow 用 yaml、deny 保留老师、`mergePending` 记录与清除），共 23 项全过。

**播放定位与追问工具（2026-12-19 续）**

- **`deck.play`**：入参 `pageTitle?` / `page?`（都不传时用当前选中页，没有则从头）；按页标题宽松匹配（包含 / 去空白标点），找不到返回可用页标题清单；调用 `IAgentHost.PlayAsync` 打开播放器。`LessonPlayerWindow` 新增 `startPage` 参数，通过 URL `#N` 让整课模板从指定页开始（模板 `01-boot.js` 原生解析 hash）。
  - 整课窗口 / 课件编辑 / 课件库（选中课件）均可打开；教学工作台 / 全局侧栏明确拒绝并提示去课件窗口。
- **`user.ask`**：入参 `question`（必填）、`options?`（最多 6 个）；发出 `ask` 事件，前端新增「需要老师补充」卡片（问题 + 可点选项，点选项直接作为回复发送）；工具返回 `{question, options, awaitingUser:true}`，系统提示词要求提问后直接结束本轮、不要瞎猜。课件范围与全局侧栏均注册。
- 回归：新增 3 项（课件范围含 `deck.play`/`user.ask`、全局侧栏只含 `context.get`/`user.ask`、`ask` 事件结构），共 26 项全过。

**真实课件评测与优化（2026-12-19 续，七上数学 1.1《正数和负数》）**

- **首测（优化前）**：本地 `mistral-5-nano` 端到端 571s；外层连续 4 次 `deck.generate`（失败原因 `meta.lessonNo` 类型应为 string 等），首版 11 页 / 6 环节存在四个问题：① 混入后续小节「数轴」；② 例题 1 排在「正数/负数定义」之前；③ 例 1 第（2）问被索引粘成「250g」；④ 6/11 页在最小缩放 0.76 下纵向溢出（最大 172px）。
- **修复**：
  - **教材抽取**（`TextbookIngest.cs`，索引 schema 2→3）：词先归一化再判空格（修「2」+「50」粘成「250」）；`（）N` 归位为 `（N）`；私用区字符映射（`E010`→`.`、`E011`→`-`，其余丢弃）；纯标点行视为垃圾；第 1 章完整分出 6 节（1.2.2/1.2.3/1.2.4 恢复），全册 28 节。
  - **教材依据**（`TextbookIndex.cs`）：`Brief` 新增「教材正文」概念段落（最多 8 段）；过滤无图注的「第 N 页图 N」噪声；`Find` 支持 `topic` 补位（章节只写「第1章 有理数」时用课题命中小节）。
  - **生成提示词**（`WholeLessonWindow.BuildSpecPrompt` + `DeckTools.DeckGenerate`）：明确只讲本节、不提前引入后续小节；新授课按「情境导入→探究新知（先概念）→例题精讲→当堂练习→小结作业」；每页 reveals ≤3 条、每条 ≤40 字；meta 只写必要字段并给出字符串/引号提示；教材数字残缺时不臆造。
  - **修复轮**：保留任务参考（老师要求 + 教材依据 + 约束）+ `RepairPrompt` 增加可选字段/字符串引号提示；失败摘要带上第一条报错。
  - **版面自检**：`deck.generate` 校验通过后用 `DeckRenderService` 离屏量测 1280×720，有溢出则让模型精简一次再校验，仍溢出则带 `warnings.layout` 保存；回归新增 2 项提示词断言。
  - **标签归类**：`TagsForLesson` 在规格章节与工作台上下文不同时不再沿用旧 `ChapterId/ChapterPath`。
- **复测（优化后）**：同题同模型 97s（~5.9× 加速），1 次 `deck.generate` 直接通过；5 个环节顺序正确，无「数轴」等后续小节；例 1（＋65g/−30g、50g/−27g）、例 2（体重、手机销量）与教材一致，定义采用教材原话；11 页全部 reveals ≤3；独立渲染量测 0 溢出 / 0 显示不全 / 最小字号 15px，契约/认知/版面警告均为 0。
- **剩余限制**：1.1 练习第 1 题的分数在 PDF 里位于多行排版，索引仍无法还原（生成时按提示跳过该小题，未编造）；1.2.1 节索引仅含 1 页正文（该节实际篇幅短）。

**define 定义卡治理（2026-12-19 续）**

- **问题**：真实生成课件里模型（本地 / 云端均如此）爱用 `type: define` 的黄色「定义」卡承载提问 / 教材说明（如「教材说明：…请问“+”“-”分别读作什么？…吗？」），数学定义是固定的，不能自编或拿定义卡装问题。
- **根因**：`ContractPack` 未把 `boxCaption` 列入页级键、schema / guide / 提示词没有 define 使用规则；`ApplyStem` 把 `stem` 直接放进 box 且默认标题「定义」；`DeckPlan.Check` 只查「有没有可见定义」，不查内容是不是定义。
- **三层治理**（不是改卡片外观，而是管住谁能写进这张卡）：
  1. **契约层**（`ContractPack`，v1.0.0→v1.1.0）：`PageKeys` 加 `boxCaption`；`page.stem` / 新增 `page.boxCaption` 说明；guide 新增「define 页（定义卡）规则」；`PromptRules` 加 define 一行。
  2. **装配/校验层**（`DeckPlan.FixDefineMisuse`，排在 `EnsureDefineVisible` 之前）：define 页框内是提问 / 辨析 / 练习（？、请问、吗、试一试、判断下列…）→ 页型改 `practice`、框改题目块、`Do` 复位为练习默认；框内既非定义 / 法则 / 结论又沿用默认「定义」→ 框题改为 提示 / 方法 / 情境 / 类比 / 要点；真定义（`IsDefinitionText` 或揭示里有定义）保留「定义」。两类都产出 Check issue，智能体生成时会触发修复轮让模型自己改 yaml。
  3. **提示词层**：`BuildSpecPrompt`、`BuildPagePlanPrompt`、`BuildCyclePrompt` 与 `DeckTools.DeckGenerate` 的 taskNote 均补 define 规则（陈述句、教材原话、不得改写；提问用 predict/practice/demo；提示类写 `boxCaption`）。
- **验证**：回归新增 12 项（define 装提问报出并改练习页 / 框变题目块 / Do 复位 / 真定义保留 / 非定义框题改「提示」 / `boxCaption` schema 通过 / 4 处提示词断言）；用真实生成的 1.1 课件实测：p3《正数与负数的定义》（定义+请判断）、p4《正号与负号》（教材说明+请问…吗）均被识别并改为 `practice`，原内容不丢。

**对话管理与维护（2026-12-19 续，借鉴 Trae 侧栏）**

- **数据层**（`AgentSessionStore`）：上下文（课件路径 / 课件库 / 通用）下可保存多份会话；`key-*.txt` 记录该上下文的当前会话（新建 / 切换写回，重新打开按索引恢复；索引缺失时按最近一份兜底）。新增 `CreateForContext`、`ListForContext`（摘要：标题 / 时间 / 消息数 / 是否空 / 最近状态）、`Rename`、`RemoveMessages(id)`、`Delete`（清掉指向它的 key 文件）、`DeleteEmptySessions`；`GetOrCreate`（全局 / 课件库）也持久化 active 索引。`AgentSession` 增加 `LastStatus`。
- **服务层**（`CoursewareAgentService`）：`ContextLabel / ListSessions / NewSession / SwitchSession / RenameSession / DeleteSession / ClearCurrentSession / CleanEmptySessions`；切换/删除仅允许当前上下文，删当前自动回退到最近一份或新建。`AgentLoop` 首条用户消息自动生成对话标题（≤28 字），并在回合结束记录 `LastStatus`。
- **对话区前端**：顶栏新增「对话记录 ☰」与「＋ 新建对话」；抽屉内含上下文分组标题与数量、搜索框、新建按钮、会话列表（当前高亮、更新时间、消息数、上一轮出错 `!` 标记）、悬停操作（改名 / 删除二次确认）、加载更多（每页 15/20）、底部「清空当前对话」「清理空对话」（均二次确认）。运行中禁止切换/新建/删除/清空并提示先停止。
- **验证**：回归新增 11 项（多会话 / 当前切换 / 列表排序 / 重命名落盘 / 切换后新窗口恢复 / 切换不丢消息 / 清空保留会话 / 清理空对话 / 删除回退 / 全局分组）全部通过；离屏 WebView2 探针实测：打开抽屉、列表渲染、点新建后列表出现新会话并可切回。已知限制：当前只列当前上下文（当前课件 / 课件库 / 通用），跨课件切换需宿主提供打开课件能力后再做。

**图片输入与会话附件（2026-12-19 续）**

- **存储选型**：会话本来就存 JSON（`DataRoot/agent/sessions/s_*.json`），不是 txt；`AgentMessage` 新增可选字段 `attachments`（`{id,kind,name,mime,path,thumb,size,width,height}`），向后兼容旧会话。图片原图 + 缩略图存文件 `DataRoot/agent/attachments/<sessionId>/`，JSON 只存相对路径——不把 base64 塞进消息正文（参考 Cursor 的 SQLite+blob、Claude Code 的 JSONL 内容块、Continue/LibreChat 的附件存储：**转录/结构走 JSON，二进制走独立文件，调用模型时再转 data URL**）。
- **附件存储**（`AgentAttachmentStore`）：`data:image/...;base64` 解码、PNG/JPG/GIF/BMP 识别、单张 ≤8MB、一次最多 4 张、WPF 解码宽高并生成 ≤360px PNG 缩略图；`ThumbnailDataUrl` 给前端预览；清空对话/删除会话/压缩上下文/删除待发送图片时同步清理文件。
- **发送链路**：`CoursewareAgentService.PendingAttachments` 管理待发送图片；`SendAsync` 支持「只发图片」（正文占位「（图片）」）；`AgentLoop` 用户消息携带附件；`AgentLlmClient.BuildMessages` 对带图用户消息输出 OpenAI 多模态 `content: [{type:text}, {type:image_url, image_url:{url:data:...}}]`；上下文用量与裁剪估算计入图片（约 800 token/张）；切云端模型时 `cloud.model` 确认卡明确提示「含 N 张图片」。
- **前端**：输入框上方待发送缩略图（可移除）；图片按钮 / 文件选择 / 粘贴截图 / 拖入；消息气泡显示缩略图；历史恢复重新下发缩略图；运行中禁止添加图片。
- **验证**：回归新增 11 项（非图片拒绝 / PNG 落盘宽高 / 原图+缩略图文件 / 缩略图 data URL / JSON 往返引用 / JSON 不含 base64 / 多模态 content 数组 / 上下文用量 / 会话存读 / 清空删除文件 / 删会话清目录）；离屏 WebView2 探针验证 `attach_image` → 待发送缩略图出现（`data:image/png;base64,`）→ 点移除后清空。已知限制：WPF 不内置 WebP 解码，暂不支持 WebP；模型需支持多模态（本地 `mistral-5-nano` 已支持 images，云端模型会走确认卡）。

**自主生成工具链（2026-12-19 续，轻约束 / 强工具 / 自反馈 / 可回退）**

- **草稿区**（`AgentDraftStore`）：`DataRoot/agent/drafts/<draftId>.yaml`，主 Agent 迭代期间不碰课件库；`draftId` 可在 `deck.read / deck.page / deck.validate / deck.render / deck.review / deck.edit_page / deck.apply_yaml / deck.save_draft` 间传递，避免每轮重贴整份 YAML。
- **新工具**（`DeckTools`）：
  - `deck.contract`：按需取 rules / guide / schema / example，模型可自己写 yaml；
  - `deck.draft`：内层模型一次生成草稿（不再内置修复轮/版面精简轮），或 `yaml` 参数直接存入模型自己写的 yaml；返回 draftId + 校验问题；
  - `deck.review`：指定 draftId / 内联 yaml / 当前课件 → 离屏渲染截图 + DOM 量测（溢出/裁切/重叠/字号/超时）+ 多模态识图（版面、公式渲染、图形异常、明显数学错误；批 4 张）+ 契约/语义/认知/预算校验，统一返回 `issues[{page,title,source,severity,code,message}]`、截图路径与 metrics；可 `pages/page/pageTitle` 聚焦、可 `vision=false`；
  - `deck.edit_page`：只替换一页（page/pageTitle + slideYaml，支持 pageYaml 或裸单页映射；可改标题/移到别的环节）；草稿改完返回新问题继续迭代，当前课件校验通过才保存并自动 checkpoint + 变更集；
  - `deck.apply_yaml`：整份应用（含删除页确认 gate、checkpoint、变更集），用于结构性大改；
  - `deck.save_draft`：草稿校验通过后保存为新课件（不覆盖当前课件），成功后清理草稿并出变更集。
- **Agent 引导**：系统提示改为「生成优先走 deck.draft → deck.review → 读页/改页 → 再 review → deck.save_draft（通常 1–3 轮）；只有快速初稿才用 deck.generate」；最大工具轮次 8→12。
- **验证**：完整回归通过；新增 9 项（工具链注册 / 草稿区创建读写更新删除 / 页面级修改按页号与按标题、其余页保留、移环节、缺页提示）；离屏探针端到端实测 `deck.draft(yaml) → deck.edit_page(draftId) → deck.review(draftId, vision:false)（真实渲染 2 页，0 问题）→ deck.save_draft（生成含改页内容、草稿清理）→ deck.contract` 全通。保留 `deck.generate` 作为旧一键快捷方式（其内部固定修复/版面轮不再作为主路径）。

**长期记忆与轮次上限（2026-12-19 续）**

- **轮次上限**：`AgentLoop` 默认最大工具轮次 12→**200**（clamp 1–500），适配「草稿→评审→改页→复验」以及大规模多步任务；达到上限时会在对话里提示并保存会话，可继续发消息接着做。停止按钮仍可随时中断。
- **长期记忆**（`AgentMemoryStore` + `Agent/Tools/DeckTools.Memory.cs`）：
  - 存储：`DataRoot/agent/memory/memory.json`（可直接人工编辑），条目 `{id, content, tags, createdAt, updatedAt, archivedAt, uses}`；活跃上限 **1000 条 / 单条 ≤6000 字 / 标签 ≤16 个（每个 ≤24 字）/ 活跃总量 ≤20 万字**。
  - 容量处理（借鉴 Trae / Qoder / Claude Code 的「大容量存储 + 上下文按需检索 + 压缩归档」）：`memory.write` 超出预算时把最少使用、最久未更新的旧条目追加到 `memory-archive.jsonl`（原文归档，不再静默删除），新条目保留；`memory.read` 命中时累加 `uses`。
  - `memory.compact`：把旧/少用条目（可 `ids` 指定，或按 `count` 选最久未用的若干条）交给当前模型合并压缩成更少的可复用经验（`maxResult` 默认 6），原条目先归档到 `memory-archive.jsonl` 再从活跃记忆移除；送模型前限制约 2.4 万字避免本地上下文溢出。
  - `memory.write` / `memory.read`：同前（按 id 更新、同正文去重；关键词 + 标签检索，默认 8 条、最多 50 条）；不传 query/tags 返回最近更新。
  - **容量与上下文分离**：记忆库可以持续长大，但每次进入模型上下文的由 `memory.read` 条数/字数控制；存储不怕大，上下文按需取。
- **验证**：工具注册断言扩到 `memory.compact`；回归新增 4 项（`uses` 累加、6000 字 / 16 标签上限、超 20 万字归档旧条目并保留新条目、归档文件落盘），连同原 8 项全部通过。

**全新安装体验三项修复（2026-12-22 续，零基础用户丝滑推进）**

- **云端模型便捷入口**：AI 对话框的模型菜单顶部新增「＋ 添加云端大模型（DeepSeek / 通义 / Kimi…）/ 添加·管理云端模型…」按钮（`open_model_manager`），点击直接打开 `MarkingModelWindow`（界面改名「模型服务管理」，说明改为 AI 助手 / 课件生成 / 自动阅卷 / 课堂讲评通用）；`SettingsWindow` 的本地 AI 页顶部也增加「管理云端模型」按钮；模型保存后即刻出现在模型列表，`AgentChatPanel` 订阅 `LlmProfileCloud.Applied` 与窗口打开后都会重新读取端点并刷新状态。
- **无教学任务 / 无课件时聊天卡住**：`CoursewareAgentService.EnsureSession` 在 `courseware` 上下文且没有当前课件 / 粘性会话时不再把 `CurrentSession` 置空，而是创建一个未绑定课件的持久会话（后续产出课件时自动绑定）；`SendAsync` 在极端情况下也会兜底建会话或明确发 error 事件，绝不静默丢弃用户消息。`EnsureSession` 新增从磁盘刷新较新会话（`AgentSessionStore.RefreshIfNewer`），跨窗口继续同一对话不丢上下文。
- **打破死板约束、自主产出课件**：`DeckTools.RegisterGlobal` / `CoursewareAgentService` 对全局侧栏也注册完整课件工具；新增 `AgentDeckBridge`（宿主解耦）：浏览器全局侧栏、课件库、教学工作台、课件编辑窗口调用 `GenerateYamlAsync / ApplyYamlAsync / GetCurrentYamlAsync / OpenCoursewareAsync / RevertAsync / PlayAsync` 时自动找到（或静默打开一个 `skipRestoreUi` 的）整课课件窗口执行，不再返回「请到整课课件窗口」；产出成功后把当前会话绑定到课件（`BindCourseware`）并让整课窗口采纳同一会话（`AdoptAgentSession / AdoptExternalSession`），打开产出页面上下文连续。系统提示整体放宽：全局侧栏可直说「直接调用工具完成，不要要求老师切窗口或手动导入 yaml/md」，各 scope 增加「主动完成 / 信息不全先合理默认并说明 / 报错先换工具再试」，仅真正缺关键信息才 `user.ask` 一次；课件库 / 工作台提示同步改为可新建与修改。
- **验证**：构建通过；回归新增 3 项（全局工具注册含 `deck.draft / save_draft / edit_page`、全局系统提示不再禁止课件工具且不推给老师切窗口、无课件 / 无教学任务时仍建立可用会话），全部通过；开发版启动响应正常。

**思考中提示与教具输出长度修复（2026-12-22 续）**

- **思考过程动效与耗时**：`Web/Agent/app.js` 的 reasoning 块改成「正在思考」动态状态（流光渐变文字、旋转光环、跳动圆点、底部扫描线、实时字数），并记录开始时间每 500ms 刷新「已用时 N 秒」，工具开始 / 正文开始 / 本轮结束自动收成「思考过程 · 已思考 N 秒 · N 字」；对应 `style.css` 新样式与动画。
- **外部教具被压成细栏（页 17 教具「加载困难」根因）**：`#body` 是定高纵向 flex 容器，`.embedbox` 的 `overflow:hidden` 让它在内容总高超出时被压到接近 0（iframe 仍保持高度，被裁掉 → 量测持续报 `div.embedbox overflowY 127–430`，截图上只剩「操作/批注」细条），模型因此对 12166 行 / 610KB HTML 反复 `file.read / file.search` 而无法解决。修复：`.embedbox{flex:0 0 auto}` 不参与压缩；`embedFitFrames()` 在终态版面（临时 `measure-all`、`body flex:0 0 auto`、忽略居中 `paddingTop`）计算可用高度，并预留教具后面同列揭示卡等块的高度，再乘 `height` 比例；若页面已很满（220px 会顶出舞台）则退让到实际放得下的高度（下限 140px，iframe CSS min-height 同步 140），避免出现「本页超出 32px，建议拆页」；`fitStage` 每次缩放迭代先重算教具高度再判溢出，缩放定稿后再算一次并重算居中。回归新增断言。
- **finish_reason=length 已有开头正文时的修复（验收 Agent 发现）**：本地 qwen4-35b-a3b 默认输出上限 8192 token，模型写教具前把整份 HTML 方案在思考里推演完，思考耗尽预算后只输出一句「现在开始写……」，但 `result.Text` 非空导致旧的 length 判断（只拦空正文）把它当成最终回答，教具没有真的写入。现在 `AgentLoop` 识别 `result.FinishReason == "length"`（无论是否已有开头文字）：原生流式已显示的气泡用 `discard_delta` 丢弃、本轮不写入历史，加专门提醒重试（最多 2 次）；默认未设 `max_tokens` 且厂商默认预算不足时，自动把本次重试的输出预算提高到 16k / 32k（`CompleteAsync` 新增 `maxTokensOverride` 参数，用户手填上限时仍尊重用户设置）；重试后仍截断才明确标注「输出达到长度上限被截断」并保留已输出部分。
- **AidGuide 骨架模板暗色重绘**：模板 `applyTheme` 只改 `data-theme` 不重绘 canvas，导致矩阵测试里暗色 initial（亮色画布）与 reset（暗色画布）不一致被报 `resetIssues`；现在主题切换后自动 `draw()`。
- **Nova 验收 Agent（`tests/Nova.Acceptance`）**：用本地大模型自动跑验收，避免老师手动逐个试错：沙箱 `NOVA_DATA_DIR` + 无头 `AcceptanceHost`（真实 HTML/sidecar 读写、真实工具实现、真实 offscreen WebView2 渲染）；`core` 套件跑默认设置 / DeckRegression / 真实 WebView2 思考动效 DOM（`.thinking` 用时每秒刷新 → 正文开始收为已思考时长）/ 整课含教具离屏渲染 / 教具模板矩阵；`e2e` 套件用本地模型跑无课件对话、改页、表格字号、重命名、文件工具、停止继续、自主产出整课、末页加「平面截正方体」外部教具并验证版面；`explore` 套件让本地模型根据能力清单自动生成更多探索场景并逐条执行 + LLM 评审；报告落 `.acceptance/runs/<run>/report.{json,md,html}`。运行：`scripts\run-acceptance.ps1` 或 `dotnet run --project tests\Nova.Acceptance\Nova.Acceptance.csproj -- --suite all`。
- **finish_reason=length 空回复 / 默认不设输出上限**：不再给大模型写死或默认发送 max_tokens。`AppSettings.LlmMaxOutputTokens` 默认 0（旧版自动保存的旧值因缺少新标记升级后一次性清空为 0）；`AgentLlmClient` 与 `LlmClient.ChatAsync` 在未明确设置时不发送 `max_tokens`，完全跟随模型 / 厂商默认输出上限；用户可在「设置 → 本地 AI → 单次输出上限（可选）」明确填写（支持大值，如 300000），仅此时发送，厂商 400/422 拒绝时折半并记住该模型上限。整课窗口 / 教案流水线 / `DeckTools` 内层模型调用全部改用该设置（不再写死 16000 或 Math.Max 下限）。`finish_reason=length` 且无正文/工具调用时 DeepSeek 系列关闭思考重试、其他模型追加「精简思考直接完成」提醒；`AgentLoop` 的空回复重试针对 length 使用专门提示；系统提示提醒教具先保证核心交互与规范。回归新增 `IsLengthLimitError` 与「默认不发送 max_tokens」2 项断言。

**外部教具链路审计与修复（2026-12-22 续）**

- 审计真实会话 `s_3a48cc81ded8` 发现：aid.write / render_matrix / verify_visual 本身通过，但 ① aid.import 被原课件已有的 3 条校验错误（旧 define 误用、缺图）挡住且先把教具文件写进了目录（留下孤儿文件），模型被迫改用 deck.edit_page 手动挂 embed；② 课件库 AI 在 ApplyYaml 后 Reload 清空列表选中项 → host.CoursewarePath 变 null，后续 deck.review / deck.read / deck.render 全失败，模型陷入反复 courseware.open 循环；③ 矩阵 wait 在 JS 里忙等阻塞渲染、drag 的 0 坐标被 `||` 回退、reset 判定只看 DOM 不看画布、自定义 actions 含重置时 interact 状态会等于初始而误报。
- 修复：`aid.import` 用 `FilterPreexistingErrors` 只拦新增错误，校验 / 保存失败回滚新文件或恢复旧文件，并回报忽略的既有问题数；`CoursewareLibraryWindow` 记忆 `_selectedPath`、ApplyFilter 按路径恢复选中、CoursewarePath 找不到列表项时回退到记忆路径，GetCurrentYaml/Play 也用 CoursewarePath；`courseware.open` 不再对课件库宣称只读，改名也自动重定位；矩阵 actions 逐条在 C# 执行（wait 用 `Task.Delay`），画布指纹新增 8×8×4bit 分格色值做容差差异判定，runActions 统计执行过程中是否真的变化；回归新增 `aid.import 忽略原课件已有校验错误并成功挂载` 断言。

**下一步（未做）**

1. ~~`WholeLessonWindow` 中间画布 + 「新建整课」表单抽屉化~~ **已完成（2026-12-19 续）**：双层画布/表单 + 离屏渲染缩略图 + `@当前页` 联动。
2. ~~教学工作台（`TeachingWorkbenchWindow`）助手入口~~ **已完成（2026-12-19 续）**：右侧只读助手 + 与课件库共享会话。
3. ~~`textbook.ensure_index`~~ **已落地（2026-12-19 续）**：`TextbookIngest.cs` 用 PdfPig（宽松解析）从教材 PDF 提取 `index.json`（6 章 / 23 节）与章节插图（内嵌 JPEG/PNG，本地抽了 90+ 张）；`TextbookIndex` 兼容 `chapters[]`；`deck.generate` 未命中索引时自动提取；新增 `textbook.ensure_index` 工具。已用七年级上册 `6.1.1 立体图形与平面图形` 实测命中（例 2 条、配图 18 张）。
4. ~~`deck.render`~~ **已落地（2026-12-19 续）**：
   - 整课模板 `05-flow.js` 新增 `window.__novaRender` 钩子（`titles/count/goto/done/measure/setProj`）：切页并展开到终态（时间线最后一拍 / v3 揭示全开），等 MathJax、图片解码与包间 iframe 稳定后再置完成；量测 `overflowX/Y`、`outOfView`、`clipped`、`overlap`、`fontMinPx`。
   - `Agent/Render/OffscreenWebHost.cs`：屏幕外隐藏窗口 + WinForms WebView2（防遮挡节流参数、每次用完即关、串行互斥、注入 `window.__novaErrors` 捕获脚本错误、`CapturePreviewAsync` 截图）。
   - `Agent/Render/DeckRenderService.cs`：编译 HTML 到 `DataRoot/agent/render/<key>/deck.html`，逐页切终态截图（`pNN.png`）并聚合版面指标；`DeckTools.Aid.cs`/`DeckTools.cs` 注册 `deck.render`（支持 `page/pageTitle/width/height/scale/measure/proj`，不传页则渲染全部页，上限 60）。已用 `contract/examples/lesson-5.1.1.yaml`（14 页）实测：6 页标题命中渲染成功、截图约 300KB/页，真实发现 3 页在最小缩放 0.76 下纵向溢出（42–139px）。
5. ~~`aid.*`~~ **已落地（2026-12-19 续）**：
   - `Agent/Aid/AidLint.cs`：静态检查（外链 / 联网 API / 危险 API / 越权 top/parent / 体积 >5MB / viewport / html 骨架 / 固定大宽度 / Pointer Events / touch-action / 命中区 <44px / hover 依赖 / 重置 / 主题适配）。
   - `Agent/Render/AidRenderService.cs`：教具 HTML 注入探测脚本（`__novaAidProbe`: 主题切换 / 模拟点击+滑块+pointer 拖拽 / 重置 / DOM 量测），在「尺寸 × 主题 × 状态（初始/交互/重置）」矩阵下逐格截图（默认 4 尺寸 × light/dark × 3 状态）并聚合溢出/越界/裁切/控件重叠/命中区/脚本错误。
   - `Agent/Tools/DeckTools.Aid.cs`：`aid.write`（草稿写 `DataRoot/agent/aid-drafts/`）、`aid.lint`、`aid.render_matrix`、`aid.verify_visual`（本地多模态 `ChatWithImagesAsync`，模型不可用时 `skipped:true`）、`aid.import`（lint 0 error → gate 确认 → 拷入 `<课件>/assets/教具/` → 写 `embed` → 校验 → checkpoint + 变更集 + 应用）。
   - 实测：样例教具 lint 全绿、矩阵 12 张截图 5.8s 完成（交互后画布点数从 0→2、重置回 0、暗色主题生效）；本地 `mistral-5-nano`（images:true）识图调用返回 `{"issues":[]}`（约 9s）；`aid.import` 假宿主端到端通过（gate allow → 文件拷入 → yaml 写入 embed → checkpoint → 变更集）。
   - 顺带修复：`ContractPack.ValidateYaml(text, baseDir = "")` 支持按 yaml 所在目录解析图 / 包间（`DeckTools.Validate` 透传 `BaseDir`），避免带图 / 带教具课件被误报「缺图 / 缺包间」。
6. 剩余高风险 gate：~~覆盖老师编辑（冲突卡）~~ **已完成（2026-12-19 续）**、写文件/换教具素材（`aid.import` 已有 gate）、导出/共享/上云、向云端发教材片段（`cloud.model` 已有 gate）。
7. Agent 模块单测（loop/gate/session/checkpoint/工具/TextbookIngest/AidLint）。

**已知限制（首版）**

- 修订/生成使用外层 agent LLM + 内层专用 LLM 两次调用（外层路由、内层写 yaml/补丁）；本地模型慢时可优化为单次调用。
- 课件库列表当前选中项不会自动改变「当前课件」上下文（需先生成/修订/载入课件）。
- `deck.patch` 暂只支持当前打开的课件（路径不同的课件先提示）。
- 快照回退不删除首次生成的新文件；冲突/老师编辑合并仍走旧弹窗。
- 教材 PDF 的多行分数（如 1.1 练习第 1 题）文字层被拆到多行，索引暂无法还原，生成时会跳过该小题。
