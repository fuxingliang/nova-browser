# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`G:\Nova\research\video-lesson\batches\problems-20.json`，20 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-171436`
- 生成时间：2026-10-25 17:14:36

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 19/20（95%） |
| 自动修复后 JSON 合法 | 20/20（100%）（修复 1 道） |
| 数学校验全过 | 20/20（100%） |
| lint 全过 | 15/20（75%） |
| **一次通过（JSON + 校验 + lint）** | **14/20（70%）** |
| **自动修复后可用** | **20/20（100%）**（重写 5 道，成功 5 道） |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 61.0s，中位 58.0s，最长 110.0s |

lint 错误分布：`refs-exist` × 31

## 逐题结果

| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `b01-quad-vertex` | 函数 | ok | 4/4 | ok | 可用 | 51.0s | 一次通过 |
| 2 | `b02-quad-max` | 函数 | ok | 3/3 | ok | 可用 | 69.3s | 一次通过 |
| 3 | `b03-quad-discriminant` | 函数 | ok | 3/3 | ok | 可用 | 44.5s | 一次通过 |
| 4 | `b04-quad-line` | 函数 | 修复 | 3/3 | ok | 可用 | 53.9s | JSON 修复后可用 |
| 5 | `b05-quad-area` | 函数 | ok | 3/3 | ok | 可用 | 62.0s | 一次通过 |
| 6 | `b06-quad-param-axis` | 函数 | ok | 3/3 | ok | 可用 | 69.8s | 一次通过 |
| 7 | `b07-inverse-monotonic` | 函数 | ok | 3/3 | 9 错 | 重写→可用 | 50.8s | 重写后可用 |
| 8 | `b08-inverse-line` | 函数 | ok | 4/4 | ok | 可用 | 60.6s | 一次通过 |
| 9 | `b09-linear-shift` | 函数 | ok | 3/3 | ok | 可用 | 48.8s | 一次通过 |
| 10 | `b10-linear-area` | 函数 | ok | 5/5 | ok | 可用 | 73.3s | 一次通过 |
| 11 | `b11-equation-factor` | 代数 | ok | 4/4 | ok | 可用 | 55.5s | 一次通过 |
| 12 | `b12-fraction-equation` | 代数 | ok | 3/3 | ok | 可用 | 55.5s | 一次通过 |
| 13 | `b13-inequality-system` | 代数 | ok | 3/3 | ok | 可用 | 43.7s | 一次通过 |
| 14 | `b14-growth-rate` | 代数 | ok | 4/4 | ok | 可用 | 33.5s | 一次通过 |
| 15 | `b15-simplify-value` | 代数 | ok | 4/4 | ok | 可用 | 35.7s | 一次通过 |
| 16 | `b16-geo-isosceles` | 几何 | ok | 10/10 | 2 错 | 重写→可用 | 77.2s | 重写后可用 |
| 17 | `b17-geo-midline` | 几何 | ok | 12/12 | 5 错 | 重写→可用 | 67.3s | 重写后可用 |
| 18 | `b18-geo-right-altitude` | 几何 | ok | 8/8 | 10 错 | 重写→可用 | 76.4s | 重写后可用 |
| 19 | `b19-geo-parallelogram` | 几何 | ok | 9/9 | ok | 可用 | 110.0s | 一次通过 |
| 20 | `b20-geo-base-angles` | 几何 | ok | 9/9 | 5 错 | 重写→可用 | 80.2s | 重写后可用 |

## 自动重写记录

- `b07-inverse-monotonic`：首次问题 9 条，重写 26s 后通过
- `b16-geo-isosceles`：首次问题 2 条，重写 15s 后通过
- `b17-geo-midline`：首次问题 5 条，重写 18s 后通过
- `b18-geo-right-altitude`：首次问题 10 条，重写 19s 后通过
- `b20-geo-base-angles`：首次问题 5 条，重写 17s 后通过
