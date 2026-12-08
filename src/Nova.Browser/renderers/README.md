# renderers/ · Nova 渲染器插件目录

> **Trae 请从这里开始读。**
> 本目录是「渲染器插件化」实验的第 1 个组件：`journey`（线段图 / 行程图）v2.1.1。
> 数据仍是 yaml，插件只负责「数据 → HTML 字符串」。**不是**执行任意 HTML。

---

## 一、阅读顺序（5 分钟看完）

| 序 | 文件 | 为什么要看 |
|---|---|---|
| 1 | **本 README** | 你在这里 |
| 2 | `../规范/组件/Nova-渲染器插件化约定（发Trae）.md` | **先看 §三（九成员）和 §八（开放契约）**，范式在这里 |
| 3 | `_manifest.json` | 加载器读它；注意 `aliases: {segment: journey}` |
| 4 | `journey.js` | 插件本体，581 行，从 `render()` 往下读 |
| 5 | `journey.editor.json` | 编辑器元数据（form / fields / 选择器） |
| 6 | `_demo.html` | 联调页，**照着它写加载器最省事** |
| 7 | `_test.js` | 62 项自动验收，`node _test.js` 一把跑完 |

> 其他文件：`journey.samples.json`（6 有效 + 8 脏数据）、`_archive/`（v1 存档，**别删**）。
> `_TRAE-*.md` 是打包版，文件夹直读时**可忽略**。

---

## 二、你要做的 4 件事

| # | 事 | 关键点 |
|---|---|---|
| 1 | **加载器** | 读 `_manifest.json`，按 `type` 分发到 `NovaRenderers[type].render()`；**必须处理 `aliases`**（旧 yaml 的 `segment` → `journey`） |
| 2 | **注入 CSS** | 插件 `css` 字符串塞进 `<style>`（不要 `<link>`，单文件离线） |
| 3 | **内联** | 构建时把 `renderers/*.js` 拼进单文件 HTML |
| 4 | **`--dev-renderers`** | 开发时**不内联**、改用 `<script src>` —— **热改不编译的前提** |

### 另外两处必须改

**① 逐拍驱动（包含式）**

```js
// 插件一次输出全部元素，每个带 data-pbeat
// Nova 侧只需这一行：
el.style.display = (+el.dataset.pbeat <= k) ? "" : "none";
```

> **是 `<=`，不是 `===`。** 第 k 拍显示所有 `beat ≤ k` 的元素。

**② MathJax 渲染 `foreignObject`**

图内文字（`x km` / `50 km` / `70 km`）用 `<foreignObject>` + HTML 承载，因为 SVG 的 `<text>` 吃不进 MathJax。翻页后必须调：

```js
MathJax.typesetPromise([container]);
```

否则显示 `\(x\) km` 源码。

---

## 三、9 个导出成员（缺一个进不了校验与版面预算）

```js
window.NovaRenderers.journey = {
  name: "线段图",
  version: "2.1.1",
  protocol: "renderers/v2",
  css: "……",                                          // 加载器注入 <style>
  render: (data, ctx) => "<div>…</div>",               // 纯函数；ctx.uid 必填
  beats: (data) => 4,                                  // 总拍数 = max(beat)
  text: (data) => "王家庄 青山 …",                      // 降级 / 搜索 / 无障碍
  estimateHeight: (data, width) => 354,                // 版面预算
  defaults: () => ({ … }),                             // 编辑器「插入」
  animate: (root, data, ctx) => () => {}                // 可选，返回 stop()
};
```

---

## 四、三条硬约束（谁写都不例外）

| # | 约束 | 违反后果 |
|---|---|---|
| 1 | `render(data, ctx) → string`，**同步、纯函数、不碰外部 DOM** | 构建期渲不了 |
| 2 | **内部必须 try/catch + 降级** | 整页白屏（唯一致命风险） |
| 3 | `node --check` 通过 + `_test.js` 62 项全过 | 进不了 `_manifest.json` |

**禁用**：`Math.random` / `Date.now` / DOM 查询 / `fetch` / 内联事件属性。
**颜色/字号**：必须走 Nova 变量（`--ink/--ink2/--muted/--accent/--hot/--ok/--card/--line/--scale`），否则暗色不可读。

---

## 五、验收（当前状态）

```
$ node --check journey.js
✅ 语法通过

$ node _test.js
═══════════  52 通过 / 0 失败  ═══════════
```

| 组 | 结果 |
|---|---|
| 注册与导出（13 项） | ✅ |
| 纯函数 / 禁用 API（7 项） | ✅ |
| render 基本（data-pi/si/bi/ei/pbeat、uid 前缀、无 NaN）（9 项） | ✅ |
| beats 与 data-pbeat 一致（2 项） | ✅ |
| estimateHeight / text（2 项） | ✅ |
| 脏数据兜底（6 组） | ✅ 0 白屏 |
| ctx.uid 必填 | ✅ |
| 一页两图 id 不串（2 项） | ✅ |
| CSS 走变量（5 项） | ✅ |

**亮 / 暗两套截图**：对比度全部 ≥ 6:1（要求 3:1）。

---

## 六、25 条落地对照（详细见规范 §七）

| 组 | 条目 | 状态 |
|---|---|---|
| 命名 | 1 改名 `journey` | ✅ |
| 数据契约 | 2 包含式 beats · 3 points/lengths 硬校验 · 4 from/to 越界 · 5 tone 白名单 · 6 去隐式规则 | ✅ |
| 渲染契约 | 7 一次输出全部 + data-pbeat · 8 根节点无定位假设 · 9 走 Nova 变量 · 10 foreignObject 承载 · 11 uid 前缀 · 12 纯函数 · 13 rAF + reduced-motion · 14 兜底 | ✅ |
| 编辑器 | 15 editor.json · 16 data-pi/si/bi/ei · 17 老师可改四类 | ✅ |
| 导出 | 18 九成员 | ✅ |
| 验收 | 19~23 自动测试 | ✅ 62 项 |
| 协作 | 24 只增不删（v1 在 `_archive/`） · 25 交版物齐 | ✅ |

---

## 七、实验策略（用户 2026-11-28 拍板）

> **存量冻结，新增实验。**
> `table` / `cardGrid` / `errorPair` / `moveVisual` / `steps` 全部照旧走 C#，**一行不动**。
> 只有 `journey`（和后续 `motion`）走插件。跑满 3 个组件、5 条判据全中，才谈架构变更。

5 条判据：零漂移 / 工时 ≤ 60% / 热改生效 / 单文件 ≤ 600KB / 零白屏。

**回滚成本 ≈ 0**：删掉 `renderers/` 目录即可。

---

## 八、有问题直接问

- `foreignObject` + MathJax 那块是唯一需要改渲染管线的，其他都是常规加载器
- 拍序语义（包含式 vs 相等）如果和 Nova 现有实现冲突，**以本 README §二① 为准**
- `aliases` 映射只保留一个版本，下个版本会移除
