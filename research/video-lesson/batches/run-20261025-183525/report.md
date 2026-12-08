# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`g:\Nova\research\video-lesson\batches\problems-hard-20.json`，20 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-183525`
- 生成时间：2026-10-25 18:35:25

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 20/20（100%） |
| 自动修复后 JSON 合法 | 20/20（100%）（修复 0 道） |
| 数学校验全过 | 19/20（95%） |
| lint 全过 | 20/20（100%） |
| **一次通过（JSON + 校验 + lint）** | **19/20（95%）** |
| **自动修复后可用** | **19/20（95%）**（重写 1 道，成功 0 道） |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 76.6s，中位 74.4s，最长 112.7s |

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `c01-circle-chord` | 圆 | ok | 9/9 | ok | 可用 | 103.0s | 一次通过 |
| 2 | `c02-circle-tangent` | 圆 | ok | 5/5 | ok | 可用 | 91.3s | 一次通过 |
| 3 | `c03-circle-diameter-angle` | 圆 | ok | 7/7 | ok | 可用 | 62.6s | 一次通过 |
| 4 | `c04-circle-arc-area` | 圆 | ok | 6/6 | ok | 可用 | 81.0s | 一次通过 |
| 5 | `c05-circle-incircle` | 圆 | ok | 14/14 | ok | 可用 | 93.7s | 一次通过 |
| 6 | `c06-circle-two-chords` | 圆 | ok | 15/15 | ok | 可用 | 111.1s | 一次通过 |
| 7 | `c07-quad-through-two-points` | 函数 | ok | 5/5 | ok | 可用 | 65.7s | 一次通过 |
| 8 | `c08-quad-triangle-area` | 函数 | ok | 4/4 | ok | 可用 | 74.2s | 一次通过 |
| 9 | `c09-quad-area-unknown` | 函数 | ok | 6/6 | ok | 可用 | 88.8s | 一次通过 |
| 10 | `c10-quad-profit` | 函数 | ok | 3/3 | ok | 可用 | 35.1s | 一次通过 |
| 11 | `c11-quad-line-param` | 函数 | ok | 3/3 | ok | 可用 | 54.5s | 一次通过 |
| 12 | `c12-quad-translate` | 函数 | ok | 3/3 | ok | 可用 | 54.6s | 一次通过 |
| 13 | `c13-eq-param-roots` | 代数 | ok | 4/4 | ok | 可用 | 50.4s | 一次通过 |
| 14 | `c14-linear-quadrant` | 代数 | ok | 4/4 | ok | 可用 | 73.9s | 一次通过 |
| 15 | `c15-eq-positive-roots` | 代数 | ok | 3/3 | ok | 可用 | 74.6s | 一次通过 |
| 16 | `c16-inverse-param` | 代数 | ok | 3/3 | ok | 可用 | 30.2s | 一次通过 |
| 17 | `c17-trapezoid-midline` | 几何 | ok | 7/7 | ok | 可用 | 100.4s | 一次通过 |
| 18 | `c18-double-median` | 几何 | ok | 6/6 | ok | 可用 | 106.8s | 一次通过 |
| 19 | `c19-angle-bisector` | 几何 | ok | 1/6 | ok | 重写→仍不可用 | 112.7s | 数学校验拦截 |
| 20 | `c20-right-altitude` | 几何 | ok | 9/9 | ok | 可用 | 68.1s | 一次通过 |

## 需要关注的点

### `c19-angle-bisector`
- 校验 `∠ABI=35°`：angle = 34.9996°, expect 35°
- 校验 `∠IBC=35°`：angle = 35.0004°, expect 35°
- 校验 `∠ACI=15°`：angle = 14.9996°, expect 15°
- 校验 `∠ICB=15°`：angle = 15.0004°, expect 15°
- 校验 `∠BIC=130°`：angle = 129.999°, expect 130°
- 重写后仍未解决：校验 ∠ACI=15°：angle = 14.998°, expect 15°
- 重写后仍未解决：校验 ∠ICB=15°：angle = 15.002°, expect 15°
- 重写后仍未解决：校验 ∠BIC=130°：angle = 129.998°, expect 130°

