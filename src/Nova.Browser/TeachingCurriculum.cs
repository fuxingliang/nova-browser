using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>
/// 教材章节树：内置人教版初中数学 / 物理 / 化学的目录，老师也可以在「教学上下文」里直接输入自建章节。
/// <para>
/// 章节 id 规则：教材-学科-册-章[-节]，例如 <c>rj-math-7a-3-2</c>；
/// 自建章节 id 为 <c>c-xxxxxxxx</c>。文件只需要记自己所在节点的 id 与祖先 id 列表，
/// 于是「按章节备课」既能精确到节，也能在选章时把全章内容都带出来。
/// </para>
/// </summary>
public static class TeachingCurriculum
{
    /// <summary>章节节点（书 → 章 → 节）。</summary>
    public sealed class Node
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Grade { get; set; } = "";
        public string Subject { get; set; } = "";
        public string Textbook { get; set; } = "";
        public string Volume { get; set; } = "";
        public List<Node> Children { get; set; } = [];
    }

    private static readonly object Gate = new();
    private static List<Node>? _books;
    private static readonly Dictionary<string, Node> Index = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Node> Parents = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> Grades { get; } = ["一年级", "二年级", "三年级", "四年级", "五年级", "六年级",
        "七年级", "八年级", "九年级", "高一", "高二", "高三"];

    public static IReadOnlyList<string> Subjects { get; } = ["数学", "语文", "英语", "物理", "化学", "生物", "历史", "地理", "道德与法治", "思想政治", "科学", "信息技术"];

    public static IReadOnlyList<string> Textbooks { get; } = ["人教版（2024）", "人教版（2019）", "人教版", "北师大版", "苏教版", "沪科版", "湘教版", "外研版", "自编"];

    /// <summary>当前学期（按 9 月—次年 1 月为上学期）。</summary>
    public static string CurrentTerm()
    {
        var now = DateTime.Now;
        var start = now.Month >= 9 ? now.Year : now.Year - 1;
        return now.Month is >= 9 or <= 1
            ? $"{start}-{start + 1} 上学期"
            : $"{start}-{start + 1} 下学期";
    }

    public static IReadOnlyList<Node> Books
    {
        get
        {
            lock (Gate) EnsureLoaded();
            return _books!;
        }
    }

    /// <summary>某年级 / 学科 / 教材下的「册」，找不到时返回空。</summary>
    public static IEnumerable<Node> Volumes(string? grade, string? subject, string? textbook)
    {
        foreach (var book in Books)
        {
            if (grade is { Length: > 0 } && book.Grade != grade) continue;
            if (subject is { Length: > 0 } && book.Subject != subject) continue;
            if (textbook is { Length: > 0 } && book.Textbook != textbook) continue;
            yield return book;
        }
    }

    /// <summary>该条件下的所有章节（书上的一级子节点）。</summary>
    public static IEnumerable<Node> Chapters(string? grade, string? subject, string? textbook)
    {
        foreach (var book in Volumes(grade, subject, textbook))
            foreach (var ch in book.Children)
                yield return ch;
    }

    /// <summary>默认教材版本：该年级学科有 2024 新教材就用新教材，高中退回人教版（2019）。</summary>
    public static string PreferredTextbook(string? grade, string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return "";
        if (Volumes(grade, subject, "人教版（2024）").Any()) return "人教版（2024）";
        if (Volumes(grade, subject, "人教版（2019）").Any()) return "人教版（2019）";
        return "";
    }

    public static Node? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (Gate) EnsureLoaded();
        return Index.TryGetValue(id.Trim(), out var node) ? node : null;
    }

    /// <summary>从根到该节点的 id 列表（含自身）。</summary>
    public static IReadOnlyList<string> PathIds(Node? node)
    {
        var list = new List<string>();
        lock (Gate)
        {
            EnsureLoaded();
            var cur = node;
            while (cur is not null)
            {
                list.Insert(0, cur.Id);
                Parents.TryGetValue(cur.Id, out cur);
            }
        }
        return list;
    }

    /// <summary>从根到该节点的名称列表（含自身，去掉「册」）。</summary>
    public static string PathNames(Node? node)
    {
        if (node is null) return "";
        var names = new List<string> { node.Name };
        lock (Gate)
        {
            EnsureLoaded();
            Parents.TryGetValue(node.Id, out var parent);
            if (parent is not null && Parents.ContainsKey(parent.Id))
                names.Insert(0, parent.Name);
        }
        return string.Join(" / ", names);
    }

    /// <summary>保证存在一本书（内建或自建），用于挂自建章节。</summary>
    public static Node EnsureBook(string grade, string subject, string textbook, string volume)
    {
        lock (Gate)
        {
            EnsureLoaded();
            var hit = _books!.FirstOrDefault(b =>
                b.Grade == grade && b.Subject == subject && b.Textbook == textbook && b.Volume == volume);
            if (hit is not null) return hit;

            var id = "custom-" + Slug($"{grade}-{subject}-{textbook}-{volume}");
            hit = new Node
            {
                Id = id, Name = volume.Length > 0 ? volume : grade,
                Grade = grade, Subject = subject, Textbook = textbook, Volume = volume,
            };
            _books!.Add(hit);
            Register(hit, null);
            var custom = LoadCustom();
            custom.Add(hit);
            SaveCustom(custom);
            return hit;
        }
    }

    /// <summary>在指定教材/册下新建章节（同名的直接复用）。</summary>
    public static Node AddCustomChapter(string grade, string subject, string textbook, string volume, string name)
    {
        var book = EnsureBook(grade, subject, textbook, volume);
        lock (Gate)
        {
            var hit = book.Children.FirstOrDefault(c => c.Name == name);
            if (hit is not null) return hit;
            var node = new Node
            {
                Id = "c-" + Slug($"{book.Id}-{name}"),
                Name = name, Grade = grade, Subject = subject, Textbook = textbook,
            };
            book.Children.Add(node);
            Register(node, book);
            var custom = LoadCustom();
            EnsureCustomBook(custom, book).Children.Add(node);
            SaveCustom(custom);
            return node;
        }
    }

    /// <summary>给自建章节加一节。</summary>
    public static Node AddCustomSection(Node chapter, string name)
    {
        lock (Gate)
        {
            EnsureLoaded();
            var hit = chapter.Children.FirstOrDefault(c => c.Name == name);
            if (hit is not null) return hit;
            var node = new Node
            {
                Id = "c-" + Slug($"{chapter.Id}-{name}"),
                Name = name,
                Grade = chapter.Grade, Subject = chapter.Subject,
                Textbook = chapter.Textbook, Volume = chapter.Volume,
            };
            chapter.Children.Add(node);
            Register(node, chapter);
            if (Parents.TryGetValue(chapter.Id, out var book))
            {
                var custom = LoadCustom();
                var stored = EnsureCustomBook(custom, book);
                var c = stored.Children.FirstOrDefault(x => x.Id == chapter.Id);
                if (c is null)
                {
                    c = new Node
                    {
                        Id = chapter.Id, Name = chapter.Name, Grade = chapter.Grade,
                        Subject = chapter.Subject, Textbook = chapter.Textbook, Volume = chapter.Volume,
                    };
                    stored.Children.Add(c);
                }
                c.Children.Add(node);
                SaveCustom(custom);
            }
            return node;
        }
    }

    /// <summary>重新读取自建章节（外部改过 JSON 时调用）。</summary>
    public static void Reload()
    {
        lock (Gate)
        {
            _books = null;
            Index.Clear();
            Parents.Clear();
        }
    }

    // ---------- 内建目录 ----------

    private static void EnsureLoaded()
    {
        if (_books is not null) return;
        var list = BuildBuiltin();
        foreach (var book in list) RegisterTree(book, null);
        foreach (var book in LoadCustom())
        {
            var same = list.FirstOrDefault(b => b.Id == book.Id);
            if (same is null)
            {
                list.Add(book);
                RegisterTree(book, null);
            }
            else
            {
                foreach (var ch in book.Children)
                {
                    same.Children.Add(ch);
                    RegisterTree(ch, same);
                }
            }
        }
        _books = list;
    }

    private static void RegisterTree(Node node, Node? parent)
    {
        Register(node, parent);
        foreach (var child in node.Children) RegisterTree(child, node);
    }

    private static void Register(Node node, Node? parent)
    {
        if (node.Id.Length == 0) return;
        Index[node.Id] = node;
        if (parent is not null) Parents[node.Id] = parent;
    }

    private static string Slug(string text)
    {
        var bytes = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }

    private static string CustomFile()
    {
        var dir = Path.Combine(AppSettings.GetLessonFolder(), ".nova");
        try { Directory.CreateDirectory(dir); } catch { /* 只读目录时退化到内存 */ }
        return Path.Combine(dir, "curriculum.json");
    }

    private static List<Node> LoadCustom()
    {
        try
        {
            var file = CustomFile();
            if (!File.Exists(file)) return [];
            var list = JsonSerializer.Deserialize<List<Node>>(File.ReadAllText(file));
            return list ?? [];
        }
        catch { return []; }
    }

    private static void SaveCustom(List<Node> books)
    {
        try
        {
            File.WriteAllText(CustomFile(), JsonSerializer.Serialize(books, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
        }
        catch { /* 写不进去只影响下次启动 */ }
    }

    /// <summary>在自建清单里找到（或补一条）某本书，便于把自建章节挂上去。</summary>
    private static Node EnsureCustomBook(List<Node> custom, Node book)
    {
        var stored = custom.FirstOrDefault(b => b.Id == book.Id);
        if (stored is not null) return stored;
        stored = new Node
        {
            Id = book.Id, Name = book.Name, Grade = book.Grade, Subject = book.Subject,
            Textbook = book.Textbook, Volume = book.Volume,
        };
        custom.Add(stored);
        return stored;
    }

    private static Node Book(string id, string name, string grade, string subject, string textbook, string volume) =>
        new() { Id = id, Name = name, Grade = grade, Subject = subject, Textbook = textbook, Volume = volume };

    private static Node Chapter(Node book, int no, string name, params string[] sections)
    {
        var ch = new Node
        {
            Id = $"{book.Id}-{no}", Name = $"第{no}章 {name}",
            Grade = book.Grade, Subject = book.Subject, Textbook = book.Textbook, Volume = book.Volume,
        };
        for (var i = 0; i < sections.Length; i++)
        {
            ch.Children.Add(new Node
            {
                Id = $"{ch.Id}-{i + 1}", Name = sections[i],
                Grade = book.Grade, Subject = book.Subject, Textbook = book.Textbook, Volume = book.Volume,
            });
        }
        return ch;
    }

    private static readonly string[] Cn = ["一", "二", "三", "四", "五", "六", "七", "八", "九", "十"];

    private static Node NewNode(Node book, string id, string name) => new()
    {
        Id = id, Name = name,
        Grade = book.Grade, Subject = book.Subject, Textbook = book.Textbook, Volume = book.Volume,
    };

    /// <summary>语文 / 道法 / 历史 / 生物：按「单元」组织；名称前带册别，避免上下册同名分不清。</summary>
    private static Node Unit(Node book, int no, string title)
    {
        var label = "第" + (no >= 1 && no <= Cn.Length ? Cn[no - 1] : no.ToString()) + "单元";
        var name = (book.Volume.Length > 0 ? book.Volume + "·" : "") + label + (title.Length > 0 ? " " + title : "");
        return NewNode(book, $"{book.Id}-u{no}", name);
    }

    /// <summary>英语：Unit N + 标题。</summary>
    private static Node EnglishUnit(Node book, int no, string title)
    {
        var name = (book.Volume.Length > 0 ? book.Volume + "·" : "") + "Unit " + no
                   + (title.Length > 0 ? " " + title : "");
        return NewNode(book, $"{book.Id}-u{no}", name);
    }

    /// <summary>给单元 / 章挂一节（课题、实验活动、跨学科实践等）。</summary>
    private static Node Section(Node parent, string name)
    {
        var node = NewNode(parent, $"{parent.Id}-s{parent.Children.Count + 1}", name);
        parent.Children.Add(node);
        return node;
    }

    /// <summary>建单元并挂到书上。</summary>
    private static Node UnitIn(Node book, int no, string title)
    {
        var unit = Unit(book, no, title);
        book.Children.Add(unit);
        return unit;
    }

    /// <summary>建章（自定义名称，可带单元前缀）并挂到书上。</summary>
    private static Node ChapterIn(Node book, string key, string name, params string[] sections)
    {
        var ch = NewNode(book, $"{book.Id}-{key}", name);
        foreach (var s in sections)
            Section(ch, s);
        book.Children.Add(ch);
        return ch;
    }

    private static List<Node> BuildBuiltin()
    {
        var books = new List<Node>();

        // ---------- 人教版（2024 新教材）· 初中数学：七上～九上 ----------
        // 依据 2022 版课标修订教材目录；九年级下册新教材尚未启用，仍用上面「人教版」旧目录。
        var n7a = Book("rj2024-math-7a", "七上", "七年级", "数学", "人教版（2024）", "七上");
        n7a.Children.Add(Chapter(n7a, 1, "有理数",
            "1.1 正数和负数", "1.2.1 有理数的概念", "1.2.2 数轴", "1.2.3 相反数", "1.2.4 绝对值", "1.2.5 有理数的大小比较"));
        n7a.Children.Add(Chapter(n7a, 2, "有理数的运算",
            "2.1.1 有理数的加法", "2.1.2 有理数的减法", "2.2.1 有理数的乘法", "2.2.2 有理数的除法",
            "2.3.1 乘方", "2.3.2 科学记数法", "2.3.3 近似数"));
        n7a.Children.Add(Chapter(n7a, 3, "代数式", "3.1 列代数式表示数量关系", "3.2 代数式的值"));
        n7a.Children.Add(Chapter(n7a, 4, "整式的加减", "4.1 整式", "4.2 整式的加法与减法"));
        n7a.Children.Add(Chapter(n7a, 5, "一元一次方程",
            "5.1.1 从算式到方程", "5.1.2 等式的性质", "5.2 解一元一次方程", "5.3 实际问题与一元一次方程"));
        n7a.Children.Add(Chapter(n7a, 6, "几何图形初步",
            "6.1.1 立体图形与平面图形", "6.1.2 点、线、面、体", "6.2.1 直线、射线、线段", "6.2.2 线段的比较与运算",
            "6.3.1 角的概念", "6.3.2 角的比较与运算", "6.3.3 余角和补角"));
        books.Add(n7a);

        var n7b = Book("rj2024-math-7b", "七下", "七年级", "数学", "人教版（2024）", "七下");
        n7b.Children.Add(Chapter(n7b, 7, "相交线与平行线",
            "7.1.1 两条直线相交", "7.1.2 两条直线垂直", "7.1.3 两条直线被第三条直线所截",
            "7.2.1 平行线的概念", "7.2.2 平行线的判定", "7.2.3 平行线的性质",
            "7.3 定义、命题、定理", "7.4 平移"));
        n7b.Children.Add(Chapter(n7b, 8, "实数", "8.1 平方根", "8.2 立方根", "8.3 实数及其简单运算"));
        n7b.Children.Add(Chapter(n7b, 9, "平面直角坐标系",
            "9.1.1 平面直角坐标系的概念", "9.1.2 用坐标描述简单几何图形",
            "9.2.1 用坐标表示地理位置", "9.2.2 用坐标表示平移"));
        n7b.Children.Add(Chapter(n7b, 10, "二元一次方程组",
            "10.1 二元一次方程组的概念", "10.2.1 代入消元法", "10.2.2 加减消元法",
            "10.3 实际问题与二元一次方程组", "10.4 三元一次方程组的解法"));
        n7b.Children.Add(Chapter(n7b, 11, "不等式与不等式组",
            "11.1.1 不等式及其解集", "11.1.2 不等式的性质", "11.2 一元一次不等式", "11.3 一元一次不等式组"));
        n7b.Children.Add(Chapter(n7b, 12, "数据的收集、整理与描述",
            "12.1.1 全面调查", "12.1.2 抽样调查",
            "12.2.1 扇形图、条形图和折线图", "12.2.2 直方图", "12.2.3 趋势图"));
        books.Add(n7b);

        var n8a = Book("rj2024-math-8a", "八上", "八年级", "数学", "人教版（2024）", "八上");
        n8a.Children.Add(Chapter(n8a, 13, "三角形",
            "13.1 三角形的概念", "13.2.1 三角形的边", "13.2.2 三角形的中线、角平分线、高",
            "13.3.1 三角形的内角", "13.3.2 三角形的外角"));
        n8a.Children.Add(Chapter(n8a, 14, "全等三角形",
            "14.1 全等三角形及其性质", "14.2 三角形全等的判定", "14.3 角的平分线"));
        n8a.Children.Add(Chapter(n8a, 15, "轴对称",
            "15.1.1 轴对称及其性质", "15.1.2 线段的垂直平分线", "15.2 画轴对称的图形",
            "15.3.1 等腰三角形", "15.3.2 等边三角形"));
        n8a.Children.Add(Chapter(n8a, 16, "整式的乘法",
            "16.1.1 同底数幂的乘法", "16.1.2 幂的乘方与积的乘方", "16.2 整式的乘法",
            "16.3.1 平方差公式", "16.3.2 完全平方公式"));
        n8a.Children.Add(Chapter(n8a, 17, "因式分解", "17.1 用提公因式法分解因式", "17.2 用公式法分解因式"));
        n8a.Children.Add(Chapter(n8a, 18, "分式",
            "18.1.1 从分数到分式", "18.1.2 分式的基本性质", "18.2 分式的乘法与除法",
            "18.3 分式的加法与减法", "18.4 整数指数幂", "18.5 分式方程"));
        books.Add(n8a);

        var n8b = Book("rj2024-math-8b", "八下", "八年级", "数学", "人教版（2024）", "八下");
        n8b.Children.Add(Chapter(n8b, 19, "二次根式",
            "19.1 二次根式及其性质", "19.2 二次根式的乘法与除法", "19.3 二次根式的加法与减法"));
        n8b.Children.Add(Chapter(n8b, 20, "勾股定理", "20.1 勾股定理及其应用", "20.2 勾股定理的逆定理及其应用"));
        n8b.Children.Add(Chapter(n8b, 21, "四边形", "21.1 四边形及多边形", "21.2 平行四边形", "21.3 特殊的平行四边形"));
        n8b.Children.Add(Chapter(n8b, 22, "函数", "22.1 函数的概念", "22.2 函数的表示"));
        n8b.Children.Add(Chapter(n8b, 23, "一次函数",
            "23.1 一次函数的概念", "23.2 一次函数的图象和性质", "23.3 一次函数与方程（组）、不等式",
            "23.4 实际问题与一次函数"));
        n8b.Children.Add(Chapter(n8b, 24, "数据的分析",
            "24.1 数据的集中趋势", "24.2 数据的离散程度", "24.3 数据的四分位数", "24.4 数据的分组"));
        books.Add(n8b);

        var n9a = Book("rj2024-math-9a", "九上", "九年级", "数学", "人教版（2024）", "九上");
        n9a.Children.Add(Chapter(n9a, 25, "一元二次方程",
            "25.1 一元二次方程的概念", "25.2 降次——解一元二次方程", "25.3 实际问题与一元二次方程"));
        n9a.Children.Add(Chapter(n9a, 26, "二次函数",
            "26.1 二次函数的概念", "26.2 二次函数的图象和性质", "26.3 二次函数与一元二次方程", "26.4 实际问题与二次函数"));
        n9a.Children.Add(Chapter(n9a, 27, "反比例函数",
            "27.1 反比例函数的概念", "27.2 反比例函数的图象和性质", "27.3 实际问题与反比例函数"));
        n9a.Children.Add(Chapter(n9a, 28, "旋转", "28.1 图形的旋转", "28.2 中心对称"));
        n9a.Children.Add(Chapter(n9a, 29, "圆", "29.1 圆的有关概念", "29.2 圆的有关性质", "29.3 弧长和扇形面积"));
        n9a.Children.Add(Chapter(n9a, 30, "直线与圆的位置关系",
            "30.1 直线与圆", "30.2 三角形的内切圆", "30.3 正多边形与圆"));
        books.Add(n9a);

        // ---------- 人教版（2024 新教材）· 初中英语：七上～九上 ----------
        // 九下新教材 2027 年春启用，暂未收录；需要时切到「人教版」旧目录。
        var ne7a = Book("rj2024-eng-7a", "七上", "七年级", "英语", "人教版（2024）", "七上");
        ne7a.Children.Add(NewNode(ne7a, "rj2024-eng-7a-s1", "七上·Starter Unit 1 Hello!"));
        ne7a.Children.Add(NewNode(ne7a, "rj2024-eng-7a-s2", "七上·Starter Unit 2 Keep Tidy!"));
        ne7a.Children.Add(NewNode(ne7a, "rj2024-eng-7a-s3", "七上·Starter Unit 3 Welcome!"));
        ne7a.Children.Add(EnglishUnit(ne7a, 1, "You and Me"));
        ne7a.Children.Add(EnglishUnit(ne7a, 2, "We're Family!"));
        ne7a.Children.Add(EnglishUnit(ne7a, 3, "My School"));
        ne7a.Children.Add(EnglishUnit(ne7a, 4, "My Favourite Subject"));
        ne7a.Children.Add(EnglishUnit(ne7a, 5, "Fun Clubs"));
        ne7a.Children.Add(EnglishUnit(ne7a, 6, "A Day in the Life"));
        ne7a.Children.Add(EnglishUnit(ne7a, 7, "Happy Birthday!"));
        books.Add(ne7a);

        var ne7b = Book("rj2024-eng-7b", "七下", "七年级", "英语", "人教版（2024）", "七下");
        ne7b.Children.Add(EnglishUnit(ne7b, 1, "Animal Friends"));
        ne7b.Children.Add(EnglishUnit(ne7b, 2, "No Rules, No Order"));
        ne7b.Children.Add(EnglishUnit(ne7b, 3, "Keep Fit"));
        ne7b.Children.Add(EnglishUnit(ne7b, 4, "Eat Well"));
        ne7b.Children.Add(EnglishUnit(ne7b, 5, "Here and Now"));
        ne7b.Children.Add(EnglishUnit(ne7b, 6, "Rain or Shine"));
        ne7b.Children.Add(EnglishUnit(ne7b, 7, "A Day to Remember"));
        ne7b.Children.Add(EnglishUnit(ne7b, 8, "Once upon a Time"));
        books.Add(ne7b);

        var ne8a = Book("rj2024-eng-8a", "八上", "八年级", "英语", "人教版（2024）", "八上");
        ne8a.Children.Add(EnglishUnit(ne8a, 1, "Happy Holiday"));
        ne8a.Children.Add(EnglishUnit(ne8a, 2, "Home Sweet Home"));
        ne8a.Children.Add(EnglishUnit(ne8a, 3, "Same or Different?"));
        ne8a.Children.Add(EnglishUnit(ne8a, 4, "Amazing Plants and Animals"));
        ne8a.Children.Add(EnglishUnit(ne8a, 5, "What a Delicious Meal!"));
        ne8a.Children.Add(EnglishUnit(ne8a, 6, "Plan for Yourself"));
        ne8a.Children.Add(EnglishUnit(ne8a, 7, "When Tomorrow Comes"));
        ne8a.Children.Add(EnglishUnit(ne8a, 8, "Let's Communicate!"));
        books.Add(ne8a);

        var ne8b = Book("rj2024-eng-8b", "八下", "八年级", "英语", "人教版（2024）", "八下");
        ne8b.Children.Add(EnglishUnit(ne8b, 1, "Time to Relax"));
        ne8b.Children.Add(EnglishUnit(ne8b, 2, "Stay Healthy"));
        ne8b.Children.Add(EnglishUnit(ne8b, 3, "Growing Up"));
        ne8b.Children.Add(EnglishUnit(ne8b, 4, "The Wonders of Nature"));
        ne8b.Children.Add(EnglishUnit(ne8b, 5, "Nature's Temper"));
        ne8b.Children.Add(EnglishUnit(ne8b, 6, "Crossing Cultures"));
        ne8b.Children.Add(EnglishUnit(ne8b, 7, "A Good Read"));
        ne8b.Children.Add(EnglishUnit(ne8b, 8, "Making a Difference"));
        books.Add(ne8b);

        var ne9 = Book("rj2024-eng-9a", "九上", "九年级", "英语", "人教版（2024）", "九上");
        ne9.Children.Add(EnglishUnit(ne9, 1, "The Changing World"));
        ne9.Children.Add(EnglishUnit(ne9, 2, "Inspiring People"));
        ne9.Children.Add(EnglishUnit(ne9, 3, "Smart Learning"));
        ne9.Children.Add(EnglishUnit(ne9, 4, "Our Memory"));
        ne9.Children.Add(EnglishUnit(ne9, 5, "Power of Ideas"));
        ne9.Children.Add(EnglishUnit(ne9, 6, "Beyond Earth"));
        ne9.Children.Add(EnglishUnit(ne9, 7, "Feel the Rhythm"));
        ne9.Children.Add(EnglishUnit(ne9, 8, "More than a Game"));
        books.Add(ne9);

        // ---------- 人教版（2024 新教材）· 初中物理：八上 / 八下 / 九全 ----------
        var np8a = Book("rj2024-phy-8a", "八上", "八年级", "物理", "人教版（2024）", "八上");
        np8a.Children.Add(Chapter(np8a, 1, "机械运动",
            "第1节 长度和时间的测量", "第2节 运动的描述", "第3节 运动的快慢", "第4节 速度的测量"));
        np8a.Children.Add(Chapter(np8a, 2, "声现象",
            "第1节 声音的产生与传播", "第2节 声音的特性", "第3节 声的利用", "第4节 噪声的危害和控制",
            "第5节 跨学科实践：制作隔音房间模型"));
        np8a.Children.Add(Chapter(np8a, 3, "物态变化",
            "第1节 温度", "第2节 熔化和凝固", "第3节 汽化和液化", "第4节 升华和凝华",
            "第5节 跨学科实践：探索厨房中的物态变化问题"));
        np8a.Children.Add(Chapter(np8a, 4, "光现象",
            "第1节 光的直线传播", "第2节 光的反射", "第3节 平面镜成像", "第4节 光的折射", "第5节 光的色散"));
        np8a.Children.Add(Chapter(np8a, 5, "透镜及其应用",
            "第1节 透镜", "第2节 生活中的透镜", "第3节 凸透镜成像的规律", "第4节 眼睛和眼镜",
            "第5节 跨学科实践：制作望远镜"));
        np8a.Children.Add(Chapter(np8a, 6, "质量与密度",
            "第1节 质量", "第2节 密度", "第3节 测量液体和固体的密度", "第4节 密度的应用"));
        books.Add(np8a);

        var np8b = Book("rj2024-phy-8b", "八下", "八年级", "物理", "人教版（2024）", "八下");
        np8b.Children.Add(Chapter(np8b, 7, "力", "第1节 力", "第2节 弹力", "第3节 重力"));
        np8b.Children.Add(Chapter(np8b, 8, "运动和力",
            "第1节 牛顿第一定律", "第2节 二力平衡", "第3节 摩擦力", "第4节 同一直线上二力的合成"));
        np8b.Children.Add(Chapter(np8b, 9, "压强",
            "第1节 压强", "第2节 液体的压强", "第3节 大气压强",
            "第4节 跨学科实践：制作简易活塞式抽水机", "第5节 流体压强与流速的关系"));
        np8b.Children.Add(Chapter(np8b, 10, "浮力",
            "第1节 浮力", "第2节 阿基米德原理", "第3节 物体的浮沉条件及应用",
            "第4节 跨学科实践：制作微型密度计"));
        np8b.Children.Add(Chapter(np8b, 11, "功和机械能",
            "第1节 功", "第2节 功率", "第3节 动能和势能", "第4节 机械能及其转化"));
        np8b.Children.Add(Chapter(np8b, 12, "简单机械",
            "第1节 杠杆", "第2节 跨学科实践：制作简易杆秤", "第3节 滑轮", "第4节 机械效率"));
        books.Add(np8b);

        var np9 = Book("rj2024-phy-9", "九年级", "九年级", "物理", "人教版（2024）", "九年级");
        np9.Children.Add(Chapter(np9, 13, "内能",
            "第1节 热量 比热容", "第2节 分子动理论的初步知识", "第3节 内能"));
        np9.Children.Add(Chapter(np9, 14, "内能的利用",
            "第1节 能量的转化与守恒", "第2节 热机", "第3节 热机的效率", "第4节 跨学科实践：制作简易热机模型"));
        np9.Children.Add(Chapter(np9, 15, "电流和电路",
            "第1节 两种电荷", "第2节 电流和电路", "第3节 串联电路和并联电路",
            "第4节 电流的测量", "第5节 串、并联电路中电流的规律"));
        np9.Children.Add(Chapter(np9, 16, "电压 电阻",
            "第1节 电压", "第2节 串、并联电路中电压的规律", "第3节 电阻", "第4节 变阻器",
            "第5节 跨学科实践：制作简易调光台灯"));
        np9.Children.Add(Chapter(np9, 17, "欧姆定律",
            "第1节 电流与电压、电阻的关系", "第2节 欧姆定律", "第3节 电阻的测量",
            "第4节 欧姆定律在串、并联电路中的应用"));
        np9.Children.Add(Chapter(np9, 18, "电功率",
            "第1节 电能 电功", "第2节 电功率", "第3节 跨学科实践：为家庭节约用电提建议", "第4节 焦耳定律"));
        np9.Children.Add(Chapter(np9, 19, "生活用电",
            "第1节 安全用电", "第2节 家庭电路的基本组成", "第3节 跨学科实践：为家庭电路做设计"));
        np9.Children.Add(Chapter(np9, 20, "电与磁",
            "第1节 磁现象 磁场", "第2节 电生磁", "第3节 电磁铁 电磁继电器", "第4节 电动机",
            "第5节 跨学科实践：制作简易直流电动机", "第6节 磁生电"));
        np9.Children.Add(Chapter(np9, 21, "电磁波及其应用",
            "第1节 电磁波的海洋", "第2节 广播、电视和移动通信", "第3节 卫星通信和光纤通信"));
        np9.Children.Add(Chapter(np9, 22, "能源与可持续发展",
            "第1节 能源利用的现状和面临的挑战", "第2节 新能源的发展",
            "第3节 跨学科实践：为节约能源设计方案"));
        books.Add(np9);

        // ---------- 人教版（2024 新教材）· 初中化学：九上 / 九下 ----------
        var nc9a = Book("rj2024-chem-9a", "九上", "九年级", "化学", "人教版（2024）", "九上");
        var cu1 = Unit(nc9a, 1, "走进化学世界");
        Section(cu1, "课题1 物质的变化和性质");
        Section(cu1, "课题2 化学实验与科学探究");
        var cu2 = Unit(nc9a, 2, "空气和氧气");
        Section(cu2, "课题1 我们周围的空气");
        Section(cu2, "课题2 氧气");
        Section(cu2, "课题3 制取氧气");
        Section(cu2, "实验活动1 氧气的实验室制取与性质");
        Section(cu2, "跨学科实践活动1 微型空气质量“检测站”的组装与使用");
        var cu3 = Unit(nc9a, 3, "物质构成的奥秘");
        Section(cu3, "课题1 分子和原子");
        Section(cu3, "课题2 原子结构");
        Section(cu3, "课题3 元素");
        Section(cu3, "跨学科实践活动2 制作模型并展示科学家探索物质组成与结构的历程");
        var cu4 = Unit(nc9a, 4, "自然界的水");
        Section(cu4, "课题1 水资源及其利用");
        Section(cu4, "课题2 水的组成");
        Section(cu4, "课题3 物质组成的表示");
        Section(cu4, "实验活动2 水的组成及变化的探究");
        Section(cu4, "跨学科实践活动3 水质检测及自制净水器");
        var cu5 = Unit(nc9a, 5, "化学反应的定量关系");
        Section(cu5, "课题1 质量守恒定律");
        Section(cu5, "课题2 化学方程式");
        Section(cu5, "跨学科实践活动4 基于特定需求设计和制作简易供氧器");
        var cu6 = Unit(nc9a, 6, "碳和碳的氧化物");
        Section(cu6, "课题1 碳单质的多样性");
        Section(cu6, "课题2 碳的氧化物");
        Section(cu6, "课题3 二氧化碳的实验室制取");
        Section(cu6, "实验活动3 二氧化碳的实验室制取与性质");
        Section(cu6, "跨学科实践活动5 基于碳中和理念设计低碳行动方案");
        var cu7 = Unit(nc9a, 7, "能源的合理利用与开发");
        Section(cu7, "课题1 燃料的燃烧");
        Section(cu7, "课题2 化石能源的合理利用");
        Section(cu7, "实验活动4 燃烧条件的探究");
        Section(cu7, "跨学科实践活动6 调查家用燃料的变迁与合理使用");
        nc9a.Children.AddRange(new[] { cu1, cu2, cu3, cu4, cu5, cu6, cu7 });
        books.Add(nc9a);

        var nc9b = Book("rj2024-chem-9b", "九下", "九年级", "化学", "人教版（2024）", "九下");
        var cu8 = Unit(nc9b, 8, "金属和金属材料");
        Section(cu8, "课题1 金属材料");
        Section(cu8, "课题2 金属的化学性质");
        Section(cu8, "课题3 金属资源的利用和保护");
        Section(cu8, "实验活动5 常见金属的物理性质和化学性质");
        Section(cu8, "跨学科实践活动7 垃圾的分类与回收利用");
        var cu9 = Unit(nc9b, 9, "溶液");
        Section(cu9, "课题1 溶液及其应用");
        Section(cu9, "课题2 溶解度");
        Section(cu9, "课题3 溶质的质量分数");
        Section(cu9, "实验活动6 一定溶质质量分数的氯化钠溶液的配制");
        Section(cu9, "实验活动7 粗盐中难溶性杂质的去除");
        Section(cu9, "跨学科实践活动8 海洋资源的综合利用与制盐");
        var cu10 = Unit(nc9b, 10, "常见的酸、碱、盐");
        Section(cu10, "课题1 溶液的酸碱性");
        Section(cu10, "课题2 常见的酸和碱");
        Section(cu10, "课题3 常见的盐");
        Section(cu10, "实验活动8 常见酸、碱的化学性质");
        Section(cu10, "跨学科实践活动9 探究土壤酸碱性对植物生长的影响");
        var cu11 = Unit(nc9b, 11, "化学与社会");
        Section(cu11, "课题1 化学与人体健康");
        Section(cu11, "课题2 化学与可持续发展");
        Section(cu11, "跨学科实践活动10 调查我国航天科技领域中新型材料、新型能源的应用");
        nc9b.Children.AddRange(new[] { cu8, cu9, cu10, cu11 });
        books.Add(nc9b);

        // ---------- 统编版（2024）· 初中语文 ----------
        var yw7a = Book("rj2024-yw-7a", "七上", "七年级", "语文", "人教版（2024）", "七上");
        var yu1 = UnitIn(yw7a, 1, "");
        Section(yu1, "1 春");
        Section(yu1, "2 济南的冬天");
        Section(yu1, "3* 雨的四季");
        Section(yu1, "4 古代诗歌四首");
        var yu2 = UnitIn(yw7a, 2, "");
        Section(yu2, "5 秋天的怀念");
        Section(yu2, "6 散步");
        Section(yu2, "7* 散文诗二首");
        Section(yu2, "8 《世说新语》二则");
        var yu3 = UnitIn(yw7a, 3, "");
        Section(yu3, "9 从百草园到三味书屋");
        Section(yu3, "10 往事依依");
        Section(yu3, "11* 再塑生命的人");
        Section(yu3, "12 《论语》十二章");
        var yu4 = UnitIn(yw7a, 4, "");
        Section(yu4, "13 纪念白求恩");
        Section(yu4, "14 回忆我的母亲");
        Section(yu4, "15* 梅岭三章");
        Section(yu4, "16 诫子书");
        var yu5 = UnitIn(yw7a, 5, "活动·探究");
        Section(yu5, "17 猫");
        Section(yu5, "18 我的白鸽");
        Section(yu5, "19 大雁归来");
        Section(yu5, "20 狼");
        var yu6 = UnitIn(yw7a, 6, "");
        Section(yu6, "21 小圣施威降大圣");
        Section(yu6, "22 皇帝的新装");
        Section(yu6, "23* 女娲造人");
        Section(yu6, "24 寓言四则");
        books.Add(yw7a);

        var yw7b = Book("rj2024-yw-7b", "七下", "七年级", "语文", "人教版（2024）", "七下");
        var yv1 = UnitIn(yw7b, 1, "");
        Section(yv1, "1 邓稼先");
        Section(yv1, "2 说和做——记闻一多先生言行片段");
        Section(yv1, "3* 列夫·托尔斯泰");
        Section(yv1, "4 孙权劝学");
        var yv2 = UnitIn(yw7b, 2, "");
        Section(yv2, "5 黄河颂");
        Section(yv2, "6 老山界");
        Section(yv2, "7 谁是最可爱的人");
        Section(yv2, "8* 土地的誓言");
        Section(yv2, "9 木兰诗");
        var yv3 = UnitIn(yw7b, 3, "");
        Section(yv3, "10 阿长与《山海经》");
        Section(yv3, "11 山地回忆");
        Section(yv3, "12* 台阶");
        Section(yv3, "13 卖油翁");
        var yv4 = UnitIn(yw7b, 4, "");
        Section(yv4, "14 驿路梨花");
        Section(yv4, "15 青春之光");
        Section(yv4, "16* 有为有不为");
        Section(yv4, "17 短文两篇");
        var yv5 = UnitIn(yw7b, 5, "");
        Section(yv5, "18 井冈翠竹");
        Section(yv5, "19 紫藤萝瀑布");
        Section(yv5, "20* 外国诗二首");
        Section(yv5, "21 古代诗歌五首");
        var yv6 = UnitIn(yw7b, 6, "活动·探究");
        Section(yv6, "22 太空一日");
        Section(yv6, "23 “蛟龙”探海");
        Section(yv6, "24 带上她的眼睛");
        Section(yv6, "25 活板");
        books.Add(yw7b);

        var yw8a = Book("rj2024-yw-8a", "八上", "八年级", "语文", "人教版（2024）", "八上");
        var yw1 = UnitIn(yw8a, 1, "活动·探究");
        Section(yw1, "1 消息二则");
        Section(yw1, "2 中国人首次进入自己的空间站");
        Section(yw1, "3 首届诺贝尔奖颁发");
        Section(yw1, "4 “飞天”凌空——跳水姑娘吕伟夺魁记");
        Section(yw1, "5 一着惊海天——目击我国航母舰载战斗机首架次成功着舰");
        Section(yw1, "6 国行公祭，为佑世界和平");
        var yw2 = UnitIn(yw8a, 2, "");
        Section(yw2, "7 藤野先生");
        Section(yw2, "8 回忆鲁迅先生（节选）");
        Section(yw2, "9* 天上有颗“南仁东星”");
        Section(yw2, "10* 美丽的颜色");
        var yw3 = UnitIn(yw8a, 3, "");
        Section(yw3, "11 三峡");
        Section(yw3, "12 短文二篇");
        Section(yw3, "13* 与朱元思书");
        Section(yw3, "14 唐诗五首");
        var yw4 = UnitIn(yw8a, 4, "");
        Section(yw4, "15 背影");
        Section(yw4, "16 白杨礼赞");
        Section(yw4, "17* 散文二篇");
        Section(yw4, "18* 昆明的雨");
        var yw5 = UnitIn(yw8a, 5, "");
        Section(yw5, "19 中国石拱桥");
        Section(yw5, "20 苏州园林");
        Section(yw5, "21* 人民英雄永垂不朽——瞻仰首都人民英雄纪念碑");
        Section(yw5, "22* 梦回繁华");
        var yw6 = UnitIn(yw8a, 6, "");
        Section(yw6, "23 《孟子》三章");
        Section(yw6, "24 愚公移山");
        Section(yw6, "25* 周亚夫军细柳");
        Section(yw6, "26 诗词五首");
        books.Add(yw8a);

        var yw8b = Book("rj2024-yw-8b", "八下", "八年级", "语文", "人教版（2024）", "八下");
        var yx1 = UnitIn(yw8b, 1, "");
        Section(yx1, "1 社戏");
        Section(yx1, "2 回延安");
        Section(yx1, "3* 安塞腰鼓");
        Section(yx1, "4* 灯笼");
        var yx2 = UnitIn(yw8b, 2, "");
        Section(yx2, "5 大自然的语言");
        Section(yx2, "6 阿西莫夫短文两篇");
        Section(yx2, "7* 月亮是从哪里来的");
        Section(yx2, "8* 时间的脚印");
        var yx3 = UnitIn(yw8b, 3, "");
        Section(yx3, "9 桃花源记");
        Section(yx3, "10 小石潭记");
        Section(yx3, "11* 核舟记");
        Section(yx3, "12 《诗经》二首");
        var yx4 = UnitIn(yw8b, 4, "活动·探究");
        Section(yx4, "13 最后一次讲演");
        Section(yx4, "14 敬业与乐业");
        Section(yx4, "15 应有格物致知精神");
        Section(yx4, "16 我一生中的重要抉择");
        var yx5 = UnitIn(yw8b, 5, "");
        Section(yx5, "17 壶口瀑布");
        Section(yx5, "18 在长江源头各拉丹冬");
        Section(yx5, "19* 登勃朗峰");
        Section(yx5, "20* 一滴水经过丽江");
        var yx6 = UnitIn(yw8b, 6, "");
        Section(yx6, "21 《庄子》二则");
        Section(yx6, "22 《礼记》二则");
        Section(yx6, "23* 马说");
        Section(yx6, "24 唐诗三首");
        books.Add(yw8b);

        var yw9a = Book("rj2024-yw-9a", "九上", "九年级", "语文", "人教版（2024）", "九上");
        var yz1 = UnitIn(yw9a, 1, "活动·探究");
        Section(yz1, "1 沁园春·雪");
        Section(yz1, "2 周总理，你在哪里");
        Section(yz1, "3 我爱这土地");
        Section(yz1, "4 乡愁");
        Section(yz1, "5 你是人间的四月天——一句爱的赞颂");
        Section(yz1, "6 我看");
        var yz2 = UnitIn(yw9a, 2, "");
        Section(yz2, "7 培养德智体美劳全面发展的社会主义建设者和接班人");
        Section(yz2, "8 中国人失掉自信力了吗");
        Section(yz2, "9* 谈骨气");
        Section(yz2, "10* 创造宣言");
        var yz3 = UnitIn(yw9a, 3, "");
        Section(yz3, "11 岳阳楼记");
        Section(yz3, "12 醉翁亭记");
        Section(yz3, "13* 湖心亭看雪");
        Section(yz3, "14 诗词三首");
        var yz4 = UnitIn(yw9a, 4, "");
        Section(yz4, "15 故乡");
        Section(yz4, "16 我的叔叔于勒");
        Section(yz4, "17* 孤独之旅");
        Section(yz4, "18* 蒲柳人家（节选）");
        var yz5 = UnitIn(yw9a, 5, "");
        Section(yz5, "19 想和做");
        Section(yz5, "20 怀疑与学问");
        Section(yz5, "21* 就英法联军远征中国致巴特勒上尉的信");
        Section(yz5, "22* 精神的三间小屋");
        var yz6 = UnitIn(yw9a, 6, "");
        Section(yz6, "23 曹刿论战");
        Section(yz6, "24* 邹忌讽齐王纳谏");
        Section(yz6, "25* 陈涉世家");
        Section(yz6, "26 出师表");
        Section(yz6, "27 诗词曲五首");
        books.Add(yw9a);

        // 九下：新教材 2027 年春启用，暂时按单元
        {
            var b = Book("rj2024-yw-9b", "九下", "九年级", "语文", "人教版（2024）", "九下");
            for (var u = 1; u <= 6; u++)
                b.Children.Add(Unit(b, u, ""));
            books.Add(b);
        }

        // ---------- 统编版（2024）· 初中道德与法治 ----------
        var df7a = Book("rj2024-df-7a", "七上", "七年级", "道德与法治", "人教版（2024）", "七上");
        var du1 = UnitIn(df7a, 1, "少年有梦");
        Section(du1, "第一课 开启初中生活");
        Section(du1, "第二课 正确认识自我");
        Section(du1, "第三课 梦想始于当下");
        var du2 = UnitIn(df7a, 2, "成长的时空");
        Section(du2, "第四课 幸福和睦的家庭");
        Section(du2, "第五课 和谐的师生关系");
        Section(du2, "第六课 友谊之树常青");
        Section(du2, "第七课 在集体中成长");
        var du3 = UnitIn(df7a, 3, "珍爱我们的生命");
        Section(du3, "第八课 生命可贵");
        Section(du3, "第九课 守护生命安全");
        Section(du3, "第十课 保持身心健康");
        var du4 = UnitIn(df7a, 4, "追求美好人生");
        Section(du4, "第十一课 确立人生目标");
        Section(du4, "第十二课 端正人生态度");
        Section(du4, "第十三课 实现人生价值");
        books.Add(df7a);

        var df7b = Book("rj2024-df-7b", "七下", "七年级", "道德与法治", "人教版（2024）", "七下");
        var dv1 = UnitIn(df7b, 1, "珍惜青春时光");
        Section(dv1, "第一课 青春正当时");
        Section(dv1, "第二课 做情绪情感的主人");
        var dv2 = UnitIn(df7b, 2, "焕发青春活力");
        Section(dv2, "第三课 人贵自尊");
        Section(dv2, "第四课 自信给人力量");
        Section(dv2, "第五课 人生当自强");
        var dv3 = UnitIn(df7b, 3, "传承中华优秀传统文化");
        Section(dv3, "第六课 传承核心思想理念");
        Section(dv3, "第七课 弘扬中华人文精神");
        Section(dv3, "第八课 践行中华传统美德");
        var dv4 = UnitIn(df7b, 4, "生活在法治社会");
        Section(dv4, "第九课 法律为我们护航");
        Section(dv4, "第十课 走近民法典");
        Section(dv4, "第十一课 远离违法犯罪");
        books.Add(df7b);

        var df8a = Book("rj2024-df-8a", "八上", "八年级", "道德与法治", "人教版（2024）", "八上");
        var dw1 = UnitIn(df8a, 1, "走进社会生活");
        Section(dw1, "第一课 丰富的社会生活");
        Section(dw1, "第二课 在社会中健康成长");
        Section(dw1, "第三课 共建网络美好家园");
        var dw2 = UnitIn(df8a, 2, "维护社会秩序");
        Section(dw2, "第四课 遵守社会规则");
        Section(dw2, "第五课 社会生活讲道德");
        Section(dw2, "第六课 提升法治素养");
        var dw3 = UnitIn(df8a, 3, "勇担社会责任");
        Section(dw3, "第七课 追求自由平等");
        Section(dw3, "第八课 维护公平正义");
        Section(dw3, "第九课 积极奉献社会");
        var dw4 = UnitIn(df8a, 4, "维护国家利益");
        Section(dw4, "第十课 国家利益至上");
        Section(dw4, "第十一课 军强才能国安");
        Section(dw4, "第十二课 树立总体国家安全观");
        books.Add(df8a);

        var df8b = Book("rj2024-df-8b", "八下", "八年级", "道德与法治", "人教版（2024）", "八下");
        var dx1 = UnitIn(df8b, 1, "坚持宪法至上");
        Section(dx1, "第一课 治国安邦的总章程");
        Section(dx1, "第二课 维护宪法权威");
        var dx2 = UnitIn(df8b, 2, "理解权利义务");
        Section(dx2, "第三课 公民的基本权利和义务");
        Section(dx2, "第四课 依法行使权利和履行义务");
        var dx3 = UnitIn(df8b, 3, "认识国家制度");
        Section(dx3, "第五课 我国的政治制度");
        Section(dx3, "第六课 我国的基本经济制度");
        var dx4 = UnitIn(df8b, 4, "走近国家机构");
        Section(dx4, "第七课 国家权力机关");
        Section(dx4, "第八课 中华人民共和国主席");
        Section(dx4, "第九课 国家行政机关");
        Section(dx4, "第十课 中央军事委员会");
        Section(dx4, "第十一课 国家监察机关");
        Section(dx4, "第十二课 国家司法机关");
        var dx5 = UnitIn(df8b, 5, "建设法治中国");
        Section(dx5, "第十三课 坚持全面依法治国");
        Section(dx5, "第十四课 以法治推进国家治理现代化");
        books.Add(df8b);

        var df9a = Book("rj2024-df-9a", "九上", "九年级", "道德与法治", "人教版（2024）", "九上");
        var dy1 = UnitIn(df9a, 1, "坚持党的全面领导");
        Section(dy1, "第一课 百年大党风华正茂");
        Section(dy1, "第二课 坚持以人民为中心");
        Section(dy1, "第三课 党是领导一切的");
        var dy2 = UnitIn(df9a, 2, "进入新时代");
        Section(dy2, "第四课 新的历史方位");
        Section(dy2, "第五课 新时代的思想旗帜");
        Section(dy2, "第六课 中国腾飞谱新篇");
        var dy3 = UnitIn(df9a, 3, "奋进新征程");
        Section(dy3, "第七课 擘画宏伟蓝图");
        Section(dy3, "第八课 推动高质量发展");
        var dy4 = UnitIn(df9a, 4, "共圆中国梦");
        Section(dy4, "第九课 凝聚团结伟力");
        Section(dy4, "第十课 实现伟大梦想");
        books.Add(df9a);

        // ---------- 统编版（2024）· 初中历史 ----------
        var ls7a = Book("rj2024-ls-7a", "七上", "七年级", "历史", "人教版（2024）", "七上");
        var lu1 = UnitIn(ls7a, 1, "史前时期：原始社会与中华文明的起源");
        Section(lu1, "第1课 远古时期的人类活动");
        Section(lu1, "第2课 原始农业与史前社会");
        Section(lu1, "第3课 中华文明的起源");
        var lu2 = UnitIn(ls7a, 2, "夏商周时期：奴隶制王朝的更替和向封建社会的过渡");
        Section(lu2, "第4课 夏商西周王朝的更替");
        Section(lu2, "第5课 动荡变化中的春秋时期");
        Section(lu2, "第6课 战国时期的社会变革");
        Section(lu2, "第7课 百家争鸣");
        Section(lu2, "第8课 夏商周时期的科技与文化");
        var lu3 = UnitIn(ls7a, 3, "秦汉时期：统一多民族封建国家的建立和巩固");
        Section(lu3, "第9课 秦统一中国");
        Section(lu3, "第10课 秦末农民大起义");
        Section(lu3, "第11课 西汉建立和“文景之治”");
        Section(lu3, "第12课 大一统王朝的巩固");
        Section(lu3, "第13课 东汉的兴衰");
        Section(lu3, "第14课 丝绸之路的开通与经营西域");
        Section(lu3, "第15课 秦汉时期的科技与文化");
        var lu4 = UnitIn(ls7a, 4, "三国两晋南北朝时期：政权分立与民族交融");
        Section(lu4, "第16课 三国鼎立");
        Section(lu4, "第17课 西晋的短暂统一和北方各族的内迁");
        Section(lu4, "第18课 东晋南朝政治和江南地区开发");
        Section(lu4, "第19课 北朝政治和北方民族大交融");
        Section(lu4, "第20课 三国两晋南北朝时期的科技与文化");
        Section(lu4, "第21课 活动课 从考古发现看中华文明的起源");
        books.Add(ls7a);

        var ls7b = Book("rj2024-ls-7b", "七下", "七年级", "历史", "人教版（2024）", "七下");
        var lv1 = UnitIn(ls7b, 1, "隋唐时期：繁荣与开放的时代");
        Section(lv1, "第1课 隋朝统一与灭亡");
        Section(lv1, "第2课 唐朝建立与“贞观之治”");
        Section(lv1, "第3课 “开元盛世”");
        Section(lv1, "第4课 安史之乱与唐朝衰亡");
        Section(lv1, "第5课 隋唐时期的民族交往与交融");
        Section(lv1, "第6课 隋唐时期的中外文化交流");
        Section(lv1, "第7课 隋唐时期的科技与文化");
        var lv2 = UnitIn(ls7b, 2, "辽宋夏金元时期：民族关系发展和社会变化");
        Section(lv2, "第8课 北宋的政治");
        Section(lv2, "第9课 辽、西夏与北宋并立");
        Section(lv2, "第10课 金与南宋对峙");
        Section(lv2, "第11课 元朝的建立与统一");
        Section(lv2, "第12课 辽宋夏金元时期经济的繁荣");
        Section(lv2, "第13课 辽宋夏金元时期的对外交流");
        Section(lv2, "第14课 辽宋夏金元时期的科技与文化");
        var lv3 = UnitIn(ls7b, 3, "明清时期（至鸦片战争前）：统一多民族封建国家的巩固与发展");
        Section(lv3, "第15课 明朝的统治");
        Section(lv3, "第16课 明朝的对外关系");
        Section(lv3, "第17课 明朝的灭亡和清朝的建立");
        Section(lv3, "第18课 清朝的边疆治理");
        Section(lv3, "第19课 清朝君主专制的强化");
        Section(lv3, "第20课 明清时期社会经济的发展");
        Section(lv3, "第21课 明清时期的科技与文化");
        Section(lv3, "第22课 活动课 我国传统节日的起源与传承");
        books.Add(ls7b);

        var ls8a = Book("rj2024-ls-8a", "八上", "八年级", "历史", "人教版（2024）", "八上");
        var lw1 = UnitIn(ls8a, 1, "中国开始沦为半殖民地半封建社会");
        Section(lw1, "第1课 鸦片战争");
        Section(lw1, "第2课 第二次鸦片战争");
        Section(lw1, "第3课 太平天国运动");
        var lw2 = UnitIn(ls8a, 2, "早期现代化的初步探索和民族危机加剧");
        Section(lw2, "第4课 洋务运动和边疆危机");
        Section(lw2, "第5课 甲午中日战争与列强瓜分中国狂潮");
        Section(lw2, "第6课 戊戌变法");
        Section(lw2, "第7课 义和团运动和八国联军侵华");
        var lw3 = UnitIn(ls8a, 3, "资产阶级民主革命与中华民国的建立");
        Section(lw3, "第8课 中国同盟会");
        Section(lw3, "第9课 辛亥革命");
        Section(lw3, "第10课 帝制复辟与军阀割据");
        var lw4 = UnitIn(ls8a, 4, "新民主主义革命的兴起");
        Section(lw4, "第11课 五四运动");
        Section(lw4, "第12课 中国共产党诞生");
        var lw5 = UnitIn(ls8a, 5, "从国共合作到农村革命根据地的建立");
        Section(lw5, "第13课 国共合作与北伐战争");
        Section(lw5, "第14课 毛泽东开辟井冈山道路");
        Section(lw5, "第15课 中国工农红军长征与遵义会议");
        var lw6 = UnitIn(ls8a, 6, "中华民族的抗日战争");
        Section(lw6, "第16课 从九一八事变到西安事变");
        Section(lw6, "第17课 七七事变与全民族抗战");
        Section(lw6, "第18课 全民族抗战中的正面战场和敌后战场");
        Section(lw6, "第19课 抗日战争的胜利");
        var lw7 = UnitIn(ls8a, 7, "人民解放战争");
        Section(lw7, "第20课 国民党挑起内战");
        Section(lw7, "第21课 人民解放战争的胜利");
        Section(lw7, "第22课 活动课 探寻红色文化的历史基因");
        books.Add(ls8a);

        var ls8b = Book("rj2024-ls-8b", "八下", "八年级", "历史", "人教版（2024）", "八下");
        var lx1 = UnitIn(ls8b, 1, "中华人民共和国成立和社会主义制度建立");
        Section(lx1, "第1课 中华人民共和国成立");
        Section(lx1, "第2课 巩固人民民主政权");
        Section(lx1, "第3课 社会主义制度建立");
        Section(lx1, "第4课 独立自主的和平外交");
        var lx2 = UnitIn(ls8b, 2, "社会主义建设道路的探索");
        Section(lx2, "第5课 艰辛探索与曲折发展");
        Section(lx2, "第6课 社会主义建设的巨大成就和先锋模范");
        Section(lx2, "第7课 国防现代化起步和外交工作新突破");
        var lx3 = UnitIn(ls8b, 3, "改革开放与中国特色社会主义的开创");
        Section(lx3, "第8课 伟大的历史转折");
        Section(lx3, "第9课 改革开放的起步");
        Section(lx3, "第10课 改革开放和社会主义现代化建设的全面展开");
        Section(lx3, "第11课 社会主义初级阶段基本路线");
        var lx4 = UnitIn(ls8b, 4, "中国特色社会主义迈向21世纪");
        Section(lx4, "第12课 加快改革开放和社会主义现代化建设步伐");
        Section(lx4, "第13课 中国特色社会主义事业取得新成就");
        Section(lx4, "第14课 国防和外交工作新局面");
        var lx5 = UnitIn(ls8b, 5, "在新形势下坚持和发展中国特色社会主义");
        Section(lx5, "第15课 开始全面建设小康社会");
        Section(lx5, "第16课 夺取全面建设小康社会新胜利");
        Section(lx5, "第17课 推进国防军队建设和外交工作");
        var lx6 = UnitIn(ls8b, 6, "中国特色社会主义进入新时代");
        Section(lx6, "第18课 擘画中国梦宏伟蓝图");
        Section(lx6, "第19课 决胜全面建成小康社会");
        Section(lx6, "第20课 维护国家安全和推进祖国统一");
        Section(lx6, "第21课 构建人类命运共同体与中国特色大国外交");
        var lx7 = UnitIn(ls8b, 7, "全面建设社会主义现代化国家");
        Section(lx7, "第22课 实现第一个百年奋斗目标");
        Section(lx7, "第23课 开启全面建设社会主义现代化国家新征程");
        Section(lx7, "第24课 活动课 新时代社会生活的巨大变化");
        books.Add(ls8b);

        var ls9a = Book("rj2024-ls-9a", "九上", "九年级", "历史", "人教版（2024）", "九上");
        var ly1 = UnitIn(ls9a, 1, "文明的产生和古代亚非文明");
        Section(ly1, "第1课 从原始社会到奴隶社会");
        Section(ly1, "第2课 古代两河流域");
        Section(ly1, "第3课 古代埃及");
        Section(ly1, "第4课 古代印度");
        var ly2 = UnitIn(ls9a, 2, "古代欧洲文明");
        Section(ly2, "第5课 古代希腊");
        Section(ly2, "第6课 古代罗马");
        var ly3 = UnitIn(ls9a, 3, "封建时代的欧洲");
        Section(ly3, "第7课 法兰克王国和西欧封建制度");
        Section(ly3, "第8课 西欧的城市和大学");
        Section(ly3, "第9课 拜占庭帝国");
        var ly4 = UnitIn(ls9a, 4, "中古时期的亚洲、非洲和美洲");
        Section(ly4, "第10课 封建时代的日本");
        Section(ly4, "第11课 阿拉伯帝国");
        Section(ly4, "第12课 中古时期的非洲和美洲");
        var ly5 = UnitIn(ls9a, 5, "走向近代");
        Section(ly5, "第13课 西欧经济社会发展与文艺复兴运动");
        Section(ly5, "第14课 探寻新航路");
        Section(ly5, "第15课 早期殖民掠夺");
        var ly6 = UnitIn(ls9a, 6, "资本主义制度的初步确立");
        Section(ly6, "第16课 英国资产阶级革命");
        Section(ly6, "第17课 美国的独立");
        Section(ly6, "第18课 法国大革命和拿破仑帝国");
        var ly7 = UnitIn(ls9a, 7, "第一次工业革命和马克思主义的诞生");
        Section(ly7, "第19课 第一次工业革命");
        Section(ly7, "第20课 马克思主义的诞生");
        Section(ly7, "第21课 第一国际和巴黎公社");
        Section(ly7, "第22课 活动课 唱响“国际歌”");
        books.Add(ls9a);

        // ---------- 人教版（2024）· 初中地理 ----------
        var dl7a = Book("rj2024-dl-7a", "七上", "七年级", "地理", "人教版（2024）", "七上");
        dl7a.Children.Add(Chapter(dl7a, 1, "地球", "地球的宇宙环境", "地球与地球仪", "地球的运动"));
        dl7a.Children.Add(Chapter(dl7a, 2, "地图", "地图的阅读", "地形图的判读", "地图的选择和应用"));
        dl7a.Children.Add(Chapter(dl7a, 3, "陆地和海洋", "大洲和大洋", "世界的地形", "海陆的变迁"));
        dl7a.Children.Add(Chapter(dl7a, 4, "天气与气候", "多变的天气", "气温的变化与分布", "降水的变化与分布", "世界的气候"));
        dl7a.Children.Add(Chapter(dl7a, 5, "居民与文化", "人口与人种", "城镇与乡村", "多样的文化"));
        dl7a.Children.Add(Chapter(dl7a, 6, "发展与合作"));
        books.Add(dl7a);

        var dl7b = Book("rj2024-dl-7b", "七下", "七年级", "地理", "人教版（2024）", "七下");
        dl7b.Children.Add(Chapter(dl7b, 7, "我们生活的大洲——亚洲", "自然环境", "人文环境"));
        dl7b.Children.Add(Chapter(dl7b, 8, "我们邻近的地区和国家", "日本", "东南亚", "印度", "俄罗斯"));
        dl7b.Children.Add(Chapter(dl7b, 9, "东半球其他的地区和国家", "西亚", "欧洲西部", "撒哈拉以南非洲", "澳大利亚"));
        dl7b.Children.Add(Chapter(dl7b, 10, "西半球的国家", "美国", "巴西"));
        dl7b.Children.Add(Chapter(dl7b, 11, "极地地区"));
        books.Add(dl7b);

        var dl8a = Book("rj2024-dl-8a", "八上", "八年级", "地理", "人教版（2024）", "八上");
        dl8a.Children.Add(Chapter(dl8a, 1, "从世界看中国", "疆域", "人口", "民族"));
        dl8a.Children.Add(Chapter(dl8a, 2, "中国的自然环境", "地形", "气候", "河流与湖泊"));
        dl8a.Children.Add(Chapter(dl8a, 3, "中国的自然资源", "土地资源", "水资源", "矿产资源", "海洋资源"));
        dl8a.Children.Add(Chapter(dl8a, 4, "中国的经济发展", "农业", "工业", "交通运输"));
        dl8a.Children.Add(Chapter(dl8a, 5, "建设美丽中国", "自然灾害与防灾减灾", "环境保护与发展"));
        books.Add(dl8a);

        var dl8b = Book("rj2024-dl-8b", "八下", "八年级", "地理", "人教版（2024）", "八下");
        dl8b.Children.Add(Chapter(dl8b, 6, "中国的地理差异"));
        dl8b.Children.Add(Chapter(dl8b, 7, "北方地区",
            "自然特征与农业", "“白山黑水”——东北三省", "世界最大的黄土堆积区——黄土高原", "祖国的首都——北京"));
        dl8b.Children.Add(Chapter(dl8b, 8, "南方地区",
            "自然特征与农业", "“鱼米之乡”——长江三角洲地区", "特别行政区——香港和澳门", "祖国的神圣领土——台湾省"));
        dl8b.Children.Add(Chapter(dl8b, 9, "西北地区", "自然特征与农业", "干旱的宝地——塔里木盆地"));
        dl8b.Children.Add(Chapter(dl8b, 10, "青藏地区", "自然特征与农业", "“中华水塔”——三江源地区"));
        dl8b.Children.Add(Chapter(dl8b, 11, "奋进中的中国"));
        books.Add(dl8b);

        // ---------- 人教版（2024）· 初中生物 ----------
        var sw7a = Book("rj2024-sw-7a", "七上", "七年级", "生物", "人教版（2024）", "七上");
        ChapterIn(sw7a, "c1", "第一单元·第一章 认识生物", "观察周边环境中的生物", "生物的特征");
        ChapterIn(sw7a, "c2", "第一单元·第二章 认识细胞",
            "学习使用显微镜", "植物细胞", "动物细胞", "细胞的生活");
        ChapterIn(sw7a, "c3", "第一单元·第三章 从细胞到生物体",
            "细胞通过分裂产生新细胞", "动物体的结构层次", "植物体的结构层次", "单细胞生物");
        ChapterIn(sw7a, "c4", "第二单元·第一章 藻类与植物的类群", "藻类、苔藓植物和蕨类植物", "种子植物");
        ChapterIn(sw7a, "c5", "第二单元·第二章 动物的类群",
            "无脊椎动物", "脊椎动物——鱼", "脊椎动物——两栖动物和爬行动物", "脊椎动物——鸟和哺乳动物");
        ChapterIn(sw7a, "c6", "第二单元·第三章 微生物", "微生物的分布", "细菌", "真菌", "病毒");
        ChapterIn(sw7a, "c7", "第二单元·第四章 生物分类的方法", "尝试对生物进行分类", "从种到界");
        books.Add(sw7a);

        var sw7b = Book("rj2024-sw-7b", "七下", "七年级", "生物", "人教版（2024）", "七下");
        ChapterIn(sw7b, "c1", "第三单元·第一章 被子植物的一生", "种子的萌发", "植株的生长", "开花和结果");
        ChapterIn(sw7b, "c2", "第三单元·第二章 植物体内的物质与能量变化",
            "水的利用与散失", "光合作用", "呼吸作用", "植物在自然界中的作用");
        ChapterIn(sw7b, "c3", "第四单元·第一章 人的生殖和发育", "人的生殖", "青春期");
        ChapterIn(sw7b, "c4", "第四单元·第二章 人体的营养", "食物中的营养物质", "消化和吸收", "合理营养与食品安全");
        ChapterIn(sw7b, "c5", "第四单元·第三章 人体的呼吸", "呼吸道对空气的处理", "发生在肺内的气体交换");
        ChapterIn(sw7b, "c6", "第四单元·第四章 人体内物质的运输",
            "流动的组织——血液", "血流的管道——血管", "输送血液的泵——心脏");
        ChapterIn(sw7b, "c7", "第四单元·第五章 人体内废物的排出");
        books.Add(sw7b);

        var sw8a = Book("rj2024-sw-8a", "八上", "八年级", "生物", "人教版（2024）", "八上");
        ChapterIn(sw8a, "c1", "第四单元·第一章 人体生命活动的调节",
            "人体对外界环境的感知", "神经调节", "神经系统支配下的运动", "激素调节");
        ChapterIn(sw8a, "c2", "第四单元·第二章 健康地生活",
            "传染病及其预防", "免疫与免疫规划", "用药与急救", "选择健康的生活方式");
        ChapterIn(sw8a, "c3", "第五单元·第一章 生态系统",
            "生物与环境的相互作用", "生态系统的结构和功能", "生物圈");
        ChapterIn(sw8a, "c4", "第五单元·第二章 生态安全", "分析人类活动对生态环境的影响", "维护生态安全");
        books.Add(sw8a);

        // ---------- 人教版（2019）· 高中数学（人教 A 版） ----------
        var hmb1 = Book("rj2019-math-bx1", "必修第一册", "高一", "数学", "人教版（2019）", "必修第一册");
        hmb1.Children.Add(Chapter(hmb1, 1, "集合与常用逻辑用语",
            "1.1 集合的概念", "1.2 集合间的基本关系", "1.3 集合的基本运算",
            "1.4 充分条件与必要条件", "1.5 全称量词与存在量词"));
        hmb1.Children.Add(Chapter(hmb1, 2, "一元二次函数、方程和不等式",
            "2.1 等式性质与不等式性质", "2.2 基本不等式", "2.3 二次函数与一元二次方程、不等式"));
        hmb1.Children.Add(Chapter(hmb1, 3, "函数的概念与性质",
            "3.1 函数的概念及其表示", "3.2 函数的基本性质", "3.3 幂函数", "3.4 函数的应用（一）"));
        hmb1.Children.Add(Chapter(hmb1, 4, "指数函数与对数函数",
            "4.1 指数", "4.2 指数函数", "4.3 对数", "4.4 对数函数", "4.5 函数的应用（二）"));
        hmb1.Children.Add(Chapter(hmb1, 5, "三角函数",
            "5.1 任意角和弧度制", "5.2 三角函数的概念", "5.3 诱导公式", "5.4 三角函数的图象与性质",
            "5.5 三角恒等变换", "5.6 函数y=Asin(ωx+φ)", "5.7 三角函数的应用"));
        books.Add(hmb1);

        var hmb2 = Book("rj2019-math-bx2", "必修第二册", "高一", "数学", "人教版（2019）", "必修第二册");
        hmb2.Children.Add(Chapter(hmb2, 6, "平面向量及其应用",
            "6.1 平面向量的概念", "6.2 平面向量的运算", "6.3 平面向量基本定理及坐标表示", "6.4 平面向量的应用"));
        hmb2.Children.Add(Chapter(hmb2, 7, "复数", "7.1 复数的概念", "7.2 复数的四则运算", "7.3* 复数的三角表示"));
        hmb2.Children.Add(Chapter(hmb2, 8, "立体几何初步",
            "8.1 基本立体图形", "8.2 立体图形的直观图", "8.3 简单几何体的表面积与体积",
            "8.4 空间点、直线、平面之间的位置关系", "8.5 空间直线、平面的平行", "8.6 空间直线、平面的垂直"));
        hmb2.Children.Add(Chapter(hmb2, 9, "统计", "9.1 随机抽样", "9.2 用样本估计总体", "9.3 统计分析案例"));
        hmb2.Children.Add(Chapter(hmb2, 10, "概率", "10.1 随机事件与概率", "10.2 事件的相互独立性", "10.3 频率与概率"));
        books.Add(hmb2);

        var hmx1 = Book("rj2019-math-xz1", "选择性必修第一册", "高二", "数学", "人教版（2019）", "选择性必修第一册");
        hmx1.Children.Add(Chapter(hmx1, 1, "空间向量与立体几何",
            "1.1 空间向量及其运算", "1.2 空间向量基本定理", "1.3 空间向量及其运算的坐标表示", "1.4 空间向量的应用"));
        hmx1.Children.Add(Chapter(hmx1, 2, "直线和圆的方程",
            "2.1 直线的倾斜角与斜率", "2.2 直线的方程", "2.3 直线的交点坐标与距离公式",
            "2.4 圆的方程", "2.5 直线与圆、圆与圆的位置关系"));
        hmx1.Children.Add(Chapter(hmx1, 3, "圆锥曲线的方程", "3.1 椭圆", "3.2 双曲线", "3.3 抛物线"));
        books.Add(hmx1);

        var hmx2 = Book("rj2019-math-xz2", "选择性必修第二册", "高二", "数学", "人教版（2019）", "选择性必修第二册");
        hmx2.Children.Add(Chapter(hmx2, 4, "数列", "4.1 数列的概念", "4.2 等差数列", "4.3 等比数列", "4.4* 数学归纳法"));
        hmx2.Children.Add(Chapter(hmx2, 5, "一元函数的导数及其应用",
            "5.1 导数的概念及其意义", "5.2 导数的运算", "5.3 导数在研究函数中的应用"));
        books.Add(hmx2);

        var hmx3 = Book("rj2019-math-xz3", "选择性必修第三册", "高三", "数学", "人教版（2019）", "选择性必修第三册");
        hmx3.Children.Add(Chapter(hmx3, 6, "计数原理",
            "6.1 分类加法计数原理与分步乘法计数原理", "6.2 排列与组合", "6.3 二项式定理"));
        hmx3.Children.Add(Chapter(hmx3, 7, "随机变量及其分布",
            "7.1 条件概率与全概率公式", "7.2 离散型随机变量及其分布列", "7.3 离散型随机变量的数字特征",
            "7.4 二项分布与超几何分布", "7.5 正态分布"));
        hmx3.Children.Add(Chapter(hmx3, 8, "成对数据的统计分析",
            "8.1 成对数据的统计相关性", "8.2 一元线性回归模型及其应用", "8.3 列联表与独立性检验"));
        books.Add(hmx3);

        // ---------- 人教版（2019）· 高中物理 ----------
        var hpb1 = Book("rj2019-phy-bx1", "必修第一册", "高一", "物理", "人教版（2019）", "必修第一册");
        hpb1.Children.Add(Chapter(hpb1, 1, "运动的描述",
            "1 质点 参考系", "2 时间 位移", "3 位置变化快慢的描述——速度", "4 速度变化快慢的描述——加速度"));
        hpb1.Children.Add(Chapter(hpb1, 2, "匀变速直线运动的研究",
            "1 实验：探究小车速度随时间变化的规律", "2 匀变速直线运动的速度与时间的关系",
            "3 匀变速直线运动的位移与时间的关系", "4 自由落体运动"));
        hpb1.Children.Add(Chapter(hpb1, 3, "相互作用——力",
            "1 重力与弹力", "2 摩擦力", "3 牛顿第三定律", "4 力的合成和分解", "5 共点力的平衡"));
        hpb1.Children.Add(Chapter(hpb1, 4, "运动和力的关系",
            "1 牛顿第一定律", "2 实验：探究加速度与力、质量的关系", "3 牛顿第二定律",
            "4 力学单位制", "5 牛顿运动定律的应用", "6 超重和失重"));
        books.Add(hpb1);

        var hpb2 = Book("rj2019-phy-bx2", "必修第二册", "高一", "物理", "人教版（2019）", "必修第二册");
        hpb2.Children.Add(Chapter(hpb2, 5, "抛体运动",
            "1 曲线运动", "2 运动的合成与分解", "3 实验：探究平抛运动的特点", "4 抛体运动的规律"));
        hpb2.Children.Add(Chapter(hpb2, 6, "圆周运动",
            "1 圆周运动", "2 向心力", "3 向心加速度", "4 生活中的圆周运动"));
        hpb2.Children.Add(Chapter(hpb2, 7, "万有引力与宇宙航行",
            "1 行星的运动", "2 万有引力定律", "3 万有引力理论的成就", "4 宇宙航行",
            "5 相对论时空观与牛顿力学的局限性"));
        hpb2.Children.Add(Chapter(hpb2, 8, "机械能守恒定律",
            "1 功与功率", "2 重力势能", "3 动能和动能定理", "4 机械能守恒定律", "5 实验：验证机械能守恒定律"));
        books.Add(hpb2);

        var hpb3 = Book("rj2019-phy-bx3", "必修第三册", "高二", "物理", "人教版（2019）", "必修第三册");
        hpb3.Children.Add(Chapter(hpb3, 9, "静电场及其应用",
            "1 电荷", "2 库仑定律", "3 电场 电场强度", "4 静电的防止与利用"));
        hpb3.Children.Add(Chapter(hpb3, 10, "静电场中的能量",
            "1 电势能和电势", "2 电势差", "3 电势差与电场强度的关系", "4 电容器的电容",
            "5 带电粒子在电场中的运动"));
        hpb3.Children.Add(Chapter(hpb3, 11, "电路及其应用",
            "1 电源和电流", "2 导体的电阻", "3 实验：导体电阻率的测量", "4 串联电路和并联电路",
            "5 实验：练习使用多用电表"));
        hpb3.Children.Add(Chapter(hpb3, 12, "电能 能量守恒定律",
            "1 电路中的能量转化", "2 闭合电路的欧姆定律", "3 实验：电池电动势和内阻的测量",
            "4 能源与可持续发展"));
        hpb3.Children.Add(Chapter(hpb3, 13, "电磁感应与电磁波初步",
            "1 磁场 磁感线", "2 磁感应强度 磁通量", "3 电磁感应现象及应用", "4 电磁波的发现及应用",
            "5 能量量子化"));
        books.Add(hpb3);

        var hpx1 = Book("rj2019-phy-xz1", "选择性必修第一册", "高二", "物理", "人教版（2019）", "选择性必修第一册");
        hpx1.Children.Add(Chapter(hpx1, 1, "动量守恒定律",
            "1 动量", "2 动量定理", "3 动量守恒定律", "4 实验：验证动量守恒定律",
            "5 弹性碰撞和非弹性碰撞", "6 反冲现象 火箭"));
        hpx1.Children.Add(Chapter(hpx1, 2, "机械振动",
            "1 简谐运动", "2 简谐运动的描述", "3 简谐运动的回复力和能量", "4 单摆",
            "5 实验：用单摆测量重力加速度", "6 受迫振动 共振"));
        hpx1.Children.Add(Chapter(hpx1, 3, "机械波",
            "1 波的形成", "2 波的描述", "3 波的反射、折射和衍射", "4 波的干涉", "5 多普勒效应"));
        hpx1.Children.Add(Chapter(hpx1, 4, "光",
            "1 光的折射", "2 全反射", "3 光的干涉", "4 实验：用双缝干涉测量光的波长",
            "5 光的衍射", "6 光的偏振 激光"));
        books.Add(hpx1);

        var hpx2 = Book("rj2019-phy-xz2", "选择性必修第二册", "高二", "物理", "人教版（2019）", "选择性必修第二册");
        hpx2.Children.Add(Chapter(hpx2, 1, "安培力与洛伦兹力",
            "1 磁场对通电导线的作用力", "2 磁场对运动电荷的作用力", "3 带电粒子在匀强磁场中的运动",
            "4 质谱仪与回旋加速器"));
        hpx2.Children.Add(Chapter(hpx2, 2, "电磁感应",
            "1 楞次定律", "2 法拉第电磁感应定律", "3 涡流、电磁阻尼和电磁驱动", "4 互感和自感"));
        hpx2.Children.Add(Chapter(hpx2, 3, "交变电流",
            "1 交变电流", "2 交变电流的描述", "3 变压器", "4 电能的输送"));
        hpx2.Children.Add(Chapter(hpx2, 4, "电磁振荡与电磁波",
            "1 电磁振荡", "2 电磁场与电磁波", "3 无线电波的发射和接收", "4 电磁波谱"));
        hpx2.Children.Add(Chapter(hpx2, 5, "传感器",
            "1 认识传感器", "2 常见传感器的工作原理及应用", "3 利用传感器制作简单的自动控制装置"));
        books.Add(hpx2);

        var hpx3 = Book("rj2019-phy-xz3", "选择性必修第三册", "高三", "物理", "人教版（2019）", "选择性必修第三册");
        hpx3.Children.Add(Chapter(hpx3, 1, "分子动理论",
            "1 分子动理论的基本内容", "2 实验：用油膜法估测油酸分子的大小",
            "3 分子运动速率分布规律", "4 分子动能和分子势能"));
        hpx3.Children.Add(Chapter(hpx3, 2, "气体、固体和液体",
            "1 温度和温标", "2 气体的等温变化", "3 气体的等压变化和等容变化", "4 固体", "5 液体"));
        hpx3.Children.Add(Chapter(hpx3, 3, "热力学定律",
            "1 功、热和内能的改变", "2 热力学第一定律", "3 能量守恒定律", "4 热力学第二定律"));
        hpx3.Children.Add(Chapter(hpx3, 4, "原子结构和波粒二象性",
            "1 普朗克黑体辐射理论", "2 光电效应", "3 原子的核式结构模型",
            "4 氢原子光谱和玻尔的原子模型", "5 粒子的波动性和量子力学的建立"));
        hpx3.Children.Add(Chapter(hpx3, 5, "原子核",
            "1 原子核的组成", "2 放射性元素的衰变", "3 核力与结合能", "4 核裂变与核聚变", "5 “基本”粒子"));
        books.Add(hpx3);

        // ---------- 人教版（2019）· 高中化学 ----------
        var hcb1 = Book("rj2019-chem-bx1", "必修第一册", "高一", "化学", "人教版（2019）", "必修第一册");
        hcb1.Children.Add(Chapter(hcb1, 1, "物质及其变化",
            "第一节 物质的分类及转化", "第二节 离子反应", "第三节 氧化还原反应"));
        hcb1.Children.Add(Chapter(hcb1, 2, "海水中的重要元素——钠和氯",
            "第一节 钠及其化合物", "第二节 氯及其化合物", "第三节 物质的量",
            "实验活动1 配制一定物质的量浓度的溶液"));
        hcb1.Children.Add(Chapter(hcb1, 3, "铁 金属材料",
            "第一节 铁及其化合物", "第二节 金属材料", "实验活动2 铁及其化合物的性质"));
        hcb1.Children.Add(Chapter(hcb1, 4, "物质结构 元素周期律",
            "第一节 原子结构与元素周期表", "第二节 元素周期律", "第三节 化学键",
            "实验活动3 同周期、同主族元素性质的递变"));
        books.Add(hcb1);

        var hcb2 = Book("rj2019-chem-bx2", "必修第二册", "高一", "化学", "人教版（2019）", "必修第二册");
        hcb2.Children.Add(Chapter(hcb2, 5, "化工生产中的重要非金属元素",
            "第一节 硫及其化合物", "第二节 氮及其化合物", "第三节 无机非金属材料",
            "实验活动4 用化学沉淀法去除粗盐中的杂质离子", "实验活动5 不同价态含硫物质的转化"));
        hcb2.Children.Add(Chapter(hcb2, 6, "化学反应与能量",
            "第一节 化学反应与能量变化", "第二节 化学反应的速率与限度",
            "实验活动6 化学能转化成电能", "实验活动7 化学反应速率的影响因素"));
        hcb2.Children.Add(Chapter(hcb2, 7, "有机化合物",
            "第一节 认识有机化合物", "第二节 乙烯与有机高分子材料", "第三节 乙醇与乙酸",
            "第四节 基本营养物质", "实验活动8 搭建球棍模型认识有机化合物分子结构的特点",
            "实验活动9 乙醇、乙酸的主要性质"));
        hcb2.Children.Add(Chapter(hcb2, 8, "化学与可持续发展",
            "第一节 自然资源的开发利用", "第二节 化学品的合理使用", "第三节 环境保护与绿色化学"));
        books.Add(hcb2);

        var hcx1 = Book("rj2019-chem-xz1", "选择性必修1 化学反应原理", "高二", "化学", "人教版（2019）", "选择性必修1");
        hcx1.Children.Add(Chapter(hcx1, 1, "化学反应的热效应", "第一节 反应热", "第二节 反应热的计算"));
        hcx1.Children.Add(Chapter(hcx1, 2, "化学反应速率与化学平衡",
            "第一节 化学反应速率", "第二节 化学平衡", "第三节 化学反应的方向", "第四节 化学反应的调控",
            "实验活动1 探究影响化学平衡移动的因素"));
        hcx1.Children.Add(Chapter(hcx1, 3, "水溶液中的离子反应与平衡",
            "第一节 电离平衡", "第二节 水的电离和溶液的pH", "第三节 盐类的水解", "第四节 沉淀溶解平衡",
            "实验活动2 强酸与强碱的中和滴定", "实验活动3 盐类水解的应用"));
        hcx1.Children.Add(Chapter(hcx1, 4, "化学反应与电能",
            "第一节 原电池", "第二节 电解池", "第三节 金属的腐蚀与防护",
            "实验活动4 简单的电镀实验", "实验活动5 制作简单的燃料电池"));
        books.Add(hcx1);

        var hcx2 = Book("rj2019-chem-xz2", "选择性必修2 物质结构与性质", "高二", "化学", "人教版（2019）", "选择性必修2");
        hcx2.Children.Add(Chapter(hcx2, 1, "原子结构与性质", "第一节 原子结构", "第二节 原子结构与元素的性质"));
        hcx2.Children.Add(Chapter(hcx2, 2, "分子结构与性质",
            "第一节 共价键", "第二节 分子的空间结构", "第三节 分子结构与物质的性质"));
        hcx2.Children.Add(Chapter(hcx2, 3, "晶体结构与性质",
            "第一节 物质的聚集状态与晶体的常识", "第二节 分子晶体与共价晶体",
            "第三节 金属晶体与离子晶体", "第四节 配合物与超分子", "实验活动 简单配合物的形成"));
        books.Add(hcx2);

        var hcx3 = Book("rj2019-chem-xz3", "选择性必修3 有机化学基础", "高三", "化学", "人教版（2019）", "选择性必修3");
        hcx3.Children.Add(Chapter(hcx3, 1, "有机化合物的结构特点与研究方法",
            "第一节 有机化合物的结构特点", "第二节 研究有机化合物的一般方法"));
        hcx3.Children.Add(Chapter(hcx3, 2, "烃", "第一节 烷烃", "第二节 烯烃 炔烃", "第三节 芳香烃"));
        hcx3.Children.Add(Chapter(hcx3, 3, "烃的衍生物",
            "第一节 卤代烃", "第二节 醇酚", "第三节 醛酮", "第四节 羧酸 羧酸衍生物", "第五节 有机合成",
            "实验活动1 乙酸乙酯的制备与性质", "实验活动2 有机化合物中常见官能团的检验"));
        hcx3.Children.Add(Chapter(hcx3, 4, "生物大分子",
            "第一节 糖类", "第二节 蛋白质", "第三节 核酸", "实验活动3 糖类的性质"));
        hcx3.Children.Add(Chapter(hcx3, 5, "合成高分子",
            "第一节 合成高分子的基本方法", "第二节 高分子材料"));
        books.Add(hcx3);

        // ---------- 人教版（2019）· 高中生物 ----------
        var hsb1 = Book("rj2019-bio-bx1", "必修1 分子与细胞", "高一", "生物", "人教版（2019）", "必修1");
        hsb1.Children.Add(Chapter(hsb1, 1, "走近细胞", "第1节 细胞是生命活动的基本单位", "第2节 细胞的多样性和统一性"));
        hsb1.Children.Add(Chapter(hsb1, 2, "组成细胞的分子",
            "第1节 细胞中的元素和化合物", "第2节 细胞中的无机物", "第3节 细胞中的糖类和脂质",
            "第4节 蛋白质是生命活动的主要承担者", "第5节 核酸是遗传信息的携带者"));
        hsb1.Children.Add(Chapter(hsb1, 3, "细胞的基本结构",
            "第1节 细胞膜的结构和功能", "第2节 细胞器之间的分工合作", "第3节 细胞核的结构和功能"));
        hsb1.Children.Add(Chapter(hsb1, 4, "细胞的物质输入和输出", "第1节 被动运输", "第2节 主动运输与胞吞、胞吐"));
        hsb1.Children.Add(Chapter(hsb1, 5, "细胞的能量供应和利用",
            "第1节 降低化学反应活化能的酶", "第2节 细胞的能量“货币”ATP",
            "第3节 细胞呼吸的原理和应用", "第4节 光合作用与能量转化"));
        hsb1.Children.Add(Chapter(hsb1, 6, "细胞的生命历程",
            "第1节 细胞的增殖", "第2节 细胞的分化", "第3节 细胞的衰老和死亡"));
        books.Add(hsb1);

        var hsb2 = Book("rj2019-bio-bx2", "必修2 遗传与进化", "高一", "生物", "人教版（2019）", "必修2");
        hsb2.Children.Add(Chapter(hsb2, 1, "遗传因子的发现",
            "第1节 孟德尔的豌豆杂交实验（一）", "第2节 孟德尔的豌豆杂交实验（二）"));
        hsb2.Children.Add(Chapter(hsb2, 2, "基因和染色体的关系",
            "第1节 减数分裂和受精作用", "第2节 基因在染色体上", "第3节 伴性遗传"));
        hsb2.Children.Add(Chapter(hsb2, 3, "基因的本质",
            "第1节 DNA是主要的遗传物质", "第2节 DNA的结构", "第3节 DNA的复制",
            "第4节 基因通常是有遗传效应的DNA片段"));
        hsb2.Children.Add(Chapter(hsb2, 4, "基因的表达", "第1节 基因指导蛋白质的合成", "第2节 基因表达与性状的关系"));
        hsb2.Children.Add(Chapter(hsb2, 5, "基因突变及其他变异",
            "第1节 基因突变和基因重组", "第2节 染色体变异", "第3节 人类遗传病"));
        hsb2.Children.Add(Chapter(hsb2, 6, "生物的进化",
            "第1节 生物有共同祖先的证据", "第2节 自然选择与适应的形成",
            "第3节 种群基因组成的变化与物种的形成", "第4节 协同进化与生物多样性的形成"));
        books.Add(hsb2);

        var hsx1 = Book("rj2019-bio-xz1", "选择性必修1 稳态与调节", "高二", "生物", "人教版（2019）", "选择性必修1");
        hsx1.Children.Add(Chapter(hsx1, 1, "人体的内环境与稳态", "第1节 细胞生活的环境", "第2节 内环境的稳态"));
        hsx1.Children.Add(Chapter(hsx1, 2, "神经调节",
            "第1节 神经调节的结构基础", "第2节 神经调节的基本方式", "第3节 神经冲动的产生和传导",
            "第4节 神经系统的分级调节", "第5节 人脑的高级功能"));
        hsx1.Children.Add(Chapter(hsx1, 3, "体液调节",
            "第1节 激素与内分泌系统", "第2节 激素调节的过程", "第3节 体液调节与神经调节的关系"));
        hsx1.Children.Add(Chapter(hsx1, 4, "免疫调节",
            "第1节 免疫系统的组成和功能", "第2节 特异性免疫", "第3节 免疫失调", "第4节 免疫学的应用"));
        hsx1.Children.Add(Chapter(hsx1, 5, "植物生命活动的调节",
            "第1节 植物生长素", "第2节 其他植物激素", "第3节 植物生长调节剂的应用",
            "第4节 环境因素参与调节植物的生命活动"));
        books.Add(hsx1);

        var hsx2 = Book("rj2019-bio-xz2", "选择性必修2 生物与环境", "高二", "生物", "人教版（2019）", "选择性必修2");
        hsx2.Children.Add(Chapter(hsx2, 1, "种群及其动态",
            "第1节 种群的数量特征", "第2节 种群数量的变化", "第3节 影响种群数量变化的因素"));
        hsx2.Children.Add(Chapter(hsx2, 2, "群落及其演替", "第1节 群落的结构", "第2节 群落的主要类型", "第3节 群落的演替"));
        hsx2.Children.Add(Chapter(hsx2, 3, "生态系统及其稳定性",
            "第1节 生态系统的结构", "第2节 生态系统的能量流动", "第3节 生态系统的物质循环",
            "第4节 生态系统的信息传递", "第5节 生态系统的稳定性"));
        hsx2.Children.Add(Chapter(hsx2, 4, "人与环境",
            "第1节 人类活动对生态环境的影响", "第2节 生物多样性及其保护", "第3节 生态工程"));
        books.Add(hsx2);

        var hsx3 = Book("rj2019-bio-xz3", "选择性必修3 生物技术与工程", "高三", "生物", "人教版（2019）", "选择性必修3");
        hsx3.Children.Add(Chapter(hsx3, 1, "发酵工程",
            "第1节 传统发酵技术的应用", "第2节 微生物的培养技术及应用", "第3节 发酵工程及其应用"));
        hsx3.Children.Add(Chapter(hsx3, 2, "细胞工程", "第1节 植物细胞工程", "第2节 动物细胞工程", "第3节 胚胎工程"));
        hsx3.Children.Add(Chapter(hsx3, 3, "基因工程",
            "第1节 重组DNA技术的基本工具", "第2节 基因工程的基本操作程序",
            "第3节 基因工程的应用", "第4节 蛋白质工程的原理和应用"));
        hsx3.Children.Add(Chapter(hsx3, 4, "生物技术的安全性与伦理问题",
            "第1节 转基因产品的安全性", "第2节 关注生殖性克隆人", "第3节 禁止生物武器"));
        books.Add(hsx3);

        // ---------- 人教版（2019）· 高中语文（统编） ----------
        var hyb1 = Book("rj2019-yw-bx1", "必修上册", "高一", "语文", "人教版（2019）", "必修上册");
        var hu1 = UnitIn(hyb1, 1, "");
        Section(hu1, "1 沁园春·长沙");
        Section(hu1, "2.1 立在地球边上放号");
        Section(hu1, "2.2 红烛");
        Section(hu1, "2.3 *峨日朵雪峰之侧");
        Section(hu1, "2.4 *致云雀");
        Section(hu1, "3.1 百合花");
        Section(hu1, "3.2 *哦，香雪");
        var hu2 = UnitIn(hyb1, 2, "");
        Section(hu2, "4.1 喜看稻菽千重浪");
        Section(hu2, "4.2 *心有一团火，温暖众人心");
        Section(hu2, "4.3 *“探界者”钟扬");
        Section(hu2, "5 以工匠精神雕琢时代品质");
        Section(hu2, "6.1 芣苢");
        Section(hu2, "6.2 文氏外孙入村收麦");
        var hu3 = UnitIn(hyb1, 3, "");
        Section(hu3, "7.1 短歌行");
        Section(hu3, "7.2 *归园田居（其一）");
        Section(hu3, "8.1 梦游天姥吟留别");
        Section(hu3, "8.2 登高");
        Section(hu3, "8.3 *琵琶行并序");
        Section(hu3, "9.1 念奴娇·赤壁怀古");
        Section(hu3, "9.2 *永遇乐·京口北固亭怀古");
        Section(hu3, "9.3 *声声慢（寻寻觅觅）");
        UnitIn(hyb1, 4, "家乡文化生活");
        UnitIn(hyb1, 5, "整本书阅读《乡土中国》");
        var hu6 = UnitIn(hyb1, 6, "");
        Section(hu6, "10.1 劝学");
        Section(hu6, "10.2 *师说");
        Section(hu6, "11 反对党八股（节选）");
        Section(hu6, "12 拿来主义");
        Section(hu6, "13.1 *读书：目的和前提");
        Section(hu6, "13.2 *上图书馆");
        var hu7 = UnitIn(hyb1, 7, "");
        Section(hu7, "14.1 故都的秋");
        Section(hu7, "14.2 *荷塘月色");
        Section(hu7, "15 我与地坛（节选）");
        Section(hu7, "16.1 赤壁赋");
        Section(hu7, "16.2 *登泰山记");
        UnitIn(hyb1, 8, "词语积累与词语解释");
        ChapterIn(hyb1, "gsc", "古诗词诵读", "静女", "涉江采芙蓉", "虞美人", "鹊桥仙（纤云弄巧）");
        books.Add(hyb1);

        var hyb2 = Book("rj2019-yw-bx2", "必修下册", "高一", "语文", "人教版（2019）", "必修下册");
        var hv1 = UnitIn(hyb2, 1, "");
        Section(hv1, "1.1 子路、曾晳、冉有、公西华侍坐");
        Section(hv1, "1.2 *齐桓晋文之事");
        Section(hv1, "1.3 庖丁解牛");
        Section(hv1, "2 烛之武退秦师");
        Section(hv1, "3 *鸿门宴");
        var hv2 = UnitIn(hyb2, 2, "");
        Section(hv2, "4 窦娥冤（节选）");
        Section(hv2, "5 雷雨（节选）");
        Section(hv2, "6 *哈姆莱特（节选）");
        var hv3 = UnitIn(hyb2, 3, "");
        Section(hv3, "7.1 青蒿素：人类征服疾病的一小步");
        Section(hv3, "7.2 *一名物理学家的教育历程");
        Section(hv3, "8 *中国建筑的特征");
        Section(hv3, "9 说“木叶”");
        UnitIn(hyb2, 4, "信息时代的语文生活");
        var hv5 = UnitIn(hyb2, 5, "");
        Section(hv5, "10.1 在《人民报》创刊纪念会上的演说");
        Section(hv5, "10.2 在马克思墓前的讲话");
        Section(hv5, "11.1 谏逐客书");
        Section(hv5, "11.2 *与妻书");
        var hv6 = UnitIn(hyb2, 6, "");
        Section(hv6, "12 祝福");
        Section(hv6, "13.1 林教头风雪山神庙");
        Section(hv6, "13.2 *装在套子里的人");
        Section(hv6, "14.1 促织");
        Section(hv6, "14.2 *变形记（节选）");
        UnitIn(hyb2, 7, "整本书阅读《红楼梦》");
        var hv8 = UnitIn(hyb2, 8, "");
        Section(hv8, "15.1 谏太宗十思疏");
        Section(hv8, "15.2 *答司马谏议书");
        Section(hv8, "16.1 阿房宫赋");
        Section(hv8, "16.2 *六国论");
        ChapterIn(hyb2, "gsc", "古诗词诵读", "登岳阳楼", "桂枝香·金陵怀古", "鹊桥仙（纤云弄巧）", "念奴娇·过洞庭");
        books.Add(hyb2);

        var hyx1 = Book("rj2019-yw-xz1", "选择性必修上册", "高二", "语文", "人教版（2019）", "选择性必修上册");
        var hw1 = UnitIn(hyx1, 1, "");
        Section(hw1, "1 中国人民站起来了");
        Section(hw1, "2.1 长征胜利万岁");
        Section(hw1, "2.2 *大战中的插曲");
        Section(hw1, "3.1 别了，“不列颠尼亚”");
        Section(hw1, "3.2 *县委书记的榜样——焦裕禄");
        var hw2 = UnitIn(hyx1, 2, "");
        Section(hw2, "4.1 《论语》十二章");
        Section(hw2, "4.2 *大学之道");
        Section(hw2, "4.3 *人皆有不忍人之心");
        Section(hw2, "5.1 《老子》四章");
        Section(hw2, "5.2 *五石之瓠");
        Section(hw2, "6 兼爱");
        var hw3 = UnitIn(hyx1, 3, "");
        Section(hw3, "7 大卫·科波菲尔（节选）");
        Section(hw3, "8 复活（节选）");
        Section(hw3, "9 *老人与海（节选）");
        Section(hw3, "10 *百年孤独（节选）");
        UnitIn(hyx1, 4, "逻辑的力量");
        ChapterIn(hyx1, "gsc", "古诗词诵读", "无衣", "春江花月夜", "将进酒", "江城子·乙卯正月二十日夜记梦");
        books.Add(hyx1);

        var hyx2 = Book("rj2019-yw-xz2", "选择性必修中册", "高二", "语文", "人教版（2019）", "选择性必修中册");
        var hx1 = UnitIn(hyx2, 1, "");
        Section(hx1, "1 社会历史的决定性基础");
        Section(hx1, "2.1 改造我们的学习");
        Section(hx1, "2.2 人的正确思想是从哪里来的？");
        Section(hx1, "3 实践是检验真理的唯一标准");
        Section(hx1, "4.1 *修辞立其诚");
        Section(hx1, "4.2 *怜悯是人的天性");
        Section(hx1, "5 *人应当坚持正义");
        var hx2 = UnitIn(hyx2, 2, "");
        Section(hx2, "6.1 记念刘和珍君");
        Section(hx2, "6.2 *为了忘却的记念");
        Section(hx2, "7 包身工");
        Section(hx2, "8.1 荷花淀");
        Section(hx2, "8.2 *小二黑结婚（节选）");
        Section(hx2, "8.3 *党费");
        var hx3 = UnitIn(hyx2, 3, "");
        Section(hx3, "9 屈原列传");
        Section(hx3, "10 *苏武传");
        Section(hx3, "11.1 过秦论");
        Section(hx3, "11.2 *五代史伶官传序");
        var hx4 = UnitIn(hyx2, 4, "");
        Section(hx4, "12 玩偶之家（节选）");
        Section(hx4, "13.1 迷娘（之一）");
        Section(hx4, "13.2 *致大海");
        Section(hx4, "13.3 自己之歌（节选）");
        Section(hx4, "13.4 *树和天空");
        ChapterIn(hyx2, "gsc", "古诗词诵读", "燕歌行并序", "李凭箜篌引", "锦瑟", "书愤");
        books.Add(hyx2);

        var hyx3 = Book("rj2019-yw-xz3", "选择性必修下册", "高三", "语文", "人教版（2019）", "选择性必修下册");
        var hz1 = UnitIn(hyx3, 1, "");
        Section(hz1, "1.1 氓");
        Section(hz1, "1.2 离骚（节选）");
        Section(hz1, "2 *孔雀东南飞并序");
        Section(hz1, "3.1 蜀道难");
        Section(hz1, "3.2 *蜀相");
        Section(hz1, "4.1 *望海潮（东南形胜）");
        Section(hz1, "4.2 *扬州慢（淮左名都）");
        var hz2 = UnitIn(hyx3, 2, "");
        Section(hz2, "5.1 阿Q正传（节选）");
        Section(hz2, "5.2 *边城（节选）");
        Section(hz2, "6.1 大堰河——我的保姆");
        Section(hz2, "6.2 *再别康桥");
        Section(hz2, "7.1 一个消逝了的山村");
        Section(hz2, "7.2 *秦腔");
        Section(hz2, "8 茶馆（节选）");
        var hz3 = UnitIn(hyx3, 3, "");
        Section(hz3, "9.1 陈情表");
        Section(hz3, "9.2 *项脊轩志");
        Section(hz3, "10.1 兰亭集序");
        Section(hz3, "10.2 归去来兮辞并序");
        Section(hz3, "11 *种树郭橐驼传");
        Section(hz3, "12 *石钟山记");
        var hz4 = UnitIn(hyx3, 4, "");
        Section(hz4, "13.1 自然选择的证明");
        Section(hz4, "13.2 *宇宙的边疆");
        Section(hz4, "14 天文学上的旷世之争");
        ChapterIn(hyx3, "gsc", "古诗词诵读", "拟行路难（其四）", "客至", "登快阁", "临安春雨初霁");
        books.Add(hyx3);

        // ---------- 人教版（2019）· 高中英语 ----------
        var heb1 = Book("rj2019-eng-bx1", "必修第一册", "高一", "英语", "人教版（2019）", "必修第一册");
        ChapterIn(heb1, "welcome", "必修第一册·Welcome Unit");
        heb1.Children.Add(EnglishUnit(heb1, 1, "Teenage Life"));
        heb1.Children.Add(EnglishUnit(heb1, 2, "Travelling Around"));
        heb1.Children.Add(EnglishUnit(heb1, 3, "Sports and Fitness"));
        heb1.Children.Add(EnglishUnit(heb1, 4, "Natural Disasters"));
        heb1.Children.Add(EnglishUnit(heb1, 5, "Languages Around the World"));
        books.Add(heb1);

        var heb2 = Book("rj2019-eng-bx2", "必修第二册", "高一", "英语", "人教版（2019）", "必修第二册");
        heb2.Children.Add(EnglishUnit(heb2, 1, "Cultural Heritage"));
        heb2.Children.Add(EnglishUnit(heb2, 2, "Wildlife Protection"));
        heb2.Children.Add(EnglishUnit(heb2, 3, "The Internet"));
        heb2.Children.Add(EnglishUnit(heb2, 4, "History and Traditions"));
        heb2.Children.Add(EnglishUnit(heb2, 5, "Music"));
        books.Add(heb2);

        var heb3 = Book("rj2019-eng-bx3", "必修第三册", "高一", "英语", "人教版（2019）", "必修第三册");
        heb3.Children.Add(EnglishUnit(heb3, 1, "Festivals and Celebrations"));
        heb3.Children.Add(EnglishUnit(heb3, 2, "Morals and Virtues"));
        heb3.Children.Add(EnglishUnit(heb3, 3, "Diverse Cultures"));
        heb3.Children.Add(EnglishUnit(heb3, 4, "Space Exploration"));
        heb3.Children.Add(EnglishUnit(heb3, 5, "The Value of Money"));
        books.Add(heb3);

        var hex1 = Book("rj2019-eng-xz1", "选择性必修第一册", "高二", "英语", "人教版（2019）", "选择性必修第一册");
        hex1.Children.Add(EnglishUnit(hex1, 1, "People of Achievement"));
        hex1.Children.Add(EnglishUnit(hex1, 2, "Looking into the Future"));
        hex1.Children.Add(EnglishUnit(hex1, 3, "Fascinating Parks"));
        hex1.Children.Add(EnglishUnit(hex1, 4, "Body Language"));
        hex1.Children.Add(EnglishUnit(hex1, 5, "Working the Land"));
        books.Add(hex1);

        var hex2 = Book("rj2019-eng-xz2", "选择性必修第二册", "高二", "英语", "人教版（2019）", "选择性必修第二册");
        hex2.Children.Add(EnglishUnit(hex2, 1, "Science and Scientists"));
        hex2.Children.Add(EnglishUnit(hex2, 2, "Bridging Cultures"));
        hex2.Children.Add(EnglishUnit(hex2, 3, "Food and Culture"));
        hex2.Children.Add(EnglishUnit(hex2, 4, "Journey Across a Vast Land"));
        hex2.Children.Add(EnglishUnit(hex2, 5, "First Aid"));
        books.Add(hex2);

        var hex3 = Book("rj2019-eng-xz3", "选择性必修第三册", "高三", "英语", "人教版（2019）", "选择性必修第三册");
        hex3.Children.Add(EnglishUnit(hex3, 1, "Art"));
        hex3.Children.Add(EnglishUnit(hex3, 2, "Healthy Lifestyle"));
        hex3.Children.Add(EnglishUnit(hex3, 3, "Environmental Protection"));
        hex3.Children.Add(EnglishUnit(hex3, 4, "Adversity and Courage"));
        hex3.Children.Add(EnglishUnit(hex3, 5, "Poems"));
        books.Add(hex3);

        var hex4 = Book("rj2019-eng-xz4", "选择性必修第四册", "高三", "英语", "人教版（2019）", "选择性必修第四册");
        hex4.Children.Add(EnglishUnit(hex4, 1, "Science Fiction"));
        hex4.Children.Add(EnglishUnit(hex4, 2, "Iconic Attractions"));
        hex4.Children.Add(EnglishUnit(hex4, 3, "Sea Exploration"));
        hex4.Children.Add(EnglishUnit(hex4, 4, "Sharing"));
        hex4.Children.Add(EnglishUnit(hex4, 5, "Launching Your Career"));
        books.Add(hex4);

        // ---------- 人教版（2019）· 高中历史（中外历史纲要 + 选择性必修） ----------
        var hhb1 = Book("rj2019-his-bx1", "中外历史纲要（上）", "高一", "历史", "人教版（2019）", "中外历史纲要（上）");
        ChapterIn(hhb1, "u1", "第一单元 从中华文明起源到秦汉统一多民族封建国家的建立与巩固",
            "第1课 中华文明的起源与早期国家", "第2课 诸侯纷争与变法运动",
            "第3课 秦统一多民族封建国家的建立", "第4课 西汉与东汉——统一多民族封建国家的巩固");
        ChapterIn(hhb1, "u2", "第二单元 三国两晋南北朝的民族交融与隋唐统一多民族封建国家的发展",
            "第5课 三国两晋南北朝的政权更迭与民族交融", "第6课 从隋唐盛世到五代十国",
            "第7课 隋唐制度的变化与创新", "第8课 三国至隋唐的文化");
        ChapterIn(hhb1, "u3", "第三单元 辽宋夏金多民族政权的并立与元朝的统一",
            "第9课 两宋的政治和军事", "第10课 辽夏金元的统治",
            "第11课 辽宋夏金元的经济与社会", "第12课 辽宋夏金元的文化");
        ChapterIn(hhb1, "u4", "第四单元 明清中国版图的奠定与面临的挑战",
            "第13课 从明朝建立到清军入关", "第14课 清朝前中期的鼎盛与危机", "第15课 明至清中叶的经济与文化");
        ChapterIn(hhb1, "u5", "第五单元 晚清时期的内忧外患与救亡图存",
            "第16课 两次鸦片战争", "第17课 国家出路的探索与列强侵略的加剧", "第18课 挽救民族危亡的斗争");
        ChapterIn(hhb1, "u6", "第六单元 辛亥革命与中华民国的建立",
            "第19课 辛亥革命", "第20课 北洋军阀统治时期的政治、经济与文化");
        ChapterIn(hhb1, "u7", "第七单元 中国共产党成立与新民主主义革命兴起",
            "第21课 五四运动与中国共产党的诞生", "第22课 南京国民政府的统治和中国共产党开辟革命新道路");
        ChapterIn(hhb1, "u8", "第八单元 中华民族的抗日战争和人民解放战争",
            "第23课 从局部抗战到全面抗战", "第24课 全民族浴血奋战与抗日战争的胜利", "第25课 人民解放战争");
        ChapterIn(hhb1, "u9", "第九单元 中华人民共和国成立和社会主义革命与建设",
            "第26课 中华人民共和国成立和向社会主义的过渡", "第27课 社会主义建设在探索中曲折发展");
        ChapterIn(hhb1, "u10", "第十单元 改革开放与社会主义现代化建设新时期",
            "第28课 中国特色社会主义道路的开辟与发展", "第29课 改革开放以来的巨大成就");
        books.Add(hhb1);

        var hhb2 = Book("rj2019-his-bx2", "中外历史纲要（下）", "高一", "历史", "人教版（2019）", "中外历史纲要（下）");
        ChapterIn(hhb2, "u1", "第一单元 古代文明的产生与发展",
            "第1课 文明的产生与早期发展", "第2课 古代世界的帝国与文明的交流");
        ChapterIn(hhb2, "u2", "第二单元 中古时期的世界",
            "第3课 中古时期的欧洲", "第4课 中古时期的亚洲", "第5课 古代非洲与美洲");
        ChapterIn(hhb2, "u3", "第三单元 走向整体的世界",
            "第6课 全球航路的开辟", "第7课 全球联系的初步建立与世界格局的演变");
        ChapterIn(hhb2, "u4", "第四单元 资本主义制度的确立",
            "第8课 西欧的思想解放运动", "第9课 资产阶级革命与资本主义制度的确立");
        ChapterIn(hhb2, "u5", "第五单元 工业革命与马克思主义的诞生",
            "第10课 影响世界的工业革命", "第11课 马克思主义的诞生与传播");
        ChapterIn(hhb2, "u6", "第六单元 世界殖民体系与亚非拉民族独立运动",
            "第12课 资本主义世界殖民体系的形成", "第13课 亚非拉民族独立运动");
        ChapterIn(hhb2, "u7", "第七单元 两次世界大战、十月革命与国际秩序的演变",
            "第14课 第一次世界大战与战后国际秩序", "第15课 十月革命的胜利与苏联的社会主义实践",
            "第16课 亚非拉民族民主运动的高涨", "第17课 第二次世界大战与战后国际秩序的形成");
        ChapterIn(hhb2, "u8", "第八单元 20世纪下半叶世界的新变化",
            "第18课 冷战与国际格局的演变", "第19课 资本主义国家的新变化",
            "第20课 社会主义国家的发展与变化", "第21课 世界殖民体系的瓦解与新兴国家的发展");
        ChapterIn(hhb2, "u9", "第九单元 当代世界发展的特点与主要趋势",
            "第22课 世界多极化与经济全球化", "第23课 和平发展合作共赢的时代潮流");
        books.Add(hhb2);

        var hhx1 = Book("rj2019-his-xz1", "选择性必修1 国家制度与社会治理", "高二", "历史", "人教版（2019）", "选择性必修1");
        ChapterIn(hhx1, "u1", "第一单元 政治制度",
            "第1课 中国古代政治制度的形成与发展", "第2课 西方国家古代和近代政治制度的演变",
            "第3课 中国近代至当代政治制度的演变", "第4课 中国历代变法与改革");
        ChapterIn(hhx1, "u2", "第二单元 官员的选拔与管理",
            "第5课 中国古代官员的选拔与管理", "第6课 西方的文官制度", "第7课 近代以来中国的官员选拔与管理");
        ChapterIn(hhx1, "u3", "第三单元 法律与教化",
            "第8课 中国古代的法治与教化", "第9课 近代西方的法律与教化", "第10课 当代中国的法治与精神文明建设");
        ChapterIn(hhx1, "u4", "第四单元 民族关系与国家关系",
            "第11课 中国古代的民族关系与对外交往", "第12课 近代西方民族国家与国际法的发展",
            "第13课 当代中国的民族政策", "第14课 当代中国的外交");
        ChapterIn(hhx1, "u5", "第五单元 货币与赋税制度",
            "第15课 货币的使用与世界货币体系的形成", "第16课 中国赋税制度的演变");
        ChapterIn(hhx1, "u6", "第六单元 基层治理与社会保障",
            "第17课 中国古代的户籍制度与社会治理", "第18课 世界主要国家的基层治理与社会保障");
        books.Add(hhx1);

        var hhx2 = Book("rj2019-his-xz2", "选择性必修2 经济与社会生活", "高二", "历史", "人教版（2019）", "选择性必修2");
        ChapterIn(hhx2, "u1", "第一单元 食物生产与社会生活",
            "第1课 从食物采集到食物生产", "第2课 新航路开辟后的食物物种交流", "第3课 现代食物的生产、储备与食品安全");
        ChapterIn(hhx2, "u2", "第二单元 生产工具与劳作方式",
            "第4课 古代的生产工具与劳作", "第5课 工业革命与工厂制度", "第6课 现代技术进步与人类社会发展");
        ChapterIn(hhx2, "u3", "第三单元 商业贸易与日常生活",
            "第7课 古代的商业贸易", "第8课 世界市场与商业贸易", "第9课 20世纪以来人类的经济与生活");
        ChapterIn(hhx2, "u4", "第四单元 村落、城镇与居住环境",
            "第10课 古代的村落、集镇和城市", "第11课 近代以来的城市化进程");
        ChapterIn(hhx2, "u5", "第五单元 交通与社会变迁",
            "第12课 水陆交通的变迁", "第13课 现代交通运输的新变化");
        ChapterIn(hhx2, "u6", "第六单元 医疗与公共卫生",
            "第14课 历史上的疫病与医学成就", "第15课 现代医疗卫生体系与社会生活");
        books.Add(hhx2);

        var hhx3 = Book("rj2019-his-xz3", "选择性必修3 文化交流与传播", "高三", "历史", "人教版（2019）", "选择性必修3");
        ChapterIn(hhx3, "u1", "第一单元 源远流长的中华文化",
            "第1课 中华优秀传统文化的内涵与特点", "第2课 中华文化的世界意义");
        ChapterIn(hhx3, "u2", "第二单元 丰富多样的世界文化",
            "第3课 古代西亚、非洲文化", "第4课 欧洲文化的形成", "第5课 南亚、东亚与美洲的文化");
        ChapterIn(hhx3, "u3", "第三单元 人口迁徙、文化交融与认同",
            "第6课 古代人类的迁徙和区域文化的形成", "第7课 近代殖民活动和人口的跨地域转移", "第8课 现代社会的移民和多元文化");
        ChapterIn(hhx3, "u4", "第四单元 商路、贸易与文化交流",
            "第9课 古代的商路、贸易与文化交流", "第10课 近代以来的世界贸易与文化交流的扩展");
        ChapterIn(hhx3, "u5", "第五单元 战争与文化交锋",
            "第11课 古代战争与地域文化的演变", "第12课 近代战争与西方文化的扩张", "第13课 现代战争与不同文化的碰撞和交流");
        ChapterIn(hhx3, "u6", "第六单元 文化的传承与保护",
            "第14课 文化传承的多种载体及其发展", "第15课 文化遗产：全人类共同的财富");
        books.Add(hhx3);

        // ---------- 人教版（2019）· 高中地理 ----------
        var hdb1 = Book("rj2019-geo-bx1", "必修第一册", "高一", "地理", "人教版（2019）", "必修第一册");
        hdb1.Children.Add(Chapter(hdb1, 1, "宇宙中的地球",
            "第一节 地球的宇宙环境", "第二节 太阳对地球的影响", "第三节 地球的历史", "第四节 地球的圈层结构"));
        hdb1.Children.Add(Chapter(hdb1, 2, "地球上的大气",
            "第一节 大气的组成和垂直分层", "第二节 大气受热过程和大气运动"));
        hdb1.Children.Add(Chapter(hdb1, 3, "地球上的水",
            "第一节 水循环", "第二节 海水的性质", "第三节 海水的运动"));
        hdb1.Children.Add(Chapter(hdb1, 4, "地貌",
            "第一节 常见地貌类型", "第二节 地貌的观察"));
        hdb1.Children.Add(Chapter(hdb1, 5, "植被与土壤", "第一节 植被", "第二节 土壤"));
        hdb1.Children.Add(Chapter(hdb1, 6, "自然灾害",
            "第一节 气象灾害", "第二节 地质灾害", "第三节 防灾减灾", "第四节 地理信息技术在防灾减灾中的应用"));
        books.Add(hdb1);

        var hdb2 = Book("rj2019-geo-bx2", "必修第二册", "高一", "地理", "人教版（2019）", "必修第二册");
        hdb2.Children.Add(Chapter(hdb2, 1, "人口",
            "第一节 人口分布", "第二节 人口迁移", "第三节 人口容量"));
        hdb2.Children.Add(Chapter(hdb2, 2, "乡村和城镇",
            "第一节 乡村和城镇空间结构", "第二节 城镇化", "第三节 地域文化与城乡景观"));
        hdb2.Children.Add(Chapter(hdb2, 3, "产业区位因素",
            "第一节 农业区位因素及其变化", "第二节 工业区位因素及其变化", "第三节 服务业区位因素及其变化"));
        hdb2.Children.Add(Chapter(hdb2, 4, "交通运输布局与区域发展",
            "第一节 区域发展对交通运输布局的影响", "第二节 交通运输布局对区域发展的影响"));
        hdb2.Children.Add(Chapter(hdb2, 5, "环境与发展",
            "第一节 人类面临的主要环境问题", "第二节 走向人地协调——可持续发展"));
        books.Add(hdb2);

        var hdx1 = Book("rj2019-geo-xz1", "选择性必修1 自然地理基础", "高二", "地理", "人教版（2019）", "选择性必修1");
        hdx1.Children.Add(Chapter(hdx1, 1, "地球的运动",
            "第一节 地球的自转和公转", "第二节 地球运动的地理意义"));
        hdx1.Children.Add(Chapter(hdx1, 2, "地表形态的塑造",
            "第一节 塑造地表形态的力量", "第二节 构造地貌的形成", "第三节 河流地貌的发育"));
        hdx1.Children.Add(Chapter(hdx1, 3, "大气的运动",
            "第一节 常见天气系统", "第二节 气压带和风带", "第三节 气压带和风带对气候的影响"));
        hdx1.Children.Add(Chapter(hdx1, 4, "水的运动",
            "第一节 陆地水体及其相互关系", "第二节 洋流", "第三节 海—气相互作用"));
        hdx1.Children.Add(Chapter(hdx1, 5, "自然环境的整体性与差异性",
            "第一节 自然环境的整体性", "第二节 自然环境的地域差异性"));
        books.Add(hdx1);

        var hdx2 = Book("rj2019-geo-xz2", "选择性必修2 区域发展", "高二", "地理", "人教版（2019）", "选择性必修2");
        hdx2.Children.Add(Chapter(hdx2, 1, "区域与区域发展",
            "第一节 多种多样的区域", "第二节 区域整体性和关联性"));
        hdx2.Children.Add(Chapter(hdx2, 2, "资源、环境与区域发展",
            "第一节 区域发展的自然环境基础", "第二节 生态脆弱区的综合治理", "第三节 资源枯竭型城市的转型发展"));
        hdx2.Children.Add(Chapter(hdx2, 3, "城市、产业与区域发展",
            "第一节 城市的辐射功能", "第二节 地区产业结构变化"));
        hdx2.Children.Add(Chapter(hdx2, 4, "区际联系与区域协调发展",
            "第一节 流域内协调发展", "第二节 资源跨区域调配", "第三节 产业转移", "第四节 国际合作"));
        books.Add(hdx2);

        var hdx3 = Book("rj2019-geo-xz3", "选择性必修3 资源、环境与国家安全", "高三", "地理", "人教版（2019）", "选择性必修3");
        hdx3.Children.Add(Chapter(hdx3, 1, "自然环境与人类社会",
            "第一节 自然环境的服务功能", "第二节 自然资源及其利用", "第三节 环境问题及其危害"));
        hdx3.Children.Add(Chapter(hdx3, 2, "资源安全与国家安全",
            "第一节 资源安全对国家安全的影响", "第二节 中国的能源安全",
            "第三节 中国的耕地资源与粮食安全", "第四节 海洋空间资源开发与国家安全"));
        hdx3.Children.Add(Chapter(hdx3, 3, "环境安全与国家安全",
            "第一节 环境安全对国家安全的影响", "第二节 环境污染与国家安全",
            "第三节 生态保护与国家安全", "第四节 全球气候变化与国家安全"));
        hdx3.Children.Add(Chapter(hdx3, 4, "保障国家安全的资源、环境战略与行动",
            "第一节 走向生态文明", "第二节 国家战略与政策", "第三节 国际合作"));
        books.Add(hdx3);

        // ---------- 人教版（2019）· 高中思想政治 ----------
        var hzb1 = Book("rj2019-zz-bx1", "必修1 中国特色社会主义", "高一", "思想政治", "人教版（2019）", "必修1");
        ChapterIn(hzb1, "k1", "第一课 社会主义从空想到科学、从理论到实践的发展",
            "原始社会的解体和阶级社会的演进", "科学社会主义的理论与实践");
        ChapterIn(hzb1, "k2", "第二课 只有社会主义才能救中国",
            "新民主主义革命的胜利", "社会主义制度在中国的确立");
        ChapterIn(hzb1, "k3", "第三课 只有中国特色社会主义才能发展中国",
            "伟大的改革开放", "中国特色社会主义的创立、发展和完善");
        ChapterIn(hzb1, "k4", "第四课 只有坚持和发展中国特色社会主义才能实现中华民族伟大复兴",
            "中国特色社会主义进入新时代", "实现中华民族伟大复兴的中国梦", "习近平新时代中国特色社会主义思想");
        books.Add(hzb1);

        var hzb2 = Book("rj2019-zz-bx2", "必修2 经济与社会", "高一", "思想政治", "人教版（2019）", "必修2");
        ChapterIn(hzb2, "u1", "第一单元 生产资料所有制与经济体制",
            "第一课 我国的生产资料所有制", "第二课 我国的社会主义市场经济体制");
        ChapterIn(hzb2, "u2", "第二单元 经济发展与社会进步",
            "第三课 我国的经济发展", "第四课 我国的个人收入分配与社会保障");
        books.Add(hzb2);

        var hzb3 = Book("rj2019-zz-bx3", "必修3 政治与法治", "高二", "思想政治", "人教版（2019）", "必修3");
        ChapterIn(hzb3, "u1", "第一单元 中国共产党的领导",
            "第一课 历史和人民的选择", "第二课 中国共产党的先进性", "第三课 坚持和加强党的全面领导");
        ChapterIn(hzb3, "u2", "第二单元 人民当家作主",
            "第四课 人民民主专政的社会主义国家", "第五课 我国的根本政治制度", "第六课 我国的基本政治制度");
        ChapterIn(hzb3, "u3", "第三单元 全面依法治国",
            "第七课 治国理政的基本方式", "第八课 法治中国建设", "第九课 全面依法治国的基本要求");
        books.Add(hzb3);

        var hzb4 = Book("rj2019-zz-bx4", "必修4 哲学与文化", "高二", "思想政治", "人教版（2019）", "必修4");
        ChapterIn(hzb4, "u1", "第一单元 探索世界与把握规律",
            "第一课 时代精神的精华", "第二课 探究世界的本质", "第三课 把握世界的规律");
        ChapterIn(hzb4, "u2", "第二单元 认识社会与价值选择",
            "第四课 探索认识的奥秘", "第五课 寻觅社会的真谛", "第六课 实现人生的价值");
        ChapterIn(hzb4, "u3", "第三单元 文化传承与文化创新",
            "第七课 继承发展中华优秀传统文化", "第八课 学习借鉴外来文化的有益成果", "第九课 发展中国特色社会主义文化");
        books.Add(hzb4);

        var hzx1 = Book("rj2019-zz-xz1", "选择性必修1 当代国际政治与经济", "高二", "思想政治", "人教版（2019）", "选择性必修1");
        ChapterIn(hzx1, "u1", "第一单元 各具特色的国家",
            "第一课 国体与政体", "第二课 国家的结构形式");
        ChapterIn(hzx1, "u2", "第二单元 世界多极化",
            "第三课 多极化趋势", "第四课 和平与发展", "第五课 中国的外交");
        ChapterIn(hzx1, "u3", "第三单元 经济全球化",
            "第六课 走进经济全球化", "第七课 经济全球化与中国");
        ChapterIn(hzx1, "u4", "第四单元 国际组织",
            "第八课 主要的国际组织", "第九课 中国与国际组织");
        books.Add(hzx1);

        var hzx2 = Book("rj2019-zz-xz2", "选择性必修2 法律与生活", "高三", "思想政治", "人教版（2019）", "选择性必修2");
        ChapterIn(hzx2, "u1", "第一单元 民事权利与义务",
            "第一课 在生活中学民法用民法", "第二课 依法有效保护财产权",
            "第三课 订约履约 诚信为本", "第四课 侵权责任与权利界限");
        ChapterIn(hzx2, "u2", "第二单元 家庭与婚姻",
            "第五课 在和睦家庭中成长", "第六课 珍惜婚姻关系");
        ChapterIn(hzx2, "u3", "第三单元 就业与创业",
            "第七课 做个明白的劳动者", "第八课 自主创业与诚信经营");
        ChapterIn(hzx2, "u4", "第四单元 社会争议解决",
            "第九课 纠纷的多元解决方式", "第十课 诉讼实现公平正义");
        books.Add(hzx2);

        var hzx3 = Book("rj2019-zz-xz3", "选择性必修3 逻辑与思维", "高三", "思想政治", "人教版（2019）", "选择性必修3");
        ChapterIn(hzx3, "u1", "第一单元 树立科学思维观念",
            "第一课 走进思维世界", "第二课 把握逻辑要义", "第三课 领会科学思维");
        ChapterIn(hzx3, "u2", "第二单元 遵循逻辑思维规则",
            "第四课 准确把握概念", "第五课 正确运用判断", "第六课 掌握演绎推理方法", "第七课 学会归纳与类比推理");
        ChapterIn(hzx3, "u3", "第三单元 运用辩证思维方法",
            "第八课 把握辩证分合", "第九课 理解质量互变", "第十课 推动认识发展");
        ChapterIn(hzx3, "u4", "第四单元 提高创新思维能力",
            "第十一课 创新思维要善于联想", "第十二课 创新思维要多路探索", "第十三课 创新思维要力求超前");
        books.Add(hzx3);

        // ---------- 人教版 · 初中数学 ----------
        var m7a = Book("rj-math-7a", "七上", "七年级", "数学", "人教版", "七上");
        m7a.Children.Add(Chapter(m7a, 1, "有理数",
            "1.1 正数和负数", "1.2 有理数", "1.3 有理数的加减法", "1.4 有理数的乘除法", "1.5 有理数的乘方"));
        m7a.Children.Add(Chapter(m7a, 2, "整式的加减", "2.1 整式", "2.2 整式的加减"));
        m7a.Children.Add(Chapter(m7a, 3, "一元一次方程",
            "3.1 从算式到方程", "3.2 解一元一次方程（一）", "3.3 解一元一次方程（二）", "3.4 实际问题与一元一次方程"));
        m7a.Children.Add(Chapter(m7a, 4, "几何图形初步",
            "4.1 几何图形", "4.2 直线、射线、线段", "4.3 角", "4.4 课题学习 设计制作长方体形状的包装纸盒"));
        books.Add(m7a);

        var m7b = Book("rj-math-7b", "七下", "七年级", "数学", "人教版", "七下");
        m7b.Children.Add(Chapter(m7b, 5, "相交线与平行线",
            "5.1 相交线", "5.2 平行线及其判定", "5.3 平行线的性质", "5.4 平移"));
        m7b.Children.Add(Chapter(m7b, 6, "实数", "6.1 平方根", "6.2 立方根", "6.3 实数"));
        m7b.Children.Add(Chapter(m7b, 7, "平面直角坐标系", "7.1 平面直角坐标系", "7.2 坐标方法的简单应用"));
        m7b.Children.Add(Chapter(m7b, 8, "二元一次方程组",
            "8.1 二元一次方程组", "8.2 消元——解二元一次方程组", "8.3 实际问题与二元一次方程组", "8.4 三元一次方程组的解法"));
        m7b.Children.Add(Chapter(m7b, 9, "不等式与不等式组", "9.1 不等式", "9.2 一元一次不等式", "9.3 一元一次不等式组"));
        m7b.Children.Add(Chapter(m7b, 10, "数据的收集、整理与描述",
            "10.1 统计调查", "10.2 直方图", "10.3 课题学习 从数据谈节水"));
        books.Add(m7b);

        var m8a = Book("rj-math-8a", "八上", "八年级", "数学", "人教版", "八上");
        m8a.Children.Add(Chapter(m8a, 11, "三角形", "11.1 与三角形有关的线段", "11.2 与三角形有关的角", "11.3 多边形及其内角和"));
        m8a.Children.Add(Chapter(m8a, 12, "全等三角形", "12.1 全等三角形", "12.2 三角形全等的判定", "12.3 角的平分线的性质"));
        m8a.Children.Add(Chapter(m8a, 13, "轴对称", "13.1 轴对称", "13.2 画轴对称图形", "13.3 等腰三角形", "13.4 课题学习 最短路径问题"));
        m8a.Children.Add(Chapter(m8a, 14, "整式的乘法与因式分解", "14.1 整式的乘法", "14.2 乘法公式", "14.3 因式分解"));
        m8a.Children.Add(Chapter(m8a, 15, "分式", "15.1 分式", "15.2 分式的运算", "15.3 分式方程"));
        books.Add(m8a);

        var m8b = Book("rj-math-8b", "八下", "八年级", "数学", "人教版", "八下");
        m8b.Children.Add(Chapter(m8b, 16, "二次根式", "16.1 二次根式", "16.2 二次根式的乘除", "16.3 二次根式的加减"));
        m8b.Children.Add(Chapter(m8b, 17, "勾股定理", "17.1 勾股定理", "17.2 勾股定理的逆定理"));
        m8b.Children.Add(Chapter(m8b, 18, "平行四边形", "18.1 平行四边形", "18.2 特殊的平行四边形"));
        m8b.Children.Add(Chapter(m8b, 19, "一次函数", "19.1 函数", "19.2 一次函数", "19.3 课题学习 选择方案"));
        m8b.Children.Add(Chapter(m8b, 20, "数据的分析", "20.1 数据的集中趋势", "20.2 数据的波动程度", "20.3 课题学习 体质健康测试中的数据分析"));
        books.Add(m8b);

        var m9a = Book("rj-math-9a", "九上", "九年级", "数学", "人教版", "九上");
        m9a.Children.Add(Chapter(m9a, 21, "一元二次方程", "21.1 一元二次方程", "21.2 解一元二次方程", "21.3 实际问题与一元二次方程"));
        m9a.Children.Add(Chapter(m9a, 22, "二次函数", "22.1 二次函数的图象和性质", "22.2 二次函数与一元二次方程", "22.3 实际问题与二次函数"));
        m9a.Children.Add(Chapter(m9a, 23, "旋转", "23.1 图形的旋转", "23.2 中心对称", "23.3 课题学习 图案设计"));
        m9a.Children.Add(Chapter(m9a, 24, "圆", "24.1 圆的有关性质", "24.2 点和圆、直线和圆的位置关系", "24.3 正多边形和圆", "24.4 弧长和扇形面积"));
        m9a.Children.Add(Chapter(m9a, 25, "概率初步", "25.1 随机事件与概率", "25.2 用列举法求概率", "25.3 用频率估计概率"));
        books.Add(m9a);

        var m9b = Book("rj-math-9b", "九下", "九年级", "数学", "人教版", "九下");
        m9b.Children.Add(Chapter(m9b, 26, "反比例函数", "26.1 反比例函数", "26.2 实际问题与反比例函数"));
        m9b.Children.Add(Chapter(m9b, 27, "相似", "27.1 图形的相似", "27.2 相似三角形", "27.3 位似"));
        m9b.Children.Add(Chapter(m9b, 28, "锐角三角函数", "28.1 锐角三角函数", "28.2 解直角三角形及其应用"));
        m9b.Children.Add(Chapter(m9b, 29, "投影与视图", "29.1 投影", "29.2 三视图", "29.3 课题学习 制作立体模型"));
        books.Add(m9b);

        // ---------- 人教版 · 初中物理 ----------
        var p8a = Book("rj-phy-8a", "八上", "八年级", "物理", "人教版", "八上");
        p8a.Children.Add(Chapter(p8a, 1, "机械运动"));
        p8a.Children.Add(Chapter(p8a, 2, "声现象"));
        p8a.Children.Add(Chapter(p8a, 3, "物态变化"));
        p8a.Children.Add(Chapter(p8a, 4, "光现象"));
        p8a.Children.Add(Chapter(p8a, 5, "透镜及其应用"));
        p8a.Children.Add(Chapter(p8a, 6, "质量与密度"));
        books.Add(p8a);

        var p8b = Book("rj-phy-8b", "八下", "八年级", "物理", "人教版", "八下");
        p8b.Children.Add(Chapter(p8b, 7, "力"));
        p8b.Children.Add(Chapter(p8b, 8, "运动和力"));
        p8b.Children.Add(Chapter(p8b, 9, "压强"));
        p8b.Children.Add(Chapter(p8b, 10, "浮力"));
        p8b.Children.Add(Chapter(p8b, 11, "功和机械能"));
        p8b.Children.Add(Chapter(p8b, 12, "简单机械"));
        books.Add(p8b);

        var p9 = Book("rj-phy-9", "九年级", "九年级", "物理", "人教版", "九年级");
        p9.Children.Add(Chapter(p9, 13, "内能"));
        p9.Children.Add(Chapter(p9, 14, "内能的利用"));
        p9.Children.Add(Chapter(p9, 15, "电流和电路"));
        p9.Children.Add(Chapter(p9, 16, "电压 电阻"));
        p9.Children.Add(Chapter(p9, 17, "欧姆定律"));
        p9.Children.Add(Chapter(p9, 18, "电功率"));
        p9.Children.Add(Chapter(p9, 19, "生活用电"));
        p9.Children.Add(Chapter(p9, 20, "电与磁"));
        p9.Children.Add(Chapter(p9, 21, "信息的传递"));
        p9.Children.Add(Chapter(p9, 22, "能源与可持续发展"));
        books.Add(p9);

        // ---------- 人教版 · 初中化学 ----------
        var c9a = Book("rj-chem-9a", "九上", "九年级", "化学", "人教版", "九上");
        c9a.Children.Add(Chapter(c9a, 1, "走进化学世界"));
        c9a.Children.Add(Chapter(c9a, 2, "我们周围的空气"));
        c9a.Children.Add(Chapter(c9a, 3, "物质构成的奥秘"));
        c9a.Children.Add(Chapter(c9a, 4, "自然界的水"));
        c9a.Children.Add(Chapter(c9a, 5, "化学方程式"));
        c9a.Children.Add(Chapter(c9a, 6, "碳和碳的氧化物"));
        c9a.Children.Add(Chapter(c9a, 7, "燃料及其利用"));
        books.Add(c9a);

        var c9b = Book("rj-chem-9b", "九下", "九年级", "化学", "人教版", "九下");
        c9b.Children.Add(Chapter(c9b, 8, "金属和金属材料"));
        c9b.Children.Add(Chapter(c9b, 9, "溶液"));
        c9b.Children.Add(Chapter(c9b, 10, "酸和碱"));
        c9b.Children.Add(Chapter(c9b, 11, "盐 化肥"));
        c9b.Children.Add(Chapter(c9b, 12, "化学与生活"));
        books.Add(c9b);

        // ---------- 人教版（统编）· 初中语文：每册 6 个单元 ----------
        foreach (var (id, vol, grade) in new[]
                 {
                     ("rj-chi-7a", "七上", "七年级"), ("rj-chi-7b", "七下", "七年级"),
                     ("rj-chi-8a", "八上", "八年级"), ("rj-chi-8b", "八下", "八年级"),
                     ("rj-chi-9a", "九上", "九年级"), ("rj-chi-9b", "九下", "九年级"),
                 })
        {
            var b = Book(id, vol, grade, "语文", "人教版", vol);
            for (var u = 1; u <= 6; u++) b.Children.Add(Unit(b, u, ""));
            books.Add(b);
        }

        // ---------- 人教版 · 初中英语（Go for it!）：按 Unit ----------
        var e7a = Book("rj-eng-7a", "七上", "七年级", "英语", "人教版", "七上");
        e7a.Children.Add(NewNode(e7a, "rj-eng-7a-s1", "七上·Starter Unit 1 Good morning!"));
        e7a.Children.Add(NewNode(e7a, "rj-eng-7a-s2", "七上·Starter Unit 2 What's this in English?"));
        e7a.Children.Add(NewNode(e7a, "rj-eng-7a-s3", "七上·Starter Unit 3 What color is it?"));
        e7a.Children.Add(EnglishUnit(e7a, 1, "My name's Gina."));
        e7a.Children.Add(EnglishUnit(e7a, 2, "This is my sister."));
        e7a.Children.Add(EnglishUnit(e7a, 3, "Is this your pencil?"));
        e7a.Children.Add(EnglishUnit(e7a, 4, "Where's my schoolbag?"));
        e7a.Children.Add(EnglishUnit(e7a, 5, "Do you have a soccer ball?"));
        e7a.Children.Add(EnglishUnit(e7a, 6, "Do you like bananas?"));
        e7a.Children.Add(EnglishUnit(e7a, 7, "How much are these socks?"));
        e7a.Children.Add(EnglishUnit(e7a, 8, "When is your birthday?"));
        e7a.Children.Add(EnglishUnit(e7a, 9, "My favorite subject is science."));
        books.Add(e7a);

        var e7b = Book("rj-eng-7b", "七下", "七年级", "英语", "人教版", "七下");
        e7b.Children.Add(EnglishUnit(e7b, 1, "Can you play the guitar?"));
        e7b.Children.Add(EnglishUnit(e7b, 2, "What time do you go to school?"));
        e7b.Children.Add(EnglishUnit(e7b, 3, "How do you get to school?"));
        e7b.Children.Add(EnglishUnit(e7b, 4, "Don't eat in class."));
        e7b.Children.Add(EnglishUnit(e7b, 5, "Why do you like pandas?"));
        e7b.Children.Add(EnglishUnit(e7b, 6, "I'm watching TV."));
        e7b.Children.Add(EnglishUnit(e7b, 7, "It's raining!"));
        e7b.Children.Add(EnglishUnit(e7b, 8, "Is there a post office near here?"));
        e7b.Children.Add(EnglishUnit(e7b, 9, "What does he look like?"));
        e7b.Children.Add(EnglishUnit(e7b, 10, "I'd like some noodles."));
        e7b.Children.Add(EnglishUnit(e7b, 11, "How was your school trip?"));
        e7b.Children.Add(EnglishUnit(e7b, 12, "What did you do last weekend?"));
        books.Add(e7b);

        var e8a = Book("rj-eng-8a", "八上", "八年级", "英语", "人教版", "八上");
        e8a.Children.Add(EnglishUnit(e8a, 1, "Where did you go on vacation?"));
        e8a.Children.Add(EnglishUnit(e8a, 2, "How often do you exercise?"));
        e8a.Children.Add(EnglishUnit(e8a, 3, "I'm more outgoing than my sister."));
        e8a.Children.Add(EnglishUnit(e8a, 4, "What's the best movie theater?"));
        e8a.Children.Add(EnglishUnit(e8a, 5, "Do you want to watch a game show?"));
        e8a.Children.Add(EnglishUnit(e8a, 6, "I'm going to study computer science."));
        e8a.Children.Add(EnglishUnit(e8a, 7, "Will people have robots?"));
        e8a.Children.Add(EnglishUnit(e8a, 8, "How do you make a banana milk shake?"));
        e8a.Children.Add(EnglishUnit(e8a, 9, "Can you come to my party?"));
        e8a.Children.Add(EnglishUnit(e8a, 10, "If you go to the party, you'll have a great time!"));
        books.Add(e8a);

        var e8b = Book("rj-eng-8b", "八下", "八年级", "英语", "人教版", "八下");
        e8b.Children.Add(EnglishUnit(e8b, 1, "What's the matter?"));
        e8b.Children.Add(EnglishUnit(e8b, 2, "I'll help to clean up the city parks."));
        e8b.Children.Add(EnglishUnit(e8b, 3, "Could you please clean your room?"));
        e8b.Children.Add(EnglishUnit(e8b, 4, "Why don't you talk to your parents?"));
        e8b.Children.Add(EnglishUnit(e8b, 5, "What were you doing when the rainstorm came?"));
        e8b.Children.Add(EnglishUnit(e8b, 6, "An old man tried to move the mountains."));
        e8b.Children.Add(EnglishUnit(e8b, 7, "What's the highest mountain in the world?"));
        e8b.Children.Add(EnglishUnit(e8b, 8, "Have you read Treasure Island yet?"));
        e8b.Children.Add(EnglishUnit(e8b, 9, "Have you ever been to a museum?"));
        e8b.Children.Add(EnglishUnit(e8b, 10, "I've had this bike for three years."));
        books.Add(e8b);

        var e9 = Book("rj-eng-9", "九年级", "九年级", "英语", "人教版", "九年级");
        e9.Children.Add(EnglishUnit(e9, 1, "How can we become good learners?"));
        e9.Children.Add(EnglishUnit(e9, 2, "I think that mooncakes are delicious!"));
        e9.Children.Add(EnglishUnit(e9, 3, "Could you please tell me where the restrooms are?"));
        e9.Children.Add(EnglishUnit(e9, 4, "I used to be afraid of the dark."));
        e9.Children.Add(EnglishUnit(e9, 5, "What are the shirts made of?"));
        e9.Children.Add(EnglishUnit(e9, 6, "When was it invented?"));
        e9.Children.Add(EnglishUnit(e9, 7, "Teenagers should be allowed to choose their own clothes."));
        e9.Children.Add(EnglishUnit(e9, 8, "It must belong to Carla."));
        e9.Children.Add(EnglishUnit(e9, 9, "I like music that I can dance to."));
        e9.Children.Add(EnglishUnit(e9, 10, "You're supposed to shake hands."));
        e9.Children.Add(EnglishUnit(e9, 11, "Sad movies make me cry."));
        e9.Children.Add(EnglishUnit(e9, 12, "Life is full of the unexpected."));
        e9.Children.Add(EnglishUnit(e9, 13, "We're trying to save the earth!"));
        e9.Children.Add(EnglishUnit(e9, 14, "I remember meeting all of you in Grade 7."));
        books.Add(e9);

        // ---------- 人教版（统编）· 初中道德与法治：按单元 ----------
        var pol7a = Book("rj-pol-7a", "七上", "七年级", "道德与法治", "人教版", "七上");
        pol7a.Children.Add(Unit(pol7a, 1, "成长的节拍"));
        pol7a.Children.Add(Unit(pol7a, 2, "友谊的天空"));
        pol7a.Children.Add(Unit(pol7a, 3, "师长情谊"));
        pol7a.Children.Add(Unit(pol7a, 4, "生命的思考"));
        books.Add(pol7a);

        var pol7b = Book("rj-pol-7b", "七下", "七年级", "道德与法治", "人教版", "七下");
        pol7b.Children.Add(Unit(pol7b, 1, "青春时光"));
        pol7b.Children.Add(Unit(pol7b, 2, "做情绪情感的主人"));
        pol7b.Children.Add(Unit(pol7b, 3, "在集体中成长"));
        pol7b.Children.Add(Unit(pol7b, 4, "走进法治天地"));
        books.Add(pol7b);

        var pol8a = Book("rj-pol-8a", "八上", "八年级", "道德与法治", "人教版", "八上");
        pol8a.Children.Add(Unit(pol8a, 1, "走进社会生活"));
        pol8a.Children.Add(Unit(pol8a, 2, "遵守社会规则"));
        pol8a.Children.Add(Unit(pol8a, 3, "勇担社会责任"));
        pol8a.Children.Add(Unit(pol8a, 4, "维护国家利益"));
        books.Add(pol8a);

        var pol8b = Book("rj-pol-8b", "八下", "八年级", "道德与法治", "人教版", "八下");
        pol8b.Children.Add(Unit(pol8b, 1, "坚持宪法至上"));
        pol8b.Children.Add(Unit(pol8b, 2, "理解权利义务"));
        pol8b.Children.Add(Unit(pol8b, 3, "人民当家作主"));
        pol8b.Children.Add(Unit(pol8b, 4, "崇尚法治精神"));
        books.Add(pol8b);

        var pol9a = Book("rj-pol-9a", "九上", "九年级", "道德与法治", "人教版", "九上");
        pol9a.Children.Add(Unit(pol9a, 1, "富强与创新"));
        pol9a.Children.Add(Unit(pol9a, 2, "民主与法治"));
        pol9a.Children.Add(Unit(pol9a, 3, "文明与家园"));
        pol9a.Children.Add(Unit(pol9a, 4, "和谐与梦想"));
        books.Add(pol9a);

        var pol9b = Book("rj-pol-9b", "九下", "九年级", "道德与法治", "人教版", "九下");
        pol9b.Children.Add(Unit(pol9b, 1, "我们共同的世界"));
        pol9b.Children.Add(Unit(pol9b, 2, "世界舞台上的中国"));
        pol9b.Children.Add(Unit(pol9b, 3, "走向未来的少年"));
        books.Add(pol9b);

        // ---------- 人教版（统编）· 初中历史：按单元 ----------
        var his7a = Book("rj-his-7a", "七上", "七年级", "历史", "人教版", "七上");
        his7a.Children.Add(Unit(his7a, 1, "史前时期：中国境内早期人类与文明的起源"));
        his7a.Children.Add(Unit(his7a, 2, "夏商周时期：早期国家与社会变革"));
        his7a.Children.Add(Unit(his7a, 3, "秦汉时期：统一多民族国家的建立和巩固"));
        his7a.Children.Add(Unit(his7a, 4, "三国两晋南北朝时期：政权分立与民族交融"));
        books.Add(his7a);

        var his7b = Book("rj-his-7b", "七下", "七年级", "历史", "人教版", "七下");
        his7b.Children.Add(Unit(his7b, 1, "隋唐时期：繁荣与开放的时代"));
        his7b.Children.Add(Unit(his7b, 2, "辽宋夏金元时期：民族关系发展和社会变化"));
        his7b.Children.Add(Unit(his7b, 3, "明清时期：统一多民族国家的巩固与发展"));
        books.Add(his7b);

        var his8a = Book("rj-his-8a", "八上", "八年级", "历史", "人教版", "八上");
        his8a.Children.Add(Unit(his8a, 1, "中国开始沦为半殖民地半封建社会"));
        his8a.Children.Add(Unit(his8a, 2, "近代化的早期探索与民族危机的加剧"));
        his8a.Children.Add(Unit(his8a, 3, "资产阶级民主革命与中华民国的建立"));
        his8a.Children.Add(Unit(his8a, 4, "新民主主义革命的开始"));
        his8a.Children.Add(Unit(his8a, 5, "从国共合作到国共对立"));
        his8a.Children.Add(Unit(his8a, 6, "中华民族的抗日战争"));
        his8a.Children.Add(Unit(his8a, 7, "人民解放战争"));
        his8a.Children.Add(Unit(his8a, 8, "近代经济、社会生活与教育文化事业的发展"));
        books.Add(his8a);

        var his8b = Book("rj-his-8b", "八下", "八年级", "历史", "人教版", "八下");
        his8b.Children.Add(Unit(his8b, 1, "中华人民共和国的成立和巩固"));
        his8b.Children.Add(Unit(his8b, 2, "社会主义制度的建立与社会主义建设的探索"));
        his8b.Children.Add(Unit(his8b, 3, "中国特色社会主义道路"));
        his8b.Children.Add(Unit(his8b, 4, "民族团结与祖国统一"));
        his8b.Children.Add(Unit(his8b, 5, "国防建设与外交成就"));
        his8b.Children.Add(Unit(his8b, 6, "科技文化与社会生活"));
        books.Add(his8b);

        var his9a = Book("rj-his-9a", "九上", "九年级", "历史", "人教版", "九上");
        his9a.Children.Add(Unit(his9a, 1, "古代亚非文明"));
        his9a.Children.Add(Unit(his9a, 2, "古代欧洲文明"));
        his9a.Children.Add(Unit(his9a, 3, "封建时代的欧洲"));
        his9a.Children.Add(Unit(his9a, 4, "封建时代的亚洲国家"));
        his9a.Children.Add(Unit(his9a, 5, "步入近代"));
        his9a.Children.Add(Unit(his9a, 6, "资本主义制度的初步确立"));
        his9a.Children.Add(Unit(his9a, 7, "工业革命和国际共产主义运动的兴起"));
        books.Add(his9a);

        var his9b = Book("rj-his-9b", "九下", "九年级", "历史", "人教版", "九下");
        his9b.Children.Add(Unit(his9b, 1, "殖民地人民的反抗与资本主义制度的扩展"));
        his9b.Children.Add(Unit(his9b, 2, "第二次工业革命和近代科学文化"));
        his9b.Children.Add(Unit(his9b, 3, "第一次世界大战和战后初期的世界"));
        his9b.Children.Add(Unit(his9b, 4, "经济大危机和第二次世界大战"));
        his9b.Children.Add(Unit(his9b, 5, "二战后的世界变化"));
        his9b.Children.Add(Unit(his9b, 6, "走向和平发展的世界"));
        books.Add(his9b);

        // ---------- 人教版 · 初中地理：按章 ----------
        var geo7a = Book("rj-geo-7a", "七上", "七年级", "地理", "人教版", "七上");
        geo7a.Children.Add(Chapter(geo7a, 1, "地球和地图"));
        geo7a.Children.Add(Chapter(geo7a, 2, "陆地和海洋"));
        geo7a.Children.Add(Chapter(geo7a, 3, "天气与气候"));
        geo7a.Children.Add(Chapter(geo7a, 4, "居民与聚落"));
        geo7a.Children.Add(Chapter(geo7a, 5, "发展与合作"));
        books.Add(geo7a);

        var geo7b = Book("rj-geo-7b", "七下", "七年级", "地理", "人教版", "七下");
        geo7b.Children.Add(Chapter(geo7b, 6, "我们生活的大洲——亚洲"));
        geo7b.Children.Add(Chapter(geo7b, 7, "我们邻近的地区和国家"));
        geo7b.Children.Add(Chapter(geo7b, 8, "东半球其他的地区和国家"));
        geo7b.Children.Add(Chapter(geo7b, 9, "西半球的国家"));
        geo7b.Children.Add(Chapter(geo7b, 10, "极地地区"));
        books.Add(geo7b);

        var geo8a = Book("rj-geo-8a", "八上", "八年级", "地理", "人教版", "八上");
        geo8a.Children.Add(Chapter(geo8a, 1, "从世界看中国"));
        geo8a.Children.Add(Chapter(geo8a, 2, "中国的自然环境"));
        geo8a.Children.Add(Chapter(geo8a, 3, "中国的自然资源"));
        geo8a.Children.Add(Chapter(geo8a, 4, "中国的经济发展"));
        books.Add(geo8a);

        var geo8b = Book("rj-geo-8b", "八下", "八年级", "地理", "人教版", "八下");
        geo8b.Children.Add(Chapter(geo8b, 5, "中国的地理差异"));
        geo8b.Children.Add(Chapter(geo8b, 6, "北方地区"));
        geo8b.Children.Add(Chapter(geo8b, 7, "南方地区"));
        geo8b.Children.Add(Chapter(geo8b, 8, "西北地区"));
        geo8b.Children.Add(Chapter(geo8b, 9, "青藏地区"));
        geo8b.Children.Add(Chapter(geo8b, 10, "中国在世界中"));
        books.Add(geo8b);

        // ---------- 人教版 · 初中生物：按单元（全书连续编号） ----------
        var bio7a = Book("rj-bio-7a", "七上", "七年级", "生物", "人教版", "七上");
        bio7a.Children.Add(Unit(bio7a, 1, "生物和生物圈"));
        bio7a.Children.Add(Unit(bio7a, 2, "生物体的结构层次"));
        bio7a.Children.Add(Unit(bio7a, 3, "生物圈中的绿色植物"));
        books.Add(bio7a);

        var bio7b = Book("rj-bio-7b", "七下", "七年级", "生物", "人教版", "七下");
        bio7b.Children.Add(Unit(bio7b, 4, "生物圈中的人"));
        books.Add(bio7b);

        var bio8a = Book("rj-bio-8a", "八上", "八年级", "生物", "人教版", "八上");
        bio8a.Children.Add(Unit(bio8a, 5, "生物圈中的其他生物"));
        bio8a.Children.Add(Unit(bio8a, 6, "生物的多样性及其保护"));
        books.Add(bio8a);

        var bio8b = Book("rj-bio-8b", "八下", "八年级", "生物", "人教版", "八下");
        bio8b.Children.Add(Unit(bio8b, 7, "生物圈中生命的延续和发展"));
        bio8b.Children.Add(Unit(bio8b, 8, "健康地生活"));
        books.Add(bio8b);

        return books;
    }
}
