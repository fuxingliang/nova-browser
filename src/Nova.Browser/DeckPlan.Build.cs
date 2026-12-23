using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Nova.Browser;

public static partial class DeckPlan
{
    /// <summary>
    /// 把规划落到本环节的页上，并补齐每页的课堂动作字段。
    /// 默认只补空字段，不覆盖模型已经写好的内容；可以重复调用（幂等）。
    /// <paramref name="trustPlan"/> 为 true 时（老师导入的规划）以规划为准。
    /// </summary>
    public static void FillCycle(WholeCycle cycle, IReadOnlyList<PagePlan>? plan, bool isLast, bool trustPlan = false)
    {
        for (var i = 0; i < cycle.Slides.Count; i++)
        {
            var s = cycle.Slides[i];
            var p = plan is not null && i < plan.Count ? plan[i] : null;
            if (p is not null)
            {
                if (s.Title.Length == 0 && p.Title.Length > 0) s.Title = p.Title;
                if (p.BoxCaption.Length > 0) s.BoxCaption = p.BoxCaption;
                if (p.Type.Length > 0 && (trustPlan || string.IsNullOrEmpty(s.Type))) s.Type = p.Type;
                if (p.Do.Length > 0 && (trustPlan || s.Do.Length == 0)) s.Do = p.Do;
                if (p.Minutes > 0 && (trustPlan || s.Minutes <= 0)) s.Minutes = p.Minutes;
                s.Core = s.Core || p.Core;
                if (p.Cut > 0 && (trustPlan || s.Cut == 0)) s.Cut = p.Cut;
                // 导入的拖拽卡：原样落地，不让模型换掉卡片（尤其反例）
                if (p.WidgetBins.Count >= 2 && p.Cards.Count >= 2 && (trustPlan || s.Widget is null))
                {
                    s.Widget = new WholeWidget
                    {
                        Kind = "drag-sort",
                        Bins = new List<string>(p.WidgetBins),
                        Items = p.Cards.Select(c => new WholeWidgetItem
                        {
                            Text = c.Text,
                            Bin = Math.Clamp(c.Bin, -1, p.WidgetBins.Count - 1),
                        }).ToList(),
                    };
                    if (trustPlan || string.IsNullOrEmpty(s.Type)) s.Type = "drag-sort";
                }
                // 导入的滑块探究件：原样落地（常驻交互件，foot并入揭示走闸门）
                if (p.Slider is not null && (trustPlan || s.Widget is null))
                {
                    s.Widget = p.Slider;
                }
                // 导入的揭示（答案 / 规范解答）：原样使用，不采用模型写的解答；on 保留对象绑定，
                // 字号 / 字体 / 语义色按条带到页上（模型可用 reveals[].scale / font / color 调揭示卡）
                if (p.Reveals.Count > 0 && (trustPlan || s.Reveal.Count == 0))
                    s.Reveal = p.Reveals.Select((x, i) => new WholeReveal
                    {
                        Content = x,
                        On = i < p.RevealOn.Count ? p.RevealOn[i] : "",
                        Scale = i < p.RevealScales.Count && p.RevealScales[i] > 0 ? p.RevealScales[i] : 1.0,
                        Font = i < p.RevealFonts.Count ? p.RevealFonts[i] : "",
                        Color = i < p.RevealColors.Count ? p.RevealColors[i] : "",
                    }).ToList();
                // 滑块的不变量结论走揭示闸门：先让学生拖、观察，再点出结论
                if (s.Widget is { Kind: "slider", Foot.Length: > 0 } sw &&
                    !s.Reveal.Any(r => r.Content == sw.Foot))
                    s.Reveal.Add(new WholeReveal { Content = sw.Foot });
                // 导入的插图：原样挂到页上（图片内容由装配阶段按规划目录内嵌）
                if (p.Figures.Count > 0 && (trustPlan || s.Figures.Count == 0))
                    s.Figures = p.Figures.Select(f => new WholeFigure
                    {
                        Id = f.Id, Src = f.Src, Data = f.Data, Caption = f.Caption,
                        Anchor = f.Anchor, Layout = f.Layout, Width = f.Width, Alt = f.Alt, Step = f.Step,
                        AfterBlock = f.AfterBlock,
                    }).ToList();
                // 导入的外部教具（包间）：源路径落页，HTML 正文由装配阶段按规划目录内联
                if (p.Embed is not null && (trustPlan || s.Embed is null))
                    s.Embed = new WholeEmbed
                    {
                        Src = p.Embed.Src, Html = p.Embed.Html, Caption = p.Embed.Caption,
                        Layout = p.Embed.Layout, Height = p.Embed.Height, Alt = p.Embed.Alt, Step = p.Embed.Step,
                        AfterBlock = p.Embed.AfterBlock,
                    };
                // 导入的并列条目（题组 / 多问 / 分层题 / 作业清单）：原样落到页上，
                // 一次性显示、不进揭示——丢了就是丢题，校验器会核对条数
                if (p.ListItems.Count > 0 && (trustPlan || s.Items.Count == 0))
                    s.Items = new List<string>(p.ListItems);
                // 导入的对比卡（恰好两张）：原样落地；footer 是页面底部结论条
                if (p.Compare.Count > 0 && (trustPlan || s.Compare.Count == 0))
                    s.Compare = p.Compare.Select(c => new WholeCompareCard
                    {
                        Head = c.Head, Mark = c.Mark, Tag = c.Tag, Tone = c.Tone,
                        Body = c.Body, Rows = new List<string>(c.Rows), Formula = c.Formula,
                        Result = c.Result, Verdict = c.Verdict,
                    }).ToList();
                if (p.Footer.Length > 0 && (trustPlan || s.Footer.Length == 0))
                    s.Footer = p.Footer;
                // 导入的卡片网格（1–8 张 + vs）：原样落地，布局不在 YAML 里写
                if (p.CardGrid.Count > 0 && (trustPlan || s.CardGrid.Count == 0))
                {
                    s.CardGrid = p.CardGrid.Select(c => new WholeCompareCard
                    {
                        Head = c.Head, Mark = c.Mark, Tag = c.Tag, Tone = c.Tone,
                        Body = c.Body, Rows = new List<string>(c.Rows), Formula = c.Formula,
                        Result = c.Result, Verdict = c.Verdict,
                        Geo = CopyCardGeo(c.Geo),
                    }).ToList();
                    s.CardGridVs = p.CardGridVs;
                    s.CardGridEach = p.CardGridEach;
                }
                // 导入的表格：表头 / 数据行 / 对齐 / 高亮 / 脚注原样落地
                if (p.Table is not null && (trustPlan || s.Table is null))
                {
                    s.Table = new WholeTable
                    {
                        Caption = p.Table.Caption,
                        Note = p.Table.Note,
                        Align = new List<string>(p.Table.Align),
                        Head = CloneTableRows(p.Table.Head),
                        Rows = CloneTableRows(p.Table.Rows),
                        Highlight = new WholeTableHighlight
                        {
                            Rows = new List<int>(p.Table.Highlight.Rows),
                            Cols = new List<int>(p.Table.Highlight.Cols),
                            Cells = new List<string>(p.Table.Highlight.Cells),
                        },
                    };
                }
                // 渲染器插件（renderers/*.js）：数据原样落地（克隆一份，避免多页共用同一个 JsonElement）
                foreach (var (type, data) in p.Plugins)
                {
                    if (!trustPlan && s.PluginData(type) is not null) continue;
                    s.SetPlugin(type, data.Clone());
                }
                // 导入的流程条（steps）：原样落地，步数与每一步的文字都不让模型改写
                if (p.Steps.Count > 0 && (trustPlan || s.Steps.Count == 0))
                    s.Steps = p.Steps.Select(x => new WholeStep
                    {
                        Label = x.Label, Title = x.Title, Formula = x.Formula,
                        Result = x.Result, Note = x.Note,
                    }).ToList();
                if (p.StepsLayout.Length > 0 && (trustPlan || s.StepsLayout.Length == 0))
                    s.StepsLayout = p.StepsLayout;
                // 导入的分配律展开（distribute）：因数 / 每一项 / 动画原样落地
                if (p.Distribute is not null && (trustPlan || s.Distribute is null))
                    s.Distribute = new WholeDistribute
                    {
                        Animate = p.Distribute.Animate,
                        Factor = p.Distribute.Factor,
                        Note = p.Distribute.Note,
                        Terms = p.Distribute.Terms.Select(t => new WholeDistributeTerm
                        {
                            Before = t.Before, After = t.After, Changed = t.Changed,
                        }).ToList(),
                    };
                // 导入的搬家图（moveVisual）：上下两行 + 交叉箭头 + 定义 / 依据原样落地；
                // 有它就替代 reveals 文字（题干也不再单独成块，版式与原型一致：标题 / 学生做 / 图 / 定义 / 依据）
                if (p.MoveVisual is not null && (trustPlan || s.MoveVisual is null))
                    s.MoveVisual = new WholeMoveVisual
                    {
                        Before = p.MoveVisual.Before,
                        After = p.MoveVisual.After,
                        Definition = p.MoveVisual.Definition,
                        Basis = p.MoveVisual.Basis,
                        Moves = p.MoveVisual.Moves.Select(m => new WholeMove { Id = m.Id, Tone = m.Tone }).ToList(),
                    };
                // 导入的题干：按页型放到正文第一块（题干 / 定义 / 指令），模型不得改写
                if (p.Stem.Length > 0 && trustPlan && p.MoveVisual is null)
                {
                    var keep = ApplyStem(s, p.Stem);
                    CleanStemDuplicates(s, p.Stem, keep);
                }
                // 导入的几何图（YAML `geo`）：构造点 / 图元 / 标注原样落地（排在题干之后）
                if (p.Geo is not null && (trustPlan || !s.Blocks.Any(b => b.Type == "geo")))
                    s.Blocks.Add(CopyGeo(p.Geo));
                // 导入的易错对比卡：正确 / 错误两侧原样落地（排在揭示之后，由 CompileSteps 编步）
                if (p.ErrorPair is not null && (trustPlan || s.ErrorPair is null))
                    s.ErrorPair = new WholeErrorPair
                    {
                        Question = p.ErrorPair.Question,
                        Foot = p.ErrorPair.Foot,
                        Right = CopyErrorSide(p.ErrorPair.Right),
                        Wrong = CopyErrorSide(p.ErrorPair.Wrong),
                    };
                // 元素级字号 / 字体（模型调版面用；scale=0 / font 空 = 没写，不覆盖已有设置）
                if (p.ItemsScale > 0) s.ItemsScale = p.ItemsScale;
                if (p.ItemsFont.Length > 0) s.ItemsFont = p.ItemsFont;
                if (p.CompareScale > 0) s.CompareScale = p.CompareScale;
                if (p.CompareFont.Length > 0) s.CompareFont = p.CompareFont;
                if (p.CardGridScale > 0) s.CardGridScale = p.CardGridScale;
                if (p.CardGridFont.Length > 0) s.CardGridFont = p.CardGridFont;
                if (p.FooterScale > 0) s.FooterScale = p.FooterScale;
                if (p.FooterFont.Length > 0) s.FooterFont = p.FooterFont;
                if (p.StepsScale > 0) s.StepsScale = p.StepsScale;
                if (p.StepsFont.Length > 0) s.StepsFont = p.StepsFont;
                if (p.TableScale > 0) s.TableScale = p.TableScale;
                if (p.TableFont.Length > 0) s.TableFont = p.TableFont;
                if (p.DistributeScale > 0) s.DistributeScale = p.DistributeScale;
                if (p.DistributeFont.Length > 0) s.DistributeFont = p.DistributeFont;
                if (p.ErrorPairScale > 0) s.ErrorPairScale = p.ErrorPairScale;
                if (p.ErrorPairFont.Length > 0) s.ErrorPairFont = p.ErrorPairFont;
            }
            Derive(s, isLast);
        }
    }

