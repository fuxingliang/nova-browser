using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Nova.Browser;

// 整课课件「规格装配」回归：任何改动先跑这一份（docs / AGENTS.md 里的金标准）
// 用法：dotnet run --project tests/Nova.DeckRegression
// 退出码 = 失败条数（0 = 全过）

var failures = new List<string>();
void Check(bool ok, string name)
{
    Console.WriteLine((ok ? "  OK   " : "  FAIL ") + name);
    if (!ok) failures.Add(name);
}
void CheckEqual<T>(T actual, T expected, string name)
{
    var ok = EqualityComparer<T>.Default.Equals(actual, expected);
    Console.WriteLine((ok ? "  OK   " : "  FAIL ") + name + $"（实际 {actual}，期望 {expected}）");
    if (!ok) failures.Add(name);
}

var golden = Path.Combine(AppContext.BaseDirectory, "golden", "lesson-5.1.1.yaml");
if (!File.Exists(golden))
{
    Console.WriteLine("找不到金标准：" + golden);
    return 1;
}
var text = File.ReadAllText(golden, Encoding.UTF8);

Console.WriteLine("== 规格装配：5.1.1 从算式到方程 ==");
var lesson = DeckPlan.BuildLessonFromYaml(text, "5.1.1 从算式到方程（第1课时·方程）");
if (lesson is null)
{
    Console.WriteLine("  FAIL 装配返回 null");
    return 1;
}

CheckEqual(lesson.Cycles.Count, 5, "环节数 = 5");
CheckEqual(lesson.Cycles.Sum(c => c.Slides.Count), 14, "总页数 = 14");
CheckEqual(lesson.Duration, 45, "课时 = 45 分钟");
CheckEqual(string.Join("/", lesson.Cycles.Select(c => c.Label)), "情境导入/探究新知/例题精讲/当堂练习/小结作业", "环节顺序");
CheckEqual(string.Join("/", lesson.Cycles.Select(c => c.Slides.Count)), "3/3/4/2/2", "每环节页数");

var slides = lesson.Cycles.SelectMany(c => c.Slides).ToList();
var titles = slides.Select(s => s.Title).ToList();
CheckEqual(titles.Count, titles.Distinct().Count(), "标题无重复");
CheckEqual(string.Join("|", titles), string.Join("|", new[]
{
    "从算式到方程", "登山追及：先估后算", "算术法 VS 方程法",
    "三个情境，三个方程", "五个式子，两个筐", "方程的定义与三处文化",
    "例1：等号两边各表示什么", "练习：只列不解", "方程的解：先估后验", "一元一次方程：三重限制",
    "含参变式：逐个试 m", "分层提高：B / C / D 组",
    "五句话小结", "分层作业与预告",
}), "页标题与顺序");

var totalMinutes = slides.Sum(s => s.Minutes);
Check(Math.Abs(totalMinutes - 45) <= 1, $"页面分钟合计 {totalMinutes:0.#} 与课时 45 相差 ≤ 1");

CheckEqual(string.Join(",", slides.Select(s => s.Reveal.Count)),
    "1,4,4,4,7,4,5,2,5,6,9,6,5,9", "每页揭示条数与规格一致");

var checkIssues = DeckPlan.Check(lesson, trustPlan: true);
CheckEqual(checkIssues.Count, 0, "页级校验零 issue" + (checkIssues.Count == 0 ? "" : "：" + string.Join("；", checkIssues)));
Check(!checkIssues.Any(x => x.Contains("版面预算")), "版面预算只是提示，不算校验失败");

// 预算提示：一页塞 9 条长揭示应给出「可能放不下」
var dense = new WholeLesson { Title = "满页", Duration = 45 };
var denseCycle = new WholeCycle { Label = "练习" };
var denseSlide = new WholeSlide { Title = "满页", Type = "practice", Do = "做", Minutes = 45 };
denseSlide.Blocks.Add(new WholeBlock { Type = "problem", Text = "求 \\(x+1=2\\) 的解。" });
for (var k = 0; k < 12; k++)
    denseSlide.Reveal.Add(new WholeReveal { Content = $"解：第 {k + 1} 步，写满一行的解答内容，用来触发版面预算提示（这一条故意写长到超过三十四个字）" });
denseCycle.Slides.Add(denseSlide);
dense.Cycles.Add(denseCycle);
Check(DeckPlan.BudgetWarnings(dense).Count > 0, "揭示太多的页会给出拆页提示");

// 每页一个题干块（封面除外），且题干逐字来自 stem
CheckEqual(slides[0].Blocks.Count, 0, "封面不带题干块");
CheckEqual(slides.Skip(1).Count(s => s.Blocks.Count == 1), 13, "其余 13 页各一个题干块");

var tracking = slides[1];
Check(tracking.Blocks.Any(b => b.Text.Contains("甲队从距大本营 1 km 的一号营地出发")), "第 2 页题干照抄规格（营地距离）");
Check(!tracking.Blocks.Any(b => b.Text.Contains("甲出发 1 小时后")), "第 2 页没有被改成「甲出发 1 小时后」");

// 拖拽页：题干在卡片之前（1.9.143 修复），步号也是题干在前
var drag = slides[4];
CheckEqual(drag.Widget?.Items.Count ?? 0, 5, "拖拽页 5 张卡");
CheckEqual(string.Join("/", drag.Widget?.Bins ?? new List<string>()), "不是方程/是方程", "两个筐");
CheckEqual(string.Join(",", (drag.Widget?.Items ?? new List<WholeWidgetItem>()).Select(i => i.Text + "->" + i.Bin)),
    "3x+5->0,3+5=8->0,x=0->1,x²−1=0->1,1/x=1->1", "卡片归筐正确（含反例）");
CheckEqual(drag.Blocks[0].Type, "problem", "拖拽页第一个块是题干");
Check(drag.WidgetStep > drag.Blocks[0].Step, $"交互件步号在题干之后（题干 {drag.Blocks[0].Step}，卡片 {drag.WidgetStep}）");

// 定义页：定义进「定义」重点框，不是只在揭示里
var def = slides[5];
Check(def.Blocks.Any(b => b.Type == "box" && b.Caption == "定义" && b.Items.Any(x => x.Contains("含有未知数的等式叫作方程"))),
    "定义页把定义放进正文（box「定义」）");

// 渲染：能构建出 HTML，关键内容在页面里，且没有旧版改题痕迹
// （数据以 JSON 内嵌，非 ASCII 会被转义成 \uXXXX，比对前先还原）
var html = WholeLessonHtml.Build(lesson);
var htmlText = System.Text.RegularExpressions.Regex.Replace(html,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
// 公式库不再内嵌进课件：引用同目录的 nova-mathjax-<hash>.js（播放缓存 / 编辑器目录写入），取不到退回 CDN
Check(html.Length > 200_000, $"渲染 HTML 体积正常（{html.Length:n0} 字符）");
Check(html.Contains("nova-mathjax-"), "课件引用外部公式库（不再是 2MB 内嵌）");
Check(!html.Contains("__MATHJAXFILE__"), "公式库文件名的占位符在编译时被替换掉");
Check(html.Contains("__novaMathReady"), "公式库加载完成后重新排版公式（首屏不等库）");
Check(html.Length < 600_000, $"单份课件不再背 2MB 公式库（{html.Length:n0} 字符）");
Check(html.Contains("api/static/mathjax/tex-svg.js") && html.Contains("cdn.jsdelivr.net"),
    "公式库兜底顺序：同目录 → 自家服务器 → jsDelivr");
Check(html.Contains("https://www.novaxingsha.com/api/static/mathjax/tex-svg.js"),
    "自家服务器那一档走域名 https（裸 IP 是自签证书，浏览器 TLS 校验过不去）");
Check(html.IndexOf("www.novaxingsha.com", StringComparison.Ordinal)
    < html.IndexOf("cdn.jsdelivr.net", StringComparison.Ordinal),
    "jsDelivr 必须排在自家服务器之后（断外网时先试校内可达的服务器）");
Check(!html.Contains("110.42.242.125"), "课件里不再出现裸 IP 地址（证书不受信）");
Check(html.Contains("function giveUp()"), "每一档都带超时兜底（不在学校时 6 秒换下一档）");
var singleFile = WholeLessonHtml.Build(lesson, inlineMathJax: true);
Check(singleFile.Length > 2_000_000 && !singleFile.Contains("api/static/mathjax"),
    $"导出单文件把公式库整段内联（可离线分发，{singleFile.Length:n0} 字符）");

// dll 瘦身：程序集里嵌的是 gzip（MathJax / 更新日志），运行时解压——这两条防「压了但没嵌进去」
{
    var asm = typeof(WholeLessonHtml).Assembly;
    using var mjStream = asm.GetManifestResourceStream("Nova.tex-svg.js.gz");
    Check(mjStream is not null, "公式库以 gzip 资源内嵌（不再明文塞进 dll）");
    if (mjStream is not null)
    {
        using var mjGz = new System.IO.Compression.GZipStream(mjStream, System.IO.Compression.CompressionMode.Decompress);
        using var mjReader = new StreamReader(mjGz, Encoding.UTF8);
        var js = mjReader.ReadToEnd();
        Check(js.Length > 2_000_000 && js.Contains("MathJax"), $"内嵌公式库（gzip）解压正常（{js.Length:n0} 字符）");
    }
    using var gzStream = asm.GetManifestResourceStream("Nova.Browser.Changelog.json.gz");
    Check(gzStream is not null, "更新日志以 gzip 资源内嵌");
    if (gzStream is not null)
    {
        using var gz = new System.IO.Compression.GZipStream(gzStream, System.IO.Compression.CompressionMode.Decompress);
        using var doc = System.Text.Json.JsonDocument.Parse(gz);
        var items = doc.RootElement.TryGetProperty("items", out var arr) ? arr.GetArrayLength() : 0;
        Check(items > 100, $"内嵌更新日志（gzip）解压并解析出 {items} 条（JSON 里不能有单反斜杠）");
    }
}
Check(htmlText.Contains("登山队沿同一条路线同时向一山峰进发"), "HTML 含第 2 页题干");
Check(htmlText.Contains("含有未知数的等式叫作方程"), "HTML 含方程定义");
Check(!htmlText.Contains("甲出发 1 小时后"), "HTML 不含旧版改题文本");

// ── 教材插图：按 lesson.yaml 目录内嵌为 data URI，并检查图注 / anchor ──
Console.WriteLine("== 教材插图 ==");
var figPath = Path.Combine(AppContext.BaseDirectory, "golden", "figures.yaml");
var figDir = Path.Combine(AppContext.BaseDirectory, "golden");
var figLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(figPath, Encoding.UTF8), "插图测试", figDir);
Check(figLesson is not null, "插图 yaml 能装配");
var fig = figLesson?.Cycles.SelectMany(c => c.Slides).SelectMany(s => s.Figures).FirstOrDefault();
Check(fig is not null && fig.Data.StartsWith("data:image/png;base64,"), "图片按 lesson.yaml 目录读入并转成 data URI");
CheckEqual(fig?.Caption, "图 5.1-2", "图注与教材一致");
var figIssues = DeckPlan.Check(figLesson!, trustPlan: true);
Check(!figIssues.Any(x => x.Contains("缺图")), "有图时不报缺图");
var figHtml = WholeLessonHtml.Build(figLesson!);
Check(figHtml.Contains("data:image/png;base64,"), "HTML 内嵌图片（单文件）");

var noDir = DeckPlan.BuildLessonFromYaml(File.ReadAllText(figPath, Encoding.UTF8), "插图测试");
var noDirIssues = noDir is null ? new List<string>() : DeckPlan.Check(noDir, trustPlan: true);
Check(noDirIssues.Any(x => x.Contains("缺图")), "没有图片目录时报缺图");

var anchorYaml = File.ReadAllText(figPath, Encoding.UTF8).Replace("anchor: 正方形绿地", "anchor: 三角草坪");
var anchorLesson = DeckPlan.BuildLessonFromYaml(anchorYaml, "插图测试", figDir);
var anchorIssues = anchorLesson is null ? new List<string>() : DeckPlan.Check(anchorLesson, trustPlan: true);
Check(anchorIssues.Any(x => x.Contains("anchor")), "anchor 不在题干里会报出来");

// ── 并列条目（items）：题组 / 多问 / 分层题不能静默丢题 ──
Console.WriteLine("== 并列条目 items ==");
var itemsPath = Path.Combine(AppContext.BaseDirectory, "golden", "items.yaml");
var itemsLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(itemsPath, Encoding.UTF8), "并列条目测试");
Check(itemsLesson is not null, "items yaml 能装配");
var itemsSlides = itemsLesson!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(itemsSlides.Count, 5, "items yaml 共 5 页");
CheckEqual(itemsSlides[1].Items.Count, 5, "分层页 5 条并列条目（B1/B2/C3/D4/D5）");
CheckEqual(itemsSlides[1].Items[0], "B1｜\\((m-3)x^{|m|-2}+5=0\\) 是一元一次方程，求 \\(m\\)",
    "条目逐字保留（含全角竖线与公式）");
Check(itemsSlides[1].Widget is null, "分层页不生成拖拽件");
CheckEqual(itemsSlides[1].Type, "layered", "分层页页型保持 layered，不被改成 drag-sort");
CheckEqual(itemsSlides[2].Items.Count, 2, "多问页 2 条（（1）（2））");
CheckEqual(itemsSlides[2].Items[0].Split('｜')[0], "（1）", "多问页标签是（1）");
CheckEqual(itemsSlides[3].Items.Count, 5, "作业页 5 条");
CheckEqual(itemsSlides[4].Items.Count, 0, "items: [] 的页不报错、也没有条目");
CheckEqual(drag.Items.Count, 0, "拖拽页的 items 仍是卡片，不重复成列表");

// 并列条目也编进步骤线：题干第 1 步、条目紧随其后（编辑器可点角标改）
var itemsChecked = DeckPlan.BuildLessonFromYaml(File.ReadAllText(itemsPath, Encoding.UTF8), "并列条目测试");
DeckPlan.Check(itemsChecked!, trustPlan: true);
var itemsCheckedSlides = itemsChecked!.Cycles.SelectMany(c => c.Slides).ToList();
Check(itemsCheckedSlides[1].ItemsStep > 1,
    $"并列条目编进步骤线（第 {itemsCheckedSlides[1].ItemsStep} 步，题干是第 1 步）");
Check(itemsCheckedSlides[4].FooterStep == 0 && itemsCheckedSlides[4].CompareStep == 0, "没有对比卡 / 结论条的页不占步");

var itemsHtml = WholeLessonHtml.Build(itemsLesson);
var itemsHtmlText = System.Text.RegularExpressions.Regex.Replace(itemsHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(itemsHtmlText.Contains("\"items\":[\"B1｜"), "HTML 数据里带 items（标签与全角竖线都在）");
Check(itemsHtml.Contains("<ol class=\"ilist"), "播放器模板里有 .ilist 渲染代码");
Check(itemsHtml.Contains("data-count="), "播放器模板里有 data-count（条数硬校验用）");

var tooManyYaml = """
meta: {title: 条目超限, minutes: 10}
slides:
  - title: 七条
    type: layered
    minutes: 10
    core: true
    do: 做
    stem: 完成下面 7 题。
    items: ["1｜一", "2｜二", "3｜三", "4｜四", "5｜五", "6｜六", "7｜七"]
""";
var tooMany = DeckPlan.BuildLessonFromYaml(tooManyYaml);
var tooManyIssues = tooMany is null ? new List<string>() : DeckPlan.Check(tooMany, trustPlan: true);
Check(tooManyIssues.Any(x => x.Contains("并列条目过多")), "items 超过 6 条会被报出来（必须拆页）");

// ── 导入规格时的课题对齐：meta.title 是权威，界面上的旧课题不能顶掉它 ──
Console.WriteLine("== 规格 meta 与课题对齐 ==");
var metaOfGolden = DeckPlan.ReadYamlMeta(text);
CheckEqual(metaOfGolden.Title, "5.1.1 从算式到方程（第1课时·方程）", "规格 meta.title 能单独读出");
CheckEqual(metaOfGolden.Chapter, "第五章 一元一次方程", "规格 meta.chapter 能单独读出");
var metaOfItems = DeckPlan.ReadYamlMeta(File.ReadAllText(itemsPath, Encoding.UTF8));
CheckEqual(metaOfItems.Grade, "七年级", "规格 meta.grade 能单独读出");
CheckEqual(metaOfItems.Subject, "数学", "规格 meta.subject 能单独读出");
CheckEqual(DeckPlan.ReadYamlMeta("这不是 yaml").Title, "", "非 YAML 文本不报错、返回空课题");
// 装配时传了旧课题（模拟「重新生成」带进来的上一节课），标题仍取规格里的 meta.title
var staleTopic = DeckPlan.BuildLessonFromYaml(File.ReadAllText(itemsPath, Encoding.UTF8), "5.1.1 从算式到方程（第1课时·方程）");
CheckEqual(staleTopic!.Title, "并列条目测试", "旧课题不会顶掉规格里的 title");
CheckEqual(DeckPlan.BuildLessonFromYaml(tooManyYaml, "老师自己填的课题")!.Title, "条目超限", "行内 meta 写法也认 title");

// ── \n 换行与 YAML 转义：题干里的（1）\n（2）必须真的分成两行 ──
Console.WriteLine("== \\n 换行与 YAML 转义 ==");
var nlYaml = """
meta: {title: 换行测试, minutes: 10}
slides:
  - title: 多问
    type: practice
    minutes: 10
    core: true
    do: 做
    stem: "（1）设学生数为 \\(x\\)。\n（2）边长 \\(x\\) m，\\(a\\ne 0\\)。"
    reveals: ["（1）\\(x=2\\)；（2）\\(x=5\\)"]
  - type: practice
    minutes: 0
    do: 读题
    stem: "第一行标题\n第二行正文"
    reveals: ["答案"]
""";
var nlLesson = DeckPlan.BuildLessonFromYaml(nlYaml);
Check(nlLesson is not null, "含 \\n 的 stem 能装配");
var nlSlides = nlLesson!.Cycles[0].Slides;
var nlStem = nlSlides[0].Blocks.FirstOrDefault(b => b.Type == "problem")?.Text ?? "";
CheckEqual(nlStem, "（1）设学生数为 \\(x\\)。\n（2）边长 \\(x\\) m，\\(a\\ne 0\\)。",
    "\\n 还原成换行，\\( 与 \\ne 不被误转");
CheckEqual(nlStem.Split('\n').Length, 2, "题干保留两行");
Check(!nlSlides[1].Title.Contains('\n'), $"没有 title 的页，标题只取第一行（实际「{nlSlides[1].Title}」）");

var rawYaml = """
meta: {title: 字面换行, minutes: 5}
slides:
  - title: 裸标量
    type: practice
    minutes: 5
    core: true
    do: 做
    stem: '（1）先算 3+5；\n（2）再算 8−3。'
    reveals: ["（1）8；（2）5"]
""";
var rawLesson = DeckPlan.BuildLessonFromYaml(rawYaml);
var rawStem = rawLesson!.Cycles[0].Slides[0].Blocks.FirstOrDefault(b => b.Type == "problem")?.Text ?? "";
Check(rawStem.Contains("\\n"), "单引号里的字面 \\n 原样保留（渲染层当换行）");
var rawHtml = WholeLessonHtml.Build(rawLesson);
Check(rawHtml.Contains("replace(/\\\\n(?![A-Za-z])/g"), "播放器 rich() 有「字面 \\n → 换行」兜底（不误伤 \\ne / \\nabla）");

// ── 对比卡（compare）：两张卡并排 + 中间 VS ──
Console.WriteLine("== 对比卡 compare ==");
var cmpPath = Path.Combine(AppContext.BaseDirectory, "golden", "compare.yaml");
var cmpLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(cmpPath, Encoding.UTF8), "对比卡测试");
Check(cmpLesson is not null, "compare yaml 能装配");
var cmpSlides = cmpLesson!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(cmpSlides.Count, 3, "compare yaml 共 3 页");
var cmpA = cmpSlides[0];
CheckEqual(cmpA.Compare.Count, 2, "方法对比页两张卡");
CheckEqual(cmpA.Compare[0].Head, "加减", "卡 1 标题");
CheckEqual(cmpA.Compare[0].Mark, "①", "卡 1 徽章");
CheckEqual(cmpA.Compare[0].Tone, "blue", "blue 原样保留");
CheckEqual(cmpA.Compare[1].Tone, "green", "green 原样保留");
CheckEqual(cmpA.Compare[1].Tag, "除法有条件", "卡 2 胶囊");
CheckEqual(cmpA.Compare[1].Formula, "\\(ac=bc\\)；\\(\\frac{a}{c}=\\frac{b}{c}\\)", "卡 2 公式条逐字保留");
CheckEqual(cmpA.Footer, "三条无条件：加、减、乘；一条有条件：除法，除数不能为 0", "页面底部结论条");
var cmpB = cmpSlides[1];
CheckEqual(cmpB.Compare.Count, 2, "对错验证页两张卡");
CheckEqual(cmpB.Compare[0].Rows.Count, 2, "卡 1 逐行代入 2 行");
CheckEqual(cmpB.Compare[0].Result, "3.4 ≠ 4.6", "卡 1 结论行");
CheckEqual(cmpB.Compare[0].Verdict, "不是它的解", "卡 1 判定胶囊");
CheckEqual(cmpB.Compare[1].Tone, "green", "正确卡 green");
var cmpCheck = DeckPlan.BuildLessonFromYaml(File.ReadAllText(cmpPath, Encoding.UTF8), "对比卡测试");
var cmpIssues = DeckPlan.Check(cmpCheck!, trustPlan: true);
var cmpChecked = cmpCheck!.Cycles.SelectMany(c => c.Slides).ToList();
Check(cmpChecked[0].CompareStep > 0, $"对比卡编进步骤线（第 {cmpChecked[0].CompareStep} 步）");
Check(cmpChecked[2].CompareStep > 0, "三张卡页也编步（多余的不显示，校验已报错）");
CheckEqual(cmpChecked[0].ItemsStep, 0, "没有并列条目的页 itemsStep 归零");
Check((cmpChecked[0].CompareScale > 0.99), "字号默认 100%");
Check(cmpIssues.Any(x => x.Contains("对比卡不是两张") && x.Contains("三张卡")), "三张卡的页会被报出来（多余的不显示）");
Check(!cmpIssues.Any(x => x.Contains("对比卡不是两张") && x.Contains("两条性质")), "两张卡的页不误报");

var cmpHtml = WholeLessonHtml.Build(cmpLesson);
var cmpHtmlText = System.Text.RegularExpressions.Regex.Replace(cmpHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(cmpHtmlText.Contains("\"compare\":[{\"head\":\"加减\""), "HTML 数据里带 compare（两张卡）");
Check(cmpHtmlText.Contains("\"footer\":\"三条无条件"), "HTML 数据里带 footer");
Check(cmpHtmlText.Contains("\"compareStep\":"), "HTML 数据里带 compareStep（编辑器改步号用）");
Check(cmpHtmlText.Contains("\"compareScale\":"), "HTML 数据里带 compareScale（编辑器改字号用）");
Check(cmpHtml.Contains("grid-template-columns:1fr 76px 1fr"), "播放器 CSS 用 1fr 76px 1fr 双栏");
Check(cmpHtml.Contains("align-items:stretch"), "CSS 有 align-items:stretch（两卡等高）");
Check(cmpHtml.Contains(".cmp-h i{"), "CSS 有圆形徽章规则（flex:0 0 auto 防挤压）");

// ── 卡片网格 cardGrid（灵犀《Nova-卡片网格cardGrid规范》）：1–8 卡自动布局，vs 只用于 2 张对立卡 ──
Console.WriteLine("== 卡片网格 cardGrid ==");
var cgPath = Path.Combine(AppContext.BaseDirectory, "golden", "cardgrid.yaml");
var cgLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(cgPath, Encoding.UTF8), "卡片网格测试");
Check(cgLesson is not null, "cardGrid yaml 能装配");
var cgSlides = cgLesson!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(cgSlides.Count, 9, "cardGrid yaml 共 9 页（4 / 2 / 3 / 9→8 / 1 / 5 / 6 / 7 / 逐卡）");
CheckEqual(cgSlides[4].CardGrid.Count, 1, "一张卡原样落地（居中布局）");
CheckEqual(cgSlides[5].CardGrid.Count, 5, "五张卡原样落地");
CheckEqual(cgSlides[6].CardGrid.Count, 6, "六张卡原样落地");
CheckEqual(cgSlides[7].CardGrid.Count, 7, "七张卡原样落地");
Check(cgSlides[8].CardGridEach && cgSlides[8].CardGrid.Count == 3, "逐卡揭示页：3 张卡 each=true");
CheckEqual(DeckExtras.All.First(e => e.Key == "cardgrid").Beats(cgSlides[8]), 3, "逐卡揭示占 3 拍（每张一拍）");
CheckEqual(DeckExtras.All.First(e => e.Key == "cardgrid").Beats(cgSlides[0]), 1, "整组模式仍只占 1 拍");
CheckEqual(cgSlides[0].CardGrid.Count, 4, "四张卡原样落地");
CheckEqual(cgSlides[0].CardGrid[0].Head, "互质型", "卡 1 标题");
CheckEqual(cgSlides[0].CardGrid[0].Mark, "①", "卡 1 徽章");
CheckEqual(cgSlides[0].CardGrid[0].Tone, "blue", "卡 1 配色");
CheckEqual(cgSlides[0].CardGrid[3].Tone, "red", "卡 4 配色");
CheckEqual(cgSlides[0].CardGrid[3].Result, "质数记 2、3、5、7", "卡 4 结果逐字保留");
Check(!cgSlides[0].CardGridVs, "四张卡 vs=false（并列不是对立）");
Check(cgSlides[1].CardGridVs && cgSlides[1].CardGrid.Count == 2, "两张卡 vs=true（退化为对比卡）");
var cgIssues = DeckPlan.Check(cgLesson, trustPlan: true);
Check(cgIssues.Any(x => x.Contains("卡片网格 vs 用法不对") && x.Contains("三卡不能写 vs")), "3 张卡写 vs:true 会被报出来");
Check(cgIssues.Any(x => x.Contains("卡片网格超过 8 张")) && cgIssues.Any(x => x.Contains("九张卡要拆页")), "超过 8 张提示拆页");
Check(!cgIssues.Any(x => x.Contains("卡片网格") && (x.Contains("三招速算") || x.Contains("两种解法"))),
    "1–4 张卡的页不误报");
Check(cgSlides[0].CardGridStep > 0, $"卡片网格编进步骤线（第 {cgSlides[0].CardGridStep} 步）");
Check(cgSlides[0].StepCount >= cgSlides[0].CardGridStep, "卡片网格计入总步数");
Check(cgSlides[8].CardGridStep > 0 && cgSlides[8].StepCount == cgSlides[8].CardGridStep + 2,
    $"逐卡揭示编步：3 张卡从第 {cgSlides[8].CardGridStep} 步起每张一拍（总 {cgSlides[8].StepCount} 步）");
var cgHtml = WholeLessonHtml.Build(cgLesson);
var cgHtmlText = System.Text.RegularExpressions.Regex.Replace(cgHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(cgHtmlText.Contains("\"cardGrid\":[{\"head\":\"互质型\""), "HTML 数据里带 cardGrid（四张卡）");
Check(cgHtmlText.Contains("\"cardGridVs\":true"), "HTML 数据里带 cardGridVs");
Check(cgHtmlText.Contains("\"cardGridStep\":"), "HTML 数据里带 cardGridStep（编辑器改步号用）");
Check(cgHtmlText.Contains("\"cardGridEach\":true"), "HTML 数据里带 cardGridEach（逐卡揭示）");
Check(cgHtml.Contains("data-each=\"1\""), "逐卡模式渲染时写 data-each（每张卡带 .rv + data-bstep）");
Check(cgHtml.Contains("cmpCard(cgs[ci], ci, each ? base + ci : 0, true)"), "渲染逐卡时按顺序给每张卡写步号（并允许卡片小图）");
Check(cgHtml.Contains("data-edx=\"cardgrid\""), "卡片网格带 data-edx（编辑器可选中 / 双击）");
Check(cgHtml.Contains("data-cards=\"' + n +"), "渲染按卡数写 data-cards（布局由容器决定）");
Check(cgHtml.Contains("'\" data-vs=\"' + (vs ? 1 : 0) +"), "渲染写 data-vs（仅 2 卡时加 VS）");
Check(cgHtml.Contains("#body .cg[data-cards=\"4\"]{grid-template-columns:repeat(2,1fr)"), "CSS：4 卡两行两列");
Check(cgHtml.Contains("#body .cg[data-cards=\"8\"]{grid-template-columns:repeat(4,1fr)"), "CSS：7–8 卡四列");
Check(cgHtml.Contains("#body .cg[data-vs=\"1\"]{grid-template-columns:1fr 76px 1fr}"), "CSS：vs 双栏 + VS");
Check(cgHtml.Contains("--cgk:.78"), "CSS：卡多字小（最挤一档 0.78）");
Check(cgHtml.Contains("#body .cg .cmp-card{padding:calc(12px * var(--cgk))"), "CSS：卡片内边距随张数收敛");
var cgEditor = DeckEditorHtml.Build(cgHtml);
Check(cgEditor.Contains("\"key\":\"cardgrid\"") && cgEditor.Contains("\"data\":\"cardGrid\""),
    "编辑器认识 cardgrid（注册表注入：选中 / 改步号 / 删除）");
Check(cgEditor.Contains("edXCgCards") && cgEditor.Contains("edXCgVs"), "编辑器右栏有卡片网格表单（卡片 + vs 开关）");
Check(cgEditor.Contains("edXCgEach"), "编辑器右栏有揭示方式开关（整组 / 逐卡）");
Check(cgEditor.Contains("\"kind\":\"flag\""), "编辑器支持布尔开关（vs 写回真正的 true / false）");
Check(!cgHtmlText.Contains("\"geo\":{\"caption\""), "无 geo 的旧卡组不渲染卡片小图（零变化）");

// ── 卡片配图（cards[].geo）：判断题「看图判断」，静态小图复用 geo 图元 ──
Console.WriteLine("== 卡片网格配图 cardGeo ==");
var cggPath = Path.Combine(AppContext.BaseDirectory, "golden", "cardgrid-geo.yaml");
var cggLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(cggPath, Encoding.UTF8), "卡片配图测试");
Check(cggLesson is not null, "cardGrid geo yaml 能装配");
var cggSlides = cggLesson!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(cggSlides.Count, 3, "cardGeo yaml 共 3 页（四卡配图 / 旧卡组 / 反例）");
Check(cggSlides[0].CardGridEach && cggSlides[0].CardGrid.Count == 4, "四卡逐张揭示（each:true）");
Check(cggSlides[0].CardGrid.All(c => c.Geo is not null), "四张卡都解析出 geo");
CheckEqual(cggSlides[0].CardGrid[0].Geo!.Objects.Count, 3, "✓ 卡 3 个点");
CheckEqual(cggSlides[0].CardGrid[0].Geo!.Shapes.Count, 2, "✓ 卡 2 条射线");
CheckEqual(cggSlides[0].CardGrid[0].Geo!.Marks.Count, 1, "✓ 卡 1 个角弧");
CheckEqual(cggSlides[0].CardGrid[2].Geo!.Shapes.Count, 2, "曲线卡：一条射线 + 一条 polyline");
CheckEqual(cggSlides[0].CardGrid[2].Geo!.Shapes[1].Pts.Count, 5, "曲线用 polyline 5 点近似（不新造图元）");
Check(cggSlides[1].CardGrid.All(c => c.Geo is null), "无 geo 的旧卡组保持零变化");
var cggIssues = DeckPlan.Check(cggLesson, trustPlan: true);
Check(!cggIssues.Any(x => x.Contains("卡片小图") && x.Contains("辨析")), "四张配图卡不误报");
Check(cggIssues.Any(x => x.Contains("卡片小图不支持动画") && x.Contains("写了动画")), "卡片小图写 anim / duration 会被报出来");
Check(cggIssues.Any(x => x.Contains("卡片小图图元不支持") && x.Contains("midpoint")), "卡片小图用构造点会被报出来");
Check(cggIssues.Any(x => x.Contains("卡片小图不支持分档") && x.Contains("分档出现")), "卡片小图 step>1 会被报出来");
var cggYaml = DeckYaml.Write(cggLesson);
Check(cggYaml.Contains("geo: {") && cggYaml.Contains("type: ray"), "转回 yaml 时卡片 geo 不丢");
var cggAgain = DeckPlan.BuildLessonFromYaml(cggYaml, "卡片配图往返");
var cggAgainSlides = cggAgain is null ? new List<WholeSlide>() : cggAgain.Cycles.SelectMany(c => c.Slides).ToList();
Check(cggAgainSlides.Count == 3 && cggAgainSlides[0].CardGrid[0].Geo?.Shapes.Count == 2 &&
      cggAgainSlides[0].CardGrid[2].Geo?.Shapes[1].Pts.Count == 5, "yaml 往返后卡片 geo 结构不变");
