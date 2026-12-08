# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`g:\Nova\research\video-lesson\batches\problems-final-20.json`，20 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-194000`
- 生成时间：2026-10-25 19:40:00

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 20/20（100%） |
| 自动修复后 JSON 合法 | 20/20（100%）（修复 0 道） |
| 数学校验全过 | 20/20（100%） |
| lint 全过 | 20/20（100%） |
| **一次通过（JSON + 校验 + lint）** | **20/20（100%）** |
| **自动修复后可用** | **20/20（100%）**（重写 0 道，成功 0 道） |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 78.6s，中位 73.1s，最长 115.7s |

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `d01-quad-triangle-area` | 函数 | ok | 4/4 | ok | 可用 | 69.6s | 一次通过 |
| 2 | `d02-quad-max-area` | 函数 | ok | 3/3 | ok | 可用 | 95.1s | 一次通过 |
| 3 | `d03-quad-vertex-form` | 函数 | ok | 3/3 | ok | 可用 | 91.6s | 一次通过 |
| 4 | `d04-quad-three-points` | 函数 | ok | 5/5 | ok | 可用 | 57.7s | 一次通过 |
| 5 | `d05-quad-line-distance` | 函数 | ok | 5/5 | ok | 可用 | 56.3s | 一次通过 |
| 6 | `d06-quad-vertex-on-line` | 函数 | ok | 3/3 | ok | 可用 | 75.9s | 一次通过 |
| 7 | `d07-circle-central-angle` | 圆 | ok | 5/5 | ok | 可用 | 62.6s | 一次通过 |
| 8 | `d08-circle-tangent-angle` | 圆 | ok | 10/10 | ok | 可用 | 103.2s | 一次通过 |
| 9 | `d09-circle-inscribed-quad` | 圆 | ok | 7/7 | ok | 可用 | 70.2s | 一次通过 |
| 10 | `d10-circle-arc-height` | 圆 | ok | 8/8 | ok | 可用 | 88.7s | 一次通过 |
| 11 | `d11-circle-sector` | 圆 | ok | 9/9 | ok | 可用 | 83.2s | 一次通过 |
| 12 | `d12-circle-two-circles` | 圆 | ok | 6/6 | ok | 可用 | 99.7s | 一次通过 |
| 13 | `d13-square-min-path` | 几何 | ok | 13/13 | ok | 可用 | 94.0s | 一次通过 |
| 14 | `d14-equilateral-min` | 几何 | ok | 7/7 | ok | 可用 | 101.5s | 一次通过 |
| 15 | `d15-right-min-distance` | 几何 | ok | 7/7 | ok | 可用 | 115.7s | 一次通过 |
| 16 | `d16-rhombus-area` | 几何 | ok | 13/13 | ok | 可用 | 64.5s | 一次通过 |
| 17 | `d17-quad-positive-roots` | 代数 | ok | 3/3 | ok | 可用 | 56.4s | 一次通过 |
| 18 | `d18-linear-decreasing` | 代数 | ok | 3/3 | ok | 可用 | 63.3s | 一次通过 |
| 19 | `d19-quad-pass-one` | 代数 | ok | 3/3 | ok | 可用 | 66.1s | 一次通过 |
| 20 | `d20-eq-consecutive-roots` | 代数 | ok | 4/4 | ok | 可用 | 56.1s | 一次通过 |
