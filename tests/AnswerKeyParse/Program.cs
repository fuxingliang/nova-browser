using System.Xml.Linq;
using Nova.Browser;

namespace AnswerKeyParse;

/// <summary>
/// 「参考答案解析」回归台：把一份份参考答案（.docx / .txt / .md）变成「题号 → 题型/满分/要点」并体检。
///
/// 用法：
///   dotnet run --project tests\AnswerKeyParse                      # 用默认目录 G:\test picture
///   dotnet run --project tests\AnswerKeyParse -- "D:\答案样本"       # 指定样本目录（批量跑该目录下的 docx/txt/md）
///   dotnet run --project tests\AnswerKeyParse -- "D:\答案样本" -v    # 附逐题明细
///   dotnet run --project tests\AnswerKeyParse -- "D:\答案样本" -t    # 打印识别出的原始文本（带行号），看 docx 到底被读成了什么
///   dotnet run --project tests\AnswerKeyParse -- "D:\答案样本" -i    # 把抽出的内嵌图写到临时目录，肉眼核对（老版公式的 WMF 转 PNG）
///
/// 每次运行都会先跑内置自检（Word 公式还原 + 参考答案解析的既有格式），再批量体检样本目录。
/// 新样本一到，直接跑这一条命令，就能看出：题数/满分对不对、题号有没有断档、
/// 有没有「未识别公式占位」〖?公式〗、有没有整段没被吃进去（落在「阅卷要求」里）。
/// 自检失败时进程退出码为 1，便于接 CI。
/// </summary>
internal static class Program
{
    private static int _fail;