    /// <summary>
    /// 把导入的题干落到页上：定义页写进 box（重点框），小结 / 作业 / 分层写进一段文字，
    /// 其余页型写进题目块。只改题干本身，不动几何图等其它块。
    /// </summary>
    private static WholeBlock? ApplyStem(WholeSlide s, string stem)
    {
        var type = NormalizeType(s.Type);
        if (type == "cover") return null;   // 封面题干就是标题，不再重复
        if (type == "define")
        {
            // 框题：YAML `boxCaption`（引入 / 方法 / 情境 / 类比…）；没写才用「定义」
            var caption = s.BoxCaption.Length > 0 ? s.BoxCaption : "定义";
            // 兼容模型把框题写进 stem 第一行（旧版 pageYaml 会把 caption 拼进 stem）：去掉重复的框题行
            stem = StripLeadingBoxCaption(stem, caption);
            var box = s.Blocks.FirstOrDefault(b => b.Type == "box");
            if (box is not null)
            {
                box.Items = [stem];
                box.Text = "";
                if (s.BoxCaption.Length > 0) box.Caption = s.BoxCaption;
                else if (box.Caption.Length == 0) box.Caption = "定义";
                return box;
            }
            var nb = new WholeBlock { Type = "box", Caption = caption, Items = [stem] };
            s.Blocks.Insert(0, nb);
            return nb;
        }
        if (type is "summary" or "homework" or "layered")
        {
            var t = s.Blocks.FirstOrDefault(b => b.Type == "text");
            if (t is not null)
            {
                t.Text = stem;
                t.Items.Clear();
                if (string.IsNullOrEmpty(t.Style) || t.Style == "bullets") t.Style = "para";
                return t;
            }
            var nt = new WholeBlock { Type = "text", Style = "para", Text = stem };
            s.Blocks.Insert(0, nt);
            return nt;
        }
        var problem = s.Blocks.FirstOrDefault(b => b.Type == "problem");
        if (problem is not null)
        {
            problem.Text = stem;
            return problem;
        }
        var np = new WholeBlock { Type = "problem", Text = stem };
        s.Blocks.Insert(0, np);
        return np;
    }

