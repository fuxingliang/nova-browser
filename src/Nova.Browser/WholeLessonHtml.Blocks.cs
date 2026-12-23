using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nova.Browser;

public static partial class WholeLessonHtml
{
    private static object BlockData(WholeBlock b) => b.Type switch
    {
        "problem" => new { type = "problem", text = b.Text, badge = b.Badge, scale = b.Scale, font = b.Font, color = b.Color, step = b.Step },
        "box" => new { type = "box", caption = b.Caption, items = b.Items, scale = b.Scale, font = b.Font, color = b.Color, step = b.Step },
        "image" => new { type = "image", src = b.Src, caption = b.Caption, scale = b.Scale, font = b.Font, color = b.Color, step = b.Step },
        "video" => new { type = "video", src = b.Src, caption = b.Caption, scale = b.Scale, font = b.Font, color = b.Color, step = b.Step },
        "audio" => new { type = "audio", src = b.Src, caption = b.Caption, scale = b.Scale, font = b.Font, color = b.Color, step = b.Step },
        "geo" => new
        {
            type = "geo", caption = b.Caption,
            shapes = GeoTransform.WithGen(b).Shapes.Select(x => new
            {
                type = x.Type, pts = x.Pts, names = x.Names, label = x.Label, labels = x.Labels,
                expr = x.Expr, range = x.Range, step = x.Step, until = x.Until, dash = x.Dash, major = x.Major,
                center = x.Center, r = x.R, from = x.FromDeg, to = x.ToDeg,
                through = x.Through, near = x.Near, span = x.Span, color = x.Color,
                width = x.Width, dot = x.Dot, gen = x.Gen, @fixed = x.Fixed,
                labelDx = x.LabelDx, labelDy = x.LabelDy,
            }).ToList(),
            objects = GeoTransform.WithGen(b).Objects.Select(o => new
            {
                id = o.Id, type = o.Type, a = o.A, b = o.B, p = o.P,
                line = o.Line, l1 = o.L1, l2 = o.L2, x = o.X, y = o.Y,
                c1 = o.C1, c2 = o.C2, r1 = o.R1, r2 = o.R2,
                through1 = o.Through1, through2 = o.Through2, side = o.Side, center = o.Center,
                ratio = o.Ratio, xExpr = o.XExpr, yExpr = o.YExpr,
                src = o.Src, dx = o.Dx, dy = o.Dy, ang = o.Ang, k = o.K,
                orbit = o.Orbit is null ? null : new { center = o.Orbit.Center, r = o.Orbit.R, deg = o.Orbit.Deg },
            }).ToList(),
            marks = b.Marks.Select(m => new
            {
                type = m.Type, at = m.At, from = m.From, to = m.To, label = m.Label, side = m.Side, step = m.Step,
                until = m.Until,
                radius = m.Radius, color = m.Color, labelDx = m.LabelDx, labelDy = m.LabelDy,
            }).ToList(),
            anim = b.Anim, duration = b.Duration, preset = b.Preset,
            r = b.R, h = b.H, r1 = b.R1, r2 = b.R2,
            sweep = b.Sweep, endLabel = b.EndLabel, axis = b.Axis,
            side = b.Side, foldAngle = b.FoldAngle, overlap = b.Overlap,
            net = b.Net, dims = b.NetDims, which = b.NetWhich, mode = b.NetMode,
            cells = b.Cells,
            angle = b.Angle, center = b.Center, dx = b.Dx, dy = b.Dy, from = b.From, to = b.To, k = b.K,
            crease = b.Crease is null ? null : new
            {
                perpBisector = b.Crease.PerpBisector, vertex = b.Crease.Vertex, onto = b.Crease.Onto,
                through = b.Crease.Through, near = b.Crease.Near, side = b.Crease.Side,
            },
            scale = b.Scale, font = b.Font, color = b.Color, step = b.Step,
        },
        "cols" => new
        {
            type = "cols",
            columns = (b.Columns ?? []).Select(c => new
            {
                title = c.Title, text = c.Text, tone = c.Tone, img = c.Img, caption = c.Caption,
            }).ToList(),
            scale = b.Scale, font = b.Font, color = b.Color, step = b.Step,
        },
        _ => new { type = "text", style = string.IsNullOrEmpty(b.Style) ? "bullets" : b.Style, text = b.Text, items = b.Items, scale = b.Scale, font = b.Font, color = b.Color, step = b.Step },
    };

    /// <summary>表格列数：按 span 累加（双层表头时不能用 row.Count）。</summary>
    public static int TableCols(IReadOnlyList<WholeTableCell>? row)
        => row is null ? 0 : row.Sum(c => Math.Max(1, c?.Span ?? 1));

