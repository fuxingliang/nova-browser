using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser;

/// <summary>
/// 写作规范包（contract/）：从注册表 + 模型反射 + 随包示例编译出来的单一真源。
/// 外部作者（WPS 灵犀等）读安装目录 contract/；内置模型读嵌入资源；两者同一份内容。
/// 真源只读：发行包只由本类原子替换（写临时→rename），用户改动走导出工作副本。
/// 格式约定：md = UTF-8 带 BOM（防 WPS/记事本猜成 GBK），json/yaml = UTF-8 无 BOM；全部 LF。
/// </summary>
public static class ContractPack
{
    public const string ContractVersion = "1.1.0";
    public static string InstallDir => Path.Combine(AppContext.BaseDirectory, "contract");
    public static string PointerPath => Path.Combine(AppContext.BaseDirectory, "NOVA-CONTRACT.md");

    private static readonly string[] ExampleNames =
    [
        "lesson-5.1.1", "widget-slider", "widget-slider-geo", "widget-slider-orbit",
        "geo-transform", "geo-fold", "geo-net", "geo-radius-reflect", "geo-width",
        "geo-anim", "geo-anim-point", "compare", "cardgrid", "steps", "table",
        "figures", "distribute", "movevisual", "errorpair", "journey",
    ];

    // ── 作者面（yaml）页级键：与 DeckPlan.YamlPage 消费的一致；回归用金标准实测键覆盖它 ──
    private static readonly string[] PageKeys =
    [
        "title", "type", "cycle", "do", "minutes", "core", "cut", "stem", "boxCaption", "reveals", "items",
        "geo", "widget", "figures", "embed", "table", "steps", "steps_layout", "compare", "cardGrid",
        "footer", "distribute", "moveVisual", "errorPair", "notes",
        "itemsScale", "itemsFont", "compareScale", "compareFont", "cardGridScale", "cardGridFont",
        "footerScale", "footerFont", "stepsScale", "stepsFont", "tableScale", "tableFont",
        "distributeScale", "distributeFont", "errorPairScale", "errorPairFont",
    ];
    private static readonly string[] GeoKeys =
    [
        "caption", "anim", "duration", "preset", "r", "h", "r1", "r2", "sweep", "angle",
        "endLabel", "imageLabels", "axis", "side", "foldAngle", "overlap", "crease",
        "net", "dims", "which", "mode", "cells", "center", "dx", "dy", "from", "to", "k",
        "objects", "shapes", "marks", "step",
    ];

    private static readonly Dictionary<string, string[]> Enums = new()
    {
        ["page.type"] = ["cover", "demo", "compare", "cardgrid", "predict", "drag-sort", "define", "practice", "layered", "summary", "homework", "generic"],
        ["geo.anim"] = ["point", "line", "plane", "rotate", "reflect", "net", "stack", "translate", "spin", "dilate"],
        ["shape.type"] = ["point", "segment", "line", "ray", "polygon", "polyline", "rect", "circle", "arc", "axes", "numberline", "func"],
        ["mark.type"] = ["right", "angle", "tick", "len"],
        ["object.type"] = ["point", "midpoint", "divide", "foot", "intersection", "circleintersect", "linecircleintersect", "translate", "spin", "dilate"],
        ["widget.kind"] = ["slider", "drag-sort"],
        ["tone"] = ["blue", "green", "red", "amber"],
        ["steps_layout"] = ["horizontal", "vertical"],
        ["geo.net"] = ["cube", "cuboid"],
        ["geo.mode"] = ["fold", "unfold"],
        ["geo.preset"] = ["rect-rotate-cylinder", "right-triangle-rotate-cone", "trapezoid-rotate-frustum", "semicircle-rotate-sphere"],
        ["coverVariant"] = ["A", "B"],
        ["embed.layout"] = ["bottom", "top", "right", "left"],
        ["moves.tone"] = ["hot", "accent"],
    };

