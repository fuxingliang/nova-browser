namespace Nova.Acceptance;

/// <summary>验收用固定课件夹具：4 页（定义 / 演示 / 表格练习 / 带 3 条揭示卡的培优页），覆盖常见页型与版面压力。</summary>
internal static class Fixtures
{
    public const string AidFileName = "acceptance-demo.html";
    public const string BaseTitle = "第六章第2课时 · 点、线、面、体";
    public const string ChapterName = "第六章 几何图形初步";

    public const string BaseDeck = """
meta:
  title: "第六章第2课时 · 点、线、面、体"
  grade: "七年级"
  subject: "数学"
  textbook: "人教版（2024）七年级数学上册"
  chapter: "第六章 几何图形初步"
  minutes: 45
slides:
  - title: "点、线、面、体"
    type: define
    cycle: "探究新知"
    do: "观察图形，说出点、线、面、体的关系"
    minutes: 5
    stem: "观察长方体与圆柱，说说它们分别由哪些面围成。"
    reveals:
      - "长方体由 6 个平面围成；圆柱由 2 个平面和 1 个曲的面围成"
  - title: "面动成体"
    type: demo
    cycle: "探究新知"
    do: "想一想，转一转"
    minutes: 5
    stem: "长方形绕它的一条边旋转一周，得到什么几何体？"
    reveals:
      - "圆柱"
  - title: "长方体纸盒的尺寸"
    type: practice
    cycle: "当堂练习"
    do: "读表说出两个纸盒的长宽高"
    minutes: 4
    stem: "表 4.2-1 给出了两个长方体纸盒的尺寸，先读表再回答。"
    table:
      caption: "表 4.2-1　长方体纸盒的尺寸"
      head:
        - ["类型", "长/cm", "宽/cm", "高/cm"]
      rows:
        - ["小纸盒", "\(a\)", "\(b\)", "\(c\)"]
        - ["大纸盒", "\(1.5a\)", "\(2b\)", "\(2c\)"]
  - title: "培优：截面可能是什么形状"
    type: practice
    cycle: "当堂练习"
    do: "先想截法，再推理"
    minutes: 4
    core: true
    stem: "用一个平面去截正方体，截面上的图形是什么多边形？可能是七边形吗？说说你的理由。"
    reveals:
      - "三角形、四边形、五边形、六边形都可以（分别截过 3、4、5、6 个面）"
      - "七边形**不可能**：截面最多 6 条边，因为正方体只有 6 个面"
      - "截面的边数 = 平面与正方体相交的面数"
""";

    /// <summary>带外部教具的夹具：用于确定性验证「带揭示卡的页面教具不被压扁 / 裁切」。</summary>
    public static string RenderDeckWithEmbed => BaseDeck.TrimEnd() + "\n" +
        "    embed: {src: \"assets/教具/" + AidFileName + "\", caption: \"拖动画布：左右移平面，看截面变几边形\", layout: bottom, height: 0.44}\n";
}
