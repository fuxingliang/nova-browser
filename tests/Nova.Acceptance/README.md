# Nova 验收 Agent（Nova.Acceptance）

用本地大模型自动把 Nova 课件助手 / 外部教具 / 整课渲染的常见与边界路径验收一遍，输出可读报告，减少老师手动逐个试错。

## 运行

```powershell
# 全部（core + e2e + LLM 生成的 explore 场景）
powershell -ExecutionPolicy Bypass -File scripts\run-acceptance.ps1

# 只跑确定性核心套件（约 25 秒）
powershell -ExecutionPolicy Bypass -File scripts\run-acceptance.ps1 -Suite core

# 只跑真实本地大模型端到端（含「给末页加平面截正方体教具」，约 4 分钟）
powershell -ExecutionPolicy Bypass -File scripts\run-acceptance.ps1 -Suite e2e

# 让本地模型生成 N 个探索场景并逐条执行 + LLM 评审
powershell -ExecutionPolicy Bypass -File scripts\run-acceptance.ps1 -Suite explore -Explore 12

# 只跑指定场景
powershell -ExecutionPolicy Bypass -File scripts\run-acceptance.ps1 -Only e2e_add_external_aid
```

或直接：

```powershell
dotnet run --project tests\Nova.Acceptance\Nova.Acceptance.csproj -- --help
```

## 特点

- **完全沙箱**：自动设置 `NOVA_DATA_DIR=<run>/data`，设置、会话、课件、渲染缓存都在报告目录下，不碰 `d:\nova\data` 等老师真实数据。
- **真实链路**：`AcceptanceHost` 实现 `IAgentHost`，工具（`deck.* / aid.* / courseware.* / file.*`）与真实 HTML + sidecar 读写、真实 offscreen WebView2 渲染 / 矩阵截图；MCP 不参与。
- **本地模型 token 自由**：默认 `qwen4-35b-a3b @ http://localhost:8000/v1`，通过 `--model / --base-url` 可换。
- **自动发现问题**：确定性断言 + 本地模型生成的探索场景 + LLM 评审（`--no-judge` 可关闭评审）。

## 套件

| 套件 | 内容 |
|---|---|
| `core` | 默认输出上限 / `finish_reason=length` 识别；`Nova.DeckRegression` 全量回归；真实 WebView2 里的思考动效与用时（`.thinking` → `.done`）；带 3 条揭示卡 + 外部教具的整课离屏渲染（无溢出 / 裁切 / 越界）；教具模板 lint + 矩阵（矩阵交互 / 重置 / 暗色主题） |
| `e2e` | 本地模型真实跑：无课件对话、改第 2 页标题（含会话粘性 / 检查点）、课件库调表格字号、重命名、文件工具、停止后继续、自主产出整课并绑定会话、给末页加「平面截正方体」外部教具并校验版面 |
| `explore` | 本地模型根据能力清单生成真实老师请求，逐条在独立夹具上执行，LLM 评审任务是否完成 / 有无异常（工具失败循环、未实际改动却宣称完成等） |

## 报告

每次运行写到 `.acceptance\runs\run-<时间戳>\`：

- `report.html`：可读网页（总览 + 每个场景的检查项 / 工具轨迹 / 最终回答 / 产物截图路径 / LLM 评审）
- `report.md`：Markdown 版本
- `report.json`：结构化结果
- `data/`：沙箱数据目录（课件 HTML、sidecar、教具、渲染截图、会话 JSON）
- `scenarios/`：部分场景的中间文件（如思考动效测试页面、教具模板）

退出码：有失败场景返回 `1`，否则 `0`。
