# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`g:\Nova\research\video-lesson\batches\problems-hard-20.json`，6 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-191052`
- 生成时间：2026-10-25 19:10:52

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 6/6（100%） |
| 自动修复后 JSON 合法 | 6/6（100%）（修复 0 道） |
| 数学校验全过 | 5/6（83%） |
| lint 全过 | 6/6（100%） |
| **一次通过（JSON + 校验 + lint）** | **5/6（83%）** |
| **自动修复后可用** | **6/6（100%）**（重写 1 道，成功 1 道） |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 91.0s，中位 95.8s，最长 103.6s |

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `c01-circle-chord` | 圆 | ok | 9/9 | ok | 可用 | 81.8s | 一次通过 |
| 2 | `c02-circle-tangent` | 圆 | ok | 6/6 | ok | 可用 | 69.7s | 一次通过 |
| 3 | `c03-circle-diameter-angle` | 圆 | ok | 4/7 | ok | 重写→可用 | 96.0s | 重写后可用 |
| 4 | `c04-circle-arc-area` | 圆 | ok | 5/5 | ok | 可用 | 99.5s | 一次通过 |
| 5 | `c05-circle-incircle` | 圆 | ok | 18/18 | ok | 可用 | 103.6s | 一次通过 |
| 6 | `c06-circle-two-chords` | 圆 | ok | 12/12 | ok | 可用 | 95.5s | 一次通过 |

## 自动重写记录

- `c03-circle-diameter-angle`：首次问题 3 条，重写 20s 后通过
