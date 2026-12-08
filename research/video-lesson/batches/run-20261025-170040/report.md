# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`G:\Nova\research\video-lesson\batches\problems-20.json`，20 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-170040`
- 生成时间：2026-10-25 17:00:40

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 19/20（95%） |
| 自动修复后 JSON 合法 | 20/20（100%）（修复 1 道） |
| 数学校验全过 | 19/20（95%） |
| lint 全过 | 18/20（90%） |
| **一次通过（JSON + 校验 + lint）** | **17/20（85%）** |
| 真实成片（含 TTS） | 3 道 |
| 分镜耗时 | 平均 65.9s，中位 61.9s，最长 146.6s |

lint 错误分布：`refs-exist` × 9

## 逐题结果

| # | 题目 | 类型 | JSON | 校验 | lint | 骨架 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `b01-quad-vertex` | 函数 | ok | 4/4 | ok | - | 58.3s | 一次通过 |
| 2 | `b02-quad-max` | 函数 | ok | 3/3 | ok | - | 58.8s | 一次通过 |
| 3 | `b03-quad-discriminant` | 函数 | ok | 3/3 | ok | - | 32.8s | 一次通过 |
| 4 | `b04-quad-line` | 函数 | ok | 5/5 | ok | - | 84.8s | 一次通过 |
| 5 | `b05-quad-area` | 函数 | ok | 4/4 | ok | - | 81.0s | 一次通过 |
| 6 | `b06-quad-param-axis` | 函数 | ok | 3/3 | ok | - | 75.3s | 一次通过 |
| 7 | `b07-inverse-monotonic` | 函数 | ok | 2/2 | ok | - | 60.9s | 一次通过 |
| 8 | `b08-inverse-line` | 函数 | ok | 6/6 | ok | - | 87.4s | 一次通过 |
| 9 | `b09-linear-shift` | 函数 | ok | 3/3 | ok | - | 73.5s | 一次通过 |
| 10 | `b10-linear-area` | 函数 | ok | 4/4 | ok | - | 61.8s | 一次通过 |
| 11 | `b11-equation-factor` | 代数 | ok | 4/4 | ok | - | 51.6s | 一次通过 |
| 12 | `b12-fraction-equation` | 代数 | ok | 3/3 | ok | - | 62.0s | 一次通过 |
| 13 | `b13-inequality-system` | 代数 | ok | 4/4 | ok | - | 33.0s | 一次通过 |
| 14 | `b14-growth-rate` | 代数 | ok | 4/4 | ok | - | 33.8s | 一次通过 |
| 15 | `b15-simplify-value` | 代数 | ok | 3/3 | ok | - | 42.6s | 一次通过 |
| 16 | `b16-geo-isosceles` | 几何 | ok | 0/9 | 8 错 | - | 48.1s | 数学校验拦截 |
| 17 | `b17-geo-midline` | 几何 | 修复 | 10/10 | ok | - | 146.6s | lint 拦截 |
| 18 | `b18-geo-right-altitude` | 几何 | ok | 8/8 | ok | - | 71.5s | 一次通过 |
| 19 | `b19-geo-parallelogram` | 几何 | ok | 7/7 | 1 错 | - | 75.9s | lint 拦截 |
| 20 | `b20-geo-base-angles` | 几何 | ok | 6/6 | ok | - | 78.8s | 一次通过 |

## 需要关注的点

### `b16-geo-isosceles`
- lint `refs-exist`：intro focus 引用了不存在的图元 BD
- lint `refs-exist`：intro focus 引用了不存在的图元 DC
- lint `refs-exist`：cond focus 引用了不存在的图元 BD
- lint `refs-exist`：cond focus 引用了不存在的图元 DC
- lint `refs-exist`：prove focus 引用了不存在的图元 BD
- lint `refs-exist`：prove focus 引用了不存在的图元 DC
- lint `refs-exist`：problem.marks 引用了不存在的图元 BD
- lint `refs-exist`：problem.marks 引用了不存在的图元 DC
- 校验 `AB = AC`：KeyError: "a: point 'A' is not defined by any figure"
- 校验 `D 是 BC 中点`：KeyError: "point: point 'D' is not defined by any figure"
- 校验 `AD ⊥ BC`：KeyError: "a: point 'A' is not defined by any figure"
- 校验 `∠ADB = 90°`：KeyError: "at: point 'D' is not defined by any figure"
- 校验 `B、D、C 共线`：KeyError: "points: point 'B' is not defined by any figure"
- 校验 `A、B、C 不共线`：KeyError: "points: point 'A' is not defined by any figure"
- 校验 `直角符号（∠ADC＝90°）`：KeyError: "at: point 'D' is not defined by any figure"
- 校验 `同标记（1 道）线段等长：AB = AC`：KeyError: "a: point 'A' is not defined by any figure"
- 校验 `同标记（2 道）线段等长：BD = DC`：KeyError: "a: point 'B' is not defined by any figure"

### `b17-geo-midline`
- JSON：Expecting ',' delimiter: line 312 column 10 (char 13877)

### `b19-geo-parallelogram`
- lint `refs-exist`：sidecond focus 引用了不存在的图元 AD


## 成片

- `b01-quad-vertex`：196s，11s 构建，`G:\Nova\research\video-lesson\out\g5-g5-20261025-170139-1cbd1a.html`
- `b02-quad-max`：200s，12s 构建，`G:\Nova\research\video-lesson\out\g5-g5-20261025-170139-9fa616.html`
- `b03-quad-discriminant`：190s，12s 构建，`G:\Nova\research\video-lesson\out\g5-g5-20261025-170113-c46654.html`