    /// <summary>表格整理：格子去空白、span 夹回 1–7、数据行不许跨列、对齐只认三种（列数不符补 center）。</summary>
    internal static WholeTable? NormalizeTable(WholeTable? t)
    {
        if (t is null) return null;
        t.Caption = (t.Caption ?? "").Trim();
        t.Note = (t.Note ?? "").Trim();
        var head = (t.Head ?? [])
            .Where(r => r is not null)
            .Take(2)
            .Select(r => r.Where(c => c is not null).Select(c => new WholeTableCell
            {
                T = (c.T ?? "").Trim(),
                Span = Math.Clamp(c.Span <= 0 ? 1 : c.Span, 1, 7),
            }).ToList())
            .Where(r => r.Count > 0)
            .ToList();
        var rows = (t.Rows ?? [])
            .Where(r => r is not null)
            .Take(8)
            .Select(r => r.Where(c => c is not null).Select(c => new WholeTableCell
            {
                T = (c.T ?? "").Trim(),
                Span = 1,   // 数据行不跨列（规范 §二）
            }).ToList())
            .Where(r => r.Count > 0)
            .ToList();
        if (head.Count == 0 && rows.Count == 0) return null;
        // 规范 §二默认值：head 省略时第一行 rows 当表头渲染（加粗 + 浅蓝底）
        if (head.Count == 0 && rows.Count >= 2)
        {
            head = rows.Take(1).Select(r => r.Select(c => new WholeTableCell { T = c.T, Span = 1 }).ToList()).ToList();
            rows = rows.Skip(1).ToList();
        }
        t.Head = head;
        t.Rows = rows;
        var cols = TableCols(head.Count > 0 ? head[0] : rows[0]);
        var align = new List<string>();
        foreach (var a in t.Align ?? [])
        {
            var v = (a ?? "").Trim().ToLowerInvariant();
            if (v is not ("left" or "center" or "right")) v = "";
            align.Add(v);
        }
        while (align.Count < cols) align.Add("");
        t.Align = align.Take(cols).ToList();
        t.Highlight ??= new WholeTableHighlight();
        t.Highlight.Rows = (t.Highlight.Rows ?? []).Where(x => x > 0).ToList();
        t.Highlight.Cols = (t.Highlight.Cols ?? []).Where(x => x > 0).ToList();
        t.Highlight.Cells = (t.Highlight.Cells ?? []).Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => (x ?? "").Trim()).ToList();
        return t;
    }

    /// <summary>卡片小图允许的图元 / 标注（与 DeckPlan.Check 的白名单同源）。</summary>
    private static readonly string[] CardGeoShapes =
        ["point", "segment", "line", "ray", "polygon", "polyline", "rect", "circle", "arc"];
    private static readonly string[] CardGeoMarks = ["angle", "right", "tick"];

    /// <summary>
    /// 播放数据里的卡片小图：只下发白名单内容（点只认 point + 字面 x/y，去掉 anim / step），
    /// 模型写歪了也不会把构造点 / 动画带进迷你画布；不合规由 DeckPlan.Check 报错。
    /// </summary>
    private static object? CardGeoPayload(WholeCardGeo? g)
    {
        if (g is null) return null;
        var objects = (g.Objects ?? [])
            .Where(o => o is not null && string.Equals((o.Type ?? "point").Trim(), "point", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(o.XExpr) && string.IsNullOrWhiteSpace(o.YExpr) && o.Orbit is null)
            .Take(16)
            .Select(o => new { id = o.Id, type = "point", x = o.X, y = o.Y })
            .ToList();
        var shapes = (g.Shapes ?? [])
            .Where(sh => sh is not null && CardGeoShapes.Contains((sh.Type ?? "").Trim().ToLowerInvariant()))
            .Take(24)
            .Select(sh => new
            {
                type = (sh.Type ?? "").Trim().ToLowerInvariant(),
                pts = sh.Pts, names = sh.Names, labels = sh.Labels, label = sh.Label,
                dash = sh.Dash, center = sh.Center, r = sh.R, from = sh.FromDeg, to = sh.ToDeg,
                through = sh.Through, near = sh.Near, span = sh.Span,
                color = sh.Color, width = sh.Width, dot = sh.Dot,
                labelDx = sh.LabelDx, labelDy = sh.LabelDy,
            })
            .ToList();
        var marks = (g.Marks ?? [])
            .Where(m => m is not null && CardGeoMarks.Contains((m.Type ?? "").Trim().ToLowerInvariant()))
            .Take(12)
            .Select(m => new
            {
                type = (m.Type ?? "").Trim().ToLowerInvariant(),
                at = m.At, from = m.From, to = m.To, label = m.Label,
                side = m.Side, radius = m.Radius, color = m.Color,
                labelDx = m.LabelDx, labelDy = m.LabelDy,
            })
            .ToList();
        if (shapes.Count == 0 && marks.Count == 0) return null;
        return new { caption = g.Caption, objects, shapes, marks };
    }
}