var cggHtml = WholeLessonHtml.Build(cggLesson);
var cggHtmlText = System.Text.RegularExpressions.Regex.Replace(cggHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(cggHtmlText.Contains("\"geo\":{\"caption\""), "HTML 播放数据里下发卡片 geo");
Check(cggHtml.Contains("data-mini=\"1\""), "卡片小图用 mini 画布渲染");
Check(cggHtml.Contains("cmp-fig"), "卡片内插了图区容器（head 之下、body 之上）");
Check(cggHtml.Contains("#body .cg .cmp-fig{"), "CSS：卡片图区固定高度预算");
Check(cggHtml.Contains("canvas.geocv"), "小图复用 geo 画布（同一套渲染管线）");
var cggEditor = DeckEditorHtml.Build(cggHtml);
Check(cggEditor.Contains("edXCgCards"), "编辑器卡片表单仍在（卡片 geo 不破坏编辑）");

// ── 几何标注文字微调（labelDx / labelDy）：度数压线时老师可挪，且往返不丢 ──
var mkGeoYaml = """
meta: {title: 标注微调, minutes: 3}
slides:
  - title: 角的度数
    minutes: 3
    geo:
      objects:
      - {id: O, type: point, x: 20, y: 70}
      - {id: A, type: point, x: 80, y: 70}
      - {id: B, type: point, x: 60, y: 30}
      marks:
      - {type: angle, at: O, from: A, to: B, label: "53°17'", labelDx: 8, labelDy: -4}
""";
var mkGeo = DeckPlan.BuildLessonFromYaml(mkGeoYaml, "标注微调");
Check(mkGeo is not null, "标注微调 yaml 能装配");
var mkMark = mkGeo?.Cycles.SelectMany(c => c.Slides).SelectMany(s => s.Blocks)
    .Where(b => b.Type == "geo").SelectMany(b => b.Marks).FirstOrDefault();
Check(mkMark is not null && Math.Abs(mkMark.LabelDx - 8) < 0.01 && Math.Abs(mkMark.LabelDy + 4) < 0.01,
    "labelDx / labelDy 解析进模型");
var mkHtml = mkGeo is null ? "" : WholeLessonHtml.Build(mkGeo);
var mkHtmlText = System.Text.RegularExpressions.Regex.Replace(mkHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(mkHtmlText.Contains("\"labelDx\":8") && mkHtmlText.Contains("\"labelDy\":-4"), "播放数据下发标注微调");
var mkEditor = mkGeo is null ? "" : DeckEditorHtml.Build(mkHtml);
Check(mkEditor.Contains("geoDown") && mkEditor.Contains("geoNudge") && mkEditor.Contains("__geoLbls"),
    "编辑器：几何文字标签可在画布上直接拖动 + 方向键微调（所见即所得）");
Check(!mkEditor.Contains("几何图（JSON"), "编辑器不再弹出几何 JSON 面板");
var mkYaml = mkGeo is null ? "" : DeckYaml.Write(mkGeo);
Check(mkYaml.Contains("labelDx: 8") && mkYaml.Contains("labelDy: -4"), "转回 yaml 时标注微调不丢");
var mkBack = DeckPlan.BuildLessonFromYaml(mkYaml, "标注微调往返");
var mkBackMark = mkBack?.Cycles.SelectMany(c => c.Slides).SelectMany(s => s.Blocks)
    .Where(b => b.Type == "geo").SelectMany(b => b.Marks).FirstOrDefault();
Check(mkBackMark is not null && Math.Abs(mkBackMark.LabelDx - 8) < 0.01 && Math.Abs(mkBackMark.LabelDy + 4) < 0.01,
    "yaml 往返后标注微调不变");

// 顶点字母微调（shapes[].labelDx / labelDy，数组与 labels 一一对应）
var shGeoYaml = """
meta: {title: 字母微调, minutes: 3}
slides:
  - title: 三角形
    minutes: 3
    geo:
      shapes:
      - {type: polygon, pts: [[20, 80], [50, 20], [80, 80]], labels: [A, B, C], labelDx: [3, 0, -2], labelDy: [-2, 0, 1]}
""";
var shGeo = DeckPlan.BuildLessonFromYaml(shGeoYaml, "字母微调");
Check(shGeo is not null, "顶点字母微调 yaml 能装配");
var shShape = shGeo?.Cycles.SelectMany(c => c.Slides).SelectMany(s => s.Blocks)
    .Where(b => b.Type == "geo").SelectMany(b => b.Shapes).FirstOrDefault();
Check(shShape is not null && shShape.LabelDx.Count == 3 &&
      Math.Abs(shShape.LabelDx[0] - 3) < 0.01 && Math.Abs(shShape.LabelDx[2] + 2) < 0.01 &&
      Math.Abs(shShape.LabelDy[0] + 2) < 0.01 && Math.Abs(shShape.LabelDy[2] - 1) < 0.01,
    "shapes.labelDx / labelDy 解析进模型（数组对齐 labels）");
var shHtml = shGeo is null ? "" : WholeLessonHtml.Build(shGeo);
var shHtmlText = System.Text.RegularExpressions.Regex.Replace(shHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(shHtmlText.Contains("\"labelDx\":[3,0,-2]") && shHtmlText.Contains("\"labelDy\":[-2,0,1]"),
    "播放数据下发顶点字母微调");
var shYaml = shGeo is null ? "" : DeckYaml.Write(shGeo);
Check(shYaml.Contains("labelDx: [3, 0, -2]") && shYaml.Contains("labelDy: [-2, 0, 1]"),
    "转回 yaml 时顶点字母微调不丢");
var shBack = DeckPlan.BuildLessonFromYaml(shYaml, "字母微调往返");
var shBackShape = shBack?.Cycles.SelectMany(c => c.Slides).SelectMany(s => s.Blocks)
    .Where(b => b.Type == "geo").SelectMany(b => b.Shapes).FirstOrDefault();
Check(shBackShape is not null && shBackShape.LabelDx.Count == 3 && Math.Abs(shBackShape.LabelDx[0] - 3) < 0.01,
    "yaml 往返后顶点字母微调不变");

// ── geo.until（图元显隐窗口）：先画辅助线、到点自动擦掉，只留结论（灵犀需求单）──
var untilYaml = """
meta: {title: 五角星, minutes: 6}
slides:
  - title: 画法四步
    minutes: 6
    geo:
      objects:
      - {id: O, type: point, x: 50, y: 55}
      - {id: A, type: point, x: 50, y: 15}
      - {id: C, type: point, x: 84, y: 42}
      shapes:
      - {type: circle, center: O, r: 40, step: 1, until: 6}
      - {type: ray, names: [O, A], step: 1, until: 6}
      - {type: segment, names: [A, C], step: 2}
      - {type: segment, names: [C, O], step: 6}
      marks:
      - {type: angle, at: O, from: A, to: C, label: "72°", step: 2, until: 5}
""";
var untilLsn = DeckPlan.BuildLessonFromYaml(untilYaml, "until 装配");
Check(untilLsn is not null, "until yaml 能装配");
if (untilLsn is not null) DeckPlan.CompileSteps(untilLsn);
var untilSlide = untilLsn?.Cycles.SelectMany(c => c.Slides).FirstOrDefault(s => s.Title == "画法四步");
Check(untilSlide is { StepCount: 7 }, "设了 until 页面自动多一拍（作图 7 / 7）");
var untilShapes = untilSlide?.Blocks.Where(b => b.Type == "geo").SelectMany(b => b.Shapes).ToList() ?? [];
Check(untilShapes.Count == 4 && untilShapes[0].Until == 6 && untilShapes[1].Until == 6 && untilShapes[2].Until == 0,
    "until 解析进模型；不写 = 永久可见（0）");
var untilMarks = untilSlide?.Blocks.Where(b => b.Type == "geo").SelectMany(b => b.Marks).ToList() ?? [];
Check(untilMarks.Count == 1 && untilMarks[0].Until == 5, "标注也支持 until");
var untilCheck = untilLsn is null ? [] : DeckPlan.Check(untilLsn, trustPlan: true);
Check(!untilCheck.Any(x => x.Contains("显隐窗口")),
    "until 合法时不被校验拦下" + (untilCheck.Count == 0 ? "" : "：" + string.Join("；", untilCheck)));
var untilHtml = untilLsn is null ? "" : WholeLessonHtml.Build(untilLsn);
Check(untilHtml.Contains("s.until > 0 && up > s.until"), "播放器带 until 显隐判据（过了 until 就藏）");
Check(untilHtml.Contains("\"until\":6") && untilHtml.Contains("\"until\":5"), "until 写进播放数据（图元 + 标注）");
var untilYamlBack = untilLsn is null ? "" : DeckYaml.Write(untilLsn);
Check(untilYamlBack.Contains("until: 6") && untilYamlBack.Contains("until: 5"), "转回 yaml 时 until 不丢");
var untilEditor = untilLsn is null ? "" : DeckEditorHtml.Build(untilHtml);
Check(untilEditor.Contains("untilStage"), "编辑器算步数也认 until（多一拍）");
// 反例：until 早于 step / until 超上限 / 卡片小图写 until
var untilBadLsn = DeckPlan.BuildLessonFromYaml(untilYaml.Replace("step: 6}", "step: 6, until: 4}"), "until 反序");
Check(untilBadLsn is not null && DeckPlan.Check(untilBadLsn, trustPlan: true).Any(x => x.Contains("显隐窗口")),
    "until 早于 step 会被报出来");
var untilHighLsn = DeckPlan.BuildLessonFromYaml(untilYaml.Replace("until: 6", "until: 9"), "until 超界");
Check(untilHighLsn is not null && DeckPlan.Check(untilHighLsn, trustPlan: true).Any(x => x.Contains("显隐窗口")),
    "until > 8 会被报出来");
var cgUntilYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "cardgrid-geo.yaml"), Encoding.UTF8)
    .Replace("step: 2}", "step: 2, until: 3}");
var cgUntilLsn = DeckPlan.BuildLessonFromYaml(cgUntilYaml, "卡片 until");
Check(cgUntilLsn is not null && DeckPlan.Check(cgUntilLsn, trustPlan: true).Any(x => x.Contains("不支持 until")),
    "卡片小图写 until 会被报出来");

// ── 画圈退出登录：一体机单指圈图会被误判成退出，触摸端改为三指 ──
var gsField = typeof(Nova.Browser.Controls.BrowserTab).GetField("GestureScript",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
var gesture = gsField?.GetValue(null) as string ?? "";
Check(gesture.Contains("e.touches.length !== 3"), "触摸画圈退出要求三指（单指圈图不再误触）");
Check(!gesture.Contains("e.touches.length !== 1"), "旧的单指画圈判据已移除");
Check(gesture.Contains("postLogout()") && gesture.Contains("isCircle(pts)"), "三指画圈识别成功仍会退出");
Check(gesture.Contains("'logout'") && gesture.Contains("mousedown"), "电脑鼠标右键画圈保持不变");


// ── 表格 table（灵犀《Nova-table 表格元素规范》）：六种形态 + 五条反例 ──
Console.WriteLine("== 表格 table ==");
var tbPath = Path.Combine(AppContext.BaseDirectory, "golden", "table.yaml");
var tbLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(tbPath, Encoding.UTF8), "表格测试");
Check(tbLesson is not null, "table yaml 能装配");
var tbSlides = tbLesson!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(tbSlides.Count, 9, "table yaml 共 9 页（六形态 + 三反例）");
Check(tbSlides[0].Table is not null, "第 1 页解析出 table");
CheckEqual(tbSlides[0].Table!.Caption, "表 4.2-1　长方体纸盒的尺寸", "表题逐字保留（含全角空格）");
CheckEqual(WholeLessonHtml.TableCols(tbSlides[0].Table!.Head[0]), 4, "横表头 4 列");
CheckEqual(tbSlides[0].Table!.Rows.Count, 2, "横表头 2 行数据");
CheckEqual(tbSlides[0].Table!.Rows[0][1].T, "\\(a\\)", "单元格里的公式逐字保留");
CheckEqual(tbSlides[2].Table!.Head.Count, 2, "双层表头 2 行");
CheckEqual(tbSlides[2].Table!.Head[0][1].Span, 2, "上层跨 2 列（span）");
CheckEqual(WholeLessonHtml.TableCols(tbSlides[2].Table!.Head[0]), 3, "双层表头按 span 累加得 3 列");
CheckEqual(WholeLessonHtml.TableCols(tbSlides[2].Table!.Head[1]), 3, "下层也是 3 列（左右都对齐）");
CheckEqual(tbSlides[3].Table!.Align.Count, 5, "留空待填表的列对齐 5 个");
CheckEqual(tbSlides[5].Table!.Highlight.Cols[1], 4, "高亮列解析（第 4 列）");
CheckEqual(tbSlides[5].Table!.Highlight.Cells[0], "1-1", "高亮单格解析");
var tbBeats = DeckExtras.All.First(e => e.Key == "table").Beats(tbSlides[0]);
CheckEqual(tbBeats, 1, "表格整件占 1 拍");
var tbIssues = DeckPlan.Check(tbLesson, trustPlan: true);
Check(tbSlides[0].TableStep > 0, $"表格编进步骤线（第 {tbSlides[0].TableStep} 步）");
Check(tbSlides[0].StepCount >= tbSlides[0].TableStep, "表格计入总步数");
Check(tbIssues.Any(x => x.Contains("表格列跨度不齐") && x.Contains("列跨度 = 3，应为 4")), "列跨度不齐会被报出来");
Check(tbIssues.Any(x => x.Contains("表格表头超过 2 行")), "表头超过 2 行会被报出来");
Check(tbIssues.Any(x => x.Contains("表格高亮越界")), "高亮越界会被报出来");
Check(tbIssues.Any(x => x.Contains("表格单元格过长")), "单元格超过 24 字会被报出来");
Check(tbIssues.Any(x => x.Contains("表格列数不合法")), "只有 1 列会被报出来");
Check(!tbIssues.Any(x => x.Contains("表格") && (x.Contains("长方体纸盒") || x.Contains("篮球联赛"))),
    "六种形态的正例不误报");
var tbHtml = WholeLessonHtml.Build(tbLesson);
var tbHtmlText = System.Text.RegularExpressions.Regex.Replace(tbHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(tbHtmlText.Contains("\"table\":{\"caption\":\"表 4.2-1"), "HTML 数据里带 table（表题）");
Check(tbHtmlText.Contains("\"tableStep\":"), "HTML 数据里带 tableStep（编辑器改步号用）");
Check(tbHtmlText.Contains("\"tableScale\":"), "HTML 数据里带 tableScale（编辑器改字号用）");
Check(tbHtml.Contains("data-edx=\"table\""), "表格带 data-edx（编辑器可选中 / 双击改单元格）");
Check(tbHtml.Contains("data-ts=\"head\""), "表头行带 data-ts=head（编辑器按区域写回）");
Check(tbHtml.Contains("data-ts=\"rows\""), "数据行带 data-ts=rows");
Check(tbHtml.Contains("data-ts=\"rows\" data-r=\"' + ri + '\""), "数据行带 data-r（编辑器按行列定位）");
Check(tbHtml.Contains("t === \"\" ? \"&nbsp;\" : rich(mathWords(t))"), "空格子写 &nbsp;（留空待填的表不塌）");
Check(tbHtml.Contains("colspan=\"' + sp + '\""), "跨列写 colspan（按 span 渲染）");
Check(tbHtml.Contains("border-collapse:separate"), "CSS：border-collapse:separate（保住圆角）");
Check(tbHtml.Contains("--tbl-frame:#B9C6D6"), "亮色主题的表格配色（浅蓝外框）");
Check(tbHtml.Contains("--tbl-frame:#3a4650"), "暗色主题的表格配色（body.theme-dark 里另配一套）");
Check(tbHtml.Contains("--tbl-hl:#FFF6DC") && tbHtml.Contains("--tbl-hl:#3a3320"),
    "高亮底色亮 / 暗各一套（浅黄 / 深黄）");
Check(tbHtml.Contains("#body .tbl .hl{background:var(--tbl-hl)}"), "高亮加在单元格 class 上（跨行列边界也对）");
Check(tbHtml.Contains("font-variant-numeric:tabular-nums"), "CSS：数字等宽（列才对得齐）");
Check(tbHtml.Contains("#body .tbl{") && tbHtml.Contains("width:max-content"), "CSS：内容不撑满时居中、撑满时 100%");
Check(tbHtml.Contains("#body .tbl-wrap.rv:not(.in)"), "未到步时整块收起（隐藏规则由注册表生成）");
var tbEditor = DeckEditorHtml.Build(tbHtml);
Check(tbEditor.Contains("\"key\":\"table\"") && tbEditor.Contains("\"data\":\"table\""),
    "编辑器认识 table（注册表注入：选中 / 改步号 / 删除）");
Check(tbEditor.Contains("edXTblHead") && tbEditor.Contains("edXTblRows"), "编辑器右栏有表头 / 数据行表单");
Check(tbEditor.Contains("edXTblHlR") && tbEditor.Contains("edXTblHlC") && tbEditor.Contains("edXTblHlX"),
    "编辑器右栏有高亮行 / 列 / 单格表单");
Check(tbEditor.Contains("\"field\":\"@cell\""), "编辑器支持表格单元格就地改字（@cell）");
Check(tbEditor.Contains("field !== \"@cell\""), "@cell 不走 @attr 分支（否则读到整张表对象，编辑框变 [object Object]）");
Check(tbEditor.Contains("\"kind\":\"table\""), "编辑器支持「文字(2)」跨列表头写法");

// 规范默认值：head 省略时第一行 rows 当表头渲染（Normalize 里提升）
var promoSlide = new WholeSlide { Title = "一行当表头", Type = "demo", Minutes = 2, Do = "读表" };
promoSlide.Table = new WholeTable
{
    Rows =
    [
        [new WholeTableCell { T = "项目" }, new WholeTableCell { T = "数量" }],
        [new WholeTableCell { T = "铅笔" }, new WholeTableCell { T = "2" }],
    ],
};
var promoLesson = new WholeLesson { Title = "表头默认" };
var promoCycle = new WholeCycle { Label = "整课" };
promoCycle.Slides.Add(promoSlide);
promoLesson.Cycles.Add(promoCycle);
WholeLessonHtml.Normalize(promoLesson);
CheckEqual(promoSlide.Table!.Head.Count, 1, "head 省略时第一行提升为表头");
CheckEqual(promoSlide.Table!.Rows.Count, 1, "提升后剩下 1 行数据");

// ── 渲染器插件 journey（renderers/*.js）：插件只产片段，外壳 / 步进 / 编辑器 / 校验由 Nova 包 ──
Console.WriteLine("== 渲染器插件 journey ==");
var jgPath = Path.Combine(AppContext.BaseDirectory, "golden", "journey.yaml");
var jgLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(jgPath, Encoding.UTF8), "行程图测试");
Check(jgLesson is not null, "journey yaml 能装配");
var jgSlides = jgLesson!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(jgSlides.Count, 2, "journey yaml 共 2 页");
var jgData = jgSlides[0].PluginData("journey");
Check(jgData is not null, "第 1 页解析出 journey 数据");
CheckEqual(jgData!.Value.GetProperty("lengths")[0].GetDouble(), 180, "段长比例转成数字（不是字符串）");
CheckEqual(jgData.Value.GetProperty("spans")[0].GetProperty("beat").GetInt32(), 1, "拍号转成数字");
CheckEqual(RendererPlugins.Beats(jgData), 4, "占拍 = 数据里的最大 beat");
var jgIssues = DeckPlan.Check(jgLesson, trustPlan: true);
Check(jgSlides[0].GetPluginStep("journey") > 0, "插件编进步骤线");
Check(jgSlides[0].StepCount >= jgSlides[0].GetPluginStep("journey") + 3,
    $"插件的 4 拍计入总步数（总 {jgSlides[0].StepCount} 步）");
Check(!jgIssues.Any(x => x.Contains("渲染器")), "插件页不误报");
var jgUnknown = new WholeSlide { Title = "未知插件页", Type = "demo", Minutes = 2, Do = "看" };
jgUnknown.Extra = new() { ["fooRenderer"] = System.Text.Json.JsonSerializer.SerializeToElement(new { points = new[] { "a", "b" } }) };
var jgUnknownLesson = new WholeLesson { Title = "未知渲染器" };
var jgUnknownCycle = new WholeCycle { Label = "整课" };
jgUnknownCycle.Slides.Add(jgUnknown);
jgUnknownLesson.Cycles.Add(jgUnknownCycle);
Check(DeckPlan.Check(jgUnknownLesson, trustPlan: true).Any(x => x.Contains("未知渲染器") && x.Contains("fooRenderer")),
    "未登记的插件 type 会被报出来（插件删了 / 改名）");
// 旧别名：manifest 的 aliases（segment → journey）——旧 yaml / 旧课件继续能用
var aliasYaml = """
meta: {title: 别名兼容, minutes: 4}
slides:
  - title: 旧字段名
    type: demo
    minutes: 4
    do: 看
    segment:
      points: [甲, 乙]
      lengths: [10]
""";
var aliasLesson = DeckPlan.BuildLessonFromYaml(aliasYaml);
var aliasSlide = aliasLesson!.Cycles.SelectMany(c => c.Slides).First();
Check(aliasSlide.PluginData("journey") is not null, "旧字段名 segment 会映射成 journey（aliases）");
var aliasHtml = WholeLessonHtml.Build(aliasLesson);
Check(aliasHtml.Contains("\"journey\":{") && !aliasHtml.Contains("\"segment\":{"),
    "D 里输出新 type（旧字段名不残留）");
var jgHtml = WholeLessonHtml.Build(jgLesson);
var jgHtmlText = System.Text.RegularExpressions.Regex.Replace(jgHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(jgHtmlText.Contains("\"journey\":{\"caption\":\"图 5.2-1"), "D 里带 journey 数据");
Check(jgHtmlText.Contains("\"journeyStep\":"), "D 里带 journeyStep（编辑器改步号）");
Check(jgHtmlText.Contains("\"journeyScale\":"), "D 里带 journeyScale（编辑器改字号）");
Check(jgHtmlText.Contains("\"plugins\":[{\"type\":\"journey\""), "D 里带插件清单（按 type 分发）");
Check(jgHtml.Contains("NovaRenderers[TYPE]") && jgHtml.Contains("var TYPE = \"journey\""),
    "插件源码内联进单文件");
Check(jgHtml.Contains("nova-renderer-css"), "插件 CSS 由加载器统一注入");
Check(jgHtml.Contains("function renderPlugin("), "播放器有插件分发（含兜底）");
Check(jgHtml.Contains("data-pbase="), "插件外壳带 data-pbase（本地拍起点）");
Check(jgHtml.Contains("data-pbeat="), "插件逐拍元素带 data-pbeat（一次渲染 + 统一显隐）");
Check(jgHtml.Contains("data-renderer-error="), "插件异常降级成纯文本（绝不白屏）");
Check(jgHtml.Contains("#body .plug [data-pbeat]"), "CSS：逐拍元素先占位隐藏（版面高度不跳）");
var jgEditor = DeckEditorHtml.Build(jgHtml);
Check(jgEditor.Contains("\"key\":\"journey\"") && jgEditor.Contains("\"data\":\"journey\""),
    "编辑器认识 journey（注册表自动生成，没有为它写代码）");
Check(jgEditor.Contains("jv-caption") && jgEditor.Contains("jv-points"), "编辑器右栏有行程图表单（插件 form 自动映射）");
Check(jgEditor.Contains("\"kind\":\"numbers\"") && jgEditor.Contains("\"kind\":\"csv\""),
    "插件 form 的 list(text/number) 映射成 csv / numbers（写回真数组 / 真数字）");
Check(jgEditor.Contains("\"beats\":\"plugin\""), "编辑器按 plugin 规则算拍数");
Check(jgEditor.Contains("points.@pi") && jgEditor.Contains("\"indexBase\":1"),
    "编辑器支持路径 + @索引 + 1 基下标（v2 的 data-pi 从 1 开始）");
// --dev-renderers：开发时不内联、改 <script src> 指向仓库里的源码（热改不编译）
Environment.SetEnvironmentVariable("NOVA_DEV_RENDERERS", "1");
var jgDevHtml = WholeLessonHtml.Build(jgLesson);
Environment.SetEnvironmentVariable("NOVA_DEV_RENDERERS", null);
Check(jgDevHtml.Contains("<script src=\"file:///") && jgDevHtml.Contains("renderers/journey.js"),
    "开发模式改用 <script src> 引用源码（--dev-renderers）");
Check(!jgDevHtml.Contains("var TYPE = \"journey\""), "开发模式不内联插件源码");

// v2.1.0：色带 level 错层 + times 时间标注（真实课件 5.2.4 去分母 · 总第 06 课时）
var jtPath = Path.Combine(AppContext.BaseDirectory, "golden", "journey-times.yaml");
var jtLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(jtPath, Encoding.UTF8), "行程图色带错层");
Check(jtLesson is not null, "journey-times yaml 能装配");
var jtSlide = jtLesson!.Cycles.SelectMany(c => c.Slides).First();
var jtData = jtSlide.PluginData("journey");
Check(jtData is not null, "嵌套色带页解析出 journey 数据");
CheckEqual(jtData!.Value.GetProperty("bands")[1].GetProperty("level").GetInt32(), 1,
    "嵌套色带的 level=1 能读出来（绿带 1→2 与长带 1→4 必须错层）");
CheckEqual(jtData.Value.GetProperty("times")[0].GetString(), "10:00", "时间标注保留字符串");
CheckEqual(jtData.Value.GetProperty("timesBeat").GetInt32(), 3, "timesBeat 转成数字");
CheckEqual(RendererPlugins.Beats(jtData), 4, "times 与色带拍号一起取最大拍");
var jtHtml = WholeLessonHtml.Build(jtLesson);
Check(jtHtml.Contains("Y_BAND_GAP"), "插件 v2.1.0 的色带错层常量进单文件");
Check(jtHtml.Contains("(bd.level || 0) * Y_BAND_GAP"), "色带按 level 下沉（短带不再压在长带上）");
Check(jtHtml.Contains("jv-time"), "时间标注（times）进渲染");
Check(jtHtml.Contains("=== \"null\""), "兼容 \"null\" 字符串（YamlDotNet 把 YAML null 写成字符串）");
// 插件内部节拍：跨段标注 / 色带 / 时间标注都能在编辑器里改「第几拍」（人上课，节拍归老师）
Check(jgEditor.Contains("\"beatFields\":["), "编辑器注入插件内部节拍表（beatFields）");
Check(jgEditor.Contains("\"field\":\"spans.@si.beat\""), "跨段标注的拍号可改（spans[@si].beat）");
Check(jgEditor.Contains("\"field\":\"bands.@bi.beat\""), "色带的拍号可改（bands[@bi].beat）");
Check(jgEditor.Contains("\"field\":\"timesBeat\""), "时间标注整组拍号可改（timesBeat）");
Check(jgEditor.Contains("drawBeatBadges") && jgEditor.Contains("openBeatEditor"),
    "编辑器画拍号角标，点角标弹输入框改节拍");
Check(jgEditor.Contains(".edStep.beat"), "拍号角标与步号角标配色区分");
Check(jgEditor.Contains("\"path\":\"journey.spans\"") && jgEditor.Contains("\"types\":\"n n t s n n\""),
    "插件 list+object 映射成行式表单（数字列转真数字）");
Check(jgEditor.Contains("\"path\":\"journey.bands\"") && jgEditor.Contains("\"types\":\"n n t t s n\""),
    "色带表单同样映射（起点/终点/式子/备注/色/拍）");
Check(jgEditor.Contains("列：") && jgEditor.Contains("f.kind === \"rows\""),
    "行式表单标出列名（老师不用猜每列填什么）");

// ── 课件编辑器复制 / 粘贴：整页 + 任意元素都能跨页粘，粘贴后能调位置 ──
Console.WriteLine("== 课件编辑器复制粘贴 ==");
Check(jgEditor.Contains("function setClip(") && jgEditor.Contains("function copySelected("),
    "编辑器有统一剪贴板（块 / 整件 / 揭示 / 插图 / 整页）");
Check(jgEditor.Contains("function pastePage(") && jgEditor.Contains("function pasteExtra("),
    "粘贴按类型分派（整页 / 整件元素）");
Check(jgEditor.Contains("function pasteReveal(") && jgEditor.Contains("function pasteFigure("),
    "揭示卡 / 插图也能跨页粘贴");
Check(jgEditor.Contains("relayout(E.pageIndex() + 1)"), "复制 / 新增页用全局页号（多环节课件不再跳到别的环节）");
Check(!jgEditor.Contains("relayout(p.si + 1)"), "不再拿环节内序号当全局页号");
Check(jgEditor.Contains("粘贴整页"), "顶栏「粘贴」按剪贴板内容显示「粘贴整页」");
Check(jgEditor.Contains("\"edSelEdit\", \"edSelCopy\""), "整件元素工具条有「复制」");
Check(jgEditor.Contains("\"edSelEdit\",\"edSelCopy\",\"edSelMinus\""), "插图工具条也有「复制」");
Check(jgEditor.Contains("copySelected(); return;"), "Ctrl+C 对整件元素 / 揭示卡 / 插图同样生效");
Check(jgEditor.Contains("function resequencePage(") && jgEditor.Contains("edRenumber"),
    "有「重排步号」：按排版顺序重编本页步号");
Check(jgEditor.Contains("粘贴到页首") && jgEditor.Contains("粘贴到页末"),
    "粘贴位置可选（选中之后 / 页首 / 页末）");
Check(jgEditor.Contains("步号已跟着位置互换"), "上下移 / 拖动后步号跟着位置走（不会第 2 行标着①）");
// 转换元素性质：复用课件素材（文本类互通 / 卡片 2 张 ↔ 对比卡；表格不参与）
Check(jgEditor.Contains("function convertTargets(") && jgEditor.Contains("function runConvert("),
    "有「转换 ▾」：选中元素后可换性质");
Check(jgEditor.Contains("items>text") && jgEditor.Contains("text>items"), "要点列表 ↔ 并列条目可互转");
Check(jgEditor.Contains("reveal>text") && jgEditor.Contains("text>reveal"), "揭示卡 ↔ 正文块可互转");
Check(jgEditor.Contains("cardgrid>compare") && jgEditor.Contains("compare>cardgrid"), "卡片网格 ↔ 对比卡可互转");
Check(jgEditor.Contains("edConvertMenu"), "转换菜单随选中元素出现");

// ── 文字颜色：整块 / 整条揭示换语义色 + 选中几个字强调 ──
Console.WriteLine("== 文字颜色（整块 / 局部强调）==");
Check(jgEditor.Contains("function setBlockColor(") && jgEditor.Contains("function openColorMenu("),
    "编辑器有整块换色（工具条「A 色」）");
Check(jgEditor.Contains("\"edSelColor\"") && jgEditor.Contains("edColorMenu"), "颜色按钮与色板接入浮动工具条");
Check(jgEditor.Contains("function applyMark(") && jgEditor.Contains("edMarkBar"),
    "双击改字时选中几个字可加色（浮动强调色条）");
Check(jgEditor.Contains("c-(hot|ok|accent|kw|box|ink)"), "改字还原时把颜色写回 ==ok:文字== 标记");
Check(jgEditor.Contains("先判颜色：class 里的 c-kw"), "改字还原先判颜色（c-kw 不会被当成加粗吃掉）");
Check(html.Contains("const COLOR_VAR = { hot:\"--hot\""), "播放器块级颜色走主题变量（暗色自动跟随）");
Check(html.Contains(".hot.c-ok,.kw.c-ok{color:var(--ok);text-decoration:none}"), "局部强调色有对应 CSS（且不带下划线）");
Check(html.Contains("\\u9fa4(\\d+)\\u9fa5"), "行内标记先占位再 mathify（==0.5+1== 不会被包成公式）");
{
    var colorLesson = DeckPlan.BuildLessonFromYaml(text, "颜色测试");
    var cs = colorLesson!.Cycles.SelectMany(c => c.Slides).ToList();
    cs.First(x => x.Blocks.Count > 0).Blocks[0].Color = "hot";
    var rvSlide = cs.First(x => x.Reveal.Count > 0);
    rvSlide.Reveal[0].Color = "ok";
    var colorHtml = WholeLessonHtml.Build(colorLesson);
    Check(colorHtml.Contains("\"color\":\"hot\""), "块级颜色投影到播放数据");
    Check(colorHtml.Contains("\"color\":\"ok\""), "揭示卡颜色投影到播放数据");
}

// ── 封面字号 + 改字中不排版（公式不丢） ──
Console.WriteLine("== 封面字号与公式保留 ==");
Check(jgEditor.Contains("function selectCover(") && jgEditor.Contains("function coverScaleOf("),
    "封面某一行可选中（A−A＋ 调字号）");
Check(jgEditor.Contains("D.coverScales[f5]") && jgEditor.Contains("coverScales"), "封面字号写回数据（coverScales）");
Check(html.Contains("chapter: 2.3") && html.Contains("period: 2.5"), "封面小字行有设计默认字号（A 版式）");
Check(jgEditor.Contains("COVER_SCALE_DEF") && jgEditor.Contains("coverVariantNow"),
    "编辑器按同一套封面默认值显示 / 调整");
Check(html.Contains("querySelector('[contenteditable=\"true\"]')"),
    "改字中不排版（公式不会被换成 mjx-container 后丢失）");
{
    var cvl = DeckPlan.BuildLessonFromYaml(text, "封面字号测试");
    cvl!.CoverScales["lesson"] = 1.2;
    var cvh = WholeLessonHtml.Build(cvl);
    Check(cvh.Contains("\"coverScales\":{\"lesson\":1.2}"), "封面字号投影到播放数据");
}



// ── 易错对比卡（errorPair）：正确 / 错误并排，只高亮变号的那一处（灵犀《Nova-易错对比卡规范》）──
Console.WriteLine("== 易错对比卡 errorPair ==");
var epPath = Path.Combine(AppContext.BaseDirectory, "golden", "errorpair.yaml");
var epLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(epPath, Encoding.UTF8), "易错对比卡测试");
Check(epLesson is not null, "errorPair yaml 能装配");
var epSlides = epLesson!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(epSlides.Count, 2, "errorPair yaml 共 2 页");
Check(epSlides[0].ErrorPair is not null, "第 1 页解析出 errorPair");
CheckEqual(epSlides[0].ErrorPair!.Right!.Head, "正确移项", "正确一侧标题");
CheckEqual(epSlides[0].ErrorPair!.Wrong!.Body, "\\(3x-2x=32-7\\)", "错误一侧式子逐字保留");
CheckEqual(epSlides[0].ErrorPair!.Right!.Hl[0], "+2x", "正确一侧高亮片段");
CheckEqual(epSlides[0].ErrorPair!.Wrong!.Hl[0], "-2x", "错误一侧高亮片段");
CheckEqual(epSlides[0].ErrorPair!.Foot, "移项必须变号——从一边搬到另一边，符号翻个身", "底部铁律逐字保留");

