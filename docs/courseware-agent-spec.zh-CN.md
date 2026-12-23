# 课件智能体实施规格（V1）

> 日期：2026-12-19 · 状态：**规格定稿，待实施** · 配套研究记录：[courseware-agent-research.zh-CN.md](./courseware-agent-research.zh-CN.md)
> 范围：Nova 内嵌的课件智能体 V1（生成 + 修订 + 约束/校验/回退 + 外部教具）。
> 本文回答"做什么、接口长什么样、数据怎么流、怎么验收"；不展开逐行实现代码。

---

## 0. 已确认决策（来自 2026-12-19 讨论）

| 主题 | 决策 |
|---|---|
| 产品形态 | 嵌入 Nova（不是独立 App）；内核与 UI 解耦，未来可拆本地服务 |
| 对话 UI | **WebView2 承载对话区**；WPF 管全屏三栏布局与主题 |
| 整体布局 | 整课课件窗口默认最大化（`WindowState=Maximized`），`F11` 真全屏；左「课件库」/ 中「画布（预览 / 精细编辑 / 新建）」/ 右「对话」三栏可拖宽、可折叠、记布局 |
| 经典表单 | 「新建整课」长表单收进抽屉/向导，保留入口与现有控件 |
| MVP 第一版范围 | **生成 + 修订一起上** |
| 生成路径 | **模型直接写 `lesson.yaml`**，但复用现有 `LessonPipeline` 的提示词、教材约束、双闸与自动修复 |
| 双页面关系 | V1 **保留** 整课生成页与课件编辑页两个窗口、**会话按课件路径共享**；编辑页 V2 再收成中间画布视图 |
| 目录范围 | **Nova 课件库 + 指定工作区双支持**（桌面课件工作区里的 `lesson.yaml` / 教案 / 教材 / 教具） |
| 配套教材 | **索引优先 + 缺索引时从 PDF 提取**；当前 `source.pdf` 判定为**有文字层**；可按需截取/裁切图形；原稿 > 教材 > 模型知识 |
| 本地模型 | **本地默认 + 云端手动切换**；本地模型按多模态（支持识图）对待；保留云端端点下拉 |
| 确认粒度 | **默认全自动，仅高风险确认**；普通修改自动应用 + 变更卡留痕 + 可回退 |
| 高风险确认清单 | 删除页/整课；覆盖老师编辑（重装/合并冲突/回退）；写文件/换教具素材；导出/共享/上云；向云端发送教材片段/课件片段 |
| 外部教具 | V1 做到**从零写 HTML**；验收=**确定性检查为主 + 识图辅助** |
| 助手入口 | 整课课件窗口、课件编辑窗口、课件库/工作台、**浏览器全局侧栏**；全局侧栏为**同一助手按上下文切换**（课件窗口=课件专员；普通网页=通用问答，不碰课件数据） |
| 下一步 | 先出实施规格（本文），再进入开发 |

### 0.1 明确不做（V1）

- 不 fork/嵌入开源 coding IDE；不引入 Node/Python 运行时；
- 不做独立桌面 App、不做通用办公/IM 全能智能体；
- 不开放 bash / 任意脚本沙盒；
- 不做技能市场/第三方插件下载；技能/教具模板内置优先；
- 不做浮动停靠（tear-off）面板（L3，后置）；
- sidecar 级自由画布/分栏/裁剪等命令化编辑放 V2（V1 只做语义层 yaml + 简单 embed/教具）。

---

## 1. 总体架构

```
WPF 壳层
  MainWindow（全局侧栏） | WholeLessonWindow（三栏） | CoursewareEditorWindow（右侧栏）
  CoursewareLibraryWindow / TeachingWorkbench（右侧栏）
        │  WebView2 postMessage（JSON 双向）
        ▼
AgentChatPanel（WebView2：HTML/CSS/JS，离线资源，主题变量同步）
        │
        ▼
C# Agent Core（src/Nova.Browser/Agent/）
  CoursewareAgentService   ← 装配上下文、模型、工具、会话
  AgentLoop                ← 流式循环 / 工具调度 / stop / steer / 重试
  AgentGate                ← 权限闸（auto / 高风险确认 / trust）
  ToolRegistry             ← 工具 schema + 分派 + 结构化结果
  ToolCallAdapter          ← 原生 tool_calls → 文本工具块 → 单轮结构化输出
  AgentSessionStore        ← 会话按课件/工作区/全局 持久化
  DeckChangeSetService     ← 变更集、快照、回退、统一修订历史
        │
        ▼
工具层（Tools/）
  ContextTools | DeckReadTools | GenerationTools | RevisionTools | ValidateTools
  RenderTools  | TextbookTools | AidTools        | UserTools
        │
        ▼
Nova 现有服务（不改语义，仅补非交互入口）
  ContractPack / DeckPlan(.Build/.Check/.Warnings) / DeckRevisions / DeckYaml
  LessonMerge / DeckSources / WholeLessonHtml / LessonPipeline / LessonPack
  CoursewareStore / TextbookIndex / PdfToHtml / LlmClient / AppSettings.LlmEndpoints
```

### 1.1 建议文件落点

| 模块 | 文件（建议） |
|---|---|
| 内核 | `src/Nova.Browser/Agent/AgentLoop.cs`、`AgentEvents.cs`、`AgentGate.cs`、`ToolRegistry.cs`、`ToolCallAdapter.cs`、`CoursewareAgentService.cs`、`AgentModels.cs` |
| 会话/快照 | `src/Nova.Browser/Agent/AgentSessionStore.cs`、`DeckChangeSetService.cs` |
| 工具 | `src/Nova.Browser/Agent/Tools/*.cs` |
| 排课持久化统一入口 | 新增 `src/Nova.Browser/DeckPersistService.cs`（把 `WholeLessonWindow.SaveLesson` 的保存/合并逻辑抽出，供 UI 与 Agent 共用，禁止在 Agent 路径弹 `MessageBox`） |
| 教材 | `src/Nova.Browser/Textbook/TextbookIngest.cs`、`TextbookPdfText.cs`、`TextbookFigureCrop.cs`（对齐并扩展 `TextbookIndex.cs`） |
| 渲染量测 | `src/Nova.Browser/Agent/Render/DeckRenderService.cs`（离屏 WebView2 渲染 + DOM 量测） |
| 教具检查 | `src/Nova.Browser/Agent/Aid/AidLint.cs`、`AidRenderMatrix.cs` |
| 对话前端 | `src/Nova.Browser/Web/Agent/`（`index.html`、`app.js`、`style.css`、`markdown.js`、本地 MathJax/公式渲染依赖）；控件 `Controls/AgentChatPanel.xaml(.cs)` |
| 端口参考 | Game Studio `core/nova_core/agent.py`、`gate.py`、`ctxbudget.py`；Nova Studio `launcher/api/services/assistantService.ts`、`assistantTextTools.ts`；前端 `AssistantPanel.tsx`（仅参考设计与事件名，按 C# 重新实现） |

---

## 2. 数据结构

### 2.1 会话

```jsonc
// App.DataRoot/agent/sessions/<sessionId>.json
{
  "id": "s_...",
  "title": "第六章第7课时 修订",
  "scope": "courseware",            // courseware | workspace | library | global
  "coursewarePath": "D:\\Nova\\data\\cloud\\u152\\整课课件\\第6章 几何图形\\整课-....html",
  "workspacePath": "",              // scope=workspace 时的桌面/文件夹工作区
  "endpointId": "", "model": "",    // 为空=跟随 Nova 设置/当前下拉
  "createdAt": "2026-12-19T...",
  "updatedAt": "2026-12-19T...",
  "messages": [ /* AgentMessage[] */ ]
}
```

- 索引：`App.DataRoot/agent/sessions/index.json`（最近 50 个）。
- 写入：500ms 防抖 + 原子替换（tmp → Replace），写法参考 `DeckRevisions.Save`。
- **共享会话**：整课窗口、课件编辑窗口按 `coursewarePath` 查同一会话；课件库/工作台点开某课件后也进入同一会话。
- `reasoning` 只展示、不进入下一轮模型上下文（沿用 Nova Studio 规则）。

```jsonc
// AgentMessage
{
  "id": "m_...",
  "role": "user | assistant | system | tool",
  "content": "文本（Markdown）",
  "reasoning": "思考过程（可选）",
  "toolCalls": [{ "callId": "...", "name": "deck.patch", "args": {}, "brief": "改第 3 页" }],
  "toolResults": [{ "callId": "...", "ok": true, "summary": "改了 1 页", "detail": {} }],
  "changeSetId": "",
  "attachments": [{ "kind": "image|doc|yaml|textbook", "path": "", "title": "" }],
  "createdAt": "2026-12-19T..."
}
```

### 2.2 变更集与快照

```jsonc
// AgentChangeSet（随 Session 或单独存 agent/changesets/<id>.json）
{
  "id": "cs_...",
  "coursewarePath": "...",
  "source": "generate | revise | polish | aid | textbook",
  "createdAt": "2026-12-19T...",
  "status": "applied | pending | reverted",
  "base": { "yamlHash": "sha256:...", "sidecarHash": "sha256:...", "revisionVersion": 3 },
  "candidateYaml": "（若语义层有变）",
  "items": [
    { "pageTitle": "例1 移项", "kind": "add | remove | change", "summary": "改：题干「…」→「…」；揭示 2→3 条" }
  ],
  "checkpointId": "cp_...",
  "highRisk": []   // 例如 ["overwrite_teacher_edit"]；空白=全自动应用
}
```

```jsonc
// AgentCheckpoint（统一修订历史的一格）
{
  "id": "cp_...",
  "coursewarePath": "...",
  "source": "generate | revise | polish | aid | manual_edit | revert",
  "createdAt": "2026-12-19T...",
  "before": { "htmlPath": "...", "sidecarPath": "...", "yaml": "（可选，来自 sources 快照）", "lesson": { /* WholeLesson 或仅存的引用 */ } },
  "after":  { "htmlPath": "...", "sidecarPath": "...", "yaml": "..." },
  "note": "第 3 页改成拖拽分类",
  "reverted": false
}
```

- **统一历史**：现有 `DeckRevisions`（yaml 修订历史，按课题 key）继续保留；新增 checkpoint 覆盖"任何来源的落盘"（生成、修订、教具导入、编辑器手动保存、回退），是老师看到并可回退的唯一入口。
- 快照文件落在 `App.DataRoot/agent/checkpoints/<coursewareKey>/<cpId>.json`；目录可在 `agent/checkpoints/index.json` 维护。旧快照按每课件保留最近 30 个。

### 2.3 工具结果（结构化，取代"失败词"判据）

```jsonc
{
  "ok": true,
  "summary": "改了 1 页：例1 移项",
  "data": { /* 工具自定义结构 */ },
  "error": "",
  "artifacts": [{ "kind": "deck|image|html|textbook", "path": "...", "title": "..." }]
}
```

- 界面红/绿只看 `ok`，不再看文字里是否出现"失败"等词。
- `summary` 给人看（短），`data` 给模型下一轮用（可裁剪）。

### 2.4 事件协议（宿主 → WebView2 对话区）

统一 envelope：`{ "kind": "event", "event": { "type": "...", ... } }`

| type | 载荷 | 说明 |
|---|---|---|
| `run_start` | `runId, sessionId` | 一轮开始 |
| `delta` | `text` | 助手正文流 |
| `reasoning_delta` | `text` | 思考流（可折叠，不进上下文） |
| `plan` / `plan_update` | `todos:[{id,title,status}]` | 计划卡（生成/多步任务） |
| `tool_start` | `callId, name, brief, argsPreview` | 工具卡开始 |
| `tool_done` | `callId, name, ok, summary, artifacts?` | 工具卡结束（红/绿） |
| `changeset` | 见 2.2 | 变更集卡（自动应用后展示 + 回退按钮；pending 时展示接受/拒绝） |
| `gate_pending` | `permitId, tool, action, summary, risk, options:["allow","always","trust","deny"]` | 高风险确认卡 |
| `gate_done` | `permitId, decision` | 撤卡 |
| `ask_user` | `questionId, question, options?` | 追问（缺参时） |
| `artifact` | `kind, path, title, meta` | 产物卡（课件/截图/教具） |
| `error` | `message` | 错误提示 |
| `run_end` | `runId, status:ok|error|stopped, elapsedMs, usage?` | 一轮结束 |

Web → 宿主（同一桥）：