    /// <summary>去掉 stem 开头重复的框题行（「定义」/ 自定义 boxCaption），避免定义卡渲染出两行标题。</summary>
    private static string StripLeadingBoxCaption(string stem, string caption)
    {
        if (string.IsNullOrWhiteSpace(stem)) return "";
        var lines = stem.Replace("\r", "").Split('\n').ToList();
        var cap = (caption ?? "").Trim();
        while (lines.Count > 1)
        {
            var first = lines[0].Trim();
            if (first.Length == 0) { lines.RemoveAt(0); continue; }
            if (first == "定义" || (cap.Length > 0 && string.Equals(first, cap, StringComparison.Ordinal)))
            {
                lines.RemoveAt(0);
                continue;
            }
            break;
        }
        return string.Join("\n", lines).Trim();
    }

    /// <summary>
    /// 题干已经由导入的规划定死，把模型自己另写的重复内容清掉：
    /// 多出来的题目块、复述题干数据的段落、「观察 / 判断下列式子」的重复清单。
    /// </summary>
    private static void CleanStemDuplicates(WholeSlide s, string stem, WholeBlock? keep)
    {
        var blocks = s.Blocks;
        var type = NormalizeType(s.Type);
        if (type == "cover") return;   // 封面只有标题，不动模型写的开场
        if (type is "define" or "summary" or "homework")
        {
            // 定义 / 小结 / 作业页不放题目块（这些页的正文是指令或定义）
            blocks.RemoveAll(b => b.Type == "problem" && !ReferenceEquals(b, keep));
        }
        else
        {
            // 一页只留一个题目块（就是题干那块）
            var problems = blocks.Where(b => b.Type == "problem").ToList();
            if (problems.Count > 1)
                blocks.RemoveAll(b => b.Type == "problem" && !ReferenceEquals(b, keep));
        }
        // 复述题干数据的段落：题干里有 2 个以上数字时，段落里撞上 3 个以上就当成改写
        var nums = Regex.Matches(stem, @"\d+(?:\.\d+)?").Select(m => m.Value).Distinct().ToList();
        if (nums.Count >= 2)
        {
            var need = Math.Min(3, nums.Count);
            blocks.RemoveAll(b => b.Type == "text" && !ReferenceEquals(b, keep) && b.Text.Length >= 25 &&
                                  nums.Count(n => b.Text.Contains(n)) >= need);
        }
        // 「观察下列 / 判断下列」的重复式子清单：题干已经把这些式子列出来了
        blocks.RemoveAll(b => b.Type == "box" && !ReferenceEquals(b, keep) &&
            (b.Caption.Contains("观察下列") || b.Caption.Contains("判断下列") || b.Caption.Contains("下列式子")));
    }