var epIssues = DeckPlan.Check(epLesson, trustPlan: true);
Check(epSlides[0].ErrorPairStep > 0, $"易错对比卡编进步骤线（第 {epSlides[0].ErrorPairStep} 步）");
Check(epSlides[0].ErrorPairStep > epSlides[0].Reveal.Max(r => r.Step), "易错卡排在所有揭示之后（讲完解答才关闭错误）");
Check(epIssues.Any(x => x.Contains("高亮没对上")), "hl 对不上式子会被报出来");
Check(!epIssues.Any(x => x.Contains("高亮没对上") && x.Contains("例3（1）")), "hl 对得上的页不误报");

var epHtml = WholeLessonHtml.Build(epLesson);
var epHtmlText = System.Text.RegularExpressions.Regex.Replace(epHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(epHtmlText.Contains("\"errorPair\":{"), "HTML 数据里带 errorPair");
Check(epHtmlText.Contains("\"errorPairStep\":"), "HTML 数据里带 errorPairStep");
Check(epHtml.Contains(".cmp-hl-ok{"), "CSS 有正确处高亮（绿底）");
Check(epHtml.Contains(".cmp-hl-bad{"), "CSS 有错误处高亮（红底）");
Check(epHtml.Contains("#body .errp.rv:not(.in)"), "易错卡未到步时整块收起（时间线）");
Check(epHtml.Contains("data-edx=\"errorpair\""), "易错卡带 data-edx（编辑器可选中 / 双击）");
Check(epHtml.Contains("data-side=\"' + sideName + '\"") &&
      epHtml.Contains("sideCard(s.errorPair.right, \"cmp-good\", \"✓\", \"right\")"),
    "易错卡两侧带 data-side（编辑器按左右改字段）");
var epEditor = DeckEditorHtml.Build(epHtml);
Check(epEditor.Contains("\"key\":\"errorpair\"") && epEditor.Contains("\"edXEpQ\""),
    "编辑器完整支持易错卡（字段表 / 右栏表单 / 插入）");
Check(epEditor.Contains("\"key\":\"movevisual\"") && epEditor.Contains("\"insertMode\":\"append\""),
    "整件元素的插入数据由注册表注入（搬家图可插入、并列条目追加）");

// 有 errorPair 时，旧的「易错：」文字条不再渲染（避免同一件事说两遍）
var oldLine = new WholeLesson { Title = "旧易错文字条" };
var oldCycle = new WholeCycle { Label = "例题精讲" };
oldCycle.Slides.Add(new WholeSlide
{
    Title = "旧文字条", Type = "practice", Minutes = 5,
    Reveal =
    [
        new WholeReveal { Content = "解：移项，得 \\(3x+2x=32-7\\)" },
        new WholeReveal { Content = "易错：写成 3x-2x=32-7" },
    ],
    ErrorPair = new WholeErrorPair
    {
        Right = new WholeErrorPairSide { Body = "\\(3x+2x=32-7\\)" },
        Wrong = new WholeErrorPairSide { Body = "\\(3x-2x=32-7\\)" },
    },
});
oldLine.Cycles.Add(oldCycle);
WholeLessonHtml.Build(oldLine);
Check(oldLine.Cycles[0].Slides[0].Reveal.All(r => !r.Content.StartsWith("易错")),
    "有 errorPair 时丢掉旧的「易错：」文字条");

// ── 移项搬家图（moveVisual）：上下两行 + 交叉箭头 + 定义黄框 + 依据绿条（灵犀《Nova-移项搬家图规范》）──
Console.WriteLine("== 移项搬家图 moveVisual ==");
var mvPath = Path.Combine(AppContext.BaseDirectory, "golden", "movevisual.yaml");
var mvLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(mvPath, Encoding.UTF8), "搬家图测试");
Check(mvLesson is not null, "moveVisual yaml 能装配");
var mvSlides = mvLesson!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(mvSlides.Count, 2, "moveVisual yaml 共 2 页");
var mv = mvSlides[0].MoveVisual;
Check(mv is not null, "第 1 页解析出 moveVisual");
CheckEqual(mv!.Before, "3x {a}+ 20{/a} = {b}4x{/b} − 25", "before 原样保留标记");
CheckEqual(mv.After, "3x {b}− 4x{/b} = −25 {a}− 20{/a}", "after 原样保留标记");
CheckEqual(mv.Moves.Count, 2, "两条搬运关系");
CheckEqual(mv.Moves[0].Tone, "hot", "红箭头 tone 保留");
CheckEqual(mv.Moves[1].Tone, "accent", "蓝箭头 tone 保留");
Check(mv.Definition.Contains("**变号**"), "定义保留 **加粗** 标记");
var mvIssues = DeckPlan.Check(mvLesson, trustPlan: true);
Check(mvSlides[0].MoveVisualStep > 0, $"搬家图编进步骤线（第 {mvSlides[0].MoveVisualStep} 步）");
CheckEqual(mvSlides[0].StepCount, 3, "搬家图占 3 拍（图 / 定义 / 依据，逐段出现）");
Check(mvSlides[0].Reveal.All(r => r.Step == 0), "有搬家图时 reveals 不占步（搬家图替代它）");
Check(mvIssues.Any(x => x.Contains("搬家图连线对不上")), "id 没在 before/after 标记会被报出来");
Check(!mvIssues.Any(x => x.Contains("搬家图连线对不上") && x.Contains("移项：变号后搬家")), "标记正确的页不误报");
var mvHtml = WholeLessonHtml.Build(mvLesson);
var mvHtmlText = System.Text.RegularExpressions.Regex.Replace(mvHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(mvHtmlText.Contains("\"moveVisual\":{"), "HTML 数据里带 moveVisual");
Check(mvHtmlText.Contains("\"moveVisualStep\":"), "HTML 数据里带 moveVisualStep");
Check(mvHtml.Contains("#body .mv-wrap{"), "CSS 有搬家图容器");
Check(mvHtml.Contains("#body .mv-hl.mv-hot{"), "CSS 有红色高亮项（含符号）");
Check(mvHtml.Contains("#body .mv-hl.mv-accent{"), "CSS 有蓝色高亮项（含符号）");
Check(mvHtml.Contains("function drawMoveVisuals()"), "有 drawMoveVisuals（量位置 + 贝塞尔箭头）");
Check(mvHtml.Contains("!s.moveVisual"), "有搬家图时不再渲染 reveals");
// 可编辑：整件带 data-edx（可选中 / 改步号 / 删除），各字段带 data-mvf（双击就地改字）
Check(mvHtml.Contains("data-edx=\"movevisual\""), "搬家图带 data-edx（编辑器可选中）");
Check(mvHtml.Contains("data-mvf=\"definition\""), "定义带 data-mvf（双击可改字）");
Check(mvHtml.Contains("data-mvf=\"basis\""), "依据带 data-mvf（双击可改字）");
Check(mvHtml.Contains("data-mvf=\"before\""), "原方程带 data-mvf");
var mvEd = DeckEditorHtml.Build(mvHtml);
Check(mvEd.Contains("\"key\":\"movevisual\"") && mvEd.Contains("\"data\":\"moveVisual\"") &&
      mvEd.Contains("\"beats\":\"move\""), "编辑器认识 movevisual（注册表注入：选中 / 改步号 / 删除）");
Check(mvEd.Contains("edXMvDef"), "编辑器右栏有搬家图表单（定义 / 依据）");
Check(mvEd.Contains("[data-edx].ed-sel"), "编辑器给整件元素统一选中框（新增元素自动生效）");

// ── 元素注册表（DeckExtras）：页级元素只在这张表里定义一次 ──
Console.WriteLine("== 元素插件注册表 ==");
CheckEqual(string.Join(",", DeckExtras.Ordered.Select(e => e.Key)),
    "table,movevisual,distribute,steps,items,compare,cardgrid,footer,journey,errorpair", "注册表键与编步顺序");
CheckEqual(DeckExtras.All.Length, 10, "注册项 10 个（9 个在揭示前 + 易错卡在揭示后，journey 来自 renderers/）");
var round = new WholeSlide();
Check(DeckExtras.All.All(e => { e.SetStep(round, 7); return e.GetStep(round) == 7; }),
    "注册表步号读写全部打通（GetStep / SetStep）");

// 一页装满 8 种元素：顺序与占拍必须与渲染 DOM 一致（块 → 表格 → 搬家图 → 分配律 → 流程条 → 条目 → 对比卡 → 结论条 → 易错卡）
var multiLesson = new WholeLesson { Title = "多元素", Duration = 10 };
var multiCycle = new WholeCycle { Label = "整课" };
var multi = new WholeSlide { Title = "多元素同页", Type = "demo", Do = "看", Minutes = 10 };
multi.Blocks.Add(new WholeBlock { Type = "text", Style = "para", Text = "先看下面。" });
multi.Table = new WholeTable
{
    Caption = "多元素表",
    Head = [[new WholeTableCell { T = "项" }, new WholeTableCell { T = "值" }]],
    Rows = [[new WholeTableCell { T = "a" }, new WholeTableCell { T = "1" }]],
};
multi.MoveVisual = new WholeMoveVisual
{
    Before = "3x {a}+ 20{/a} = 25", After = "3x = 25 {a}− 20{/a}",
    Moves = [new WholeMove { Id = "a", Tone = "hot" }],
    Definition = "**移项**要变号", Basis = "等式性质",
};
multi.Distribute = new WholeDistribute
{
    Factor = "6", Animate = "",
    Terms = [new WholeDistributeTerm { Before = "x", After = "6x", Changed = true }],
};
multi.Steps =
[
    new WholeStep { Title = "第一步", Formula = "3x=9", Result = "x=3" },
    new WholeStep { Title = "第二步", Formula = "x=3", Result = "x=3" },
];
multi.Items = ["A｜第一条"];
multi.Compare = [new WholeCompareCard { Head = "甲", Body = "a" }, new WholeCompareCard { Head = "乙", Body = "b" }];
multi.Footer = "结论";
multi.Reveal.Add(new WholeReveal { Content = "解：x=3" });
multi.ErrorPair = new WholeErrorPair
{
    Question = "哪边错了？", Foot = "看符号",
    Right = new WholeErrorPairSide { Head = "正确", Body = "3x + 2x = 5x", Why = "合并", Hl = ["+ 2x"] },
    Wrong = new WholeErrorPairSide { Head = "错误", Body = "3x - 2x = 5x", Why = "符号", Hl = ["- 2x"] },
};
multiCycle.Slides.Add(multi);
multiLesson.Cycles.Add(multiCycle);
DeckPlan.CompileSteps(multiLesson);
CheckEqual(multi.Blocks[0].Step, 1, "注册表：正文块第 1 步");
CheckEqual(multi.TableStep, 2, "注册表：表格接在正文之后（题干的一部分）");
CheckEqual(multi.MoveVisualStep, 3, "注册表：搬家图接在表格之后");
CheckEqual(multi.DistributeStep, 6, "注册表：分配律排在搬家图 3 拍之后");
CheckEqual(multi.StepsStep, 7, "注册表：流程条排在分配律之后");
CheckEqual(multi.ItemsStep, 12, "注册表：并列条目排在流程条 5 拍之后");
CheckEqual(multi.CompareStep, 13, "注册表：对比卡接在条目之后");
CheckEqual(multi.FooterStep, 14, "注册表：结论条接在对比卡之后");
CheckEqual(multi.ErrorPairStep, 15, "注册表：易错卡排在揭示之后（有搬家图时揭示不占步）");
CheckEqual(multi.StepCount, 15, "注册表：整页步数 = 最后元素末尾");
CheckEqual(DeckExtras.All.First(e => e.Key == "movevisual").Beats(multi), 3, "注册表：搬家图 3 拍");
CheckEqual(DeckExtras.All.First(e => e.Key == "steps").Beats(multi), 5, "注册表：流程条 2 步 = 5 拍");

// 注册表生成的隐藏规则进模板（新增元素不用再手补 CSS 选择器）
var regHtml = WholeLessonHtml.Build(multiLesson);
Check(!regHtml.Contains("__EXTRAHIDE__"), "隐藏规则的占位符在编译时被替换掉");
Check(regHtml.Contains("#body .errp.rv:not(.in)") && regHtml.Contains("#body .mv-basis.rv:not(.in)"),
    "隐藏规则覆盖易错卡与搬家图（由注册表生成）");
Check(regHtml.Contains("\"k\":\"movevisual\",\"step\":3,\"beats\":3"), "HTML 数据里带注册表 extras（步号 + 占拍）");

// ── 编辑器能力矩阵：每个页级元素都必须能被编辑器完整编辑（选中 / 双击 / 工具条 / 表单 / 插入 / 删除）──
// 以后新增元素只需在 DeckExtras 加一行；漏了任何一项，这里直接失败，不用等老师测试发现。
Console.WriteLine("== 编辑器能力矩阵 ==");
var matrixEd = DeckEditorHtml.Build(regHtml);
foreach (var e in DeckExtras.Ordered)
{
    var tag = e.Name + "（" + e.Key + "）：";
    Check(e.EditorList.Length > 0, tag + "编辑器可选中");
    Check(e.EditorMain.Length > 0, tag + "有双击默认目标");
    Check(e.EditorFields.Length > 0, tag + "有就地改字字段表");
    Check(e.EditorForm.Length > 0, tag + "有右栏表单");
    Check(e.EditorDelete is "null" or "emptyList" or "emptyText", tag + "删除方式合法");
    foreach (var f in e.EditorFields)
    {
        Check(f.Sel.Length > 0 && f.Field.Length > 0, tag + "字段表条目完整（选择器 + 字段名）");
        var idxOk = true;
        foreach (var ix in f.Index.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (ix is not ("i" or "ci" or "ri" or "si" or "di" or "pi" or "bi" or "ei" or "ai")) idxOk = false;
        Check(idxOk, tag + "字段索引名合法（i/ci/ri/si/di/pi/bi/ei/ai）");
        Check(f.Wrap is "rich" or "math" or "plain" or "head" or "itemTag" or "itemText",
            tag + "字段渲染方式合法");
    }
    if (e.EditorInsert.Length > 0)
    {
        var okJson = true;
        try { using var doc = System.Text.Json.JsonDocument.Parse(e.EditorInsert); } catch { okJson = false; }
        Check(okJson, tag + "插入数据是合法 JSON");
        Check(matrixEd.Contains("\"insert\":\""), tag + "插入数据已注入编辑器");
    }
    Check(matrixEd.Contains("\"key\":\"" + e.Key + "\""), tag + "注册表已注入编辑器");
    Check(matrixEd.Contains("\"fields\":["), tag + "字段表已注入编辑器");
    Check(matrixEd.Contains("\"form\":["), tag + "表单已注入编辑器");
}
Check(matrixEd.Contains("function exAccess("), "编辑器有通用字段引擎（exAccess）");
Check(matrixEd.Contains("hit.closest(\"[\" + idxName(k) + \"]\")"),
    "索引值从祖先元素找（data-ci 在卡片上，卡内文字也能双击改）");
Check(matrixEd.Contains("function syncExtras(") && matrixEd.Contains("s.extras = EXTRA_META.map"),
    "编辑器改了占拍后回写 extras（预览不会被空拍跳过）");
Check(!matrixEd.Contains("startExtraFieldLegacy") && !matrixEd.Contains("var mvHost = t.closest"),
    "就地改字不再逐元素写分支（已收敛到注册表）");
Check(matrixEd.Contains("INSERT_KINDS.push([e.name"), "「＋插入」的整件元素来自注册表");
Check(matrixEd.Contains("[data-edx].ed-sel"), "整件元素统一选中框（新增元素自动生效）");

// 编辑器「＋插入」用的默认数据必须自洽：插入后直接保存，不能被确定性校验拦住
Console.WriteLine("== 插入初始数据自洽 ==");
var jsonOpt = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
foreach (var e in DeckExtras.Ordered.Where(x => x.EditorInsert.Length > 0))
{
    var l2 = new WholeLesson { Title = "插入测试" };
    var c2 = new WholeCycle { Label = "整课" };
    var s2 = new WholeSlide { Title = "插入测试页", Type = "demo", Minutes = 5 };
    s2.Blocks.Add(new WholeBlock { Type = "text", Style = "para", Text = "看下面。" });
    switch (e.Key)
    {
        case "items": s2.Items = System.Text.Json.JsonSerializer.Deserialize<List<string>>(e.EditorInsert, jsonOpt) ?? []; break;
        case "steps": s2.Steps = System.Text.Json.JsonSerializer.Deserialize<List<WholeStep>>(e.EditorInsert, jsonOpt) ?? []; break;
        case "compare": s2.Compare = System.Text.Json.JsonSerializer.Deserialize<List<WholeCompareCard>>(e.EditorInsert, jsonOpt) ?? []; break;
        case "cardgrid": s2.CardGrid = System.Text.Json.JsonSerializer.Deserialize<List<WholeCompareCard>>(e.EditorInsert, jsonOpt) ?? []; break;
        case "footer": s2.Footer = System.Text.Json.JsonSerializer.Deserialize<string>(e.EditorInsert, jsonOpt) ?? ""; break;
        case "movevisual": s2.MoveVisual = System.Text.Json.JsonSerializer.Deserialize<WholeMoveVisual>(e.EditorInsert, jsonOpt); break;
        case "distribute": s2.Distribute = System.Text.Json.JsonSerializer.Deserialize<WholeDistribute>(e.EditorInsert, jsonOpt); break;
        case "errorpair": s2.ErrorPair = System.Text.Json.JsonSerializer.Deserialize<WholeErrorPair>(e.EditorInsert, jsonOpt); break;
        case "table": s2.Table = System.Text.Json.JsonSerializer.Deserialize<WholeTable>(e.EditorInsert, jsonOpt); break;
        case "journey": s2.SetPlugin("journey", System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(e.EditorInsert, jsonOpt)); break;
    }
    c2.Slides.Add(s2);
    l2.Cycles.Add(c2);
    var insIssues = DeckPlan.Check(l2, trustPlan: true);
    var insBad = insIssues.Where(x => x.Contains("搬家图") || x.Contains("高亮") || x.Contains("流程条步骤") || x.Contains("对比卡") || x.Contains("卡片网格") || x.Contains("表格") || x.Contains("渲染器")).ToList();
    Check(insBad.Count == 0,
        e.Name + "：默认插入数据通过确定性校验" + (insBad.Count > 0 ? "（" + string.Join("；", insBad) + "）" : ""));
}

// ── 确定性校验：搬家图守恒 / 流程条链式 / 易错卡差异 / 几何图元 ──
Console.WriteLine("== 确定性校验 ==");
var badMvYaml = """
meta: {title: 搬家图变号, minutes: 10}
slides:
  - title: 忘变号
    type: define
    minutes: 10
    do: 看
    moveVisual:
      before: "3x {a}+ 20{/a} = 25"
      after: "3x = 25 {a}+ 20{/a}"
      moves: [{id: a, tone: hot}]
      definition: "移项要**变号**"
      basis: "等式性质"
""";
var badMvLesson = DeckPlan.BuildLessonFromYaml(badMvYaml);
var badMvIssues = badMvLesson is null ? new List<string>() : DeckPlan.Check(badMvLesson, trustPlan: true);
Check(badMvIssues.Any(x => x.Contains("搬家图没变号")), "搬家后没变号会被报出来");
Check(!mvIssues.Any(x => x.Contains("搬家图没变号")), "变号正确的搬家图不误报");

var chainYaml = """
meta: {title: 流程链, minutes: 10}
slides:
  - title: 断裂
    type: demo
    minutes: 10
    do: 看
    steps:
      - {title: 去括号, formula: "3(x+2)=9", result: "3x+6=9"}
      - {title: 移项, formula: "3x=9-6", result: "3x=3"}
""";
var chainLesson = DeckPlan.BuildLessonFromYaml(chainYaml);
var chainIssues = chainLesson is null ? new List<string>() : DeckPlan.Check(chainLesson, trustPlan: true);
Check(chainIssues.Any(x => x.Contains("流程条步骤不衔接")), "流程条 formula ≠ 上一步 result 会被报出来");

var errpOkYaml = """
meta: {title: 易错卡, minutes: 10}
slides:
  - title: 只差符号
    type: practice
    minutes: 10
    do: 做
    stem: 计算 3x + 2x。
    errorPair:
      question: 哪里错了？
      right: {head: 正确, body: "3x + 2x = 5x", why: 合并同类项, hl: ["+ 2x"]}
      wrong: {head: 错误, body: "3x - 2x = 5x", why: 把加法当减法, hl: ["- 2x"]}
      foot: 同类项看符号
""";
var errpOk = DeckPlan.BuildLessonFromYaml(errpOkYaml);
var errpOkIssues = errpOk is null ? new List<string>() : DeckPlan.Check(errpOk, trustPlan: true);
Check(!errpOkIssues.Any(x => x.Contains("易错卡差异不止高亮处")), "两侧只差 hl 的易错卡不误报");
var errpBadYaml = errpOkYaml.Replace("\"3x - 2x = 5x\"", "\"3x - 2x = 6x\"");
var errpBad = DeckPlan.BuildLessonFromYaml(errpBadYaml);
var errpBadIssues = errpBad is null ? new List<string>() : DeckPlan.Check(errpBad, trustPlan: true);
Check(errpBadIssues.Any(x => x.Contains("易错卡差异不止高亮处")), "两侧差异超出 hl 会被报出来");

var geoBadLsn = new WholeLesson { Title = "几何", Duration = 10 };
var geoCycle = new WholeCycle { Label = "整课" };
var geoSlide = new WholeSlide { Title = "三角形", Type = "demo", Do = "看图", Minutes = 10 };
geoSlide.Blocks.Add(new WholeBlock
{
    Type = "geo",
    Shapes = [new GeoShape { Type = "triangle", Pts = [[10, 10], [40, 10], [10, 40]] }],
});
geoCycle.Slides.Add(geoSlide);
geoBadLsn.Cycles.Add(geoCycle);
var geoIssues = DeckPlan.Check(geoBadLsn);
Check(geoIssues.Any(x => x.Contains("几何图元不支持") && x.Contains("triangle")),
    "不支持的几何图元类型会被报出来（以前静默画空白）");

// ── 构造式几何（实验切片）：中点 / 垂足由关系求解，图元按名字引用（讲题课件同一套规格）──
Console.WriteLine("== 构造式几何（构造点求解）==");
var consLesson = new WholeLesson { Title = "构造", Duration = 30 };
var consCycle = new WholeCycle { Label = "整课" };
var consSlide = new WholeSlide { Title = "三角形的中线与高", Type = "demo", Do = "作图", Minutes = 10 };
consSlide.Blocks.Add(new WholeBlock { Type = "problem", Text = "在三角形 ABC 中，作 AB 边上的中线 CM 和高 CD。" });
consSlide.Blocks.Add(new WholeBlock
{
    Type = "geo",
    Caption = "三角形的中线与高",
    Objects =
    [
        new GeoObject { Id = "A", Type = "point", X = 18, Y = 82 },
        new GeoObject { Id = "B", Type = "point", X = 86, Y = 82 },
        new GeoObject { Id = "C", Type = "point", X = 40, Y = 16 },
        new GeoObject { Id = "M", Type = "midpoint", A = "A", B = "B" },
        new GeoObject { Id = "D", Type = "foot", P = "C", Line = ["A", "B"] },
    ],
    Shapes =
    [
        new GeoShape { Type = "polygon", Names = ["A", "B", "C"], Labels = ["A", "B", "C"], Step = 1 },
        new GeoShape { Type = "segment", Names = ["C", "M"], Labels = ["C", "M"], Step = 2 },
        new GeoShape { Type = "segment", Names = ["C", "D"], Dash = true, Step = 3 },
        new GeoShape { Type = "point", Names = ["M"], Label = "M", Step = 3 },
    ],
    Marks =
    [
        new GeoMark { Type = "right", At = "D", From = "A", To = "C", Step = 3 },
        // AM = MB：直接把线段两端给 tick（不依赖多边形边）
        new GeoMark { Type = "tick", From = "A", To = "M", Label = "1", Step = 3 },
        new GeoMark { Type = "tick", From = "M", To = "B", Label = "1", Step = 3 },
        // 空 label = 只画弧、不标度数（等角弧）
        new GeoMark { Type = "angle", At = "A", From = "B", To = "C", Label = "", Step = 3 },
    ],
});
consCycle.Slides.Add(consSlide);
// 尺规作图：两圆交点 P + 只画交点附近的短弧（不画整条圆弧）
var consSlide2 = new WholeSlide { Title = "尺规作图：线段的中点", Type = "demo", Do = "作图", Minutes = 10 };
consSlide2.Blocks.Add(new WholeBlock { Type = "problem", Text = "尺规作图：作线段 AB 的中点 M，保留作图痕迹。" });
consSlide2.Blocks.Add(new WholeBlock
{
    Type = "geo",
    Caption = "以 A、B 为圆心、AB 为半径画弧，只留交点附近的弧",
    Objects =
    [
        new GeoObject { Id = "A", Type = "point", X = 24, Y = 78 },
        new GeoObject { Id = "B", Type = "point", X = 76, Y = 78 },
        new GeoObject { Id = "M", Type = "midpoint", A = "A", B = "B" },
        new GeoObject
        {
            Id = "P", Type = "circleintersect",
            C1 = "A", Through1 = ["B"], C2 = "B", Through2 = ["A"], Side = 1,
        },
    ],
    Shapes =
    [
        new GeoShape { Type = "segment", Names = ["A", "B"], Labels = ["A", "B"], Step = 1 },
        new GeoShape { Type = "arc", Center = "A", Through = ["B"], Near = "P", Span = 40, Step = 2 },
        new GeoShape { Type = "arc", Center = "B", Through = ["A"], Near = "P", Span = 40, Step = 2 },
        new GeoShape { Type = "segment", Names = ["M", "P"], Dash = true, Step = 3 },
        new GeoShape { Type = "point", Names = ["M"], Label = "M", Step = 3 },
    ],
    Marks =
    [
        new GeoMark { Type = "tick", From = "A", To = "M", Label = "1", Step = 3 },
        new GeoMark { Type = "tick", From = "M", To = "B", Label = "1", Step = 3 },
    ],
});
consCycle.Slides.Add(consSlide2);
// 灵犀样例 2：作一条线段等于已知线段（圆规把 AB 搬到射线 CD 上，只画 D 附近短弧）
var consSlide3 = new WholeSlide { Title = "尺规作图：作一条线段等于已知线段", Type = "demo", Do = "作图", Minutes = 10 };
consSlide3.Blocks.Add(new WholeBlock { Type = "problem", Text = "已知线段 AB，用直尺和圆规作一条线段等于 AB。" });
consSlide3.Blocks.Add(new WholeBlock
{
    Type = "geo",
    Caption = "圆规把 AB 的长度搬到射线 CD 上",
    Objects =
    [
        new GeoObject { Id = "A", Type = "point", X = 12, Y = 42 },
        new GeoObject { Id = "B", Type = "point", X = 32, Y = 42 },
        new GeoObject { Id = "C", Type = "point", X = 48, Y = 42 },
        new GeoObject { Id = "D", Type = "point", X = 68, Y = 42 },
    ],
    Shapes =
    [
        new GeoShape { Type = "segment", Names = ["A", "B"], Labels = ["A", "B"], Step = 1 },
        new GeoShape { Type = "ray", Names = ["C", "D"], Labels = ["C", ""], Step = 2 },
        new GeoShape { Type = "arc", Center = "C", R = 20, Near = "D", Span = 50, Step = 3 },
        new GeoShape { Type = "point", Names = ["D"], Label = "D", Step = 4 },
    ],
});
consCycle.Slides.Add(consSlide3);
consLesson.Cycles.Add(consCycle);
var consIssues = DeckPlan.Check(consLesson, trustPlan: true);
Check(!consIssues.Any(x => x.Contains("几何")), "构造式几何通过校验" +
    (consIssues.Count == 0 ? "" : "：" + string.Join("；", consIssues)));
var consHtml = WholeLessonHtml.Build(consLesson);
Check(consHtml.Contains("\"objects\""), "几何 JSON 带 objects（构造点）");
Check(consHtml.Contains("\"midpoint\"") && consHtml.Contains("\"foot\""), "几何 JSON 带 midpoint / foot");
Check(consHtml.Contains("构造点：中点 / 垂足 / 交点由关系求解"), "播放器里有构造点求解");
Check(consHtml.Contains("\"names\":[\"A\",\"B\",\"C\"]"), "图元按 names 引用构造点");
Check(consHtml.Contains("几何图每档 1 拍"), "空拍判定认识「几何图每档 1 拍」（中间档不会被跳过）");
Check(consHtml.Contains("\"from\":\"A\",\"to\":\"M\""), "等长刻线支持 from/to（AM = MB 不用依赖多边形边）");
Check(consHtml.Contains("{\"type\":\"angle\",\"at\":\"A\",\"from\":\"B\",\"to\":\"C\",\"label\":\"\""),
    "角标支持空 label（只画弧、不标度数）");
Check(consHtml.Contains("\"type\":\"arc\",\"pts\":[],\"names\":[],\"label\":\"\",\"labels\":[],\"expr\":\"\",\"range\":0,\"step\":2,\"until\":0,\"dash\":false,\"major\":false,\"center\":\"A\",\"r\":0"),
    "圆规弧支持 center + through（半径不用手算）");
Check(consHtml.Contains("\"circleintersect\""), "两圆交点 circleIntersect 投影到 HTML");
Check(consHtml.Contains("\"near\":\"P\",\"span\":40"), "圆弧支持 near + span（只画交点附近的短弧）");

// labels 里的空串要活到渲染：'' = 这一位不标字母（否则会被自动补成点名，辅助点字母糊在图里）
var blankLabelYaml = """
meta: {title: 空标签测试, minutes: 10}
slides:
  - title: 作一条线段等于 2a-b
    type: demo
    cycle: 探究新知
    minutes: 10
    stem: 已知线段 \(a\)、\(b\)，作一条线段等于 \(2a-b\)。
    geo:
      objects:
        - {id: a1, type: point, x: 12, y: 20}
        - {id: a2, type: point, x: 40, y: 20}
        - {id: A, type: point, x: 12, y: 62}
        - {id: B, type: point, x: 40, y: 62}
      shapes:
        - {type: segment, names: [a1, a2], labels: [a, '']}
        - {type: segment, names: [A, B], labels: [A, B]}
    reveals:
      - '\(AB = a\)'
""";
var blankLabelLesson = DeckPlan.BuildLessonFromYaml(blankLabelYaml);
var blankLabelHtml = blankLabelLesson is null ? "" : WholeLessonHtml.Build(blankLabelLesson);
Check(blankLabelHtml.Contains("\"labels\":[\"a\",\"\"]"), "labels 里的空串保留到渲染（'' = 这一位不标字母）");

// ── 老师测试反馈（2026-11-29）：封面步进 / 封面标记 / 字母避让 / 端点 / 长度标注 ──
var coverFixYaml = """
meta: {title: 封面修复测试, minutes: 10, brand: Nova 课件, edition: 人教版 2024, lesson_no: "6.2", lesson_name: 线段比较与运算, period: "==ok:总第 3 课时==", org: 测试组, cover_variant: B}
slides:
  - {title: 封面, type: cover, cycle: 导入, minutes: 1, stem: 封面}
  - {title: 一, type: demo, cycle: 探究, minutes: 9, stem: 求 \(x+1=2\) 的解。}
""";
var coverFix = DeckPlan.BuildLessonFromYaml(coverFixYaml);
Check(coverFix is not null, "封面修复样例能装配");
if (coverFix is not null)
{
    DeckPlan.Check(coverFix, trustPlan: true);   // Check 里编译步号
    var coverSlide = coverFix.Cycles[0].Slides[0];
    Check(coverSlide.StepCount == 1 && coverSlide.Blocks.All(b => b.Step == 0),
        "封面页只占 1 步（进页即全显，按一下下一步就翻页）");
    var coverFixHtml = WholeLessonHtml.Build(coverFix);
    Check(coverFixHtml.Contains("c-ok"), "封面文字里的 ==ok:…== 会渲染成颜色（不再原样印出标记）");
    Check(!coverFixHtml.Contains("==ok:总第 3 课时=="), "封面上不出现 ==ok== 原始标记");
}

var lenMarkYaml = """
meta: {title: 长度标注测试, minutes: 10}
slides:
  - title: 线段的和
    type: demo
    cycle: 探究
    minutes: 10
    stem: 如图，\(AB = a\)，\(BC = b\)。
    geo:
      objects:
        - {id: A, type: point, x: 12, y: 50}
        - {id: B, type: point, x: 45, y: 50}
        - {id: C, type: point, x: 70, y: 50}
      shapes:
        - {type: segment, names: [A, B], labels: [A, B]}
        - {type: segment, names: [B, C], labels: ['', C]}
      marks:
        - {type: len, from: A, to: B, label: a}
        - {type: len, from: B, to: C, label: b, side: -1}
    reveals:
      - '\(AC = a + b\)'
""";
var lenMark = DeckPlan.BuildLessonFromYaml(lenMarkYaml);
var lenIssues = lenMark is null ? new List<string>() : DeckPlan.Check(lenMark, trustPlan: true);
Check(!lenIssues.Any(x => x.Contains("几何标注引用不到")), "len 长度标注（from/to）通过校验");
var lenHtml = lenMark is null ? "" : WholeLessonHtml.Build(lenMark);
Check(lenHtml.Contains("\"type\":\"len\",\"at\":\"\",\"from\":\"A\",\"to\":\"B\",\"label\":\"a\""),
    "len 长度标注进播放数据");
Check(lenHtml.Contains("else if (t === \"len\" && from && to && m.label)"), "播放器会画 len（文字压在这段中点上方）");
Check(lenHtml.Contains("\"type\":\"len\",\"at\":\"\",\"from\":\"B\",\"to\":\"C\",\"label\":\"b\",\"side\":-1"),
    "len 支持 side: -1（同一条线上嵌套标注时放线下方）");
Check(consHtml.Contains("queueLabels") && consHtml.Contains("placeLabels"),
    "几何字母统一排队摆放（顶点朝外、不压线、不压别的字母）");
Check(consHtml.Contains("const ends = t === \"segment\" ? [pts[0], pts[1] || pts[0]] : [pts[0]];"),
    "线段两端画端点、射线只画起点、直线不画端点");
Check(consHtml.Contains("const raw = Math.round((Number(f.width) || 0.3) * 100)"),
    "插图大小在所有版式（含无题干页）都生效");
Check(consHtml.Contains("paintGeos((!tlMode || !prefs.steps) ? null : (stepAt[i] || 1))"),
    "亮暗 / 字号切换会重绘几何图（以前函数名写成 paintGeo，被 try/catch 吞掉）");
Check(!consHtml.Contains("const dx = e.changedTouches[0].clientX - sx"),
    "单指左右滑不再翻页（板书手写时不会误翻页）");
Check(consHtml.Contains("body.annot-on #pagewrap .widget.wdrag"),
    "批注开启时拖拽卡仍可点击（抬到批注层之上，写字与点卡互不打架）");
Check(consHtml.Contains("let boardPen = !window.__novaEdMark, stagePen = !window.__novaEdMark"),
    "播放器默认开启手写 / 批注（编辑器预览默认关，避免盖住点选）");
Check(consHtml.Contains("class=\"imgzoom\"") && consHtml.Contains("class=\"imgfull"),
    "图片带「全屏查看」按钮 + 全屏浮层");
Check(consHtml.Contains("__novaImgFullClose"),
    "Esc / 点空白能关闭图片全屏层");

// 几何图与前面的说明 / 题干共用第一个步号：进页就能看到图的第 1 档（老师反馈「线段和差没有图了」）
var geoStepYaml = """
meta: {title: 几何同步测试, minutes: 10}
slides:
  - title: 说明加图
    type: define
    cycle: 探究
    minutes: 10
    stem: 如图，\(AC = a\)。
    geo:
      caption: 图 1
      objects:
        - {id: A, type: point, x: 10, y: 50}
        - {id: B, type: point, x: 60, y: 50}
        - {id: C, type: point, x: 85, y: 50}
      shapes:
        - {type: segment, names: [A, C], labels: [A, C], step: 1}
        - {type: point, names: [B], label: B, step: 2}
      marks: []
    reveals:
      - '\(AB = a\)'
""";
var geoStepLesson = DeckPlan.BuildLessonFromYaml(geoStepYaml);
Check(geoStepLesson is not null, "几何同步样例能装配");
if (geoStepLesson is not null)
{
    DeckPlan.Check(geoStepLesson, trustPlan: true);
    var gs = geoStepLesson.Cycles[0].Slides[0];
    var boxStep = gs.Blocks.First(b => b.Type == "box").Step;
    var geoStep = gs.Blocks.First(b => b.Type == "geo").Step;
    Check(boxStep == 1 && geoStep == 1, "几何图与前面的说明同一步出现（进页就能看到图）");
    Check(gs.StepCount == 3, "两档作图 + 一条揭示 = 3 步（图不再多占一拍）");
}

// 反例：引用不存在的点 / 不认识的构造类型要报出来（以前只能写死坐标，错了也看不出来）
var consBadLesson = new WholeLesson { Title = "构造错", Duration = 10 };
var consBadCycle = new WholeCycle { Label = "整课" };
var consBadSlide = new WholeSlide { Title = "错图", Type = "demo", Do = "作图", Minutes = 10 };
consBadSlide.Blocks.Add(new WholeBlock
{
    Type = "geo",
    Objects =
    [
        new GeoObject { Id = "A", Type = "point", X = 10, Y = 90 },
        new GeoObject { Id = "M", Type = "midpoint", A = "A", B = "Z" },
        new GeoObject { Id = "Q", Type = "circle-center", A = "A" },
    ],
    Shapes = [new GeoShape { Type = "segment", Names = ["A", "M"] }],
});
consBadCycle.Slides.Add(consBadSlide);
consBadLesson.Cycles.Add(consBadCycle);
var consBadIssues = DeckPlan.Check(consBadLesson, trustPlan: true);
Check(consBadIssues.Any(x => x.Contains("几何构造点引用不到")), "引用不到构造点会被报出来");
Check(consBadIssues.Any(x => x.Contains("几何构造点类型不支持")), "不认识的构造点类型会被报出来");

// 反例：标注引用一个没画出来的字母 → 必须报出来（否则直角 / 刻线静默消失）
var markBadLesson = new WholeLesson { Title = "标注错", Duration = 10 };
var markBadCycle = new WholeCycle { Label = "整课" };
var markBadSlide = new WholeSlide { Title = "错标注", Type = "demo", Do = "看图", Minutes = 10 };
markBadSlide.Blocks.Add(new WholeBlock
{
    Type = "geo",
    Objects = [new GeoObject { Id = "A", Type = "point", X = 20, Y = 60 }],
    Shapes = [new GeoShape { Type = "segment", Names = ["A", "B"], Pts = [[20, 60], [80, 60]] }],
    Marks = [new GeoMark { Type = "tick", From = "A", To = "X" }],
});
markBadCycle.Slides.Add(markBadSlide);
markBadLesson.Cycles.Add(markBadCycle);
var markBadIssues = DeckPlan.Check(markBadLesson, trustPlan: true);
Check(markBadIssues.Any(x => x.Contains("几何标注引用不到")), "标注引用没画出来的字母会被报出来");

// ── 页级 geo 装配（灵犀直接在自己的 lesson.yaml 里写 geo）──
var geoYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "geo.yaml"), Encoding.UTF8);
var geoLsnYaml = DeckPlan.BuildLessonFromYaml(geoYaml, "构造图装配测试");
Check(geoLsnYaml is not null, "geo.yaml 能装配");
var geoYamlSlides = geoLsnYaml?.Cycles.SelectMany(c => c.Slides).ToList() ?? [];
CheckEqual(geoYamlSlides.Count, 3, "geo.yaml 共 3 页");
var geoYamlBlock = geoYamlSlides.Skip(1).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(geoYamlBlock is not null && geoYamlBlock.Objects.Count == 3 && geoYamlBlock.Shapes.Count == 2 && geoYamlBlock.Marks.Count == 2,
    "中点页的 geo 块原样装配（3 个构造点 / 2 个图元 / 2 个刻线）");
