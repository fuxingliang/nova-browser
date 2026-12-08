using System.Text;

namespace Nova.Browser;

/// <summary>
/// 新授课的「课型 = 一组教学动作」。课型不是提示词文案，而是数据：
/// 动作序列驱动提纲与逐环节提示词，课型验收也照这份数据查。
/// 复习课 / 习题课 / 试卷讲评沿用现有骨架，不在这里。
/// </summary>
public sealed class LessonTypeSpec
{
    public string Name { get; init; } = "";
    /// <summary>教学动作序列：提纲的环节要按这个顺序展开（相邻动作可合并，但不能缺）。</summary>
    public string[] Actions { get; init; } = [];
    /// <summary>课型验收：每项是一组同义写法，用 | 分隔；全课文本里一项都没出现就提示。</summary>
    public string[] MustHave { get; init; } = [];
    /// <summary>写进提纲提示词的硬约束。</summary>
    public string Rule { get; init; } = "";
    /// <summary>写进逐环节提示词的提醒。</summary>
    public string CycleRule { get; init; } = "";
    /// <summary>允许没有例题的结构页（章起始课）。</summary>
    public bool AllowNoProblemPages { get; init; }
    /// <summary>模型可能给出的别名（找课型时按归一化比较）。</summary>
    public string[] Aliases { get; init; } = [];
}

public static class LessonTypeCatalog
{
    /// <summary>「自动判定」= 先让模型判课型再出提纲。</summary>
    public const string Auto = "自动判定";

    public static readonly LessonTypeSpec Concept = new()
    {
        Name = "概念形成课",
        Actions = ["情境冲突", "归纳共性", "定义与符号", "反例辨析", "例题", "变式", "小结"],
        MustHave = ["反例", "定义"],
        Rule = "「反例辨析」不能省：至少 1 页把易混的正例 / 反例放在一起对照，让学生看清定义的边界。",
        CycleRule = "概念页只给定义与符号，不要提前把例题讲完；反例页要正例 / 反例对照。",
        Aliases = ["概念课", "概念形成"],
    };

    public static readonly LessonTypeSpec Rule = new()
    {
        Name = "法则 / 公式课",
        Actions = ["算例对比", "猜规则", "验证", "法则表述", "例题", "变式", "错例纠正", "小结"],
        MustHave = ["错例|纠错", "法则|公式"],
        Rule = "「错例纠正」不能省：至少 1 页给出典型的算错 / 用错条件的例子并当场纠正；法则要由算例猜出再验证，不要一上来直接给结论。",
        CycleRule = "先给算例让学生猜规则，再验证、再表述；错例页要写清错在哪一步。",
        Aliases = ["法则课", "公式课", "法则公式课", "法则课/公式课"],
    };

    public static readonly LessonTypeSpec Theorem = new()
    {
        Name = "定理证明课",
        Actions = ["情境猜想", "操作 / 测量探究", "条件与结论分离", "证明", "应用", "小结"],
        MustHave = ["证明", "条件", "结论"],
        Rule = "必须把「条件」与「结论」分开写清（至少 1 页）；证明每一步都要有依据；应用环节至少有 1 道正用 + 1 道逆用 / 变式。",
        CycleRule = "条件与结论分开写；证明步骤一步一依据，不要跳步。",
        Aliases = ["定理课", "证明课", "定理证明"],
    };

    public static readonly LessonTypeSpec Geometry = new()
    {
        Name = "图形与变换课",
        Actions = ["观察", "动手操作", "尺规作图", "说理", "练习", "小结"],
        MustHave = ["作图|尺规|动手", "理由|说理|依据"],
        Rule = "必须有动手操作或尺规作图的页（geo 块 + 作图步骤），并写清「说理」依据；练习至少 1 道作图题。",
        CycleRule = "作图页一页一张图、正文不超过 2 行；图形按 step 分档（先轮廓、再辅助线、最后角标），步骤单独列出；说理要写依据而不是只写结论。",
        Aliases = ["图形变换课", "图形与变换", "作图课", "图形与变换/作图课", "图形课"],
    };

