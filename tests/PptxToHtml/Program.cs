using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Text;
using Nova.Browser;

namespace OfficeToHtmlTest;

/// <summary>
/// Office → HTML 转换的回归测试：现场拼一份最小 pptx / docx / pdf，
/// 转换后逐项检查输出，把 HTML 留在输出目录里便于人工看效果。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // 传一个源文件路径：只转换并输出结果，方便拿真实文件人工核对（不做断言）
        if (args.Length > 0 && File.Exists(args[0]) && !Directory.Exists(args[0]))
            return await ConvertOne(args[0]);

        var dir = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "nova-office-test");
        Directory.CreateDirectory(dir);
        var checks = new List<(string Name, bool Ok)>();

        // ── PPT：占位符继承、图片、表格、分组、主题色 ──
        var pptx = Path.Combine(dir, "sample.pptx");
        BuildSample(pptx);
        var conv = PptxToHtml.Convert(pptx);
        if (!conv.Ok)
        {
            Console.WriteLine("PPT 转换失败：" + conv.Error);
            return 1;
        }
        var html = conv.Html;
        File.WriteAllText(Path.Combine(dir, "sample-ppt.html"), html, new UTF8Encoding(false));
        checks.Add(("PPT 标题取第一页占位符", conv.Title == "分数的意义"));
        checks.Add(("PPT 页数", conv.Slides == 2));
        checks.Add(("PPT 标题位置 64,48", html.Contains("left:64px;top:48px")));
        checks.Add(("PPT 正文继承版式位置 64,168", html.Contains("left:64px;top:168px;width:672px")));
        checks.Add(("PPT 正文颜色", html.Contains("#C00000")));
        checks.Add(("PPT 28pt → 37.33px", html.Contains("font-size:37.33px")));
        checks.Add(("PPT 图片内嵌 base64", html.Contains("data:image/png;base64,")));
        checks.Add(("PPT 表格", html.Contains("<table class=\"tt\">") && html.Contains("第一课时")));
        checks.Add(("PPT 分组坐标映射", html.Contains("分组里的文字")));
        checks.Add(("PPT 第二页背景色", html.Contains("#EEF3FA")));
        checks.Add(("PPT 没有警告", conv.Warnings.Count == 0));

        // ── Word：标题样式、加粗、自动编号、表格、图片 ──
        var docx = Path.Combine(dir, "sample.docx");
        BuildDocx(docx);
        var word = DocxToHtml.Convert(docx);
        if (!word.Ok)
        {
            Console.WriteLine("Word 转换失败：" + word.Error);
            return 1;
        }
        File.WriteAllText(Path.Combine(dir, "sample-docx.html"),
            TeachingDocHtmlProbe(word), new UTF8Encoding(false));
        checks.Add(("Word 标题", word.Title == "分数的意义 · 教学设计"));
        checks.Add(("Word Heading1 → h2", word.BodyHtml.Contains("<h2><span>")));
        checks.Add(("Word 加粗", word.BodyHtml.Contains("font-weight:700;") && word.BodyHtml.Contains("理解分数的意义")));
        checks.Add(("Word 自动编号 1./2.", word.BodyHtml.Contains(">1.<") && word.BodyHtml.Contains(">2.<")));
        checks.Add(("Word 表格", word.BodyHtml.Contains("<table class=\"doc-table\">") && word.BodyHtml.Contains("第一课时")));
        checks.Add(("Word 图片内嵌", word.BodyHtml.Contains("data:image/png;base64,")));

        // ── PDF：整页渲染成图片 ──
        var pdf = Path.Combine(dir, "sample.pdf");
        BuildPdf(pdf);
        var pdfResult = await PdfToHtml.ConvertAsync(pdf);
        checks.Add(("PDF 转换成功", pdfResult.Ok));
        if (pdfResult.Ok)
        {
            checks.Add(("PDF 页数", pdfResult.Pages == 1));
            checks.Add(("PDF 页图内嵌", pdfResult.BodyHtml.Contains("data:image/jpeg;base64,")));
            checks.Add(("PDF 有说明", pdfResult.Warnings.Count > 0));
            File.WriteAllText(Path.Combine(dir, "sample-pdf.html"),
                TeachingDocHtmlProbe(pdfResult), new UTF8Encoding(false));
        }
        else
        {
            Console.WriteLine("PDF 转换失败：" + pdfResult.Error);
        }

        var failed = 0;
        foreach (var (name, ok) in checks)
        {
            Console.WriteLine((ok ? "[通过] " : "[失败] ") + name);
            if (!ok) failed++;
        }
        Console.WriteLine($"输出目录：{dir}");
        return failed == 0 ? 0 : 1;
    }

    private static async Task<int> ConvertOne(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        string html;
        string summary;
        if (ext == ".pptx")
        {
            var r = PptxToHtml.Convert(path);
            if (!r.Ok) { Console.WriteLine("转换失败：" + r.Error); return 1; }
            html = r.Html;
            summary = $"{r.Slides} 页，标题「{r.Title}」";
            foreach (var w in r.Warnings) Console.WriteLine("警告：" + w);
        }
        else if (ext == ".docx")
        {
            var r = DocxToHtml.Convert(path);
            if (!r.Ok) { Console.WriteLine("转换失败：" + r.Error); return 1; }
            html = TeachingDocHtmlProbe(r);
            summary = $"标题「{r.Title}」，正文 {r.BodyHtml.Length / 1024} KB";
            foreach (var w in r.Warnings) Console.WriteLine("警告：" + w);
        }
        else if (ext == ".pdf")
        {
            var r = await PdfToHtml.ConvertAsync(path);
            if (!r.Ok) { Console.WriteLine("转换失败：" + r.Error); return 1; }
            html = TeachingDocHtmlProbe(r);
            summary = $"{r.Pages} 页";
            foreach (var w in r.Warnings) Console.WriteLine("警告：" + w);
        }
        else
        {
            Console.WriteLine("只支持 .pptx / .docx / .pdf");
            return 1;
        }
        var outHtml = Path.ChangeExtension(path, ".html");
        File.WriteAllText(outHtml, html, new UTF8Encoding(false));
        Console.WriteLine($"OK：{summary}，{html.Length / 1024} KB → {outHtml}");
        return 0;
    }

    /// <summary>用主项目同一套 A4 外壳把正文包起来，便于直接看打印效果。</summary>
    private static string TeachingDocHtmlProbe(DocxToHtml.Result r)
        => TeachingDocHtmlProbe(r.Title, r.BodyHtml, DocxToHtml.Css);

    private static string TeachingDocHtmlProbe(PdfToHtml.Result r)
        => TeachingDocHtmlProbe(r.Title, r.BodyHtml, PdfToHtml.Css);

    private static string TeachingDocHtmlProbe(string title, string body, string css)
        => TeachingDocHtml.BuildImported(title, "导入测试", "教案", body, extraCss: css);

    // ══════════════════ 拼一份最小 pptx ══════════════════

    private const string NsP = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string NsA = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string NsR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string NsRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    private static string Head(string root) =>
        $"<{root} xmlns:a=\"{NsA}\" xmlns:r=\"{NsR}\" xmlns:p=\"{NsP}\">";

    private static void BuildSample(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        Add(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="xml" ContentType="application/xml"/>
              <Default Extension="png" ContentType="image/png"/>
            </Types>
            """);
        Add(zip, "ppt/presentation.xml", Head("p:presentation") + """
              <p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rId1"/></p:sldMasterIdLst>
              <p:sldIdLst>
                <p:sldId id="256" r:id="rId2"/>
                <p:sldId id="257" r:id="rId3"/>
              </p:sldIdLst>
              <p:sldSz cx="12192000" cy="6858000"/>
            </p:presentation>
            """);
        Add(zip, "ppt/_rels/presentation.xml.rels", Rels(
            ("rId1", "slideMaster", "slideMasters/slideMaster1.xml"),
            ("rId2", "slide", "slides/slide1.xml"),
            ("rId3", "slide", "slides/slide2.xml")));

        Add(zip, "ppt/slides/slide1.xml", Head("p:sld") + """
              <p:cSld>
                <p:bg><p:bgPr><a:solidFill><a:srgbClr val="FFFFFF"/></a:solidFill></p:bgPr></p:bg>
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                  <p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="2" name="Title 1"/><p:cNvSpPr/><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr>
                    <p:spPr><a:xfrm><a:off x="609600" y="457200"/><a:ext cx="10972800" cy="914400"/></a:xfrm>
                      <a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                    <p:txBody><a:bodyPr anchor="b"/><a:lstStyle/>
                      <a:p><a:r><a:rPr lang="zh-CN" sz="4000" b="1"><a:solidFill><a:srgbClr val="1F3864"/></a:solidFill><a:latin typeface="+mn-lt"/></a:rPr><a:t>分数的意义</a:t></a:r></a:p>
                    </p:txBody>
                  </p:sp>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="3" name="Content"/><p:cNvSpPr/><p:nvPr><p:ph idx="1"/></p:nvPr></p:nvSpPr>
                    <p:spPr><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                    <p:txBody><a:bodyPr/><a:lstStyle/>
                      <a:p><a:pPr><a:buChar char="•"/></a:pPr><a:r><a:rPr lang="zh-CN" sz="2800"><a:solidFill><a:srgbClr val="C00000"/></a:solidFill></a:rPr><a:t>把单位「1」平均分成若干份</a:t></a:r></a:p>
                      <a:p><a:pPr lvl="1"><a:buChar char="–"/></a:pPr><a:r><a:rPr lang="zh-CN" sz="2400"/><a:t>表示其中的一份或几份</a:t></a:r></a:p>
                    </p:txBody>
                  </p:sp>
                  <p:pic>
                    <p:nvPicPr><p:cNvPr id="4" name="Picture 1"/><p:cNvPicPr/><p:nvPr/></p:nvPicPr>
                    <p:blipFill><a:blip r:embed="rId2"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>
                    <p:spPr><a:xfrm><a:off x="8001000" y="4381500"/><a:ext cx="1524000" cy="1524000"/></a:xfrm>
                      <a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                  </p:pic>
                  <p:grpSp>
                    <p:nvGrpSpPr><p:cNvPr id="10" name="Group 1"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                    <p:grpSpPr><a:xfrm><a:off x="609600" y="5486400"/><a:ext cx="4000000" cy="762000"/>
                      <a:chOff x="0" y="0"/><a:chExt cx="4000000" cy="762000"/></a:xfrm></p:grpSpPr>
                    <p:sp>
                      <p:nvSpPr><p:cNvPr id="11" name="Grouped"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                      <p:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="4000000" cy="762000"/></a:xfrm>
                        <a:prstGeom prst="roundRect"><a:avLst/></a:prstGeom>
                        <a:solidFill><a:srgbClr val="FFF2CC"/></a:solidFill>
                        <a:ln w="25400"><a:solidFill><a:srgbClr val="BF9000"/></a:solidFill></a:ln></p:spPr>
                      <p:txBody><a:bodyPr anchor="ctr"/><a:lstStyle/>
                        <a:p><a:pPr algn="ctr"/><a:r><a:rPr lang="zh-CN" sz="2000"/><a:t>分组里的文字</a:t></a:r></a:p>
                      </p:txBody>
                    </p:sp>
                  </p:grpSp>
                </p:spTree>
              </p:cSld>
            </p:sld>
            """);
        Add(zip, "ppt/slides/_rels/slide1.xml.rels", Rels(
            ("rId1", "slideLayout", "../slideLayouts/slideLayout1.xml"),
            ("rId2", "image", "../media/image1.png")));

        Add(zip, "ppt/slides/slide2.xml", Head("p:sld") + """
              <p:cSld>
                <p:bg><p:bgPr><a:solidFill><a:srgbClr val="EEF3FA"/></a:solidFill></p:bgPr></p:bg>
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                  <p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
                  <p:graphicFrame>
                    <p:nvGraphicFramePr><p:cNvPr id="5" name="Table"/><p:cNvGraphicFramePr/><p:nvPr/></p:nvGraphicFramePr>
                    <p:xfrm><a:off x="609600" y="914400"/><a:ext cx="9000000" cy="1800000"/></p:xfrm>
                    <a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/table">
                      <a:tbl>
                        <a:tblGrid><a:gridCol w="4500000"/><a:gridCol w="4500000"/></a:tblGrid>
                        <a:tr h="900000">
                          <a:tc><a:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang="zh-CN" sz="2000" b="1"/><a:t>课时</a:t></a:r></a:p></a:txBody>
                            <a:tcPr><a:solidFill><a:srgbClr val="D9E2F3"/></a:solidFill>
                              <a:lnB w="12700"><a:solidFill><a:srgbClr val="8EAADB"/></a:solidFill></a:lnB></a:tcPr></a:tc>
                          <a:tc><a:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang="zh-CN" sz="2000"/><a:t>第一课时</a:t></a:r></a:p></a:txBody><a:tcPr/></a:tc>
                        </a:tr>
                        <a:tr h="900000">
                          <a:tc><a:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang="zh-CN" sz="2000"/><a:t>目标</a:t></a:r></a:p></a:txBody><a:tcPr/></a:tc>
                          <a:tc><a:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang="zh-CN" sz="2000"/><a:t>认识分数单位</a:t></a:r></a:p></a:txBody><a:tcPr/></a:tc>
                        </a:tr>
                      </a:tbl>
                    </a:graphicData></a:graphic>
                  </p:graphicFrame>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="6" name="Summary"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                    <p:spPr><a:xfrm><a:off x="609600" y="3200400"/><a:ext cx="9000000" cy="762000"/></a:xfrm>
                      <a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                    <p:txBody><a:bodyPr/><a:lstStyle/>
                      <a:p><a:r><a:rPr lang="zh-CN" sz="2400" i="1"/><a:t>小结：先分再取</a:t></a:r></a:p>
                    </p:txBody>
                  </p:sp>
                </p:spTree>
              </p:cSld>
            </p:sld>
            """);
        Add(zip, "ppt/slides/_rels/slide2.xml.rels", Rels(
            ("rId1", "slideLayout", "../slideLayouts/slideLayout1.xml")));

        Add(zip, "ppt/slideLayouts/slideLayout1.xml", Head("p:sldLayout") + """
              <p:cSld name="Title and Content">
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                  <p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="2" name="Title 1"/><p:cNvSpPr/><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr>
                    <p:spPr><a:xfrm><a:off x="609600" y="365125"/><a:ext cx="10972800" cy="1325563"/></a:xfrm></p:spPr>
                  </p:sp>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="3" name="Content"/><p:cNvSpPr/><p:nvPr><p:ph idx="1"/></p:nvPr></p:nvSpPr>
                    <p:spPr><a:xfrm><a:off x="609600" y="1600200"/><a:ext cx="6400800" cy="3657600"/></a:xfrm></p:spPr>
                  </p:sp>
                </p:spTree>
              </p:cSld>
              <p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2"
                        accent1="accent1" accent2="accent2" accent3="accent3"
                        accent4="accent4" accent5="accent5" accent6="accent6"
                        hlink="hlink" folHlink="folHlink"/>
            </p:sldLayout>
            """);
        Add(zip, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", Rels(
            ("rId1", "slideMaster", "../slideMasters/slideMaster1.xml")));

        Add(zip, "ppt/slideMasters/slideMaster1.xml", Head("p:sldMaster") + """
              <p:cSld>
                <p:bg><p:bgPr><a:solidFill><a:srgbClr val="FFFFFF"/></a:solidFill></p:bgPr></p:bg>
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                  <p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
                </p:spTree>
              </p:cSld>
              <p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2"
                        accent1="accent1" accent2="accent2" accent3="accent3"
                        accent4="accent4" accent5="accent5" accent6="accent6"
                        hlink="hlink" folHlink="folHlink"/>
            </p:sldMaster>
            """);
        Add(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels", Rels(
            ("rId1", "theme", "../theme/theme1.xml")));

        Add(zip, "ppt/theme/theme1.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" name="Office">
              <a:themeElements>
                <a:clrScheme name="Office">
                  <a:dk1><a:sysClr val="windowText" lastClr="000000"/></a:dk1>
                  <a:lt1><a:sysClr val="window" lastClr="FFFFFF"/></a:lt1>
                  <a:dk2><a:srgbClr val="44546A"/></a:dk2>
                  <a:lt2><a:srgbClr val="E7E6E6"/></a:lt2>
                  <a:accent1><a:srgbClr val="4472C4"/></a:accent1>
                  <a:accent2><a:srgbClr val="ED7D31"/></a:accent2>
                  <a:accent3><a:srgbClr val="A5A5A5"/></a:accent3>
                  <a:accent4><a:srgbClr val="FFC000"/></a:accent4>
                  <a:accent5><a:srgbClr val="5B9BD5"/></a:accent5>
                  <a:accent6><a:srgbClr val="70AD47"/></a:accent6>
                  <a:hlink><a:srgbClr val="0563C1"/></a:hlink>
                  <a:folHlink><a:srgbClr val="954F72"/></a:folHlink>
                </a:clrScheme>
                <a:fontScheme name="Office">
                  <a:majorFont><a:latin typeface="Calibri Light"/><a:ea typeface=""/><a:cs typeface=""/></a:majorFont>
                  <a:minorFont><a:latin typeface="Calibri"/><a:ea typeface=""/><a:cs typeface=""/></a:minorFont>
                </a:fontScheme>
                <a:fmtScheme name="Office">
                  <a:fillStyleLst/><a:lnStyleLst/><a:effectStyleLst/><a:bgFillStyleLst/>
                </a:fmtScheme>
              </a:themeElements>
            </a:theme>
            """);

        var entry = zip.CreateEntry("ppt/media/image1.png");
        using var stream = entry.Open();
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(0xC0, 0x00, 0x00));
            g.FillEllipse(Brushes.White, 8, 8, 16, 16);
        }
        bmp.Save(stream, ImageFormat.Png);
    }

    private static void Add(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string Rels(params (string Id, string Type, string Target)[] items)
    {
        var sb = new StringBuilder();
        sb.Append($"<Relationships xmlns=\"{NsRel}\">");
        foreach (var (id, type, target) in items)
            sb.Append($"<Relationship Id=\"{id}\" " +
                      $"Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/{type}\" " +
                      $"Target=\"{target}\"/>");
        sb.Append("</Relationships>");
        return sb.ToString();
    }

    // ══════════════════ 拼一份最小 docx ══════════════════

    private const string NsW = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string NsPic = "http://schemas.openxmlformats.org/drawingml/2006/picture";
    private const string NsWp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";

    private static void BuildDocx(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        Add(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="xml" ContentType="application/xml"/>
              <Default Extension="png" ContentType="image/png"/>
            </Types>
            """);

        Add(zip, "word/document.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <w:document xmlns:w="{NsW}"
                        xmlns:r="{NsR}"
                        xmlns:a="{NsA}"
                        xmlns:pic="{NsPic}"
                        xmlns:wp="{NsWp}">
              <w:body>
                <w:p>
                  <w:pPr><w:pStyle w:val="Heading1"/></w:pPr>
                  <w:r><w:t>分数的意义 · 教学设计</w:t></w:r>
                </w:p>
                <w:p>
                  <w:r><w:t xml:space="preserve">教学目标：</w:t></w:r>
                  <w:r><w:rPr><w:b/></w:rPr><w:t>理解分数的意义</w:t></w:r>
                </w:p>
                <w:p>
                  <w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="1"/></w:numPr></w:pPr>
                  <w:r><w:t>第一课时：认识分数</w:t></w:r>
                </w:p>
                <w:p>
                  <w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="1"/></w:numPr></w:pPr>
                  <w:r><w:t>第二课时：分数单位</w:t></w:r>
                </w:p>
                <w:tbl>
                  <w:tr>
                    <w:tc><w:tcPr><w:shd w:val="clear" w:fill="D9E2F3"/></w:tcPr>
                      <w:p><w:r><w:t>课时</w:t></w:r></w:p></w:tc>
                    <w:tc><w:p><w:r><w:t>第一课时</w:t></w:r></w:p></w:tc>
                  </w:tr>
                  <w:tr>
                    <w:tc><w:p><w:r><w:t>目标</w:t></w:r></w:p></w:tc>
                    <w:tc><w:p><w:r><w:t>认识分数单位</w:t></w:r></w:p></w:tc>
                  </w:tr>
                </w:tbl>
                <w:p>
                  <w:r>
                    <w:drawing>
                      <wp:inline>
                        <wp:extent cx="914400" cy="685800"/>
                        <a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture">
                          <pic:pic>
                            <pic:nvPicPr><pic:cNvPr id="1" name="pic"/><pic:cNvPicPr/></pic:nvPicPr>
                            <pic:blipFill><a:blip r:embed="rId2"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>
                            <pic:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="914400" cy="685800"/></a:xfrm>
                              <a:prstGeom prst="rect"><a:avLst/></a:prstGeom></pic:spPr>
                          </pic:pic>
                        </a:graphicData></a:graphic>
                      </wp:inline>
                    </w:drawing>
                  </w:r>
                </w:p>
                <w:sectPr/>
              </w:body>
            </w:document>
            """);

        Add(zip, "word/_rels/document.xml.rels", Rels(
            ("rId1", "styles", "styles.xml"),
            ("rId2", "image", "media/pic.png")));

        Add(zip, "word/styles.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <w:styles xmlns:w="{NsW}">
              <w:style w:type="paragraph" w:styleId="Heading1">
                <w:name w:val="heading 1"/>
              </w:style>
              <w:style w:type="paragraph" w:styleId="Heading2">
                <w:name w:val="heading 2"/>
              </w:style>
            </w:styles>
            """);

        Add(zip, "word/numbering.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <w:numbering xmlns:w="{NsW}">
              <w:abstractNum w:abstractNumId="0">
                <w:lvl w:ilvl="0">
                  <w:start w:val="1"/>
                  <w:numFmt w:val="decimal"/>
                </w:lvl>
              </w:abstractNum>
              <w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num>
            </w:numbering>
            """);

        var entry = zip.CreateEntry("word/media/pic.png");
        using var stream = entry.Open();
        using var bmp = new Bitmap(64, 48);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(0xFF, 0xF2, 0xCC));
            g.FillEllipse(Brushes.SteelBlue, 8, 8, 32, 32);
        }
        bmp.Save(stream, ImageFormat.Png);
    }

    // ══════════════════ 拼一份最小 PDF ══════════════════

    /// <summary>手写一份单页 PDF（Helvetica 一行字），用来验证 Windows.Data.Pdf 渲染链路。</summary>
    private static void BuildPdf(string path)
    {
        var content = "BT /F1 24 Tf 72 760 Td (Hello PDF) Tj ET";
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] " +
            "/Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };

        var sb = new StringBuilder();
        sb.Append("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(sb.Length);
            sb.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = sb.Length;
        sb.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) sb.Append($"{offset:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(sb.ToString()));
    }
}