    private static int Main(string[] args)
    {
        string? dir = null;
        var verbose = false;
        var dumpText = false;
        var dumpImages = false;
        foreach (var a in args)
        {
            if (a is "-v" or "--verbose") verbose = true;
            else if (a is "-t" or "--text") dumpText = true;
            else if (a is "-i" or "--images") dumpImages = true;
            else if (a.StartsWith('-')) { /* 未知参数忽略 */ }
            else dir ??= a;
        }
        dir ??= @"G:\test picture";

        SelfTest();

        Console.WriteLine();
        Console.WriteLine("==================== 样本体检 ====================");
        var files = new List<string>();
        if (File.Exists(dir)) files.Add(dir);
        else if (Directory.Exists(dir))
            files = Directory.EnumerateFiles(dir)
                .Where(f => new[] { ".docx", ".txt", ".md" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        else
        {
            Console.WriteLine($"  路径不存在：{dir}");
            return _fail > 0 ? 1 : 0;
        }
        if (files.Count == 0)
        {
            Console.WriteLine($"  没有 .docx/.txt/.md：{dir}");
            return _fail > 0 ? 1 : 0;
        }
        foreach (var f in files) Inspect(f, verbose, dumpText, dumpImages);

        Console.WriteLine();
        Console.WriteLine(_fail == 0 ? "自检全部通过。" : $"自检失败 {_fail} 项。");
        return _fail > 0 ? 1 : 0;
    }

    // ==================== 单份体检 ====================

    private static void Inspect(string path, bool verbose, bool dumpText, bool dumpImages)
    {
        var name = Path.GetFileName(path);
        string text;
        IReadOnlyDictionary<int, DocxReader.DocxImage> images = new Dictionary<int, DocxReader.DocxImage>();
        try
        {
            if (Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase))
            {
                var read = DocxReader.Read(path);
                text = read.Text;
                images = read.Images;
            }
            else text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\n[!] {name}\n    读取失败：{ex.Message}");
            return;
        }

        if (dumpText)
        {
            Console.WriteLine();
            Console.WriteLine($"[{name}] —— 识别出的原始文本（公式已还原、排版已压平）");
            var lines = text.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
                Console.WriteLine($"{i,3}|{lines[i]}");
            foreach (var (idx, img) in images.OrderBy(kv => kv.Key))
                Console.WriteLine($"    内嵌图{idx}：{img.Mime}，{img.Data.Length / 1024.0:F1} KB");
            Console.WriteLine();
        }

        if (dumpImages && images.Count > 0)
        {
            var outDir = Path.Combine(Path.GetTempPath(), "AnswerKeyParse_Images");
            Directory.CreateDirectory(outDir);
            foreach (var (idx, img) in images.OrderBy(kv => kv.Key))
            {
                var ext = img.Mime == "image/png" ? ".png" : img.Mime == "image/jpeg" ? ".jpg" : ".img";
                var outPath = Path.Combine(outDir, $"{Path.GetFileNameWithoutExtension(path)}_图{idx}{ext}");
                File.WriteAllBytes(outPath, img.Data);
                Console.WriteLine($"    已写出：{outPath}");
            }
        }

        var (req, items) = RubricFormat.Parse(text);
        var reqLines = req.Replace("\r\n", "\n").Split('\n').Count(s => s.Trim().Length > 0);
        var unknown = CountOf(text, "〖?");
        var kinds = items.GroupBy(i => i.Kind.Length == 0 ? "(未定)" : i.Kind)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key}×{g.Count()}");

        Console.WriteLine();
        Console.WriteLine($"[{name}]");
        Console.WriteLine($"    题数 {items.Count} · 满分合计 {items.Sum(i => i.Max)} · 题型 {string.Join(" ", kinds)}"
                          + $" · 未能识别 {unknown} 处 · 内嵌图 {images.Count} 张 · 归入「阅卷要求」{reqLines} 行");

        // 整卷流程：把每个得分点建成「方案里的一道题」，验证判分时能否切到属于自己的得分点（题号对齐）。
        // 用的是判分真实调用的 SmallExamGrader.EffectiveRubric。
        if (items.Count > 0)
        {
            const string rid = "regression-rubric";
            var rubric = new MarkingRubric { Id = rid, Name = name, Requirements = req, Items = items };
            var page = new ExamPage
            {
                Index = 1,
                Questions = items.Select(it => new ExamQuestion
                {
                    Qid = it.Label, No = it.Label, Kind = it.Kind, MaxScore = it.Max, RubricId = rid,
                }).ToList(),
            };
            var plan = new ExamPlan { Rubrics = [rubric], Pages = [page] };

            var slices = page.Questions.Select(q => (Q: q, Eff: SmallExamGrader.EffectiveRubric(plan, q))).ToList();
            var bad = slices
                .Where(x => x.Eff is null || x.Eff.Items.Count != 1 || x.Eff.Items[0].Label != x.Q.No)
                .Select(x => $"{x.Q.No}→{(x.Eff is null ? "无" : x.Eff.Items.Count + "条")}")
                .ToList();
            var sum = slices.Sum(x => x.Eff?.TotalMax ?? 0);
            Console.WriteLine(bad.Count == 0
                ? $"    题号对齐：✓ {page.Questions.Count}/{page.Questions.Count} 题都切到自己的得分点 · 判分满分合计 {sum}"
                : $"    题号对齐：⚠ {string.Join(" ", bad.Take(8))}");
        }

        // 往返：解析结果渲染回文本再解析一次（界面导入后就是这么回填/再解析的），题数/标签必须不变
        if (items.Count > 0)
        {
            var back2 = RubricFormat.ParseItems(RubricFormat.RenderItems(items));
            var same = back2.Count == items.Count &&
                       back2.Select(x => x.Label).SequenceEqual(items.Select(x => x.Label));
            Console.WriteLine(same
                ? $"    渲染往返：✓ {items.Count} 个得分点不变"
                : $"    渲染往返：⚠ {items.Count} → {back2.Count} 个（标签 {string.Join(",", back2.Select(x => x.Label).Take(10))}）");
        }

        // 题号连续性（仅当题号全是纯数字时才判）
        var nums = items.Select(i => i.Label).Where(l => l.Length > 0 && l.All(char.IsDigit))
            .Select(int.Parse).ToList();
        if (nums.Count == items.Count && items.Count > 0)
        {
            var expect = Enumerable.Range(1, nums.Max()).ToList();
            var missing = expect.Except(nums).ToList();
            var dup = nums.GroupBy(n => n).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (missing.Count > 0) Console.WriteLine($"    ⚠ 题号断档，缺：{string.Join(",", missing)}");
            if (dup.Count > 0) Console.WriteLine($"    ⚠ 题号重复：{string.Join(",", dup)}");
        }

        if (items.Count == 0) Console.WriteLine("    ⚠ 一个得分点都没解析出来（整份都落在「阅卷要求」里了）");
        if (unknown > 0) Console.WriteLine("    ⚠ 含未能识别的内容（〖?…〗：Word 公式 / 图片 / 嵌入对象），需核对");

        if (verbose)
            foreach (var it in items)
                Console.WriteLine($"      [{it.Label,-6}] {(it.Kind.Length == 0 ? "-" : it.Kind),-4} {it.Max,3}分  {Clip(it.Points, 76)}");

        if (unknown > 0 || items.Count == 0)
            foreach (var r in req.Replace("\r\n", "\n").Split('\n').Where(s => s.Trim().Length > 0).Take(8))
                Console.WriteLine($"      (要求) {Clip(r.Trim(), 76)}");
    }