    /// <summary>字段中文说明（schema description = 模型提示词文本；回归断言每个字段都有说明）。</summary>
    private static readonly Dictionary<string, string> Desc = new()
    {
        ["meta.title"] = "整课课题（封面与页眉）",
        ["meta.grade"] = "年级，如 七年级",
        ["meta.subject"] = "学科，如 数学",
        ["meta.textbook"] = "教材版本，如 人教版（2024 新教材）",
        ["meta.chapter"] = "章节名",
        ["meta.duration"] = "课时总分钟（与页分钟合计差 >1 会报）",
        ["meta.brand"] = "封面品牌行（新式封面）",
        ["meta.edition"] = "封面版本行",
        ["meta.lessonNo"] = "封面节号",
        ["meta.lessonName"] = "封面课题（新式封面必填）",
        ["meta.period"] = "封面课时胶囊（新式封面必填）",
        ["meta.org"] = "封面单位行",
        ["meta.coverVariant"] = "封面版式 A/B：A 左对齐、B 居中对称；不写按课题长度自动（也可写 cover_variant）",
        ["meta.coverWatermark"] = "封面右下水印公式（也可写 cover_watermark）",
        ["meta.coverScales"] = "封面各行字号缩放 {brand, edition, chapter, no, lesson, period, org, wm}，0.5–2.5（也可写 cover_scales）",
        ["page.title"] = "页标题（页头淡色小字；重复标题会报）",
        ["page.type"] = "页型（课堂动作）；白名单见 enum",
        ["page.cycle"] = "环节名（同名页归一组；不写跟上一页）",
        ["page.do"] = "「学生做」条：这一页学生动手做什么",
        ["page.minutes"] = "本页分钟",
        ["page.core"] = "核心页标记（不可删）",
        ["page.cut"] = "可删减标记",
        ["page.stem"] = "题干/主内容：define→定义框（只放教材原话定义/法则/结论，不写问题、练习、请问/吗）、summary/homework→段落、其余→题目块；双引号内 \\n 换行",
        ["page.boxCaption"] = "define 页重点框标题（≤12 字，空=「定义」）：只有放教材定义/法则/结论原话时才用默认「定义」；提示/方法/情境等写对应词（提示/方法/情境/类比）",
        ["page.reveals"] = "揭示卡＝规范解答（解：开头、一行一步）；字符串或 {on, text, scale, font, color}；走揭示闸门",
        ["page.items"] = "并列条目「徽章｜正文」（全角竖线）；一次全显示、不进揭示；>6 条必须拆页",
        ["page.geo"] = "页级几何图（画布）；widget 页同挂时进页全画",
        ["page.widget"] = "交互件：slider 滑块 / drag-sort 拖拽分类",
        ["page.figures"] = "教材插图（相对 lesson.yaml 目录的图片，装配时转 data URI）",
        ["page.embed"] = "外部教具包间（重交互 3D / 仿真 / 演示）：构建时把本地自包含 HTML 内联进课件，仍是单文件、断网可用；可与 figures 共存",
        ["embed.src"] = "相对 lesson.yaml 的 .html 路径（构建时内联；只收本地单文件，不收外链）",
        ["embed.caption"] = "包间图注（≤40 字）",
        ["embed.layout"] = "bottom / top / right / left（默认 bottom：题干下整行，给教具最大视窗）",
        ["embed.height"] = "占剩余内容区高度的比例 0.25–1；0 / 不写 = 占满剩余空间",
        ["embed.alt"] = "读屏 / 加载失败兜底文字（≤120 字）",
        ["embed.step"] = "显示步号：0/1 进页即显示，>1 到该步才出现",
        ["embed.afterBlock"] = "上下移动后的插入位置：-2 自动（默认），-1 最前，N = 第 N 个内容块之后（0 基）",
        ["page.table"] = "表格（题干的一部分，不是页型）",
        ["page.steps"] = "流程条＝式子变形链（2–8 步）",
        ["page.steps_layout"] = "流程条布局；不写按步数自动（≤2 横、≥3 纵）",
        ["page.compare"] = "对比卡：恰好 2 张 + 中间 VS",
        ["page.cardGrid"] = "卡片网格 1–8 张自动布局；vs:true 仅 2 张",
        ["page.footer"] = "结论条（一句话收口）",
        ["page.distribute"] = "分配律展开图（2–4 项；animate A/B）",
        ["page.moveVisual"] = "移项搬家图（上下两行方程 + 交叉变号箭头）",
        ["page.errorPair"] = "易错对比卡（正绿误红 + 铁律）",
        ["page.notes"] = "教师讲解提示（编辑态可见）",
        ["page.itemsScale"] = "并列条目整体字号倍率 0.6–2（默认 1；版面太空/文字太小就放大）",
        ["page.itemsFont"] = "并列条目字体（英文系统字体名，如 KaiTi / SimSun / Microsoft YaHei；空=默认）",
        ["page.compareScale"] = "对比卡整体字号倍率 0.6–2（默认 1；调大卡片标题/正文/结论的字号与留白）",
        ["page.compareFont"] = "对比卡字体（英文系统字体名，如 KaiTi / SimSun / Microsoft YaHei；空=默认）",
        ["page.cardGridScale"] = "卡片网格整体字号倍率 0.6–2（默认 1；调大卡片文字）",
        ["page.cardGridFont"] = "卡片网格字体（英文系统字体名；空=默认）",
        ["page.footerScale"] = "结论条字号倍率 0.6–2（默认 1）",
        ["page.footerFont"] = "结论条字体（英文系统字体名；空=默认）",
        ["page.stepsScale"] = "流程条字号倍率 0.6–2（默认 1）",
        ["page.stepsFont"] = "流程条字体（英文系统字体名；空=默认）",
        ["page.tableScale"] = "表格字号倍率 0.6–2（默认 1）",
        ["page.tableFont"] = "表格字体（英文系统字体名；空=默认）",
        ["page.distributeScale"] = "分配律展开字号倍率 0.6–2（默认 1）",
        ["page.distributeFont"] = "分配律展开字体（英文系统字体名；空=默认）",
        ["page.errorPairScale"] = "易错对比卡字号倍率 0.6–2（默认 1）",
        ["page.errorPairFont"] = "易错对比卡字体（英文系统字体名；空=默认）",
        ["geo.caption"] = "图注（居中；题干写「图 x-y」时按它认图号）",
        ["geo.anim"] = "动画类型；不写=静图",
        ["geo.net"] = "net 的立体种类：cube 正方体 / cuboid 长方体（长方体要 dims）",
        ["geo.mode"] = "net 方向：fold 展开图→立体 / unfold 立体→展开图",
        ["geo.which"] = "第几种展开图（cube 0–10，cuboid 0–53）；1×6 长条不是合法展开图，折不成正方体",
        ["geo.cells"] = "任意 6 格展开图：6 个四点多边形；每点写 [x,y] 或点名（如 [A,B,C,D]，用 objects 里的坐标）。坐标量级任意，可为负（Nova 按包围盒自动适配并居中）。给了 cells 就不用 which，Nova 自动判合法/反例；stack 用 2–8 格逐格叠回",
        ["geo.duration"] = "动画毫秒 500–10000",
        ["geo.step"] = "动画那一拍（图从第 1 拍就在场）",
        ["geo.center"] = "spin/dilate 的中心点名",
        ["geo.angle"] = "spin 角度（逆时针为正）",
        ["geo.k"] = "dilate 比（可负；|k| 夹 0.2–5）",
        ["geo.dx"] = "translate 向量 x（版面单位）",
        ["geo.dy"] = "translate 向量 y",
        ["geo.from"] = "translate 向量起点名（与 to 成对，优先于 dx/dy）",
        ["geo.to"] = "translate 向量终点名",
        ["geo.objects"] = "构造点声明（≤16）；坐标一律 Nova 解算",
        ["geo.shapes"] = "图元；names 引用点名优先于 pts",
        ["geo.marks"] = "标注：直角/角弧/等长刻线/长度",
        ["object.id"] = "点名（图元/标注按它引用）",
        ["object.type"] = "点类型；translate/spin/dilate 为变换生成点（Nova 自动写）",
        ["object.x"] = "版面百分比 0–100；可写引用 v 的算式字符串",
        ["object.y"] = "同 x",
        ["object.orbit"] = "轨道绑定：绕 center 按 r/deg 转；与 x/y 互斥；不 clamp",
        ["orbit.center"] = "轨道中心点名（不能是另一个 orbit 点）",
        ["orbit.r"] = "半径（版面单位，(0,100]）",
        ["orbit.deg"] = "角度算式（数字+v+四则+括号）；正=逆时针、0°=正东",
        ["shape.names"] = "按名字引用构造点（顺序保留）",
        ["shape.labels"] = "字母标注；'' = 这一位不标",
        ["shape.fixed"] = "变换动画里不动的参照（不生成像、不参与移动）",
        ["shape.width"] = "线宽 CSS px，夹 2–12",
        ["shape.dot"] = "点半径 CSS px，夹 4–16",
        ["shape.color"] = "线色（留空跟随主题）",
        ["shape.step"] = "第几档画出（1=静图；widget 页忽略）",
        ["shape.until"] = "第几档消失（0=永久可见；≥ step 且 ≤8；到点自动隐藏，页面自动多一拍）",
        ["shape.labelDx"] = "顶点字母水平微调（数组，与 labels 一一对应；版面百分比 -40–40，0=自动）",
        ["shape.labelDy"] = "顶点字母垂直微调（同上）",
        ["mark.at"] = "角/直角顶点点名",
        ["mark.from"] = "角边/刻线/长度起点名",
        ["mark.to"] = "角边/刻线/长度终点名",
        ["mark.label"] = "度数/刻线组号/长度文字",
        ["mark.until"] = "第几档消失（用法同 shape.until；辅助角的度数先出现、后擦掉）",
        ["mark.labelDx"] = "标注文字水平微调（版面百分比 -40–40，0=自动；度数压线时用，老师可在画布上直接拖动）",
        ["mark.labelDy"] = "标注文字垂直微调（版面百分比 -40–40，0=自动）",
        ["widget.kind"] = "slider / drag-sort",
        ["widget.label"] = "滑块名 ≤12 字",
        ["widget.min"] = "下限（< max）",
        ["widget.max"] = "上限",
        ["widget.step"] = "步长（>0，(max-min) 须整除；用 0.5/0.25 二进制精确值）",
        ["widget.initial"] = "初值（∈[min,max] 且对齐 step）",
        ["widget.unit"] = "单位 ≤4 字",
        ["widget.readouts"] = "读数 1–4 条；expr 白名单 k±v/v±k/k×v/纯常数",
        ["widget.foot"] = "不变量结论 ≤40 字（并入揭示走闸门）",
        ["readout.label"] = "读数标签",
        ["readout.expr"] = "读数算式（防注入白名单）",
        ["reveal.on"] = "揭示绑定对象（式子→结论时左半边须在本页题干/卡片里）",
        ["reveal.text"] = "揭示正文",
        ["figure.src"] = "图片路径（相对 lesson.yaml 目录）",
        ["figure.caption"] = "图注",
        ["figure.layout"] = "right/left/top/bottom",
        ["figure.width"] = "并排时宽度占比 0.15–0.45",
        ["figure.alt"] = "读屏 / 加载失败兜底文字（≤120 字）",
        ["figure.step"] = "显示步号：0/1 进页即显示，>1 到该步才出现",
        ["figure.afterBlock"] = "上下移动后的插入位置：-2 自动（默认），-1 最前，N = 第 N 个内容块之后（0 基）",
        ["table.head"] = "表头 ≤2 行；省略时首行提升为表头",
        ["table.rows"] = "数据行 ≤8；单元格字符串或 {t,span}",
        ["table.highlight"] = "高亮 rows/cols/cells（1 基）",
        ["step.label"] = "动作胶囊名",
        ["step.title"] = "动作名",
        ["step.formula"] = "原式（第 k 步应等于上一步 result）",
        ["step.result"] = "结果",
        ["step.note"] = "依据 ≤40 字",
        ["card.head"] = "卡标题",
        ["card.mark"] = "圆徽章 ≤2 字符",
        ["card.tag"] = "标题下胶囊",
        ["card.tone"] = "配色 blue/green/red/amber",
        ["card.body"] = "卡正文",
        ["card.rows"] = "卡内行列表",
        ["card.formula"] = "贴底公式条",
        ["card.result"] = "结果行",
        ["card.verdict"] = "结论胶囊",
        ["card.geo"] = "卡片小图（静态）：head 之下、body 之上；objects 只许 point + 字面 x/y，shapes 只许基础图元，marks 只许 angle/right/tick；不支持 anim / step / until / duration",
    };

