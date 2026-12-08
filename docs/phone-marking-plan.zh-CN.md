# Nova 小考线：手机拍照 → 切割 → 阅卷 — 实施计划

> 状态：**Nova 端 P1–P5 已落地；手机端多页/断网重传/自检已完成；班级库（多班同考）已落地**（2026-10-16 更新）
> 目标：在 Nova 里新增一条**小考线**——老师用手机拍纸质答卷（手机相当于"扫描仪"），Nova 负责**配准 → 按题切割 → 逐题判分 → 导出成绩**。
> 与既有能力的关系：**智学网大考线保持不动**（现有 [AutoMarkingService.cs](file:///g:/Nova/src/Nova.Browser/AutoMarkingService.cs) 仍服务于智学网在线阅卷）；小考线**新增**，两条线共用判分内核（[LlmClient](file:///g:/Nova/src/Nova.Browser/LlmClient.cs) / [RubricWindow](file:///g:/Nova/src/Nova.Browser/RubricWindow.xaml.cs) / 结果面板 / 授权门禁）。
> 关联：[学校账号登录与阅卷门禁实施计划](file:///g:/Nova/docs/school-auth-and-marking-plan.zh-CN.md) · [自动阅卷·页面适配与自愈规则](file:///g:/Nova/docs/auto-marking-adaptation-rules.zh-CN.md)

---

## 0. 一句话说清分工

| | 职责 | 现状 |
|---|---|---|
| **手机 APK** | 拍正、拍清、上传（= 扫描仪） | ✅ 已完成 |
| **Nova 摆正 + 切题** | 照片对齐切割方案 → 切成一题一图 | ❌ 本计划要做 |
| **Nova 判分** | 题目图 → 大模型判分 → 结果 | ✅ 已有（现在是整卡判分，改为逐题） |

核心类比：**手机 = 佳能扫描仪**。智学网那套是"扫描仪出图 → 智学网网页 → Nova 自动判分"；小考线是"手机出图 → Nova 自己配准切割判分"。

---

## 1. 现状盘点

### 1.1 手机端（APK，已完成）

工程：`g:\fxl\paizhao_saomiao\android`（包名 `com.exam.scan`）。

**已实现功能**：
- **扫码连接 Nova**：内置二维码扫描页（`com.journeyapps:zxing-android-embedded:4.3.0`），扫 Nova 生成的二维码即连上，并记住。
- **名单导入**：txt / CSV / xlsx，每行 `学号,姓名`；兼容 UTF-8 与 GBK；自动跳表头、去重；支持多班级。
- **选学生**：名单列表 + 搜索（学号/姓名），点选进入拍摄。
- **拍照**：四角自动检测（可**手动拖拽**改角）→ warp 成 A4/300dpi 正立图 → 温和光照归一（保留 RGB 与红笔）。**端上不做质检**（画质由使用者把控，利于连拍提速）。
- **预览 + 重拍**：显示 **warp 后的"扫描件"效果**，满意才上传，不满意一键重拍。
- **上传**：局域网直传到 Nova 的 `POST {base}/ingest`（带 `page_no` 页号与 `client_id` 幂等键）。
- **自动下一位**：开关，传完自动跳名单下一人，或回名单手动选。
- **多页答卷**：Nova 在二维码里下发"每生页数"与每页名称；手机显示"第X/N张 · 试卷1反面"，名单页打 `✓n/N`，未拍满就点"下一位"会二次确认。
- **拍照页信息栏**：拍照页顶部显示软件名「Nova 拍照扫描」+ 一句功能简介 + 取景状态，相机预览位于其下（不再被顶部文字压住）。
- **查看/重拍已拍照片**：上传成功后在本机留一份**压缩预览图**；名单页长按学生 →「查看/重拍已拍照片」可放大查看每一页，再决定是否重拍（重传同页号，Nova 覆盖）。预览图为端上自用副本，**无需 Nova 配合**。
- **断网暂存 + 重传**：网络不通时把扫描件暂存本地，联网或手动"重传暂存答卷"补传。
- **连接自检**：一键探测 `/ping`，把"连接被拒绝 / 超时 / 地址无法解析"等翻译成排查提示。

**APK 关键文件**：
[MainActivity.kt](file:///g:/fxl/paizhao_saomiao/android/app/src/main/java/com/exam/scan/MainActivity.kt) ·
[CaptureViewModel.kt](file:///g:/fxl/paizhao_saomiao/android/app/src/main/java/com/exam/scan/capture/CaptureViewModel.kt) ·
[IngestClient.kt](file:///g:/fxl/paizhao_saomiao/android/app/src/main/java/com/exam/scan/upload/IngestClient.kt) ·
[Roster.kt](file:///g:/fxl/paizhao_saomiao/android/app/src/main/java/com/exam/scan/data/Roster.kt) ·
[LocalStore.kt](file:///g:/fxl/paizhao_saomiao/android/app/src/main/java/com/exam/scan/data/LocalStore.kt) ·
[NovaTarget.kt](file:///g:/fxl/paizhao_saomiao/android/app/src/main/java/com/exam/scan/data/NovaTarget.kt)

### 1.2 Nova 已有能力（可复用）

| 能力 | 位置 | 小考线怎么用 |
|---|---|---|
| OpenAI 兼容视觉判分 | [LlmClient.ChatWithImageAsync](file:///g:/Nova/src/Nova.Browser/LlmClient.cs#L268-L337) | 逐题判分 |
| 评分标准 | [RubricWindow](file:///g:/Nova/src/Nova.Browser/RubricWindow.xaml.cs) / `MarkingRubric` | 每题绑定评分标准 |
| 离线中文 OCR | [OcrHelper.cs](file:///g:/Nova/src/Nova.Browser/OcrHelper.cs) | 后续"锚点精修"用（本期暂不需要） |
| 判分记录列表 | `MarkingRecord` | 结果面板复用并扩展 |
| 本地 HTTP 服务 | [TvServer.cs](file:///g:/Nova/src/Nova.Browser/TvServer.cs) | `/ingest` 接收端的实现先例 |
| 授权/门禁 | 见 school-auth 计划 | 小考线同样纳入门禁 |

### 1.3 Nova 当前缺口

- **无图像处理依赖**（`csproj` 里没有 OpenCV）→ 需引入 **OpenCvSharp4**（见 §5）。
- **无"切割方案"概念**、无手机接收端点、无小考批次管理。

---

## 2. 总体架构与数据流

```
[手机 APK]                                  [Nova 电脑端]
 导入名单 → 选学生
 拍照(四角/warp/光照归一)                       新建一场小考
 预览确认 ──── 局域网直传 ────►  ① 接收 /ingest(存图 + 学生信息)
                                      │
                                      ▼
                                  ② 对齐到"切割方案"(配准:先只做四角对齐)
                                      │
                                      ▼
                                  ③ 按题切割 → 一题一图
                                      │
                                      ▼
                                  ④ 逐题送大模型判分(复用 LlmClient + Rubric)
                                      │
                                      ▼
                                  ⑤ 结果列表 → 导出成绩表
```

---

## 3. 手机 → Nova 接口契约（APK 已按此实现，Nova 需对齐）

### 3.1 连接二维码（Nova 生成，APK 扫）

Nova 在小考页显示二维码，内容为一段 JSON。**字段只增不改**——APK 用 `optString` 读取所需字段，多余字段自动忽略，因此**新增字段对老 APK 无害**（老 APK 仍只读 base/session/token 即可正常上传）。

```json
{
  "v": 1,
  "app": "nova-small-exam",
  "base": "http://192.168.1.10:8787",
  "port": 8787,
  "ingest": "/ingest",
  "session": "单元测试1-20261015_1942",
  "name": "单元测试1",
  "token": "临时口令",
  "createdAt": "2026-10-15 19:42",
  "server": "DESKTOP-5G70ERM",
  "questions": 80,
  "pages": 4,
  "pageLabels": ["试卷1正面", "试卷1反面", "试卷2正面", "试卷2反面"]
}
```

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `v` | int | ✅ | 载荷版本，当前 `1`（只增字段、不复用含义） |
| `app` | string | ✅ | 固定 `"nova-small-exam"`，供 APK 识别"这是 Nova 小考接收端" |
| `base` | string | ✅ | **Nova 局域网可达地址**（形如 `http://192.168.x.x:8787`，**不能是 localhost**）；末尾无 `/` |
| `port` | int | ✅ | 接收端口（正常 8787；被占用时可能随机，**一律以 base 为准**） |
| `ingest` | string | ✅ | 上传路径（当前固定 `/ingest`），即 `POST {base}{ingest}` |
| `session` | string | ✅ | 场次稳定标识（= 名称 + 创建时间）；上传时按原值回传 |
| `name` | string | ✅ | **场次 / 考试名称**（老师新建时填的，如「单元测试1」），供 APK 显示 |
| `token` | string | ⬜ | 可选口令；空串 = 本场次不校验。非空时上传需带 `Authorization: Bearer {token}` |
| `createdAt` | string | ⬜ | 场次创建时间，`yyyy-MM-dd HH:mm`（**仅用于展示**） |
| `server` | string | ⬜ | 电脑名（NETBIOS），便于确认连的是哪台机器 |
| `questions` | int | ⬜ | 该场次切割方案的题目数（未做方案时为 0；可用于显示"本次 80 题"） |
| `pages` | int | ⬜ | **每个学生应拍的页数**（0 = 未指定，APK 不校验）。全场统一，由老师在 Nova 场次级设定 |
| `pageLabels` | string[] | ⬜ | **每页名称**（长度应等于 `pages`，如 `["试卷1正面","试卷1反面"]`）。APK 拍照页显示"第2/4张 · 试卷1反面"，老师据此知道该拍哪面 |

> **APK 侧最小实现**：仍只读 `base`/`session`/`token` 即可正常工作；要展示考试名，加读 `name` 即可。
> 注意：APK 的 `NovaTarget.toJson()` 目前只写 `v/base/session/token`，**重启后新增字段会丢**；若要在连接页显示考试名，请让 `NovaTarget` 带上 `name` 并写入 `toJson()`。
> 二维码由 Nova 生成（QRCoder）。老师手机与电脑需在**同一 WiFi**。

### 3.2 上传接口

```
POST {base}/ingest      (multipart/form-data)
  file          = 扫描件.jpg          (warp + 光照归一后的正立 A4 图, 2480×3508, RGB)
  student_no    = 学号
  student_name  = 姓名
  session       = 场次
  page_no       = 第几页（1 起；一个学生的正反面/多张卷各一页）
  client_id     = 幂等键（同一张图重传时值不变；Nova 据此去重）
  quad          = 四角归一化坐标 JSON (可选, 供 Nova 参考)
Header: Authorization: Bearer {token}   (token 为空则不带)
```

`quad` 结构（APK 已按此发送）：

```json
{ "pts": [[x,y],[x,y],[x,y],[x,y]], "conf": 0.93, "user_adjusted": false }
```

`pts` 顺序：左上→右上→右下→左下，归一化 `[0,1]`。

**返回**：

```
成功: {"ok": true, "seq": 7}         // seq = 该场次内已接收份数(可选)
失败: {"ok": false, "error": "..."}  // 非 2xx 也会被 APK 当作失败
```

> APK 对失败的处理：**留在确认页可重试，不丢图**。因此 Nova 端返回要明确（不要静默吞错）。

**联调自测**（电脑上模拟手机）：

```bash
curl -X POST "http://127.0.0.1:8787/ingest" \
  -H "Authorization: Bearer 临时口令" \
  -F "file=@scan.jpg;type=image/jpeg" \
  -F "student_no=20230101" -F "student_name=张三" \
  -F "session=三班数学-第3单元" \
  -F "page_no=1" -F "client_id=demo-0001"
```

### 3.3 多页支持（本轮新增，Nova 待实现）

**背景**：一张试卷有正反面；若一次考两张卷则有四面（2n 面）。所以"一个学生多张照片"是常态，最常见是每生 4 张。

**三点已定（2026-10-15）**：

1. **每生页数全场统一**，由 Nova 在**场次级**设定（含"试卷张数 × 2"快捷换算）
2. Nova **下发每页名称**（`pageLabels`），手机显示"第2/4张 · 试卷1反面"，老师据此知道该拍哪面
3. 手机支持**重拍指定页**，Nova 按 `(学号, 页号)` **覆盖**

**Nova 侧待办**：

| 优先级 | 事项 | 说明 |
|---|---|---|
| P0 | 方案模型支持多页 | `ExamPlan` 从"一张模板 + 一组题框"扩成 `Pages: List<ExamPage>{ Index, Name, TemplateImage, Questions }`；**旧方案**（题框挂在 ExamPlan 上）按"第 1 页"读取，保证已做的方案不作废 |
| P0 | 二维码下发 `pages`/`pageLabels` | 见 §3.1；`BuildQrPayload` 增加这两字段 |
| P0 | 接收 `page_no` | `HandleIngest` 解析并存入 `ReceivedPaper.PageNo`（目前只取 student_no/student_name/quad） |
| P0 | 接收 `client_id` 幂等去重 | 维护 `client_id → seq`；重复到达返回原 seq、**不落盘、不新增**（断网补传不产生重复答卷的前提） |
| P0 | 按页切题 | 第 p 张照片用**第 p 页**的模板与题框；判分/导出按学生合并多页，题号跨页唯一 |
| P1 | 列表按学生聚合 | 显示 `4/4 完整` / `3/4 缺第4页`；缺考显示"未交" |
| P1 | `(学号, 页号)` 覆盖 | 重拍某页重传同页号时**覆盖**旧图，而非新增一份 |
| P1 | 文件命名带页号 | `{seq}_{学号}_{姓名}_p{页号}.jpg`（现为 `{seq}_{学号}_{姓名}.jpg`） |
| P2 | `/ping` 带场次信息 | 返回 `{"ok":true,"name":"单元测试1","count":12}`，手机自检页可显示"已连上：单元测试1（已收 12 份）" |
| P2 | `GET /papers?session=` | 返回已收列表（学号/姓名/页号/时间），供手机端"上传记录"与电脑对账 |

> ✅ **2026-10-15：上表 P0 五项已在 Nova 侧落地**（详见文末变更记录）；P1 / P2 待做。

**注意**：

- **页序 = 拍摄顺序**：老师按 1→2→3→4 拍，第 p 张就对到第 p 页；所以 Nova 必须让老师把页序排好并命名。
- **中途改页数**后，已扫码的手机不会同步；建议 Nova 改页数后提示"请让手机重新扫码"。

---

## 4. Nova 端要做的事（模块清单）

| 模块 | 说明 | 复用 / 新建 |
|---|---|---|
| ① 场次管理 | 新建"一场小考"：名称、日期、用哪套切割方案、学生范围 | 新建 |
| ② 切割方案制作 | 打开一张**空白卷/答题卡**图，鼠标框选每道题 → 题目清单（题号/满分/评分标准/bbox） | 新建（可视化框选） |
| ③ 接收端 `/ingest` | 局域网 HTTP，收图 + 学生信息，落盘到该场次 | 新建（参考 `TvServer`） |
| ④ 配准 | 把收到的图对齐到切割方案（**本期先只做四角对齐**） | 新建（OpenCvSharp） |
| ⑤ 按题切割 | 按方案 bbox 切成"一题一图" | 新建（OpenCvSharp） |
| ⑥ 逐题判分 | 每题送 `LlmClient`，带该题评分标准 | 复用（改为逐题） |
| ⑦ 结果面板 | 每份卷：每题得分 + 总分 + 理由 | 复用/扩展 `MarkingRecord` |
| ⑧ 导出成绩表 | CSV（Excel 可打开）；行=学生，列=题号 + 总分 | 新建 |
| ⑨ 门禁 | 与小考线入口同策略（登录 + 授权 feature） | 复用 school-auth |

> **多页（本轮新增，见 §3.3）**：② 切割方案从"单页"扩为**多页**（每页独立模板 + 题框）；③ 接收端解析 `page_no`/`client_id`，并按 `(学号,页号)` 覆盖；⑦ 结果面板按学生**聚合多页**。

### 切割方案数据（建议格式）

一场小考一份方案，**含多页**（当前 Nova 代码为单页，需按此扩展）；建议 JSON：

```jsonc
{
  "session": "三班数学-第3单元",
  "paper_size": [2480, 3508],          // 归一化基准(A4/300dpi)
  "pages": [
    {
      "index": 1,
      "name": "试卷1正面",              // 下发给手机显示（pageLabels）
      "template": "plan/p1.jpg",       // 该页空白卷底图(相对场次目录)
      "questions": [
        {
          "qid": "Q19",
          "no": "19",                       // 题号(展示用，跨页唯一)
          "max_score": 12,
          "rubric_id": "rubric_math_q19",   // 指向 RubricWindow 里的评分标准
          "bbox": [0.06, 0.40, 0.94, 0.62]  // 归一化 [x1,y1,x2,y2]
        }
      ]
    },
    { "index": 2, "name": "试卷1反面", "template": "plan/p2.jpg", "questions": [] }
  ]
}
```

> bbox 一律**归一化**存储（`[0,1]`，原点左上），与图像分辨率解耦。
> **兼容旧方案**：若只有 `questions`（无 `pages`），按"第 1 页"读取。

---

## 5. 配准与切割的技术选型

**结论：用 OpenCvSharp4 在 Nova 内实现（不引入外部进程）。**

- 依赖：`OpenCvSharp4` + `OpenCvSharp4.runtime.win`（NuGet）。
- 本期**只做四角对齐**（透视 warp）：老师拍的照片已经过手机端 warp，Nova 再用四角对齐做一次"落到方案坐标系"的校正。
- **不做** OCR 锚点 TPS 精修（那是治卷曲的进阶手段，本期不做）。
- 现有 Python 服务端 `g:\fxl\paizhao_saomiao\server` 是**参考实现**：
  - 几何蓝本：`pipeline/rectify.py`、`pipeline/register.py`、`pipeline/crop.py`；
  - **其 163 个单测当"移植对照表"**——C# 每写一块，照同样的输入/断言验证一遍，避免重写悄悄跑偏。

---

## 6. 关键设计决策（已定，不再反复）

| 项 | 决策 |
|---|---|
| 小考线输入 | 手机拍照（手机=扫描仪），老师自己拍 |
| 与智学网关系 | **并存**；大考用智学网，小考用手机线；共用判分内核 |
| 学生身份 | **拍前选学生**（名单：学号 + 姓名） |
| 名单格式 | txt / CSV（APK 已支持；Excel 由老师在电脑另存为 CSV） |
| 判分粒度 | **逐题**（模仿智学网按题切割） |
| 配准精度 | 本期**只做四角对齐** |
| 传输方式 | **局域网直传**，扫码连接 |
| 结果 | 列表 + 导出成绩表 |
| APK 上传目标 | Nova 的 `/ingest`（原 Python 服务端契约已弃用） |
| **每生页数** | **全场统一**，Nova 场次级设定；二维码下发 `pages`（0 = 不校验） |
| **页序** | **= 拍摄顺序**（第 1 张 = 第 1 页…）；Nova 下发 `pageLabels`，手机显示"第X/N张 · 页名" |
| **重拍某页** | 手机可重拍指定页；Nova 按 `(学号, 页号)` **覆盖** |
| **断网重传** | 手机本地暂存、联网补传；Nova 按 `client_id` **幂等去重** |

---

## 7. 分阶段实施（建议先证明几何，再谈判分）

| 阶段 | 内容 | 验收 |
|---|---|---|
| **P1 接收端** | `/ingest` 接收 + 落盘 + 返回 `{ok,seq}`；Nova 显示二维码 | 手机扫码→拍照→上传，电脑收到图与学生信息 |
| **P2 切割方案** | 空白卷可视化框选 → 存 JSON 方案 | 能框出每题并存取方案 |
| **P3 配准+切割** | OpenCvSharp 四角对齐 → 按 bbox 切图；**先不判分**，人工看切图准不准 | 切出的题目图位置正确 |
| **P4 判分** | 接 `LlmClient` 逐题判分（复用 Rubric） | 每题得分与理由正确落库 |
| **P5 结果与导出** | 结果列表 + CSV 成绩表 | 导出可直接登记的成绩表 |
| **P6 打磨** | 场次管理、断点续传、门禁、异常提示 | 完整走一遍一个班 |
| **P7 多页** | 方案多页化（每页独立模板+题框）+ 二维码下发 `pages`/`pageLabels` + 接收 `page_no`/`client_id` + 按页切题/聚合 | 一个学生 4 张（两张卷正反面）各自切题，成绩合并为一份 |

> 建议 P1–P3 先跑通"几何链路"，确认手机拍出来的扫描件 + 四角对齐足够准，再接 P4 判分。

---

## 8. 风险与未决项

**风险**
1. **手机拍出的"扫描件"质量**决定一切：歪得厉害/光线差时，四角对齐后可能仍变形。需拿真实卷子实测（决定是否要加更强的配准）。
2. **局域网可达性**：Nova 的 `base` 必须是局域网 IP；防火墙需放行端口；手机与电脑必须同一网段。
3. **几何重写风险**：C# 重写配准/切割无现成测试，需按 §5 用 Python 单测做对照。

**未决（实现时定）**
1. 端口号 / token 生成与失效策略。
2. `session` 的生成规则与唯一性保证。
3. 成绩表导出格式（CSV 先做；Excel 待定）。
4. ~~多页答卷是否支持~~ → **已定（2026-10-15）**：**支持多页**，每页各自一套模板与题框（见 §3.3）；每生页数全场统一、由二维码下发。
5. 切割方案与"哪些学生用哪套方案"的绑定关系（一个班一套，还是按学生组）。
6. 是否允许"未选学生就拍照"（当前 APK：必须先选学生）。

---

## 9. 常见故障排查（实战）

**症状**：手机浏览器打不开 `http://<base>/`，或 APK 提示「上传失败 / 被拒绝」，接收端日志无「收到答卷」。

**排查顺序**

1. **地址对不对（最常见）**：要连的是**电脑**的 IP，不是**手机自己**的 IP。
   - 手机连自己必然「**拒绝**」（手机上并没开这个服务）。
   - 电脑 IP 一律以**小考窗口 / 二维码里显示的 `base`** 为准，别手输。
   - 手机上查自己的 IP：安卓「设置 → WLAN → 点当前网络 → IP 地址」；iOS「设置 → 无线局域网 → ⓘ → IP 地址」。若和你要连的地址一样，就是连错了。
2. **同一局域网**：手机 WiFi 与电脑必须同网段。
   - 不同网段 → 让手机连到电脑所在网段的那个路由器的 WiFi。
3. **第三方安全软件**：火绒 / 360 等的「网络入侵拦截 / 联网控制」可能**主动拒绝（RST）**局域网入站连接，手机浏览器表现为「**拒绝了我们的连接请求**」。
   - 处理：把 `nova.exe` 加入信任区 / 联网控制设为「允许」，或临时关闭「网络入侵拦截」。
   - 注意：**关闭托盘图标 ≠ 停止防护**——`HipsDaemon` 等是驱动级服务，必须在软件内真正放行或退出。
4. **Windows 防火墙**：需放行 `nova.exe`（或端口 8787）入站。系统防火墙默认是「丢包」（表现为手机**超时**）；若手机是「**拒绝**」，多为第 1/3 条。
5. **未开启场次**：小考窗口未建/未选场次时，`/ingest` 返回 409，APK 提示「被拒绝：Nova 未开启接收」。
6. **口令不符**：场次设了口令但 APK 未带对，返回 401，APK 提示「被拒绝：口令不正确」。

**快速判定**

| 手机现象 | 多半原因 |
|---|---|
| 浏览器/APK「拒绝」，且地址是手机自己的 IP | **连错了地址**（应连电脑 IP） |
| 浏览器超时、一直转圈 | Windows 防火墙未放行 / 不在同一网络 |
| 浏览器「拒绝了连接请求」（地址正确时） | 第三方安全软件（火绒等）拦截入站 |
| APK「被拒绝：Nova 未开启接收」 | 小考窗口没开或没选场次 |
| APK「被拒绝：口令不正确」 | 口令不匹配 |

**日志**：`<DataRoot>\small-exam.log`（便携安装=安装目录下 `data\`；否则 `%LOCALAPPDATA%\Nova`）。当前仅记录成功接收；**被拒请求不写日志**，排查时以手机端提示为准。

**实测记录**

- 2026-10-15：手机报 `ERR_CONNECTION_REFUSED`、APK 上传失败。**根因是地址填错**——访问了 `192.168.3.8`（**手机自己**的 IP），改成电脑 IP `192.168.3.2` 后立即连通。教训：**连自己必然「拒绝」；电脑 IP 以二维码 `base` 为准**。
- 同期火绒 `HipsDaemon` 在运行，但**本次未确定**其是否参与拦截。第三方安全软件拦截入站仍是同类故障的高频原因，保留为排查项（见上第 3 条）。

---

## 10. 参考与相关文件

| 内容 | 位置 |
|---|---|
| 手机 APK 工程 | `g:\fxl\paizhao_saomiao\android` |
| APK 上传实现（协议源头） | [IngestClient.kt](file:///g:/fxl/paizhao_saomiao/android/app/src/main/java/com/exam/scan/upload/IngestClient.kt) |
| APK 连接信息格式 | [NovaTarget.kt](file:///g:/fxl/paizhao_saomiao/android/app/src/main/java/com/exam/scan/data/NovaTarget.kt) |
| 名单解析规则 | [Roster.kt](file:///g:/fxl/paizhao_saomiao/android/app/src/main/java/com/exam/scan/data/Roster.kt) |
| Python 参考实现（几何） | `g:\fxl\paizhao_saomiao\server\app\pipeline\{register,rectify,crop}.py` |
| Python 单测（移植对照） | `g:\fxl\paizhao_saomiao\server\tests` |
| Nova 判分能力 | [LlmClient.cs](file:///g:/Nova/src/Nova.Browser/LlmClient.cs) · [RubricWindow.xaml.cs](file:///g:/Nova/src/Nova.Browser/RubricWindow.xaml.cs) |
| Nova 本地 HTTP 先例 | [TvServer.cs](file:///g:/Nova/src/Nova.Browser/TvServer.cs) |
| 智学网大考线（保持不动） | [AutoMarkingService.cs](file:///g:/Nova/src/Nova.Browser/AutoMarkingService.cs) |

---

> 变更记录：
> - 2026-10-14 初稿：小考线方案定稿（手机端已完成，Nova 端待实施）。
> - 2026-10-14 实施：Nova 端 P1–P5 落地。
>   - P1 接收端：`SmallExamServer`（监听局域网 `POST /ingest`，multipart + 口令校验）、场次窗口 [SmallExamWindow.xaml](file:///g:/Nova/src/Nova.Browser/SmallExam/SmallExamWindow.xaml)、QRCoder 二维码、工具栏入口。
>   - P2 切割方案：[ExamPlanWindow.xaml](file:///g:/Nova/src/Nova.Browser/SmallExam/ExamPlanWindow.xaml) 在空白卷上框选逐题 → 归一化 bbox + 题号/满分/评分标准。
>   - P3 配准切割：[SmallExamProcessor.cs](file:///g:/Nova/src/Nova.Browser/SmallExam/SmallExamProcessor.cs)（OpenCvSharp4 四角对齐 → 按 bbox 切题），[CropPreviewWindow.xaml](file:///g:/Nova/src/Nova.Browser/SmallExam/CropPreviewWindow.xaml) 肉眼核对切图。
>   - P4 判分：[SmallExamGrader.cs](file:///g:/Nova/src/Nova.Browser/SmallExam/SmallExamGrader.cs) 逐题送 LlmClient（复用评分标准与解析器）。
>   - P5 结果/导出：结果列表 + CSV 成绩表（行=学生，列=题号+总分）。
>   - 存储：`%DataRoot%\small-exam\sessions.json` + 每场次目录（papers/plan/crops）。依赖新增 `QRCoder`、`OpenCvSharp4(.runtime.win)`。
> - 2026-10-15 修复：`POST /ingest` 解析 multipart `boundary` 时只认带引号写法（`boundary="..."`），而 APK 用的 OkHttp 发的是**不带引号**的 `boundary=xxx`，导致取不到 boundary、返回 400「缺少 boundary」。已在 `SmallExamServer.ExtractParam` 兼容不带引号写法。
> - 2026-10-15 扩展扫码载荷：`SmallExamServer.BuildQrPayload` 在原有 `v/base/session/token` 上**只增不改**地补充 `app/port/ingest/name/createdAt/server/questions`（其中 `name` = 考试/场次名称）。老 APK 忽略多余字段即可正常工作；契约详见 §3.1。
> - 2026-10-15 手机端补齐体验：[1] 取消端上画质质检（提速）；[2] 一个学生支持**多页**（正反面/多张卷）；[3] 手机端**上传记录**（名单页 `✓n/N`）；[4] **断网暂存 + 重传**（本地落盘，联网/手动补传）；[5] **连接自检**（`/ping`）。上传新增 `page_no`（页号）与 `client_id`（幂等键）两项表单字段。
> - 2026-10-15 多页支持定稿（§3.3，**Nova 侧待实现**）：每生页数**全场统一**、由 Nova 场次级设定并经二维码下发（`pages` + `pageLabels`）；`ExamPlan` 扩为**多页**（每页独立模板与题框）；接收端解析 `page_no`、按 `client_id` 幂等去重、按 `(学号,页号)` 覆盖（配合手机端"重拍指定页"）。
> - 2026-10-15 **Nova 侧 P0（多页）落地**：
>   - **方案多页化**：新增 `ExamPage`，`ExamPlan` 改为 `Pages: List<ExamPage>`（每页独立模板 + 基准分辨率 + 题框）；旧单页方案由 `ExamPlan.NormalizePages()` 折叠为第 1 页（加载时自动迁移，已做方案不作废）。
>   - **二维码下发**：`BuildQrPayload` 增加 `pages`（= 方案页数）与 `pageLabels`（每页名）；`questions` 改为跨页合计。
>   - **接收端**：`HandleIngest` 解析 `page_no`/`client_id`；`client_id` **幂等**（重复到达返回原 seq、不落盘、不新增）；按 `(学号,页号)` **覆盖**（重拍同页重传就地替换，不新增）；`ReceivedPaper` 增加 `PageNo`/`ClientId`；图片文件名带页号（`{seq}_{学号}_{姓名}_p{页号}.jpg`）。
>   - **按页切题/判分**：`SmallExamProcessor.ProcessPaper` 与 `SmallExamGrader.GradePaperAsync` 取 `PageAt(paper.PageNo)` 的模板与题框。
>   - **方案窗口**：新增「方案页」下拉 + ＋新增页 / 删除本页 / 页名（[ExamPlanWindow.xaml](file:///g:/Nova/src/Nova.Browser/SmallExam/ExamPlanWindow.xaml)）。
>   - **主窗口**：列表加「页」列；导出成绩表**按学生合并多页**（题号跨页唯一、总分求和、新增"页数"列）。
> - 2026-10-15 修三处「派生值没跟着源刷新」的问题（随 1.0.7）：
>   - **保存方案后二维码不刷新**：`PlanButton_Click` 保存后补调 `RefreshQr()`；否则二维码里 `pages` 还是旧值（0），手机端会一直不限制张数。
>   - **判分后「得分 / 明细」列不刷新**：`ReceivedPaper.Score` / `Reason` 原为普通属性、判分时直接赋值不发通知，导致列表两列一直是 0 / 空。已改为带通知属性（`Reason` 变更联动 `DetailText`）。
>   - **网络变化后二维码地址不刷新**：`SmallExamWindow` 订阅 `NetworkAddressChanged`，IP 变化时用 `SmallExamServer.RefreshAddress()` 重探并刷新二维码（监听绑 `IPAddress.Any`，无需重启服务）。
> - 2026-10-15 手机端（APK）本轮三改（**纯端上，Nova 无需改动**）：
>   - **修复「重拍拍不出照片」**：拍照页原本「`已拍页数 ≥ 应拍页数` 即拦截」的规则在**重拍模式**下同样生效 —— 而重拍的对象恰恰是已拍满的学生，于是按下「拍照」只弹「已拍满」、永远拍不出新照片。已改为重拍模式跳过该拦截（`MainActivity.onCaptureClicked` 判 `!repaging`）。
>   - **拍照页顶部信息栏**：顶部显示「Nova 拍照扫描」+ 一句功能简介 + 取景状态，相机预览下移，消除顶部文字与预览重叠；拍照页的「返回名单 / 页面名」并入信息栏（其余页维持原样）。
>   - **本机留存已上传预览图**：新增 `PreviewStore`（`filesDir/previews/{场次}/…`，最长边 1200 压缩），上传成功即保存；名单页长按学生 →「查看/重拍已拍照片」弹缩略图列表，可放大查看、就地重拍。文件按 `场次+学号+姓名+页号` 命名，重拍覆盖同名文件；无需新增 Nova 接口。
> - 2026-10-15 修复「重拍后 Nova 图片不更新」（Nova 端三处）：
>   - **根因**：重拍走「同 `(学号,页号)` 覆盖」分支，**复用原 `Seq`**，于是扫描件与切片文件名、路径都**不变**；WPF 的 `BitmapImage` 默认按 URI 命中图片缓存，同一路径再次加载仍显示旧图；同时旧的 `crops/q{seq}` 也没被清掉。
>   - **`SmallExamStore.ClearCrops(sessionId, seq)`**：删除该份卷的旧切片目录 `crops/q{seq}`（重拍覆盖后旧切片作废，避免"核对切图/判分"继续用旧图）。
>   - **`SmallExamServer` 覆盖分支**：`session.Papers[index] = paper` 前调用 `ClearCrops(session.Id, seq)`；替换为**全新 `ReceivedPaper`** 对象（`Score/Reason/ItemsText/ScoresByQuestion/Stage` 自然复位），旧判分结果一并作废。
>   - **`CropPreviewWindow.LoadImage`**：加 `BitmapCreateOptions.IgnoreImageCache`（配 `CacheOption = OnLoad` + `Freeze`），绕过 WPF 按 URI 的图片缓存，同名覆盖后也能读到新切片。
>   - 复核：Nova 端展示上传件/切片的 WPF 入口**只有** `CropPreviewWindow`（`ExamPlanWindow` 显示的是方案底图、`QrImage` 来自内存流），其余读图走 OpenCvSharp 直接从磁盘读，无同类缓存隐患。
> - 2026-10-16 修「方正的扫描件到电脑端变成透视图/被放大」（随 1.1.3）：
>   - **现象**：手机上传的扫描件（契约里已是 warp+光照归一的正立 A4，实测 2480×3508、宽高比 0.707）在「制作切割方案」里当选作底图后，显示成整体放大且歪斜的梯形。
>   - **根因**：Nova 侧对**已经矫正过的 A4** 又跑了一遍「检测纸张四角 → 透视 warp」（`SmallExamPaperDetect.Rectify` → `Align` → 方案底图 `SetTemplateFromFile`）。二次矫正把「画幅本身」当「照片里的纸」重新取角，一旦取到纸张内部的印刷边框，就把内框拉伸到整幅 A4 → 放大 + 梯形失真。与 U²-Net 无关；U²-Net 只是让这种误取更容易发生（原启发式在满幅 A4 上多会判失败）。
>   - **修复**：`Rectify` 先判「画幅是否已是 A4 版式」（宽高比 0.707±0.02）。命中则**只缩放、不做透视矫正**（手机件正好等于目标尺寸，即原样拷贝）。相机原片的画幅来自传感器（4:3≈0.75 / 3:2≈0.667 / 16:9≈0.56 / 5:4=0.80），不会命中，仍走原来的检测+矫正，故对真·照片零影响。`tests/CutRegression` 26/26 检出不变。
> - 2026-10-16 修「保存方案后二维码不刷新」回归（随 1.1.3）：
>   - **根因**：二维码只在 `PlanButton_Click` 里 `win.ShowDialog() == true`（即点过「保存方案」）时才刷新。老师设好方案页数/底图后若未走完保存（窗口还开着、或直点 X），二维码里 `pages` 仍是旧值 0，手机端一直不限张数。现场会话的 `sessions.json` 停在改方案之前即可复现。
>   - **实时刷新**：`ExamPlanWindow` 新增 `onPlanChanged` 回调，小考窗口传入 `RefreshQr`；**加页/删页即刻**刷新二维码。窗口关闭后**无论是否保存**也刷新一次（方案是就地修改的）。
>   - **可核对**：二维码下方直接显示「每人需拍 N 张（方案 N 页）」，0 页时提示「尚未制作切割方案，手机暂不限张数」，老师一眼可确认二维码是否带上了页数。
>   - **注意（APK 侧）**：APK 的 `NovaTarget.toJson()` 只持久化 `v/base/session/token`，**`pages` 不会被记住**；改动页数后需让手机**重新扫码**，不能复用 App 里记住的旧连接。
> - 2026-10-16 修「扫描件底色发粉/发红」（随 1.1.3）：
>   - **定位**：像素实测——手机上传件纸面 R=215 G=196 B=210（R−G≈+20，粉红底），Nova 底图 217/198/213（一致）；相机原片则是 R≈G、B−G≈+25（偏蓝）。即 Nova 接收是**原样落盘**、未改色，粉底来自手机上传文件本身；且"原片偏蓝 → 上传后偏红"很像手机端「光照归一」的 R/B 通道次序问题（APK 侧根因，另行排查）。
>   - **Nova 侧兜底**：`SmallExamPaperDetect.ApplyWhiteBalance`——按纸面高光做白平衡（取最亮 15% 像素作纸面参考，把三通道拉到同一水平）。**保守**：只做通道增益、不改曝光/饱和度/对比度；本来就中性的图**整体跳过、一个像素不改**；增益限幅 ±30%；纸面参考不足（整幅过暗/大面积彩色）直接放弃；异常一律吞掉用原图。设 `NOVA_PAPER_WB=0` 可关闭。出口在 `Rectify` 统一施加，故扫描件与方案底图底色一致。
>   - 留档：原始上传件（`papers/*.jpg`）**不做任何改动**，白平衡只作用于显示/切题用的对齐结果，证据链不受影响。
> - 2026-10-16 数据与协同四件套（Nova + APK 同步改）：
>   - **存储改造**：旧版所有场次挤在一个 `sessions.json`（写坏即全丢）→ 改为 `small-exam/index.json`（只有 id 列表）+ `{场次Id}/session.json`（一场次一文件），原子写（.tmp + 改名）。首次启动自动迁移，旧文件改名为 `sessions.json.bak` **保留不删**；索引丢失时按目录兜底找回。回归：`tests/AnswerKeyParse` 的「存储迁移」6 项。
>   - **归档元数据**：场次新增 科目/班级/学期/考试日期（改完即存），列表里以「名称［学期 · 科目 · 班级 · 日期］」显示，便于日后检索。
>   - **整场次归档**：小考窗口「导出归档…」→ zip（成绩表.csv + 场次存档.json + papers/plan/crops/批改）。成绩 CSV 与归档共用同一生成逻辑（`SmallExamExport.BuildGradesCsv`）。
>   - **单份删除/重传**：列表选中后「删除该份…」→ 删原图 + 切图 + 判分结果，手机可重拍重传；顺带修了 Seq 分配（原为「份数+1」，删过之后再传会与仍存在的更大序号**撞号**，改为「现有最大+1」）。
>   - **学生名册**：小考窗口「学生名册…」（一行一个：学号 姓名，可直接从 Excel 粘）→ 自动对账：缺交 / 页数不齐 / 不在名册 / 姓名不符，摘要显示在答卷列表头（齐全绿、有问题橙红）。名册只是对账用，不参与判分；未设名册一律跳过。回归：`tests/AnswerKeyParse` 的「名册核对」7 项。
>   - **新增接口 `GET /session`**（名册下发 + 页数刷新，口令规则同 `/ingest`）：
>     `{"ok":true,"v":1,"app":"nova-small-exam","session":"…","name":"…","questions":22,"pages":2,"pageLabels":["…"],"roster":[{"no":"1","name":"张三"}]}`
>     - APK 侧：`IngestClient.fetchSession()`；扫码后/冷启动/点「从 Nova 拉取名单」时拉取。**页数与页名以 Nova 为准**，因此**老师改完页数后手机不必重新扫码**（解决「APK 不记 pages」的老问题）；名册只在老师主动点按钮时替换本地名单，避免覆盖手机上整理的名单。
>   - **判分不再重复看已判过的**：「开始判分」只判 `Stage != 已判分` 的份（未判/失败/跳过的都算待判，失败与跳过等于自动重试）；全部已判完时弹一句问「要全部重阅吗」（改过方案/满分就该重阅，否则保留的是旧方案的分数）。新增「重阅该份…」（列表选中的那一份，覆盖原分）与「全部重阅…」（本场全部，二次确认）。判分逻辑抽成 `GradePapersAsync(papers, verb, note)` 三个入口共用；`UpdateStatus(keepStatusText)` 避免收尾时把刚写好的判分结果覆盖掉；状态栏常驻显示「已判分 N 份（待判 M 份）」。
>   - **新手不再望而生畏（小考窗口布局）**：原来 14 个按钮同权平铺。改为「流水线」式——底部动作条左侧是 5 步进度条（①建场次 ②切割方案 ③手机收卷 ④判分 ⑤成绩归档，当前步高亮），右侧只有**一个蓝色主按钮**（文案随阶段变：新建场次 → 制作切割方案 → 调整切割方案 → 开始判分（待判 N 份）→ 导出成绩表）加一个「更多 ▾」；其余功能（重新切割试卷 / 这一份重判 / 全部重判 / 导出归档 / 批改图 / 删除该份 / 删除场次 / 管理模型 / 学生名册）按阶段增量收进「更多」。场次信息（科目/班级/学期/日期）折成一行「归档信息：… ▸ 编辑」；左侧扫码区可收起（进入判分阶段后自动收起，把宽度让给列表），收起后列表头上出现「显示扫码 ▸」；「配准并切割」改名「重新切割试卷」、「重阅」统一为「重判」。答卷列表把「学生（学号）」拆成**学号 / 姓名两列**（原先 `柏熠（1）` 里的数字没人看得懂是学号），并统一 `WhoText` 为「姓名（学号 x）」；姓名不符的提示改成「学号1：名册是「陈安琪」，收到的却是「柏熠」」；名册摘要悬停可看谁缺交/谁不符。
>   - **批改图**：小考窗口「批改图…」→ 逐份生成 `{场次目录}\批改\学号_姓名_第N页_批改.png`：每题框描边（绿满/橙部分/红零/灰未判）+ 框左上角标注条「12题 3/4分 参考答案：A」。用 WPF 绘图（系统字体）而非 OpenCV 画字，中文与公式符号原样呈现；对齐走与切题同一套 `Rectify`（含白平衡），保证框不会画偏。
> - 2026-10-16 **P1 班级库（多班同考）落地**（Nova 端；APK 侧见 §P2）：
>   - **问题**：原来「班级」只是场次上的一个文本框、名册直接挂在场次（`SmallExamSession.Roster`）。多班同时考试时，每建一个场次都要重录一遍名册；且场次之间毫无关联，"2605 这个班的历史成绩"无从检索。
>   - **班级库（独立于场次，长期维护）**：新增 `ClassRoster`（班名 + 学期 + 名册）与 `small-exam/classes.json`（沿用「先写 .tmp 再改名」的原子写）。老师在这里录一次，之后每场考试勾选参加的班级即可。
>   - **场次选班 + 名册快照**：`SmallExamSession` 改为 `Classes: List<SessionClass>`（**快照**：建/改选班级时从班级库拷一份名册过来）。之后老师往班级库加人、改班名，都**不会**改动已考过的场次 —— 历史成绩永远对得上。`AllStudents`（各班合并）取代原 `Roster` 作为对账/切题/判分的唯一学生源；`ClassNames`、`ClassOf(paper)` 供成绩表与按班检索。
>   - **旧数据自动迁移**：老场次的扁平 `Roster` 在加载时自动（幂等）迁成「班级库建同名班（库里已有同名则只补空名册）+ 场次写快照 + 清空旧字段」，并落盘一次。老班名取场次的「班级」字段，为空则退用场次名。回归：`tests/AnswerKeyParse` 的「名册迁移」5 项。
>   - **按班对账**：`SmallExamRoster.Check` 逐班比对；**一场多班时**缺交/缺页/姓名不符每条前缀 `[班名]`（单班保持干净）。`Unknown`（名册外）逻辑不变。
>   - **学号跨班重复的正确处理**：多班同考时各班学号都从 1 开始，只靠学号会把 A 班 1 号认成 B 班 1 号。故 `ReceivedPaper` 新增 `ClassId`/`ClassName`（APK 选班后随 `/ingest` 上报，表单字段 `class_id`/`class_name`），`SmallExamRoster.InClass` 先比班级再比学号；没报班级（老客户端/单班考试）自动退化为只看学号姓名。接收端「同 `(学号,页号)` 覆盖」也一并加上班级判定（`SameClass`）。
>   - **成绩表加「班级」列**：`SmallExamExport.BuildGradesCsv` 在 学号/姓名 之后插入「班级」（由 `session.ClassOf(paper)` 反查）；答卷列表也加了「班级」列，`WhoText` 在带班时前缀班名。
>   - **界面**：新增 [ClassRosterWindow.xaml](file:///g:/Nova/src/Nova.Browser/SmallExam/ClassRosterWindow.xaml)（左：班级库 + 勾选本次参加；右：改班名/学期/名册，一行一个可从 Excel 粘）；小考窗口列表头的「学生名册…」改为「班级与名册…」，确定后给本场次写快照，并把归档信息里的「班级」同步为所选班名。
>   - **`GET /session` 扩展**：在打平的 `roster` 之外增加 `classes:[{id,name,students:[{no,name}]}]`（只增不改，老 APK 忽略即可）。
> - 2026-10-17 **「班级」入口与录入智能化**（随 1.1.7；起因：新建场次后找不到班级入口）：
>   - **班级改成勾选式下拉**：归档信息里的「班级」文本框换成 `Button + Popup(StaysOpen=False) + ListBox(SelectionMode=Multiple)`——点开就是班级库列表，**点一行即选中/取消**（可多选），底部「管理班级与名册…」开 [ClassRosterWindow](file:///g:/Nova/src/Nova.Browser/SmallExam/ClassRosterWindow.xaml) 建班/改名单。勾选即写入本场次名册快照并落盘，按钮上显示 `2605、2607`。
>     - 踩坑留档：一开始用 `ToggleButton.IsChecked ⇄ Popup.IsOpen` 双向绑定，出现「点一下收起又被自己的 Click 重新打开」的经典毛病；改为普通 `Button` + `Popup`，并用 `Popup.Closed` 时间窗（400ms）挡掉同一次按下造成的重复打开。
>   - **归档信息"该出现时就出现"**：新建/切到「还没填归档信息」或「还没选班级」的场次时**自动展开**（新建后光标直接落在「班级」上）；填全了仍折成一行，保持清爽。
>   - **科目/学期改成可编辑下拉**：候选 = 历史场次里用过的（排前）+ 内置常用科目 / 按当天推算的最近 4 个学期（9 月–次年 1 月为第 1 学期，2–8 月为第 2 学期，如现在 → `2026-2027-1`）；也能直接敲自定义值。自带 `InputCombo` 模板是为了压住系统主题的浅色底（否则深色主题下弹出的列表是白底浅字，看不见）；顺带给 `SessionPicker` 补上 `ItemContainerStyle`。
>   - **考试日期默认今天**；**场次名称留空也能建**（名称框空着时自动填建议名「科目 MMdd」，老师一打字就不再覆盖；真留空则用建议名建）。
>   - **新建场次沿用上一场次的科目/学期**（多数老师连续几次都是同一科、同一学期）；**班级不继承**——每次考试的参加班级要重新勾，免得把上一场的名单误当本场。
> - 2026-10-17 **「班级与名册」拆开职责**（随 1.1.8；起因：改名单时被左边的勾选框绕晕）：
>   - **问题**：这个窗口原来同时干两件事——①班级库维护（建班/改名册，长期的事）②本场考试选哪些班（左边列表的勾，只对这一场有效）。两件事挤在一个列表里，勾选框就成了噪音（"我到底在改什么"）。
>   - **拆开**：窗口**只做班级库维护**——左边去掉勾选框，点谁就编辑谁（高亮 = 正在编辑这个班），右下角按钮由「确定（用选中的班级）」改为「关闭」；窗口顶部一句指路「要改本次参加哪些班，请关掉本窗口，在主窗口的『班级』下拉里勾」。
>   - "本次考试参加哪些班" **只在主窗口的「班级」下拉里勾**（那里本来就是勾选式，位置就在新建场次旁边）。建班流程因此变成：下拉 →「管理班级库与名册…」→ 建班/贴名单 → 关闭 → 回下拉勾上。
>   - 顺带：`ClassRosterWindow` 不再需要场次参数（不再产出"选择结果"），`SmallExamSession` 的快照写入只由下拉那一处负责，单一入口。
> - 2026-10-17 **P3 班级名册上云（一处维护、处处用）**（随 1.1.9；服务端需先打补丁）：
>   - **分工定死**：老师只在**电脑端（Nova）**维护班级与名册 → 一键**提交**到云端；手机端**只读**拉取。同一校园账号（`user_no`）处处同一份名单。
>   - **服务端补丁** [patch_nova_rosters.py](file:///g:/Nova/installer/server/patch_nova_rosters.py)（幂等、先备份、锚点定位；与 `patch_install_server.py` 同一套路）向 `/opt/yunxiang/install_server.py` 追加：
>     - 新表 **`class_rosters`**（`user_no` 主键，一个账号一份完整班级库：`payload/classes/students/ver/updated_at`）+ 写进 `_UPSERT_PK`（PG 下 `INSERT OR REPLACE` 才能转成 `ON CONFLICT ... DO UPDATE`）；
>     - 两个路由（`GET` / `POST /api/nova/roster/classes`，需 Bearer 会话 token + 账号未停用 + **授权未过期**；刻意**不**加 `cloud_sync` 功能位——班级名册是教学基础数据）；
>     - 写入走 `_campus_guard` 统一门禁，与 `/cloud/backup` 完全同一套鉴权/审计写法（`_audit_append` 记 `roster_put`）。
>   - **分数绝不上云（硬约束）**：服务端 `_nova_roster_clean` 做**归一化白名单**——只接受班级 `id/name/term` 与 学生 `no/name`，其它字段（分数、答案、评分标准、切割方案…）**在写入前一律丢弃**。所以哪怕客户端将来误传，云端也存不下来。上限：4MB / 300 班 / 每班 3000 人。
>   - **客户端**：`CampusAuth` 新增通用 `GetJsonAsync/PostJsonAsync`（复用已有 HttpClient + TLS 指纹校验 + token，`invalid_token` 自动清本地会话）；新增 [SmallExamCloud.cs](file:///g:/Nova/src/Nova.Browser/SmallExam/SmallExamCloud.cs) 负责 本地 `ClassRoster` ⇄ 云端 wire 格式 的映射与读写；`SmallExamStore.ReplaceClasses()` 供"从云端恢复"整体替换班级库。
>   - **界面**：「班级与名册」窗口右下新增 **「上传到云端」/「从云端恢复…」**（后者二次确认：会覆盖本机班级库，但已考场次有名册快照，成绩不受影响），底部常显一行云端状态（`云端：2 个班 · 101 人（2026-10-17 20:11 上传，版本 3）`）；未登录时提示先登录并禁用按钮；保存名册后提示"记得上传"。
>   - **服务端自检**：本地 SQLite 演练 30 项全通过（未登录/过期 token 拒绝、越权字段被白名单丢弃、版本自增、整体覆盖、非法提交不改数据、跨账号隔离、授权过期拒绝）。
>   - 部署：`python3 patch_nova_rosters.py /opt/yunxiang/install_server.py && systemctl restart yunxiang-install`（已执行；表与路由均已在线验证）。
>     - 注：服务器源码里 `im_session_seq` 的 `from_user_no` 写了两遍（既有笔误），线上 PG 因表早已存在被 `CREATE TABLE IF NOT EXISTS` 短路掩盖；**仅**影响拿全新库跑本地演练，与本次改动无关。
> - 2026-10-17 **P4 成绩上云 + 家长账号（设计定稿，待实现）**：
>   - 起因：分数权限立住之后，整场考试的数据都应可上云——将来要支持**家长查询孩子的学习情况**。
>   - **已拍板的四个决定**：① 家长侧走**家长账号**（不是分享链接）；② 家长用 **H5 网页**（服务端出的只读页，手机浏览器扫码即入，家长不装任何东西）；③ 绑定关系由**老师生成绑定码**、家长输码绑定（老师不必知道家长手机号，也不会泄露全班名单）；④ 上云数据**只含结构化成绩**，**答卷图片不上云**。
>   - **身份**：复用 `users` 表加 `role='parent'`，**不要求授权、不占 license**；家长侧走独立的 `_parent_guard`（token 有效 + role=parent + 账号正常），不能用 `_campus_guard`（它强制授权未过期，家长会被直接拒）。
>   - **学生身份**：服务端建 `students` 档案（归属老师 + 班级 + 学号/姓名），家长按 `student_id` 关联——**不靠学号匹配**（学号跨班重复、升班转班会让"班级+学号"断裂）。
>   - **绑定码**：一次性、有期限、可撤销；一个家长可绑多个孩子。
>   - **成绩存储**：`exam_records`（一场考试一行）+ `score_rows`（按学生展开，家长按 `student_id` 索引查询，天然只见自己孩子）；写入仍走**归一化白名单**（和 `class_rosters` 同一套路）。
>   - **硬约束**：成绩通道**独立功能位、默认关闭**，老师逐场次确认上传；上传/绑定/家长每次查询都记 `_audit_append`。
>   - **预期落地顺序**：服务端（表 + 接口）→ Nova 端（上传成绩 + 生成绑定码二维码）→ H5 家长页。
> - 2026-10-17 **P4-1 服务端：成绩上云 + 家长账号（已部署验证）**：
>   - 补丁 [patch_nova_scores.py](file:///g:/Nova/installer/server/patch_nova_scores.py)（幂等；**依赖** `patch_nova_rosters.py` 先打）。
>   - 表（PG 已建，已核对）：`nova_students`（学生档案，`student_key = sha1(老师|班|学号)` → 跨考试稳定）、`nova_exams`（PK `user_no+exam_id`）、`nova_scores`（PK `user_no+exam_id+student_key`，含 `idx_nova_scores_student`）、`nova_bind_codes`（**只存 sha256 摘要**，一次性/有期限/可撤销）、`nova_parent_students`（家长↔学生绑定）。
>   - 功能位 `score_cloud` 已种子化，并已给单位 `YZQT` 开通（`/api/admin/feature/grant`）。
>   - 接口：老师侧 `POST /nova/scores/upload`、`GET /nova/scores/list`、`POST /nova/scores/bindcode`、`GET /nova/scores/bindings`（均要 token + 授权 + `score_cloud`）；家长侧 `POST /parent/register`、`POST /parent/bind`、`GET /parent/me`、`GET /parent/children`、`GET /parent/report`（要 token + `role=parent`，**不看授权/功能位**，用独立 `_nova_parent_guard`）。
>   - **隐私边界**：写入走 `_nova_scores_clean` 归一化白名单（答卷图/切割方案/评分标准等字段一律丢弃）；家长只能查 `nova_parent_students` 里绑定的孩子，查别人的孩子 → 403；上传/发码/注册/绑定/**每次家长查询**都记审计。
>   - 自检 61 项全通过（本地 SQLite 演练）：白名单、身份互不通用（家长 token 打老师接口 → `license_expired`；老师 token 打家长接口 → `not_parent`）、绑定码作废/已用/过期三态、跨老师隔离、审计落库。
>   - ⚠️ **踩坑记录（重要）**：`nova_scores.full` 撞上 **PostgreSQL 保留字** `full` —— SQLite 放行、PG 直接语法报错，导致 `ensure_tables` 抛异常、**服务起不来**（已回滚备份 + 改名 `full_score` 修复）。**本地 SQLite 演练测不出这类问题**，因此给补丁脚本加了 `_guard_pg_columns()`：写文件前扫 `CREATE TABLE` 的列名，撞 PG 保留字就拒绝打补丁。以后所有新表都走这道闸。
>   - 待续：Nova 端上传入口 + 绑定码二维码 → 家长 H5 页面（`patch_nova_parent_page.py`）。
> - 2026-10-17 **P4-2 Nova 端：成绩上云 + 家长绑定码（随 1.2.0）**：
>   - **发包口径**（纯逻辑 [SmallExamScorePayload.cs](file:///g:/Nova/src/Nova.Browser/SmallExam/SmallExamScorePayload.cs)，无界面/IO 依赖）：与「导出成绩表」严格一致 —— 只传**已判分**且学号或姓名不空的答卷；学生身份 = 学号+姓名（多页合并，总分 = 各页 `Score` 之和）；满分 = 整卷 `ExamQuestion.MaxScore` 之和；逐题 = 各页 `ScoresByQuestion` 合并后按题对齐（缺答记 0），`label` 用题型。
>   - **界面** [ScoreCloudWindow](file:///g:/Nova/src/Nova.Browser/SmallExam/ScoreCloudWindow.xaml)：入口在小考窗口「更多 ▾ → 成绩上云与家长绑定…」。上半：本场次摘要 + 「上传本次成绩」（覆盖前二次确认；未选班时警告"会归到无班级"）。下半：学生列表（学号/姓名/班级/家长绑定情况，数据来自云端绑定的学生，避免本地派生出不一致的 student_key）。
>   - **发码两种方式**：① **整班一键「打印绑定条」**——逐个生成码后排成 A4（2 列 × 7 行 = 14 条/页，每条：姓名+班级+学号 / 二维码 / 8 位短码 / 「扫码→填手机号密码」/ 兜底网址），用 `PrintDialog` + `FixedDocument` 打印；② **单个「生成绑定码」**（双击一行也行）→ [ParentCodeWindow](file:///g:/Nova/src/Nova.Browser/SmallExam/ParentCodeWindow.xaml) 显示大二维码 + 大号短码 + 复制按钮，用于补发。
>   - **一码一人的安全交代**（写进了两个窗口的文案）：重新生成会让上一个码失效，所以重印时会提示"其中 N 名学生手上已有未使用的码"；打印条上写明"裁开一人一张，整张纸别外传/别拍照发群"。
>   - 二维码直接复用既有 [QrCodeHelper.Create](file:///g:/Nova/src/Nova.Browser/SmallExam/QrCodeHelper.cs#L11-L17)（按每模块像素数出图，打印时用 10 提分辨率）；载荷 = `{校园服务器}/p/?c={码}`。
>   - 回归自检：`tests/AnswerKeyParse` 新增「成绩上云打包」12 项（多页求和、满分取整卷、逐题对齐含缺答 0、只传已判分、班 Id 回落场次快照/答卷自带优先），全通过。
>   - ⚠️ 本版发布时**家长那半边还不能用**：`/p/` 的 H5 页面尚未部署，扫打印出来的二维码会 404（**已由下面的 P4-3 补上**）。本版只用来验收"上传 + 发码 + 打印排版"。
>   - 顺带修：服务端 `_UPSERT_PK` 漏登记 `nova_bind_codes`（PG 下 `INSERT OR REPLACE` 会退化成 `DO NOTHING`），已补并重新部署（服务已重启验证）。
> - 2026-10-17 **修 bug：管理员账号点上传报"授权已到期"（服务端 `_campus_guard`）**：
>   - 现象：用**超级管理员账号**登录 Nova 后，点「上传到云端」报"授权已到期，请使用续期码续期"；云端收藏、班级名册、成绩上云**全部 40301**。
>   - 根因：`_campus_guard` 是所有受保护接口的统一门禁，却**只按"单位授权"判定、不给管理员放行**；而同文件的 `_campus_profile` 明确写着"管理员/超级管理员账号不依赖单位授权" —— **两处口径自相矛盾**，属既有 bug。与用户自己的授权无关（`user_no=145` 是 `superadmin`，本就**无单位、无 license**）。
>   - 修复：补丁 [patch_campus_admin_guard.py](file:///g:/Nova/installer/server/patch_campus_admin_guard.py)（幂等、先备份、锚点替换）—— 在 `_campus_guard` 的账号状态检查之后插入管理员豁免（`role in ("admin","superadmin")` 直接放行）；**普通用户的判定一字未动**。
>   - 自检 10 项（本地）：普通用户"授权有效+有功能位→放行 / 过期→`license_expired` / 缺功能位→`feature_denied` / 账号停用→`account_disabled` / token 无效或过期→`invalid_token`"全部原样保留；管理员"无单位无授权照样放行，但 token 仍必须有效"。
>   - 部署：已打补丁 + 重启（服务 `active`，备份 `/opt/yunxiang/install_server.py.bak-20261017-080850`）。**纯服务端改动，客户端无需重新发布。**
>   - 线上验证：145（superadmin）的 `roster/classes`、`scores/list`、`cloud/backup`、`scores/upload` 全 `ok`；152（YZQT 普通用户，ACTIVE 到 2029）不受影响。
> - 2026-10-17 **P4-3 家长 H5 页面 `/p/`（已部署验证）**：
>   - 补丁 [patch_nova_parent_page.py](file:///g:/Nova/installer/server/patch_nova_parent_page.py)（幂等，支持 `--dry-run` / `--page-only`）。只做两件**互不耦合**的事：
>     1. 落地静态单文件页 `/opt/yunxiang/parent/index.html`（手机优先、零外部依赖、CSS/JS 全内联）；
>     2. 在 nginx **每个** server 块（80 / 443）的 `location / {` 之前插一段 `/p/` → `alias /opt/yunxiang/parent/`（另加 `location = /p` 301 到 `/p/`）。改完先 `nginx -t`，不通过**自动回滚**并复核。
>   - **为什么用"静态页 + nginx"而不是改 Python**：`/p/` 不在 `/api/` 前缀下，**根本到不了 Python 进程**（`location /` 直落 404）。要么动 nginx，要么改客户端把 URL 换成 `/api/p/` —— 后者要重发客户端，前者不用。页面本身是纯前端，放静态文件还能**免重启 Python 服务**。
>   - **页面功能**（全部走已有接口，页面自己**不自带任何数据**）：
>     - 扫码带 `?c=<码>` → 停在「首次绑定」页，码已预填且只读；填手机号/密码/称呼 → `POST /api/parent/register` → 直接进主页；
>     - 「登录」页 → `POST /api/auth/login`（家长就是 `users` 里 `role=parent` 的普通账号，同一个登录口）；
>     - 主页：`GET /api/parent/me` 拿孩子列表（多孩时出选择条）、`GET /api/parent/report?child=<student_key>` 拿历次成绩（考试名 / 科目 / 班级 / 学期 / 日期 / 总分 / 满分 / 得分率进度条）；
>     - 点一场考试 → 逐题明细（题号或题型 + 得分/满分；0 分标红、低于 60% 标橙、备注照显）；
>     - 底部「再绑一个孩子」→ `POST /api/parent/bind`（二孩 / 双胞胎）；
>     - 一律**只读**；token 只存浏览器 localStorage；`<meta name="referrer" content="no-referrer">` 防绑定码随 referer 外泄。
>   - **浏览器实测**（Puppeteer，移动视口 390×780）：`?c=` 预填 → 「首次绑定」表单 → 登录后主页（`你好，测试家长` / `端到端演练考试 3 / 10`）→ 逐题明细（`第1题 3/5`、`第2题 0/5` 标红 + 备注"未作答"、得分率 30%）。
>   - **端到端自检 20 项全通过**（真实接口打本机）：老师上传成绩 → 发绑定码 → 家长注册（注册即绑定 1 个孩子）→ 同一码再用被拒（`code_used`）→ `me` 姓名对得上 → `report` 总分 3 / 满分 10 / 明细 2 条 / `label` 与 `note` 保留 → 查没绑定的孩子被拒（`not_bound`）。演练数据（含测试家长账号、绑定码、场次、学生档案）**已全部清理并核对为 0**。
>   - ⚠️ **踩坑记录**：备份**绝不能**落在 `/etc/nginx/sites-enabled/` —— nginx 是 `include sites-enabled/*` 全量加载，多出来的备份文件等于凭空多一份配置，重复的 `limit_req_zone` 直接让 `nginx -t` 报 `emerg`，**看起来像是补丁把配置改坏了**。备份目录已改为 `/opt/yunxiang/backup/`。
>   - ⚠️ **已知待办（给家长真正用之前要解决）**：当前证书是**自签**的、地址是**裸 IP**。家长手机浏览器打开 `https://<IP>/p/...` 会撞**证书不受信**告警（Nova 客户端有 TLS 指纹 pinning 无所谓，浏览器不行）。正式对外前需要**域名 + 受信证书**。
> - 2026-10-17 **P4-4 老师自助 H5 页面 `/t/`（已部署验证）**：
>   - 补丁 [patch_nova_teacher_page.py](file:///g:/Nova/installer/server/patch_nova_teacher_page.py)（幂等，支持 `--dry-run` / `--page-only`）。和 `/p/` 同一套路：静态单文件页 `/opt/yunxiang/teacher/index.html` + nginx 每个 server 块加一条 `/t/`（`alias` + `index`，另加 `location = /t` 301 到 `/t/`），改完 `nginx -t` 不过自动回滚。
>   - **零 install_server.py 改动**：要用的四个接口线上早就有了 —— `POST /api/auth/login`、`GET /api/auth/info`、`POST /api/license/renew`、`POST /api/auth/change_password`、`POST /api/auth/reset_by_code`。本轮只落页面 + 路由，**不用重启 Python 服务**。
>   - **页面功能**：① 登录（手机号 + 密码）；② 看授权（单位 / 状态 / 到期时间 / 剩余天数 / 功能位）；③ **续期**（填续期授权码，到期时间自动累加）；④ **改密码**（当前密码 + 新密码 + 确认，改完提示其它设备需重新登录）；⑤ **忘记密码**（手机号 + 管理员给的重置码 + 新密码）。
>   - **两个照顾客服细节**：管理员账号显示「管理员账号 / 不受单位授权限制」，不显示无意义的到期天数和 0 天；家长账号误入 `/t/` 会提示「这是家长账号，请用绑定码页面」。
>   - **浏览器实测**（Puppeteer，移动视口）：登录页正常；用超管真实 token 进主页 → 账号（傅兴亮 / 超级管理员）、授权（管理员账号 + 3 个功能位 chip）、续期、改密四张卡都正常。错误路径也过：续期填假码 → `授权码无效或不可用`；改密旧密码错 → `当前密码不正确`（**未真正改密**，服务端校验即拒）。验证用的临时 token **已删除**并确认 0 行。
>   - 部署后复核：`nginx -t` 通过、`/p/` 与 `/t/` 均 200、`yunxiang-install` 仍 `active`、`/api/health` 正常。
> - 2026-10-17 **待议：用 H5 替代 APK 拍照（跨平台）**：
>   - **结论**：技术上可行，能省掉 iOS/Android 两套原生，但仍需真机验证。
>   - **硬约束一（最关键）**：H5 页面必须**从老师电脑上那台服务加载**（`http://192.168.x.x:8787/`）。若页面放云端 `https://域名`，再向局域网 `http://` 发请求就是**混合内容**，浏览器直接拦掉（还叠加 CORS）。
>   - **硬约束二**：拍照用 `<input type="file" accept="image/*" capture="environment">`（唤起系统相机，**不要求 HTTPS**）；**不要用 `getUserMedia`** —— 它要求安全上下文 + 授权，微信内核里还常被禁。
>   - **硬约束三**：多页 / 重拍 / 断网重传要用 IndexedDB 做本地暂存；微信内置浏览器对局域网 http 页面的兼容性要实测，建议同时支持系统浏览器。
>   - 复用面：上传仍打现有的 `POST /ingest`，**接收端几乎不用改**。
> - 2026-10-17 **P4-5 老师扫码登录（已部署验证）**：
>   - 服务端补丁 [patch_nova_qr_login.py](file:///g:/Nova/installer/server/patch_nova_qr_login.py)：新表 `auth_qr_logins` + 三个接口
>     `POST /api/auth/qr/create`（电脑开码）、`POST /api/auth/qr/confirm`（手机确认，要老师 token）、`GET /api/auth/qr/poll`（电脑轮询取 token）。
>   - **安全设计（认证相关，必须写清）**：
>     - **两把钥匙分离**：二维码里只放 `key`（谁都能看到）；换 token 必须再带 `poll`，而 `poll` 只发给发起登录的那台电脑、**从不进二维码**。因此"看到二维码的人"抢不走 token。
>     - **一次性 + 状态机**：`pending → confirmed → used`；取 token 时用 `UPDATE … WHERE status='confirmed'` 抢占，并发下只有一条能成功。
>     - 有效期 3 分钟；过期 / 已用 / poll 不对，一律回 `qr_expired`（**不向只看到二维码的人泄露内部状态**）。
>     - 只有**老师账号**能确认（`role=parent` → `not_teacher`）；账号停用拒绝；确认与取 token 都记 `_audit_append`。
>   - ⚠️ **踩坑（重要）**：一开始直接复用 `_campus_issue_token` 发电脑 token，结果它内部是
>     `DELETE FROM auth_tokens WHERE user_no=? AND scope=?`（**单会话策略**）—— 老师在手机点完「确认登录」，
>     **手机自己的登录立刻被踢掉**。改为在 QR 流程里**直接插一条独立会话**（与手机并存），
>     `_campus_issue_token` 的全局行为一个字没动。回归测试专门加了这一项。
>   - **老师 H5**：`/t/?k=<key>` 打开后 → 未登录先登录 → 主页顶部出现「扫码登录电脑 / 确认登录」卡片；
>     确认成功显示「已确认登录：姓名，请回到电脑继续」；过期/已用显示「二维码已失效，请在电脑上刷新」。
>   - **客户端**：`CampusAuth.CreateQrLoginAsync / PollQrLoginAsync`（前者返回 key/poll/手机网址，后者确认后直接落 token + 刷新授权）；
>     [LoginWindow](file:///g:/Nova/src/Nova.Browser/LoginWindow.xaml) 新增第三个页签「扫码登录」：显示二维码 + 状态 + 「刷新二维码」，
>     **2 秒轮询**；切走页签或关窗立即取消（`CancellationTokenSource`），不留后台循环。
>   - **验证**：服务端自检 **15/15**（开码、pending、确认、取 token、二次取被拒、poll 错不泄露、无 token 不能确认、假 key、新 token 可用）；
>     浏览器实测确认卡片；电脑侧轮询 **6/6**（含"手机会话未被踢掉"与"二维码已作废"）。测试 token 与 QR 行**全部清理为 0**。
>   - ⚠️ 与家长页同一个前提：现在是**自签证书 + 裸 IP**，手机浏览器要手动点过证书告警才能打开；
>     **微信扫不了**。域名 + 受信证书到位后自动变顺。
> - 2026-10-17 **H5 拍照替代 APK：可运行原型（研究阶段）**：
>   - 落地 `GET /app`（[SmallExamServer.WebAppPage](file:///g:/Nova/src/Nova.Browser/SmallExam/SmallExamServer.cs)）：手机浏览器直接打开，**不装 APK**。
>     小考窗口扫码区新增「网页版拍照（实验）」按钮，一键在本机浏览器打开；手机端用 `接收地址 + /app`。
>   - **为什么页面必须由本机服务提供**：页面若放云端 `https`，再向局域网 `http://192.168.x.x:8787` 发请求会被浏览器按
>     **混合内容**直接拦死（还叠加 CORS）。放本机 http 上就没有这个问题，也**不需要 HTTPS**。
>   - **拍照方式**：`<input type="file" accept="image/*" capture="environment">` —— 唤起系统相机、**不要求安全上下文**；
>     刻意不用 `getUserMedia`（要 HTTPS + 授权，微信内核里常被禁）。
>   - **已实现**：按班分组选人 → 逐页拍照 → 拍完自动 `POST /ingest` → 「拍下一张」自动跳到还没拍的页 →
>     已拍的可「重拍」（按 学号/姓名 + 页号 **覆盖**）→ 失败可「重试」（复用同一个 `client_id`，天然幂等）。
>   - **已验证**（无真机，用浏览器 + mock）：页面渲染、班级/学生选择、逐页状态、上传成功回填 `#seq`。
>   - **待真机验证 / 未做**：① 微信内置浏览器能否打开局域网 http 页面；② iOS Safari 的 `capture` 行为；
>     ③ **EXIF 方向**（相机直出一般已是正向，但必须实测切图是否躺倒）；④ 断网重连用 IndexedDB 才稳（原型只在内存里留图）；
>     ⑤ 大图压缩（现在是原图直传，服务端上限 40MB）。
>   - **下一步的取舍**：现有二维码载荷是 **JSON**（APK 解析），手机相机/微信扫出来只是一段文本，所以 H5 要真正"扫码即用"，
>     需要把二维码换成 **URL**，或**并排显示第二个二维码**（App 一个、网页一个），后者对已部署的 APK 零影响。
> - 2026-10-17 **发布 Nova 1.2.2**：
>   - 内容：老师扫码登录（[LoginWindow](file:///g:/Nova/src/Nova.Browser/LoginWindow.xaml) 第三个页签）+ 网页版拍照原型入口（小考窗口「网页版拍照（实验）」）。
>   - 产物：`dist\NovaSetup-1.2.2.exe`（86 MB），已上传到 `/opt/yunxiang/yx_update/`，清单 `manifests/1.2.2.json` 已上传，`set_latest` 登记成功。
>   - 验证（真实接口，模拟 1.2.1 客户端）：返回 `version=1.2.2`、`sha256=d4cff8e1…`、`size=89884304`、`mandatory=false`。
> - 2026-10-17 **修复「未登录不能更新」→ 发布 Nova 1.2.3**：
>   - **根因**：`GET /api/nova/update` 服务端要求有效会话 token；客户端还额外在本地 `if (!IsLoggedIn) return invalid_token`。于是**未登录 / 会话过期的用户根本升不了级** —— 而升级恰恰是修 bug 的通道（鸡生蛋）。
>   - **服务端**：[patch_nova_update_public.py](file:///g:/Nova/installer/server/patch_nova_update_public.py) 去掉 `nova_update_info()` 的会话校验。返回的只有版本号 / 大小 / sha256 / 更新说明，均属公开信息；写接口 `set_latest` 仍要管理员令牌，`/api/update/file/...` 本来就是公开的。
>   - **客户端**：`UpdateService.CheckAsync` 不再要求登录（有会话就顺带带 Bearer，服务端不把它当门槛）；设置页删掉「请先登录…」拦截；启动静默检查去掉 `if (!IsLoggedIn) return`。
>   - ⚠️ **鸡生蛋的边界**：**1.2.2 及更早的客户端仍必须先登录一次**才能升到 1.2.3（拦截发生在客户端本地，服务端放宽救不了旧版）。升到 1.2.3 之后，退登也能正常检查/安装更新。
>   - **验证**：匿名 `GET /api/nova/update?current=1.2.2` → `version=1.2.3`；匿名下载安装包（首字节）与清单均 **200**；`yunxiang-install` 仍 `active`。
> - 2026-10-17 **发布 Nova 1.2.4（两处入口调整）**：
>   - **登录窗**：删掉「扫码登录」页签，二维码移到**密码表单下方**（`—— 或扫码登录 ——` 分割线 + 180×180 二维码 + 状态行 + 「刷新二维码」文字链接）；窗口高 596 → **660**（1366×768 也放得下）。轮询只在「登录」页签可见时跑，切到「激活」或关窗立即停（`Loaded` 后才启动，避开 `InitializeComponent` 期间的选中事件）。
>   - **小考扫码区**：顶部新增「手机 App / 网页版（免安装）」两段切换（`RadioButton` + 自定义样式）。选网页版时二维码载荷改成 `BaseUrl + /app`（URL），「接收地址」同步显示该 URL，说明文字随模式切换。**默认仍是 App**，对已部署的 APK 零影响；选择在当前窗口内记住。
>   - **验证**：匿名 `GET /api/nova/update?current=1.2.3` → `version=1.2.4`；匿名下载安装包 **200**；`yunxiang-install` 仍 `active`。
> - 2026-10-17 **发布 Nova 1.2.5（网页版拍照 v2，真机反馈三改）**：
>   - **起因**：老师用华为 / 苹果手机实测网页版拍照「非常好用」，但提出三点：名单没有学号、要上下滑动才看到拍照按钮、没有手动定位裁剪。
>   - **名单显示学号**：选人网格改为「学号 + 姓名」（学号用小号灰字，`tabular-nums` 对齐）；**新增搜索框**（按学号或姓名即时过滤）。
>     - 搜索**只重绘列表容器**（`#grid`），不再整页 `render()` —— 否则每敲一个字输入框就被重建，手机中文输入法的候选词会被打断。
>   - **免滚动**：选人屏与拍照屏**互斥**（`stuIdx < 0` / `>= 0`），选完学生整屏切换。实测 390×780 与 360×640 下，拍照屏（学生条 + 进度条 + 「拍下一张」+ 各页状态）**均无需滚动**；已拍页的「重拍 / 调整」也在同一屏。
>   - **手动定位裁剪（恢复）**：已拍页新增「调整」→ 全屏浮层拖动**四个角**框住试卷 → 「用这个框」把四角**归一化 0..1** 的坐标 JSON 随 `quad` 字段上传；
>     - 服务端 [SmallExamPaperDetect.Rectify](file:///g:/Nova/src/Nova.Browser/SmallExam/SmallExamPaperDetect.cs#L87) 新增 `userQuad` 参数（`TryParseUserQuad`：支持归一化/像素、面积 < 5% 视为误拖），命中则**跳过自动检测**直接做透视矫正；手机端**不做像素运算**。
>     - 顺序上把「人工四角」放在 `IsAlreadyA4` **之前** —— 手机原图恰好接近 A4 比例时也不能丢掉老师的框。
>     - 「自动识别」按钮 = 传空 `quad`，回到原来的算法检测；链路 `POST /ingest` 的 `quad` → `ReceivedPaper.Quad` → `SmallExamProcessor.Align(..., paper.Quad)` 本来就有，本次只是把最后一环接通。
>   - **验证**：`dotnet build` 0 警告 0 错误；Puppeteer 移动视口（390×780 / 360×640）检查选人屏（含学号与搜索）、拍照屏（无滚动）、四角框选浮层（四个手柄 + 多边形 + 自动识别/用这个框）；上传 mock 回填 `#seq` 正常。
>   - **产物**：`dist\NovaSetup-1.2.5.exe`（85.7 MB，sha256 `1247c315…`），已上传并登记；匿名 `GET /api/nova/update?current=1.2.4` → `version=1.2.5`。
>   - **仍未做**：断网暂存（IndexedDB）、上传前压缩、EXIF 方向兜底 —— 等真机再验证一轮后再说。
> - 2026-10-17 **发布 Nova 1.2.6（关于页「更新日志」）**：
>   - 起因：连续发了很多版，老师想知道「都改了什么」。
>   - [SettingsWindow](file:///g:/Nova/src/Nova.Browser/SettingsWindow.xaml) 关于页新增「更新日志」卡片：按版本新→旧，每条一句标题 + 一句说明，只写**用户能感知的变化**（不写内部实现）。列表内置在客户端（`SettingsWindow.Changelog`），离线可看，不依赖服务器历史接口。
>   - 覆盖 1.0.7 ~ 1.2.6 共 10 条；发版时只需在数组最前面加一条。卡片限高 300px 内部滚动，不把关于页越拉越长。
>   - 更新弹窗原本就会显示服务器返回的 `notes`，本次未改。
>   - **验证**：`dotnet build` 0 警告 0 错误；匿名 `GET /api/nova/update?current=1.2.5` → `version=1.2.6`；安装包已上传并登记。
> - 2026-10-17 **发布 Nova 1.2.7（修网页版拍照切题错位）**：
>   - **现象**：手机网页版拍照（不做四角定位）上传后，用学生照片做切割方案底图时看着正常，但切出来的题图带着桌面背景、题框整体偏移。
>   - **根因**：`ExamPlanWindow.SetTemplateFromFile` 在自动识别纸张失败时**静默把原始照片当底图**（原逻辑：「识别不到就原样使用」）。原始照片是 4:3 / 9:16 画幅，于是 `BaseWidth/BaseHeight` 记录的也是这个比例；切题时 `ProcessPaper` 把检测到的纸张 warp 到这个非 A4 画幅，坐标系与题框完全对不上，画面被拉伸、背景混进切片。APK 路径不会触发：APK 在上传前就已在端上 warp 成 2480×3508。
>   - **修复三处**：
>     1. 底图载入（[ExamPlanWindow](file:///g:/Nova/src/Nova.Browser/SmallExam/ExamPlanWindow.xaml.cs#L425)）：识别不到纸张且原图不是 A4 时**弹框明确警告**（说明会偏移/带背景），默认不采用；本身已是 A4 的图（APK 上传件 / A4 扫描件）仍直接使用。
>     2. 切题（[SmallExamProcessor](file:///g:/Nova/src/Nova.Browser/SmallExam/SmallExamProcessor.cs#L40)）与批改图（[SmallExamAnnotate](file:///g:/Nova/src/Nova.Browser/SmallExam/SmallExamAnnotate.cs#L40)）：方案底图宽高比偏离 A4 超过 3% 时**直接报错**「请重新制作切割方案」，不再默默切错。
>     3. 底图载入改用 `ImRead`（与切题路径一致，EXIF 方向处理统一）；从学生照片做底图时带上该份的 `quad`，手动框选的照片模板与切片完全同源。
>   - **给老师的操作提示**：升级后若切题报「底图不是 A4 版式」，重新制作一次切割方案（「从学生照片…」重新选一张）即可；手机网页版仍建议拍完点「调整」框一下四角，自动识别不保证每张都准。
>   - **验证**：`dotnet build` 0 警告 0 错误；`tests\CutRegression` 26/26 检出不变；匿名 `GET /api/nova/update?current=1.2.6` → `version=1.2.7`。
> - 2026-10-17 **发布 Nova 1.2.8（修「重新切割试卷」崩溃）**：
>   - **现象**：点「重新切割试卷」后 Nova 直接崩溃（窗口消失，无提示）。
>   - **证据**：Windows 事件日志 → `Nova.exe 1.2.7`、异常代码 **`0xc0000374`（堆损坏）**、出错模块 `ntdll.dll`；时间与点击「重新切割」吻合。
>   - **根因**：`U2NetPaperDetector` 缓存的 `OpenCvSharp.Dnn.Net` **不是线程安全的**，而 `CutPapersAsync` 固定 **4 路并发**同时调用 `Rectify → TryDetect → SetInput/Forward`，把 OpenCV DNN 的内部缓冲区写坏。APK 照片不会触发：它们已是 A4 画幅，`Rectify` 在 `IsA4Layout` 处短路、根本不进检测器；网页版传原图才第一次让 4 个线程同时跑模型。
>   - **复现与验证**（`tests\CutRegression` 新增 `-parallel`：4 路 × 3 轮 × 26 张）：
>     - 去掉锁（探针）：三轮只成功 **18/26、17/26、15/26** —— 并发下检测结果随机失败（真实进程里进一步表现为堆损坏崩溃）。
>     - 加锁后：三轮均 **26/26，合计 78 次，无崩溃**。
>   - **修复**：`U2NetPaperDetector.TryDetect` 内加私有 `lock`，`Net` 的 SetInput/Forward 串行执行；切题其余部分（warp/切图/编码）仍保持 4 路并行。
>   - **验证**：`dotnet build` 0 警告 0 错误；匿名 `GET /api/nova/update?current=1.2.7` → `version=1.2.8`。
> - 2026-10-17 **发布 Nova 1.3.0（小考工作台重做）**：
>   - **目标**：把临时测试界面换成商业软件式工作台（用户已确认静态稿方案）。
>   - **左栏 212px**：场次卡（归档信息一行、班级 tag、`已交 / 应收`）+ 五步流程（✓ / ● / ○）+ 判分模型 + 设置与更多；场次的「删除整个场次…」收进卡片右上角 `⋯`。
>   - **统计卡 4 张**：应收（总页数 / 每生页数）、已收（页数 / 最近上传时间）、缺交（其中缺页人数）、已判分（页数 / 平均秒每页），各带细进度条。
>   - **答卷表默认按学生聚合**：一个学生一行，页签芯片显示各页得分，缺页用灰色「缺」；展开行看逐页状态/得分/上传时间/耗时，并可直接「看图 / 重判 / 删除这一页」；保留「按图片」视图（一页一行）。
>   - **可排序表头**：学号按数字排序，姓名/班级按中文排序，总分/耗时/已判题数按数值；再次点击切换升降序，表头显示箭头。
>   - **行级操作**：行尾 `⋯` 与右键（查看详情 / 展开逐页 / 重判该生全部页 / 查看原始照片 / 删除该页或该生）；「更多 ▾」按 **方案 / 判分 / 输出 / 设置** 分组，**移除所有删除项**，避免两个删除入口。
>   - **右侧抽屉 400px**：页签切换各页，三个 tab「切图 / 逐题明细 / 原图」；逐题明细显示题号、得分徽章、评语；底部「上一名学生 / 下一名学生」。
>   - **数据**：`ReceivedPaper` 新增 `QuestionGrades`（逐题结果）与 `GradeSeconds`（阅卷耗时），随 JSON 自动落盘；老数据没有逐题结果时界面回退解析 `ItemsText`，不影响历史场次。
>   - **底部动作条**：已收人数 / 进度、已判页数、平均秒/页、全部收齐后预计阅卷时长。
>   - **验证**：`dotnet build` 0 警告 0 错误；用真实场次（101 人名册 / 2 页 / 23 题 / 4 页答卷）逐项截图核对：按学生聚合与展开、按图片排序、抽屉切图/逐题明细/原图、分组菜单。
>   - **产物**：`dist\NovaSetup-1.3.0.exe`（85.8 MB，sha256 `c23b8768…`），已上传到 `/opt/yunxiang/yx_update/`，发布清单 `manifests/1.3.0.json` 已上传，`set_latest` 登记成功。
>   - **上线校验**：匿名 `GET /api/nova/update?current=1.2.8` → `version=1.3.0`、sha256/size 与本地一致、`mandatory=false`；安装包与发布清单均返回 **200**。
> - 2026-10-17 **发布 Nova 1.3.1（小考列表交互修正）**：
>   - 展开行里「删除这一页…」改为「删除」，去掉没有二级交互的省略号；删除前仍有确认框写明页号。
>   - 学生行**整行右键**即可弹出与行尾 `⋯` 相同的菜单（自动选中该行）；「按图片」视图同步支持右键。
>   - 学生行 `⋯` →「查看切图（大图）」现在会加载该生**全部页**的切图，标签带「第 N 页」前缀；单页/按图片视图仍只看当前页。
>   - 删除表格上「双击一行查看详情；行尾 ⋯ 或右键更多操作」的整块 ToolTip，只保留按钮自身的简短悬停说明。
>   - **验证**：`dotnet build` 0 警告 0 错误；安装包与上线校验结果见下方。
>   - **产物**：`dist\NovaSetup-1.3.1.exe`（85.7 MB，sha256 `9b435387…fc25`），已上传到 `/opt/yunxiang/yx_update/`，发布清单 `manifests/1.3.1.json`（497 个文件）与 4 个增量 blob 已上传，`set_latest` 登记成功。
>   - **上线校验**：匿名 `GET /api/nova/update?current=1.3.0` → `version=1.3.1`、sha256/size 与本地一致、`mandatory=false`；安装包与清单均返回 **200**；线上 `Nova.exe` 版本号 `1.3.1 (build 2026-10-17)`。
> - 2026-10-17 **发布 Nova 1.3.2（更新按钮卡顿修复）**：
>   - **原因**：`UpdateService.PlanAsync` 在 UI 线程上同步对安装目录 497 个文件（约 297 MB）逐个算 SHA-256；点击「下载并更新」后，清单请求一返回就进入这段同步哈希，窗口定住约 0.5 秒，然后才开始下载。
>   - **修复**：本地哈希计算整体移到线程池，4 路并行；下载前清理上次残留暂存目录也移到后台。UI 线程只负责状态文字与进度。
>   - **验证**：`dotnet build` 0 警告 0 错误；产物与上线校验结果见下方。
>   - **产物**：`dist\NovaSetup-1.3.2.exe`（85.7 MB，sha256 `f84ff79d…13e6`），发布清单 `manifests/1.3.2.json` 与 4 个增量 blob 已上传，`set_latest` 登记成功。
>   - **上线校验**：匿名 `GET /api/nova/update?current=1.3.1` → `version=1.3.2`、sha256/size 与本地一致、`mandatory=false`；线上 `Nova.exe` 版本号 `1.3.2 (build 2026-10-17)`。
>   - **发布资产占用**：服务器 69G 盘已用 14G、可用 53G；`/opt/yunxiang/yx_update` 共 3.3G（31 个历史安装包约 2.7G、blob 351M、清单约 2.7M）。按每次发布 +85.7M 安装包 + 约 2M 新增 blob 计算，不清理也还能发 600+ 次；建议只保留最近 3 个安装包（可立即降到约 0.6G），清单与被引用 blob 保留。
>   - **发布资产轮转（已落地）**：`publish-update.ps1` 新增 `-KeepSetups 3`（默认），发布成功后只保留最近 3 个 `NovaSetup-*.exe`；已清理 28 个旧安装包，更新目录 3.3G → 1.0G，磁盘可用 53G → 55G。清单与 blob 不删，客户端升级只用「最新清单 + blob」，不影响任何版本升级。
>   - **验证升级链路**：清理后 `NovaSetup-1.3.2.exe`、`manifests/1.3.2.json`、`manifests/1.3.1.json`、`manifests/1.2.8.json` 与最新清单里的 blob 均返回 **200**；`/api/nova/update` 仍指向 1.3.2。
>   - **备注**：更新目录里还有约 350M 历史 `patch_*.zip`（旧版 latest-1 补丁），当前更新链路已不走它，可另行清理。
> - 2026-10-17 **开发 Nova 1.4.0（人工复阅 + 看图缩放）**：
>   - **看图**：新增 `ImageZoomWindow`（滚轮以鼠标为中心缩放、拖动平移、双击切换适应/100%、工具条与快捷键、最大化/还原）。切图核对窗口补齐最小化/最大化/关闭，每张切图可点开单图；抽屉里的切图缩略图与原图也统一接入。
>   - **人工复阅**：新增 `ManualReviewWindow`（1220×740 大窗口，左图右分，可最大化）。左栏是该题切图，内嵌同一套缩放/拖动；右栏显示题号、满分、模型得分与评语、参考答案/评分标准，可改 0–满分、写批注，支持上一题/下一题与 Enter 保存。改过的题标「人工」，保留 `OriginalScore` / `ModelComment`，保存后调用 `ReceivedPaper.RecomputeFromGrades()` 重算总分、逐题得分、`ItemsText` / `Reason`，导出成绩表同步生效。
>   - **入口**：抽屉「逐题明细」每行「改分」、抽屉底部「人工复阅」、逐页子表「复阅」、学生行右键「人工复阅该生…」、图片行右键「人工复阅这一页…」。
>   - **老数据**：`SmallExamGrader.EnsureQuestionGrades` 从 `ItemsText` / `Reason` 回填逐题结果，旧场次也能直接复阅。
>   - **验证**：`dotnet build` 0 警告 0 错误；用临时数据副本（2 名学生 × 2 页 × 23 题）实测：Q1 3→2、Q2 3→1 保存后，`session.json` 的 `manual=true`、`originalScore`、`modelComment` 正确，第 1 页总分 33→30；上一题/下一题与 Enter 保存均正常。真实用户数据未改动。
> - 2026-10-17 **发布 Nova 1.4.1（复阅题目快速跳转）**：
>   - 人工复阅新增「跳到」导航条：按页分组、自动换行，每个按钮显示题号与当前得分；当前题高亮，已人工改分的题标绿；点击直接跳转，若有未保存改动仍先确认。
>   - 验证：真实场次副本中从第 1 题点「21 10/10」直接切到第 21 题（图、题号、得分、评分标准同步）；`dotnet build` 0/0；线上 `/api/nova/update` 已指向 1.4.1，安装包与清单均 200；安装包轮转保留 1.3.2 / 1.4.0 / 1.4.1。
>   - **澄清**：`yx_update` 下的 `patch_*.zip`（46 个、403M）内容是 `YunXiangMingli.exe`，属于云享命理项目，不是 Nova 产生；Nova 只使用 `blobs` + `manifests`，因此未删除。
> - 2026-10-17 **切题定位优化（电脑端 + 手机端）**：
>   - **问题**：12 名学生 × 2 页的真实数据（3072×4096 原图）中，部分页面纸张四角检测偏差较大，题框整体偏移、切不到手写答案。
>   - **电脑端（重点）**：新增 `SmallExamTemplateAligner`。
>     - **一级：原图直接内容配准**。不依赖纸边，直接用 SIFT + RANSAC 求「原图 → 方案底图」单应，把照片直接 warp 到 A4 基准。对拍歪、背景杂乱、纸边被裁最有效。
>     - **二级：纸边粗定位 + 内容精配准**。一级不可信时回退原链路；再用相似变换 + ECC 微调。
>     - **安全策略**：候选结果必须比原图更接近方案底图才采用，绝不在“越校越歪”时强行变换；仍不可靠时标记「定位存疑」。
>     - **校验**：切图前比较手写笔迹与题框的关系，答案大量落在题框周围时标记；列表逐页显示「⚠ 定位存疑」。
>     - **开关**：`NOVA_ALIGN=0` 可关闭；`NOVA_ALIGN_METRICS=1` 输出诊断指标；`NOVA_ALIGN_DUMP=<目录>` 落盘对齐图与题框叠加图。
>   - **手机端**：拍照页新增 A4 取景引导框（类似身份证扫描），框外压暗、四边安全线；约每 700ms 抓一帧预览做实时四角检测，绿色「已对准」/黄色「再靠近」提示。拍后仍保留四角微调。
>   - **修正上传契约 bug**：APK 上传的是已 warp 的 A4 图，却同时上报原图坐标的 `quad`，Nova 会二次透视导致切偏。现已改为 APK 不再上传 `quad`（网页版仍上传原图 + 四角，语义正确）。
>   - **网页版**：补充拍摄引导文案；实时取景框需 HTTPS（等域名证书就绪后再做），当前仍用系统相机 + 拍后拖四角。
>   - **实测（24 页真实副本）**：20 页成功走原图内容配准（含原先明显倾斜的 11/21/23），1 页仍标记定位存疑；其余页面保持原有正确结果。`dotnet build` 0/0，Android `assembleDebug` 通过。
>   - **如何使用**：已上传的旧数据无需重拍，在小考点「重新切割试卷」即可按新算法重切；仍存疑的页面会在逐页明细里标红/标橙，建议重点抽查或后续做电脑端「定位微调」。
> - 2026-10-17 **发布 Nova 1.4.2（切题定位增强）**：`NovaSetup-1.4.2.exe`（85.8 MB，SHA256 `ee80d68c…c0edf`），线上 `/api/nova/update` 已指向 1.4.2；安装包保留 1.4.0 / 1.4.1 / 1.4.2 三个。服务器可用 55G。
> - 2026-10-17 **发布 Nova 1.4.3（网页版续拍与阅卷进度）**：
>   - **续拍（网页版）**：关掉页面重新扫码后，手机自动回到上次选的学生，并恢复「哪几页已上传、哪几页未拍」；已拍页可直接「调整」取回电脑端原图重新框选，不必重拍。
>     - 新增 `GET /progress?class_id=&no=&name=`：只返回该生已上传的页码/序号/时间，不暴露分数和其他学生。
>     - 新增 `GET /paper?seq=`：取回原图（支持 `Authorization` 或 `?t=口令`，供 `<img>` 与拖四角使用）。
>     - 手机端用 localStorage 记住口令、班级、学号（按场次隔离）；即使清掉缓存，选人后仍能从电脑端恢复进度。
>   - **默认二维码**：小考线扫码区默认选中「网页版（免安装）」，不再默认手机 App。
>   - **阅卷体验**：底部状态条按 1 秒刷新「已判 n/N · 平均 X 秒/份 · 预计剩余 …」，首份未完成时显示本份已用时间；学生列表就地刷新并显示蓝色「正在阅卷」，不重建列表、不影响老师查看；缺交名单悬停提示限宽换行。
>   - **产物**：`dist\NovaSetup-1.4.3.exe`（85.8 MB，SHA256 `d35856603ffd43d0f941d96ea9a9d06981e8dae9c275af21bc4bc2b6607b6126`），清单 `manifests/1.4.3.json`（497 个文件）与 5 个增量 blob 已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.4.3`，安装包/清单均 200；安装包保留 1.4.1 / 1.4.2 / 1.4.3 三个。
> - 2026-10-17 **发布 Nova 1.4.4（逐页操作更清晰）**：
>   - 每页按钮改名：复阅 →「人工复阅」、看图 →「查看原图」、重判 →「AI 复阅」。
>   - 新增「无背景图」：切割时把校正后的整页图落盘到 `aligned/q{seq}.jpg`，抽屉新增第 4 个 tab，可直接查看电脑去背景、拉正后真正用于切题的整页图，并可点击放大。
>   - 新增「重新切割」：可单独重切某一页；重拍上传后仍会自动切割，此按钮用于失败重试、改过方案或旧数据重切。
>   - 学生行与单页的右键菜单同步上述操作；操作区改为可换行布局，窄窗口不会被截断。
>   - **产物**：`dist\NovaSetup-1.4.4.exe`（85.8 MB，SHA256 `4c10af1f0bc99ba8f9a9c71d9d39700a17241a4c468ca79e09eda3358d1add5e`），清单 `manifests/1.4.4.json`（497 个文件）与 4 个增量 blob 已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.4.4`，安装包/清单均 200；安装包保留 1.4.2 / 1.4.3 / 1.4.4 三个。
> - 2026-10-17 **发布 Nova 1.4.5（切题配准更稳）**：
>   - **问题**：方案底图本身是某位学生「已作答的试卷」时，不同学生的手写差异会拉低整幅灰度相关。吴可歆第 2 页的原始内容配准其实正确（88 内点 / 49%，残差 <0.1°），但灰度分 0.128 低于 0.15 门槛被拒；回退到「纸张四角 + 相似变换」后无法修正透视，页面下半部分（21–23 题）切歪（上边 +2.29°、下边 −1.53°）。
>   - **修复**：灰度分不足时改用「印刷结构」复核——Canny 边缘图（3×3 膨胀容差）相关 ≥0.15，且内点 ≥40、内点比例 ≥30%，才采用原图内容配准。错误页面（拿 p1 模板配 p2）边缘分仅 0.037、内点 28，会被拒绝。
>   - **回归**：24 份真实答卷全部走内容配准，与底图上下边残差均在 ±0.25° 内；同时修正了阳雨萱、周寒玥、朱子轩第 2 页此前的同类回退。
>   - **产物**：`dist\NovaSetup-1.4.5.exe`（85.8 MB，SHA256 `9fc7312e08c7c9b1f682068d74d240774a5d909fcbd706859887455a0b83e4b7`），清单 `manifests/1.4.5.json`（497 个文件）与 4 个增量 blob 已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.4.5`，安装包/清单均 200；安装包保留 1.4.3 / 1.4.4 / 1.4.5 三个。
> - 2026-10-18 **发布 Nova 1.4.6（阅卷可暂停、并发可调）**：
>   - **暂停 / 继续**：阅卷时底部状态条出现「暂停」；暂停后不再发出新的判分请求，已发出的请求会做完，继续时按原进度接着判；暂停时间不计入平均耗时。暂停粒度到「每份、每题」，并保留「已暂停 x/y · 还剩 n 份」提示。
>   - **逐题并发**：设置 → 本地 AI 新增「阅卷逐题并发」（1–20，默认 4），下次开始判分生效；建议与 llama.cpp 的 `--parallel` 或 vLLM 的并发上限一致，超过服务水平只会在服务端排队。
>   - **实测**：llama.cpp 从 1 个 slot 改为 4 个后，阅卷速度明显提升（此前约 17.4 秒/页）。
>   - **产物**：`dist\NovaSetup-1.4.6.exe`（85.8 MB，SHA256 `eb260a552e08d8b9ca34ce0289e265c73506d9b0d61d09f6f0d7c0104bbdc65f`），清单 `manifests/1.4.6.json`（497 个文件）与 4 个增量 blob（2.1 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.4.6`，安装包/清单均 200；安装包保留 1.4.4 / 1.4.5 / 1.4.6 三个。
> - 2026-10-18 **发布 Nova 1.4.7（判分人数实时累加）**：
>   - **问题**：顶部「已判分 N 人」只在整场结束后的 `UpdateStatus` 里刷新，阅卷过程中不更新，老师看不到实时进度。
>   - **修复**：每判完一份就调用 `UpdateStats()`，与列表行、底部状态条一起即时刷新；「已判分」仍按「该生所有页都判完」计数。
>   - **产物**：`dist\NovaSetup-1.4.7.exe`（85.8 MB，SHA256 `c12afa12568e7b268fa934f1f8567d406e09164ea6fe71286e375a68b2aa7db9`），清单 `manifests/1.4.7.json`（497 个文件）与 4 个增量 blob（2.1 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.4.7`，安装包/清单均 200；安装包保留 1.4.5 / 1.4.6 / 1.4.7 三个。
> - 2026-10-18 **局部吸附 + 单题置信度（1.4.8）**：
>   - **第三级配准**：整页配准（`AlignRaw` / `Rectify+Align`）之后，逐题用 Canny 边缘结构图做小范围模板匹配，只允许平移；搜索半径 3% 页宽、位移上限 4% 页宽，移动须有 ≥0.025 的结构分增益，否则保留原框。
>   - **单题置信度**：原地已最佳给 0.80–0.95；吸附成功按增益给 0.35–1；匹配跑飞/超距时，只有「分数 ≥0.30 且增益 ≥0.08」才标 0.30（存疑），否则给 0.52 中性。低于 0.45 计入「题框存疑」。
>   - **接入**：吸附后的框直接用于切题；结果写入 session.json 的 `QuestionSnaps`；页面定位提示显示「题框置信度 21/23 正常」，低置信题由 `SnapIssue` 实时汇总（人工确认后立即消失）。展开的逐页明细新增题框徽章（`题框 14/14` / `⚠ 题框 12/14`，悬停可看每题置信度），抽屉逐题明细显示 `框 92%` 徽章；答卷列表新增「只看存疑题」筛选，勾选后自动展开存疑学生。
>   - **回退开关**：`NOVA_LOCAL_SNAP=0` 关闭局部吸附，便于 A/B；`NOVA_ALIGN_DUMP=<目录>` 额外输出 `*_snap.json` 与红/绿/橙题框叠加图。
>   - **回归（24 份真实卷 / 276 个题框）**：吸附采用 244（88.4%），低置信 3（1.1%），平均置信度 0.849，平均绝对位移 dx 5.9px / dy 5.4px，结构分增益 >0.02 的 77 题（27.9%），耗时 1.75 秒 / 24 页。确认正例：周寒玥第 1 页 Q14 原框切掉答案「4」，吸附 44px 后框住。
>   - **人工对照**：`docs/snap-experiment.html` 收录 61 个位移明显或存疑的题框，红框＝原框、绿框＝吸附后，附位移 / 置信度 / 结构分增益，可直接肉眼核对。
>   - **人工兜底（存疑题确认/微调）**：新增 `SnapReviewWindow`。入口有三处：逐页「题框 x/y」徽章（任何页可点）、存疑页的「确认题框」按钮、抽屉逐题明细的「微调」。
>     - 左侧为校正后的整页图与全部题框：橙＝自动存疑，绿＝已人工确认，蓝＝当前选中；支持拖框移动、拖角改大小、方向键 1px（Shift 10px）微调、Ctrl+滚轮缩放。
>     - 右侧列题并实时预览当前切图；动作有「确认无误」「保存并重切这一题」「重判这一题」「撤销未保存改动」。
>     - 只重切当前题，不重新配准、不影响同页其他题；人工框与确认标记写入 session.json，整页重新切割时保留。
>     - 确认后 `QuestionSnaps` 置信度置 1，`LowSnapCount` / 徽章 / 定位警告实时消失，不必重新切整页。
>     - **验证**：临时副本实测单题重切只改目标切图、其他切图哈希不变；随后整页 `ProcessPaper` 重切，人工框仍被保留（conf=1、note=人工调整、框坐标一致）。`dotnet build` 0 警告 0 错误。
>   - **产物**：`dist\NovaSetup-1.4.8.exe`（85.8 MB，SHA256 `ecf194f6f3706d64730986540940fc39fa28a9004dfefaac356c7e6c6a075278`），清单 `manifests/1.4.8.json`（497 个文件）与 4 个增量 blob（2.2 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.4.8`，安装包/清单均 200；安装包保留 1.4.6 / 1.4.7 / 1.4.8 三个。
> - 2026-10-18 **发布 Nova 1.4.9（存疑筛选与微调按钮打磨）**：
>   - 微调窗口四个按钮统一为普通样式，不再突出「确认无误」；文案改为「确认无误 / 保存并重切该题 / AI 重阅该题 / 撤销未存改动」。
>   - 「只看存疑题」改为橙色计数胶囊（显示存疑人数 / 页数）；修完最后一条存疑后自动取消筛选、回到正常学生列表；手动勾选且当前无存疑时，列表显示「没有存疑切题」空状态与「返回全部答卷」按钮。
>   - **产物**：`dist\NovaSetup-1.4.9.exe`（85.8 MB，SHA256 `58ac72a8a926487bf6d5249d22f82ae4a2ab5eaa1f7931988187bc9a004feea8`），清单 `manifests/1.4.9.json`（497 个文件）与 4 个增量 blob（2.2 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.4.9`，安装包/清单均 200；安装包保留 1.4.7 / 1.4.8 / 1.4.9 三个。
> - 2026-10-18 **发布 Nova 1.5.0（快捷唤起 + 手机选人完成度）**：
>   - 「小考线阅卷」快捷按钮再次点击不再弹提示框：小考窗口最小化时直接恢复显示；已显示在屏幕上时置前并闪烁标题栏/任务栏 4 次。通过 `SmallExamWindow.Current` 进程内单例定位窗口。
>   - 手机网页版选人页：`/session` 名册新增 `uploaded`（已拍页码）与 `complete`；学生按「未完成 / 已完成」分组、未完成优先；每人显示「未拍 / 已拍 x/y / ✓ 已完成」徽章；顶部显示已完成/未完成人数；上传成功后即时更新当前学生完成度，返回选人页即可看到变化。
>   - **产物**：`dist\NovaSetup-1.5.0.exe`（85.8 MB，SHA256 `039b19cb197f808046768826c2ccd724c498c2653cfb819d6148b503a19ff211`），清单 `manifests/1.5.0.json`（497 个文件）与 4 个增量 blob（2.2 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.5.0`，安装包/清单均 200；安装包保留 1.4.8 / 1.4.9 / 1.5.0 三个。
> - 2026-10-18 **发布 Nova 1.5.1（闪烁更醒目 + 子窗口关闭焦点归位）**：
>   - 小考窗口已显示时再次点「小考线阅卷」：除任务栏闪烁外，窗口内叠加橙色 6px 边框脉冲 3 次（约 1.8 秒）与顶部「小考线已打开，正在接收答卷」提示条（滑入停留后淡出，约 2.6 秒），不挡点击；最小化时仍直接恢复显示。
>   - **焦点 bug**：非模态子窗口关闭时，Windows 只激活 Z 序里的下一个顶层窗口，可能落到别的软件。改为在每个窗口第一次 `Loaded` 时统一挂 `Closed`：若关闭时该窗口处于前台，则在消息循环空闲后把前台交还它的 `Owner`；Owner 已最小化/不可见时不动。覆盖小考线、设置、自动阅卷、书签、下载、历史、密码库等所有带 Owner 的子窗口。
>   - 顺带补齐 `BookmarkWindow` 与 `DownloadWindow` 的 `Owner`（此前未设置，无法归位）；下载管理器自动弹出时归属当前活动的 Nova 窗口。
>   - **产物**：`dist\NovaSetup-1.5.1.exe`（85.8 MB，SHA256 `f11cde10ada9418d53f0ab6f29c86729ced05016c56a3c3fb4ba2c57d50a3c83`），清单 `manifests/1.5.1.json`（497 个文件）与 4 个增量 blob（2.2 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.5.1`，安装包/清单均 200；安装包保留 1.4.9 / 1.5.0 / 1.5.1 三个。
> - 2026-10-18 **发布 Nova 1.5.2（共享考试第一版）**：
>   - **只共享坐标**：共享内容只有 `pages/questions` 的题框 bbox、题号/题型/满分/参考答案/评分标准；服务端强制 `templateImage=""`，不上传任何图片、学生姓名/学号、班级名册和成绩。一份 4 页 26 题的方案约几十 KB。
>   - **导入后无底图**：`ExamPage.TemplateImage` 为空，切题自动回退到「纸张四角透视校正 + 归一化题框」，不再做整页 SIFT 配准和逐题局部吸附；精度略低于带底图的方案，但跨老师共享无隐私风险。
>   - **共享方式**：小考线顶部「共享」菜单 →「共享本次考试」上传坐标，得到 8 位共享码（去掉了 I/O/0/1），可一键复制共享码或分享说明；接收端「加入共享考试」支持粘贴共享码，也列出**同单位 OrgCode** 下最近 50 份共享考试，双击即可加入。
>   - **导入结果**：`SmallExamStore.ImportShared` 新建本地场次，自动带科目/学期/日期，标记 `PlanReadOnly=true`；班级仍需各老师自己勾选，成绩/答卷/切图各自独立。
>   - **只读保护**：共享方案的「制作/调整切割方案」被拦截，提示「共享方案为只读」；主按钮显示「共享方案（只读）」，避免各老师改出不同题框。
>   - **服务端**：`patch_nova_exam_share.py` 新增 `nova_exam_shares` 表与 `/api/nova/exam/share/{create,list,get,join,revoke}`；按 OrgCode 可见，创建者本人可跨单位凭码加入；单账号最多 50 份有效共享，创建/加入/撤销写审计。
>   - **验证**：服务端真实接口创建 → 列表 → 加入 → 撤销全部通过；客户端临时工程实测 `SharePlanAsync / ListSharedAsync / JoinSharedAsync / ImportShared` 全链路通过，导入后 `PlanReadOnly=True`、模板路径全部为空；Debug/Release 均 0 警告 0 错误。
>   - **产物**：`dist\NovaSetup-1.5.2.exe`（85.8 MB，SHA256 `55f40b1131b4b831a2751944aba05a3fe9b1dff28c63682da6046d59edd6f234`），清单 `manifests/1.5.2.json`（497 个文件）与 4 个增量 blob（2.2 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.5.2`，安装包/清单均 200；安装包保留 1.5.0 / 1.5.1 / 1.5.2 三个。
> - 2026-10-18 **发布 Nova 1.5.3（归档名称 + 输入框快捷键）**：
>   - **归档信息新增「名称 / 主题」**：场次名称（创建时输入的“测试功能1”）现在可在「归档信息」里直接修改；回车或失焦即保存，场次下拉、顶部标题、归档标签同步刷新；名称不允许清空，最长 80 字。
>   - **输入框剪贴板快捷键统一兜底**：在 `App.OnStartup` 注册 `Window` 级 `PreviewKeyDown`，对真正获得焦点的 `TextBoxBase` 直接执行 `ApplicationCommands.Copy/Cut/Paste` 与 `SelectAll`，覆盖小考、设置、共享码等所有自绘文本框；不影响 WebView2 网页与 PasswordBox。
>   - **验证**：Debug/Release 0 警告 0 错误；临时 WPF 工程截图确认「归档信息」新增名称行布局正常（名称行跨三列，收起按钮在右下）。
>   - **产物**：`dist\NovaSetup-1.5.3.exe`（85.8 MB，SHA256 `070efcd3a6e66b28c8f7303acf714f2545051fc496e4d01f888b71194a1d704d`），清单 `manifests/1.5.3.json`（497 个文件）与 4 个增量 blob（2.2 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.5.3`，安装包/清单均 200；安装包保留 1.5.1 / 1.5.2 / 1.5.3 三个。
> - 2026-10-18 **发布 Nova 1.5.4（共享方案可编辑 + 发布者管理）**：
>   - **取消只读**：共享方案的核心价值是「得分点 + 初步题框」，各老师拍照手感不同，导入后的场次与自建场次权限一致——可自行设置底图、调整题框与得分点，只影响本机。`ImportShared` 固定 `PlanReadOnly=false`，删除「制作/调整切割方案」的只读拦截，主按钮恢复为「调整切割方案…」；1.5.2/1.5.3 写入的旧只读标记不再生效。无底图时的提示改为「选择空白卷…」或「从学生照片…」。
>   - **共享窗口修复**：共享码输入框高度 36 → 44、内边距 10,10，8 位码完整可见；标题栏 X 增加 `WindowChrome.IsHitTestVisibleInChrome="True"`，拖动逻辑跳过按钮命中区域，点击可正常关闭。
>   - **发布时间**：列表每行显示「发布于 MM-DD HH:mm / 更新于 …」，并标注「我共享的 / 全校共享」；服务端返回 `owner_user_no`、`created_at`、`updated_at`、`global`，按 `updated_at` 倒序。
>   - **发布者管理**：新增「删除共享」按钮（仅自己发布的可选，`/nova/exam/share/revoke`，已加入老师的本地场次不受影响）；发布者修改考试信息（含名称）后再次共享，客户端带 `id` 走新增的 `/nova/exam/share/update` 原地覆盖，共享码与 `created_at` 不变、`updated_at` 刷新；非本人返回 `not_owner`。
>   - **服务端**：`patch_nova_exam_share.py` 升级（`updated_at`、`owner_user_no`、`global`、同名同科目原地更新、全局共享对所有登录老师可见），并以 `patch_nova_exam_share_v2.py` 幂等迁移部署；真实接口验证「首次 create → updated:false，再次 create → updated:true 且 id/share_code/created_at 不变」。
>   - **验证**：Debug 0 警告 0 错误；临时 WPF 工程截图确认共享码输入框高度、X 按钮与底部「删除共享 / 加入选中的考试 / 关闭」布局正常。
>   - **产物**：`dist\NovaSetup-1.5.4.exe`（85.8 MB，SHA256 `98578c65b12bd98c559801b18dceafb4e02096435acbe7da700a3c23deaa4849`），清单 `manifests/1.5.4.json`（497 个文件）与 4 个增量 blob（2.2 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.5.4`，安装包/清单均 200；安装包保留 1.5.2 / 1.5.3 / 1.5.4 三个。
> - 2026-10-18 **发布 Nova 1.5.5（批改图后台生成 + 压缩 + 电脑/手机查看）**：
>   - **生成不再卡顿**：批改图原来在 UI 线程逐张做 OpenCV 对齐 + WPF 大图渲染 + PNG 编码，几十份答卷会把消息循环卡死。新增 `SmallExamAnnotate.RenderAllAsync`，在独立 STA 线程批量生成；窗口和鼠标全程可操作，状态栏提示「正在后台生成…」，并防重复触发。
>   - **体积压缩**：输出改为 JPEG（质量 85、长边上限 2000px，约 170dpi），文件名 `学号_姓名_第N页_批改.jpg`；真实扫描件实测 2160×2880 → 1500×2000 后 0.56MB（原 PNG 约 7MB）。重新生成时自动删除同名旧 PNG；旧 PNG 仍可被查看/手机页面读取。
>   - **电脑查看**：「更多 → 输出」新增「查看批改图…」，按班级/学号/页码铺开所有已生成图片，标签含得分，点击用大图查看器打开；复用的 `CropPreviewWindow` 新增 `title`/`decodeWidth` 参数，缩略图按 600px 解码，几十张也不会吃满内存。原「批改图…」更名为「生成批改图…」。
>   - **手机查看（局域网）**：新增「手机看批改图…」二维码窗口；本机服务新增 `GET /review`（按学生分组的 HTML）与 `GET /review/image?seq=&w=`（原图/缩略图）。支持场次口令（`?t=` 或 Bearer）、缩略图 360px 缓存（实测 28KB）、未生成/无口令分别 404/401；手机与电脑需同一 Wi-Fi，图片不上传云端，长按大图可保存到相册离线查看。
>   - **离线限制**：无公网域名时，离开同一局域网无法再次扫码打开；微信内置浏览器也不支持 PWA 离线缓存。真正的「扫一次、以后离线查看」需等域名审批后走云端/小程序。
>   - **验证**：临时服务自测通过——页面含姓名/总分/未判分、缩略图 360×480、无口令 401、未生成 404；390px 手机宽度截图布局正常；Debug 0 警告 0 错误。
>   - **产物**：`dist\NovaSetup-1.5.5.exe`（85.8 MB，SHA256 `78a16efa2e36010ecad652e1649e415f19bcccaaecffbdad8bac2523e6d7f7e4`），清单 `manifests/1.5.5.json`（497 个文件）与 4 个增量 blob（2.2 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.5.5`，安装包/清单均 200；安装包保留 1.5.3 / 1.5.4 / 1.5.5 三个。
> - 2026-10-18 **发布 Nova 1.5.6（修复 blob / 空地址下载失败）**：
>   - **根因**：下载历史里失败的地址是 `blob:https://sso2.jszg.edu.cn/...` 与空字符串（域名证书 `novaxingsha.com.jpg`）。这些是网页用 JS 在浏览器内生成、再触发下载的内容，自研引擎只发 HTTP 请求，取不到 blob；Xet 只用于 Hugging Face，与本次无关。
>   - **分流接管**：`DownloadStarting` 中 `http/https` 仍走自研多线程引擎；`blob:`、`data:`、空地址设 `Cancel=false` 交给 WebView2 内核下载（隐藏默认下载 UI），`DownloadManager.AttachNative` 监听进度，完成后把文件移动到老师选定的路径。进度显示、打开文件/文件夹、删除均沿用原下载管理器。
>   - **Referer**：普通 http(s) 下载补带来源页地址，避免防盗链 CDN 直接 403。
>   - **Xet 收窄**：`DownloadTask` 只对 `huggingface.co` / `*.hf.co` 探测 Xet，普通文件不再多发一次 GET；Xet 解析失败会自动回退普通 HTTP 下载。
>   - **验证**：Debug 0 警告 0 错误；改动与 `D:\Nova\data\downloads.json` 中 10-17/10-18 的全部失败记录一一对应（4 条 blob + 1 条空地址）。
>   - **产物**：`dist\NovaSetup-1.5.6.exe`（85.8 MB，SHA256 `37bf8a90278ed46f28343473d079ba7d4460b4e943911a10f3d6d49ce2cbfa60`），清单 `manifests/1.5.6.json`（497 个文件）与 4 个增量 blob（2.2 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.5.6`，安装包/清单均 200；安装包保留 1.5.4 / 1.5.5 / 1.5.6 三个。
> - 2026-10-18 **发布 Nova 1.5.7（修复多图下载时鼠标卡顿）**：
>   - **根因**：1.5.6 为 blob 下载订阅了 `BytesReceivedChanged`，内核按块回调；多图/大图时每秒可达数百至上千次，每次 `Dispatcher.Invoke` 并刷新 4 个绑定属性，UI 线程被刷爆，表现为鼠标卡顿；完成时还会在 UI 线程跨盘 `File.Move`，每张图完成瞬间再顿一下。
>   - **修复**：改为 400ms `DispatcherTimer` 轮询进度，取消进度事件订阅；文件移动放到 `Task.Run` 后台线程；暂停时不再被轮询覆盖为「下载中」。
>   - **补齐原生下载控制**：blob 下载的暂停/继续/取消直接转发 `CoreWebView2DownloadOperation.Pause/Resume/Cancel`；取消后清理内核临时文件，状态显示「已取消」。
>   - **验证**：Debug 0 警告 0 错误；`/api/nova/update` 返回 1.5.7。
>   - **产物**：`dist\NovaSetup-1.5.7.exe`（85.9 MB，SHA256 `d8fbd987f40de7aeeb43e4eabca311b9cd22b755830fd886ae8cacbc07b209da`），清单 `manifests/1.5.7.json`（497 个文件）与 4 个增量 blob（2.3 MB）已上传，`set_latest` 登记成功；线上 `/api/nova/update` → `1.5.7`，安装包/清单均 200；安装包保留 1.5.5 / 1.5.6 / 1.5.7 三个。