var geoYamlCheck = geoLsnYaml is null ? new List<string>() : DeckPlan.Check(geoLsnYaml, trustPlan: true);
Check(!geoYamlCheck.Any(x => x.Contains("几何")), "geo.yaml 通过几何校验" +
    (geoYamlCheck.Count == 0 ? "" : "：" + string.Join("；", geoYamlCheck)));
var geoYamlHtml = geoLsnYaml is null ? "" : WholeLessonHtml.Build(geoLsnYaml);
Check(geoYamlHtml.Contains("\"near\":\"D\",\"span\":50"), "yaml 里的 arc near/span 装配到播放数据");
Check(geoYamlHtml.Contains("\"through\":[\"A\",\"B\"]"), "arc / 交点支持 through: [A, B]（半径 = |AB|，不用手算 r）");
Check(geoYamlHtml.Contains("\"linecircleintersect\""), "线圆交点 lineCircleIntersect 装配到播放数据（D 不再硬编码）");
Check(geoYamlHtml.Contains("\"type\":\"tick\",\"at\":\"\",\"from\":\"A\",\"to\":\"M\",\"label\":\"1\",\"side\":1,\"step\":3"),
    "yaml 里的 tick from/to 装配到播放数据");

// ── 角弧半径 + 折纸轴对称（灵犀《第6课时反馈 渲染能力请求》）──
var rrYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "geo-radius-reflect.yaml"), Encoding.UTF8);
var rrLsn = DeckPlan.BuildLessonFromYaml(rrYaml, "角弧半径与折纸");
Check(rrLsn is not null, "geo-radius-reflect.yaml 能装配");
var rrSlides = rrLsn!.Cycles.SelectMany(c => c.Slides).ToList();
var rrMarks = rrSlides[0].Blocks.First(b => b.Type == "geo").Marks;
CheckEqual(rrMarks.Count, 2, "相邻角两个 angle mark");
CheckEqual(rrMarks[0].Radius, 18d, "angle 的 radius 原样装配（小弧）");
CheckEqual(rrMarks[1].Radius, 32d, "angle 的 radius 原样装配（大弧）");
var rrGeo2 = rrSlides[1].Blocks.First(b => b.Type == "geo");
CheckEqual(rrGeo2.Anim, "reflect", "reflect 动画装配");
CheckEqual(string.Join(",", rrGeo2.Axis), "O,C", "对称轴 axis: [O, C] 装配");
var rrCheck = DeckPlan.Check(rrLsn, trustPlan: true);
Check(!rrCheck.Any(x => x.Contains("几何")), "radius + reflect 通过几何校验" +
    (rrCheck.Count == 0 ? "" : "：" + string.Join("；", rrCheck)));
var rrHtml = WholeLessonHtml.Build(rrLsn);
Check(rrHtml.Contains("\"radius\":18") && rrHtml.Contains("\"radius\":32"), "radius 投影到播放数据");
Check(rrHtml.Contains("\"axis\":[\"O\",\"C\"]"), "axis 投影到播放数据");
Check(rrHtml.Contains("geoAnimReflect"), "播放器带 reflect 动画实现");
// 投影级断言：Build 会跑 Normalize，anim 被白名单清掉的话这里就露馅
// （只断言「JS 里有 geoAnimReflect」不够——函数在、数据被清空，页面照样只画静态图）
Check(rrHtml.Contains("\"anim\":\"reflect\""), "Normalize 之后播放数据仍带 anim:reflect");
Check(rrHtml.Contains("\"endLabel\":\"B\""), "reflect 的镜像端点标签没被 Normalize 清掉");
// 两份 anim 白名单（Normalize 与 Check）必须逐个对得上，漏一个就是「校验通过但渲染成静态图」
foreach (var an in new[] { "point", "line", "plane", "rotate", "reflect" })
{
    var bl = new WholeBlock { Type = "geo", Anim = an, Step = 2, Caption = "动画" };
    if (an == "plane") { bl.Preset = "rect-rotate-cylinder"; bl.R = 3; bl.H = 5; }
    if (an == "rotate") bl.Sweep = 90;
    if (an == "reflect")
    {
        bl.Axis = ["O", "C"];
        bl.Shapes = [new GeoShape { Type = "ray", Names = ["O", "A"] }];
    }
    var anLsn = new WholeLesson
    {
        Title = "anim",
        Cycles = [new WholeCycle { Label = "c", Slides = [new WholeSlide { Title = "p", Type = "demo", Blocks = [bl] }] }],
    };
    Check(WholeLessonHtml.Build(anLsn).Contains("\"anim\":\"" + an + "\""),
        "Normalize 白名单认 anim: " + an + "（与 Check 对齐）");
}
var rrBad = DeckPlan.BuildLessonFromYaml(rrYaml.Replace("axis: [O, C]", "axis: [O]"), "缺轴")!;
Check(DeckPlan.Check(rrBad, trustPlan: true).Any(x => x.Contains("axis")), "reflect 缺一个轴点名会被报出来");
var rrClamp = DeckPlan.BuildLessonFromYaml(rrYaml.Replace("radius: 32", "radius: 500"), "夹取")!;
WholeLessonHtml.Build(rrClamp);
CheckEqual(rrClamp.Cycles.SelectMany(c => c.Slides).First().Blocks.First(b => b.Type == "geo").Marks[1].Radius, 200d,
    "radius 过大夹到 200（不把弧画出图外）");

// ── 一般折叠：裁剪 / 两侧独立 / 折痕推导 / divide 定比分点 / 重叠高亮 ──
var foldYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "geo-fold.yaml"), Encoding.UTF8);
var foldLsn = DeckPlan.BuildLessonFromYaml(foldYaml, "一般折叠");
Check(foldLsn is not null, "geo-fold.yaml 能装配");
CheckEqual(foldLsn!.Cycles.Sum(c => c.Slides.Count), 4, "geo-fold.yaml 共 4 页");
var foldSlides = foldLsn.Cycles.SelectMany(c => c.Slides).ToList();
var foldGeos = foldSlides.Select(s => s.Blocks.First(b => b.Type == "geo")).ToList();
CheckEqual(foldGeos[0].Side, "A", "side 点名原样装配（折含 A 的那侧）");
Check(foldGeos[0].Overlap, "overlap 原样装配");
CheckEqual(foldGeos[3].Side, "both", "side: both 装配");
CheckEqual(foldGeos[3].FoldAngle, 90d, "foldAngle: 90 装配（立起成帐篷）");
CheckEqual(foldGeos[1].Crease!.PerpBisector.Count, 2, "crease.perpBisector 装配（把 A 折到 C）");
CheckEqual(foldGeos[2].Crease!.Vertex, "D", "crease.vertex 装配");
CheckEqual(string.Join(",", foldGeos[2].Crease!.Onto), "A,B", "crease.onto 装配");
CheckEqual(foldGeos[2].Crease!.Through, "A", "crease.through 装配");
CheckEqual(foldGeos[2].Crease!.Near, "B", "crease.near 装配（两个落点解取靠近 B 的）");
// divide 定比分点：AE:EB = 1:2，灵犀不用手算坐标
var divObj = foldGeos[0].Objects.First(o => o.Id == "F");
CheckEqual(divObj.Type, "divide", "divide 构造点类型装配");
CheckEqual(divObj.Ratio, "1:2", "divide 的 ratio 原样装配");
var foldCheck = DeckPlan.Check(foldLsn, trustPlan: true);
Check(!foldCheck.Any(x => x.Contains("几何")), "一般折叠通过几何校验" +
    (foldCheck.Count == 0 ? "" : "：" + string.Join("；", foldCheck)));
var foldHtml = WholeLessonHtml.Build(foldLsn);
Check(foldHtml.Contains("\"type\":\"divide\"") && foldHtml.Contains("\"ratio\":\"1:2\""), "divide 投影到播放数据");
Check(foldHtml.Contains("\"side\":\"A\"") && foldHtml.Contains("\"side\":\"both\""), "side 投影到播放数据");
Check(foldHtml.Contains("\"foldAngle\":90"), "foldAngle 投影到播放数据");
Check(foldHtml.Contains("\"overlap\":true"), "overlap 投影到播放数据");
Check(foldHtml.Contains("\"perpBisector\":[\"A\",\"C\"]"), "crease.perpBisector 投影到播放数据");
Check(foldHtml.Contains("\"vertex\":\"D\""), "crease.vertex 投影到播放数据");
Check(foldHtml.Contains("clipHalf") && foldHtml.Contains("lineCircle"), "播放器带半平面裁剪与线圆交点解算");
// 动画层要能拿到解算后的构造点表（否则 midpoint/divide 当折痕端点会静默不播）
Check(foldHtml.Contains("__novaGeoCN"), "drawGeo 把解算点表挂到画布供动画层取用");
// foldAngle 夹取
var foldClamp = DeckPlan.BuildLessonFromYaml(foldYaml.Replace("foldAngle: 90", "foldAngle: 400"), "夹取")!;
WholeLessonHtml.Build(foldClamp);
CheckEqual(foldClamp.Cycles.SelectMany(c => c.Slides).Last().Blocks.First(b => b.Type == "geo").FoldAngle, 180d,
    "foldAngle 过大夹到 180");
// 校验：缺折痕 / 引用解不到 / 凹多边形
var noCrease = new WholeLesson
{
    Title = "缺折痕",
    Cycles = [new WholeCycle { Label = "c", Slides = [new WholeSlide { Title = "p", Type = "demo",
        Blocks = [new WholeBlock { Type = "geo", Anim = "reflect",
            Objects = [new GeoObject { Id = "O", Type = "point", X = 50, Y = 10 }, new GeoObject { Id = "C", Type = "point", X = 50, Y = 90 }],
            Shapes = [new GeoShape { Type = "polygon", Pts = [[20, 20], [80, 20], [80, 80]] }] }] }] }],
};
Check(DeckPlan.Check(noCrease, trustPlan: true).Any(x => x.Contains("axis")), "reflect 缺 axis 与 crease 会被报出来");
var badRef = new WholeLesson
{
    Title = "引用不到",
    Cycles = [new WholeCycle { Label = "c", Slides = [new WholeSlide { Title = "p", Type = "demo",
        Blocks = [new WholeBlock { Type = "geo", Anim = "reflect", Axis = ["O", "ZZZ"],
            Objects = [new GeoObject { Id = "O", Type = "point", X = 50, Y = 10 }, new GeoObject { Id = "C", Type = "point", X = 50, Y = 90 }],
            Shapes = [new GeoShape { Type = "polygon", Pts = [[20, 20], [80, 20], [80, 80]] }] }] }] }],
};
var badRefIssues = DeckPlan.Check(badRef, trustPlan: true);
Check(badRefIssues.Any(x => x.Contains("ZZZ")), "折痕引用解不到的点名会被报出来：" + string.Join("；", badRefIssues));
var concave = new WholeLesson
{
    Title = "凹多边形",
    Cycles = [new WholeCycle { Label = "c", Slides = [new WholeSlide { Title = "p", Type = "demo",
        Blocks = [new WholeBlock { Type = "geo", Anim = "reflect", Axis = ["O", "C"],
            Objects = [new GeoObject { Id = "O", Type = "point", X = 50, Y = 10 }, new GeoObject { Id = "C", Type = "point", X = 50, Y = 90 }],
            Shapes = [new GeoShape { Type = "polygon", Pts = [[20, 20], [50, 40], [80, 20], [80, 80], [20, 80]] }] }] }] }],
};
Check(DeckPlan.Check(concave, trustPlan: true).Any(x => x.Contains("凹多边形")), "凹多边形折叠会被提示（裁剪会画多余连接边）");

// ── 立体展开图（net）：正方体 11 / 长方体 54 由枚举得到，折叠/展开同一铰链树引擎 ──
var netYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "geo-net.yaml"), Encoding.UTF8);
var netLsn = DeckPlan.BuildLessonFromYaml(netYaml, "立体展开图");
Check(netLsn is not null, "geo-net.yaml 能装配");
var netSlides = netLsn!.Cycles.SelectMany(c => c.Slides).ToList();
var netG0 = netSlides[0].Blocks.First(b => b.Type == "geo");
var netG1 = netSlides[1].Blocks.First(b => b.Type == "geo");
CheckEqual(netG0.Net, "cube", "net: cube 装配");
CheckEqual(netG0.NetMode, "fold", "mode: fold 装配");
CheckEqual(netG1.Net, "cuboid", "net: cuboid 装配");
CheckEqual(string.Join(",", netG1.NetDims), "3,2,1", "cuboid dims 装配");
CheckEqual(netG1.NetWhich, 5, "which 装配");
CheckEqual(netG1.NetMode, "unfold", "mode: unfold 装配");
var netCheck = DeckPlan.Check(netLsn, trustPlan: true);
Check(!netCheck.Any(x => x.Contains("几何")), "立体展开图通过几何校验" +
    (netCheck.Count == 0 ? "" : "：" + string.Join("；", netCheck)));
var netHtml = WholeLessonHtml.Build(netLsn);
Check(netHtml.Contains("geoAnimNet") && netHtml.Contains("netsFor"), "播放器带净图枚举与铰链树折叠引擎");
Check(netHtml.Contains("\"net\":\"cube\"") && netHtml.Contains("\"net\":\"cuboid\""), "net 类型投影到播放数据");
Check(netHtml.Contains("\"dims\":[3,2,1]"), "dims 投影到播放数据");
Check(netHtml.Contains("\"mode\":\"unfold\""), "mode 投影到播放数据");
CheckEqual(string.Join(",", netG0.NetDims), "1,1,1", "cube 的 dims 归一为 1,1,1");
var netNoDims = new WholeLesson
{
    Title = "缺dims",
    Cycles = [new WholeCycle { Label = "c", Slides = [new WholeSlide { Title = "p", Type = "demo",
        Blocks = [new WholeBlock { Type = "geo", Anim = "net", Net = "cuboid" }] }] }],
};
Check(DeckPlan.Check(netNoDims, trustPlan: true).Any(x => x.Contains("dims")), "cuboid 缺 dims 会被报出来");

