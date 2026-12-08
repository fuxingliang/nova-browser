# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`G:\Nova\research\video-lesson\batches\problems-20.json`，20 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-175309`
- 生成时间：2026-10-25 17:53:09

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 20/20（100%） |
| 自动修复后 JSON 合法 | 20/20（100%）（修复 0 道） |
| 数学校验全过 | 20/20（100%） |
| lint 全过 | 19/20（95%） |
| **一次通过（JSON + 校验 + lint）** | **19/20（95%）** |
| **自动修复后可用** | **20/20（100%）**（重写 1 道，成功 1 道） |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 70.5s，中位 64.8s，最长 114.2s |

lint 错误分布：`quiz-replay` × 1

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `b01-quad-vertex` | 函数 | ok | 5/5 | ok | 可用 | 56.6s | 一次通过 |
| 2 | `b02-quad-max` | 函数 | ok | 4/4 | ok | 可用 | 58.7s | 一次通过 |
| 3 | `b03-quad-discriminant` | 函数 | ok | 4/4 | ok | 可用 | 39.7s | 一次通过 |
| 4 | `b04-quad-line` | 函数 | ok | 3/3 | ok | 可用 | 65.0s | 一次通过 |
| 5 | `b05-quad-area` | 函数 | ok | 4/4 | ok | 可用 | 78.0s | 一次通过 |
| 6 | `b06-quad-param-axis` | 函数 | ok | 2/2 | ok | 可用 | 58.2s | 一次通过 |
| 7 | `b07-inverse-monotonic` | 函数 | ok | 3/3 | ok | 可用 | 59.0s | 一次通过 |
| 8 | `b08-inverse-line` | 函数 | ok | 4/4 | ok | 可用 | 78.3s | 一次通过 |
| 9 | `b09-linear-shift` | 函数 | ok | 3/3 | ok | 可用 | 69.4s | 一次通过 |
| 10 | `b10-linear-area` | 函数 | ok | 5/5 | ok | 可用 | 64.2s | 一次通过 |
| 11 | `b11-equation-factor` | 代数 | ok | 2/2 | ok | 可用 | 66.8s | 一次通过 |
| 12 | `b12-fraction-equation` | 代数 | ok | 3/3 | ok | 可用 | 43.3s | 一次通过 |
| 13 | `b13-inequality-system` | 代数 | ok | 4/4 | ok | 可用 | 40.0s | 一次通过 |
| 14 | `b14-growth-rate` | 代数 | ok | 3/3 | ok | 可用 | 64.5s | 一次通过 |
| 15 | `b15-simplify-value` | 代数 | ok | 3/3 | ok | 可用 | 60.0s | 一次通过 |
| 16 | `b16-geo-isosceles` | 几何 | ok | 10/10 | 1 错 | 重写→可用 | 111.7s | 重写后可用 |
| 17 | `b17-geo-midline` | 几何 | ok | 13/13 | ok | 可用 | 110.7s | 一次通过 |
| 18 | `b18-geo-right-altitude` | 几何 | ok | 8/8 | ok | 可用 | 114.2s | 一次通过 |
| 19 | `b19-geo-parallelogram` | 几何 | ok | 10/10 | ok | 可用 | 91.3s | 一次通过 |
| 20 | `b20-geo-base-angles` | 几何 | ok | 8/8 | ok | 可用 | 79.8s | 一次通过 |

## 自动重写记录

- `b16-geo-isosceles`：首次问题 1 条，重写 16s 后通过
