# G5 真实模型批量跑题报告

- 模型：`deepseek-flash`（https://api.deepseek.com，温度 0.2）
- 题库：`G:\Nova\research\video-lesson\batches\problems-20.json`，1 道
- 运行目录：`G:\Nova\research\video-lesson\batches\run-20261025-165733`
- 生成时间：2026-10-25 16:57:33

## 汇总

| 指标 | 结果 |
| --- | --- |
| 一次 JSON 合法 | 1/1（100%） |
| 自动修复后 JSON 合法 | 1/1（100%）（修复 0 道） |
| 数学校验全过 | 1/1（100%） |
| lint 全过 | 1/1（100%） |
| **一次通过（JSON + 校验 + lint）** | **1/1（100%）** |
| 真实成片（含 TTS） | 0 道 |
| 分镜耗时 | 平均 96.8s，中位 96.8s，最长 96.8s |

## 逐题结果

| # | 题目 | 类型 | JSON | 校验 | lint | 骨架 | 耗时 | 结果 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `b01-quad-vertex` | 函数 | ok | 3/3 | ok | - | 96.8s | 一次通过 |
