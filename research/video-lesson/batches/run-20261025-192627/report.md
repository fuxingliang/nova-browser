# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`g:\Nova\research\video-lesson\batches\problems-hard-20.json`，5 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-192627`
- 生成时间：2026-10-25 19:26:27

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 5/5（100%） |
| 自动修复后 JSON 合法 | 5/5（100%）（修复 0 道） |
| 数学校验全过 | 5/5（100%） |
| lint 全过 | 5/5（100%） |
| **一次通过（JSON + 校验 + lint）** | **5/5（100%）** |
| **自动修复后可用** | **5/5（100%）**（重写 0 道，成功 0 道） |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 67.8s，中位 77.2s，最长 80.9s |

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `c04-circle-arc-area` | 圆 | ok | 4/4 | ok | 可用 | 77.2s | 一次通过 |
| 2 | `c13-eq-param-roots` | 代数 | ok | 4/4 | ok | 可用 | 51.7s | 一次通过 |
| 3 | `c14-linear-quadrant` | 代数 | ok | 4/4 | ok | 可用 | 80.1s | 一次通过 |
| 4 | `c15-eq-positive-roots` | 代数 | ok | 3/3 | ok | 可用 | 80.9s | 一次通过 |
| 5 | `c16-inverse-param` | 代数 | ok | 3/3 | ok | 可用 | 49.3s | 一次通过 |