// ── 几何可读性：width / dot / marks 继承色（灵犀《Nova几何可读性与表现力升级》）──
var wYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "geo-width.yaml"), Encoding.UTF8);
var wLsn = DeckPlan.BuildLessonFromYaml(wYaml, "线宽点径");
Check(wLsn is not null, "geo-width.yaml 能装配");
var wGeo = wLsn!.Cycles.SelectMany(c => c.Slides).First().Blocks.First(b => b.Type == "geo");
CheckEqual(wGeo.Shapes[0].Width, 7d, "shape width:7 装配");
CheckEqual(wGeo.Shapes[1].Width, 3d, "shape width:3 装配");
CheckEqual(wGeo.Shapes[2].Dot, 9d, "point dot:9 装配");
var wCheck = DeckPlan.Check(wLsn, trustPlan: true);
Check(!wCheck.Any(x => x.Contains("几何")), "线宽点径页通过几何校验");
var wHtml = WholeLessonHtml.Build(wLsn);
Check(wHtml.Contains("\"width\":7") && wHtml.Contains("\"width\":3"), "width 投影到播放数据");
Check(wHtml.Contains("\"dot\":9"), "dot 投影到播放数据");
var wClamp = DeckPlan.BuildLessonFromYaml(wYaml.Replace("width: 7", "width: 200").Replace("dot: 9", "dot: 100"), "夹取")!;
WholeLessonHtml.Build(wClamp);
var wGeo2 = wClamp.Cycles.SelectMany(c => c.Slides).First().Blocks.First(b => b.Type == "geo");
CheckEqual(wGeo2.Shapes[0].Width, 12d, "width 过大夹到 12");
CheckEqual(wGeo2.Shapes[2].Dot, 16d, "dot 过大夹到 16");

// ── 滑块探究件（widget.kind=slider）：常驻 + foot 走揭示 + expr 白名单 ──
var slYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "widget-slider.yaml"), Encoding.UTF8);
var slLsn = DeckPlan.BuildLessonFromYaml(slYaml, "滑块探究");
Check(slLsn is not null, "widget-slider.yaml 能装配");
var slSlide = slLsn!.Cycles.SelectMany(c => c.Slides).First();
CheckEqual(slSlide.Widget!.Kind, "slider", "widget.kind=slider 装配");
CheckEqual(slSlide.WidgetStep, 0, "滑块常驻不占拍（widgetStep=0）");
CheckEqual(slSlide.Widget.Readouts.Count, 2, "两条读数装配");
Check(slSlide.Reveal.Any(r => r.Content.Contains("余角与 α 的和都是 90°")), "foot 并入揭示走闸门");
var slCheck = DeckPlan.Check(slLsn, trustPlan: true);
Check(!slCheck.Any(x => x.Contains("滑块")), "合法滑块通过校验" + (slCheck.Count == 0 ? "" : "：" + string.Join("；", slCheck)));
var slHtml = WholeLessonHtml.Build(slLsn);
Check(slHtml.Contains("\"kind\":\"slider\"") && slHtml.Contains("wsrange"), "滑块投影 + range 渲染分支在");
// expr 白名单：Math.sin(v) 必须被拒
var slBad = DeckPlan.BuildLessonFromYaml(slYaml, "坏expr")!;
slBad.Cycles.SelectMany(c => c.Slides).First().Widget!.Readouts[0].Expr = "Math.sin(v)";
Check(DeckPlan.Check(slBad, trustPlan: true).Any(x => x.Contains("expr")), "expr 写 Math.sin(v) 被确定性校验拒绝");
var slBad2 = DeckPlan.BuildLessonFromYaml(slYaml.Replace("min: 10", "min: 90"), "坏min")!;
Check(DeckPlan.Check(slBad2, trustPlan: true).Any(x => x.Contains("min")), "min >= max 被校验拒绝");

// ── 滑块几何联动（widget.kind=slider + 同页 geo：坐标算式引用 v，构造点运行时重算）──
var sgYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "widget-slider-geo.yaml"), Encoding.UTF8);
var sgLsn = DeckPlan.BuildLessonFromYaml(sgYaml, "滑块联动");
Check(sgLsn is not null, "widget-slider-geo.yaml 能装配");
var sgSlide = sgLsn!.Cycles.SelectMany(c => c.Slides).First();
var sgGeo = sgSlide.Blocks.First(b => b.Type == "geo");
CheckEqual(sgGeo.Objects.First(o => o.Id == "C").XExpr, "10 + v * 8", "坐标算式字符串落到 XExpr");
CheckEqual(sgGeo.Objects.First(o => o.Id == "C").X, 0d, "算式点的字面 x 置 0（运行时求值）");
Check(sgGeo.Objects.Any(o => o.Id == "M" && o.Type == "midpoint") && sgGeo.Objects.Any(o => o.Id == "N" && o.Type == "midpoint"), "M/N 中点构造点装配");
CheckEqual(sgSlide.Widget!.Readouts[1].Expr, "5", "常数读数 expr 原样装配");
var sgCheck = DeckPlan.Check(sgLsn, trustPlan: true);
Check(sgCheck.Count == 0, "滑块+geo 联动页校验通过" + (sgCheck.Count == 0 ? "" : "：" + string.Join("；", sgCheck)));
CheckEqual(sgGeo.Step, 0, "滑块页 geo 进页全画不占拍（step=0）");
CheckEqual(sgSlide.StepCount, 3, "滑块页步数 = 题干 + 揭示 + foot（geo 不占拍）");
var sgHtml = WholeLessonHtml.Build(sgLsn);
Check(sgHtml.Contains("\"xExpr\":\"10 \\u002B v * 8\""), "xExpr 投影到播放数据（+ 被 JSON 转义为 \\u002B）");
Check(sgHtml.Contains("function evalArith"), "坐标算式求值器在播放页");
Check(sgHtml.Contains("function coordVal"), "坐标 clamp 求值在播放页");
var sgEd = DeckEditorHtml.Build(sgHtml);
Check(sgEd.Contains("var isSlider ="), "编辑器步号重编认识滑块页（geo 全画 / 滑块常驻）");
// 坐标算式文法：函数名 / 其它标识符必须被拒
foreach (var badExpr in new[] { "Math.sin(v)", "w", "10 + w * 8", "v = 3" })
{
    var bad = DeckPlan.BuildLessonFromYaml(sgYaml, "坏坐标")!;
    bad.Cycles.SelectMany(c => c.Slides).First().Blocks.First(b => b.Type == "geo")
        .Objects.First(o => o.Id == "C").XExpr = badExpr;
    Check(DeckPlan.Check(bad, trustPlan: true).Any(x => x.Contains("坐标算式")), $"坐标算式 {badExpr} 被校验拒绝");
}
// 引用 v 但本页没有滑块 → 报出来
var noSlider = DeckPlan.BuildLessonFromYaml(sgYaml, "无滑块")!;
noSlider.Cycles.SelectMany(c => c.Slides).First().Widget = null;
Check(DeckPlan.Check(noSlider, trustPlan: true).Any(x => x.Contains("没有滑块")), "坐标引用 v 但无滑块被校验拒绝");
// 不带 geo 的纯数字滑块页零影响（数据里没有坐标算式；渲染器自带求值器不算）
Check(!slLsn.Cycles.SelectMany(c => c.Slides).SelectMany(s => s.Blocks)
    .Where(b => b.Type == "geo").SelectMany(b => b.Objects)
    .Any(o => o.XExpr.Length > 0 || o.YExpr.Length > 0), "纯数字滑块页不引入坐标算式");

// ── orbit 轨道绑定（point.orbit：绕中心按半径/角度转，滑块驱动角度）──
var orbYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "widget-slider-orbit.yaml"), Encoding.UTF8).Replace("\r\n", "\n");
var orbLsn = DeckPlan.BuildLessonFromYaml(orbYaml, "orbit");
Check(orbLsn is not null, "widget-slider-orbit.yaml 能装配");
var orbSlide = orbLsn!.Cycles.SelectMany(c => c.Slides).First();
var orbGeo = orbSlide.Blocks.First(b => b.Type == "geo");
var orbB = orbGeo.Objects.First(o => o.Id == "B");
Check(orbB.Orbit is { Center: "O", R: 40, Deg: "v" }, "orbit 三参数装配（center/r/deg）");
var orbCheck = DeckPlan.Check(orbLsn, trustPlan: true);
Check(orbCheck.Count == 0, "orbit 页校验通过" + (orbCheck.Count == 0 ? "" : "：" + string.Join("；", orbCheck)));
var orbHtml = WholeLessonHtml.Build(orbLsn);
Check(orbHtml.Contains("\"orbit\":{\"center\":\"O\",\"r\":40,\"deg\":\"v\"}"), "orbit 投影到播放数据");
Check(orbHtml.Contains("o.orbit && CN[o.orbit.center]"), "orbit 进逐帧解算循环");
// 反例：deg 文法 / center 解不到 / 与 x/y 并存 / r 值域 / 嵌套 / 无滑块引用 v
var orbBadDeg = DeckPlan.BuildLessonFromYaml(orbYaml, "坏deg")!;
orbBadDeg.Cycles.SelectMany(c => c.Slides).First().Blocks.First(b => b.Type == "geo")
    .Objects.First(o => o.Id == "B").Orbit!.Deg = "Math.sin(v)";
Check(DeckPlan.Check(orbBadDeg, trustPlan: true).Any(x => x.Contains("deg 文法外")), "orbit deg 写 Math.sin(v) 被拒绝");
var orbBadCenter = DeckPlan.BuildLessonFromYaml(orbYaml.Replace("center: O, r: 40", "center: Z, r: 40"), "坏center")!;
Check(DeckPlan.Check(orbBadCenter, trustPlan: true).Any(x => x.Contains("orbit 中心点名解不到")), "orbit center 解不到被拒绝");
var orbBadBoth = DeckPlan.BuildLessonFromYaml(orbYaml.Replace("orbit: {center: O, r: 40, deg: v}", "x: 5, orbit: {center: O, r: 40, deg: v}"), "并存")!;
Check(DeckPlan.Check(orbBadBoth, trustPlan: true).Any(x => x.Contains("互斥")), "orbit 与字面 x 并存被拒绝");
var orbBadR = DeckPlan.BuildLessonFromYaml(orbYaml.Replace("r: 40", "r: 0"), "r0")!;
Check(DeckPlan.Check(orbBadR, trustPlan: true).Any(x => x.Contains("r 须在")), "orbit r=0 被拒绝");
var orbNest = DeckPlan.BuildLessonFromYaml(orbYaml, "嵌套")!;
orbNest.Cycles.SelectMany(c => c.Slides).First().Blocks.First(b => b.Type == "geo")
    .Objects.First(o => o.Id == "O").Orbit = new WholeOrbit { Center = "A", R = 10, Deg = "0" };
Check(DeckPlan.Check(orbNest, trustPlan: true).Any(x => x.Contains("嵌套")), "orbit 嵌套被拒绝");
var orbNoSlider = DeckPlan.BuildLessonFromYaml(orbYaml, "无滑块")!;
orbNoSlider.Cycles.SelectMany(c => c.Slides).First().Widget = null;
Check(DeckPlan.Check(orbNoSlider, trustPlan: true).Any(x => x.Contains("没有滑块")), "orbit deg 引用 v 但无滑块被拒绝");

// ── 图形变换动画（translate / spin / dilate）：像由 Nova 生成，灵犀只写原图 + 参数 ──
var xfYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "geo-transform.yaml"), Encoding.UTF8).Replace("\r\n", "\n");
var xfLsn = DeckPlan.BuildLessonFromYaml(xfYaml, "图形变换");
Check(xfLsn is not null, "geo-transform.yaml 能装配");
var xfSlides = xfLsn!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(xfSlides.Count, 5, "四种变换 + 混合页装配");
var xfCheck = DeckPlan.Check(xfLsn, trustPlan: true);
Check(xfCheck.Count == 0, "变换页校验通过" + (xfCheck.Count == 0 ? "" : "：" + string.Join("；", xfCheck)));
Check(xfSlides.All(s => s.StepCount == 2), "变换页步数 = 题干 + 动画拍（像不另占拍）");
Check(xfSlides.All(s => !s.Blocks.First(b => b.Type == "geo").Objects.Any(o => o.Gen)), "模型不存 gen 产物（保存幂等）");
var xfHtml = WholeLessonHtml.Build(xfLsn);
Console.WriteLine("DBG xf titles=" + string.Join("/", xfSlides.Select(s => s.Title)) + " k-1=" + xfHtml.Contains("\"k\":-1") + " fixed=" + xfHtml.Contains("\"fixed\":true"));
Check(xfHtml.Contains("\"id\":\"A\\u2032\",\"type\":\"translate\"") && xfHtml.Contains("\"src\":\"A\""), "translate 生成点投影（A′ ← A，撇号被 JSON 转义）");
Check(xfHtml.Contains("\"type\":\"spin\"") && xfHtml.Contains("\"ang\":90"), "spin 生成点带角度");
Check(xfHtml.Contains("\"k\":2") && xfHtml.Contains("\"r\":20"), "dilate k=2 圆半径 ×2");
Check(xfHtml.Contains("\"k\":-1"), "反向位似 k=-1 投影");
Check(xfHtml.Contains("function geoAnimXform"), "变换动画层在播放页");
Check(xfHtml.Contains("\"fixed\":true"), "fixed 参照图元投影");
Check(!xfHtml.Contains("D\u2032"), "fixed 图元不生成像（无 D′）");
var xfAllFixed = DeckPlan.BuildLessonFromYaml(xfYaml.Replace("labels: [A, B, C], step: 1", "labels: [A, B, C], fixed: true, step: 1"), "全fixed")!;
Check(DeckPlan.Check(xfAllFixed, trustPlan: true).Any(x => x.Contains("全写了 fixed")), "全 fixed 无可动图元被校验拒绝");
var xfHtml2 = WholeLessonHtml.Build(xfLsn);
CheckEqual(xfHtml2.Length, xfHtml.Length, "重复 Build 不叠出第二份像");
var xfSave = WholeLessonHtml.LessonFromEmbeddedHtml(xfHtml);
if (xfSave is not null) WholeLessonHtml.Build(xfSave);   // 保存路径会 Normalize：gen 产物被清掉
Check(xfSave is not null && !xfSave.Cycles.SelectMany(c => c.Slides).SelectMany(s => s.Blocks)
    .Where(b => b.Type == "geo").SelectMany(b => b.Objects).Any(o => o.Gen), "从播放页还原的模型也不带 gen");
// 参数反例：缺 center / k=0 / 零向量 / 点名解不到 / 手写 pts
var xfBadCenter = DeckPlan.BuildLessonFromYaml(xfYaml.Replace("center: O\n      angle: 90", "angle: 90"), "缺center")!;
Check(DeckPlan.Check(xfBadCenter, trustPlan: true).Any(x => x.Contains("center")), "spin 缺 center 被校验拒绝");
var xfBadK = DeckPlan.BuildLessonFromYaml(xfYaml.Replace("k: 2", "k: 0"), "k0")!;
Check(DeckPlan.Check(xfBadK, trustPlan: true).Any(x => x.Contains("k")), "dilate k=0 被校验拒绝");
var xfBadVec = DeckPlan.BuildLessonFromYaml(xfYaml.Replace("dx: 30", "dx: 0"), "零向量")!;
Check(DeckPlan.Check(xfBadVec, trustPlan: true).Any(x => x.Contains("dx/dy")), "translate 零向量被校验拒绝");
var xfBadRef = DeckPlan.BuildLessonFromYaml(xfYaml.Replace("center: O\n      k: 2", "center: Z\n      k: 2"), "坏center")!;
Check(DeckPlan.Check(xfBadRef, trustPlan: true).Any(x => x.Contains("变换点名解不到")), "center 点名解不到被校验拒绝");
var xfBadPts = DeckPlan.BuildLessonFromYaml(xfYaml.Replace("names: [A, B, C], labels: [A, B, C], step: 1", "pts: [[15,65],[35,65],[25,35]], step: 1"), "手写pts")!;
Check(DeckPlan.Check(xfBadPts, trustPlan: true).Any(x => x.Contains("names 引用点名")), "变换页手写 pts 被校验拒绝");

// ── 页级 geo 动画（geo.anim：点动成线 / 线动成面 / 面动成体，灵犀《第六章 geo.anim 能力需求》v2）──
var geoAnimYaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "geo-anim.yaml"), Encoding.UTF8);
var geoAnimLsn = DeckPlan.BuildLessonFromYaml(geoAnimYaml, "几何动画装配测试");
Check(geoAnimLsn is not null, "geo-anim.yaml 能装配");
var geoAnimSlides = geoAnimLsn?.Cycles.SelectMany(c => c.Slides).ToList() ?? [];
var geoAnimPoint = geoAnimSlides.Skip(1).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(geoAnimPoint is { Anim: "point", Duration: 3000, Step: 2 }, "point 动画：anim / duration / step 原样装配");
var geoAnimLine = geoAnimSlides.Skip(2).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(geoAnimLine is { Anim: "line", Duration: 2000 }, "line 动画：anim / duration 原样装配");
var geoAnimPlane = geoAnimSlides.Skip(3).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(geoAnimPlane is { Anim: "plane", Preset: "rect-rotate-cylinder", R: 2, H: 3 },
    "plane 动画：preset / r / h 原样装配（没有图元的动画块不被丢弃）");
var geoAnimCone = geoAnimSlides.Skip(4).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(geoAnimCone is { Preset: "right-triangle-rotate-cone", R: 2, H: 3 }, "圆锥预设：r / h 原样装配");
var geoAnimFrustum = geoAnimSlides.Skip(5).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(geoAnimFrustum is { Preset: "trapezoid-rotate-frustum", R1: 1.5, R2: 2.5, H: 3 }, "圆台预设：r1 / r2 / h 原样装配");
var geoAnimSphere = geoAnimSlides.Skip(6).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(geoAnimSphere is { Preset: "semicircle-rotate-sphere", R: 2 }, "球预设：r 原样装配");
var geoAnimCheck = geoAnimLsn is null ? new List<string>() : DeckPlan.Check(geoAnimLsn, trustPlan: true);
Check(!geoAnimCheck.Any(x => x.Contains("几何")), "geo-anim.yaml 通过几何校验" +
    (geoAnimCheck.Count == 0 ? "" : "：" + string.Join("；", geoAnimCheck)));
var geoAnimHtml = geoAnimLsn is null ? "" : WholeLessonHtml.Build(geoAnimLsn);
Check(geoAnimHtml.Contains("\"anim\":\"point\""), "point 动画写进播放数据");
Check(geoAnimHtml.Contains("\"anim\":\"plane\",\"duration\":3000,\"preset\":\"rect-rotate-cylinder\",\"r\":2,\"h\":3"),
    "plane 动画的 preset / r / h 写进播放数据");
Check(geoAnimHtml.Contains("geoAnimPoint") && geoAnimHtml.Contains("geoAnimLine") && geoAnimHtml.Contains("geoAnimPlane"),
    "模板带三种几何动画的渲染函数");
var geoAnimStraight = geoAnimSlides.Skip(7).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(geoAnimStraight is { Anim: "rotate", Sweep: 180, EndLabel: "B", Duration: 4000 },
    "rotate 平角：sweep / endLabel / duration 原样装配");
var geoAnimFull = geoAnimSlides.Skip(8).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(geoAnimFull is { Anim: "rotate", Sweep: 360 }, "rotate 周角：sweep 360 原样装配");
var geoAnimClockwise = geoAnimSlides.Skip(9).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(geoAnimClockwise is { Anim: "rotate", Sweep: -40, EndLabel: "B" },
    "rotate 顺时针：sweep -40 原样装配（负数=顺时针）");
Check(geoAnimHtml.Contains("__novaStaticLayer") && geoAnimHtml.Contains("drawStaticBase"),
    "rotate 动画下面铺静态底图（罗盘 / 度数标注同时显示）");
Check(geoAnimHtml.Contains("if (later && up > animStep)"),
    "later 分支静态补画（动画后还有图元时不再清空画布）");
// 动画编步：动作块的 step 是「动画那一拍」，不能把题干推到动画后面
var animStepYaml = """
meta: {title: 动画编步, minutes: 10}
slides:
  - title: 封面
    type: cover
    cycle: 导入
    stem: 动画编步
  - title: 方位角
    type: demo
    cycle: 例题
    stem: 从正南转到 OA。
    geo:
      anim: rotate
      sweep: 60
      endLabel: A
      duration: 4000
      step: 2
      objects:
        - {id: O, type: point, x: 50, y: 55}
        - {id: S, type: point, x: 50, y: 94}
        - {id: A, type: point, x: 76, y: 70}
      shapes:
        - {type: ray, names: [O, S], labels: [O, 南], step: 1}
        - {type: ray, names: [O, A], labels: ['', A], step: 2}
      marks:
        - {type: angle, at: O, from: 南, to: A, label: 60°, step: 2}
    reveals:
      - 终边 OA
""";
var animStepLsn = DeckPlan.BuildLessonFromYaml(animStepYaml, "动画编步");
if (animStepLsn is not null) DeckPlan.CompileSteps(animStepLsn);
var animStepSlide = animStepLsn?.Cycles.SelectMany(c => c.Slides).FirstOrDefault(s => s.Title == "方位角");
Check(animStepSlide is { StepCount: 3, Blocks: [{ Type: "problem", Step: 1 }, { Anim: "rotate", Step: 2 }], Reveal: [{ Step: 3 }] },
    "动画编步：题干 1 → 动画 2 → 揭示 3（题干不被推到动画之后）");
var animStepEditor = animStepLsn is null ? "" : DeckEditorHtml.Build(WholeLessonHtml.Build(animStepLsn));
Check(animStepEditor.Contains(".edStep.anim") && animStepEditor.Contains("edAnimStep") &&
      animStepEditor.Contains("动画 · 第 "),
    "编辑器：动画块有独立步号角标与动画参数表单");
Check(geoAnimHtml.Contains("(anim ? ' data-gbase=\"1\"' : '')"),
    "所有动画块从第 1 拍显示静态帧（point / line / plane 不在进页就播）");
Check(geoAnimHtml.Contains("geoAnimRotate"), "模板带射线旋转的渲染函数");
Check(geoAnimHtml.Contains("\"anim\":\"rotate\",\"duration\":4000"), "rotate 动画写进播放数据");
// 原型字段别名：angle / imageLabels 与 sweep / endLabel 等价
var rotateAliasYaml = """
meta: {title: rotate 别名, minutes: 10}
slides:
  - title: 封面
    type: cover
    cycle: 导入
    stem: 别名
    minutes: 1
  - title: 旋转
    type: demo
    cycle: 探究
    stem: 别名写法
    minutes: 4
    geo:
      caption: 旋转
      anim: rotate
      angle: 180
      imageLabels: [P]
      objects:
        - {id: O, type: point, x: 50, y: 55}
        - {id: A, type: point, x: 86, y: 55}
      shapes:
        - {type: ray, names: [O, A], step: 1}
      step: 2
""";
var rotateAliasLsn = DeckPlan.BuildLessonFromYaml(rotateAliasYaml, "rotate 别名");
var rotateAliasGeo = rotateAliasLsn?.Cycles.SelectMany(c => c.Slides).SelectMany(s => s.Blocks)
    .FirstOrDefault(b => b.Type == "geo" && b.Anim == "rotate");
Check(rotateAliasGeo is { Sweep: 180, EndLabel: "P" }, "角度别名：angle → sweep、imageLabels[0] → endLabel");
// rotate 反例：缺 sweep / 缺起始射线都要报出来
var geoRotateBad = new WholeLesson
{
    Title = "rotate 反例",
    Cycles = [new WholeCycle { Label = "探究", Slides = [
        new WholeSlide { Title = "缺射线", Type = "demo", Blocks = [
            new WholeBlock { Type = "geo", Anim = "rotate", Sweep = 180 } ] },
        new WholeSlide { Title = "缺角度", Type = "demo", Blocks = [
            new WholeBlock
            {
                Type = "geo", Anim = "rotate",
                Objects = [new GeoObject { Id = "O", Type = "point", X = 50, Y = 55 }, new GeoObject { Id = "A", Type = "point", X = 86, Y = 55 }],
                Shapes = [new GeoShape { Type = "ray", Names = ["O", "A"], Step = 1 }],
            } ] },
    ] }],
};
var geoRotateIssues = DeckPlan.Check(geoRotateBad, trustPlan: true);
Check(geoRotateIssues.Any(x => x.Contains("几何动画参数不对")),
    "rotate 反例（缺起始射线 / 缺 sweep）被校验报出");
Check(geoAnimHtml.Contains("const far = rp.length >= 3 ? rp[2] : rp[rp.length - 1];"),
    "线动成面扫掠向量取矩形对边（rp[2]），不是恒为 0 的 rp[1]-lp[1]");
Check(geoAnimHtml.Contains("if (up === animStep && !played)") &&
      geoAnimHtml.Contains("if (up < animStep){\n        // 没到拍：清重播标记"),
    "drawGeo 接动画分支（只有动画那一拍播，回退才清重播标记）");
// 坏参数要报出来：plane 缺 preset / 缺半径
var geoAnimBadLsn = new WholeLesson
{
    Title = "坏动画",
    Cycles =
    [
        new WholeCycle
        {
            Label = "c",
            Slides =
            [
                new WholeSlide
                {
                    Title = "坏动画页", Type = "demo", Minutes = 5,
                    Blocks = [new WholeBlock { Type = "geo", Caption = "x", Anim = "plane", Preset = "rect-rotate-cylinder", R = 0, H = 0 }]
                }
            ]
        }
    ]
};
var geoAnimBadIssues = DeckPlan.Check(geoAnimBadLsn, trustPlan: true);
Check(geoAnimBadIssues.Any(x => x.Contains("几何动画参数不对")), "plane 缺 r / h 会被报出来");

// ── define 页的框题（boxCaption：引入 / 方法 / 情境 / 类比…）──
var boxCapYaml = """
meta: {title: 框题测试, minutes: 20}
slides:
  - title: 引入页
    type: define
    cycle: 探究新知
    stem: 不同于直线和射线，线段有长度，因而可以比较线段的长短。
    boxCaption: 引入
    minutes: 5
  - title: 定义页
    type: define
    cycle: 探究新知
    stem: 点 M 把线段 AB 分成相等的两条线段 AM 与 MB，点 M 叫作线段 AB 的中点。
    minutes: 5
  - title: 长框题
    type: define
    cycle: 探究新知
    stem: 这是一段足够长的说明文字，用来触发定义框的落位。
    boxCaption: 这是一个超过十二个字的框题
    minutes: 5
  - title: 普通页
    type: demo
    cycle: 探究新知
    stem: 普通页的说明文字足够长，不该被塞进定义框。
    boxCaption: 不该生效
    minutes: 5
""";
var boxCapLesson = DeckPlan.BuildLessonFromYaml(boxCapYaml, "框题测试");
Check(boxCapLesson is not null, "boxCaption yaml 能装配");
var boxCapSlides = boxCapLesson?.Cycles.SelectMany(c => c.Slides).ToList() ?? [];
var box1 = boxCapSlides.ElementAtOrDefault(0)?.Blocks.FirstOrDefault(b => b.Type == "box");
var box2 = boxCapSlides.ElementAtOrDefault(1)?.Blocks.FirstOrDefault(b => b.Type == "box");
var box3 = boxCapSlides.ElementAtOrDefault(2)?.Blocks.FirstOrDefault(b => b.Type == "box");
Check(box1 is not null && box1.Caption == "引入", $"define 页用 boxCaption（实际 {box1?.Caption}）");
Check(box2 is not null && box2.Caption == "定义", $"没写 boxCaption 仍是「定义」（实际 {box2?.Caption}）");
Check(box3 is not null && box3.Caption.Length == 12, $"boxCaption 超长截到 12 字（实际 {box3?.Caption}）");
Check(boxCapSlides.ElementAtOrDefault(3)?.Blocks.All(b => b.Caption != "不该生效") == true,
    "非 define 页不生成定义框");

// ── 对比卡对比度（灵犀验收：结论胶囊隐形、暗色绿卡发闷）──
Console.WriteLine("== 对比卡对比度 ==");
string ScopeCss(string css, string head)
{
    var at = css.IndexOf(head, StringComparison.Ordinal);
    if (at < 0) return "";
    var end = css.IndexOf('}', at);
    return end > at ? css[(at + head.Length)..end] : "";
}
string Var(string css, string name)
{
    var m = System.Text.RegularExpressions.Regex.Match(css, "--" + name + @":\s*#([0-9a-fA-F]{6}|[0-9a-fA-F]{3})\b");
    if (!m.Success) return "";
    var h = m.Groups[1].Value.ToLowerInvariant();
    return h.Length == 3 ? "#" + h[0] + h[0] + h[1] + h[1] + h[2] + h[2] : "#" + h;
}
double Lum(string hex)
{
    if (hex.Length != 7) return -1;
    double Ch(int i)
    {
        var v = Convert.ToInt32(hex.Substring(i, 2), 16) / 255.0;
        return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }
    return 0.2126 * Ch(1) + 0.7152 * Ch(3) + 0.0722 * Ch(5);
}
double Contrast(string fg, string bg)
{
    var a = Lum(fg);
    var b = Lum(bg);
    if (a < 0 || b < 0) return 0;
    return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
}
var lightCss = ScopeCss(cmpHtml, ":root{");
var darkCss = ScopeCss(cmpHtml, "body.theme-dark{");
Check(lightCss.Length > 0 && darkCss.Length > 0, "亮 / 暗两套色板都能取到");
double Ratio(string scope, string fg, string bg) => Contrast(Var(scope, fg), Var(scope, bg));
Check(Ratio(lightCss, "paper", "accent") >= 4.5, "亮色蓝卡结论（paper / accent）≥ 4.5");
Check(Ratio(lightCss, "paper", "box-ink") >= 4.5, "亮色黄卡结论（paper / box-ink）≥ 4.5");
Check(Ratio(darkCss, "paper", "accent") >= 4.5, "暗色蓝卡结论（paper / accent）≥ 4.5");
Check(Ratio(lightCss, "ok-ink", "ok-bg") >= 4.5, "亮色绿卡标题（ok-ink / ok-bg）≥ 4.5");
Check(Ratio(darkCss, "ok-ink", "ok-bg") >= 4.5, "暗色绿卡标题（ok-ink / ok-bg）≥ 4.5");
Check(Ratio(lightCss, "paper", "ok-ink") >= 4.5, "亮色绿卡标签 / 结论（paper / ok-ink）≥ 4.5");
Check(Ratio(darkCss, "paper", "ok-ink") >= 4.5, "暗色绿卡标签 / 结论（paper / ok-ink）≥ 4.5");
Check(Ratio(darkCss, "ok", "ok-bg") >= 3.0, "暗色绿卡边框（ok / ok-bg）≥ 3.0");
Check(Ratio(lightCss, "ink2", "card") >= 4.5, "亮色 VS 分隔符（ink2 / card）≥ 4.5");
Check(cmpHtml.Contains(".cmp-a .cmp-verdict{background:var(--accent)}"), "蓝卡结论胶囊有底色");
Check(cmpHtml.Contains(".cmp-warn .cmp-verdict{background:var(--box-ink)}"), "黄卡结论胶囊有底色");
Check(cmpHtml.Contains(".cmp-good .cmp-verdict{background:var(--ok-ink)}"), "绿卡结论胶囊用 ok-ink");
Check(cmpHtml.Contains(".cmp-good .cmp-h,#body .cmp-good .cmp-res{color:var(--ok-ink)}"), "绿卡标题用 ok-ink");