    private static int CountOf(string s, string sub)
    {
        var n = 0;
        for (var i = s.IndexOf(sub, StringComparison.Ordinal); i >= 0; i = s.IndexOf(sub, i + sub.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // ==================== 内置自检 ====================

    private static void SelfTest()
    {
        Console.WriteLine("==================== 内置自检 ====================");

        // ① Word 公式还原（OMML → 文本）：不丢语义符号，未知元素显式占位
        Console.WriteLine("-- Word 公式还原 --");
        const string NS = "http://schemas.openxmlformats.org/officeDocument/2006/math";
        static string R(string b) => $"<m:oMath xmlns:m=\"{NS}\">{b}</m:oMath>";
        static string RT(string s) => $"<m:r><m:t>{s}</m:t></m:r>";

        Math("分式", "数学", R($"<m:f><m:num>{RT("3")}</m:num><m:den>{RT("4")}</m:den></m:f>"), "3/4");
        Math("上标", "数学", R($"<m:sSup><m:e>{RT("(-2)")}</m:e><m:sup>{RT("3")}</m:sup></m:sSup>"), "(-2)^3");
        Math("上标(复合底)", "数学", R($"<m:sSup><m:e>{RT("x+1")}</m:e><m:sup>{RT("2")}</m:sup></m:sSup>"), "(x+1)^2");
        Math("下标(化学式)", "化学", R($"<m:sSub><m:e>{RT("H")}</m:e><m:sub>{RT("2")}</m:sub></m:sSub>{RT("O")}"), "H_2O");
        Math("下标(物理量)", "物理", R($"<m:sSub><m:e>{RT("v")}</m:e><m:sub>{RT("0")}</m:sub></m:sSub>"), "v_0");
        Math("上下标(离子)", "化学", R($"<m:sSubSup><m:e>{RT("SO")}</m:e><m:sub>{RT("4")}</m:sub><m:sup>{RT("2-")}</m:sup></m:sSubSup>"), "SO_4^{2-}");
        Math("根号", "物理", R($"<m:rad><m:radPr><m:degHide m:val=\"1\"/></m:radPr><m:deg/><m:e>{RT("2gh")}</m:e></m:rad>"), "√(2gh)");
        Math("n次根号", "数学", R($"<m:rad><m:deg>{RT("3")}</m:deg><m:e>{RT("8")}</m:e></m:rad>"), "√[3](8)");
        Math("括号对象", "数学", R($"<m:d><m:dPr><m:begChr m:val=\"(\"/><m:endChr m:val=\")\"/></m:dPr><m:e>{RT("x+1")}</m:e></m:d>{RT("/2")}"), "(x+1)/2");
        Math("求和", "数学", R($"<m:nary><m:naryPr><m:chr m:val=\"∑\"/></m:naryPr><m:sub>{RT("i=1")}</m:sub><m:sup>{RT("n")}</m:sup><m:e>{RT("i")}</m:e></m:nary>"), "∑_{i=1}^n i");
        Math("积分", "物理", R($"<m:nary><m:naryPr><m:chr m:val=\"∫\"/></m:naryPr><m:sub>{RT("0")}</m:sub><m:sup>{RT("1")}</m:sup><m:e>{RT("x dx")}</m:e></m:nary>"), "∫_0^1 x dx");
        Math("矢量箭头", "物理", R($"<m:acc><m:accPr><m:chr m:val=\"\u20D7\"/></m:accPr><m:e>{RT("F")}</m:e></m:acc>"), "F\u20D7");
        Math("上划线", "数学", R($"<m:bar><m:barPr><m:pos m:val=\"top\"/></m:barPr><m:e>{RT("x")}</m:e></m:bar>"), "x\u0305");
        Math("函数名", "数学", R($"<m:func><m:fName>{RT("sin")}</m:fName><m:e>{RT("x")}</m:e></m:func>"), "sin x");
        Math("极限", "数学", R($"<m:limLow><m:e>{RT("lim")}</m:e><m:lim>{RT("x→0")}</m:lim></m:limLow>"), "lim_{x→0}");
        Math("矩阵", "数学", R($"<m:m><m:mr><m:e>{RT("a")}</m:e><m:e>{RT("b")}</m:e></m:mr><m:mr><m:e>{RT("c")}</m:e><m:e>{RT("d")}</m:e></m:mr></m:m>"), "[a b ; c d]");
        Math("方程组", "数学", R($"<m:eqArr><m:e>{RT("x+y=3")}</m:e><m:e>{RT("x-y=1")}</m:e></m:eqArr>"), "x+y=3 ; x-y=1");
        Math("下括号", "数学", R($"<m:groupChr><m:groupChrPr><m:chr m:val=\"⏟\"/><m:pos m:val=\"bot\"/></m:groupChrPr><m:e>{RT("a+b")}</m:e></m:groupChr>"), "a+b⏟");
        Math("前置上下标", "化学", R($"<m:sPre><m:sub>{RT("14")}</m:sub><m:sup>{RT("6")}</m:sup><m:e>{RT("C")}</m:e></m:sPre>"), "_{14}^6C");
        Math("方框", "通用", R($"<m:box><m:e>{RT("答案")}</m:e></m:box>"), "答案");
        Math("未知元素(兜底)", "通用", R($"<m:foo>{RT("XYZ")}</m:foo>"), DocxReader.MathUnknown + "XYZ");
        Math("组合数(nobar 分式)", "数学",
            R($"<m:d><m:e><m:f><m:fPr><m:type m:val=\"nobar\"/></m:fPr><m:num>{RT("n")}</m:num><m:den>{RT("k")}</m:den></m:f></m:e></m:d>"),
            "(C(n,k))");
        Math("导数撇号", "数学",
            R($"<m:sSup><m:e>{RT("f")}</m:e><m:sup>{RT("'")}</m:sup></m:sSup>"), "f'");
        Math("普通上标不受撇号规则影响", "数学",
            R($"<m:sSup><m:e>{RT("x")}</m:e><m:sup>{RT("2")}</m:sup></m:sSup>"), "x^2");

        // ② 段落拼接：普通文字 + 公式 + 跨 run，须按文档顺序拼成一行
        Console.WriteLine("-- 段落拼接 --");
        var docXml =
            "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" " +
            "xmlns:m=\"" + NS + "\"><w:body>" +
            "<w:p><w:r><w:t>18(2) 4分 正确结果为</w:t></w:r><m:oMath><m:f><m:num><m:r><m:t>1</m:t></m:r></m:num>" +
            "<m:den><m:r><m:t>5</m:t></m:r></m:den></m:f></m:oMath></w:p></w:body></w:document>";
        var got = DocxReader.ReadDocument(XDocument.Parse(docXml)).Trim();
        Check("文字+公式按序拼接", got, "18(2) 4分 正确结果为1/5");

        // ②b 读不到的嵌入内容必须「显式占位」，不能静默丢
        var unreadXml =
            "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" " +
            "xmlns:v=\"urn:schemas-microsoft-com:vml\" xmlns:o=\"urn:schemas-microsoft-com:office:office\" xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\">" +
            "<w:body>" +
            "<w:p><w:r><w:t>21．3分 答案：</w:t></w:r><w:r><w:object><v:shape><v:imagedata/></v:shape>" +
            "<o:OLEObject><o:LockedField>false</o:LockedField></o:OLEObject></w:object></w:r></w:p>" +
            "<w:p><w:r><w:t>22．3分 受力分析见图</w:t></w:r><w:r><w:drawing/></w:r></w:p>" +
            "<w:p><w:r><w:AlternateContent><mc:Choice><w:drawing/></mc:Choice><mc:Fallback><w:pict/></mc:Fallback></w:AlternateContent></w:r></w:p>" +
            "</w:body></w:document>";
        var unread = DocxReader.ReadDocument(XDocument.Parse(unreadXml))
            .Replace("\r\n", "\n").Split('\n').Where(s => s.Trim().Length > 0).ToArray();
        Check("老式公式对象→占位", unread[0], "21．3分 答案：" + DocxReader.ObjectUnknown);
        Check("图片→占位", unread[1], "22．3分 受力分析见图" + DocxReader.ImageUnknown);
        Check("AlternateContent 不重复占位", unread[2], DocxReader.ImageUnknown);
        Check("HasUnread 能识别占位", DocxReader.HasUnread(unread[0]).ToString(), "True");
        Check("图片占位可定位", string.Join(",", DocxReader.ReferencedImageIndexes("见〖?图2〗和〖?图1〗及〖?图2〗")), "2,1,2");
        Check("图片占位可替换", DocxReader.ReplaceImageMarker("见〖?图1〗", 1, "√(2gh)"), "见√(2gh)");

        // ③ 参考答案解析：既有格式不能被破坏
        Console.WriteLine("-- 参考答案解析 --");
        var seed = MarkingRubric.BuiltinDefault();
        var back = RubricFormat.ParseItems(RubricFormat.RenderItems(seed.Items));
        Check("内置示例往返题数", back.Count.ToString(), "6");
        Check("内置示例标签满分",
            string.Join(",", back.Select(i => $"{i.Label}:{i.Max}")),
            "18(1):4,18(2):4,19(1):4,19(2):4,20(1):4,20(2):4");

        var grp = RubricFormat.ParseItems("18题(8分，每小题4分)：\n(1) 要点甲\n(2) 要点乙\n19题 4分 整题要点");
        Check("组头+子题", string.Join(",", grp.Select(i => $"{i.Label}:{i.Max}")), "18(1):4,18(2):4,19:4");

        var one = RubricFormat.ParseItems("一、选择题（每小题 2 分，共 8 分）\n1．A　2．B　3．C　4．D");
        Check("一行多答案拆分", string.Join(",", one.Select(i => $"{i.Label}:{i.Max}:{i.Points}:{i.Kind}")),
            "1:2:A:选择,2:2:B:选择,3:2:C:选择,4:2:D:选择");

        // 两位数题号不能在一行多答案里被拆坏（10．C 曾被拆成「1」+「0．C」，导致整行退化成一题）
        var multi = RubricFormat.ParseItems(
            "一、选择题（每小题 3 分，共 45 分）\n1．C    2．B    3．B    4．D    5．A    6．C    7．B    8．B\n" +
            "9．C    10．C    11．D    12．B    13．C    14．D    15．B");
        Check("一行多答案(两位数题号)", $"{multi.Count}|{multi[^1].Label}:{multi[^1].Points}|{multi[0].Max}",
            "15|15:B|3");

        // 【解析】是讲解不是得分点：整块跳过，且不影响后面章节
        var expl = RubricFormat.ParseItems(
            "一、选择题（每小题3分，共6分）\n1．C    2．D\n【解析】\n1．因为A所以C。\n2．因为B所以D。\n" +
            "二、填空题（共4分）\n3．3.14");
        Check("【解析】整块跳过", string.Join(",", expl.Select(i => $"{i.Label}:{i.Points}:{i.Kind}")),
            "1:C:选择,2:D:选择,3:3.14:填空");

        // 「16．（6分，每空1分）」里的分值说明不该残留在要点开头
        var note = RubricFormat.ParseItems("16．（6分，每空1分）\n（1）2N\n（2）3H₂O");
        Check("去掉残留分值说明", $"{note[0].Max}|{note[0].Points}", "6|（1）2N （2）3H₂O");

        var lab = RubricFormat.ParseItems("三、实验与探究题（共20分）\n21．（10分）\n（1）CaCO₃");
        Check("实验与探究题→解答", $"{lab[0].Kind}|{lab[0].Max}", "解答|10");

        // 填空题章节只给「每空2分」、题目行不写分数时，按答案里的空数（「；」分隔）推算满分
        var blanks = RubricFormat.ParseItems(
            "二、填空题（每空2分，共18分）\n13．3×10⁸；小于\n【评分说明】每空2分。第一空写成\"300000000\"也给分。\n14．2；1；大于");
        Check("填空题按每空分推算满分", string.Join(",", blanks.Select(i => $"{i.Label}:{i.Max}:{i.Kind}")),
            "13:4:填空,14:6:填空");

        var zong = RubricFormat.ParseItems("四、综合题（共18分）\n21．（8分）\n解：（1）R总 = 30 Ω");
        Check("综合题→解答", $"{zong[0].Kind}|{zong[0].Max}", "解答|8");

        var plain = RubricFormat.ParseItems("二、填空题（每小题 3 分，共 6 分）\n9．10\n10．3/4；3/4");
        Check("题号+答案(无分值)", string.Join(",", plain.Select(i => $"{i.Label}:{i.Max}:{i.Points}:{i.Kind}")),
            "9:3:10:填空,10:3:3/4；3/4:填空");

        var (rq, rp) = RubricFormat.Parse(RubricFormat.Render(seed));
        Check("整卷 Render→Parse 题数", rp.Count.ToString(), "6");
        Check("整卷 Render→Parse 要求保留", rq.Trim(), seed.Requirements.Trim());

        // 文档标题、「提示：…」等不再混入「阅卷要求」；只有显式小节才收（导入时再回填通用默认）
        var (rqTitle, _) = RubricFormat.Parse(
            "2026年长沙市中考化学模拟试卷参考答案与评分标准\n一、选择题（每小题3分，共6分）\n1．C    2．B");
        Check("文档标题不落入阅卷要求", rqTitle.Trim(), "");
        var (rqExp, _) = RubricFormat.Parse("阅卷要求：写清步骤，结果对即可\n一、选择题（每小题3分，共6分）\n1．C");
        Check("显式阅卷要求被保留", rqExp.Trim(), "写清步骤，结果对即可");

        // ④ 存储迁移：旧版「所有场次挤一个 sessions.json」→「一场次一文件 + index.json」
        //    （真实数据只能用这种方式验证：不启动 WPF，只跑存储层）
        Console.WriteLine("-- 存储迁移 --");
        var storeRoot = Path.Combine(Path.GetTempPath(), "small-exam");
        try { if (Directory.Exists(storeRoot)) Directory.Delete(storeRoot, true); } catch { }
        Directory.CreateDirectory(storeRoot);
        const string legacyId = "20260101_000000_tst";
        File.WriteAllText(Path.Combine(storeRoot, "sessions.json"),
            "[{\"Id\":\"" + legacyId + "\",\"Name\":\"迁移样例\",\"CreatedAt\":\"2026-01-01T00:00:00+08:00\",\"Token\":\"\"," +
            "\"ClassName\":\"2605\",\"Roster\":[{\"No\":\"1\",\"Name\":\"张三\"},{\"No\":\"2\",\"Name\":\"李四\"}]," +
            "\"Plan\":{\"Pages\":[{\"Index\":1,\"Name\":\"第1页\",\"Questions\":[{\"Qid\":\"q1\",\"No\":\"1\"," +
            "\"Kind\":\"选择\",\"Answer\":\"A\",\"MaxScore\":3,\"Bbox\":[0,0,1,1]}]}],\"Rubrics\":[]},\"Papers\":[]}]");
        SmallExamStore.Load();
        Check("迁移：场次数", SmallExamStore.Sessions.Count.ToString(), "1");
        Check("迁移：题框保留", SmallExamStore.Sessions[0].Plan.AllQuestions.Count().ToString(), "1");
        Check("迁移：索引已生成", File.Exists(Path.Combine(storeRoot, "index.json")).ToString(), "True");
        Check("迁移：场次文件已生成", File.Exists(Path.Combine(storeRoot, legacyId, "session.json")).ToString(), "True");
        Check("迁移：旧文件留作备份", File.Exists(Path.Combine(storeRoot, "sessions.json.bak")).ToString(), "True");
        Check("迁移：旧文件已让位", File.Exists(Path.Combine(storeRoot, "sessions.json")).ToString(), "False");
        // 老场次的扁平名册 → 班级库 + 场次快照（考过的成绩永远对得上）
        Check("名册迁移：班级库已建", File.Exists(Path.Combine(storeRoot, "classes.json")).ToString(), "True");
        Check("名册迁移：班级库班级数", SmallExamStore.Classes.Count.ToString(), "1");
        Check("名册迁移：班级名与人数",
            SmallExamStore.Classes.Count > 0 ? SmallExamStore.Classes[0].Display : "", "2605（2 人）");
        Check("名册迁移：场次拿到快照", SmallExamStore.Sessions[0].Classes.Count.ToString(), "1");
        Check("名册迁移：快照落到班级库 Id",
            SmallExamStore.Sessions[0].Classes[0].ClassId == SmallExamStore.Classes[0].Id ? "True" : "False", "True");
        // 再存一次：走新布局，index.json 内容应是 id 数组
        SmallExamStore.SaveSession(SmallExamStore.Sessions[0]);
        Check("再存：索引是 id 列表",
            File.ReadAllText(Path.Combine(storeRoot, "index.json")).Replace("\r\n", "\n").Trim(),
            "[\n  \"" + legacyId + "\"\n]");

        // ⑤ 名册核对：缺交 / 页数不齐 / 名册外 / 姓名不符（未设名册时一律不核对）
        Console.WriteLine("-- 名册核对 --");
        static SmallExamSession OneClass(string rosterText, params (string No, string Name, int Page)[] papers)
            => WithClass("测试班", rosterText, papers);

        static SmallExamSession WithClass(string className, string rosterText, params (string No, string Name, int Page)[] papers)
        {
            var s = new SmallExamSession { Name = "核对样例" };
            var students = SmallExamRoster.Parse(rosterText);
            if (students.Count > 0)
                s.Classes.Add(new SessionClass { ClassId = className, Name = className, Students = students });
            s.Plan.Pages.Add(new ExamPage { Index = 1, Name = "第1页" });
            s.Plan.Pages.Add(new ExamPage { Index = 2, Name = "第2页" });
            foreach (var (no, name, page) in papers)
                s.Papers.Add(new ReceivedPaper { Seq = s.Papers.Count + 1, StudentNo = no, StudentName = name, PageNo = page });
            return s;
        }

        var rep = SmallExamRoster.Check(OneClass("1 张三\n2 李四\n3 王五\n4 赵六",
            ("1", "张三", 1), ("1", "张三", 2), ("2", "李四", 1), ("9", "外人", 1)));
        Check("名册：摘要", rep.Summary, "应考 4 · 已收 3 · 缺交 2 · 缺页 1 · 名册外 1");
        Check("名册：缺交明细", string.Join(",", rep.Missing), "3 王五,4 赵六");
        Check("名册：缺页明细", string.Join(",", rep.Partial), "2 李四（1/2）");
        Check("名册：名册外", string.Join(",", rep.Unknown), "外人（学号 9）");

        var rep2 = SmallExamRoster.Check(OneClass("1 张三", ("1", "张三三", 1)));
        Check("名册：姓名不符", string.Join(",", rep2.NameMismatch), "学号1：名册是「张三」，收到的却是「张三三」");

        Check("名册：未设名册不核对", SmallExamRoster.Check(OneClass("", ("1", "张三", 1))).Summary, "未设名册");
        Check("名册：粘贴带逗号/制表", SmallExamRoster.Format(SmallExamRoster.Parse("1,张三\n2\t李四\n5 王五")),
            "1 张三\n2 李四\n5 王五");

        // 多班同考：各班学号都从 1 开始，只能靠班级区分；缺交明细按班分组（前缀 [班名]）
        static void AddPaper(SmallExamSession s, string cls, string no, string name, int page)
            => s.Papers.Add(new ReceivedPaper
            {
                Seq = s.Papers.Count + 1, ClassName = cls, StudentNo = no, StudentName = name, PageNo = page,
            });

        var twoClasses = WithClass("2605", "1 张三\n2 李四");
        twoClasses.Classes.AddRange(WithClass("2607", "1 王五\n2 赵六").Classes);
        AddPaper(twoClasses, "2605", "1", "张三", 1);
        AddPaper(twoClasses, "2607", "1", "王五", 1);
        var rep3 = SmallExamRoster.Check(twoClasses);
        Check("名册：多班应考", rep3.Expected.ToString(), "4");
        Check("名册：多班缺交按班分组", string.Join(",", rep3.Missing), "[2605] 2 李四,[2607] 2 赵六");
        Check("名册：多班都不算名册外", rep3.Unknown.Count.ToString(), "0");
        Check("名册：多班归属", twoClasses.ClassNames, "2605、2607");
        Check("名册：这份答卷属于哪个班",
            twoClasses.ClassOf(twoClasses.Papers[0]) + "/" + twoClasses.ClassOf(twoClasses.Papers[1]), "2605/2607");

        // ⑥ 成绩上云打包：口径必须和「导出成绩表」一致（多页求和、满分取整卷、逐题对齐、只传已判分）
        Console.WriteLine("-- 成绩上云打包 --");
        var cloud = new SmallExamSession { Name = "单元测试1", Subject = "数学", Term = "2026下" };
        cloud.Classes.Add(new SessionClass
        {
            ClassId = "c1", Name = "2605",
            Students = SmallExamRoster.Parse("1 张三\n2 李四\n3 王五"),
        });
        var p1 = new ExamPage { Index = 1, Name = "第1页" };
        var q1 = new ExamQuestion { Qid = "q1", No = "1", Kind = "选择", MaxScore = 3 };
        var q2 = new ExamQuestion { Qid = "q2", No = "2", Kind = "解答", MaxScore = 12 };
        p1.Questions.Add(q1);
        p1.Questions.Add(q2);
        var p2 = new ExamPage { Index = 2, Name = "第2页" };
        var q3 = new ExamQuestion { Qid = "q3", No = "3", Kind = "填空", MaxScore = 5 };
        p2.Questions.Add(q3);
        cloud.Plan.Pages.Add(p1);
        cloud.Plan.Pages.Add(p2);

        cloud.Papers.Add(new ReceivedPaper { Seq = 1, ClassName = "2605", StudentNo = "1", StudentName = "张三", PageNo = 1, Stage = "已判分", Score = 3, ScoresByQuestion = { ["q1"] = 3 } });
        cloud.Papers.Add(new ReceivedPaper { Seq = 2, ClassName = "2605", StudentNo = "1", StudentName = "张三", PageNo = 2, Stage = "已判分", Score = 4, ScoresByQuestion = { ["q3"] = 4 } });
        cloud.Papers.Add(new ReceivedPaper { Seq = 3, ClassName = "2605", StudentNo = "2", StudentName = "李四", PageNo = 1, Stage = "已判分", Score = 10, ScoresByQuestion = { ["q1"] = 3, ["q2"] = 7 } });
        cloud.Papers.Add(new ReceivedPaper { Seq = 4, ClassName = "2605", StudentNo = "3", StudentName = "王五", PageNo = 1, Stage = "已接收" });
        cloud.Papers.Add(new ReceivedPaper { Seq = 5, ClassName = "2605", PageNo = 1, Stage = "已判分", Score = 9 });

        var packed = SmallExamScorePayload.Build(cloud);
        Check("上云：只传已判分的人数", packed.Count.ToString(), "2");
        Check("上云：已判分份数(含多页)", SmallExamScorePayload.CountGraded(cloud).ToString(), "3");
        Check("上云：学生顺序按先来后到", string.Join(",", packed.Select(r => r.Name)), "张三,李四");
        Check("上云：多页总分相加", packed[0].Total.ToString(), "7");
        Check("上云：满分取整卷", packed[0].Full.ToString(), "20");
        Check("上云：张三逐题(缺答记0分)", string.Join(",", packed[0].Detail.Select(d => $"{d.No}:{d.Score}/{d.Max}")), "1:3/3,2:0/12,3:4/5");
        Check("上云：李四逐题", string.Join(",", packed[1].Detail.Select(d => $"{d.No}:{d.Score}/{d.Max}")), "1:3/3,2:7/12,3:0/5");
        Check("上云：题型带到 label", string.Join(",", packed[0].Detail.Select(d => d.Kind)), "选择,解答,填空");
        Check("上云：班名取自答卷", packed[0].ClassName, "2605");
        Check("上云：班 Id 回落到场次快照", packed[0].ClassId, "c1");

        cloud.Papers[0].ClassId = "c9";
        Check("上云：答卷自带班 Id 优先", SmallExamScorePayload.Build(cloud)[0].ClassId, "c9");
        Check("上云：没判分就没人可传", SmallExamScorePayload.Build(new SmallExamSession { Name = "空" }).Count.ToString(), "0");

        // ⑥b 云端导入新建的场次（切割方案为空）：用答卷带回来的逐题（题号 / 满分）还原题表，
        // 否则满分 = 0，统计页会把所有人算进「60 分以下」。
        var imported = new SmallExamSession { Name = "云端导入" };
        imported.Papers.Add(new ReceivedPaper
        {
            Seq = 1, ClassName = "2605", StudentNo = "1", StudentName = "张三", PageNo = 1,
            Stage = "已判分", Score = 6,
            QuestionGrades =
            {
                new QuestionGrade { No = "1", MaxScore = 4, Score = 4 },
                new QuestionGrade { No = "2", MaxScore = 6, Score = 2 },
            },
        });
        var impRows = SmallExamScorePayload.Build(imported);
        Check("导入：没有方案也能算出满分", impRows[0].Full.ToString(), "10");
        Check("导入：逐题按题号还原", string.Join(",", impRows[0].Detail.Select(d => $"{d.No}:{d.Score}/{d.Max}")), "1:4/4,2:2/6");
    }

    private static void Math(string name, string subject, string xml, string expect)
        => Check($"{name}({subject})", DocxReader.RenderMath(XDocument.Parse(xml).Root), expect);

    private static void Check(string name, string actual, string expect)
    {
        var ok = actual == expect;
        if (!ok) _fail++;
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name,-22} {(ok ? actual : $"实际「{actual}」 期望「{expect}」")}");
    }
}
