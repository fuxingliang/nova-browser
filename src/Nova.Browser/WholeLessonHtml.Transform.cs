namespace Nova.Browser;

/// <summary>
/// 图形变换动画（translate / spin / dilate）的「像」生成器。
/// 灵犀只写原图 + 变换参数；像的点与图元在投影期由 Nova 生成（坐标仍归运行时解算器），
/// 模型与 sidecar 不存 gen 产物（Normalize 会清掉），所以反复保存 / 编辑不会叠出第二份像。
/// 生成点用新构造点类型 translate / spin / dilate（src + 参数），drawGeo 的六轮解算每帧重算，
/// 因此与滑块联动同页时像也跟着动。
/// </summary>
internal static class GeoTransform
{
    public const string Prime = "′";

    public static bool IsXform(string? anim) =>
        anim is "translate" or "spin" or "dilate";

    /// <summary>投影用：原图 + 生成的像（模型本身不存 gen，保存幂等）。</summary>
    public static (List<GeoShape> Shapes, List<GeoObject> Objects) WithGen(WholeBlock b)
    {
        var (go, gs) = Gen(b);
        return (b.Shapes.Concat(gs).ToList(), b.Objects.Concat(go).ToList());
    }

    /// <summary>可被变换的图元类型（坐标轴 / 数轴 / 函数图像不变换，与板书缩放同约定）。</summary>
    public static bool Transformable(string? type) =>
        type is "point" or "segment" or "line" or "ray" or "polygon" or "polyline" or "rect" or "circle" or "arc";

    public static (List<GeoObject> Objs, List<GeoShape> Shapes) Gen(WholeBlock b)
    {
        var objs = new List<GeoObject>();
        var shapes = new List<GeoShape>();
        var kind = (b.Anim ?? "").ToLowerInvariant();
        if (!IsXform(kind)) return (objs, shapes);
        var step = b.Step > 0 ? b.Step : 2;
        var angle = kind == "spin" ? (b.Angle != 0 ? b.Angle : b.Sweep) : 0;
        var k = kind == "dilate" ? b.K : 0;

        // 需要生成像的点：图元 names / 单点 label / 圆心名
        var srcs = new List<string>();
        void AddSrc(string? n)
        {
            n = (n ?? "").Trim();
            if (n.Length > 0 && !srcs.Contains(n)) srcs.Add(n);
        }
        foreach (var sh in b.Shapes)
        {
            if (!Transformable(sh.Type) || sh.Fixed) continue;
            foreach (var n in sh.Names) AddSrc(n);
            if (sh.Type == "point") AddSrc(sh.Label);
            if (sh.Type is "circle" or "arc") AddSrc(sh.Center);
        }
        foreach (var n in srcs)
        {
            var o = new GeoObject { Id = n + Prime, Type = kind, Src = n, Gen = true, Center = b.Center };
            if (kind == "translate")
            {
                o.A = b.From; o.B = b.To; o.Dx = b.Dx; o.Dy = b.Dy;
            }
            else if (kind == "spin") o.Ang = angle;
            else o.K = k;
            objs.Add(o);
        }

        foreach (var sh in b.Shapes)
        {
            if (!Transformable(sh.Type) || sh.Fixed) continue;
            var g = new GeoShape
            {
                Type = sh.Type,
                Gen = true,
                Step = step,
                Until = sh.Until,
                Color = sh.Color,
                Width = sh.Width,
                Dot = sh.Dot,
                Dash = sh.Dash,
                Names = sh.Names.Select(n => n.Length > 0 ? n + Prime : n).ToList(),
                Labels = sh.Labels.Select(n => n.Length > 0 ? n + Prime : n).ToList(),
                Label = sh.Label.Length > 0 ? sh.Label + Prime : "",
                Center = sh.Center.Length > 0 ? sh.Center + Prime : "",
                Through = sh.Through.Select(n => n.Length > 0 ? n + Prime : n).ToList(),
                Near = sh.Near.Length > 0 ? sh.Near + Prime : "",
                R = sh.R,
                FromDeg = sh.FromDeg,
                ToDeg = sh.ToDeg,
                Span = sh.Span,
                Major = sh.Major,
            };
            if (kind == "dilate") g.R = sh.R * Math.Abs(k);
            if (kind == "spin") { g.FromDeg = sh.FromDeg + angle; g.ToDeg = sh.ToDeg + angle; }
            if (kind == "dilate" && k < 0) { g.FromDeg = sh.FromDeg + 180; g.ToDeg = sh.ToDeg + 180; }
            shapes.Add(g);
        }
        return (objs, shapes);
    }
}