| type | 载荷 | 说明 |
|---|---|---|
| `init` / `ready` | 无 | 面板加载完，宿主回 `state`（模型列表、主题、会话、上下文） |
| `send` | `sessionId, text, contextRefs[], attachments[]` | 发送消息 |
| `stop` | `runId` | 停止本轮 |
| `permit` | `permitId, action` | 确认卡按钮 |
| `apply_changeset` / `reject_changeset` | `changesetId, pageTitles?` | 手动接受/拒绝（pending 时） |
| `revert` | `checkpointId` | 回退 |
| `open_deck` / `open_editor` / `play_page` | `path, pageTitle?` | 产物卡操作 |
| `pick_model` | `endpointId, model` | 切换模型 |
| `new_session` / `switch_session` | `sessionId?` | 会话管理 |
| `select_page` | `pageTitle` | 选中页 → 上下文 `@第N页` |
| `resize_panel` | 无 | 可选：通知宿主重新布局 |

宿主侧还向 Web 发送：`state`（会话、模型端点列表、当前课件摘要、主题变量）、`theme`（CSS 变量）、`context`（切换当前课件/选区）。所有 Web→宿主 消息按白名单校验字段类型与路径合法性，路径必须落在课件库/已授权工作区/教材目录内。

---

## 3. 工具接口（V1）

> 命名采用 `域.动作`。所有工具返回 2.3 的结构化结果。权限档位：`auto` = 自动执行；`gate` = 弹高风险确认（见 §6）。

### 3.1 上下文与读取

| 工具 | 入参 | 返回 `data` | 权限 |
|---|---|---|---|
| `context.get` | 无 | `{ scope, courseware:{path,title}, selection:{pageTitle?}, workspace:{path}, textbook:{bookId,indexReady} }` | auto |
| `deck.read` | `{ path? }` 缺省=当前课件 | `{ title, meta:{grade,subject,textbook,duration,cycles,pagesCount}, pages:[{title,type,cycle,minutes,flags,revealsCount,hasGeo,hasEmbed}], yaml, sidecarPath }` | auto |
| `deck.page` | `{ pageTitle }` | `{ pageYaml, slideSummary }`（只取单页，省上下文；pageYaml 含整课级封面 meta 字段） | auto |

### 3.2 生成与修订

| 工具 | 入参 | 行为 | 权限 |
|---|---|---|---|
| `deck.generate` | `{ topic, grade, subject, textbook?, chapter?, duration?, lessonType?, requirements?, sourceDoc?, planDoc?, options?, model? }` | 走 §4「模型直写 yaml」：教材/原稿依据 + 现有提示词约束 + 校验修复 → 产出整份 yaml → 装配/保存；若同名课件已存在→`gate`（覆盖） | auto（同名覆盖→gate） |
| `deck.patch` | `{ instruction, pageTitles?:[] }` | 走 §5：`DeckRevisions.PageTurnPrompt` 页级补丁（必要时整份）→ `MergePagePatch` → 校验 + 自动修复≤2 → 变更集；含删除/覆盖老师编辑→`gate` | auto（高风险→gate） |
| `deck.polish` | `{ maxRounds?: 4 }` | 复用"自动打磨到全绿"：`Check + CognitiveWarnings + BudgetWarnings` → `AutoPolishPrompt` 循环；变更集 | auto |
| `deck.validate` | `{ yaml? }` 缺省=当前 | `{ structErrors:[], cognitiveWarnings:[], budgetWarnings:[] }` | auto |
| `deck.apply` | `{ changesetId, pageTitles?:[] }` | 通过 `DeckPersistService` 落盘：合并 sidecar（`LessonMerge`）→ 重编译 HTML → 写 sidecar → 写快照；返回 `{ path, warnings }` | auto（覆盖老师编辑/合并冲突→gate） |
| `deck.revert` | `{ checkpointId? }` 缺省=上一个 | 从 checkpoint 恢复 yaml/lesson/HTML/sidecar；当前有未保存修改→`gate` | gate（若当前有改动） |
| `deck.cover` | `{ variant?, watermark?, scales?, brand?, edition?, lessonNo?, lessonName?, period?, org?, draftId? }` | 调整整课封面（只改传入字段，其余保留）：`variant` A 左对齐 / B 居中对称 / 空=自动；`scales` 各行字号 0.5–2.5；自动校验 + checkpoint + 直播事件 + 保存（`draftId` 改草稿）；封面是整课级 meta 字段，不要搜 HTML 模板 | auto |

### 3.3 渲染与校验可视化

| 工具 | 入参 | 返回 | 权限 |
|---|---|---|---|
| `deck.render` | `{ pageTitle?, scale?: 1, measure?: true }` | `{ images:[path], metrics:{ overflowX, overflowY, clipped:[], overlap:[], fontMinPx } }`（离屏 WebView2 加载 `WholeLessonHtml.Build` 结果） | auto |
| `deck.play` | `{ pageTitle? }` | 打开播放器定位到该页（`LessonPlayerWindow`） | auto（纯 UI 动作） |

### 3.4 配套教材

| 工具 | 入参 | 行为/返回 | 权限 |
|---|---|---|---|
| `textbook.lookup` | `{ grade, subject, chapter }` | 用 `TextbookIndex.Find` 取本节：`{ book, sectionId, sectionName, examples, exercises, figureCaps, brief }`；缺索引返回 `indexReady:false` | auto |
| `textbook.ensure_index` | `{ pdfPath? , bookId? }` | 按 §4.1 从 PDF 提取/补建索引与图（写入本机教材目录与工作区 `assets/教材/figures_*` 缓存）；返回 `{ indexReady, sections, figures }` | auto（只写本机教材/缓存；覆盖既有索引→gate） |
| `textbook.figure` | `{ bookId, page, bbox?:[x0,y0,x1,y1] }` | 从 PDF 页渲染并裁出 PNG（0–1000 归一化 bbox），返回 `{ path }` | auto |

### 3.5 外部教具（从零写 HTML）

| 工具 | 入参 | 行为/返回 | 权限 |
|---|---|---|---|
| `aid.guide` | `{ part?: all/spec/template }` | 返回外部教具写作规范（主题契约 / 触控 / 投影字号 ≥24–28px / 全屏按钮 / 固定按钮布局 / 测试流程 / 常见返工）与一份通过 lint 和矩阵检查的最小骨架模板 | auto |
| `aid.write` | `{ pageTitle, html? , name? }` | 把模型产出的 HTML 写入草稿目录 `DataRoot/agent/aid-drafts/`，返回 `{ draftPath, bytes, lint:{errors,warnings,issues} }`（自动附带静态检查摘要） | auto（草稿目录） |
| `aid.lint` | `{ htmlPath }` | 跑 §7.2 静态规则，另外检查缺失全屏按钮（no_fullscreen）、只写 prefers-color-scheme 的主题契约（theme_contract）、小于 18px 的字号（small_font）等告警；返回 `{ issues:[{code, message, severity}] }` | auto |
| `aid.render_matrix` | `{ htmlPath, sizes?:[[w,h]...], themes?:["light","dark"], proj?:false, actions?:[{action,...}] }` | 离屏 WebView2 在矩阵尺寸/主题/状态（初始、交互后、重置）下截图 + DOM 量测与功能检查：metrics 含版面指标、`interactionIssues`（交互后状态无变化）、`resetIssues`（重置未恢复）、`themeIssues`（暗色未生效）、`actionErrors`；`actions` 支持 click / set / drag / key / eval / wait 自定义真实交互。清单落盘供 `verify_visual` 复用 | auto |
| `aid.verify_visual` | `{ htmlPath?, shots?:[path], pageTitle? }` | 传 `htmlPath` 自动挑选最近一次矩阵的代表截图（各尺寸亮色初始 + 前两尺寸暗色初始 + 首个尺寸亮/暗交互后，≤8 张），也可显式传 `shots`；用多模态模型检查空白 / 越界 / 文字裁切 / 控件过小 / 可读性 / 暗色主题；返回 `{ issues:[{severity,message}] }`（模型无视觉时 `skipped:true`） | auto |
| `aid.import` | `{ htmlPath, pageTitle, embed?:{caption?,layout?,height?,step?,afterBlock?} }` | lint 必须 0 error；拷贝到 `<课件目录>/assets/教具/`（同一页已有教具时原地替换旧文件并保留原 caption / layout / height，不再生成 -2 / -3 副本）；写回 yaml `embed.src`；重编译；生成变更集 | **gate**（写文件/换教具素材） |

### 3.6 用户交互

| 工具 | 入参 | 行为 | 权限 |
|---|---|---|---|
| `user.ask` | `{ question, options?:[] }` | 在对话里向老师追问（缺年级/学科/课题/要求时） | auto |
| `web.search` | `{ query, topic? }` | 复用现有 `WebResearch` / DeepSeek Search API（`/v1/tools/search`）联网查网页资料，返回摘要 + 来源（标题/站点/日期/网址）；需老师在输入框下方打开「联网搜索」按钮（默认关闭，未开启 / 未配置 DeepSeek Key 会报错提示） | auto（默认关） |

#### 3.6.1 课堂讲评（AI 融入课堂）

- **入口**：课堂播放器底部控制栏（及收起后的右下角浮动条）在「最小化」左侧新增「AI」按钮；点击展开 / 收起播放器右侧内嵌 AI 助手侧栏（`LessonPlayerWindow` 实现 `IAgentHost`，复用 `AgentChatPanel` 与既有拍照 / 裁剪 / 手机打字链路）。
- **上下文**：播放器实现 `IAgentPageContextHost`，页面脚本通过 `location.hash` 变化回报当前页号；`ClassroomReviewDeck.ReadPage` 提取当前页题面、答案 / 揭示要点与完整页面描述，由 `AgentLoop.BuildDynamicContextBlock` 注入本轮上下文（含本轮照片附件 id）；讲评播放期间继续沿用进入讲评时的原页题目 / 答案快照，方便连续批改下一份。
- **批改与临时课件**：系统提示追加「课堂讲评模式」细则（对错结论、第一处错误与错因、步骤点评、规范正确解法与答案、可选同类变式，默认匿名）。模型收到照片后调用 `classroom.review`（仅在播放器宿主注册）：`ClassroomReviewDeck` 把 `verdict / summary / steps / solution / answer / variant / photos / cases` 编成标准 `WholeLesson`（学生照片内嵌为 `WholeFigure.Data`，正确解法走 `Reveal` 按步揭示），编译为单文件 HTML 落在本机 `DataRoot/classroom-review/`（不写入课件库，保留最近 8 份），交给播放器内立即导航播放；播放时沿用正常课件的批注 / 手写 / 翻页 / 字号线控等功能，底部出现「返回原课件」回到原课件原页。
- **灵活模式（不只拍照讲评）**：系统提示改为「课堂播放器模式」，按老师意图选择动作：拍照批改讲评（`classroom.review`）、现场出变式题 / 随堂练习 / 小结（`classroom.show`，每页 `title / question / notes / solution / answer / photos`，默认不自动贴照片，`photos: []` 可显式不要照片）、调用讲题课件模块（`classroom.lecture`：`LessonEngineLauncher.EnsureRunningAsync` → `LessonEngineClient.GenerateAsync` → `SaveLesson`，题目 / 答案缺省用当前播放页，数理化生自动 `MathText.ToTex`，保存到课件库并在播放器内播放，`play=false` 只生成）、翻页与定时翻页（`classroom.page` + `sleep`）、口头讲解。
- **翻页与定时**：播放器实现 `IAgentPlaybackHost`：`classroom.page` 支持 `next / prev / first / last / goto`；整课课件（含临时讲评 / 演示）按 `#N` 定位并等页号回报，非整课课件（讲题课件）派发方向键；页面脚本回报 `page:#N|总页数`，返回结果含当前页 / 总页数（到头提示）。`sleep` 工具（`seconds` 0.2–60，支持 `"5s"` / `"5秒"`，取消立即中断）注册到课件范围与全局侧栏，可配合 `classroom.page` 做「每 N 秒翻下一页」循环。
- **发送云端免确认**：播放器宿主实现 `IAgentCloudPolicy.SkipCloudModelGate = true`，`CoursewareAgentService.SendAsync` 对其跳过 `cloud.model` 确认卡（老师明确允许直接发云端模型，手写解题截图几乎不含隐私）。

#### 3.5.1 课件目录与素材约定（防乱套）

- **云端缓存 `cloud/uXXXX/章节目录/` 只放成品与装配素材**（同步器按扩展名同步 `.html/.json/.png/.jpg/...`，`yaml/md` 不同步）：`整课-*.html`（单文件成品）、同名 `.json` sidecar（标签 / 老师编辑 / 源快照）、`assets/教具/<名称>.html`（外部教具成品，同章可复用）、`assets/教材/<图集>/*.png`（教材裁图）；换机后仍可重新装配。
- **`lesson.yaml`、教案 `.md` 是源文件**：留在老师本机目录或 `workspace/…`，不要用 `file.write/file.copy` 写进课件库 / `cloud/uXXXX`；其内容快照由系统写入 sidecar（`sources`），播放前可检测变化并按新 yaml 重编。
- **外部教具流转**：草稿在 `DataRoot/agent/aid-drafts/`（`aid.write`）；成品统一由 `aid.import` 落到当前课件所在章节目录的 `assets/教具/`（同页重复导入原地替换、保留原 caption/layout/height）；老师已写好的外部 HTML 可直接作为 `aid.import.htmlPath`，不要手工 `file.copy` 进 `cloud/uXXXX` 或放进 `assets/教材`。

