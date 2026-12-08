# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`g:\Nova\research\video-lesson\batches\problems-hard-20.json`，6 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-191457`
- 生成时间：2026-10-25 19:14:57

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 6/6（100%） |
| 自动修复后 JSON 合法 | 6/6（100%）（修复 0 道） |
| 数学校验全过 | 6/6（100%） |
| lint 全过 | 6/6（100%） |
| **一次通过（JSON + 校验 + lint）** | **6/6（100%）** |
| **自动修复后可用** | **6/6（100%）**（重写 0 道，成功 0 道） |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 86.9s，中位 81.3s，最长 113.3s |

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `c01-circle-chord` | 圆 | ok | 9/9 | ok | 可用 | 78.3s | 一次通过 |
| 2 | `c02-circle-tangent` | 圆 | ok | 5/5 | ok | 可用 | 82.5s | 一次通过 |
| 3 | `c03-circle-diameter-angle` | 圆 | ok | 7/7 | ok | 可用 | 80.1s | 一次通过 |
| 4 | `c04-circle-arc-area` | 圆 | ok | 9/9 | ok | 可用 | 60.4s | 一次通过 |
| 5 | `c05-circle-incircle` | 圆 | ok | 14/14 | ok | 可用 | 113.3s | 一次通过 |
| 6 | `c06-circle-two-chords` | 圆 | ok | 13/13 | ok | 可用 | 106.7s | 一次通过 |
