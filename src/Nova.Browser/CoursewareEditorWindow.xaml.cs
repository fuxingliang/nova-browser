using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Nova.Browser;

/// <summary>
/// 课件编辑器窗口：左栏页列表、中间所见即所得、右栏页属性。
/// 页面本身由 <see cref="WholeLessonHtml.Build"/> 生成，再叠加 <see cref="DeckEditorHtml"/> 的编辑层，
/// 所以编辑时的排版与上课播放完全一致；保存时把编辑后的数据写回 sidecar 并重生成 HTML。
/// </summary>
public partial class CoursewareEditorWindow : Window
{
    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _htmlPath;
    private readonly WebView2 _webView = new();
    private CoreWebView2? _core;

    public CoursewareEditorWindow(string htmlPath)
    {
        InitializeComponent();
        _htmlPath = htmlPath;
        Title = "课件编辑 · " + Path.GetFileNameWithoutExtension(htmlPath);
        WebViewHost.Child = _webView;
        Loaded += async (_, _) => await InitAsync();
        Closed += (_, _) =>
        {
            try { _webView.Dispose(); } catch { /* 已释放 */ }
        };
    }

    private async Task InitAsync()
    {
        try
        {
            var page = BuildEditorPage();
            _webView.CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = Path.Combine(App.DataRoot, "deck-edit-webview2"),
                AdditionalBrowserArguments = "--no-first-run --no-default-browser-check",
            };
            await _webView.EnsureCoreWebView2Async();
            var core = _webView.CoreWebView2;
            _core = core;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.WebMessageReceived += OnMessage;
            core.Navigate(new Uri(page).AbsoluteUri);
            LoadingMask.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            LoadingMask.Visibility = Visibility.Visible;
            MessageBox.Show(this, "编辑器打开失败：" + ex.GetBaseException().Message,
                "课件编辑", MessageBoxButton.OK, MessageBoxImage.Warning);
            Close();
        }
    }

    /// <summary>按 sidecar 里的结构化原文重编译一份编辑页（带编辑层），放在播放缓存目录。</summary>
    private string BuildEditorPage()
    {
        var sidecar = Path.ChangeExtension(_htmlPath, ".json");
        WholeLesson? lesson = null;
        if (File.Exists(sidecar))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(sidecar, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("lesson", out var raw) && raw.ValueKind == JsonValueKind.Object)
                    lesson = JsonSerializer.Deserialize<WholeLesson>(raw.GetRawText(), ReadOpts);
            }
            catch { /* sidecar 坏了就退回读 HTML 内嵌数据 */ }
        }
        // 没有 sidecar（复制 / 改名 / 测试脚本生成的副本，或从网页另存的文件）：
        // 退回读 HTML 里内嵌的课件数据，照样能编辑——保存时会补写一份 sidecar
        lesson ??= WholeLessonHtml.LessonFromEmbeddedHtml(File.ReadAllText(_htmlPath, Encoding.UTF8));
        if (lesson is null || lesson.Cycles.Count == 0)
            throw new InvalidDataException("读不出课件数据：既没有 .json 数据文件，HTML 里也没有内嵌的课件数据。");

        var html = DeckEditorHtml.Build(WholeLessonHtml.Build(lesson));

        var dir = Path.Combine(App.DataRoot, "playcache");
        Directory.CreateDirectory(dir);
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(_htmlPath)))[..16].ToLowerInvariant();
        var path = Path.Combine(dir, "editor-" + key + ".html");
        File.WriteAllText(path, html, new UTF8Encoding(false));
        // 编辑器与播放共用同一个公式库文件（课件本身不再内嵌 2MB 的 MathJax）
        WholeLessonHtml.EnsureMathJaxFile(dir);
        return path;
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var msg = e.TryGetWebMessageAsString();
        if (msg is null) return;
        if (msg == "nova-deck-close")
        {
            Close();
            return;
        }
        const string save = "nova-deck-save|";
        if (msg.StartsWith(save, StringComparison.Ordinal))
            _ = SaveAsync(msg[save.Length..]);
        const string pick = "nova-deck-pick-image|";
        if (msg.StartsWith(pick, StringComparison.Ordinal))
            _ = PickFigureImageAsync(msg[pick.Length..]);
        if (msg == "nova-deck-pick-embed")
            _ = PickEmbedHtmlAsync();
    }

    /// <summary>「换图」：选一张本地图片，转成 data URI 后交给编辑页写进 figures[i].data（课件仍是单文件）。</summary>
    private async Task PickFigureImageAsync(string indexText)
    {
        if (_core is null || !int.TryParse(indexText, out var idx)) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择插图",
            Filter = "图片|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp;*.svg",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var bytes = await File.ReadAllBytesAsync(dlg.FileName);
            if (bytes.Length > 8 * 1024 * 1024)
            {
                await Toast("图片太大（超过 8MB），请先压缩");
                return;
            }
            var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            var mime = ext switch
            {
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".svg" => "image/svg+xml",
                _ => "image/jpeg",
            };
            var data = JsonSerializer.Serialize($"data:{mime};base64,{Convert.ToBase64String(bytes)}");
            var name = JsonSerializer.Serialize(Path.GetFileName(dlg.FileName));
            await _core.ExecuteScriptAsync(
                $"window.__novaEdApplyFig && window.__novaEdApplyFig({idx}, {data}, {name});");
        }
        catch (Exception ex)
        {
            await Toast("换图失败：" + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// 「插入外部教具」：选一份本地自包含 HTML，拷进课件同目录的 assets/教具/，
    /// 再把正文回传给编辑页写进本页 embed（保存时随课件编译成单文件）。
    /// </summary>
    private async Task PickEmbedHtmlAsync()
    {
        if (_core is null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择外部教具（单文件 HTML）",
            Filter = "HTML 教具|*.html;*.htm",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var info = new FileInfo(dlg.FileName);
            if (info.Length > DeckPlan.EmbedMaxBytes)
            {
                await Toast("教具太大（超过 5MB）：请把素材压进 HTML 或拆小");
                return;
            }
            var text = await File.ReadAllTextAsync(dlg.FileName);
            // 拷进课件同目录的 assets/教具/：yaml 里写相对路径，换机器时连同课件目录一起带走
            var dir = Path.Combine(Path.GetDirectoryName(_htmlPath) ?? App.DataRoot, "assets", "教具");
            Directory.CreateDirectory(dir);
            var stem = SafeFileName(Path.GetFileNameWithoutExtension(dlg.FileName));
            var name = stem + ".html";
            var target = Path.Combine(dir, name);
            for (var n = 2; File.Exists(target); n++)
            {
                // 同名同内容：直接复用；同名不同内容：加序号，不覆盖老师的文件
                if (File.ReadAllText(target) == text) break;
                name = stem + "-" + n + ".html";
                target = Path.Combine(dir, name);
            }
            if (!File.Exists(target)) File.Copy(dlg.FileName, target);
            var src = "assets/教具/" + name;
            _core.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                kind = "nova-embed-ready", src, html = text, caption = name,
            }));
        }
        catch (Exception ex)
        {
            await Toast("插入外部教具失败：" + ex.GetBaseException().Message);
        }
    }

    private static string SafeFileName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var ch in s) sb.Append(Array.IndexOf(bad, ch) >= 0 ? '_' : ch);
        var r = sb.ToString().Trim();
        return r.Length == 0 ? "教具" : r;
    }

    /// <summary>编辑结果落盘：先备份，再重生成 HTML，最后把结构化原文写回 sidecar。</summary>
    private async Task SaveAsync(string json)
    {
        try
        {
            var lesson = JsonSerializer.Deserialize<WholeLesson>(json, ReadOpts);
            if (lesson is null || lesson.Cycles.Count == 0)
            {
                await Toast("保存失败：页面数据为空");
                return;
            }

            // 编辑可能增删 / 移动 / 粘贴了块与页，步号会失效：先按当前内容重编步骤时间线，
            // 再生成 HTML，保证保存后「下一步」的顺序与编辑结果一致。
            // Normalize 必须在 CompileSteps 之前：编辑器「转换」会把 compare / cardGrid / footer 置 null，
            // 直接编步号会在 Beats 里空引用，整次保存失败。
            WholeLessonHtml.Normalize(lesson);
            DeckPlan.CompileSteps(lesson);

            var html = WholeLessonHtml.Build(lesson);
            var bak = _htmlPath + ".bak";
            if (!File.Exists(bak)) File.Copy(_htmlPath, bak);
            File.WriteAllText(_htmlPath, html, new UTF8Encoding(false));

            var sidecar = Path.ChangeExtension(_htmlPath, ".json");
            // 没有 sidecar 的课件（复制 / 另存 / 测试副本）：保存时补写一份，之后就走正常链路
            JsonObject obj = new() { ["kind"] = "整课" };
            if (File.Exists(sidecar) && JsonNode.Parse(File.ReadAllText(sidecar, Encoding.UTF8)) is JsonObject existing)
                obj = existing;
            obj["lesson"] = JsonSerializer.SerializeToNode(lesson, ReadOpts);
            obj["slides"] = lesson.Cycles.Sum(c => c.Slides.Count);
            obj["cycles"] = lesson.Cycles.Count;
            obj["title"] = lesson.Title;
            File.WriteAllText(sidecar, obj.ToJsonString(WriteOpts), new UTF8Encoding(false));

            await Toast($"已保存 · {lesson.Cycles.Sum(c => c.Slides.Count)} 页");
            try { if (_core is not null) await _core.ExecuteScriptAsync("window.__novaEdSaved && window.__novaEdSaved();"); }
            catch { /* 页面已关 */ }
        }
        catch (Exception ex)
        {
            await Toast("保存失败：" + ex.GetBaseException().Message);
        }
    }

    private async Task Toast(string text)
    {
        if (_core is null) return;
        try
        {
            var arg = JsonSerializer.Serialize(text);
            await _core.ExecuteScriptAsync($"window.__novaEd && window.__novaEd.toast({arg});");
        }
        catch { /* 页面已关 */ }
    }
}