// ── 流程条（steps）：2–3 步横向卡片 / 4–8 步纵向四列行 ──
Console.WriteLine("== 流程条 steps ==");
var stpPath = Path.Combine(AppContext.BaseDirectory, "golden", "steps.yaml");
var stpLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(stpPath, Encoding.UTF8), "流程条测试");
Check(stpLesson is not null, "steps yaml 能装配");
var stpSlides = stpLesson!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(stpSlides.Count, 6, "steps yaml 共 6 页");
CheckEqual(stpSlides[0].Steps.Count, 2, "两步页的 steps 条数");
CheckEqual(stpSlides[0].Steps[0].Title, "合并同类项", "第一步动作名");
CheckEqual(stpSlides[0].Steps[0].Formula, "\\(x+2x+4x=140\\)", "第一步原式逐字保留");
CheckEqual(stpSlides[0].Steps[0].Result, "\\(7x=140\\)", "第一步结果");
CheckEqual(stpSlides[1].Steps.Count, 5, "五步流水线");
CheckEqual(stpSlides[2].Steps.Count, 1, "一步页仍解析（由校验报错）");
CheckEqual(stpSlides[3].StepsLayout, "horizontal", "显式横向布局保留");
CheckEqual(stpSlides[0].StepsLayout, "", "没写 steps_layout 时留空（v4 渲染成纵向流水线）");

var stpCheck = DeckPlan.BuildLessonFromYaml(File.ReadAllText(stpPath, Encoding.UTF8), "流程条测试");
var stpIssues = DeckPlan.Check(stpCheck!, trustPlan: true);
var stpChecked = stpCheck!.Cycles.SelectMany(c => c.Slides).ToList();
Check(stpChecked[0].StepsStep > 0, $"流程条编进步骤线（第 {stpChecked[0].StepsStep} 步）");
Check(stpChecked[0].ItemsStep == 0 && stpChecked[0].CompareStep == 0, "没有条目 / 对比卡的页不占步");
var f0 = stpChecked[0];
var rev0 = f0.Reveal.Count(x => !string.IsNullOrEmpty(x.Content));
CheckEqual(f0.StepCount - f0.StepsStep, 4 + rev0, "流程条按行占拍（2 步 = 5 拍，再加每个揭示 1 拍）");
Check(stpIssues.Any(x => x.Contains("流程条只有 1 步")), "1 步会被报出来（请用 define 页型）");
Check(stpIssues.Any(x => x.Contains("流程条超过 8 步")), "9 步会被报出来（必须拆页）");
Check(stpIssues.Any(x => x.Contains("横向布局最多 2 步")), "显式横向 4 步会被报出来（v3.1 上限 2 步）");
Check(stpIssues.Any(x => x.Contains("流程条说明过长")), "note 超 40 字会被报出来");
Check(!stpIssues.Any(x => x.Contains("流程条只有 1 步") && x.Contains("解方程的两步")), "两步页不误报 1 步");
Check(!stpIssues.Any(x => x.Contains("流程条超过 8 步") && x.Contains("去分母")), "五步页不误报超限");

var stpHtml = WholeLessonHtml.Build(stpLesson);
var stpHtmlText = System.Text.RegularExpressions.Regex.Replace(stpHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(stpHtmlText.Contains("\"steps\":[{\"label\":\"第一步\",\"title\":\"合并同类项\""), "HTML 数据里带 steps");
Check(stpHtmlText.Contains("\"stepsStep\":"), "HTML 数据里带 stepsStep（编辑器改步号用）");
Check(stpHtmlText.Contains("\"stepsScale\":"), "HTML 数据里带 stepsScale（编辑器改字号用）");
Check(stpHtml.Contains("grid-template-columns:1fr 76px 1fr"), "横向流程条用 1fr 76px 1fr（只在显式 horizontal 时）");
Check(stpHtml.Contains("#body .flw{--fs:34px"), "v4 纵向流水线用 --fs 变量控制字号");
Check(stpHtml.Contains("#body .flw-eq.final{"), "末式解完走 .flw-eq.final 绿色高亮");
Check(stpHtml.Contains("#body .flw-op.end .flw-act{color:var(--ok-ink)}"), "最后一个动作变绿");
Check(stpHtml.Contains("<div class=\"flw-eq' + lineCls(li)") && stpHtml.Contains("data-si="), "式子行带 data-si / 逐行步骤类（编辑器双击改字定位）");
Check(stpHtml.Contains("class=\"flw-act\" data-f=\"title\""), "动作名带 data-f=title");
Check(stpHtml.Contains("class=\"flw-note\" data-f=\"note\""), "说明带 data-f=note");
Check(stpHtml.Contains("const fs = [0, 0, 42, 37, 34, 31, 28]"), "字号按步数自适应（2 步 42 / 6 步 28）");
Check(stpHtml.Contains("(stepItems[k - 1].result || st.formula || \"\")"), "式子序列只用第 1 步 formula，之后用上一步 result");
Check(stpHtml.Contains("console.warn(\"[steps] 第"), "formula 与上一步 result 不一致时 console.warn");
Check(stpHtml.Contains("data-bstep=\"' + ((s.stepsStep | 0) + i) + '\""), "每一行式子 / 动作各带 data-bstep（逐行往下推）");
Check(stpHtml.Contains("#body .flw > .rv{visibility:hidden"), "未到步的行占位隐藏（visibility，不用 display:none）");
Check(stpHtml.Contains("#body .flw > .flw-op{display:flex}"), "动作行显式 display:flex（不能用 revert 退成 block）");
Check(stpHtml.Contains("el.classList.contains(\"flw\")") && stpHtml.Contains("units.push({ el: c })"),
    "walk 把 .flw 拆成逐行节拍（v2 页也一行行推）");
Check(stpHtml.Contains("const ex = s.extras || []") && stpHtml.Contains("n < st + bt"),
    "isStepEmpty 按注册表 extras 判每一步（含流水线逐拍）");
CheckEqual(f0.Reveal[0].Step, f0.StepsStep + 5, "揭示卡紧接流程之后（不落在流水线中间）");
DeckPlan.CompileSteps(stpCheck!);
var f0Again = stpCheck!.Cycles.SelectMany(c => c.Slides).First();
CheckEqual(f0Again.Reveal[0].Step, f0Again.StepsStep + 5, "重复编译揭示步号不漂移");
Check(!stpHtml.Contains("stl-row"), "v3.1 的四列行已移除");
// 版式（灵犀《版式与视觉规范》§3.1 / §6）：撑满 + 按「终态高度」光学居中，逐条登场不跳
Check(stpHtml.Contains("#body{--content-pad:16px;--t2:36px;--t3:34px;--t4:38px;--t5:24px;--t6:22px;"),
    "#body 撑满标题下的剩余空间并带字号阶梯（T2 36 / T3 34 / T5 24 / T6 22）");
Check(stpHtml.Contains("flex:1 1 auto;min-height:0;line-break:strict}"), "#body 撑满剩余空间 + 中文避头尾 line-break:strict");
// P2 字号阶梯（灵犀 §4.1）：题干 / 揭示 / items / 说明 / 标签都走变量，改一档只改 #body
Check(stpHtml.Contains(".problem .q{font-size:calc(var(--t2) * var(--scale))"), "题干走 T2（36px）");
Check(stpHtml.Contains(".revbox.sol .rev-body{color:var(--ok-ink);font-weight:600;line-height:1.35;"), "揭示走 T3（34px）");
Check(stpHtml.Contains("#body .li-badge{justify-self:start;font-weight:800;line-height:1.9;padding:0 .5em;border-radius:8px;"), "items 徽章走 T6（22px）");
Check(stpHtml.Contains("#body .flw-note{color:var(--muted);font-size:calc(var(--t5) * var(--scale))"), "流程条说明走 T5（24px，依据类不低于 24）");
// 间距 4 级标尺 + 认知提示（组件 ≤4 / 强调 ≤2 / 整句讲解）
Check(stpHtml.Contains("--sp-1:8px;--sp-2:16px;--sp-3:24px;--sp-4:40px"), "间距收敛到 4 级标尺（8/16/24/40）");
Check(stpHtml.Contains(".revbox{margin:14px 0 6px;display:flex;flex-direction:column;gap:var(--sp-1)}"), "揭示条目之间走 --sp-1");
Check(DeckPlan.CognitiveWarnings(lesson) is not null, "认知提示能算（组件≤4 / 强调≤2 / 整句讲解）");
Check(stpHtml.Contains("#body > .para,#body > .lead,#body > .hint2{padding-left:var(--content-pad)}"), "段落走同一条左基线（--content-pad）");
Check(stpHtml.Contains("#body .ilist{margin:6px 0 14px;padding:0 0 0 var(--content-pad)"), "并列条目的徽章列在同一条左基线上");
Check(stpHtml.Contains("padding-left:var(--content-pad);letter-spacing:.005em"), "流程条式子也站在同一条左基线上");
Check(stpHtml.Contains("padding:0 0 0 calc(var(--content-pad) + 28px)"), "动作行箭头相对式子缩进 28px");
// 数学专业排版（灵犀 §10.2 / §10.3）：纯文字算式也进 TeX、句中的单个字母斜体
Check(stpHtml.Contains("!/[=+×÷−]/.test(core)"), "纯文字算式（3-4=-1）也走 TeX，减号两侧有间距");
Check(stpHtml.Contains("const lone = new RegExp"), "中文句子里的单个字母（x）也送进公式，变量统一斜体");
Check(stpHtml.Contains("white-space:nowrap;overflow:hidden;text-overflow:ellipsis}"), "播放时页标题只占一行（超长省略，页头高度不随标题变动）");
Check(stpHtml.Contains("display:flex;flex-direction:column}"), "#pagewrap 变成纵向 flex 容器（#body 才能撑满）");
Check(stpHtml.Contains("function vCenter()"), "有 vCenter（按终态高度定内容顶边）");
Check(stpHtml.Contains("Math.round((avail - hTerm) * 0.44)"), "光学居中：内容中心落在剩余高度的 44%（上:下 ≈ 1:1.3）");
Check(!stpHtml.Contains("hTerm > avail * 0.85"), "不设 85% 硬阈值（跨阈值会跳 30 多 px，改由公式自然收敛到贴顶）");
Check(stpHtml.Contains(".pagewrap.measure-all .revbox{display:flex !important}"), "量终态高度时揭示框也参与排版");
Check(stpHtml.Contains("'<div class=\"rev-item' + (rs > 0 ? \" rv\" : \"\")"), "揭示卡一次全进 DOM，未到步用 .rv 收起（终态高度量得到）");
Check(!stpHtml.Contains("if (rs > 0 && tlCur < rs) continue;"), "不再按当前步裁剪揭示卡");
// 等号竖直对齐（灵犀《版式与视觉规范》§10.1）
Check(stpHtml.Contains("grid-template-columns:var(--flw-lw) max-content max-content"), "式子行是「左项 / = / 右项」三格栅格");
Check(stpHtml.Contains("class=\"flw-l\"") && stpHtml.Contains("class=\"flw-eqs\""), "式子按顶层等号切成三格（左项 / 等号 / 右项）");
Check(stpHtml.Contains("function flowEqAlign()"), "有 flowEqAlign：第一列钉成同宽，所有等号落在一条竖线上");
Check(stpHtml.Contains("#body .flw-eq.final .flw-pill{background:var(--ok-bg)"), "收尾式的高亮画在文字上（等号仍与上面一列对齐）");
// 编辑器：揭示卡换序（↑/↓）；有流程条时提示用换序而不是改步号
var stpEditorHtml = DeckEditorHtml.Build(stpHtml);
Check(stpEditorHtml.Contains("showBarBtns([\"edSelUp\",\"edSelDown\",\"edSelEdit\""), "揭示卡工具条带 ↑/↓ 换序");
Check(stpEditorHtml.Contains("function moveReveal(ridx, dir)"), "编辑器有 moveReveal（换序实现）");
Check(stpEditorHtml.Contains("调整顺序请用工具条"), "有流程条时提示用 ↑/↓ 而不是改步号");
Check(!stpEditorHtml.Contains("Math.Max("), "编辑器 JS 没有 C# 写法 Math.Max（只认 Math.max）");
// 没有 .json sidecar 的课件（复制 / 另存 / 测试副本）：编辑器按 HTML 内嵌数据打开
var stpEmbedded = WholeLessonHtml.LessonFromEmbeddedHtml(stpHtml);
Check(stpEmbedded is not null && stpEmbedded.Cycles.Sum(c => c.Slides.Count) == 6,
    "没有 sidecar 时也能从 HTML 内嵌数据还原课件（编辑器可打开）");
Check(stpEmbedded!.Cycles.SelectMany(c => c.Slides).First().Steps.Count == 2, "还原后流程条完整");

// ── 分配律展开（distribute）与封面（cover）：灵犀《施工单 v2》P0 ──
Console.WriteLine("== 分配律展开与封面 ==");
var dstPath = Path.Combine(AppContext.BaseDirectory, "golden", "distribute.yaml");
var dstLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(dstPath, Encoding.UTF8), "分配律测试");
Check(dstLesson is not null, "distribute yaml 能装配");
var dstSlides = dstLesson!.Cycles.SelectMany(c => c.Slides).ToList();
CheckEqual(dstSlides.Count, 3, "distribute yaml 共 3 页");
CheckEqual(dstLesson.LessonName, "去括号", "封面课题读自 meta.lesson_name");
CheckEqual(dstLesson.Period, "总第 05 课时", "封面课时读自 meta.period");
CheckEqual(dstLesson.CoverWatermark, "6(x − 2000) = 6x − 12000", "封面水印逐字保留");
var dst1 = dstSlides[1].Distribute;
Check(dst1 is not null, "distribute 字段解析出来");
CheckEqual(dst1!.Animate, "B", "animate: B 保留");
CheckEqual(dst1.Factor, "\\(6\\)", "因数逐字保留");
CheckEqual(dst1.Terms.Count, 2, "两项");
CheckEqual(dst1.Terms[1].Before, "\\(-2000\\)", "括号内原项逐字保留");
CheckEqual(dst1.Terms[1].After, "\\(-12000\\)", "乘开结果逐字保留");
Check(dstSlides[2].Distribute!.Terms.All(t => t.Changed), "changed: true 保留（负号全变）");

var dstChecked = DeckPlan.BuildLessonFromYaml(File.ReadAllText(dstPath, Encoding.UTF8), "分配律测试")!;
var dstIssues = DeckPlan.Check(dstChecked, trustPlan: true);
Check(dstIssues.Count == 0, "distribute / 封面金标准零 issue（实际：" +
    (dstIssues.Count == 0 ? "无" : string.Join("；", dstIssues)) + "）");
var dstCheckedSlides = dstChecked.Cycles.SelectMany(c => c.Slides).ToList();
Check(dstCheckedSlides[1].DistributeStep > 0, "分配律展开编进步骤线");
CheckEqual(dstCheckedSlides[1].DistributeStep, 2, "题干第 1 步、分配律第 2 步");

