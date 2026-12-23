using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Nova.Browser.Agent;

namespace Nova.Browser;

/// <summary>
/// 课件编辑器窗口：左栏页列表、中间所见即所得、右栏页属性。
/// 页面本身由 <see cref="WholeLessonHtml.Build"/> 生成，再叠加 <see cref="DeckEditorHtml"/> 的编辑层，
/// 所以编辑时的排版与上课播放完全一致；保存时把编辑后的数据写回 sidecar 并重生成 HTML。
/// </summary>
public partial class CoursewareEditorWindow : Window, IAgentHost
{
    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private string _htmlPath;
    private readonly WebView2 _webView = new();
    private CoreWebView2? _core;
    private string _agentTitle = "";
    private string _agentSelectedPage = "";
    private bool _agentCollapsed;
    private double _agentWidth = 380;
    private LessonPlayerWindow? _player;

    public CoursewareEditorWindow(string htmlPath)
    {
        InitializeComponent();
        try { _agentWidth = AgentUiPrefs.GetPanelWidth("editor", 380); } catch { /* 用默认宽度 */ }
        AgentPanel.WidthRequested += AgentWidth_Requested;
        _htmlPath = htmlPath;
        Title = "课件编辑 · " + Path.GetFileNameWithoutExtension(htmlPath);
        try { _agentTitle = LoadLessonFromDisk()?.Title ?? ""; } catch { /* 读不到就用文件名 */ }
        if (_agentTitle.Length == 0) _agentTitle = Path.GetFileNameWithoutExtension(htmlPath);
        WebViewHost.Child = _webView;
        Loaded += async (_, _) =>
        {
            AgentPanel.Attach(this);
            await InitAsync();
        };
        Closed += (_, _) =>
        {
            try { _player?.Close(); } catch { /* 已关闭 */ }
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

    /// <summary>读取磁盘上的课件（优先 sidecar 结构化原文，退回 HTML 内嵌数据）。</summary>
    private WholeLesson? LoadLessonFromDisk() => LoadLessonFromPath(_htmlPath);

    private static WholeLesson? LoadLessonFromPath(string htmlPath)
    {
        var sidecar = Path.ChangeExtension(htmlPath, ".json");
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
        if (lesson is null && File.Exists(htmlPath))
        {
            try { lesson = WholeLessonHtml.LessonFromEmbeddedHtml(File.ReadAllText(htmlPath, Encoding.UTF8)); }
            catch { /* 读不出就返回 null */ }
        }
        return lesson;
    }

    /// <summary>按 sidecar 里的结构化原文重编译一份编辑页（带编辑层），放在播放缓存目录。</summary>
    private string BuildEditorPage()
    {
        var lesson = LoadLessonFromDisk();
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

    /// <summary>
    /// 「换图」：选一张本地图片，转成 data URI 后交给编辑页写进 figures[i].data（课件仍是单文件）。
    /// spec 支持两种：`i`（页级插图下标）或 `col|块下标|栏下标`（分栏容器里的栏内图片）。
    /// </summary>
    private async Task PickFigureImageAsync(string spec)
    {
        if (_core is null) return;
        var parts = (spec ?? "").Split('|');
        var isCol = parts.Length >= 3 && parts[0] == "col";
        var isFree = parts.Length >= 2 && parts[0] == "free";
        var idx = -1; var colBi = -1; var colCi = -1;
        if (isCol)
        {
            if (!int.TryParse(parts[1], out colBi) || !int.TryParse(parts[2], out colCi)) return;
        }
        else if (isFree)
        {
            if (!int.TryParse(parts[1], out idx)) return;
        }
        else if (!int.TryParse(parts[0], out idx)) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = isCol ? "选择栏内图片" : (isFree ? "选择自由图片" : "选择插图"),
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
            await _core.ExecuteScriptAsync(isCol
                ? $"window.__novaEdApplyColImg && window.__novaEdApplyColImg({colBi}, {colCi}, {data}, {name});"
                : isFree
                    ? $"window.__novaEdApplyFreeImg && window.__novaEdApplyFreeImg({idx}, {data}, {name});"
                    : $"window.__novaEdApplyFig && window.__novaEdApplyFig({idx}, {data}, {name});");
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
            PersistLesson(lesson);
            _agentTitle = lesson.Title;
            await Toast($"已保存 · {lesson.Cycles.Sum(c => c.Slides.Count)} 页");
            try { if (_core is not null) await _core.ExecuteScriptAsync("window.__novaEdSaved && window.__novaEdSaved();"); }
            catch { /* 页面已关 */ }
        }
        catch (Exception ex)
        {
            await Toast("保存失败：" + ex.GetBaseException().Message);
        }
    }

    /// <summary>把结构化课件写回 HTML + sidecar（编辑保存与 Agent 落盘共用）。</summary>
    private void PersistLesson(WholeLesson lesson)
    {
        // 编辑可能增删 / 移动 / 粘贴了块与页，步号会失效：先按当前内容重编步骤时间线，
        // 再生成 HTML，保证保存后「下一步」的顺序与编辑结果一致。
        // Normalize 必须在 CompileSteps 之前：编辑器「转换」会把 compare / cardGrid / footer 置 null，
        // 直接编步号会在 Beats 里空引用，整次保存失败。
        WholeLessonHtml.Normalize(lesson);
        DeckPlan.CompileSteps(lesson);
        // 外部教具记下所在目录：之后课件被移动 / 重新产出，播放时仍能按它读回最新正文
        var deckDir = Path.GetDirectoryName(_htmlPath) ?? "";
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
            if (s.Embed is { Src.Length: > 0, BaseDir.Length: 0 } e)
                e.BaseDir = deckDir;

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

    // ==================== 课件助手（IAgentHost） ====================

    public string Scope => "courseware";
    public string? CoursewarePath => _htmlPath;
    public string CoursewareTitle => _agentTitle;
    public string SelectedPage => _agentSelectedPage;

    public Task<string> GetCurrentYamlAsync(CancellationToken ct)
    {
        return OnUiAsync(async () =>
        {
            // 编辑区里可能有未保存的修改：优先从 WebView 里读当前编辑态（含未保存内容）
            if (_core is not null)
            {
                try
                {
                    var raw = await _core.ExecuteScriptAsync(
                        "(function(){try{if(!window.__novaEd||!window.__novaEd.D)return null;" +
                        "var f=window.__novaEd.flat&&window.__novaEd.flat[window.__novaEd.pageIndex()];" +
                        "return JSON.stringify({d:window.__novaEd.D,page:f&&f.s?(f.s.title||''):''});}catch(e){return null;}})()");
                    if (!string.IsNullOrEmpty(raw) && raw != "null")
                    {
                        var payload = JsonSerializer.Deserialize<string>(raw) ?? "";
                        if (payload.Length > 0)
                        {
                            using var doc = JsonDocument.Parse(payload);
                            if (doc.RootElement.TryGetProperty("page", out var pv) && pv.ValueKind == JsonValueKind.String)
                                _agentSelectedPage = pv.GetString() ?? "";
                            if (doc.RootElement.TryGetProperty("d", out var dv) && dv.ValueKind == JsonValueKind.Object)
                            {
                                var live = JsonSerializer.Deserialize<WholeLesson>(dv.GetRawText(), ReadOpts);
                                if (live is not null && live.Cycles.Count > 0)
                                {
                                    if (!string.IsNullOrWhiteSpace(live.Title)) _agentTitle = live.Title;
                                    return DeckYaml.Write(live);
                                }
                            }
                        }
                    }
                }
                catch { /* 页面尚未就绪：退回磁盘数据 */ }
            }
            var disk = LoadLessonFromDisk();
            if (disk is null) return "";
            if (!string.IsNullOrWhiteSpace(disk.Title)) _agentTitle = disk.Title;
            return DeckYaml.Write(disk);
        });
    }

    public Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct)
    {
        return OnUiAsync(async () =>
        {
            var full = "";
            try { full = Path.GetFullPath(path ?? ""); } catch { /* 非法路径 */ }
            if (full.Length == 0 || !File.Exists(full))
                return new AgentApplyOutcome { Ok = false, Error = "找不到这份课件：" + path };
            if (string.Equals(full, Path.GetFullPath(_htmlPath), StringComparison.OrdinalIgnoreCase))
                return new AgentApplyOutcome { Ok = true, Path = _htmlPath };
            var lesson = LoadLessonFromPath(full);
            if (lesson is null || lesson.Cycles.Count == 0)
                return new AgentApplyOutcome { Ok = false, Error = "这份资料不是可编辑的整课课件" };
            _htmlPath = full;
            _agentTitle = lesson.Title.Length > 0 ? lesson.Title : Path.GetFileNameWithoutExtension(full);
            _agentSelectedPage = "";
            Title = "课件编辑 · " + Path.GetFileNameWithoutExtension(full);
            try { await ReloadEditorPageAsync(ct); } catch { /* 页面刷新失败仍切目标 */ }
            try { AgentPanel.RefreshContext(); } catch { /* 面板未就绪 */ }
            return new AgentApplyOutcome { Ok = true, Path = full };
        });
    }

    public Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        return OnUiAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(yaml))
                return new AgentApplyOutcome { Ok = false, Error = "没有收到可应用的 lesson.yaml" };
            try
            {
                var deckDir = Path.GetDirectoryName(_htmlPath) ?? "";
                var lesson = DeckPlan.BuildLessonFromYaml(yaml, _agentTitle, deckDir);
                if (lesson is null || lesson.Cycles.Count == 0)
                    return new AgentApplyOutcome { Ok = false, Error = "yaml 里没有读出可用的页面" };
                PersistLesson(lesson);
                if (!string.IsNullOrWhiteSpace(lesson.Title)) _agentTitle = lesson.Title;
                await ReloadEditorPageAsync(ct);
                AgentPanel.RefreshContext();
                return new AgentApplyOutcome { Ok = true, Path = _htmlPath };
            }
            catch (Exception ex)
            {
                return new AgentApplyOutcome { Ok = false, Error = "保存失败：" + ex.GetBaseException().Message };
            }
        });
    }

    public Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct)
        => AgentDeckBridge.GenerateAsync(this, yaml, source, note, ct);

    public Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct)
    {
        return OnUiAsync(async () =>
        {
            var res = AgentCheckpointStore.Revert(_htmlPath, checkpointId);
            if (!res.Ok)
                return new AgentApplyOutcome { Ok = false, Error = res.Error };
            try
            {
                var lesson = LoadLessonFromDisk();
                if (lesson is not null && !string.IsNullOrWhiteSpace(lesson.Title)) _agentTitle = lesson.Title;
                await ReloadEditorPageAsync(ct);
                AgentPanel.RefreshContext();
            }
            catch { /* 界面刷新失败不影响文件回退 */ }
            return new AgentApplyOutcome { Ok = true, Path = _htmlPath };
        });
    }

    public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
        => OnUiAsync(() => AgentPanel.ConfirmAsync(tool, action, summary, risk, ct));

    public Task<string> PlayAsync(int page, CancellationToken ct)
    {
        return OnUiAsync(() =>
        {
            if (!File.Exists(_htmlPath)) return Task.FromResult("当前没有可播放的课件");
            try
            {
                try { _player?.Close(); } catch { /* 已关闭 */ }
                _player = new LessonPlayerWindow(_htmlPath, startPage: page);
                _player.Closed += (_, _) => _player = null;
                _player.Show();
                return Task.FromResult("");
            }
            catch (Exception ex)
            {
                return Task.FromResult("打开播放器失败：" + ex.GetBaseException().Message);
            }
        });
    }

    private async Task ReloadEditorPageAsync(CancellationToken ct)
    {
        if (_core is null) return;
        var page = BuildEditorPage();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNav(object? sender, CoreWebView2NavigationCompletedEventArgs e) => tcs.TrySetResult(e.IsSuccess);
        _core.NavigationCompleted += OnNav;
        try
        {
            _core.Navigate(new Uri(page).AbsoluteUri + "?r=" + DateTime.UtcNow.Ticks);
            await Task.WhenAny(tcs.Task, Task.Delay(8000, ct));
        }
        finally
        {
            _core.NavigationCompleted -= OnNav;
        }
        // 等编辑页脚本首屏渲染（window.__novaEd 可用）
        await Task.Delay(350, ct);
    }

    private Task<T> OnUiAsync<T>(Func<Task<T>> fn)
    {
        if (Dispatcher.CheckAccess()) return fn();
        return Dispatcher.InvokeAsync(fn).Task.Unwrap();
    }

    private void AgentToggle_Click(object sender, RoutedEventArgs e)
    {
        _agentCollapsed = !_agentCollapsed;
        var w = Controls.AgentPanelLayout.ClampWidth(_agentWidth, ActualWidth > 0 ? ActualWidth : Width);
        AgentCol.Width = _agentCollapsed ? new GridLength(0) : new GridLength(w);
        AgentPanel.Visibility = _agentCollapsed ? Visibility.Collapsed : Visibility.Visible;
        AgentToggleButton.Content = _agentCollapsed ? "展开 AI 助手" : "AI 助手";
    }

    /// <summary>面板顶栏「⇔」预设宽度：narrow / normal / wide / half / collapse（一体机触屏不用拖分隔条）。</summary>
    private void AgentWidth_Requested(string action)
    {
        if (string.Equals(action, "collapse", StringComparison.OrdinalIgnoreCase))
        {
            if (!_agentCollapsed) AgentToggle_Click(this, new RoutedEventArgs());
            return;
        }
        var w = Controls.AgentPanelLayout.ResolveWidth(action, ActualWidth > 0 ? ActualWidth : Width);
        if (w <= 0) return;
        _agentWidth = w;
        if (_agentCollapsed)
        {
            _agentCollapsed = false;
            AgentPanel.Visibility = Visibility.Visible;
            AgentToggleButton.Content = "AI 助手";
        }
        AgentCol.Width = new GridLength(w);
        try { AgentUiPrefs.SetPanelWidth("editor", w); } catch { /* 忽略 */ }
    }
}