    /// <summary>交互页型：只保留拖拽分类。</summary>
    public static bool IsInteractive(string? type) => NormalizeType(type) == "drag-sort";

    /// <summary>规划要求交互页型，但这一页的 widget 缺失或不匹配。</summary>
    public static bool NeedsWidget(WholeSlide s, string plannedType) =>
        IsInteractive(plannedType) &&
        !(s.Widget is { } w && NormalizeType(w.Kind) == NormalizeType(plannedType));

    /// <summary>整课逐页兜底（不依赖规划）。</summary>
    public static void DeriveAll(WholeLesson lesson)
    {
        for (var ci = 0; ci < lesson.Cycles.Count; ci++)
            FillCycle(lesson.Cycles[ci], null, ci == lesson.Cycles.Count - 1);
    }

    /// <summary>单页兜底：页型 / 学生做 / 分钟，全空才补，不覆盖已有值。</summary>
    public static void Derive(WholeSlide s, bool isLast)
    {
        var type = NormalizeType(s.Type);
        if (s.Widget is not null) type = "drag-sort";
        if (type == "drag-sort" && s.Widget is null) type = "";
        if (type.Length == 0) type = InferType(s, isLast);
        s.Type = type;
        if (string.IsNullOrWhiteSpace(s.Do)) s.Do = DefaultDo(type);
        if (s.Minutes <= 0) s.Minutes = 5;
    }

    private static string InferType(WholeSlide s, bool isLast)
    {
        var blocks = s.Blocks ?? [];
        if (blocks.Any(b => b.Type == "problem")) return "practice";
        var title = s.Title ?? "";
        if (title.Contains("小结") || title.Contains("总结")) return "summary";
        if (title.Contains("作业")) return "homework";
        if (title.Contains("情境") || title.Contains("引入")) return "demo";
        return isLast ? "summary" : "generic";
    }

    private static string DefaultDo(string type) => type switch
    {
        "cover" => "看课题，猜一猜今天要解决什么问题。",
        "demo" => "观察情境，说出你看到的变化。",
        "compare" => "左右对照，说出它们的不同。",
        "cardgrid" => "看这几张卡，说出它们的异同。",
        "predict" => "先独立做，做完举手，不急着对答案。",
        "drag-sort" => "把对象拖进对应的筐里，说清理由。",
        "define" => "先用自己的话说一遍，再对照定义。",
        "practice" => "先独立完成，再对照答案。",
        "layered" => "先做必做，再挑战选做。",
        "summary" => "合上内容，说出本节课的关键结论。",
        "homework" => "记下作业要求，标出不会的先问。",
        _ => "看这一页，说说你发现了什么。",
    };

}