var dstHtml = WholeLessonHtml.Build(dstLesson);
var dstHtmlText = System.Text.RegularExpressions.Regex.Replace(dstHtml,
    @"\\u([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
Check(dstHtmlText.Contains("\"lessonName\":\"去括号\""), "HTML 数据里带封面课题");
Check(dstHtmlText.Contains("\"period\":\"总第 05 课时\""), "HTML 数据里带封面课时");
Check(dstHtmlText.Contains("\"distribute\":{\"animate\":\"B\""), "HTML 数据里带 distribute");
Check(dstHtmlText.Contains("\"distributeStep\":"), "HTML 数据里带 distributeStep（编辑器改步号用）");
Check(dstHtmlText.Contains("\"distributeScale\":"), "HTML 数据里带 distributeScale（编辑器改字号用）");
Check(dstHtml.Contains(".dst-anim{row-gap:30px"), "动画版 .dst-anim 样式");
Check(dstHtml.Contains("data-edx=\"distribute\""), "分配律展开带 data-edx（编辑器可选中）");
Check(dstHtml.Contains("class=\"dst-replay\""), "有重播按钮");
Check(dstHtml.Contains("data-cover=\"1\""), "封面根节点带 data-cover（编辑器识别封面页）");
Check(dstHtml.Contains("data-cf=\"lesson\""), "封面各行带 data-cf（双击就地改字）");
var dstEditorHtml = DeckEditorHtml.Build(dstHtml);
Check(dstEditorHtml.Contains("id=\"edCvApply\""), "编辑器右栏有「封面信息」表单");
Check(dstEditorHtml.Contains("function startCoverField"), "封面行可双击改字");
Check(dstHtml.Contains("\"grid-template-columns:auto repeat(\" + n + \",auto) auto\""),
    "三行共用一个 grid（列宽 auto）");
Check(dstHtml.Contains("(k === 0 ? \"center\" : \"start\")"),
    "首项居中 / 其余项左对齐（负号齐平）");
Check(dstHtml.Contains(".dst-anim .dst-res{opacity:0"), "结果初始隐藏，等落位动画");
Check(dstHtml.Contains("@keyframes dstpulse"), "脉冲 keyframes（scale 1 → 1.34 → .94）");
Check(dstHtml.Contains("prefers-reduced-motion"), "减少动效时直接显示终态");
Check(dstHtml.Contains("#stage .cover-a"), "封面 A 版 CSS");
Check(dstHtml.Contains("cover-period"), "课时是胶囊");
Check(dstHtml.Contains("body.cover-on #kick"), "封面隐藏「学生做」/ 题目标题骨架");
Check(dstHtml.Contains("body.theme-dark #stage .cover-a .cover-period{color:#1a1113}"),
    "暗色胶囊换深字（只限 A 版式：B 版式是深底 + accent 描边，不能压深红字）");
Check(dstHtml.Contains("#stage .cover-b .cover-period{align-self:center}"), "B 版式课时胶囊居中");
Check(stpLesson.LessonName == "" && stpLesson.Period == "", "老课件没有封面字段（继续走旧封面）");

// 边界：少于 2 项 / 乘开前后相同 / 新式封面缺 period
var badDstYaml = """
meta: {title: 分配律错误测试, minutes: 10, lesson_no: "9.1", lesson_name: 测试, brand: Nova 课件}
slides:
- {title: 封面, type: cover, cycle: 导入, minutes: 1, stem: 封面}
- title: 只有一项
  type: demo
  cycle: 探究
  minutes: 5
  stem: 单项不需要分配律
  distribute:
    factor: \(6\)
    terms:
    - before: \(x\)
      after: \(6x\)
- title: 前后一样
  type: demo
  cycle: 探究
  minutes: 4
  stem: 写反了
  distribute:
    animate: B
    factor: \(2\)
    terms:
    - before: \(x\)
      after: \(x\)
    - before: \(3\)
      after: \(6\)
""";
var badDst = DeckPlan.BuildLessonFromYaml(badDstYaml)!;
var badDstIssues = DeckPlan.Check(badDst, trustPlan: true);
Check(badDstIssues.Any(x => x.Contains("分配律展开不合法")), "少于 2 项 / 缺因数会被报出来");
Check(badDstIssues.Any(x => x.Contains("分配律展开前后相同")), "乘开前后一样会被报出来");
Check(badDstIssues.Any(x => x.Contains("封面缺少课时")), "新式封面缺 period 会被报出来");

// ── 灵犀 lesson.yaml 的真实写法：列表项与父键齐平、题干写成多行单引号 ──
Console.WriteLine("== 同缩进列表与多行引号 ==");
var lxYaml = """
meta:
  title: 同缩进测试
  minutes: 20
slides:
- title: 第一页
  type: practice
  cycle: 导入
  minutes: 10
  stem: '（1）\(3x+2x=?\)；

    （2）\(5x-2x=?\)。'
  reveals:
  - （1）\(5x\)
  - （2）\(3x\)
- title: 第二页
  type: summary
  cycle: 导入
  minutes: 10
  stem: 说说今天学了什么。
  items:
  - 合并同类项
  - 系数化为 1
""";
var lx = DeckPlan.BuildLessonFromYaml(lxYaml);
Check(lx is not null, "列表项与父键齐平（slides / reveals / items）也能装配");
CheckEqual(lx!.Cycles.Count, 1, "同缩进测试：1 个环节");
CheckEqual(lx.Cycles[0].Slides.Count, 2, "同缩进测试：2 页");
CheckEqual(lx.Cycles[0].Slides[0].Reveal.Count, 2, "同缩进 reveals 全部保留");
var lxProblem = lx.Cycles[0].Slides[0].Blocks.FirstOrDefault(b => b.Type == "problem");
Check(lxProblem is not null && lxProblem.Text.Contains("（2）"), "多行单引号题干并回同一段（第二问没丢）");
CheckEqual(lx.Cycles[0].Slides[1].Items.Count, 2, "同缩进 items 全部保留");

Console.WriteLine("== YAML 解析不丢内容 ==");
// 块标量 `- |`：正文在更深缩进，消费不掉会让这一页之后的所有页一起消失
var bsYaml = """
meta: {title: 块标量测试, minutes: 10}
slides:
  - title: 第一页
    type: practice
    cycle: 练习
    stem: 解方程 3x+7=32-2x
    minutes: 4
    reveals:
      - |
        解：移项，得 3x+2x=32-7
        合并同类项，得 5x=25
        系数化为 1，得 x=5
  - title: 第二页
    type: practice
    cycle: 练习
    stem: 解方程 2x-7=9
    minutes: 3
    reveals:
      - "解：x=8"
  - title: 小结
    type: summary
    cycle: 小结
    stem: 移项要变号
    minutes: 2
""";
var bs = DeckPlan.BuildLessonFromYaml(bsYaml);
Check(bs is not null, "块标量揭示能装配");
CheckEqual(bs!.Cycles.Sum(c => c.Slides.Count), 3, "块标量之后的页没有丢（3 页）");
CheckEqual(bs.Cycles[0].Slides[0].Reveal.Count, 3, "块标量按行拆成 3 条揭示");
Check(bs.Cycles[0].Slides[0].Reveal[0].Content.Contains("移项"), "块标量首行内容正确");

// 半角冒号：`- 解: 移项…` 被拆成映射后按原文还原，不整条丢掉；单标量 reveals 也算一条
var cnYaml = """
meta: {title: 冒号测试, minutes: 10}
slides:
  - title: 第一页
    type: practice
    cycle: 练习
    stem: 解方程 3x+7=32-2x
    minutes: 4
    reveals:
      - 解: 移项，得 3x+2x=32-7
      - 合并: 5x=25
      - "系数化为 1，得 x=5"
  - title: 第二页
    type: practice
    cycle: 练习
    stem: 解方程 2x-7=9
    minutes: 3
    reveals: 解：x=8
""";
var cn = DeckPlan.BuildLessonFromYaml(cnYaml);
Check(cn is not null, "半角冒号揭示能装配");
CheckEqual(cn!.Cycles[0].Slides[0].Reveal.Count, 3, "半角冒号的揭示 3 条都在");
Check(cn.Cycles[0].Slides[0].Reveal[0].Content.Contains("解: 移项"), "半角冒号揭示按原文还原");
CheckEqual(cn.Cycles[0].Slides[1].Reveal.Count, 1, "单标量 reveals（不写 -）也算一条");

// 揭示不静默截断（原来 Take(12) + Normalize Take(20)）
var manyRev = "meta: {title: 多揭示, minutes: 20}\nslides:\n  - title: 作业\n    type: homework\n    cycle: 作业\n    stem: 完成下面各题\n    minutes: 10\n    reveals:\n";
for (var ri = 1; ri <= 14; ri++) manyRev += $"      - \"第{ri}题：x={ri}\"\n";
var mr = DeckPlan.BuildLessonFromYaml(manyRev);
CheckEqual(mr!.Cycles[0].Slides[0].Reveal.Count, 14, "14 条揭示不被截断");
WholeLessonHtml.Build(mr);
CheckEqual(mr.Cycles[0].Slides[0].Reveal.Count, 14, "Normalize 之后仍是 14 条");

// 分组式规格 cycles: [{name, pages}] 也要能装配（否则退回模型重写）
var cyYaml = """
meta: {title: 分组式规格, minutes: 10}
cycles:
  - name: 练习
    pages:
      - title: 第一页
        type: practice
        stem: 解方程 3x+7=32-2x
        minutes: 4
        reveals:
          - "解：x=5"
      - title: 第二页
        type: practice
        stem: 解方程 2x-7=9
        minutes: 3
  - name: 小结
    pages:
      - title: 小结
        type: summary
        stem: 移项要变号
        minutes: 2
""";
var cy = DeckPlan.BuildLessonFromYaml(cyYaml);
Check(cy is not null, "cycles 分组式规格能装配（不退回模型）");
CheckEqual(cy!.Cycles.Count, 2, "cycles 规格：2 个环节");
CheckEqual(cy.Cycles.Sum(c => c.Slides.Count), 3, "cycles 规格：3 页");
CheckEqual(cy.Cycles[0].Label, "练习", "cycles 规格环节名正确");

// 只写 items（没有 title/type/stem）的页也是合法页
var ioYaml = """
meta: {title: 只有题组的页, minutes: 8}
slides:
  - title: 封面
    type: cover
    cycle: 导入
    stem: 只有题组的页
    minutes: 1
  - cycle: 练习
    minutes: 3
    items:
      - "B1｜解方程 \(3x+5=20\)"
      - "B2｜解方程 \(2x-7=9\)"
    reveals:
      - "B1 \(x=5\)；B2 \(x=8\)"
  - title: 小结
    type: summary
    cycle: 小结
    stem: 移项要变号
    minutes: 2
""";
var io = DeckPlan.BuildLessonFromYaml(ioYaml);
CheckEqual(io!.Cycles.Sum(c => c.Slides.Count), 3, "只有 items 的页不被丢弃（3 页）");
var ioPage = io.Cycles.SelectMany(c => c.Slides).First(s => s.Items.Count > 0);
CheckEqual(ioPage.Items.Count, 2, "只有 items 的页：2 条并列条目落地");

// 揭示绑定 on 要能穿过 Normalize + Build（原来重建 WholeReveal 时丢掉）
var onYaml = """
meta: {title: 揭示绑定, minutes: 6}
slides:
  - title: 判断
    type: practice
    cycle: 练习
    stem: 判断下列式子哪些是方程
    minutes: 4
    reveals:
      - {on: "3x+5", text: "不是方程，没有等号"}
""";
var on = DeckPlan.BuildLessonFromYaml(onYaml);
CheckEqual(on!.Cycles[0].Slides[0].Reveal[0].On, "3x+5", "YAML 的 reveals.on 解析保留");
var onHtml = WholeLessonHtml.Build(on);
CheckEqual(on.Cycles[0].Slides[0].Reveal[0].On, "3x+5", "Normalize 之后 on 仍在");
Check(onHtml.Contains("\"on\":\"3x"), "投影到 HTML 的 reveal 带 on");

Console.WriteLine("== 自动修复不改错内容 ==");
// \frac 的字母不能被当成未知数：\frac{x}{2}=3 是一元一次方程，筐位不许被「纠正」
var frYaml = """
meta: {title: 分式卡片, minutes: 10}
slides:
  - title: 判断是不是一元一次方程
    type: drag-sort
    cycle: 探究
    do: 判断并拖到对应的筐
    minutes: 5
    stem: 把下面的方程拖到对应的筐里
    items:
      - "\(\frac{x}{2}=3\) → 一元一次方程"
      - "\(3x+5=20\) → 一元一次方程"
      - "\(x^{2}=9\) → 不是一元一次方程"
      - "\(\frac{2}{x}=3\) → 不是一元一次方程"
""";
var fr = DeckPlan.BuildLessonFromYaml(frYaml)!;
DeckPlan.Check(fr, trustPlan: true);
var frw = fr.Cycles[0].Slides[0].Widget!;
CheckEqual(string.Join(",", frw.Items.Select(x => x.Bin)), "0,0,1,1", "分式卡片筐位不被改错（x/2 是一元一次，2/x 不是）");

// 辨析页的反例对象（3x+5、a+b 没有等号）不能当残片删掉
var obYaml = """
meta: {title: 辨析反例, minutes: 10}
slides:
  - title: 判断下列式子哪些是方程
    type: compare
    cycle: 探究
    do: 判断哪些是方程
    minutes: 5
    reveals:
      - "方程：\(2x+1=5\)、\(x=0\)"
      - "不是方程：\(3x+5\)、\(a+b\)"
""";
var ob = DeckPlan.BuildLessonFromYaml(obYaml)!;
DeckPlan.Check(ob, trustPlan: true);
var obBox = ob.Cycles[0].Slides[0].Blocks.FirstOrDefault(b => b.Caption.Contains("判断下列"));
Check(obBox is not null, "辨析页补出对象清单");
Check(obBox!.Items.Any(x => x.Contains("3x+5")), "无等号的反例 3x+5 留在清单里");
Check(obBox.Items.Any(x => x.Contains("a+b")), "无数字的反例 a+b 留在清单里");
var obBoxes1 = ob.Cycles[0].Slides[0].Blocks.Count(b => b.Caption.Contains("判断下列"));
DeckPlan.Check(ob, trustPlan: true);
var obBoxes2 = ob.Cycles[0].Slides[0].Blocks.Count(b => b.Caption.Contains("判断下列"));
CheckEqual(obBoxes2, obBoxes1, "对象清单幂等：跑两遍 Check 不重复插框");

// 定义页只搬「真的是定义」的那条，不能拿例题答案当定义提前显示
var dfYaml = """
meta: {title: 定义页, minutes: 8}
slides:
  - title: 什么是方程
    type: define
    cycle: 探究
    do: 归纳定义
    minutes: 5
    stem: 什么是方程
    reveals:
      - "例：\(x=3\) 是 \(2x=6\) 的解"
      - "含有未知数的等式叫做方程"
""";
var df = DeckPlan.BuildLessonFromYaml(dfYaml)!;
DeckPlan.Check(df, trustPlan: true);
var dfBox = df.Cycles[0].Slides[0].Blocks.FirstOrDefault(b => b.Type == "box" && b.Items.Count > 0);
Check(dfBox is not null && dfBox.Items[0].Contains("叫做"), "定义页搬进主区的是定义，不是例题");
Check(df.Cycles[0].Slides[0].Reveal.Any(r => r.Content.Contains("例：")), "例题答案仍留在揭示里（不提前泄露）");

// trustPlan 下规格分钟原样保留（原来夹到 40）
var mnYaml = """
meta: {title: 长页, minutes: 50}
slides:
  - title: 试卷讲评
    type: practice
    cycle: 讲评
    stem: 讲评本次测验
    minutes: 45
""";
var mn = DeckPlan.BuildLessonFromYaml(mnYaml)!;
CheckEqual(mn.Cycles[0].Slides[0].Minutes, 45, "规格写 45 分钟不被夹成 40");
WholeLessonHtml.Build(mn);
CheckEqual(mn.Cycles[0].Slides[0].Minutes, 45, "Normalize 之后仍是 45 分钟");

Console.WriteLine("== 编辑器保存不丢数据 ==");
// 「转换」会把 compare / cardGrid / footer 置 null：编步号不能空引用（原来整次保存失败）
var nullLesson = new WholeLesson
{
    Title = "转换后",
    Cycles = [new WholeCycle { Label = "环节", Slides = [new WholeSlide
    {
        Title = "页", Type = "practice",
        Blocks = null!, Reveal = null!, Items = null!,
        Compare = null!, CardGrid = null!, Footer = null!, Steps = null!,
    }] }],
};
var nullOk = true;
try { DeckPlan.CompileSteps(nullLesson); } catch { nullOk = false; }
Check(nullOk, "元素字段为 null 时编步号不崩（转换后仍能保存）");

// 几何弧：投影 / 编辑器写 from/to，模型是 FromDeg/ToDeg，两个键都要读得回
var arcOpts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
var arc = System.Text.Json.JsonSerializer.Deserialize<GeoShape>("""{"type":"arc","center":"O","r":30,"from":10,"to":80}""", arcOpts)!;
CheckEqual(arc.FromDeg, 10, "arc 的 from 读回 FromDeg");
CheckEqual(arc.ToDeg, 80, "arc 的 to 读回 ToDeg");
var arcOld = System.Text.Json.JsonSerializer.Deserialize<GeoShape>("""{"type":"arc","fromDeg":15,"toDeg":95}""", arcOpts)!;
CheckEqual(arcOld.FromDeg, 15, "老 sidecar 的 fromDeg 仍读得回");
Check(System.Text.Json.JsonSerializer.Serialize(arc, arcOpts).Contains("\"from\""), "序列化写出 from（与投影一致）");

// 编辑器 JS：列分隔不再切绝对值、csv 留空保位、表单按行合并、保存要等宿主回执
Check(!matrixEd.Contains("split(/[｜|]/)"), "编辑器不再按半角竖线拆列（|x|=3 不被切碎）");
Check(matrixEd.Contains("function exSplitCols"), "编辑器有统一的列分隔函数");
Check(matrixEd.Contains("rawCsv"), "csv 留空保位（journey 的 times 不与点数错位）");
Check(matrixEd.Contains("Object.assign({}, base, r)"), "整件表单按行合并，不抹掉徽章 / 配色 / 判定");
Check(matrixEd.Contains("window.__novaEdSaved"), "保存成功由宿主回执，失败时脏标记留着");
Check(matrixEd.Contains("b.items = String(b.text).split"), "段落转重点框时正文搬进 items（重开不空）");

Console.WriteLine("== 渲染与步进一致 ==");
// 结论条是独立元素：没有对比卡的页也要画出来（原来嵌在 compare 分支里，整块不渲染却照样占一拍）
var ftYaml = """
meta: {title: 结论条独立, minutes: 6}
slides:
  - title: 练习
    type: practice
    cycle: 练习
    stem: 解方程 3x+5=20
    minutes: 4
    footer: 移项要变号
""";
var ft = DeckPlan.BuildLessonFromYaml(ftYaml)!;
var ftHtml = WholeLessonHtml.Build(ft);
Check(ftHtml.Contains("data-edx=\"footer\""), "practice 页的结论条也渲染");
Check(ft.Cycles[0].Slides[0].StepCount >= 2, "结论条占的那一拍在 StepCount 里");

// para 带 items：播放器按列表每条一拍，C# 不能算 1 拍（否则后几条步号超出 StepCount，永远不出现）
var paraLesson = new WholeLesson
{
    Title = "para",
    Cycles = [new WholeCycle { Label = "c", Slides = [new WholeSlide
    {
        Title = "p", Type = "practice",
        Blocks = [new WholeBlock { Type = "text", Style = "para", Items = ["一", "二", "三"] }],
    }] }],
};
DeckPlan.CompileSteps(paraLesson);
CheckEqual(paraLesson.Cycles[0].Slides[0].StepCount, 3, "para 带 items 按每条一拍（与播放器 / 编辑器一致）");

// 插件拍数：C# 静态数拍与插件 normalize 后可能不一致，判空要以实际渲染的 data-pbeat 为准
Check(ftHtml.Contains("data-pbeat=\"' + local"), "插件空拍按实际渲染的 data-pbeat 判（不空点）");
var beat13 = System.Text.Json.JsonDocument.Parse("""{"spans":[{"beat":13}]}""").RootElement;
CheckEqual(RendererPlugins.Beats(beat13), 13, "插件 beat 13 不被夹到 12（否则该元素永远不显示）");
Check(matrixEd.Contains("renumberSlide(s);   // 横向整块 1 拍"), "切流程条横纵后重编步号");
// 缩放定稿后要再核一次溢出：measure-all 摘掉后布局会变，少了这一步编辑器会误报「超出 5px」
CheckEqual(System.Text.RegularExpressions.Regex.Matches(ftHtml, @"while \(over\(\) && z > 0\.76\)").Count, 2, "fitStage 摘掉 measure-all 后再核一次溢出");
Check(!ftHtml.Contains("默认整页一次显示"), "「逐条」按钮文案与实际默认（steps:true）一致");

// 表格字符串行：绝对值 |m|−2=1 不能被半角竖线切碎
var avYaml = """
meta: {title: 绝对值表格, minutes: 6}
slides:
  - title: 表格
    type: practice
    cycle: 练习
    stem: 填表
    minutes: 4
    table:
      head: ["条件", "结论"]
      rows:
        - "|m|−2=1｜m=±3"
""";
var av = DeckPlan.BuildLessonFromYaml(avYaml)!;
var avRow = av.Cycles[0].Slides[0].Table!.Rows[0];
CheckEqual(avRow.Count, 2, "绝对值表格行只分成 2 格");
CheckEqual(avRow[0].T, "|m|−2=1", "绝对值原样留在第一格");

// 省略 head 的表格：首行提升为表头必须发生在「校验之前」，否则首行跨列被误报成数据行跨列
var thYaml = """
meta: {title: 省略表头, minutes: 6}
slides:
  - title: 表格
    type: practice
    cycle: 练习
    stem: 填表
    minutes: 4
    table:
      rows:
        - [{t: "年级", span: 2}, "课外小组"]
        - ["七年级", "八年级", "合唱"]
      highlight: {rows: [1]}
""".Replace("\r\n", "\n");
var th = DeckPlan.BuildLessonFromYaml(thYaml)!;
var thIssues = DeckPlan.Check(th, trustPlan: true);
Check(!thIssues.Any(x => x.Contains("表格数据行跨列")), "省略 head 时首行跨列不误报为数据行跨列");
CheckEqual(th.Cycles[0].Slides[0].Table!.Head.Count, 1, "校验前首行已提升为表头");
Check(!thIssues.Any(x => x.Contains("高亮")), "高亮行按提升后的数据行数校验（不误报）");
// 表头超过 2 行仍要报（整理会夹到 2 行，证据不能跟着被夹掉）
var th3 = DeckPlan.BuildLessonFromYaml(thYaml.Replace("      rows:\n", "      head: [[\"a\"],[\"b\"],[\"c\"]]\n      rows:\n"))!;
Check(DeckPlan.Check(th3, trustPlan: true).Any(x => x.Contains("表头")), "表头 3 行仍被报出来");

// 空卡不占拍：播放器过滤掉空卡后整块不画，占拍必须用同一套判据
var ecLesson = new WholeLesson
{
    Title = "空卡",
    Cycles = [new WholeCycle { Label = "c", Slides = [new WholeSlide
    {
        Title = "p", Type = "compare",
        Compare = [new WholeCompareCard { Head = "甲", Body = "有内容" }, new WholeCompareCard()],
    }] }],
};
DeckPlan.CompileSteps(ecLesson);
CheckEqual(ecLesson.Cycles[0].Slides[0].StepCount, 0, "对比卡只有一张有内容时不占拍（播放器也不画）");
var cgEmptyLesson = new WholeLesson
{
    Title = "空卡网格",
    Cycles = [new WholeCycle { Label = "c", Slides = [new WholeSlide
    {
        Title = "p", Type = "practice", CardGridEach = true,
        CardGrid = [new WholeCompareCard { Head = "甲" }, new WholeCompareCard { Head = "乙" }, new WholeCompareCard()],
    }] }],
};
DeckPlan.CompileSteps(cgEmptyLesson);
CheckEqual(cgEmptyLesson.Cycles[0].Slides[0].StepCount, 2, "卡片网格逐卡揭示只数有内容的卡（末尾不空点）");

// ── 教案 ↔ lesson.yaml 自动配对：同一课时存成「…教案.md」与「…lesson.yaml」两份 ──
Console.WriteLine("== 教案与规格自动配对 ==");
var pairDir = Path.Combine(Path.GetTempPath(), "nova-deckpair-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(pairDir);
try
{
    var pairYaml = """
meta: {title: 5.2 解一元一次方程（第1课时）测试, minutes: 10}
slides:
- {title: 一, type: practice, minutes: 10, do: 做, stem: 求 \(x+1=2\) 的解。}
""";
    var doc1 = Path.Combine(pairDir, "5.2 解一元一次方程（第1课时）教案.md");
    File.WriteAllText(doc1, "# 教案");
    File.WriteAllText(Path.Combine(pairDir, "5.2 解一元一次方程（第1课时）lesson.yaml"), pairYaml);
    File.WriteAllText(Path.Combine(pairDir, "5.2 解一元一次方程（第2课时）lesson.yaml"),
        pairYaml.Replace("第1课时", "第2课时"));
    CheckEqual(Path.GetFileName(DeckPair.FindPlanForDoc(doc1)), "5.2 解一元一次方程（第1课时）lesson.yaml",
        "导入第 1 课时教案，自动找到第 1 课时规格（不会配到第 2 课时）");
    CheckEqual(Path.GetFileName(DeckPair.FindDocForPlan(
            Path.Combine(pairDir, "5.2 解一元一次方程（第1课时）lesson.yaml"))),
        "5.2 解一元一次方程（第1课时）教案.md", "导入规格，自动找到同课时的教案");
    File.Delete(doc1);
    CheckEqual(DeckPair.FindPlanForDoc(Path.Combine(pairDir, "5.2 解一元一次方程（第3课时）教案.md")),
        "", "没有同课时的规格时返回空（不瞎配别的课时）");
    CheckEqual(DeckPair.FindDocForPlan(Path.Combine(pairDir, "5.2 解一元一次方程（第3课时）lesson.yaml")),
        "", "没有同课时教案时返回空");
    // 通用文件名（教案.md + lesson.yaml，像早期的 5.1.1）：按正文标题配对
    var gdir = Path.Combine(pairDir, "generic");
    Directory.CreateDirectory(gdir);
    File.WriteAllText(Path.Combine(gdir, "教案.md"), "# 5.2 解一元一次方程（第1课时）测试\n\n教案正文");
    File.WriteAllText(Path.Combine(gdir, "lesson.yaml"), pairYaml);
    CheckEqual(Path.GetFileName(DeckPair.FindPlanForDoc(Path.Combine(gdir, "教案.md"))), "lesson.yaml",
        "「教案.md」这种通用名也能按正文标题找到同名规格");
    CheckEqual(Path.GetFileName(DeckPair.FindDocForPlan(Path.Combine(gdir, "lesson.yaml"))), "教案.md",
        "「lesson.yaml」这种通用名也能配到同课时教案");
}
finally
{
    try { Directory.Delete(pairDir, true); } catch { /* 临时目录，删不掉也不影响结论 */ }
}

// ── 模型输出宽容读取：items / reveal / 拖拽卡写成别的形状时，不能整页作废 ──
Console.WriteLine("== 模型输出宽容读取 ==");
var slideJson = """
{"title":"宽容","blocks":[{"type":"text","items":["甲",{"text":"乙"},3]}],
 "reveal":["解：x=1",{"content":"所以 x=1","on":"x=1"}],
 "widget":{"kind":"drag-sort","bins":["是方程","不是方程"],"items":["x=0",{"text":"3+5=8","bin":1}]}}
""";
var lenientOpts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
var lenient = System.Text.Json.JsonSerializer.Deserialize<WholeSlide>(slideJson, lenientOpts);
Check(lenient is not null, "整页 JSON 能反序列化（items / reveal 形状不同不再整页作废）");
CheckEqual(string.Join("/", lenient!.Blocks[0].Items), "甲/乙/3", "items 里的对象与数字宽容读成字符串");
CheckEqual(lenient.Reveal.Count, 2, "reveal 字符串数组也能读");
CheckEqual(lenient.Reveal[1].On, "x=1", "reveal 对象里的 on 保留");
CheckEqual(string.Join(",", lenient.Widget!.Items.Select(i => i.Text + "->" + i.Bin)), "x=0->-1,3+5=8->1", "拖拽卡字符串项按未定筐收下");

// ── 校验器自测：标题重复 / 时长偏差 / 揭示对不上题干 ──
Console.WriteLine("== 校验器 ==");

var dupYaml = """
meta: {title: 重复标题测试, minutes: 10}
slides:
  - {title: 同一页, type: practice, minutes: 5, do: 做, stem: 求 \(x+1=2\) 的解。}
  - {title: 同一页, type: practice, minutes: 5, do: 做, stem: 求 \(x+2=3\) 的解。}
""";
var dupLesson = DeckPlan.BuildLessonFromYaml(dupYaml);
var dupIssues = dupLesson is null ? new List<string>() : DeckPlan.Check(dupLesson, trustPlan: true);
Check(dupIssues.Any(x => x.Contains("标题重复")), "重复标题会被报出来");

var longYaml = """
meta: {title: 时长测试, minutes: 45}
slides:
  - {title: 一, type: practice, minutes: 30, do: 做, stem: 求 \(x+1=2\) 的解。}
  - {title: 二, type: practice, minutes: 30, do: 做, stem: 求 \(x+2=3\) 的解。}
""";
var longLesson = DeckPlan.BuildLessonFromYaml(longYaml);
var longIssues = longLesson is null ? new List<string>() : DeckPlan.Check(longLesson, trustPlan: true);
Check(longIssues.Any(x => x.Contains("时长偏差")), "规格分钟与课时差 > 1 分钟会被报出来");
Check(longLesson is not null && Math.Abs(longLesson.Cycles.Sum(c => c.Slides.Sum(s => s.Minutes)) - 60) < 0.01,
    "规格分钟原样保留，不被等比改掉");

var badRevealYaml = """
meta: {title: 揭示绑定测试, minutes: 10}
slides:
  - title: 判断
    type: drag-sort
    minutes: 10
    do: 拖进筐
    stem: 把下面的式子拖进两个筐。
    items: ["3x+5 → 不是方程", "x=0 → 是方程"]
    reveals:
      - {on: "3x+5", text: "是代数式，没有等号"}
      - {on: "x=0", text: "含未知数，又是等式"}
      - {on: "4x+9", text: "这条配错了题"}
      - {on: "*", text: "定义：含有未知数的等式叫作方程"}
""";
var badReveal = DeckPlan.BuildLessonFromYaml(badRevealYaml);
var badIssues = badReveal is null ? new List<string>() : DeckPlan.Check(badReveal, trustPlan: true);
Check(badReveal is not null && badReveal.Cycles[0].Slides[0].Reveal[0].On == "3x+5",
    "行内映射 reveals 的 on 能解析并保留");
Check(badIssues.Any(x => x.Contains("揭示对不上题干") && x.Contains("4x+9")), "配错题的揭示会被报出来");
Check(!badIssues.Any(x => x.Contains("揭示对不上题干") && x.Contains("3x+5")), "绑对题的揭示不误报");

var noteRevealYaml = """
meta: {title: 叙述型揭示测试, minutes: 10}
slides:
  - title: 动手画
    type: practice
    minutes: 10
    do: 跟着画
    stem: 用圆规作一条线段等于已知线段 \(AB\)。
    reveals:
      - '**圆心 C、半径 = AB** → 弧上每点到 C 的距离都是 AB'
""";
var noteReveal = DeckPlan.BuildLessonFromYaml(noteRevealYaml);
var noteIssues = noteReveal is null ? new List<string>() : DeckPlan.Check(noteReveal, trustPlan: true);
Check(!noteIssues.Any(x => x.Contains("揭示对不上题干")), "左半边是叙述的揭示（圆心 C、半径 = AB）不误报");

// 可选命令行：--dump <目录> 写出 golden / figures 两份预览；
// --plan <lesson.yaml> 额外把真实规格装配成 plan.html（配合 headless 做版面检查）
string? dumpDir = null, planPath = null, lessonJsonPath = null, lessonOut = null, extractPath = null;
for (var ai = 0; ai + 1 < args.Length; ai++)
{
    if (args[ai] == "--dump") dumpDir = args[ai + 1];
    if (args[ai] == "--plan") planPath = args[ai + 1];
    // --lesson <sidecar.json> [--out <html>]：把一份已保存课件按当前模板重编译成预览页（验步骤时间线用）
    if (args[ai] == "--lesson") lessonJsonPath = args[ai + 1];
    if (args[ai] == "--out") lessonOut = args[ai + 1];
    // --extract <deck.html>：验证「没有 .json 的课件」也能从内嵌数据还原（编辑器打开用的同一条路）
    if (args[ai] == "--extract") extractPath = args[ai + 1];
}
if (extractPath is not null)
{
    var les = WholeLessonHtml.LessonFromEmbeddedHtml(File.ReadAllText(extractPath, Encoding.UTF8));
    Console.WriteLine(les is null
        ? "内嵌数据：读不出来"
        : $"内嵌数据：{les.Title} · {les.Cycles.Count} 环节 · {les.Cycles.Sum(c => c.Slides.Count)} 页");
}
if (lessonJsonPath is not null)
{
    var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(lessonJsonPath, Encoding.UTF8));
    var raw = doc.RootElement.TryGetProperty("lesson", out var les) ? les.GetRawText() : doc.RootElement.GetRawText();
    var real = System.Text.Json.JsonSerializer.Deserialize<WholeLesson>(raw,
        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    if (real is null) { Console.WriteLine("读不出 lesson：" + lessonJsonPath); return 1; }
    var outPath = lessonOut ?? Path.ChangeExtension(lessonJsonPath, ".preview.html");
    File.WriteAllText(outPath, WholeLessonHtml.Build(real), new UTF8Encoding(false));
    Console.WriteLine($"已写出预览：{outPath}（{real.Cycles.Sum(c => c.Slides.Count)} 页）");
}
if (dumpDir is not null)
{
    Directory.CreateDirectory(dumpDir);
    // 课件只引用同目录的公式库：dump 时也写一份，headless 才能排版公式
    WholeLessonHtml.EnsureMathJaxFile(dumpDir);
    File.WriteAllText(Path.Combine(dumpDir, "golden.html"), WholeLessonHtml.Build(lesson), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dumpDir, "figures.html"), WholeLessonHtml.Build(figLesson!), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dumpDir, "compare.html"), WholeLessonHtml.Build(cmpLesson), new UTF8Encoding(false));
    // 卡片网格（1–8 卡自动布局 + vs）：四种张数在同一份预览里逐页检查
    File.WriteAllText(Path.Combine(dumpDir, "cardgrid.html"), WholeLessonHtml.Build(cgLesson), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dumpDir, "editor-cardgrid.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(cgLesson)), new UTF8Encoding(false));
    // 表格（六形态 + 三反例）：表头跨列 / 留空待填 / 高亮 / 亮暗两套配色在同一份预览里逐页检查
    File.WriteAllText(Path.Combine(dumpDir, "table.html"), WholeLessonHtml.Build(tbLesson), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dumpDir, "editor-table.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(tbLesson)), new UTF8Encoding(false));
    // 渲染器插件 journey（行程图）：一次渲染 + 逐拍显隐 / 兜底 / 编辑器就地改字
    File.WriteAllText(Path.Combine(dumpDir, "journey.html"), WholeLessonHtml.Build(jgLesson), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dumpDir, "editor-journey.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(jgLesson)), new UTF8Encoding(false));
    // 真实课件（5.2.4）：嵌套色带错层 + 时间标注
    File.WriteAllText(Path.Combine(dumpDir, "journey-times.html"), WholeLessonHtml.Build(jtLesson), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dumpDir, "editor-journey-times.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(jtLesson)), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dumpDir, "steps.html"), WholeLessonHtml.Build(stpLesson), new UTF8Encoding(false));
    // 分配律展开（静态 + 动画 B）与封面（六要素整屏排版）
    File.WriteAllText(Path.Combine(dumpDir, "distribute.html"), WholeLessonHtml.Build(dstLesson), new UTF8Encoding(false));
    // 课件编辑器：对比卡 / 并列条目 / 结论条在里面也要能选中、改字号、改步号
    File.WriteAllText(Path.Combine(dumpDir, "editor.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(cmpLesson)), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dumpDir, "editor-items.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(itemsLesson)), new UTF8Encoding(false));
    // 页级插图：编辑器里要能选中、改图注 / 大小 / 位置 / 换图 / 删除
    File.WriteAllText(Path.Combine(dumpDir, "editor-figures.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(figLesson!)), new UTF8Encoding(false));
    // 几何：构造式图元（中点 / 垂足按关系求解、图元用 names 引用）——探针 check-geo.js 量像素
    File.WriteAllText(Path.Combine(dumpDir, "construction.html"),
        WholeLessonHtml.Build(consLesson), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dumpDir, "editor-construction.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(consLesson)), new UTF8Encoding(false));
    // 页级 geo（lesson.yaml 直接写 geo）：装配版（灵犀样例 1 / 2）
    if (geoLsnYaml is not null)
    {
        File.WriteAllText(Path.Combine(dumpDir, "geo.html"),
            WholeLessonHtml.Build(geoLsnYaml), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dumpDir, "editor-geo.html"),
            DeckEditorHtml.Build(WholeLessonHtml.Build(geoLsnYaml)), new UTF8Encoding(false));
    }
    // 角弧半径 + 折纸轴对称（灵犀第6课时反馈）：探针 check-geo-radius-reflect.js 量弧半径与折叠终帧
    if (rrLsn is not null)
    {
        File.WriteAllText(Path.Combine(dumpDir, "geo-radius-reflect.html"),
            WholeLessonHtml.Build(rrLsn), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dumpDir, "editor-geo-radius-reflect.html"),
            DeckEditorHtml.Build(WholeLessonHtml.Build(rrLsn)), new UTF8Encoding(false));
    }
    // 一般折叠：裁剪 / 两侧独立 / 折痕推导 / divide / 重叠高亮
    if (foldLsn is not null)
    {
        File.WriteAllText(Path.Combine(dumpDir, "geo-fold.html"),
            WholeLessonHtml.Build(foldLsn), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dumpDir, "editor-geo-fold.html"),
            DeckEditorHtml.Build(WholeLessonHtml.Build(foldLsn)), new UTF8Encoding(false));
    }
    // 立体展开图：正方体 11 / 长方体 54，折叠与展开
    if (netLsn is not null)
    {
        File.WriteAllText(Path.Combine(dumpDir, "geo-net.html"),
            WholeLessonHtml.Build(netLsn), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dumpDir, "editor-geo-net.html"),
            DeckEditorHtml.Build(WholeLessonHtml.Build(netLsn)), new UTF8Encoding(false));
    }
    // 流程条：编辑器里要能选中、改字 / 字号 / 步号 / 布局、增删一步（用编译过步号的版本，角标才出得来）
    File.WriteAllText(Path.Combine(dumpDir, "editor-steps.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(stpCheck!)), new UTF8Encoding(false));
    // 分配律展开：编辑器里要能选中、改字 / 字号 / 步号、改动画
    File.WriteAllText(Path.Combine(dumpDir, "editor-distribute.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(dstLesson)), new UTF8Encoding(false));
    // 全部 8 种页级元素放在同一页：能力矩阵探针（dist/deck-preview/check-extras.js）用它逐个点
    File.WriteAllText(Path.Combine(dumpDir, "all-extras.html"),
        WholeLessonHtml.Build(multiLesson), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(dumpDir, "editor-all.html"),
        DeckEditorHtml.Build(WholeLessonHtml.Build(multiLesson)), new UTF8Encoding(false));
    // 复制 / 粘贴：第 1 页整件元素 → 第 2 页空白页（整件复制回归用）
    var cpPath = Path.Combine(AppContext.BaseDirectory, "golden", "copy-paste.yaml");
    var cpLesson = DeckPlan.BuildLessonFromYaml(File.ReadAllText(cpPath, Encoding.UTF8), "复制粘贴测试");
    if (cpLesson is not null)
        File.WriteAllText(Path.Combine(dumpDir, "editor-copypaste.html"),
            DeckEditorHtml.Build(WholeLessonHtml.Build(cpLesson)), new UTF8Encoding(false));
    if (planPath is not null && File.Exists(planPath))
    {
        var real = DeckPlan.BuildLessonFromYaml(File.ReadAllText(planPath, Encoding.UTF8), "规格装配预览",
            Path.GetDirectoryName(Path.GetFullPath(planPath)) ?? "");
        if (real is not null)
        {
            File.WriteAllText(Path.Combine(dumpDir, "plan.html"), WholeLessonHtml.Build(real), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dumpDir, "editor-plan.html"),
                DeckEditorHtml.Build(WholeLessonHtml.Build(real)), new UTF8Encoding(false));
            Console.WriteLine($"  规格预览：{real.Grade}/{real.Subject} · {real.Cycles.Count} 环节 · " +
                              $"{real.Cycles.Sum(c => c.Slides.Count)} 页 · {real.Duration} 分钟");
            var planIssues = DeckPlan.Check(real, trustPlan: true);
            Console.WriteLine("  校验：" + (planIssues.Count == 0 ? "通过" : string.Join("；", planIssues)));
            var budget = DeckPlan.BudgetWarnings(real);
            if (budget.Count > 0)
                Console.WriteLine($"  预算：{budget.Count} 页可能放不下（{string.Join("、", budget.Take(4))}）");
            var cog = DeckPlan.CognitiveWarnings(real);
            Console.WriteLine($"  认知提示：{cog.Count} 条" + (cog.Count > 0 ? $"（{string.Join("；", cog.Take(4))}）" : ""));
        }
    }
    Console.WriteLine("已写出预览：" + dumpDir);
}

Console.WriteLine();
Console.WriteLine("== 认知提示（组件≤4 / 强调≤2 / 整句讲解）==");
var cogLesson = new WholeLesson { Title = "认知提示测试", Duration = 10 };
var cogCycle = new WholeCycle { Label = "练习" };
cogCycle.Slides.Add(new WholeSlide
{
    Title = "组件太多", Type = "generic", Minutes = 5,
    Blocks = [.. Enumerable.Range(0, 5).Select(k => new WholeBlock { Type = "text", Text = "第" + k + "块" })]
});
cogCycle.Slides.Add(new WholeSlide
{
    Title = "讲解太长", Type = "generic", Minutes = 5,
    Blocks =
    [
        new WholeBlock
        {
            Type = "text",
            Text = "这一步先把含未知数的项都移到左边，再把常数项都移到右边，移项的时候记得变号，" +
                   "最后把系数化成 1 就得到答案了；还要提醒学生注意符号，不要抄错题目。"
        }
    ]
});
cogCycle.Slides.Add(new WholeSlide
{
    Title = "强调太多", Type = "generic", Minutes = 5,
    Blocks = [new WholeBlock { Type = "text", Text = "求 ==甲== 与 ==乙== 还有 ==丙== 的关系。" }]
});
cogLesson.Cycles.Add(cogCycle);
DeckPlan.DeriveAll(cogLesson);
var cogNotes = DeckPlan.CognitiveWarnings(cogLesson);
Check(cogNotes.Any(x => x.Contains("5 个组件")), "组件超过 4 个会被提示（认知分块上限）");
Check(cogNotes.Any(x => x.Contains("整句讲解")), "超过 60 字的讲解段会被提示（屏上只留式子 + 关键词）");
Check(cogNotes.Any(x => x.Contains("强调标记")), "强调标记超过 2 处会被提示");

// ── 写作规范包（contract/）：从注册表/模型编译，示例 rot 不了、未知键拦得住 ──
var cpFiles = Nova.Browser.ContractPack.Build();
Check(cpFiles.ContainsKey("manifest.json") && cpFiles.ContainsKey("schema.json") && cpFiles.ContainsKey("guide.md")
    && cpFiles.ContainsKey("bundle.md"), "规范包四件齐全");
Check(cpFiles.Keys.Count(k => k.StartsWith("examples/")) >= 18, "随包示例 ≥18 份");
Check(cpFiles.Keys.Count(k => k.StartsWith("cards/")) >= Nova.Browser.DeckExtras.All.Count() + 3, "元素卡片覆盖注册表");
// 编码/换行约定：md 带 BOM、json/yaml 无 BOM、全部 LF
Check(cpFiles["guide.md"][0] == 0xEF && cpFiles["guide.md"][1] == 0xBB && cpFiles["guide.md"][2] == 0xBF, "guide.md 带 BOM（防 WPS 猜 GBK）");
Check(cpFiles["schema.json"][0] != 0xEF, "schema.json 无 BOM");
Check(cpFiles.All(kv => !System.Text.Encoding.UTF8.GetString(kv.Value).Contains("\r\n")), "规范包全部 LF");
// manifest 哈希自洽
using (var mf = System.Text.Json.JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(cpFiles["manifest.json"])))
{
    var okHash = true;
    foreach (var f in mf.RootElement.GetProperty("files").EnumerateArray())
    {
        var rel = f.GetProperty("path").GetString()!;
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cpFiles[rel])).ToLowerInvariant();
        if (sha != f.GetProperty("sha256").GetString()) okHash = false;
    }
    Check(okHash, "manifest 每文件 sha256 自洽");
}
// schema 覆盖模型公开字段（漏登记就红）
var schemaText = System.Text.Encoding.UTF8.GetString(cpFiles["schema.json"]);
using (var sd = System.Text.Json.JsonDocument.Parse(schemaText))
{
    var schemaKeys = new HashSet<string>();
    void WalkKeys(System.Text.Json.JsonElement e)
    {
        if (e.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                if (p.Name == "properties" && p.Value.ValueKind == System.Text.Json.JsonValueKind.Object)
                    foreach (var q in p.Value.EnumerateObject()) schemaKeys.Add(q.Name);
                WalkKeys(p.Value);
            }
        }
        else if (e.ValueKind == System.Text.Json.JsonValueKind.Array)
            foreach (var x in e.EnumerateArray()) WalkKeys(x);
    }
    WalkKeys(sd.RootElement);
    var missing = new List<string>();
    foreach (var t in new[] { typeof(WholeWidget), typeof(WholeOrbit), typeof(GeoObject), typeof(GeoShape), typeof(GeoMark),
        typeof(WholeTable), typeof(WholeStep), typeof(WholeCompareCard), typeof(WholeFigure), typeof(WholeDistribute),
        typeof(WholeMoveVisual), typeof(WholeErrorPair), typeof(WholeCrease), typeof(WholeLesson) })
        foreach (var p in t.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (p.Name is "Gen" or "Cycles") continue;
            if (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Text.Json.Serialization.JsonExtensionDataAttribute>(p) is not null) continue;
            var name = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>(p)?.Name
                ?? System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(p.Name);
            if (!schemaKeys.Contains(name)) missing.Add(t.Name + "." + name);
        }
    Check(missing.Count == 0, "schema 覆盖模型全部公开字段" + (missing.Count == 0 ? "" : "：" + string.Join("、", missing.Take(6))));
}
// 每份随包示例结构闸 0 error；无反例页的示例再要求语义闸 0 issue（示例 rot 不了）
var cpGood = new HashSet<string> { "lesson-5.1.1", "widget-slider", "widget-slider-geo", "widget-slider-orbit",
    "geo-transform", "geo-fold", "geo-net", "geo-radius-reflect", "geo-width", "geo-anim-point",
    "distribute" };
foreach (var (rel, bytes) in cpFiles.Where(kv => kv.Key.StartsWith("examples/")))
{
    var cpText = System.Text.Encoding.UTF8.GetString(bytes);
    var serrs = Nova.Browser.ContractPack.ValidateStructure(cpText);
    Check(serrs.Count == 0, "随包示例结构闸通过 " + rel + (serrs.Count == 0 ? "" : "：" + string.Join("；", serrs.Take(3))));
    var name = rel["examples/".Length..^5];
    if (cpGood.Contains(name))
    {
        var errs = Nova.Browser.ContractPack.ValidateYaml(cpText);
        Check(errs.Count == 0, "随包示例双闸通过 " + rel + (errs.Count == 0 ? "" : "：" + string.Join("；", errs.Take(3))));
    }
}
// 校验器反例：未知键 / 坏 enum / orbit 与 x 并存
var cpBadKey = Nova.Browser.ContractPack.ValidateYaml("meta: {title: t, minutes: 5}\nslides:\n  - title: a\n    type: practice\n    minutes: 5\n    bogus_key: 1\n");
Check(cpBadKey.Any(x => x.Contains("未知键")), "未知页级键被 schema 拦下");
var cpBadEnum = Nova.Browser.ContractPack.ValidateYaml("meta: {title: t, minutes: 5}\nslides:\n  - title: a\n    type: nonsense\n    minutes: 5\n");
Check(cpBadEnum.Any(x => x.Contains("白名单")), "坏页型被 enum 拦下");
var cpOrbit = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "widget-slider-orbit.yaml"), Encoding.UTF8)
    .Replace("{id: B, type: point, orbit:", "{id: B, type: point, x: 5, orbit:");