V1 不提供 `bash`、`file.*`（通用读写）、`mcp.*`；`deck.export_share` 暂只保留 UI 按钮，不开放给模型。

---

## 4. 生成流程（模型直写 yaml + 复用现有约束与自检）

### 4.1 输入采集

1. 对话里缺什么问什么（`user.ask`），或从"新建整课"抽屉表单传入：年级/学科/教材版本/章节/课型/课时/课题/老师要求/原稿/教案/页级规划/选项（随堂检测、递进式、生成后自检、联网参考）。
2. 决定依据优先级：**老师原稿 > 教材（索引/PDF）> 模型自有知识**。联网参考仅在开启且配置时作为补充。

### 4.2 教材依据（`textbook.lookup` / `ensure_index`）

- 先用 `TextbookIndex.Find(grade, subject, chapterName)`（现有 `LessonPipeline` 已在其 3 处提示词中接了这个逻辑）。
- 索引不存在/过期（按 `source.sha256` 判断）时，从教材 PDF 提取（详见 §4.3）。
- 提示词沿用现有【教材原文】硬约束：例题的条件、数字、小问与结论必须与教材一致；优先用教材例题；教材没讲的知识点不臆造；定义句照教材原话。

### 4.3 教材 PDF → 索引 / 裁图（缺索引时）

- 来源：`AppSettings.GetTextbookFolder()\<书名>\source.pdf`（本机教材目录，只存本地），或当前工作区 `assets\教材\*.pdf`；先比对 `source.sha256` 与索引 `source.sha256`，一致则复用。
- 文字层（已确认教材 PDF 有文字层）：用 PDF 文本抽取（建议引入 `UglyToad.PdfPig`（Apache-2.0，纯托管）读取每页文本与词框；若不想加依赖，可先用开发期 Python/PyMuPDF 生成索引，但运行时应能自足）。按 `TeachingCurriculum` 目录树 + 正则（`第X章`、`6.1.1`、`例N`、`练习`、`习题`）切成 `chapter.sections[].items`：
  - `item = { kind: p|example|exercise|figure|table|note, no, text, page, figures:[...] }`；
  - **先对齐 schema**：`TextbookIndex.cs` 读 `chapter.sections[].items`，`docs/textbook-index-plan.zh-CN.md` 写 `chapters[].sections[].blocks`，实现时统一成一份并更新文档/代码。