    // ── 生成 ──
    public static Dictionary<string, byte[]> Build()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var schema = BuildSchema();
        var schemaText = schema.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var examples = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in ExampleNames)
        {
            var t = ReadEmbedded("Nova.Contract.examples." + n + ".yaml");
            if (t is not null) examples[n] = t.Replace("\r\n", "\n");
        }
        var guide = BuildGuide(schema, examples);
        files["schema.json"] = Utf8(schemaText, false);
        files["guide.md"] = Utf8(guide, true);
        foreach (var (k, card) in BuildCards(schema)) files["cards/" + k + ".md"] = Utf8(card, true);
        foreach (var (n, t) in examples) files["examples/" + n + ".yaml"] = Utf8(t, false);
        files["bundle.md"] = Utf8(BuildBundle(guide, schemaText, examples), true);
        var manifest = new JsonObject
        {
            ["contractVersion"] = ContractVersion,
            ["novaVersion"] = typeof(ContractPack).Assembly.GetName().Version?.ToString() ?? "",
            ["templateVersion"] = WholeLessonHtml.TemplateVersion,
            ["generatedAtUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["encoding"] = "md=UTF-8(BOM); json/yaml=UTF-8(no BOM); all LF",
            ["elements"] = new JsonArray(DeckExtras.All.Select(e => (JsonNode)new JsonObject
            { ["key"] = e.Key, ["name"] = e.Name, ["order"] = e.Order }).ToArray()),
            ["files"] = new JsonArray(files.Select(kv => (JsonNode)new JsonObject
            {
                ["path"] = kv.Key,
                ["bytes"] = kv.Value.Length,
                ["sha256"] = Sha(kv.Value),
            }).ToArray()),
        };
        files["manifest.json"] = Utf8(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), false);
        return files;
    }

    private static byte[] Utf8(string s, bool bom)
    {
        var body = Encoding.UTF8.GetBytes(s.Replace("\r\n", "\n"));
        if (!bom) return body;
        var pre = Encoding.UTF8.GetPreamble();
        var outp = new byte[pre.Length + body.Length];
        pre.CopyTo(outp, 0); body.CopyTo(outp, pre.Length);
        return outp;
    }
    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static string? ReadEmbedded(string name)
    {
        using var s = typeof(ContractPack).Assembly.GetManifestResourceStream(name);
        if (s is null) return null;
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    // ── schema：作者面骨架 + 嵌套类型反射 ──
    private static JsonObject BuildSchema()
    {
        var root = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = "nova-contract/" + ContractVersion,
            ["title"] = "Nova 整课课件 lesson.yaml（解析为 JSON 后）",
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = new JsonObject
            {
                ["meta"] = MetaSchema(),
                ["slides"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = PageSchema(),
                },
            },
            ["required"] = new JsonArray("meta", "slides"),
            // 根级允许信息块（textbook / source_of_truth 等，Nova 忽略）；页/geo/widget 内部严格禁未知键
            ["additionalProperties"] = true,
        };
        return root;
    }

    private static JsonObject MetaSchema()
    {
        var props = new JsonObject();
        foreach (var p in typeof(WholeLesson).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.Name == "Cycles") continue;
            var name = JsonName(p);
            props[name] = PropSchema(p.PropertyType, "meta." + name, null);
        }
        props["minutes"] = Num("课时总分钟（duration 的别名）");
        // meta 允许信息性键（book_range / canvas / source_of_truth…Nova 忽略）；消费键见上表
        return new JsonObject { ["type"] = "object", ["additionalProperties"] = true, ["properties"] = props };
    }

    private static JsonObject PageSchema()
    {
        var props = new JsonObject();
        foreach (var k in PageKeys)
        {
            props[k] = k switch
            {
                "type" => EnumSchema("page.type", "页型"),
                "boxCaption" => Str(Desc["page.boxCaption"]),
                "steps_layout" => EnumSchema("steps_layout", "流程条布局"),
                "core" or "cut" => new JsonObject { ["type"] = new JsonArray("boolean", "number"), ["description"] = Desc["page." + k] },
                "minutes" => new JsonObject { ["type"] = "number", ["description"] = Desc["page.minutes"] },
                "reveals" => new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = Desc["page.reveals"],
                    ["items"] = new JsonObject
                    {
                        ["type"] = new JsonArray("string", "object"),
                        ["properties"] = new JsonObject
                        {
                            ["on"] = Str("reveal.on"), ["text"] = Str("reveal.text"),
                            ["content"] = Str("reveal.text"), ["step"] = Num("步号（0=自动）"),
                            ["scale"] = Num("字号倍率"), ["font"] = Str("字体"), ["color"] = Str("语义色"),
                        },
                        ["additionalProperties"] = false,
                    },
                },
                "items" => new JsonObject { ["type"] = "array", ["items"] = Str("并列条目「徽章｜正文」"), ["description"] = Desc["page.items"] },
                "geo" => GeoSchema(),
                "widget" => Reflect(typeof(WholeWidget), "widget"),
                "figures" => Arr(Reflect(typeof(WholeFigure), "figure"), Desc["page.figures"]),
                "embed" => EmbedSchema(),
                "table" => Reflect(typeof(WholeTable), "table"),
                "steps" => Arr(Reflect(typeof(WholeStep), "step"), Desc["page.steps"]),
                "compare" => Arr(CardSchema(), Desc["page.compare"]),
                "cardGrid" => new JsonObject
                {
                    ["type"] = new JsonArray("array", "object"),
                    ["description"] = Desc["page.cardGrid"],
                    ["items"] = CardSchema(),
                    ["properties"] = new JsonObject
                    {
                        ["vs"] = new JsonObject { ["type"] = "boolean" },
                        ["each"] = new JsonObject { ["type"] = "boolean" },
                        ["cards"] = Arr(CardSchema(), ""),
                    },
                    ["additionalProperties"] = false,
                },
                "distribute" => Reflect(typeof(WholeDistribute), "distribute"),
                "moveVisual" => Reflect(typeof(WholeMoveVisual), "moveVisual"),
                "errorPair" => Reflect(typeof(WholeErrorPair), "errorPair"),
                "footer" => Str("page.footer"),
                "notes" => Str("page.notes"),
                _ when k.EndsWith("Scale", StringComparison.Ordinal) => Num(Desc["page." + k]),
                _ when k.EndsWith("Font", StringComparison.Ordinal) => Str(Desc["page." + k]),
                _ => Str("page." + k),
            };
        }
        // 渲染器插件页级键（journey 等）随 manifest 自动进 schema；别名同收
        foreach (var pl in RendererPlugins.All)
            props[pl.Type] = PluginSchema(pl.Name);
        foreach (var al in RendererPlugins.Aliases)
            props[al.Key] = PluginSchema(RendererPlugins.Find(al.Value)?.Name ?? al.Value);
        return new JsonObject { ["type"] = "object", ["additionalProperties"] = false, ["properties"] = props };
    }

    private static JsonObject PluginSchema(string name) => new()
    {
        ["type"] = "object",
        ["description"] = "渲染器插件：" + name + "（字段见插件 editor.json / 契约插件章）",
        ["additionalProperties"] = true,
    };

    private static JsonObject GeoSchema()
    {
        var props = new JsonObject();
        foreach (var k in GeoKeys)
        {
            props[k] = k switch
            {
                "anim" => EnumSchema("geo.anim", "动画类型"),
                "net" => EnumSchema("geo.net", "立体种类"),
                "mode" => EnumSchema("geo.mode", "展开方向"),
                "preset" => EnumSchema("geo.preset", "旋转体预设"),
                "objects" => Arr(DualXY(Reflect(typeof(GeoObject), "object")), Desc["geo.objects"]),
                "shapes" => Arr(Reflect(typeof(GeoShape), "shape"), Desc["geo.shapes"]),
                "marks" => Arr(Reflect(typeof(GeoMark), "mark"), Desc["geo.marks"]),
                "axis" or "imageLabels" or "dims" => new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = new JsonArray("string", "number") } },
                "crease" => Reflect(typeof(WholeCrease), "crease"),
                "cells" => new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = Desc["geo.cells"],
                    ["items"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = new JsonArray("number", "string") },
                        },
                    },
                },
                "overlap" => new JsonObject { ["type"] = "boolean" },
                "duration" or "r" or "h" or "r1" or "r2" or "sweep" or "angle" or "foldAngle" or "dx" or "dy" or "k" or "which" or "step" => Num(Desc.GetValueOrDefault("geo." + k, k)),
                _ => Str(Desc.GetValueOrDefault("geo." + k, k)),
            };
        }
        return new JsonObject { ["type"] = "object", ["additionalProperties"] = false, ["properties"] = props, ["description"] = Desc["page.geo"] };
    }

    /// <summary>坐标 x/y：数字或算式字符串都合法。</summary>
    private static JsonObject DualXY(JsonObject o)
    {
        if (o["properties"] is JsonObject ps)
            foreach (var k in new[] { "x", "y" })
                if (ps[k] is JsonObject po) po["type"] = new JsonArray("number", "string");
        return o;
    }

    /// <summary>表格单元格：字符串或 {t,span}（LenientTableCellConverter 同口径）。</summary>
    private static JsonObject CellSchema()
    {
        var o = Reflect(typeof(WholeTableCell), "cell");
        o["type"] = new JsonArray("string", "number", "object");
        return o;
    }

    /// <summary>卡片（对比卡 / 卡片网格共用）：在通用字段上加卡片小图 geo（静态子集，白名单收敛）。</summary>
    private static JsonObject CardSchema()
    {
        var o = Reflect(typeof(WholeCompareCard), "card");
        var props = (JsonObject)o["properties"]!;
        if (props["tone"] is JsonObject toneSchema)
            toneSchema["enum"] = new JsonArray(Enums["tone"].Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());
        var obj = Reflect(typeof(GeoObject), "object");
        obj["properties"] = new JsonObject
        {
            ["id"] = Str("点名（shapes.names / marks 引用它）"),
            ["type"] = new JsonObject
            {
                ["type"] = "string", ["enum"] = new JsonArray("point"),
                ["description"] = "只许 point（卡片小图不解析构造点）",
            },
            ["x"] = Num("版面百分比 0–100（字面数字）"),
            ["y"] = Num("版面百分比 0–100（字面数字）"),
        };
        var shp = Reflect(typeof(GeoShape), "shape");
        ((JsonObject)((JsonObject)shp["properties"]!)["type"]!)["enum"] =
            new JsonArray("point", "segment", "line", "ray", "polygon", "polyline", "rect", "circle", "arc");
        var mrk = Reflect(typeof(GeoMark), "mark");
        ((JsonObject)((JsonObject)mrk["properties"]!)["type"]!)["enum"] = new JsonArray("angle", "right", "tick");
        props["geo"] = new JsonObject
        {
            ["type"] = "object",
            ["description"] = Desc["card.geo"],
            ["additionalProperties"] = false,
            ["properties"] = new JsonObject
            {
                ["caption"] = Str("图注（可选，≤16 字；卡片里空间小，建议留空）"),
                ["objects"] = Arr(obj, "卡片小图点（≤16）：只许 point + 字面 x/y"),
                ["shapes"] = Arr(shp, "图元（≤24）：point/segment/line/ray/polygon/polyline/rect/circle/arc；pts 手写坐标或 names 点名"),
                ["marks"] = Arr(mrk, "标注：angle/right/tick"),
            },
        };
        return o;
    }

    /// <summary>外部教具包间：对象级说明 + 字段表（Html 是装配期产物，不暴露给作者）。</summary>
    private static JsonObject EmbedSchema()
    {
        var o = Reflect(typeof(WholeEmbed), "embed");
        o["description"] = Desc["page.embed"];
        return o;
    }

    private static JsonObject Reflect(Type t, string prefix)
    {
        var props = new JsonObject();
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetCustomAttribute<System.Text.Json.Serialization.JsonExtensionDataAttribute>() is not null) continue;
            if (p.Name == "Gen") continue;   // 自动产物，作者不写
            if (p.Name == "Html") continue;  // 构建期从 src 读入的正文，作者不写（mcp schema 也不暴露）
            var name = JsonName(p);
            props[name] = PropSchema(p.PropertyType, prefix + "." + name, p);
        }
        return new JsonObject { ["type"] = "object", ["additionalProperties"] = false, ["properties"] = props };
    }

    private static JsonNode PropSchema(Type t, string key, PropertyInfo? p)
    {
        var d = Desc.GetValueOrDefault(key, "");
        if (d.Length == 0 && p is not null) d = p.Name;
        var parts = key.Split('.');
        var enumKey = Enums.ContainsKey(key) ? key
            : Enums.ContainsKey(parts[^1]) ? parts[^1]
            : parts[0] + "." + parts[^1];
        if (t == typeof(string) && Enums.ContainsKey(enumKey)) return EnumSchema(enumKey, d);
        if (t == typeof(string))
        {
            var so = Str(d);
            // 算式字段（坐标 x/y、orbit deg、读数 expr）：数字或字符串都合法（NormalizeYamlJson 会把纯数字转数值）
            var leaf = key.Split('.').Last();
            if (leaf is "x" or "y" or "deg" or "expr") so["type"] = new JsonArray("string", "number");
            return so;
        }
        if (t == typeof(bool)) return new JsonObject { ["type"] = "boolean", ["description"] = d };
        if (t == typeof(double) || t == typeof(int) || t == typeof(long)) return Num(d);
        if (t == typeof(List<string>)) return Arr(Str(""), d);
        if (t == typeof(List<double>)) return Arr(Num(""), d);
        if (t == typeof(List<int>) || t == typeof(List<long>)) return Arr(Num(""), d);
        if (t == typeof(List<List<double>>)) return Arr(Arr(Num(""), ""), d);
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
        {
            var arg = t.GetGenericArguments()[0];
            if (arg.IsGenericType && arg.GetGenericTypeDefinition() == typeof(List<>))
            {
                var inner = arg.GetGenericArguments()[0];
                return Arr(Arr(inner == typeof(WholeTableCell) ? CellSchema() : Reflect(inner, parts[^1]), ""), d);
            }
            return Arr(Reflect(arg, parts[^1]), d);
        }
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            return new JsonObject { ["type"] = "object", ["description"] = d, ["additionalProperties"] = Num("") };
        if (t.IsClass && t != typeof(object))
        {
            var o = Reflect(t, parts[^1]);
            o["description"] = d;
            return o;
        }
        return Str(d);
    }

    private static string JsonName(PropertyInfo p) =>
        p.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>()?.Name
        ?? System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(p.Name);

    private static JsonObject Str(string d) => new() { ["type"] = "string", ["description"] = d };
    private static JsonObject Num(string d) => new() { ["type"] = "number", ["description"] = d };
    private static JsonObject Arr(JsonNode items, string d) => new() { ["type"] = "array", ["items"] = items, ["description"] = d };
    private static JsonObject EnumSchema(string key, string d)
    {
        var o = new JsonObject { ["type"] = "string", ["description"] = d };
        if (Enums.TryGetValue(key, out var vals)) o["enum"] = new JsonArray(vals.Select(v => (JsonNode)v).ToArray());
        return o;
    }

    // ── guide / cards / bundle ──
    private static string BuildGuide(JsonObject schema, Dictionary<string, string> examples)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Nova 课件写作规范（guide）");
        sb.AppendLine();
        sb.AppendLine($"contractVersion {ContractVersion} · Nova {typeof(ContractPack).Assembly.GetName().Version} · 模板 {WholeLessonHtml.TemplateVersion}");
        sb.AppendLine("本文件由 Nova 从注册表/模型编译生成，**不要手改**；升级后自动更新。机器校验用 schema.json，示例见 examples/。");
        sb.AppendLine();
        sb.AppendLine("## 1. 流程与双闸校验");
        sb.AppendLine("教案 md（可选）→ lesson.yaml（本规范）→ Nova「按规格装配」0 模型调用 → 播放/编辑。");
        sb.AppendLine("交付前两道闸：① schema.json 结构校验（未知键/类型/enum）；② Nova Check 语义校验（点名解不到、互斥、画读一致、版面预算）。两者都过才算合规。");
        sb.AppendLine();
        sb.AppendLine("## 2. YAML 子集（Nova 只认这些写法）");
        sb.AppendLine("- 映射/列表/标量/`|`与`>`块文本/行内 `{k: v}` 与 `[a, b]`；**无锚点/别名/标签/多文档**。");
        sb.AppendLine("- 列表项可与父键同缩进；多行引号标量允许（双引号内 `\\n` 换行、`\\\\(` 还原 LaTeX）。");
        sb.AppendLine("- 行内列表里可套行内映射：`- [\"年级\", {t: \"课外小组\", span: 2}]`。");
        sb.AppendLine("- 数字字符串会被转数值；坐标算式/deg 算式保持字符串（含 v 或运算符）。");
        sb.AppendLine("- 反例：`&anchor`/`*ref`、`!!str`、tab 缩进、`---` 多文档 → 解析失败整页丢。");
        sb.AppendLine();
        sb.AppendLine("## 3. meta 与页级字段");
        sb.AppendLine(FieldTable(schema, "meta"));
        sb.AppendLine(FieldTable(schema, "page"));
        sb.AppendLine();
        sb.AppendLine("### 封面（type: cover）调整");
        sb.AppendLine("- 封面是整课级版式，由 meta 里的封面字段控制，不要去翻生成的 HTML 模板：`cover_variant`（或 `coverVariant`）= `A` 左对齐 / `B` 居中对称（老师要求「封面居中 / 对称」改成 B）；`brand` / `edition` / `lesson_no` / `lesson_name` / `period` / `org` 是封面各行文字；`cover_watermark` 是右下水印公式；`cover_scales` 是各行字号倍率（键 brand/edition/chapter/no/lesson/period/org/wm，0.5–2.5）。");
        sb.AppendLine("- 推荐直接调用 `deck.cover`（只传要改的字段，如 {variant:\"B\"}，其余保留）；也可以 `deck.page` 读出 `pageYaml`（已含封面 meta 字段），改 meta 后把整份 `pageYaml` 传回 `deck.edit_page`。");
        sb.AppendLine();
        sb.AppendLine("### define 页（定义卡）规则");
        sb.AppendLine("- define 页的黄色框是「定义卡」：正文只放教材原话的定义 / 法则 / 结论（陈述句）；数学定义必须与教材原文一致，不得自编、改写或加戏（最多删去举例）。");
        sb.AppendLine("- 不要用 define 卡承载提问 / 追问 / 辨析 / 练习（如「请判断…」「请问…」「…吗？」「试一试」）；这些用 predict / practice / demo 页，Nova 装配时会把提问内容自动改成练习页。");
        sb.AppendLine("- 只是提示 / 方法 / 情境 / 类比的重点框，写 boxCaption（提示 / 方法 / 情境 / 类比…），不要沿用默认的「定义」标题。");
        sb.AppendLine();
        sb.AppendLine("## 4. 元素卡片索引");
        foreach (var e in DeckExtras.All) sb.AppendLine($"- cards/{e.Key}.md — {e.Name}");
        sb.AppendLine("- cards/geo.md — 几何画布（构造点/图元/标注/动画/orbit/变换）");
        sb.AppendLine("- cards/widget.md — 交互件（slider/drag-sort）");
        sb.AppendLine("- cards/reveals.md — 揭示卡（规范解答）");
        sb.AppendLine();
        sb.AppendLine("## 5. Check 报错 → 规则 → 修法");
        sb.AppendLine("| 报错前缀 | 修法 |");
        sb.AppendLine("|---|---|");
        sb.AppendLine("| 坐标算式不对 | 坐标/deg 只许数字+v+四则+括号；orbit 要 center 可解、r∈(0,100]、与 x/y 二选一 |");
        sb.AppendLine("| 变换点名解不到 | center/from/to 先在 objects 声明 |");
        sb.AppendLine("| 折痕点名解不到 | axis/crease/side 引用的点名先声明 |");
        sb.AppendLine("| 几何动画参数不对 | 按 anim 种类补参数（见 cards/geo.md） |");
        sb.AppendLine("| 几何显隐窗口写错 | until = 第几拍消失：0/不写=永久可见，必须 ≥ step 且 ≤8；页面会自动多一拍显示擦除后终态 |");
        sb.AppendLine("| 滑块探究件参数不对 | min<max、step 整除、initial 对齐、字数上限、expr 白名单 |");
        sb.AppendLine("| 揭示对不上题干 | reveal.on / 箭头左半边须在本页题干或卡片里 |");
        sb.AppendLine("| 标题重复 | 改页标题 |");
        sb.AppendLine("| 并列条目过多 | >6 条拆页 |");
        sb.AppendLine("| 对比卡不是两张 | compare 恰好 2 张；3 张以上用 cardGrid |");
        sb.AppendLine("| 卡片小图… | objects 只写 point + 字面 x/y；shapes 用基础图元（曲线用 polyline）；marks 只 angle/right/tick；去 anim/step/duration；点名先在 objects 声明；7–8 卡全配图拆页 |");
        sb.AppendLine("| 表格… | 每行列跨度之和相等、列 2–7、含表头 ≤10 行、span 只在表头 |");
        sb.AppendLine("| 缺图 / 图宽 | figures 与题干图号对应；并排 width 0.15–0.45 |");
        sb.AppendLine("| 缺包间 / 包间参数 | embed.src 相对 lesson.yaml 存在、是 ≤5MB 的 .html；只收本地自包含单文件（外链素材要内联）；layout 用 bottom/top/right/left；height 0–1 |");
        sb.AppendLine("| 时长偏差 | 页分钟合计与 meta.duration 差 >1 |");
        sb.AppendLine();
        sb.AppendLine("## 6. 自检清单");
        sb.AppendLine("1. schema 校验 0 error；2. Nova 装配日志 Check 0 issue；3. 播放逐页：揭示闸门/交互/动画终帧不泄底；");
        sb.AppendLine("4. 滑块页画读一致（画出的角/长度 == 读数）；5. 1600×900 展开到末步无溢出角标；6. 老课件零影响（只加可选字段）。");
        sb.AppendLine();
        sb.AppendLine("说明：课件编辑器里老师的后编辑（自由图形 / 自由图片 / 裁剪 / 分栏容器 / 调序 / 教学环节修改 / 自由画布）只保存在课件 sidecar，不属于 lesson.yaml 契约；重新导入 yaml、重新生成或模型修订时 Nova 会自动三方合并保留这些编辑与新 yaml 更新；同一字段双方都改时弹窗按页让老师选择以 yaml 还是自己的修改为准（仅覆盖冲突字段）。");
        sb.AppendLine();
        sb.AppendLine("## 7. 随包示例");
        foreach (var n in examples.Keys) sb.AppendLine($"- examples/{n}.yaml");
        return sb.ToString();
    }

    private static string FieldTable(JsonObject schema, string layer)
    {
        var props = layer == "meta"
            ? (JsonObject)schema["properties"]!["meta"]!["properties"]!
            : (JsonObject)schema["properties"]!["slides"]!["items"]!["properties"]!;
        var sb = new StringBuilder();
        sb.AppendLine($"### {layer}");
        sb.AppendLine("| 键 | 类型 | 说明 |");
        sb.AppendLine("|---|---|---|");
        foreach (var (k, v) in props)
        {
            var o = (JsonObject)v!;
            var ty = o["type"]?.ToString() ?? "object";
            if (o["enum"] is JsonArray en) ty = "enum: " + string.Join("/", en.Select(x => x!.ToString()));
            sb.AppendLine($"| {k} | {ty} | {o["description"]} |");
        }
        return sb.ToString();
    }

    private static Dictionary<string, string> BuildCards(JsonObject schema)
    {
        var cards = new Dictionary<string, string>(StringComparer.Ordinal);
        var pageProps = (JsonObject)schema["properties"]!["slides"]!["items"]!["properties"]!;
        foreach (var e in DeckExtras.All)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# {e.Name}（{e.Key}）");
            sb.AppendLine($"编步顺序 {e.Order}；{(e.BeforeReveal ? "排在揭示之前" : "排在揭示之后")}。");
            if (pageProps[e.Key] is JsonObject ps) sb.AppendLine(FieldTableOf(ps));
            sb.AppendLine("示例：见 examples/ 与金标准；字段语义以 schema.json 的 description 为准。");
            cards[e.Key] = sb.ToString();
        }
        var geo = new StringBuilder();
        geo.AppendLine("# 几何画布（geo）");
        geo.AppendLine(FieldTableOf((JsonObject)pageProps["geo"]!));
        geo.AppendLine("## 硬规则");
        geo.AppendLine("- 坐标一律 Nova 解算：构造点写 type+引用，别手算；names 优先于 pts。");
        geo.AppendLine("- 几何能力选型（按意图）：折成正方体/长方体、展开图→立体（多面多铰链）→ anim: net；任意摆法的 6 格给 cells（点可写点名 [A,B,C,D] 或坐标 [x,y]），Nova 自动判合法/反例；一格一格叠回（直条/田字/凹字折不拢）→ anim: stack + cells（2–8 格）；单折痕（折角/对折/折纸/角平分线）→ reflect；平移/旋转/位似 → translate/spin/dilate；点动成线/线动成面/旋转体 → point/line/plane/rotate。");
        geo.AppendLine("- 反例也是合法课件：1×6 直条/田字/凹字不是展开图，用 net（自动标重叠/不闭合）或 stack（6 层叠在同一位置）展示它折不拢；不要改用 reflect 一面一面拼。");
        geo.AppendLine("- orbit：B = O + r·(cos deg°, −sin deg°)，deg 正=逆时针、0°=正东；不 clamp；与 x/y 互斥；禁嵌套。");
        geo.AppendLine("- 变换 translate/spin/dilate：像由 Nova 生成（A′）；fixed:true = 不动参照；被变换图元用 names。");
        geo.AppendLine("- 动画拍序：原图第 1 拍、动画第 2 拍；像/结果进页不泄底；widget 页 geo 进页全画。");
        geo.AppendLine("- 滑块联动：坐标/deg 算式只许数字+v+四则+括号；读数 expr 另限 k±v/v±k/k×v/纯常数。");
        cards["geo"] = geo.ToString();
        var w = new StringBuilder();
        w.AppendLine("# 交互件（widget）");
        w.AppendLine(FieldTableOf((JsonObject)pageProps["widget"]!));
        w.AppendLine("slider 常驻进页就在、foot 走揭示、翻页值保留；drag-sort 到步才出现、检查三次才标错。");
        cards["widget"] = w.ToString();
        var rv = new StringBuilder();
        rv.AppendLine("# 揭示卡（reveals）");
        rv.AppendLine("规范解答：解：开头、一行一步、末条结论；学生先做的页 steps/answer 留空。");
        rv.AppendLine("字符串或 {on, text, scale, font, color}；on/箭头左半边须在本页题干或卡片里（否则 Check 报配错题）；scale（0.6–2）调字号、font 英文系统字体名、color 语义色 hot/ok/accent/kw/box/ink。");
        cards["reveals"] = rv.ToString();
        return cards;
    }

    private static string FieldTableOf(JsonObject o)
    {
        var sb = new StringBuilder();
        sb.AppendLine("| 键 | 类型 | 说明 |");
        sb.AppendLine("|---|---|---|");
        if (o["properties"] is JsonObject props)
            foreach (var (k, v) in props)
            {
                var vo = (JsonObject)v!;
                var ty = vo["type"]?.ToString() ?? "object";
                if (vo["enum"] is JsonArray en) ty = "enum: " + string.Join("/", en.Select(x => x!.ToString()));
                sb.AppendLine($"| {k} | {ty} | {vo["description"]} |");
            }
        return sb.ToString();
    }

    private static string BuildBundle(string guide, string schemaText, Dictionary<string, string> examples)
    {
        var sb = new StringBuilder();
        sb.AppendLine(guide);
        sb.AppendLine();
        sb.AppendLine("## 附 A：schema.json（机器校验）");
        sb.AppendLine("```json");
        sb.AppendLine(schemaText);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("## 附 B：精选示例");
        foreach (var n in new[] { "lesson-5.1.1", "widget-slider-orbit", "geo-transform" })
            if (examples.TryGetValue(n, out var t))
            {
                sb.AppendLine($"### examples/{n}.yaml");
                sb.AppendLine("```yaml");
                sb.AppendLine(t);
                sb.AppendLine("```");
            }
        return sb.ToString();
    }

    // ── 提示词出口（P1：内置模型与外部作者消费同一份规范）──
    public static string[] PageTypeWhitelist => Enums["page.type"];

    /// <summary>元素/几何/交互的硬规则块（从 Enums + 注册表派生）；注入 JSON 正文提示词。</summary>
    public static string PromptRules()
    {
        var sb = new StringBuilder();
        sb.AppendLine("【Nova 契约硬规则（编译自规范包 v" + ContractVersion + "）】");
        sb.AppendLine("- 页型白名单：" + string.Join(" / ", Enums["page.type"]) + "。");
        sb.AppendLine("- 页级元素：" + string.Join("、", DeckExtras.All.Select(e => e.Key + "(" + e.Name + ")")) + "；插件：" + string.Join("、", RendererPlugins.All.Select(p => p.Type)) + "。");
        sb.AppendLine("- geo.anim 白名单：" + string.Join(" / ", Enums["geo.anim"]) + "；图元类型：" + string.Join(" / ", Enums["shape.type"]) + "；标注：" + string.Join(" / ", Enums["mark.type"]) + "。");
        sb.AppendLine("- 构造点类型：" + string.Join(" / ", Enums["object.type"]) + "；坐标一律 Nova 解算，图元用 names 引用点名，别手算坐标。");
        sb.AppendLine("- geo.anim 选型：折成正方体/长方体、展开图→立体（多面多铰链）→ net；任意摆法的 6 格给 cells（6 个四点多边形，点可写点名如 [A,B,C,D] 或 [x,y]），Nova 自动判合法/反例，不用记 11 种编号；一格一格叠回（直条/田字/凹字折不拢）→ stack + cells（2–8 格）；单折痕（折角/对折/折纸/角平分线）→ reflect；平移/旋转/位似 → translate/spin/dilate；点动成线/线动成面/旋转体 → point/line/plane/rotate。");
        sb.AppendLine("- 反例也是合法课件：1×6 直条/田字/凹字不是展开图，用 net（自动标重叠）或 stack（叠在同一个位置）展示它折不拢，不要改用 reflect 一面一面拼。");
        sb.AppendLine("- cardGrid 的「看图判断/看图选择」页：给每张卡的 geo 配静态小图（objects 只写 point + 字面 x/y，shapes 只许 point/segment/line/ray/polygon/polyline/rect/circle/arc，marks 只许 angle/right/tick）；曲线用 polyline 多点近似；卡片小图恒为全画，不要写 anim / step / until / duration。");
        sb.AppendLine("- 度数 / 长度文字压线：优先调 mark.radius（弧大小）或 labelDx / labelDy（版面百分比微调，0=自动），不要靠加空格挪字。");
        sb.AppendLine("- 图元显隐窗口：shapes / marks 可写 until（第几拍消失，≥ step 且 ≤8，不写=永久可见）；「先画辅助线 → 擦掉 → 只留结果」（五角星擦去多余的线、角平分线藏辅助弧）用它，页面会自动多一拍显示擦除后的终态，不要拆成两页。");
        sb.AppendLine("- 外部教具（包间）：重交互 3D / 仿真 / 互动演示做成一份自包含 HTML（零外链、断网可用、按容器自适应大小），页级写 embed: {src, caption, layout, height}（src 相对 lesson.yaml，构建时内联）；不要用它放视频 / 普通图片，也不要写 anim / step。写 HTML 前先调 aid.guide 读规范与骨架模板（主题用 data-theme / nova-theme、投影关键文字 ≥24–28px、右下角全屏按钮、按钮位置固定、提示不要夹在按钮之间），并按 aid.write → aid.lint → aid.render_matrix → aid.verify_visual → aid.import 走完质检。");
        sb.AppendLine("- orbit：{center,r,deg}，deg 正=逆时针、0°=正东；与 x/y 互斥；center 禁嵌套；r∈(0,100]。");
        sb.AppendLine("- 变换 translate/spin/dilate：像由 Nova 生成；fixed:true=不动参照；被变换图元必须 names。");
        sb.AppendLine("- widget.kind：" + string.Join(" / ", Enums["widget.kind"]) + "；slider 读数 expr 只许 k±v / v±k / k×v / 纯常数；坐标/deg 算式只许数字+v+四则+括号。");
        sb.AppendLine("- 滑块页 geo 进页全画（step 忽略）；reveals 走揭示闸门＝规范解答（解：开头、一行一步、末条结论）。");
        sb.AppendLine("- 题面三要素：条件 + 明确问句 + 答案；items 用全角｜徽章；>6 条拆页；compare 恰好 2 张、3 张以上用 cardGrid。");
        sb.AppendLine("- 排版微调（字太小/版面太空）：compare / cardGrid / items / footer / steps / table / distribute / errorPair 可在页级写 <元素>Scale（0.6–2，默认 1）与 <元素>Font（英文系统字体名，如 KaiTi / SimSun / Microsoft YaHei）；reveals 每条可写 {on, text, scale, font, color}；卡片 tone 用 blue / green / red / amber。");
        sb.AppendLine("- 封面（type: cover）是整课级版式，改封面不要搜 HTML 模板：优先用 deck.cover（variant: A 左对齐 / B 居中对称；watermark；scales；brand/edition/lessonNo/lessonName/period/org）；也可改 deck.page 返回的 pageYaml 里 meta 的 cover_variant / cover_watermark / cover_scales / brand / edition / lesson_no / lesson_name / period / org 后用 deck.edit_page 回写。");
        sb.AppendLine("- define 页（定义卡）只放教材原话的定义 / 法则 / 结论（陈述句）：数学定义不得自编或改写；提问 / 辨析 / 练习不要用 define（用 predict / practice / demo）；非定义提示框写 boxCaption（提示/方法/情境…）。");
        return sb.ToString();
    }

    /// <summary>「模型写规格」上下文：guide + schema + 一份完整示例（单源，随升级自动变）。</summary>
    public static string SpecContext()
    {
        var files = Build();
        var sb = new StringBuilder();
        sb.AppendLine(Encoding.UTF8.GetString(files["guide.md"]).TrimStart('\uFEFF'));
        sb.AppendLine();
        sb.AppendLine("【schema.json（机器校验口径，未知键/类型/enum 都按它拒）】");
        sb.AppendLine(Encoding.UTF8.GetString(files["schema.json"]));
        sb.AppendLine();
        sb.AppendLine("【完整示例（照这个结构写）】");
        sb.AppendLine(Encoding.UTF8.GetString(files["examples/lesson-5.1.1.yaml"]));
        return sb.ToString();
    }

    /// <summary>修复轮提示词：把双闸报错喂回模型，只要求输出修正后的完整 yaml。</summary>
    public static string RepairPrompt(string yaml, List<string> errors)
    {
        var sb = new StringBuilder();
        sb.AppendLine("上一版 lesson.yaml 未通过 Nova 双闸校验，报错如下：");
        foreach (var e in errors.Take(20)) sb.AppendLine("- " + e);
        sb.AppendLine();
        sb.AppendLine("请只输出修正后的**完整** lesson.yaml（不要围栏、不要解释、不要省略未改部分）。");
        sb.AppendLine("提示：可选字段（lessonNo / lessonName / period / brand / edition / org / coverVariant / coverWatermark / coverScales，也兼容 lesson_no / lesson_name / cover_variant / cover_watermark / cover_scales）不确定就整行删掉；字符串字段的值一律用双引号包起来（如 lessonNo: \"1\"），不要写成数字。");
        sb.AppendLine("修报错的同时保持其余内容逐字不变。上一版：");
        sb.AppendLine(yaml);
        return sb.ToString();
    }

    // ── 落盘：原子替换 + 自检自愈 ──
    public static void EnsureInstalled()
    {
        try
        {
            var files = Build();
            WriteAtomic(InstallDir, files);
            var pointer = "# Nova 写作规范入口\n\n" +
                $"contractVersion {ContractVersion} · Nova {typeof(ContractPack).Assembly.GetName().Version}\n\n" +
                "任何写作智能体（WPS 灵犀等）请读：\n" +
                "1. `contract/manifest.json` — 版本与文件清单（sha256 可自检）\n" +
                "2. `contract/guide.md` — 人读/模型读指南（YAML 子集、字段表、报错对照）\n" +
                "3. `contract/schema.json` — 机器校验\n" +
                "4. `contract/examples/*.yaml` — 随包示例（装配 0 issue 才随包）\n" +
                "5. `contract/bundle.md` — 单文件携带版（粘进任何大模型上下文即可写）\n\n" +
                "本目录为只读真源，随 Nova 更新原子替换；请勿手改。工作副本用教学平台「写作规范」面板导出。\n";
            WriteAtomic(AppContext.BaseDirectory, new Dictionary<string, byte[]> { ["NOVA-CONTRACT.md"] = Utf8(pointer, true) });
        }
        catch { /* 规范落盘失败不挡启动 */ }
    }

    public static void ExportTo(string dir)
    {
        var files = Build();
        WriteAtomic(dir, files);
        File.WriteAllText(Path.Combine(dir, "工作副本说明.md"),
            "这是导出的工作副本，可随意改/加自己的示例；真源在安装目录 contract/，随 Nova 更新。\n",
            Encoding.UTF8);
    }

    private static void WriteAtomic(string dir, Dictionary<string, byte[]> files)
    {
        Directory.CreateDirectory(dir);
        foreach (var (rel, bytes) in files)
        {
            var path = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (IOException)
            {
                // ReplaceFile 在文件被短暂占用 / 安全软件扫描时可能失败：退回复写，
                // 单个文件失败不挡后面的文件（尤其 manifest.json）落盘。
                try
                {
                    if (File.Exists(path)) File.Move(tmp, path, overwrite: true);
                }
                catch (IOException) { /* 下次启动再重试 */ }
            }
        }
    }

    /// <summary>自检：manifest 哈希对不上 = 坏/旧，返回需重写的文件数。</summary>
    public static int Verify()
    {
        try
        {
            var mf = Path.Combine(InstallDir, "manifest.json");
            if (!File.Exists(mf)) return -1;
            using var doc = JsonDocument.Parse(File.ReadAllText(mf));
            var bad = 0;
            foreach (var f in doc.RootElement.GetProperty("files").EnumerateArray())
            {
                var rel = f.GetProperty("path").GetString()!;
                var path = Path.Combine(InstallDir, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path) || Sha(File.ReadAllBytes(path)) != f.GetProperty("sha256").GetString()) bad++;
            }
            return bad;
        }
        catch { return -1; }
    }

    // ── 双闸校验：schema 结构 + Check 语义 ──
    /// <summary>只跑结构闸（未知键/类型/enum）；金标准里故意带反例页的示例用它断言。</summary>
    public static List<string> ValidateStructure(string text)
    {
        var errs = new List<string>();
        var json = DeckPlan.YamlToJsonForContract(text);
        if (json is null) { errs.Add("yaml 解析失败（不在 Nova 子集内或语法错）"); return errs; }
        WalkSchema(BuildSchema(), json, "$", errs);
        return errs;
    }

    public static List<string> ValidateYaml(string text, string baseDir = "")
    {
        var errs = new List<string>();
        var json = DeckPlan.YamlToJsonForContract(text);
        if (json is null) { errs.Add("yaml 解析失败（不在 Nova 子集内或语法错）"); return errs; }
        var schema = BuildSchema();
        WalkSchema(schema, json, "$", errs);
        // baseDir：按 yaml 所在目录解析本地 figures / embed 正文，避免带图 / 带教具的课件被误报「缺图 / 缺包间」
        var lesson = DeckPlan.BuildLessonFromYaml(text, "校验", baseDir);
        if (lesson is null) errs.Add("装配失败：读不出页（检查 slides/pages 与 YAML 子集）");
        else errs.AddRange(DeckPlan.Check(lesson, trustPlan: true).Select(x => "Check: " + x));
        return errs;
    }

    private static void WalkSchema(JsonNode? schema, JsonNode? node, string path, List<string> errs)
    {
        if (schema is not JsonObject s) return;
        if (node is null)
        {
            if (s["required"] is JsonArray req && req.Count > 0) errs.Add($"{path}: 必填缺失");
            return;
        }
        var ty = s["type"];
        var kinds = ty is JsonArray ta ? ta.Select(x => x!.ToString()).ToList() : new List<string> { ty?.ToString() ?? "" };
        bool Ok(string k) => k switch
        {
            "object" => node is JsonObject,
            "array" => node is JsonArray,
            "string" => node is JsonValue sv && sv.TryGetValue(out string? _),
            "number" => node is JsonValue nv && (nv.TryGetValue(out double _) || nv.TryGetValue(out long _)),
            "integer" => node is JsonValue iv && iv.TryGetValue(out long _),
            "boolean" => node is JsonValue bv && bv.TryGetValue(out bool _),
            _ => true,
        };
        if (!kinds.Any(Ok))
        {
            errs.Add($"{path}: 类型应为 {string.Join("/", kinds)}");
            return;
        }
        if (s["enum"] is JsonArray en && node is JsonValue ev2 &&
            !en.Any(x => string.Equals(x!.ToString(), ev2.ToString(), StringComparison.OrdinalIgnoreCase)))
            errs.Add($"{path}: 取值不在白名单（{string.Join("/", en.Select(x => x!.ToString()))}）");
        if (node is JsonObject obj)
        {
            var props = s["properties"] as JsonObject;
            var addl = s["additionalProperties"];
            foreach (var (k, v) in obj)
            {
                if (props is not null && props[k] is { } ps) WalkSchema(ps, v, path + "." + k, errs);
                else if (addl is JsonValue av && av.TryGetValue(out bool ab) && !ab)
                    errs.Add($"{path}.{k}: 未知键（规范没有这个字段）");
                else if (addl is JsonObject asch) WalkSchema(asch, v, path + "." + k, errs);
            }
            if (s["required"] is JsonArray req)
                foreach (var r in req)
                    if (!obj.ContainsKey(r!.ToString())) errs.Add($"{path}.{r}: 必填缺失");
        }
        if (node is JsonArray arr && s["items"] is { } items)
            for (var i = 0; i < arr.Count; i++) WalkSchema(items, arr[i], path + "[" + i + "]", errs);
    }
}