    public static readonly LessonTypeSpec Statistics = new()
    {
        Name = "统计与概率课",
        Actions = ["问题", "收集数据", "整理成图表", "分析", "决策 / 估计", "小结"],
        MustHave = ["数据", "统计图|图表|表格"],
        Rule = "必须体现收集数据 → 整理成表格 / 统计图 → 分析 → 决策 / 估计；数据用 table 块，统计图用 geo 或表格呈现。",
        CycleRule = "数据要具体（给出数值或表格），分析要指向决策，不要停在画完图。",
        Aliases = ["统计课", "概率课", "统计概率课", "统计与概率"],
    };

    public static readonly LessonTypeSpec Modeling = new()
    {
        Name = "建模应用课",
        Actions = ["情境", "审设列", "解", "验", "答", "变式", "小结"],
        MustHave = ["检验|验算|验证", "答"],
        Rule = "必须体现审题设元 → 列式 → 解 → 检验 → 答；「检验」和「答」各写成明确步骤，不能只写到解方程就结束。",
        CycleRule = "审设列要写清设什么、等量关系是什么；结论要回到实际情境作答。",
        Aliases = ["建模课", "应用题课", "建模应用"],
    };

    public static readonly LessonTypeSpec ChapterStart = new()
    {
        Name = "章起始 / 结构课",
        Actions = ["章前图", "知识框架", "前后联系", "学习路径", "小结"],
        MustHave = ["框架|思维导图|知识结构", "联系|位置"],
        Rule = "可以没有例题（允许 1–2 页纯结构页），但必须有章前图 / 本册位置、知识框架（图或表）、前后联系与学习路径。",
        CycleRule = "结构页用 table 或分层文字呈现知识框架（不要硬画思维导图），允许没有例题，但每页都要有具体的结构内容。",
        AllowNoProblemPages = true,
        Aliases = ["章起始课", "结构课", "章节起始课", "章起始", "章结构课"],
    };

    public static IReadOnlyList<LessonTypeSpec> All { get; } =
        [Concept, Rule, Theorem, Geometry, Statistics, Modeling, ChapterStart];

    /// <summary>按显示名 / 别名找课型（忽略空格、全角斜杠与「课」字差异）。</summary>
    public static LessonTypeSpec? Find(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var key = Normalize(name);
        foreach (var spec in All)
        {
            if (Normalize(spec.Name) == key) return spec;
            foreach (var alias in spec.Aliases)
                if (Normalize(alias) == key) return spec;
        }
        return null;
    }

    private static string Normalize(string text) =>
        text.Replace(" ", "").Replace("　", "").Replace("／", "/").Replace("·", "").Trim();

    /// <summary>课型验收：把整课文本摊平，逐项看必须动作有没有出现；返回缺什么（空 = 通过）。</summary>
    public static List<string> Validate(WholeLesson lesson, LessonTypeSpec spec)
    {
        var text = Flatten(lesson);
        var issues = new List<string>();
        foreach (var must in spec.MustHave)
        {
            var any = false;
            foreach (var word in must.Split('|', StringSplitOptions.RemoveEmptyEntries))
                if (text.Contains(word, StringComparison.Ordinal)) { any = true; break; }
            if (!any) issues.Add("缺少「" + must.Split('|')[0] + "」");
        }
        return issues;
    }

    private static string Flatten(WholeLesson lesson)
    {
        var sb = new StringBuilder();
        foreach (var cycle in lesson.Cycles)
        {
            sb.Append(cycle.Label).Append('\n');
            foreach (var slide in cycle.Slides)
            {
                sb.Append(slide.Title).Append('\n');
                foreach (var b in slide.Blocks)
                {
                    sb.Append(b.Text).Append(' ').Append(b.Badge).Append(' ').Append(b.Caption).Append(' ');
                    if (b.Items.Count > 0) sb.AppendJoin(' ', b.Items).Append(' ');
                }
                foreach (var rev in slide.Reveal) sb.Append(rev.Content).Append(' ');
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }
}