Check(Nova.Browser.ContractPack.ValidateYaml(cpOrbit).Any(x => x.Contains("互斥")), "orbit 与 x 并存被双闸拦下");
Check(Nova.Browser.ContractPack.ValidateYaml("不是 yaml: [").Count > 0, "坏 yaml 报解析失败");
// 落盘→自检往返：原子写入后 manifest 哈希全对；指针文件在
Nova.Browser.ContractPack.EnsureInstalled();
Check(Nova.Browser.ContractPack.Verify() == 0, "规范包落盘后自检 0 坏文件");
Check(File.Exists(Nova.Browser.ContractPack.PointerPath), "安装根目录指针文件 NOVA-CONTRACT.md 在");
var cpExport = Path.Combine(Path.GetTempPath(), "nova-contract-export-test");
Nova.Browser.ContractPack.ExportTo(cpExport);
Check(File.Exists(Path.Combine(cpExport, "manifest.json")) && File.Exists(Path.Combine(cpExport, "bundle.md")), "导出工作副本齐全");

// ── P1：提示词单源化 + 模型写规格闭环 ──
var cpRules = Nova.Browser.ContractPack.PromptRules();
Check(cpRules.Contains("orbit") && cpRules.Contains("fixed") && cpRules.Contains("translate"), "硬规则块含 orbit/fixed/变换");
Check(cpRules.Contains(string.Join(" / ", Nova.Browser.ContractPack.PageTypeWhitelist)), "硬规则块页型白名单与 schema 同源");
var cpSpec = Nova.Browser.ContractPack.SpecContext();
Check(cpSpec.Contains("YAML 子集") && cpSpec.Contains("$schema") && cpSpec.Contains("meta:"), "写规格上下文 = guide + schema + 示例");
var cpRepair = Nova.Browser.ContractPack.RepairPrompt("meta: {}", new List<string> { "未知键 x" });
Check(cpRepair.Contains("未知键 x") && cpRepair.Contains("meta: {}"), "修复轮提示词带报错与上一版");
var ppPrompt = WholeLessonWindow.BuildPagePlanPrompt(new WholeLesson { Title = "t", Grade = "七年级", Subject = "数学", Duration = 45 }, null, false);
Check(ppPrompt.Contains(string.Join(" / ", Nova.Browser.ContractPack.PageTypeWhitelist)), "页级规划提示词白名单单源化");
var specPrompt = WholeLessonWindow.BuildSpecPrompt("七年级", "数学", 45, "移项", "新授课", "要分层", "");
Check(specPrompt.Contains("移项") && specPrompt.Contains("要分层") && specPrompt.Contains("$schema"), "写规格提示词带任务/要求/契约");
var cycLesson = new WholeLesson { Title = "t" };
cycLesson.Cycles.Add(new WholeCycle { Label = "新授" });
var cycPrompt = WholeLessonWindow.BuildCyclePrompt(cycLesson, cycLesson.Cycles[0], 0, 1, false, null, "");
Check(cycPrompt.Contains("Nova 契约硬规则"), "正文提示词注入契约硬规则块");

// ── P2 修订闭环：yaml 发射器往返 / 页级 diff / 回合提示词 / 会话持久化 ──
foreach (var gn in new[] { "lesson-5.1.1", "widget-slider-orbit", "geo-transform", "movevisual", "errorpair", "distribute", "steps", "compare", "cardgrid", "table", "figures" })
{
    var gy = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", gn + ".yaml"), Encoding.UTF8).Replace("\r\n", "\n");
    var gl = DeckPlan.BuildLessonFromYaml(gy, "往返");
    if (gl is null) { Check(false, "往返源装配 " + gn); continue; }
    var emitted = DeckYaml.Write(gl);
    var back = DeckPlan.BuildLessonFromYaml(emitted, "往返");
    Check(back is not null, "发射器产物能再装配 " + gn);
    if (back is null) continue;
    var a = gl.Cycles.SelectMany(c => c.Slides).ToList();
    var b = back.Cycles.SelectMany(c => c.Slides).ToList();
    Check(a.Count == b.Count && a.Select(s => s.Title).SequenceEqual(b.Select(s => s.Title)), "往返页序/标题不变 " + gn);
    Check(a.Zip(b).All(p => p.First.Reveal.Count == p.Second.Reveal.Count), "往返揭示条数不变 " + gn);
    Check(a.Zip(b).All(p =>
        string.Join(",", p.First.Blocks.Where(x => x.Type == "geo").SelectMany(x => x.Objects).Where(o => !o.Gen).Select(o => o.Id)) ==
        string.Join(",", p.Second.Blocks.Where(x => x.Type == "geo").SelectMany(x => x.Objects).Where(o => !o.Gen).Select(o => o.Id))),
        "往返构造点不变 " + gn);
}
var rvBase = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "widget-slider-orbit.yaml"), Encoding.UTF8).Replace("\r\n", "\n");
var rvStem = rvBase.Replace("OA 水平、OC 竖直，OB 在中间。拖 ∠1，∠2 怎么变？", "OA 水平、OC 竖直。拖 ∠1 看 ∠2。");
Check(DeckRevisions.Diff(rvBase, rvStem).Contains("题干"), "diff 认出题干改动");
var rvTitle = rvBase.Replace("title: 小结", "title: 小结与作业");
Check(DeckRevisions.Diff(rvBase, rvTitle).Contains("+1") && DeckRevisions.Diff(rvBase, rvTitle).Contains("−1"), "diff 认出改标题 = +1/−1");
// 卡片小图与修订闭环：prompt 提醒照抄、diff 认得出、页级补丁合并后图不丢
var rvGeoBase = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "cardgrid-geo.yaml"), Encoding.UTF8).Replace("\r\n", "\n");
var rvGeoEdit = rvGeoBase.Replace("{type: ray, names: [O, A], labels: [O, A]}",
                                  "{type: segment, names: [O, A], labels: [O, A]}");
Check(DeckRevisions.Diff(rvGeoBase, rvGeoEdit).Contains("卡片配图"), "diff 认出卡片小图改动");
Check(DeckRevisions.PageTurnPrompt(rvGeoBase, "改一下判断题", new List<string>()).Contains("cards[].geo"),
    "页面级修订提示词要求卡片小图原样照抄");
var rvGeoLesson = DeckPlan.BuildLessonFromYaml(rvGeoBase, "卡片配图修订");
var rvGeoFull = rvGeoLesson is null ? "" : DeckYaml.Write(rvGeoLesson);
var rvGeoSlidesAt = rvGeoFull.IndexOf("slides:\n", StringComparison.Ordinal);
var rvGeoStart = rvGeoSlidesAt < 0 ? -1 : rvGeoSlidesAt + "slides:\n".Length;
var rvGeoNext = rvGeoStart < 0 ? -1 : rvGeoFull.IndexOf("  - title:", rvGeoStart + 1, StringComparison.Ordinal);
var rvGeoPatch = rvGeoStart < 0 ? ""
    : "slides:\n" + rvGeoFull[rvGeoStart..(rvGeoNext < 0 ? rvGeoFull.Length : rvGeoNext)] + "remove: []";
var rvGeoMerged = DeckRevisions.MergePagePatch(rvGeoBase, rvGeoPatch, out var rvGeoErr);
Check(rvGeoMerged is not null && rvGeoMerged.Contains("geo: {"),
    "页级补丁合并后卡片小图不丢" + (rvGeoErr.Length > 0 ? "：" + rvGeoErr : ""));
var rvTurn = DeckRevisions.TurnPrompt(rvBase, "第 2 页加一道变式题", new List<string> { "上轮报错 x" });
Check(rvTurn.Contains("第 2 页加一道变式题") && rvTurn.Contains("上轮报错 x") && rvTurn.Contains("Nova 契约硬规则") && rvTurn.Contains("meta:"), "回合提示词 = 契约+意见+报错+当前 yaml");
var rvKey = "回归会话_" + Guid.NewGuid().ToString("N")[..8];
DeckRevisions.Save(rvKey, new List<DeckRevision> { new() { Version = 1, Instruction = "i", Yaml = rvBase, Accepted = true } });
var rvBack = DeckRevisions.Load(rvKey);
Check(rvBack.Count == 1 && rvBack[0].Accepted && rvBack[0].Yaml == rvBase, "修订会话存读往返");
File.Delete(DeckRevisions.SessionPath(rvKey));
// 已有课件（仅 HTML、无 sidecar）→ 修订 grounding → 再装配：库课件接入修订闭环
var rvHtmlPath = Path.Combine(Path.GetTempPath(), "nova-rev-load-test.html");
File.WriteAllText(rvHtmlPath, WholeLessonHtml.Build(DeckPlan.BuildLessonFromYaml(rvBase, "载入")!));
var rvLoaded = WholeLessonWindow.RevisionYamlFromHtml(rvHtmlPath);
Check(rvLoaded is not null, "库课件（无 sidecar）能转回修订 yaml");
var rvReload = rvLoaded is null ? null : DeckPlan.BuildLessonFromYaml(rvLoaded, "再装配");
Check(rvReload is not null && rvReload.Cycles.SelectMany(c => c.Slides).Count() == 2, "载入的修订 yaml 再装配页序不变");
File.Delete(rvHtmlPath);
// 页面级修订（P3）：只输出改动页，未改页逐字保留；同名替换 / 新页追加 / remove 删除 / 整份重写兜底
var rvPatchPrompt = DeckRevisions.PageTurnPrompt(rvBase, "第 1 页题干改一下", new List<string>());
Check(rvPatchPrompt.Contains("只改需要改的页面") && rvPatchPrompt.Contains("remove:") && rvPatchPrompt.Contains("不要整份复述"), "页面级提示词带补丁格式与约束");
var rvPatchReplace = """
slides:
  - title: 探究：∠1＋∠2＝90°
    type: practice
    cycle: 探究
    do: 拖 ∠1，看两角此消彼长
    minutes: 5
    core: true
    stem: OA 水平、OC 竖直，OB 在中间。拖 ∠1，∠2 变几度？
    reveals: ["∠1＋∠2＝90°，与 OB 位置无关"]
remove: []
""";
var rvMerged = DeckRevisions.MergePagePatch(rvBase, rvPatchReplace, out var rvMergeErr);
var rvMergedLesson = rvMerged is null ? null : DeckPlan.BuildLessonFromYaml(rvMerged, "合并");
var rvMergedSlides = rvMergedLesson?.Cycles.SelectMany(c => c.Slides).ToList() ?? [];
Check(rvMergeErr.Length == 0 && rvMergedSlides.Count == 2, "页面补丁合并后页数不变");
Check(rvMergedSlides.Count == 2 && rvMergedSlides[0].Title == "探究：∠1＋∠2＝90°" &&
      rvMergedSlides[1].Title == "小结", "页面补丁只换目标页、其余页与顺序不变");
Check(rvMergedSlides.Count == 2 && rvMergedSlides[0].Blocks.Any(b => b.Text.Contains("变几度")), "页面补丁替换了目标页内容");
var rvPatchAdd = """
slides:
  - title: 变式：和仍是 90°
    type: practice
    cycle: 小结
    stem: 若 ∠1＝40°，∠2 是多少？
    do: 先算再对照
    minutes: 1
    reveals: ["∠2＝50°"]
remove: []
""";
var rvAdded = DeckRevisions.MergePagePatch(rvBase, rvPatchAdd, out _);
var rvAddedSlides = rvAdded is null ? [] : DeckPlan.BuildLessonFromYaml(rvAdded, "加页")?.Cycles.SelectMany(c => c.Slides).ToList() ?? [];
Check(rvAddedSlides.Count == 3 && rvAddedSlides[^1].Title == "变式：和仍是 90°", "页面补丁新增页追加到目标环节");
var rvPatchRemove = """
slides: []
remove: ["小结"]
""";
var rvRemoved = DeckRevisions.MergePagePatch(rvBase, rvPatchRemove, out _);
var rvRemovedSlides = rvRemoved is null ? [] : DeckPlan.BuildLessonFromYaml(rvRemoved, "删页")?.Cycles.SelectMany(c => c.Slides).ToList() ?? [];
Check(rvRemovedSlides.Count == 1 && rvRemovedSlides[0].Title == "探究：∠1＋∠2＝90°", "页面补丁按 remove 删除页面");
var rvFull = DeckRevisions.MergePagePatch(rvBase, rvBase, out _);
Check(rvFull is not null && rvFull.Trim() == rvBase.Trim(), "补丁页数≥当前页数视为整份重写");
Check(DeckRevisions.MergePagePatch(rvBase, "这不是 yaml", out var rvBadErr) is null && rvBadErr.Length > 0, "坏补丁返回 null 并给出原因");
// 几何能力选型：折正方体 → net（不能用 reflect 逐面拼）；1×6 长条不是合法展开图
Check(ContractPack.PromptRules().Contains("geo.anim 选型") && ContractPack.PromptRules().Contains("1×6"), "契约硬规则带几何动画选型与非法展开图说明");
var foldBadYaml = """
meta: {title: 折叠测试, minutes: 10}
slides:
  - title: 六个正方形折成正方体
    type: demo
    cycle: 探究
    do: 观察折叠过程
    minutes: 10
    stem: 把这六个正方形折成正方体，观察哪些面相对。
    geo:
      anim: reflect
      axis: [A, B]
      step: 2
      objects:
        - {id: A, type: point, x: 10, y: 50}
        - {id: B, type: point, x: 90, y: 50}
        - {id: C, type: point, x: 50, y: 20}
      shapes:
        - {type: polygon, names: [A, B, C], step: 1}
""";
var foldBad = DeckPlan.BuildLessonFromYaml(foldBadYaml, "折叠");
Check(foldBad is not null && DeckPlan.Check(foldBad, trustPlan: true).Any(x => x.Contains("geo.anim: net")), "Check 拦下用 reflect 折正方体");
var foldOkYaml = foldBadYaml.Replace("anim: reflect", "anim: net\n      net: cube\n      which: 5\n      mode: fold");
var foldOk = DeckPlan.BuildLessonFromYaml(foldOkYaml, "折叠");
Check(foldOk is not null && !DeckPlan.Check(foldOk, trustPlan: true).Any(x => x.Contains("geo.anim: net")), "net 折叠正方体通过校验");
// 任意 6 格布局（cells 可写点名）+ 反例 stack
var stripYaml = """
meta: {title: 直条折不拢, minutes: 10}
slides:
  - title: 直条折回
    type: demo
    cycle: 探究
    do: 跟着动画一格一格折
    minutes: 10
    stem: 六个正方形排成一排，每次只折一个正方形，六个面能各占一个位置吗？
    geo:
      anim: stack
      step: 2
      objects:
        - {id: A, type: point, x: 10, y: 30}
        - {id: B, type: point, x: 20, y: 30}
        - {id: C, type: point, x: 30, y: 30}
        - {id: D, type: point, x: 40, y: 30}
        - {id: E, type: point, x: 50, y: 30}
        - {id: F, type: point, x: 60, y: 30}
        - {id: G, type: point, x: 70, y: 30}
        - {id: H, type: point, x: 10, y: 40}
        - {id: I, type: point, x: 20, y: 40}
        - {id: J, type: point, x: 30, y: 40}
        - {id: K, type: point, x: 40, y: 40}
        - {id: L, type: point, x: 50, y: 40}
        - {id: M, type: point, x: 60, y: 40}
        - {id: N, type: point, x: 70, y: 40}
      cells:
        - [A, B, I, H]
        - [B, C, J, I]
        - [C, D, K, J]
        - [D, E, L, K]
        - [E, F, M, L]
        - [F, G, N, M]
""";
var strip = DeckPlan.BuildLessonFromYaml(stripYaml, "直条");
var stripGeo = strip?.Cycles.SelectMany(c => c.Slides).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(stripGeo is not null && stripGeo.Cells.Count == 6, "cells 六格解析成功");
Check(stripGeo is not null && stripGeo.Cells[0].Count == 4 && Math.Abs(stripGeo.Cells[0][0][0] - 10) < 1e-6 &&
      Math.Abs(stripGeo.Cells[0][0][1] - 30) < 1e-6, "cells 点名解析成坐标");
Check(strip is not null && !DeckPlan.Check(strip, trustPlan: true).Any(x => x.Contains("stack 要给 cells")), "stack + cells 通过参数校验");
var stripNet = stripYaml.Replace("anim: stack", "anim: net");
var stripNetLesson = DeckPlan.BuildLessonFromYaml(stripNet, "直条net");
Check(stripNetLesson is not null && !DeckPlan.Check(stripNetLesson, trustPlan: true).Any(x => x.Contains("任意展开图 cells")), "net + 任意 cells 通过参数校验");
// 修订链：cells 经 DeckYaml 发射器往返不能丢（已有课件载入后再改）
var stripBack = strip is null ? "" : DeckYaml.Write(strip);
var stripBackGeo = DeckPlan.BuildLessonFromYaml(stripBack, "直条往返")?.Cycles
    .SelectMany(c => c.Slides).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(stripBackGeo is not null && stripBackGeo.Anim == "stack" && stripBackGeo.Cells.Count == 6, "cells 经 DeckYaml 往返不丢");
// Bug B：cells 负坐标不能夹成 0（布局可整体平移，引擎按包围盒自动适配）
var negYaml = """
meta: {title: 负坐标展开图, minutes: 10}
slides:
  - title: 负坐标
    type: demo
    cycle: 探究
    do: 看动画
    minutes: 10
    stem: 一个六格展开图写成了负坐标，Nova 要能正常折。
    geo:
      anim: net
      step: 2
      cells:
        - [[-60, -10], [-50, -10], [-50, 0], [-60, 0]]
        - [[-50, -10], [-40, -10], [-40, 0], [-50, 0]]
        - [[-40, -10], [-30, -10], [-30, 0], [-40, 0]]
        - [[-30, -10], [-20, -10], [-20, 0], [-30, 0]]
        - [[-50, 0], [-40, 0], [-40, 10], [-50, 10]]
        - [[-50, -20], [-40, -20], [-40, -10], [-50, -10]]
""";
var negLesson = DeckPlan.BuildLessonFromYaml(negYaml, "负坐标");
var negGeo = negLesson?.Cycles.SelectMany(c => c.Slides).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(negGeo is not null && negGeo.Cells.Count == 6 && Math.Abs(negGeo.Cells[0][0][0] + 60) < 1e-6,
    "cells 负坐标原样保留（不夹成 0）：" + (negGeo is null ? "geo=null" : negGeo.Cells[0][0][0].ToString()));
var negBackGeo = negLesson is null ? null : DeckPlan.BuildLessonFromYaml(DeckYaml.Write(negLesson), "负坐标往返")?.Cycles
    .SelectMany(c => c.Slides).SelectMany(s => s.Blocks).FirstOrDefault(b => b.Type == "geo");
Check(negBackGeo is not null && Math.Abs(negBackGeo.Cells[0][0][0] + 60) < 1e-6, "cells 负坐标经 DeckYaml 往返不丢");
// Bug A：geoHtml 白名单必须把 cells 下发到 data-geo（漏了就静默回落 cube which:0）
var negHtml = negLesson is null ? "" : WholeLessonHtml.Build(negLesson);
Check(negHtml.Contains("cells: b.cells || []"), "播放器 geoHtml 把 cells 写进播放数据");
Check(negHtml.Contains("\"cells\":[[[-60,-10]"), "cells 六格进 data-geo 且保留负号");
// 外部教具（包间）：构建期读文件内联 → 播放数据带正文 → yaml 往返 → 缺文件 / 外链兜底
var embDir = Path.Combine(Path.GetTempPath(), "nova-embed-" + Guid.NewGuid().ToString("N")[..8]);
var embAssetDir = Path.Combine(embDir, "assets", "教具");
Directory.CreateDirectory(embAssetDir);
var embDemo = "<!DOCTYPE html><html><body><canvas id=c></canvas>" +
              "<script>var NOVA_EMB_MARKER='<\\/script>';</script></body></html>";
File.WriteAllText(Path.Combine(embAssetDir, "demo.html"), embDemo, new UTF8Encoding(false));
var embYaml = """
meta: {title: 包间测试, minutes: 10}
slides:
  - title: 转一转
    type: demo
    cycle: 探究
    do: 拖动旋转
    minutes: 10
    stem: 从不同方向看这个立体。
    embed: {src: assets/教具/demo.html, caption: 转一转, layout: bottom}
""";
var embLesson = DeckPlan.BuildLessonFromYaml(embYaml, "包间", embDir);
var embSlide = embLesson?.Cycles.SelectMany(c => c.Slides).FirstOrDefault();
Check(embSlide?.Embed is { Html.Length: > 0 } && embSlide.Embed.Caption == "转一转", "embed 解析并在构建期内联 HTML");
var embIssues = embLesson is null ? [] : DeckPlan.Check(embLesson, trustPlan: true);
Check(embIssues.Count == 0 || !embIssues.Any(x => x.Contains("包间")),
    "包间合法时不被 Check 拦下：" + string.Join(" | ", embIssues.Take(4)));
var embHtml = embLesson is null ? "" : WholeLessonHtml.Build(embLesson);
Check(embHtml.Contains(".embedbox{"), "播放器带包间样式");
Check(embHtml.Contains("frame.srcdoc = (emb.html"), "播放器用 srcdoc 属性赋值装教具（不拼属性字符串）");
Check(embHtml.Contains("sandbox") && embHtml.Contains("allow-scripts"), "包间 iframe 带 sandbox=\"allow-scripts\"");
Check(embHtml.Contains("nova-theme") && embHtml.Contains("data-theme"),
    "教具注入主题引导脚本（首帧写 data-theme / 派发 nova-theme）");
Check(embHtml.Contains("function novaEmbedTheme") && embHtml.Contains("postMessage(msg"),
    "播放器把当前明暗 postMessage 下发给教具");
Check(embHtml.Contains("if (window.__novaEmbedTheme) window.__novaEmbedTheme()"),
    "切换暗/亮时立即重发主题（applyPrefs）");
Check(embHtml.Contains("NOVA_EMB_MARKER") && !embHtml.Contains("<script>var NOVA_EMB_MARKER"),
    "教具正文进了播放数据，且内联脚本标签被 JSON 转义（单文件不破页）");
var embBackYaml = embLesson is null ? "" : DeckYaml.Write(embLesson);
Check(embBackYaml.Contains("embed: {src: \"assets/教具/demo.html\""), "embed 经 DeckYaml 往返不丢");
var embBackLesson = DeckPlan.BuildLessonFromYaml(embBackYaml, "包间往返", embDir);
Check(embBackLesson?.Cycles.SelectMany(c => c.Slides).FirstOrDefault()?.Embed is { Html.Length: > 0 },
    "往返后的 src 仍能按目录重新内联");
var embMiss = DeckPlan.BuildLessonFromYaml(embYaml.Replace("demo.html", "nope.html"), "缺包间", embDir);
Check(embMiss is not null && DeckPlan.Check(embMiss, trustPlan: true).Any(x => x.Contains("缺包间")), "src 文件缺失时 Check 报缺包间");
var embExt = DeckPlan.BuildLessonFromYaml(embYaml.Replace("assets/教具/demo.html", "https://x.example/a.html"), "外链包间", embDir);
Check(embExt is not null && DeckPlan.Check(embExt, trustPlan: true).Any(x => x.Contains("包间")), "外链 src 被 Check 拦下");
Directory.CreateDirectory(embAssetDir);
File.WriteAllText(Path.Combine(embAssetDir, "ext.html"),
    "<html><body><img src=\"https://example.com/a.png\"></body></html>", new UTF8Encoding(false));
var embExtRef = DeckPlan.BuildLessonFromYaml(embYaml.Replace("demo.html", "ext.html"), "外链素材", embDir);
Check(embExtRef is not null && DeckPlan.Check(embExtRef, trustPlan: true).Any(x => x.Contains("包间含外部引用")),
    "包间内容含外链时 Check 提示（断网会缺资源）");
var embEditor = DeckEditorHtml.Build(embHtml);
Check(embEditor.Contains("nova-deck-pick-embed"), "编辑器带「插入外部教具」文件通道");
Check(embEditor.Contains("__novaEdApplyEmbed") && embEditor.Contains("__novaEdDeleteEmbed"), "编辑器能接回正文 / 删除包间");
Check(schemaText.Contains("\"embed\"") && schemaText.Contains("\"bottom\"") && schemaText.Contains("\"height\""),
    "契约 schema 暴露 embed（layout / height 枚举与字段）");
Directory.Delete(embDir, true);
// 逐格折回写错动画：Check 必须点名要 stack
var stepBad = foldBadYaml.Replace("把这六个正方形折成正方体，观察哪些面相对。", "沿五条虚线每次只折一个正方形，六个面能各占一个位置吗？");
var stepBadLesson = DeckPlan.BuildLessonFromYaml(stepBad, "逐格");
var stepIssues = stepBadLesson is null ? new List<string> { "lesson=null" } : DeckPlan.Check(stepBadLesson, trustPlan: true);
Check(stepIssues.Any(x => x.Contains("stack")), "Check 拦下逐格折回误用 reflect：" + string.Join(" | ", stepIssues.Take(5)));

Console.WriteLine();
if (failures.Count == 0)
{
    Console.WriteLine("全部通过。");
    return 0;
}
Console.WriteLine($"失败 {failures.Count} 项：");
foreach (var f in failures) Console.WriteLine("  - " + f);
return failures.Count;

