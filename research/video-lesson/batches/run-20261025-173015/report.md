# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`G:\Nova\research\video-lesson\batches\problems-20.json`，20 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-173015`
- 生成时间：2026-10-25 17:30:15

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 20/20（100%） |
| 自动修复后 JSON 合法 | 20/20（100%）（修复 0 道） |
| 数学校验全过 | 18/20（90%） |
| lint 全过 | 20/20（100%） |
| **一次通过（JSON + 校验 + lint）** | **18/20（90%）** |
| **自动修复后可用** | **20/20（100%）**（重写 2 道，成功 2 道） |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 70.8s，中位 65.3s，最长 116.5s |

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `b01-quad-vertex` | 函数 | ok | 4/4 | ok | 可用 | 53.5s | 一次通过 |
| 2 | `b02-quad-max` | 函数 | ok | 4/4 | ok | 可用 | 72.9s | 一次通过 |
| 3 | `b03-quad-discriminant` | 函数 | ok | 3/3 | ok | 可用 | 54.0s | 一次通过 |
| 4 | `b04-quad-line` | 函数 | ok | 5/5 | ok | 可用 | 66.1s | 一次通过 |
| 5 | `b05-quad-area` | 函数 | ok | 4/4 | ok | 可用 | 64.5s | 一次通过 |
| 6 | `b06-quad-param-axis` | 函数 | ok | 3/3 | ok | 可用 | 63.9s | 一次通过 |
| 7 | `b07-inverse-monotonic` | 函数 | ok | 3/3 | ok | 可用 | 62.4s | 一次通过 |
| 8 | `b08-inverse-line` | 函数 | ok | 6/6 | ok | 可用 | 68.2s | 一次通过 |
| 9 | `b09-linear-shift` | 函数 | ok | 3/3 | ok | 可用 | 85.8s | 一次通过 |
| 10 | `b10-linear-area` | 函数 | ok | 3/3 | ok | 可用 | 77.4s | 一次通过 |
| 11 | `b11-equation-factor` | 代数 | ok | 3/3 | ok | 可用 | 59.7s | 一次通过 |
| 12 | `b12-fraction-equation` | 代数 | ok | 3/3 | ok | 可用 | 50.2s | 一次通过 |
| 13 | `b13-inequality-system` | 代数 | ok | 3/3 | ok | 可用 | 48.8s | 一次通过 |
| 14 | `b14-growth-rate` | 代数 | ok | 3/3 | ok | 可用 | 41.9s | 一次通过 |
| 15 | `b15-simplify-value` | 代数 | ok | 2/4 | ok | 重写→可用 | 34.5s | 重写后可用 |
| 16 | `b16-geo-isosceles` | 几何 | ok | 25/25 | ok | 可用 | 116.5s | 一次通过 |
| 17 | `b17-geo-midline` | 几何 | ok | 12/12 | ok | 可用 | 108.6s | 一次通过 |
| 18 | `b18-geo-right-altitude` | 几何 | ok | 15/15 | ok | 可用 | 87.3s | 一次通过 |
| 19 | `b19-geo-parallelogram` | 几何 | ok | 0/12 | ok | 重写→可用 | 100.0s | 重写后可用 |
| 20 | `b20-geo-base-angles` | 几何 | ok | 15/15 | ok | 可用 | 100.0s | 一次通过 |

## 自动重写记录

- `b15-simplify-value`：首次问题 2 条，重写 11s 后通过
- `b19-geo-parallelogram`：首次问题 12 条，重写 39s 后通过