- 图（可截图/裁图）：
  - 用 `Windows.Data.Pdf`（现有 `PdfToHtml` 的渲染路径）把目标页渲染成 PNG（约 150–200 DPI，长边约 1600）；
  - 图区域定位：优先多模态模型看页图返回归一化 `bbox`（与 `textbook-index-plan` §4.2 一致），或按"图题/图注 + 空白/线条启发式"粗定位；裁剪后存入 `<书目录>\img\<页>-<序号>.png` 或工作区 `assets\教材\figures_chN\`（复刻灵犀产物的命名习惯，如 `ch7-p14-1-quadrilateral.png`）；
  - 公式/复杂区域识别不清时保留截图兜底，不硬猜。
- 写入：`index.json` 原子写（tmp → rename）；缺索引只补建一次，带页级缓存；教材原文/索引**只存本地，不上传云端**。

### 4.4 提示词与输出

- 系统提示词：`ContractPack.PromptRules()` + 严格输出要求（只输出完整 `lesson.yaml`，不要围栏/解释）+ 现有格式与字段约束（字段/枚举来自 `contract/schema.json`）。
- 用户提示词：参数（课题/年级/学科/教材/章节/课型/时长/要求）+【教材原文】+【原稿/教案】+【页级规划（如有）】+ 现有课型规则/结构约束（复用 `LessonPipeline` / `WholeLessonWindow` 中已验证的提示词片段，避免另起一套）。
- 模型输出完整 yaml（"模型直接写 yaml"）；若本地模型输出被截断（`finish_reason=length`），允许 1 次续写；若长度超限或稳定性差，按"分环节/分页续写并合并"作为兜底（保留开关）。
- 解析与校验：
  1. 去围栏 → `ContractPack.ValidateYaml`；
  2. `DeckPlan.BuildLessonFromYaml(yaml, title, baseDir)`（`trustPlan:true`）；
  3. `DeckPlan.Check(lesson, trustPlan:true) + CognitiveWarnings + BudgetWarnings`；
  4. 不过则 `ContractPack.RepairPrompt(yaml, errs)` 自动修复，最多 2 轮；
  5. 仍不过：不调用模型生成正文、不静默落盘，返回失败卡 + 具体报错。
- 落盘：生成变更集（整课）→ 自动应用（低风险）→ 走 `DeckPersistService`（等价 `WholeLessonWindow.SaveLesson` 的目录/命名/sidecar/合并逻辑）；同名冲突→`gate`。保存后产物卡提供「播放」「编辑」「打开文件夹」。

### 4.5 生成后自检（可选开关，沿用现有）

- 开启"生成后自检"时沿用现有复查逻辑；`deck.validate` 结果以工具卡展示；可一键 `/打磨` 调 `deck.polish`。

---

## 5. 修订流程（对话改课件）

1. **上下文**：当前课件路径（或指定工作区里的 yaml/HTML），`@第N页` / 选中页作为聚焦上下文；读取 `deck.read` 的页摘要 + 当前 yaml（大课件按页裁剪上下文）。
2. **生成补丁**：优先 `DeckRevisions.PageTurnPrompt(currentYaml, instruction, lastErrors)`（只输出改动/新增/删除页）；补丁解析失败或跨页结构问题退回整份 `TurnPrompt`；`DeckRevisions.MergePagePatch` 合并。
3. **校验/修复**：`ContractPack.ValidateYaml` → 必要时 `RepairPrompt` 最多 2 轮（每轮把报错喂回模型）。失败只展示错误卡，不落盘。
4. **风险判定**：
   - 含删除页/删除整课 → `gate`（确认后才应用）；
   - 目标课件存在老师编辑器修改（sidecar 与上次 yaml 基线不同）→ 走 `LessonMerge` 三方合并；出现冲突 → `gate`，按页让老师选"保留老师 / 采用 yaml"（复用 `MergeConflictWindow` 的冲突结构，可做成对话卡）；
   - 无风险 → **自动应用**（`deck.apply`）：保存前后快照到 checkpoint、重编译 HTML/sidecar、对话里贴变更卡（`+新增 / −删除 / 改：题干/揭示/分钟/页型/交互/几何/条目`，来自 `DeckRevisions.Diff`）。
5. **变更卡**：默认展示"已应用 · 可回退"；提供「回退本轮」「播放该页」「查看 yaml（折叠）」；后续可按页"只保留这页"。
6. **自动打磨**：`deck.polish` 对应现有 `RevPolish_Click`（最多 4 轮，每轮 `pollishIssues` → `AutoPolishPrompt`）；结果作为变更卡。
7. **编辑页联动**：若 `CoursewareEditorWindow` 正打开同一课件：单写入者锁；Agent 落盘前检查磁盘哈希，若编辑器有未保存修改 → 提示/等待；落盘后通知编辑器重载侧栏或数据（共享会话不断）。

### 5.1 统一持久化服务（`DeckPersistService`）

- 抽出 `WholeLessonWindow.SaveLesson`（约 3194–3370 行）中的：目标目录/命名、同名冲突策略、`LessonMerge` 合并、冲突解决回调、`WholeLessonHtml.Build`、sidecar 写入、`DeckSources` 快照。
- 新增参数化的 `ConflictResolver`（UI 走 `MergeConflictWindow`，Agent 走 `gate_pending` 卡）；禁止在 Agent 路径调用 `MessageBox`。
- 每次落盘写 checkpoint（before/after + 来源 + 说明）。

---

## 6. 权限、确认与安全

### 6.1 确认策略

- 默认：**自动审批**（`AgentApproval`，2026-12-20 调整，参考 Trae）：读、校验、渲染、普通改页/加页/改文字/换题/调序/改分钟、重命名、工作区文件读写均自动执行。
- 四档模式（对话区底部左侧选择器，落盘 `DataRoot/agent/ui.json`）：
  - `manual` 手动审批：所有动作用户确认；
  - `auto` 自动审批（默认）：仅以下高风险类别弹确认卡——删除 / 覆盖老师编辑 / 上云共享导出 / 直接改写课件库文件；
  - `full` 完全访问：不经审批，全部自动执行；
  - `custom` 自定义：逐项勾选上述四类及重命名。
- 以下类别默认仍需 `gate` 确认卡（老师选择 `allow / always / trust / deny`）：
  1. **删除页 / 删除整课 / 清空环节**（`delete`）；
  2. **覆盖老师编辑**（`conflict`；重新生成/重装修订/合并冲突/回退到旧版/同课名覆盖）；
  3. **写文件 / 换教具素材**（`rawfile`；直接写课件库文件、写 `assets/教具/`、替换图片等；**工作区** `agent/workspace/` 读写不询问）；
  4. **导出 / 共享 / 上云**（`cloud`；导出文件、共享到备课组/年级/全校、上传云端）；
  5. **向云端发送教材原文/课件片段**（手动切换云端模型时先提示确认，允许发相关片段；默认本地模型则不发）。
- `always` = 本会话内同类操作不再问；`trust` = 落盘记住（仅对支持的工具，例如写教具目录）；`deny` = 拒绝并回传说明给模型。
- 参考 Game Studio `gate.py` 的状态机与事件（`pending/permit_done/tool_rejected`），但结果用结构化 `ok`。

### 6.2 安全红线

- V1 无 bash / 无通用文件写工具；工具操作目录白名单：Nova 课件库、已授权工作区、`GetTextbookFolder()`、`DataRoot/agent/*`。
- 教具 HTML：`aid.lint` 硬拦截外链/超 5MB/`eval`/缺 touch 处理等；播放器侧仍走既有 `sandbox iframe srcdoc`。
- WebView2 桥：消息 schema 校验；对话页面离线资源（无远程 CDN）；主题/资源用本地文件；MathJax 离线。
- 日志：`agent/audit/<date>.jsonl` 记录运行/工具/确认动作（不写密钥与教材原文全文）；便于排障与复盘。
- 教材版权：原文/索引只存本机，不上云；发云端须确认；导出课件不整页复制教材。

---

## 7. 外部教具（从零写 HTML）规格

### 7.1 产出与接入约束

- 一个自包含单文件 HTML（`embed.src` 相对 `lesson.yaml` 或通过编辑器 embed 导入）；零外链（无 CDN/外链字体/外链图片/fetch）、断网可用、≤5MB。
- 容器自适应（由 `layout: bottom/top/right/left` 与 `height` 决定）；跟随主题（`data-theme`/`postMessage`）；支持触屏 Pointer Events + `touch-action:none`；命中区 ≥44px；无 hover 依赖；有重置；兼容投影（`body.proj`）。
- 现有契约与校验：`ContractPack.cs`、`DeckPlan.Check.cs`（`缺包间/包间参数`）、`docs/lingxi-output-contract.zh-CN.md §2.12`。

### 7.2 验收流程（确定性为主 + 识图辅助）

1. `aid.write` 写草稿；
2. `aid.lint`（静态规则项）：
   - 外链：`http://`、`https://`、`//`、`@import`、`<script src>`、`url(` 外链、`fetch/XMLHttpRequest/WebSocket/EventSource`；
   - 危险：`eval(`、`new Function`、`document.write`、访问 `window.top/parent`、`localStorage` 写入之外的越权；
   - 体积 >5MB；
   - 缺少 `<meta name="viewport">` / 未按容器自适应（固定 width 超 100%）；
   - Pointer Events 与 `touch-action:none` 检查（有交互元素时）；
   - 命中区尺寸（按钮/可点元素 <44px 告警）；
   - hover 依赖（`:hover` 承载关键操作告警）；
   - 重置按钮/函数、主题响应 `data-theme` 检查；
   - HTML 语法/控制台错误（WebView2 加载时捕获 `console.error`/未捕获异常）。
3. `aid.render_matrix`：离屏 WebView2 在矩阵下截图 + DOM 量测：
   - 尺寸：`1280×720`（整页）、`960×400`（底部包间宽矮）、`720×700`（右侧包间窄高）、`1920×1080`（投影）；
   - 主题：`light` / `dark`；可加 `proj`；
   - 状态：初始 / 交互后（模拟点击/拖动/滑动，按教具类型或默认探测）/ 重置；
   - 量测：`scrollWidth/scrollHeight` 溢出、元素越出视口、文字被裁、控件重叠。
4. `aid.verify_visual`：把截图交本地多模态模型判断（空白、越界、文字裁切、可读性、控件是否明显可点）；发现问题同 `aid.lint` 一并回给模型修复（最多 3 轮）。
5. 通过后 `aid.import`（gate 确认）→ 拷贝到 `<课件目录>/assets/教具/`，写 `embed: {src, caption, layout, height, step, afterBlock}`（yaml 或 sidecar）→ 重新装配 → `Check` 确认包间通过 → 变更卡 + 可播放预览。

### 7.3 决策规则

- 能用内置 `geo` / `widget`（slider、drag-sort）/ 卡片/表格表达的，**不写 `embed`**；只有重交互（自由拖点、3D/多面体、仿真、复杂拖拽）才走教具。
- 从零写 HTML 时，提示词必须包含：单文件/零外链/尺寸约束/交互约定/主题/重置 + 上面 lint 的规则摘要（减少返工）。
- 模板库作为后续增强（V1.1+）；V1 不依赖模板。

---

## 8. UI 规格

### 8.1 整课课件窗口（`WholeLessonWindow`）

- 默认最大化；`F11` 切换真全屏；记忆上次窗口状态/位置。
- 三栏（可拖宽、可折叠、双击分隔条复位、布局持久化到设置）：
  - 左：课件库列表（现有 `LessonList` / 搜索 / 计数），宽度 240–420，可收起；
  - 中：画布，模式切换（预览 / 精细编辑 / 新建）：
    - 空态：欢迎页 + 「新建整课」入口 + 对话引导；
    - 生成中：计划卡（对话）+ 进度/已用时间；
    - 已生成：页缩略图栅格 + 选中页大图预览（WebView2 渲染 `WholeLessonHtml` 或直接 HTML 片段）；点击页设为 `@第N页`；「▶播放」「✎编辑」按钮（编辑先按 V1 打开 `CoursewareEditorWindow`，共享会话）；
  - 右：对话侧栏（`AgentChatPanel`），宽度 360–560，可收起。
- 「新建整课」长表单：收进抽屉/向导，保留全部现有控件与逻辑（`GradeBox/SubjectBox/ChapterBox/TypeBox/MethodBox/DurationBox/TopicBox/SourceDocButton/BatchImportButton/PlanPickerBox/PlanDocButton/PlanPasteButton/RequirementBox/ChecksCheck/ProgressiveCheck/ReviewCheck/ResearchCheck/AssembleCheck/ModelBox`）；提交 → 发给对话/Agent（`deck.generate`）；原 `ResultPanel` 作为产物卡。
- 现有 `RevPanel` / `RevDiffText` / `StepLog` 退役，由对话流中的工具卡/计划卡/变更卡取代。
- **实现状态（2026-12-19）**：中间区已落为 `CanvasLayer` / `FormLayer` 双层——选中课件自动进画布（左 210px 页缩略图列表 + 右选中页大图预览，缩略图由 `DeckRenderService` 960×540 离屏渲染，按 `path|mtime` 缓存最多 6 份）；点页即更新 `@当前页` 上下文；顶栏提供「新建整课」（切回表单层）、「✎ 编辑」（打开 `CoursewareEditorWindow`）、「▶ 播放」；Agent 改完/回退后画布自动重渲染刷新。模式切换先做「画布 / 新建」两层，精细编辑仍走独立编辑窗口。

### 8.2 对话侧栏（`AgentChatPanel`）通用布局

```
┌──────────────────────────────────────────────┐
│ 上下文：[整课课件：角的比较与运算 ▾] [本地模型 ▾] [⋯] │
├──────────────────────────────────────────────┤
│  [计划卡]  [工具卡]  [变更集卡]  [确认卡]  [产物卡]    │
│  消息流（Markdown + 数学公式 + 可折叠思考/详情）       │
│                                              │
├──────────────────────────────────────────────┤
│ [@当前课件] [@第3页]  [附件]  [/命令]             │
│ 输入框（多行，Enter 发送 / Shift+Enter 换行）  [发送/停止] │
└──────────────────────────────────────────────┘
```

- 变更集卡：`+新增 / −删除 / 改：…` 逐页列表；状态标签（已应用/待确认/已回退）；按钮：回退本轮 / 播放该页 / 查看 yaml（折叠）；pending 时：接受 / 拒绝 / 按页勾选。
- 确认卡：风险图标 + 操作说明 + `允许 / 本会话总是允许 / 以后信任 / 拒绝`。
- 工具卡：图标 + `brief` + 状态（旋转/✓/✗）+ 折叠详情（参数/结果摘要/报错）。
- 计划卡：`todo_write` 式列表（生成：采集参数 → 取教材 → 写 yaml → 校验 → 修复 → 保存）。
- 输入区：
  - 上下文 chip：`@当前课件`、`@第3页`、`@教案`、`@教材6.3.2`、`@教具`；选中页/标签时自动加入；
  - 附件：文档/图片/教材页（走现有导入路径）；
  - slash：`/生成整课`、`/打磨到全绿`、`/校验`、`/改页`、`/加页`、`/删页`、`/写教具`、`/回退`、`/清空上下文`；
  - 模型下拉：本地端点 + 已保存云端端点；切换云端时若将发送课件/教材片段 → 先弹确认。
- 主题：`state.theme` 传入 `Theme.Bg/Panel/PanelAlt/TextPrimary/TextSecondary/TextMuted/TextFaint/Border/AccentStrong/HoverOverlay/...`，Web 侧写入 CSS 变量，随 Nova 主题切换即时更新。

### 8.3 其它入口

- **课件编辑窗口 `CoursewareEditorWindow`**：右侧/可折叠抽屉加入同一 `AgentChatPanel`；会话按 `coursewarePath` 共享；打开时若已有会话直接续上；工具权限同 §6。
- **课件库 / 教学工作台**：右侧栏显示助手；上下文为库（`scope=library`），可问"哪些课件缺随堂检测"（读工具）或打开某课件后切 `scope=courseware`。
- **浏览器全局侧栏（MainWindow）**：工具栏按钮/快捷键打开右侧 `AgentChatPanel`（可停靠、可收起）；`scope=global`：
  - 普通网页：只做通用问答/总结（不加载课件工具；不碰课件数据）；
  - 用户选中关联某课件或从课件窗口带上下文进入：切换 `scope=courseware`，加载课件工具；
  - 建议快捷键 `Ctrl+Shift+A`（可设置）。

---

## 9. 会话、并发与合并

- **单写入者**：每个课件路径一把进程内锁（`SemaphoreSlim`）；`WholeLessonWindow` 生成/应用、`CoursewareEditorWindow` 保存、Agent 落盘互斥；落盘前校验 base 哈希（yaml/sidecar/文件 mtime），被外部改动则重读或弹 gate。
- **合并**：任何 yaml 重装配/修订覆盖已有课件，必须走 `LessonMerge.FindConflicts / MergeWithExisting / PendingNode`；冲突非空转 `gate`；`pending` 写回 sidecar 以便课件库角标（`MergePending`）。
- **会话共享**：按 `coursewarePath` 归一化 key；`scope=global` 独立会话；从课件库点开课件自动切到对应课件会话。
- **回退**：`deck.revert` 用 checkpoint（优先于 `DeckRevisions` 的 yaml 历史），恢复 yaml+sidecar lesson+HTML；若当前与 checkpoint 有差异，先 gate。
- **外部改动检测**：`DeckSources` 已有 yaml/教案快照哈希与播放前更新检测；编辑页打开时检测磁盘 mtime/哈希，变化提示重载。
- **长上下文（2026-12-20 调整，对标主流 Agent）**：不再按条数 / 字数硬裁剪对话；发给模型的请求 = 静态系统提示 + 压缩摘要 + 未压缩的全部可见消息 + 末尾「当前上下文」动态块（当前课件 / 路径 / 选中页 / 教学上下文 / 任务清单，每轮刷新）。动态信息不放进系统提示，系统提示 + 历史保持只追加，模型服务的 KV 前缀缓存才能命中（改任务清单、保存新课件切换当前目标都不会让整段前缀失效）。窗口大小优先取 Nova Studio `/api/health` 的 `max_context`，否则默认 1M。用量（估算与上次 usage 取大）达到窗口 80% 时由 `AgentContextCompressor` 发起摘要压缩：保留最近约 15% 窗口的原文（至少 4 条，切点对齐 user/assistant，不拆散 tools 调用与结果），更早消息连同旧摘要交当前模型整理为 ≤6000 字事实摘要，写回 `session.contextSummary / contextCompactedCount`，发 `context_compressed` 事件；摘要失败退化为确定性摘录。模型返回上下文超限 / 显存不足（`no room on the card` 等）错误时压缩后重试本回合（≤2 次）。`deck.review` 识图：本地端点（loopback）串行（避免 4 槽引擎的槽位缓存被并行识图顶掉），云端按并发数并行。完整消息始终保留在会话记录中供界面回看；手动「压缩」按钮走同一机制。运行中 `CoursewareAgentService` 不切换当前会话，本轮结束把会话绑定到宿主最新目标（批量保存 / 改名后继续接着聊）。一次对话可持续执行长任务。

---

## 10. 模型与本地/云端切换

- 端点来源：**默认直接跟随 Nova 设置 → 本地 AI**（`AppSettings.LlmBaseUrl` / `AppSettings.LlmModel` / `AppSettings.LlmKeyFor()`；不再另配一套默认）；云端用 `AppSettings.LlmEndpoints`（老师已添加的端点，手动切换）。
- Agent 运行参数（建议新增设置）：`AgentEndpointId`/`AgentModel`（默认跟随本地 AI）、`AgentVisionEndpointId`（缺省跟随主端点；本地多模态）、`AgentMaxToolRounds`（默认 8）、`AgentMaxRepairRounds`（默认 2）、`AgentMaxContextTokens`（按模型上下文自适应）。
- `ToolCallAdapter` 三级降级（参考 Nova Studio `assistantService.ts`）：
  1. 引擎支持原生 tools → 下发 `tools`，解析流式 `tool_calls` 分片（按 index 归位）；
  2. 不支持/返回报错 → 文本工具协议：提示模型输出约定格式工具块（例如 ```tool {"name":"deck.patch","args":{...}}```），宿主解析执行并续写；
  3. 仍不行 → 单轮结构化输出（如只输出页级 yaml 补丁），宿主解析后校验，不依赖多轮工具循环。
- 默认本地；切云端需手动；若本轮会把课件/教材片段发给云端 → `gate` 提示确认（允许发相关片段）。密钥仍走 `SecretStore`，不进日志。
- 多模态：本地模型支持识图时，`aid.verify_visual` / 教材页图 `bbox` 定位走本地视觉；设置里可指定专用视觉端点/模型，失败再提示手动切云端或老师目检。

---

## 11. 里程碑（V1 拆分）

| 里程碑 | 内容 | 验收 |
|---|---|---|
| **M0 取证/基线** | 在现有代码上补：`DeckPersistService` 抽取（非交互保存 + 冲突回调）、统一 checkpoint、`LlmClient` 支持 tools/流式解析（或新 `AgentLlmClient`）、WebView2 离屏渲染服务 | 现有 `Nova.DeckRegression` 全绿；无 UI 行为回归 |
| **M1 最小闭环** | Agent Core（loop/gate/tool registry/session）+ WebView2 对话面板 + 整课窗口三栏改造；工具：`context.get`、`deck.read/page`、`deck.patch`、`deck.validate`、`deck.polish`、`deck.apply`、`deck.revert`、`deck.render`；本地模型三级降级 | 整课窗口里用本地模型完成：改页→校验→变更卡→回退；10 条真实意见跑通 ≥8 条无需人工介入 |
| **M2 生成 + 教材 + 多入口** | `deck.generate`（模型直写 yaml + 现有约束/自检/修复）；`textbook.lookup/ensure_index/figure`（文字层提取 + 页图裁切）；课件编辑窗口/课件库/全局侧栏接入与上下文切换；会话按课件共享 | 对话生成一份整课课件一次通过双闸；教材索引缺口时自动提取；四入口共享会话实测 |
| **M3 教具** | `aid.write/lint/render_matrix/verify_visual/import`；从零写 HTML 的提示词约束与修复闭环；WebView2 截图矩阵 + 本地多模态验收 | 3 类教具（拖拽卡片/展开图折叠/几何实验室）通过 lint+矩阵+视觉验收并嵌入播放 |
| **M4 打磨** | 评测集回归、错误提示优化、计划卡/ask_user、性能（首 token、轮次、上下文裁剪）、审计日志与设置页 | 评测集通过率达到设定目标；长时间稳定性/内存/取消/中断恢复验证 |

---

## 12. 验收与评测集

### 12.1 功能验收清单（V1）

1. 整课窗口默认最大化、三栏可拖可折叠、布局记住、F11 全屏；
2. 对话修改页：自动应用 + 变更卡 + 回退（含「播放该页」）；
3. 删除页/整课触发确认；覆盖老师编辑/冲突触发确认并可逐页选择；写教具/素材确认；切云端发教材片段确认；
4. 对话生成整课：模型直写 yaml → 校验/修复 → 落盘 → 产物卡可播放/编辑；同名覆盖有确认；
5. 教材：有索引直接取；无索引从有文字层 PDF 提取并裁图；提示词包含教材原文硬约束；
6. 教具：从零写 HTML → lint → 渲染矩阵截图 → 视觉检查 → 导入并播放，全链路可完成；
7. 双窗口共享会话：整课页与编辑页打开同一课件看到同一对话历史；单写入者与外部变更检测生效；
8. 本地模型默认可用；手工切云端可用；关闭网络后除联网参考/云模型外全部可用；
9. 既有回归（`Nova.DeckRegression` 等）全绿。

### 12.2 指令评测集（建议基准 15–20 条，节选）

| 类型 | 示例指令 | 期望 |
|---|---|---|
| 改字/换题 | 把例题换一道移项的 | 仅改该页；双闸过；变更卡显示改动字段 |
| 改页型/交互 | 第 3 页改成拖拽分类 | 页型/交互更新；正确拍数/校验 |
| 增页 | 在探究后面加一页易错对比 | 新页进正确环节；分钟/总量规则通过 |
| 删页 | 把第 7 页删掉，时间重排 | 触发确认；确认后页删除且分钟和符合要求 |
| 全局 meta | 课题改成角的比较与运算，时长 40 分钟 | 允许整份重写路径（`PageTurnPrompt` 说明） |
| 教材依据 | 用教材 6.3.2 的例 2 替换当前例题 | 从教材索引取原文；题干/数字一致 |
| 生成 | 七年级数学上册第六章6.1.1，45 分钟，新授课 | 模型直写 yaml 一次通过，生成可播放课件 |
| 教具 | 给这一页写一个能拖动的正方体展开图教具 | 从零写 HTML → lint/矩阵/视觉 → 导入 embed |
| 高风险 | 覆盖这份课件重新生成 | 弹出覆盖/合并确认，老师可逐页选 |
| 回退 | 回退到上一轮 | 恢复上一版并且变更卡更新 |
| 追问 | 只说"帮我备一节课" | 用 `user.ask` 追问年级/学科/课题 |

评测指标：本地模型首轮成功/自动修复后成功率、平均轮次、首 token 与总耗时、双闸一次通过率、变更被接受率、工具调用失败率、高风险误漏（应为 0）。

### 12.3 单元/回归测试建议

- `AgentLoop`：tool_calls 成对、流式分片归位、中断/取消、截断续写、空回复处理、上下文裁剪；
- `ToolCallAdapter`：原生/文本/单轮三档降级（mock 三种模型响应）；
- `AgentGate`：五类高风险触发、allow/always/trust/deny、无超时挂起、事件顺序；
- `DeckPersistService`：同名覆盖、`LessonMerge` 冲突、sidecar 写入、checkpoint 前后一致；
- `TextbookIngest`：用教材 PDF 样本切片验证章节/例题/页码；缺索引回退；
- `AidLint`：正反例夹具（外链、>5MB、hover-only、<44px 命中区、缺 reset、eval 等）；
- `AidRenderMatrix`：固定 fixtures 截图矩阵 + 越界断言；
- 现有 `tests/Nova.DeckRegression` 保持全绿。

---

## 13. 开放问题（不阻塞 M1）

1. ~~默认本地模型名/端点~~ **已定**：默认直接跟随 Nova **设置 → 本地 AI**（`AppSettings.LlmBaseUrl` / `LlmModel` / 密钥），不另配；是否原生支持 tool calling 与多模态识图在实现时按该端点能力实测（不支持则走 §10 三级降级）。云端端点列表直接展示老师在 `LlmEndpoints` 里已添加的端点。
2. 会话列表要不要做成"多会话列表（类 QQ 会话列表）"，还是 V1 按课件单会话 + 最近会话历史即可。
3. ~~全局侧栏快捷键/默认停靠位置~~ **已定（实现）**：`Ctrl+Shift+A`（全局键盘钩子，Nova 前台时吞掉）+ 工具栏「AI」按钮；右侧可拖宽 / 收起。
4. 课件库/工作台里的跨课件批量任务（V1 只做问答与读取，批量另立）。
5. sidecar 级结构化编辑（自由画布/分栏/裁剪/组合锁定）放 V2；V1 是否需要少量常用命令（换图/调序）看 M1 反馈。
6. 教材文本抽取选型：`UglyToad.PdfPig`（托管 NuGet）还是开发期 Python 预构建索引（需决定是否可接受新增 NuGet 依赖；`Windows.Data.Pdf` 只负责渲染页图/裁图）。
7. 联网参考（现有 DeepSeek 检索）是否继续保留为开关；V1 默认关。

---

## 14. 变更记录

- 2026-12-19：初版。汇总 2026-12-19 全部确认决策，给出架构、数据结构、工具接口、生成/修订/教材/教具流程、UI 规格、里程碑与验收评测集。
- 2026-12-19（续）：`deck.render`、`aid.*` 已实现；多入口（编辑窗口 / 课件库 / 全局侧栏）与共享会话（会话按磁盘刷新 + history 回放）已接入；`textbook.ensure_index` 已实现（PdfPig）；`deck.render` 支持 `page/pageTitle/width/height/scale/measure/proj`。
- 2026-12-19（续）：`deck.page`、`textbook.figure`、云端模型确认卡已实现；整课窗口 F11 真全屏与助手布局持久化；中间区落地「画布 + 新建表单」双层并接入离屏渲染缩略图（§8.1）。
- 2026-12-19（续）：助手修订的合并冲突改走对话确认卡（`deck.conflict`，allow 用 yaml 覆盖冲突字段 / deny 保留老师修改）；教学工作台右侧接入助手（`scope=workbench`，与课件库共享只读会话）。
- 2026-12-19（续）：`deck.play`（播放器按 `#N` 定位到指定页）与 `user.ask`（对话追问卡 + 可点选项）落地。
- 2026-12-19（续，真实评测）：用七上数学 1.1 实测并优化——教材索引分节/文本提取与正文依据、`Find` 课题补位、生成提示词范围/顺序/版面/类型约束、修复轮保留任务参考、`deck.generate` 版面自检与一次精简修复。
- 2026-12-19（续，define 卡治理）：契约升 v1.1.0——`boxCaption` 纳入页级契约，guide / `PromptRules` 写明 define 只放教材原话定义 / 法则 / 结论；`DeckPlan.Check` 新增 `FixDefineMisuse`（提问/辨析自动改练习页、非定义框题改提示/要点）；`BuildSpecPrompt` / `BuildPagePlanPrompt` / `BuildCyclePrompt` / `DeckGenerate` 任务说明同步 define 规则。
- 2026-12-19（续，对话管理）：对话侧栏新增抽屉式对话管理（借鉴 Trae）——按上下文（课件 / 课件库 / 通用）保存多份会话，支持新建、切换、重命名、删除、清空当前对话、清理空对话、搜索与加载更多；`AgentSessionStore` 增加上下文 active 索引、摘要列表、重命名/删除/清理；`CoursewareAgentService` / `AgentChatPanel` 新增对应消息桥（`new_session / list_sessions / switch_session / rename_session / delete_session / clear_session / clean_empty_sessions`）；`AgentSession` 增加 `lastStatus`。
- 2026-12-19（续，图片输入）：对话区支持图片（点选 / 粘贴 / 拖入）；`AgentAttachmentStore` 落盘 `DataRoot/agent/attachments/<sessionId>/`（原图 + 缩略图），`AgentMessage` 新增可选 `attachments` 引用（会话 JSON 不内嵌 base64，兼容旧会话）；`AgentLlmClient.BuildMessages` 将带图用户消息转成 OpenAI 多模态 content 数组；`cloud.model` 确认卡包含图片提示；清空/删除/压缩时清理附件文件。
- 2026-12-19（续，自主工具链）：生成入口改为主 Agent 自主调用的工具链——`AgentDraftStore`（`DataRoot/agent/drafts/`）+ `deck.contract / deck.draft / deck.review / deck.edit_page / deck.apply_yaml / deck.save_draft`；`deck.review` 统一输出渲染截图、DOM 量测、多模态识图与双闸问题；`deck.edit_page` 页面级修改（草稿/当前课件、自动 checkpoint）；`deck.generate` 保留为一键快捷方式；系统提示引导 1–3 轮「草稿→评审→改页→复验→保存」，Agent 最大工具轮次 12。
- 2026-12-19（续，长期记忆）：`AgentLoop` 最大工具轮次 12→200（clamp 1–500，到上限有提示可续聊）；新增 `AgentMemoryStore`（`DataRoot/agent/memory/memory.json`）与 `memory.read / memory.write` 工具，系统提示引导模型自主沉淀老师偏好与教学经验。
- 2026-12-19（续，记忆容量与压缩）：记忆上限放宽为 1000 条 / 单条 6000 字 / 标签 16 个 / 活跃总量 20 万字；超出预算改为归档到 `memory-archive.jsonl`；新增 `memory.compact`（LLM 合并压缩旧条目，原条目归档）、`uses` 命中计数，检索上限 50 条。
- 2026-12-19（续，课件寻址与产出规划）：`IAgentHost` 新增 `OpenCoursewareAsync(path)`（整课窗口加载并选中 / 编辑器切换文件 / 课件库打开编辑器 / 工作台与浏览器返回只读拒绝），整课窗口点选课件列表自动同步 Agent 目标；新增 `courseware.list`（搜索课件库，默认 `kind=whole`，query/grade/subject/chapter 过滤）、`courseware.open`（path 或 title 切换目标，命中多份返回 candidates 不切换）、`courseware.plan`（按教材章节树列课时，对照已有整课课件输出 existing/missing/missingTopics/lessons）；`context.get` 返回 `teaching` 上下文；系统提示补「先确认改哪份」「先查章节缺口再逐份生成」两条工作规则。
- 2026-12-20（续，重命名修复 / 进度居中 / 文件工具）：`CoursewareStore.RenameAsync` 整课课件保留「整课-」前缀并写回标题；`deck.apply_yaml` 改当前课件 `meta.title` 时原地改名当前课件（不再留下旧文件）；新增 `courseware.rename`（走确认卡，改当前课件后自动 `OpenCoursewareAsync` 到新路径）；`deck.save_draft` 明确仅新建。课件库列表列宽改自适应（`2*` 课件名 / `1.1*` 章节 / 固定时间与大小，默认宽 1320）。整课画布新增居中 `CanvasLoading` 遮罩并显示「正在分析课件页面 N/M」，`DeckRenderService.RenderAsync` 增加 `onProgress`。新增文件工具 `file.list / file.read / file.search / file.write / file.edit`：可读 `courseware / workspace / agent / contract / textbook` 根目录，写入仅限 `workspace` 与 `courseware` 且经 `AgentGate` 确认，工作区为 `DataRoot/agent/workspace/`。
- 2026-12-20（续，离屏窗口隐藏与高清大图）：`OffscreenWebHost` 窗口 `Show()` 后立即 `Hide()`，避免 WebView2 合成层在屏幕左上角露出课件页面；整课画布大图改为 `DeckRenderService.RenderAsync(…, 1600, 900, pageIndex)` 后台渲染高清页并缓存（缩略图仍 960×540），字号按大窗口/全屏比例自适应。
- 2026-12-20（续，审批/并发/过程折叠/草稿直播）：§6.1 确认策略改为四档 `AgentApproval`（manual / auto / full / custom；默认 **auto 自动审批**：仅在 delete / conflict / cloud / rawfile 类别询问，rename 与工作区写入自动放行；分类与自定义项落盘 `DataRoot/agent/ui.json`，对话区底部左侧 Trae 风格选择器可切换，并可选并发数 1–12）。`AgentLoop` 同轮多个只读工具并行（`ParallelReadTools` + 信号量），`VisionReviewAsync` 多批识图并行；写工具保持串行。对话区执行过程折叠进 `<details class="process">`（步数/耗时/失败数），最终回答与产物留在外层。新增直播事件 `AgentEvents.Live`（type=live）与 `IAgentLiveHost`：`deck.draft` 发 `draft_start / draft_delta / draft_done`，`deck.edit_page` / `deck.apply_yaml` 发 `page_editing / page_edited`；整课窗口以 `AgentLiveLayer`（标题 / 进度 / 已成形页签 / 流式文本）与 `CanvasEditBanner` 展示。定义卡往返修复（`DeckYaml.StemOf`、`StripLeadingBoxCaption`、`ApplySlideEdit` 保留框题）；教材索引支持章名/课题匹配与 `topic` 缺省补齐；系统提示补反浪费与最终汇报格式。
- 2026-12-20（续，任务清单 / 决策卡醒目化 / 时间统计）：新增任务清单 `task.set`（`AgentTaskItem` 落会话 `tasks`，状态 todo / doing / done / blocked；`task_update` 事件；对话区 `.card.tasks` 常驻显示，不随过程折叠）。`AgentLoop` 把未完成任务清单注入系统提示，并在模型提前收工（且本轮未 `user.ask`）时最多提醒 2 次继续或标 blocked；批量任务规则要求逐份 `deck.draft → 校验/评审 → deck.edit_page → deck.save_draft → task.set(done)` 闭环，禁止把草稿当完成、禁止改无关当前课件。§6.1 决策卡（`ask` / `gate`）加徽标「⏸ 需要您决定 · 任务已暂停」、脉冲高亮与整行大按钮选项，消息区下方新增等待条（`#waitingBar`，闪烁圆点 + 摘要 + 前往选择/确认），等待态写入过程摘要与回合统计。时间统计：运行中过程摘要实时计时，工具卡显示耗时，回合结束追加 `.turn-stats`（用时 / 步数 / 完成或暂停时间），用户气泡显示发送时间。
- 2026-12-20（续，长上下文与自动摘要压缩）：去掉 `AgentLoop.BuildModelMessages` 的 40 条 / 3.2 万字硬裁剪；`AgentContextBudget` 默认窗口 1M（本地网关仍用 `/api/health` 的 `max_context`），新增 `EstimatePromptTokens` / `ShouldCompress`（80% 阈值）。新增 `AgentContextCompressor`（切点对齐 user/assistant 且至少保留 4 条原文；分片摘要 + 合并；失败退化确定性摘录；`AgentSession.ContextSummary / ContextCompactedCount` 持久化；`context_compressed` 事件）。`AgentLoop` 每轮请求前达到 80% 自动压缩续跑，模型报上下文超限错误时压缩后重试（≤2 次）；手动「压缩」按钮改用同一摘要机制；对话区收到 `context_compressed` 显示提示并刷新用量条（默认 1M，80% 变红）。
- 2026-12-20（续，KV 前缀缓存命中修复）：系统提示改为纯静态（不再含课件 / 选中页 / 教学上下文 / 任务清单），动态上下文由 `AgentLoop.BuildDynamicContextBlock` 追加在消息末尾，任务更新 / 保存课件切换目标不再使整段前缀缓存失效；`deck.review` 本地端点识图改串行（避免占满 Basalt 4 槽缓存），云端仍并行；`IsOverflowError` 增识别 `no room on the card` / OOM；`CoursewareAgentService` 用 `_running` 正确维护 `IsRunning`，运行中不切会话，本轮结束把会话绑定到宿主最新目标。
- 2026-12-20（续，会话记录消失修复）：`CoursewareAgentService.SyncContext` 不再把空会话（`Messages.Count == 0`）重新绑定到新课件路径（只在 `CoursewarePath` 为空时收编绑定），修复切换浏览课件时空会话覆盖各课件 key 索引、导致旧对话「消失」的问题；对话历史恢复上限 40→200 条可见消息；数据层恢复被覆盖的 1.1 / 第 8 章 key 索引。
- 2026-12-20（续，识图提速与缓存修复）：`AgentLoop` 末尾动态上下文改为 `user` 角色（`system` 会被引擎提到最前，导致主对话只命中 14k 系统提示、每步 50s）；`deck.review` 识图每批 4→8 页、新增单页识图内容寻址缓存 `DataRoot/agent/vision-cache/`（未改动页复用结论、负缓存空结果）、本地串行云端按并发。动态上下文块标题改为「系统注入 · 当前上下文…」避免被当成老师新指令。
- 2026-12-20（续，本地上下文预算钳制）：`AgentContextBudget` 解析 `/api/health` 的 `service` 与 `max_context`；本地 `basalt` 引擎即使配置 921600 也钳制为 `BasaltSafeMaxTokens=120000`（实测显卡 KV 约 13 万到顶：超过后前缀缓存只剩 ~14k 可复用、每轮重算 50–90s，冷启动 131k 报 `no room on the card`），即 96k 触发压缩、压缩后保留 ~18k 尾巴；其他引擎仍按配置窗口（缺省 1M）。健康探测失败不缓存默认值；摘要分片 60k→40k 字符。
- 2026-12-20（续，Qwen4/SGLang 512K + 对话框渲染与模型面板）：① 对话框 Markdown 渲染：表格、标题、列表、引用、链接、行内代码、带语言/复制按钮的代码块、粗体/斜体/删除线、分隔线（`Web/Agent/app.js` `renderText`/`mdInline` + `style.css`）；② 上下文探测扩展：`/api/health` → `/api/models`（`max_model_len`/`owned_by`）→ `{baseUrl}/models`，实测 Qwen4 `max_model_len=524288`；`AgentUiPrefs.ContextLimits` 支持按 `baseUrl|model` 手动覆盖上下文长度（0=自动），优先级高于自动探测；`set_model_context` / `refresh_model_context` 消息；③ 对话框模型按钮改为「模型与上下文设置」面板：当前模型显示名（来自 `/v1/models` 别名）、模型 id、端点、本地/云端标签、上下文上限与来源、未探测告警，可直接选模型、设置上下文长度（自动/32K/64K/128K/256K/512K/1M/自定义）并重新探测；`CoursewareAgentService.RefreshModelCatalogAsync` 刷新本地模型目录。回归新增 2 项通过。
- 2026-12-20（续，历史对话全局自动分组）：对话抽屉不再只列当前课件上下文的会话。`AgentSessionStore.ListAll` 扫描全部非空会话按更新倒序返回；`CoursewareAgentService.ListAllSessions` 过滤临时回归会话；`AgentChatPanel.SendSessions` 输出 `groupKey/groupLabel/coursewareName`（同一章节目录归一组，非课件按 scope 分为「通用助手」「课件库与工作台」）；前端 `renderSessions` 按组渲染（当前组置顶标「当前」、其余组可折叠、条目显示所属课件、搜索跨标题/课件/组名）。`CoursewareAgentService.SwitchSessionAsync` 支持跨课件点击历史：先 `Activate` 目标会话再 `OpenCoursewareAsync(课件路径)`（失败回退原会话）；非 `courseware` scope 宿主（课件库 / 工作台 / 通用助手）点击其它课件会话时提示到整课课件或课件编辑窗口打开，不改变当前会话。
- 2026-12-20（续，整课画布预览按页缓存）：`DeckRenderService` 新增 `DeckCanvasSlot`、`PlanCanvasThumbs`、`RenderCanvasThumbsAsync`：按「模板版本 + 视口尺寸 + 课件共享字段 + 页码/总页数 + 单页 slide JSON」哈希把每页缩略图/高清图缓存到 `DataRoot/agent/render-cache/pages/`，只渲染未命中的页（全命中无需启动离屏 WebView2），14 天过期清理。整课窗口 `ShowCanvasAsync` 用缓存槽 + 同一课件的旧缩略图占位立即上屏，后台只补渲染变化页后原地替换（顶部轻提示进度，不再整屏 loading）；首次无缓存才显示遮罩；1600×900 大图预览同样按页缓存复用。
- 2026-12-20（续，画布预览投影视角）：`RenderCanvasThumbsAsync` 在页面就绪后加 `body.render-preview`，样式隐藏 `aside.board`（板书区）与两侧 `.edge` 工具条，`.stage` 占满宽度；仅用于画布缩略图/大图预览，`deck.render` / `deck.review` 保持原样；`TemplateVersion` 161→162 使旧预览缓存失效。
- 2026-12-20（续，正文工具调用兜底）：`AgentLoop.ParseTextToolCalls` 支持 Qwen XML 工具调用格式（`<tool_call><function=name><parameter=key>value</parameter></function></tool_call>`，参数转布尔/数字/JSON）；原生工具模式下若响应没有 `tool_calls` 但正文疑似含工具调用，也解析兜底并剥离正文，避免被当最终回答终止任务；新增流式 `ToolCallTextFilter` 过滤直播到对话框的 XML 工具调用文本（保留调用前普通文字）；修复会话 `s_357a` 末尾未执行的 XML 消息。
- 2026-12-20（续，元素字号 / 字体开放）：`DeckPlan` 解析、`FillCycle` 落地、`DeckYaml.Write` 写出页级 `<元素>Scale`（0.6–2）与 `<元素>Font`：items / compare / cardGrid / footer / steps / table / distribute / errorPair 共 16 个字段；`reveals[]` 支持 `{on, text, scale, font, color}`（颜色语义 hot/ok/accent/kw/box/ink）。`ContractPack` schema/说明与硬规则同步（card.tone 枚举 blue/green/red/amber），`AgentLoop` 系统提示增加排版微调指引；`deck.edit_page` 未写字号字体时保留原页设置，揭示按原文字沿用样式。
- 2026-12-20（续，对话框视觉与交互）：任务清单卡片与执行过程面板升级为科技风（渐变顶线、进度条、状态徽章、运行流光）；`AgentChatPanel` 关闭 WebView2 自带缩放（`IsZoomControlEnabled=false`），`Web/Agent/app.js` 接管 Ctrl+滚轮 / Ctrl +−0 只缩放文字（CSS 变量 `--ts`，0.8–1.8，localStorage 记忆），按钮/工具栏不变；顶栏右上角新增任务进度快捷按钮（悬停/点击弹层显示完成情况），统一 `setupHoverPopover` 悬停弹层（280ms 延迟 + 悬停桥 + 固定模式），修复上下文按钮悬停闪退。
- 2026-12-20（续，跨课件连续对话与状态恢复）：任务进度快捷按钮移到输入框右上角（独立输入行右列，弹层向上展开）。`CoursewareAgentService.EnsureSession/SyncContext` 保持课件窗口当前会话不因点选其它课件而新建/切换空对话，`SendAsync` 仅在新会话未绑定或原课件文件消失（改名）时重绑；工具仍用宿主当前课件路径，支持一段对话跨课件连续任务。`AgentSessionStore` 新增 `last:courseware` 粘性索引（激活/新建/切换时写入，删除会话同步清理），重开窗口/重启 Nova 恢复上次对话。`AgentUiPrefs` 增加 `WholeLessonPath/WholeLessonPage`，整课窗口在选课件/切页/关闭时自动保存，重开恢复选中课件与页面。
- 2026-12-20（续，无边框窗口按钮与最小化通知）：新增 `Controls/WindowButtons.xaml(.cs)`（自绘最小化/最大化还原；样式 + `Loaded` 双重声明 `WindowChrome.IsHitTestVisibleInChrome=True` 解决标题栏按钮点击无效的 WPF 坑；`ResizeMode=NoResize` 隐藏最大化；`StateChanged` 同步图标；`WindowMinimizeMemory` 记录最小化前状态）并接入全部教学平台无边框窗口（含整课/课件库/工作台让位 AI 助手按钮、课堂榜单/自动阅卷/课堂工具/成绩与学情/白板/共享考试/手机连接等特殊标题栏）。新增 `Controls/AgentToastWindow.xaml(.cs)`：置顶右下角通知条，`ShowActivated=False`、20 秒自动淡出（悬停暂停）、关闭按钮、完成/需决策/出错配色；`AgentChatPanel` 在 `run_end`（非 stopped）/ `ask` / `gate_pending` 且调用者窗口最小化或 `!IsActive` 时弹出（同轮决策通知不被完成通知覆盖，窗口回前台/关闭自动收起）；点击通知按 `WindowMinimizeMemory` 还原并激活调用者窗口（含短暂置顶），同时发 `focus` 消息让 `app.js` 滚动并高亮对应决策/确认卡片或回到底部。
- 2026-12-20（续，课堂播放器最小化）：`LessonPlayerWindow` 打开任务栏按钮（讲评叠层除外）、标题显示「课堂播放 · 课件名」、`WM_SETICON` 设置任务栏图标；播放页底部控制栏与收起后的浮动条增加「最小化」按钮（`minimize` 消息 → `WindowState=Minimized`）；最小化期间课件继续播放，跳过 `ReassertTopmost` 与贴图置顶；从任务栏还原时重新 `FitToMonitor()` 并 `Activate()` 压回最上层、保持原页。
- 2026-12-20（续，残缺工具调用与空回复兜底）：`AgentLoop` 识别残缺 XML 工具调用尾巴（`LooksLikeMalformedToolText`：缺 `<tool_call>`/`<function>` 开头、只剩 `</parameter></function></tool_call>`）不再当最终回答写入历史，改发 `discard_delta` 事件移除前端流式气泡并瞬态提醒模型重试（≤2 次）；空回复（`IsEmptyReplyError`：`没有返回内容`）自动重试（≤2 次），仍为空时提示点「继续」；`AgentLlmClient.BuildMessages` 过滤历史中的残缺助手消息；`app.js` 支持 `discard_delta` 移除当前助手气泡。
- 2026-12-20（续，授权工作目录）：新增「工作目录」授权机制（对标主流智能体）：`AgentUiPrefs.AuthorizedDirs`（`AgentAuthorizedDir { Path, Label, Writable }`，落盘 `DataRoot/agent/ui.json`），老师可在审批菜单添加 / 移除资料目录、勾选是否可写（默认只读）。`DeckTools.Files` 将授权目录全部纳入 `FileReadRoots`，仅 `Writable` 的纳入 `FileWriteRoots`；路径支持 `dir/<名称>/…`（别名 `dirs/auth/授权/授权目录`）与绝对路径，越界一律拒绝；写入 / 编辑授权目录仍经 `AgentGate` 确认卡；`ReadTextFile` 支持 `.docx`（`DocxReader` 抽正文）。`AgentLoop` 每轮动态上下文块注入授权目录列表（名称 / 路径 / 权限 / 是否存在），系统提示与工具描述同步。`AgentChatPanel` 状态推送 `dirs`，处理 `add_authorized_dir`（`OpenFolderDialog`）/ `remove_authorized_dir` / `set_authorized_dir_writable`；前端 `Web/Agent` 审批菜单新增「工作目录」区块。回归新增 14 项全部通过。
- 2026-12-20（续，文件整理工具）：`DeckTools.Files` 新增 `file.copy`（按字节复制文件 / 递归复制目录，二进制安全；目标为工作区自动放行，课件库 / 可写授权目录弹确认卡；默认不覆盖，目录复制不合并）、`file.move`（源和目标均须可写；涉及课件库 / 授权目录弹确认卡；不能移动根目录或当前打开的课件）、`file.delete`（归入「删除」类，每次弹确认卡；非空目录须 `recursive=true`；不能删根目录或当前打开的课件）、`file.mkdir`（新建目录，非工作区弹确认卡）、`file.hash`（SHA-256，文件直接哈希，目录按相对路径排序后整体 digest；`compareWith` 对比两个文件 / 目录是否一致，只读不弹卡）。`AgentApproval.Category` 将 `file.delete` 归为 `delete`；`AgentLoop` 系统提示文件工具条目同步说明。回归新增工具注册 / 自动放行 / 确认卡 / 覆盖与根目录保护 / 哈希对比等断言，全部通过。
- 2026-12-20（续，外部教具写作与测试增强）：① 新增 `aid.guide`（`Agent/Aid/AidGuide.cs`，`part=all|spec|template`）：外部教具写作规范 + 通过 lint/矩阵检查的骨架模板（data-theme/nova-theme 主题契约、Pointer Events、投影字号 ≥24–28px、右下角全屏按钮、按钮位置固定、重置逻辑、canvas DPR 自适应）。② `aid.write` 返回 `lint{errors,warnings,issues}` 自动摘要。③ `aid.lint` 新增 `no_fullscreen` / `theme_contract` / `small_font` 告警。④ `aid.render_matrix` 支持 `actions`（click / set / drag / key / eval / wait，≤20 条）自定义真实交互；探针采集 DOM/画布状态指纹与计算背景/文字色，metrics 新增 `interactionIssues` / `resetIssues` / `themeIssues` / `actionErrors`；矩阵清单落盘 `matrix.json`。⑤ `aid.verify_visual` 可只传 `htmlPath` 自动挑选矩阵代表截图（≤8 张）。⑥ `aid.import` 同一页已有教具时原地替换旧文件并保留原 caption / layout / height，不再产生 `-2` / `-3` 副本（旧文件被多页共用时仍新建）。`AgentLoop` 系统提示与 `ContractPack.PromptRules` 同步。回归新增 8 项全部通过；离屏 WebView2 实测模板矩阵 0 问题、自定义 actions 生效、坏教具命中行为/主题检查。
- 2026-12-20（续，决策卡折叠 / 目录约定 / 联网搜索 / 拍照到输入框）：① 确认卡 / 追问卡选择后折叠成单行摘要（`✓ 需要确认：xxx · 已选择：允许本次`），不再整卡常驻占屏，随后模型继续任务（`app.js resolveCard` + `.collapsed` 样式；输入框文字回复也记为「已回复：…」）。② 明确并写入系统提示的课件目录约定（§3.5.1）：云缓存章节目录只放成品 HTML + sidecar + `assets/教具` + `assets/教材`；yaml/md 留本机源目录或 workspace（快照进 sidecar）；教具只走 `aid.write → aid.import`，老师已有 HTML 直接作为 `aid.import.htmlPath`，不再手工 `file.copy` 进 `cloud/uXXXX`。③ 新增 `web.search` 工具（`DeckTools.Web.cs`，复用 `WebResearch` / DeepSeek Search API），输入框下方新增「联网搜索」开关（默认关闭，`AgentUiPrefs.WebSearch`，状态注入当前上下文）；关闭时调用报错提示，开启后用 DeepSeek 搜索、本地/云端模型处理结果。④ 输入框图片按钮旁新增「拍照」按钮：右下角弹出二维码卡片（`photo_qr` 消息），本地 `SmallExamServer` 新增 `/agentphoto` 页面与 `/agentphoto/upload` + `AgentPhotoToken` / `AgentPhotoReceived`，同网直连；登录校园账号时复用 `LessonRelay` 外网中继；手机照片落盘 `agent-photos/` → 压缩为 JPEG → 自动加入待发送图片（可连续拍多张、最多 4 张），继续走原有图片输入与多模态链路。回归新增 `web.search` 注册 / 默认关闭报错 / 上下文状态 / `DeliverAgentPhoto` 事件断言，全部通过。
- 2026-12-20（续，联网搜索按钮位置 / 手机拍照裁剪与打字）：① 「联网搜索」开关移到输入框底部「自动审批」右侧同一行，去掉文字标签只保留地球图标 + 开/关胶囊，避免换行撑高输入框。② `/agentphoto` 手机页补齐板书拍照同款裁剪/旋转（拖动四角、旋转 90°、整张 / 区域导出 JPEG 后上传）；新增「手机打字 → 电脑输入框」卡片与 `POST /agentphoto/text?t=<口令>`（`AgentPhotoToken` 校验 → `AgentPhotoTextReceived` → `AgentChatPanel` 发 `insert_text` → 前端插入助手输入框光标/选区并聚焦，运行中先填入并提示本轮结束后再发）。错误口令 401；端到端 HTTP 实测通过。
- 2026-12-20（续，拍照会话保持连接）：收起二维码只隐藏卡片（`hide_camera`），不再断开连接；后端保留 `_photoUrl/_photoHint/_photoQrVisible`，再次点「拍照」重新显示同一二维码（外网中继就绪会更新地址）；关闭期间照片仍加入输入框并提示、手机打字仍填入输入框；按钮高亮表示会话存活；仅面板销毁/窗口关闭才 `StopCamera()` 断开。
- 2026-12-20（续，AI 融入课堂 / 课堂讲评，§3.6.1）：课堂播放器底部控制栏与收起浮动条在「最小化」左侧新增「AI」按钮，点击展开 / 收起播放器右侧内嵌 AI 助手侧栏；播放器实现 `IAgentHost` / `IAgentReviewHost` / `IAgentPageContextHost` / `IAgentCloudPolicy`：监视 `location.hash` 回报当前页号，`ClassroomReviewDeck.ReadPage` 提取题面 / 答案并注入每轮上下文（含本轮照片附件 id）；新工具 `classroom.review` 把批改结果（`verdict / summary / steps / solution / answer / variant / photos / cases`）编成标准 `WholeLesson`（学生照片内嵌 `WholeFigure.Data`，解法走 `Reveal` 按步揭示），编译到本机 `DataRoot/classroom-review/`（不入课件库，保留最近 8 份）并在播放器内立即导航播放，支持批注 / 手写 / 翻页等正常播放功能；保留进入讲评时的原页题 / 答快照，底部出现「返回原课件」回到原课件原页；系统提示新增「课堂讲评模式」，播放器跳过 `cloud.model` 确认卡（老师明确允许直发云端）。回归新增 8 项全部通过。
- 2026-12-20（续，课堂助手去写死 + 定时 / 翻页 / 讲题模块）：课堂系统提示改为灵活的「课堂播放器模式」（拍照批改 / 出变式题 / 讲题课件 / 翻页定时 / 口头讲解，按老师意图选择）。`ClassroomReviewDeck.Build` 支持 `pages` 数组与每页 `title / notes`、`autoAttachments` 开关与显式 `photos: []`；新增 `classroom.show`（临时演示课件：变式题 / 随堂练习 / 小结，不保存课件库）、`classroom.lecture`（调用 Nova 讲题课件模块：`LessonEngineLauncher` + `LessonEngineClient.GenerateAsync` + `SaveLesson`，缺省用当前页题目 / 答案，数理化生自动 `MathText.ToTex`，保存到课件库并默认在播放器播放）、`classroom.page`（`IAgentPlaybackHost`：`next / prev / first / last / goto`，整课按 `#N` 定位刷新、非整课派发方向键，返回当前页 / 总页数）；页面脚本回报总页数 `page:#N|M`。新增 `sleep` 工具（`seconds` 0.2–60，支持 `"5s"` / `"5秒"`，取消立即中断；注册到课件范围与全局侧栏），可配合 `classroom.page` 循环实现「每 N 秒翻下一页」。回归新增 12 项全部通过。
- 2026-12-21（续，对话区按钮 / DSML / 参数剥壳 / 折叠修复）：AI 对话框发送与停止合并为单按钮（`↑` / `■`），窄宽度逐级压缩其他控件保证发送按钮可见；询问 / 确认卡折叠补 `.card.ask.collapsed > .actions, .card.gate.collapsed > .actions { display: none; }`。`AgentLoop` 支持 DeepSeek DSML 文本工具调用（`<｜｜DSML｜｜ calls>` / `invoke` / `parameter`）解析、流式过滤与残缺片段识别。`AgentToolCall.NormalizeArguments` 统一剥掉模型多包的 `{"arguments": …}` 外壳（原生 JSON / SSE / 文本协议入口）。回归新增 DSML 与参数剥壳断言。
- 2026-12-21（续，封面修改修复，§3.4 课件读写）：整课级封面字段（`brand / edition / lesson_no / lesson_name / period / org / cover_variant / cover_watermark / cover_scales`）在 `WholeLesson ↔ lesson.yaml ↔ pageYaml` 往返中不再丢失：`DeckYaml.Write` 回写全部封面字段，`DeckPlan.BuildLessonFromYaml` 兼容 snake_case / camelCase；`deck.page` 的 pageYaml 带封面字段；`deck.edit_page` 的 `ApplySlideEdit` 从 slideYaml meta 顶层键合并封面字段（未写字段保留，`cover_scales` 内同名子键不误判）。新增工具 `deck.cover`（`variant` A 左对齐 / B 居中对称 / 空=自动、`watermark`、`scales` 0.5–2.5 合并、`brand / edition / lessonNo / lessonName / period / org`；自动校验、checkpoint、直播事件并保存；`draftId` 可改草稿）。`ContractPack`（meta 说明 / guide / PromptRules / RepairPrompt）与系统提示明确「封面是整课级 meta 字段，优先 `deck.cover`，不要翻 HTML 模板」。回归新增 15 项全部通过。
- 2026-12-21（续，DeepSeek 原生工具调用）：`AgentLlmClient.EncodeToolName / DecodeToolName`：原生 tools 的 `function.name` 只允许 `[A-Za-z0-9_-]`（实测 DeepSeek `deepseek-flash` 对带 `.` 的工具名返回 400，导致此前一直降级文本协议、才出现 DSML / 参数多包一层）；`ToolRegistry.Definitions`、历史 `tool_calls` 下发时把 `.` 编成 `__`，SSE / 非流式响应解析后还原。回归新增编码往返与 definitions 字符集校验 2 项全部通过。
- 2026-12-21（续，改表格字号报错 / 参数剥壳兜底）：① 工具参数剥壳覆盖全部解析路径：`TryAddXmlCall` / `TryAddDsmlInvoke` 生成参数后走 `AgentToolCall.NormalizeArguments`，`AgentLoop` 执行工具前对全部 `calls` 再做一次规整（XML / DSML 单个 `arguments` 参数包裹不再导致「缺少 slideYaml」）。② `DeckTools.Validate` 改为 `ContractPack.ValidateStructure` + `DeckPlan.Check` 分开返回（不再重复计 Check）；新增 `FilterPreexistingErrors` / `CheckCategory`，`deck.edit_page / deck.cover / deck.apply_yaml` 保存前对比修改前后校验结果，只拦本次新引入的问题——原课件原有的 `Check` 质量提示（如旧 define 页「定义卡被误用为提问」）不再挡住改字号等无辜修改；失败摘要带出前两条错误详情。回归新增 5 项全部通过。
- 2026-12-21（续，教材索引新旧版防串册）：`TextbookIndex.Find(grade, subject, chapter, topic, textbook = "")` 新增教材版本参数：按索引根 `textbook` 字段加权（一致 +10、新旧年份不同 -6），`MatchScore` 节名匹配与节号匹配叠加计分；`textbook.lookup` 增加 `textbook` 入参；`deck.draft / deck.generate / LessonPipeline / WholeLessonWindow` 调用处传入当前教材版本，避免九上 26–29 章与旧九下 26–29 章串册。回归新增 2 项全部通过。
- 2026-12-21（续，Qwen4 XML 工具调用格式兜底）：`AgentLoop` 对 Qwen3-Coder / Qwen3.5 / Qwen4 专属 XML 格式（`<tool_call><function=name><parameter=key>值</parameter></function></tool_call>`）补全套兜底：裸 `<function=…>…</function>`（省略外层 `<tool_call>`）识别与解析、缺 `</tool_call>` 闭合仍解析、清理孤立 `<tool_call>` / `</tool_call>` 标签、`<parameter name="k" string="true|false">` 属性与类型处理、裸 `<function` 流式过滤标记、截断 `<function=…>` 识别为残缺并重试、Hermes JSON `parameters` 字段兼容、清理 `<|im_end|>` 等结束符。回归新增 6 项全部通过。
- 2026-12-21（续，等待决策卡滚动 / 删除快捷标签 / 一体机助手宽度）：① 删除输入框上方 `.hints` 快捷 chip（`改第 3 页 / 打磨到全绿 / 校验 / 回退上一版`），示例语句改为输入框 placeholder；`app.js` `scrollBottom()` 在存在等待决策卡（`waitingTargetEl`）时优先把卡片完整滚入消息区，`refreshWaitingBar()` 走 `revealWaitingCard()`（rAF 复查）。② 新增 `Controls/AgentPanelLayout.cs`（`Narrow=360 / Normal=460 / Wide=640`、半屏 50%、`ResolveWidth`、`ClampWidth` 300..窗口宽-420）；对话顶栏新增 `⇔` 宽度按钮与 `.width-menu`（窄 / 标准 / 宽 / 半屏 / 收起，触屏 ≥42px 行高，localStorage 记忆预设）；`AgentChatPanel.WidthRequested` + `agent_width` 消息；`AgentUiPrefs.PanelWidths` 按窗口 key 持久化宽度（whole / editor / library / workbench / player / browser）；整课 / 编辑器 / 课件库 / 工作台 / 主窗口 / 播放器均实现 `AgentWidth_Requested`；全部窗口 GridSplitter 加宽至 12px（透明热区 + 4px 模板细条）。回归补 3 项（预设换算 / 边界钳制 / 宽度落盘恢复）全部通过。
- 2026-12-22（续，外部教具流程审计修复）：① `aid.import`：`FilterPreexistingErrors(validation, baseline)` 只拦本次新增校验错误；写入前保存旧文件内容，校验/Apply 失败调用 `RollbackAidFile` 恢复/删除；结果回报 `preexistingIssuesIgnored`。② `CoursewareLibraryWindow`：新增 `_selectedPath` / `_suppressSelectionSync`，`ApplyFilter` 按路径恢复选中（刷新/筛选不丢上下文），`CoursewarePath` 在列表项不可见时回退到记忆路径，`GetCurrentYamlAsync` / `PlayAsync` 改用 `CoursewarePath`，`OpenCoursewareAsync` 记录目标并刷新面板。③ `DeckTools.Courseware`：`courseware.open` / `rename` 不再把 library 当只读，改名后自动 `OpenCoursewareAsync` 重定位。④ `AidRenderService`：自定义 actions 逐条由 C# 执行（wait 用 `Task.Delay` 真正等待，JS wait 不再忙等）；drag 坐标支持 0（`numOr`）；探针 `canvasCells` 8×8×4bit 分格颜色 + `cellsDiff` 容差比较，交互/重置同时看 DOM 与画布，`runActions` 返回 `{logs,changed}` 记录执行过程是否发生变化并写入 `ComboChanged`；不再因抗锯齿/亚像素抖动误报 resetIssues。回归新增 `aid.import 忽略原课件已有校验错误并成功挂载`。
- 2026-12-22（续，思考中动效 / 教具输出截断修复）：① `Web/Agent/app.js` + `style.css`：reasoning 块在流式思考时进入 `.thinking` 状态（「正在思考」流光渐变 + 旋转环 + 跳动点 + 扫描线 + 实时字数），工具开始 / 正文开始 / 本轮结束调用 `finishThinking` 收为「思考过程 · 已思考 N 字」。② 输出上限改为默认不发送：`AppSettings.LlmMaxOutputTokens` 默认 0 + `LlmMaxOutputTokensConfigured`（旧配置一次性迁移为 0，允许 512–4,000,000）；`AgentLlmClient` / `LlmClient.ChatAsync` 未明确设置时不发 `max_tokens`，用户明确填写才发送，400/422 时折半并记入 `TokenCeiling`；`WholeLessonWindow` / `LessonPipeline` / `DeckTools` 统一改用该设置并移除 16000 与 `Math.Max` 硬下限；`finish_reason=length` 空正文处理（DeepSeek 关闭 `thinking` / 追加精简思考提醒重试）与 `IsLengthLimitError` 供 `AgentLoop` 使用；`SettingsWindow` 字段改为可选（留空 = 跟随厂商默认）；回归新增 length 识别与默认不发送上限断言。
- 2026-12-22（续，思考耗时 / 外部教具版面修复）：① `Web/Agent/app.js`：thinking 状态记录 `thinkingStartedAt` 并每 500ms 刷新摘要右侧「已用时 N 秒 · N 字」，`finishThinking` 停表并收为「已思考 N 秒 · N 字」；`discardAssistant / addGate / addAsk / loadHistory / sendText` 均清理计时器。② 外部教具被压成细栏（页 17 教具几乎不可见、`div.embedbox` 持续报裁切）：`.embedbox` 增加 `flex:0 0 auto`（不再被 `#body` 纵向 flex 压缩后由 `overflow:hidden` 裁掉）；`embedFitFrames()` 改为在终态版面（临时 `measure-all` + `body flex:0 0 auto` + 去 paddingTop）量测，并预留教具下方同列揭示卡等块的高度；太满时退让到实际放得下的高度（下限 140px，CSS 同步 min-height:140px），避免整页超出；`fitStage` 在各次缩放迭代中先重算教具高度再判溢出。回归新增包间样式 / 终态预留断言。③ `AgentLoop` / `AgentLlmClient`：`finish_reason=length` 即使已有开头正文也识别为截断（原生流式丢弃半截气泡、不写历史、提醒精简思考重试 ≤2 次）；默认未设 `max_tokens` 且厂商默认预算不足时自动把本次重试预算提高到 16k / 32k（`CompleteAsync(maxTokensOverride:)`）；重试仍截断才标注并保留部分。④ `AidGuide.Template`：`applyTheme` 后重绘 canvas，修复矩阵暗色 initial/reset 不一致。⑤ 新增 `tests/Nova.Acceptance`：沙箱无头验收 Agent（core + 本地模型 e2e + LLM 生成 explore + LLM 评审 + HTML/MD/JSON 报告），`scripts/run-acceptance.ps1` 为一键入口。
- 2026-12-22（续，全新安装三项体验修复）：① 模型入口：`Web/Agent/app.js` 模型菜单顶部加「添加 / 管理云端模型…」（`open_model_manager`），`AgentChatPanel` 打开改名后的 `MarkingModelWindow`（模型服务管理）并在关闭 / `LlmProfileCloud.Applied` 后重载模型；`SettingsWindow` 本地 AI 页加「管理云端模型」按钮。② 无课件 / 无教学任务聊天卡住：`CoursewareAgentService.EnsureSession` 在 courseware 无路径 / 无粘性会话时创建未绑定课件会话；`SendAsync` 不再 `CurrentSession is null` 静默返回；`EnsureSession` 用 `AgentSessionStore.RefreshIfNewer` 取磁盘较新会话。③ 解除机械约束：`DeckTools.RegisterGlobal` 改为注册完整工具；新增 `Agent/AgentDeckBridge.cs` 让浏览器全局侧栏 / 课件库 / 教学工作台的 `IAgentHost` 生成、应用、打开、回退、播放、读取 yaml 自动路由到整课课件窗口（`WholeLessonWindow` 增加 `skipRestoreUi` 构造参数与 `AdoptAgentSession`）；`AgentChatPanel` 增加 `BindCurrentSessionToCourseware / AdoptExternalSession / CurrentSessionId`，`CoursewareAgentService` 增加 `BindCurrentSessionToCourseware / AdoptSession / ReloadModelFromSettings`，全局侧栏产出 / 打开课件后与整课窗口共享同一会话；`AgentLoop` 系统提示改写为主动完成、合理默认、不推给老师切窗口 / 手动导入 yaml/md。回归新增 3 项全部通过。
- 2026-12-21（续，对话区 / 产物 / 模型记忆 / 跨网手机打字）：① 输入框快捷键提示移入输入框内部（`.composer-tip`），底栏不再给它留宽度，并约束模型按钮不超出父容器、避免文字压到发送按钮。② 产物卡片只展示关键产物：`AgentLoop.IsKeyArtifact(kind)` 仅放行 `deck / review / lecture`，渲染截图 / 教材裁图 / 矩阵截图不再作为产物上报；前端按 `kind+path` 去重、单行紧凑展示，点击发 `open_artifact` → `AgentChatPanel.OpenArtifactAsync` 优先 `IAgentHost.OpenCoursewareAsync` 在 Nova 内打开，失败退回默认程序。③ `AgentUiPrefs` 持久化老师选中的模型（`SelectedModelBaseUrl / SelectedModelId / SelectedModelLabel`），`UseModel` 写入、`AgentModelConfig.FromSettings` 恢复（端点失效回退默认本地模型），重启 / 多窗口不再每次重选。④ 跨网手机拍照页补「手机打字 → 电脑输入框」：`LessonRelay` 以 `snapshot.kind=agentphoto` 开启中继并可回传文字，服务端 `relay.py` 助手拍照外网页新增文字卡片、`/ingest` 支持 `text` 字段（条目 `kind=text`）、`state / pull` 返回 `kind`；电脑拉取后经 `SmallExamServer.DeliverAgentPhotoText` 填入助手输入框。服务端已部署（release 20261221-214212），`smoke_local.py` 补助手拍照中继用例；回归补产物过滤与模型记忆 4 项全部通过。
- 2026-12-22（续，工具执行动效 / 改动记录压缩 / file.edit 教具诊断）：① 工具执行动效：工具卡片（执行 / 查验图片等）进入 `.card.tool.running`：`.tool-title` 流光 + `.tool-dots` 跳动点、`.status` 旋转光环 + 「执行中 · 已用时 N 秒」（500ms 刷新）；`tool_done` 转 `.done / .fail` 并写结果与耗时；`endRun` 调 `settleToolCards()` 收尾（未回执卡片标「已停止」、停表）。② 改动记录压缩：连续非 pending changeset 合并为 `.card.changeset.compact` 单行（约 22px）「▸ 本轮改动 · N 步 · N 项 · 共 N 页」，展开看每次 `.cs-step` 明细；「回退本轮」改为右侧 `.cs-revert` 兜底按钮（首个 checkpointId）；pending 不合并、默认展开。③ `file.edit` 编辑外部教具诊断修复：`DeckTools.Files` 新增 `aid-drafts` 别名、裸文件名回退草稿目录、草稿目录写入自动放行（视同 workspace）、`file.edit` 未命中时提示改用 `aid.write`；`DeckTools.Aid.ResolveAidPath` 多级解析（绝对路径 / `agent/aid-drafts/` 或 `aid-drafts/` 前缀 / aid-drafts / cwd / 裸文件名按文件名兜底搜索）；`SafeAidFileName` 去掉 `.html/.htm` 后缀（不再产生 `xxx.html.html`）；`aid.write` / `aid.lint / render_matrix / verify_visual / import` 描述与返回、`AgentLoop` 系统提示统一「修改教具用 aid.write 传相同 name 整份覆盖，不要用 file.edit 局部替换」。④ 验收：`tests/Nova.Acceptance` core 新增断言（工具动效 running/已用时/done、改动压缩 23px 合并/展开/回退 checkpointId、`core_aid_paths` 路径解析与草稿编辑放行），core 6/6 通过；e2e `e2e_add_external_aid`（本地 qwen4 真实模型）全流程通过（仅 LLM 评审 warn：双扩展名返工）。
