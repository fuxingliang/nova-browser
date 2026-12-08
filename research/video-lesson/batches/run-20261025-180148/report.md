# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`G:\Nova\research\video-lesson\batches\problems-20.json`，20 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-180148`
- 生成时间：2026-10-25 18:01:48

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 20/20（100%） |
| 自动修复后 JSON 合法 | 20/20（100%）（修复 0 道） |
| 数学校验全过 | 19/20（95%） |
| lint 全过 | 19/20（95%） |
| **一次通过（JSON + 校验 + lint）** | **18/20（90%）** |
| **自动修复后可用** | **20/20（100%）**（重写 2 道，成功 2 道） |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 68.8s，中位 59.7s，最长 141.3s |

lint 错误分布：`marks-match-text` × 2

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `b01-quad-vertex` | 函数 | ok | 4/4 | ok | 可用 | 69.9s | 一次通过 |
| 2 | `b02-quad-max` | 函数 | ok | 3/3 | ok | 可用 | 60.2s | 一次通过 |
| 3 | `b03-quad-discriminant` | 函数 | ok | 3/3 | ok | 可用 | 44.5s | 一次通过 |
| 4 | `b04-quad-line` | 函数 | ok | 3/3 | ok | 可用 | 73.6s | 一次通过 |
| 5 | `b05-quad-area` | 函数 | ok | 5/5 | ok | 可用 | 52.9s | 一次通过 |
| 6 | `b06-quad-param-axis` | 函数 | ok | 2/2 | ok | 可用 | 53.2s | 一次通过 |
| 7 | `b07-inverse-monotonic` | 函数 | ok | 5/5 | ok | 可用 | 61.5s | 一次通过 |
| 8 | `b08-inverse-line` | 函数 | ok | 5/5 | ok | 可用 | 59.0s | 一次通过 |
| 9 | `b09-linear-shift` | 函数 | ok | 4/4 | ok | 可用 | 42.7s | 一次通过 |
| 10 | `b10-linear-area` | 函数 | ok | 5/5 | ok | 可用 | 81.1s | 一次通过 |
| 11 | `b11-equation-factor` | 代数 | ok | 3/3 | ok | 可用 | 46.7s | 一次通过 |
| 12 | `b12-fraction-equation` | 代数 | ok | 3/3 | 2 错 | 重写→可用 | 43.6s | 重写后可用 |
| 13 | `b13-inequality-system` | 代数 | ok | 4/4 | ok | 可用 | 52.5s | 一次通过 |
| 14 | `b14-growth-rate` | 代数 | ok | 4/4 | ok | 可用 | 29.1s | 一次通过 |
| 15 | `b15-simplify-value` | 代数 | ok | 4/4 | ok | 可用 | 59.2s | 一次通过 |
| 16 | `b16-geo-isosceles` | 几何 | ok | 8/8 | ok | 可用 | 126.4s | 一次通过 |
| 17 | `b17-geo-midline` | 几何 | ok | 2/11 | ok | 重写→可用 | 141.3s | 重写后可用 |
| 18 | `b18-geo-right-altitude` | 几何 | ok | 8/8 | ok | 可用 | 120.7s | 一次通过 |
| 19 | `b19-geo-parallelogram` | 几何 | ok | 9/9 | ok | 可用 | 76.6s | 一次通过 |
| 20 | `b20-geo-base-angles` | 几何 | ok | 8/8 | ok | 可用 | 80.5s | 一次通过 |

## 自动重写记录

- `b12-fraction-equation`：首次问题 2 条，重写 15s 后通过
- `b17-geo-midline`：首次问题 9 条，重写 47s 后通过
