using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nova.Browser;

public static partial class WholeLessonHtml
{
    private static string DeriveTitle(WholeSlide s)
    {
        foreach (var b in s.Blocks)
        {
            if (b.Type == "problem" && b.Text.Length > 0) return Trim(b.Text, 18);
            if (b.Type == "box" && b.Caption.Length > 0) return Trim(b.Caption, 18);
            if (!string.IsNullOrWhiteSpace(b.Text)) return Trim(b.Text, 18);
            if (b.Items.Count > 0) return Trim(b.Items[0], 18);
        }
        return "本页";
    }

    private static string Trim(string text, int max)
    {
        var s = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>易错对比卡的一侧：裁剪字段、去掉空高亮；没有正文返回 null（整块卡片就丢掉）。</summary>
    private static WholeErrorPairSide? NormalizeErrorSide(WholeErrorPairSide? side)
    {
        if (side is null) return null;
        var body = Trim(side.Body, 200);
        if (body.Length == 0) return null;
        return new WholeErrorPairSide
        {
            Head = Trim(side.Head, 20),
            Body = body,
            Why = Trim(side.Why, 80),
            Hl = (side.Hl ?? []).Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim()).Take(4).ToList(),
        };
    }

    /// <summary>旧的「易错：……」文字条：有 errorPair 时不再渲染，避免同一件事说两遍。</summary>
    private static bool IsOldErrorLine(string? content)
    {
        var t = (content ?? "").TrimStart();
        return t.StartsWith("易错", StringComparison.Ordinal) ||
               t.StartsWith("错例", StringComparison.Ordinal);
    }

    /// <summary>搬家图的箭头 / 高亮配色：只认 hot（红）与 accent（蓝）。</summary>
    private static string NormalizeMoveTone(string? tone) => (tone ?? "").Trim().ToLowerInvariant() switch
    {
        "accent" or "blue" or "蓝" or "蓝色" or "b" => "accent",
        _ => "hot",
    };

    /// <summary>
    /// 本地 MathJax（tex-svg.js，离线可用）。教案 / 练习单的公式也复用这一份。
    /// dll 瘦身（1.9.178）：程序里嵌的是 gzip 压缩版（2.1MB → 约 0.66MB），这里读出来解压；
    /// 需要明文库文件时（写同目录 / 内联进单文件）用的也是解压后的这份。
    /// </summary>
    internal static readonly Lazy<string> MathJaxJs = new(() =>
    {
        try
        {
            using var stream = typeof(WholeLessonHtml).Assembly.GetManifestResourceStream("Nova.tex-svg.js.gz");
            if (stream is null) return "";
            using var gz = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionMode.Decompress);
            using var reader = new StreamReader(gz, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    });

    /// <summary>
    /// 公式库的文件名（带内容哈希）：课件不再内嵌 2MB 的 MathJax，而是引用同目录的这个文件，
    /// 由 Nova 播放缓存 / 编辑器目录写入一份；取不到时播放端退回 CDN。
    /// 文件名带哈希，程序升级换了库也不会读到旧文件。
    /// </summary>
    internal static readonly Lazy<string> MathJaxFile = new(() =>
    {
        var js = MathJaxJs.Value;
        if (js.Length == 0) return "";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(js)))[..10].ToLowerInvariant();
        return "nova-mathjax-" + hash + ".js";
    });

    /// <summary>
    /// 自家服务器的公式库地址（域名 + Let's Encrypt 证书，浏览器直接可用）：
    /// 取不到同目录文件时的第二兜底，最后才走 jsDelivr。
    /// 不要换回裸 IP：110.42.242.125 上只有自签证书，浏览器 TLS 校验过不去。
    /// </summary>
    internal const string MathJaxServerUrl = "https://www.novaxingsha.com/api/static/mathjax/tex-svg.js";

    /// <summary>外部公式库的加载顺序：同目录（Nova 写入，离线可用）→ 自家服务器 → jsDelivr。</summary>
    private const string MathLoaderExternal = """
<script>
(function(){
  function ready(){
    var n = 0;
    (function tick(){
      if (window.__novaMathReady){ try { window.__novaMathReady(); } catch(e){} return; }
      if (n++ < 200) setTimeout(tick, 50);
    })();
  }
  var list = ["__MATHJAXFILE__", "__MATHJAXSRC__",
              "https://cdn.jsdelivr.net/npm/mathjax@3/es5/tex-svg.js"];
  var i = 0, last = list.length - 1;
  (function next(){
    if (i > last) return;
    var s = document.createElement("script"), done = false, timer = 0;
    // 超时 / 出错就丢弃这一档，换下一个源；最后这一档（CDN）不设超时，让它慢慢下
    function giveUp(){
      if (done) return;
      done = true;
      if (timer) { clearTimeout(timer); timer = 0; }
      try { s.onload = s.onerror = null; if (s.parentNode) s.parentNode.removeChild(s); } catch(e){}
      next();
    }
    s.src = list[i++];
    s.onload = function(){ if (done) return; done = true; if (timer) clearTimeout(timer); ready(); };
    s.onerror = giveUp;
    // 学校网络里自家服务器可达、教室断外网也不怕；不在学校时 6 秒拿不到就换下一档，别让公式干等
    if (i <= last) timer = setTimeout(giveUp, 6000);
    document.head.appendChild(s);
  })();
})();
</script>
""";

    /// <summary>把公式库写到指定目录（同目录只写一次）；写不进去就交给播放端退回服务器 / CDN。</summary>
    public static void EnsureMathJaxFile(string dir)
    {
        try
        {
            var name = MathJaxFile.Value;
            var js = MathJaxJs.Value;
            if (name.Length == 0 || js.Length == 0 || string.IsNullOrWhiteSpace(dir)) return;
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, name);
            if (File.Exists(path) && new FileInfo(path).Length > 0) return;
            File.WriteAllText(path, js, new UTF8Encoding(false));
        }
        catch { /* 只影响公式：播放端会退回 CDN */ }
    }

    // 播放模板已外置：Web\WholeLesson\wholelesson.html（构建时嵌入程序集，运行时读取）
}
