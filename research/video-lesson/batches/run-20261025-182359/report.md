# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`G:\Nova\research\video-lesson\batches\problems-20.json`，20 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-182359`
- 生成时间：2026-10-25 18:23:59

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 19/20（95%） |
| 自动修复后 JSON 合法 | 20/20（100%）（修复 1 道） |
| 数学校验全过 | 20/20（100%） |
| lint 全过 | 20/20（100%） |
| **一次通过（JSON + 校验 + lint）** | **19/20（95%）** |
| **自动修复后可用** | **20/20（100%）**（重写 0 道，成功 0 道） |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 67.5s，中位 61.5s，最长 147.0s |

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `b01-quad-vertex` | 函数 | ok | 4/4 | ok | 可用 | 70.3s | 一次通过 |
| 2 | `b02-quad-max` | 函数 | ok | 4/4 | ok | 可用 | 63.5s | 一次通过 |
| 3 | `b03-quad-discriminant` | 函数 | ok | 3/3 | ok | 可用 | 53.4s | 一次通过 |
| 4 | `b04-quad-line` | 函数 | ok | 4/4 | ok | 可用 | 71.8s | 一次通过 |
| 5 | `b05-quad-area` | 函数 | ok | 3/3 | ok | 可用 | 56.1s | 一次通过 |
| 6 | `b06-quad-param-axis` | 函数 | ok | 3/3 | ok | 可用 | 87.3s | 一次通过 |
| 7 | `b07-inverse-monotonic` | 函数 | ok | 4/4 | ok | 可用 | 59.5s | 一次通过 |
| 8 | `b08-inverse-line` | 函数 | ok | 6/6 | ok | 可用 | 49.3s | 一次通过 |
| 9 | `b09-linear-shift` | 函数 | ok | 4/4 | ok | 可用 | 30.8s | 一次通过 |
| 10 | `b10-linear-area` | 函数 | ok | 4/4 | ok | 可用 | 90.9s | 一次通过 |
| 11 | `b11-equation-factor` | 代数 | ok | 5/5 | ok | 可用 | 38.1s | 一次通过 |
| 12 | `b12-fraction-equation` | 代数 | ok | 3/3 | ok | 可用 | 54.2s | 一次通过 |
| 13 | `b13-inequality-system` | 代数 | ok | 3/3 | ok | 可用 | 45.6s | 一次通过 |
| 14 | `b14-growth-rate` | 代数 | 修复 | 3/3 | ok | 可用 | 34.7s | JSON 修复后可用 |
| 15 | `b15-simplify-value` | 代数 | ok | 3/3 | ok | 可用 | 70.4s | 一次通过 |
| 16 | `b16-geo-isosceles` | 几何 | ok | 10/10 | ok | 可用 | 52.6s | 一次通过 |
| 17 | `b17-geo-midline` | 几何 | ok | 19/19 | ok | 可用 | 147.0s | 一次通过 |
| 18 | `b18-geo-right-altitude` | 几何 | ok | 7/7 | ok | 可用 | 93.2s | 一次通过 |
| 19 | `b19-geo-parallelogram` | 几何 | ok | 12/12 | ok | 可用 | 92.5s | 一次通过 |
| 20 | `b20-geo-base-angles` | 几何 | ok | 8/8 | ok | 可用 | 89.0s | 一次通过 |
