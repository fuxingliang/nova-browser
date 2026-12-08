# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`g:\Nova\research\video-lesson\batches\problems-hard-20.json`，20 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-185253`
- 生成时间：2026-10-25 18:52:53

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
| 分镜耗时 | 平均 76.1s，中位 73.2s，最长 110.1s |

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `c01-circle-chord` | 圆 | ok | 9/9 | ok | 可用 | 88.1s | 一次通过 |
| 2 | `c02-circle-tangent` | 圆 | ok | 6/6 | ok | 可用 | 108.7s | 一次通过 |
| 3 | `c03-circle-diameter-angle` | 圆 | ok | 8/8 | ok | 可用 | 73.1s | 一次通过 |
| 4 | `c04-circle-arc-area` | 圆 | ok | 5/5 | ok | 可用 | 51.2s | 一次通过 |
| 5 | `c05-circle-incircle` | 圆 | ok | 15/15 | ok | 可用 | 93.2s | 一次通过 |
| 6 | `c06-circle-two-chords` | 圆 | ok | 13/13 | ok | 可用 | 70.5s | 一次通过 |
| 7 | `c07-quad-through-two-points` | 函数 | ok | 4/4 | ok | 可用 | 73.2s | 一次通过 |
| 8 | `c08-quad-triangle-area` | 函数 | ok | 4/4 | ok | 可用 | 104.5s | 一次通过 |
| 9 | `c09-quad-area-unknown` | 函数 | ok | 4/4 | ok | 可用 | 72.0s | 一次通过 |
| 10 | `c10-quad-profit` | 函数 | ok | 3/3 | ok | 可用 | 44.0s | 一次通过 |
| 11 | `c11-quad-line-param` | 函数 | ok | 4/4 | ok | 可用 | 65.2s | 一次通过 |
| 12 | `c12-quad-translate` | 函数 | ok | 3/3 | ok | 可用 | 80.5s | 一次通过 |
| 13 | `c13-eq-param-roots` | 代数 | ok | 4/4 | ok | 可用 | 60.3s | 一次通过 |
| 14 | `c14-linear-quadrant` | 代数 | ok | 2/2 | ok | 可用 | 59.6s | 一次通过 |
| 15 | `c15-eq-positive-roots` | 代数 | ok | 3/3 | ok | 可用 | 87.2s | 一次通过 |
| 16 | `c16-inverse-param` | 代数 | ok | 3/3 | ok | 可用 | 39.6s | 一次通过 |
| 17 | `c17-trapezoid-midline` | 几何 | ok | 14/14 | ok | 可用 | 92.8s | 一次通过 |
| 18 | `c18-double-median` | 几何 | ok | 10/10 | ok | 可用 | 78.3s | 一次通过 |
| 19 | `c19-angle-bisector` | 几何 | ok | 9/9 | ok | 可用 | 110.1s | 一次通过 |
| 20 | `c20-right-altitude` | 几何 | ok | 7/7 | ok | 可用 | 69.1s | 一次通过 |
