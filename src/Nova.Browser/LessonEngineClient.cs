using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nova.Browser;

/// <summary>
/// 讲题引擎客户端：把题目（可选答案）发给本地/校园服务器，换回单文件 HTML。
/// 模型 Key 只在内存里经 127.0.0.1 传给本机引擎；正式部署时引擎在服务端持有 Key。
/// </summary>
public static class LessonEngineClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(20) };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public sealed class Endpoint
    {
        public string BaseUrl { get; init; } = "";
        public string ApiKey { get; init; } = "";
        public string Model { get; init; } = "";
        public string Label { get; init; } = "";
    }

    public sealed class Result
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public string Subtitle { get; init; } = "";
        public double Duration { get; init; }
        public List<string> Warnings { get; init; } = [];
        public string HtmlBase64 { get; init; } = "";
        /// <summary>引擎最终采用的分镜 JSON（原样字符串）：存进 sidecar，支持回编辑与再次重建。</summary>
        public string StoryboardJson { get; init; } = "";
    }

    /// <summary>一份课件的“源”：生成时的题目、答案与模型，用来回填表单、更新原课件。</summary>
    public sealed class SourceInfo
    {
        public string Problem { get; init; } = "";
        public string Answer { get; init; } = "";
        public string Title { get; init; } = "";
        public string Model { get; init; } = "";
        public string StoryboardJson { get; init; } = "";
        public bool HasContent => Problem.Length > 0 || Answer.Length > 0 || StoryboardJson.Length > 0;
    }

    /// <summary>图片识别结果：只回题干与答案，生成仍走 GenerateAsync。</summary>
    public sealed class ExtractResult
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string Problem { get; init; } = "";
        public string Answer { get; init; } = "";
        public string Grade { get; init; } = "";
        public List<string> Warnings { get; init; } = [];
    }

    private sealed class ExtractDto
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("problem")] public string? Problem { get; set; }
        [JsonPropertyName("answer")] public string? Answer { get; set; }
        [JsonPropertyName("grade")] public string? Grade { get; set; }
        [JsonPropertyName("warnings")] public List<string>? Warnings { get; set; }
    }

    private sealed class ResponseDto
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("subtitle")] public string? Subtitle { get; set; }
        [JsonPropertyName("duration")] public double Duration { get; set; }
        [JsonPropertyName("warnings")] public List<string>? Warnings { get; set; }
        [JsonPropertyName("html_base64")] public string? HtmlBase64 { get; set; }
        [JsonPropertyName("storyboard")] public JsonElement Storyboard { get; set; }
    }

    public static async Task<Result> GenerateAsync(
        string problem, string answer, Endpoint endpoint, CoursewareTags? tags, CancellationToken ct)
    {
        var engineBase = AppSettings.LessonEngineUrl.TrimEnd('/');
        if (!Uri.TryCreate(engineBase, UriKind.Absolute, out var engineUri))
            return new Result { Ok = false, Error = "讲题引擎地址无效" };
        // Key 只发给本机引擎；远程/校园服务器应自己持有 Key，客户端不再外传。
        var apiKey = engineUri.IsLoopback ? endpoint.ApiKey : "";
        var body = new
        {
            problem,
            answer,
            grade = StageOf(tags?.Grade),
            // 教学上下文：引擎可按学科 / 章节调整讲解；不认识的字段会被忽略
            context = new
            {
                grade = tags?.Grade ?? "",
                subject = tags?.Subject ?? "",
                term = tags?.Term ?? "",
                textbook = tags?.Textbook ?? "",
                chapter = tags?.ChapterId ?? "",
                chapter_name = tags?.ChapterName ?? "",
            },
            llm = new
            {
                base_url = endpoint.BaseUrl,
                api_key = apiKey,
                model = endpoint.Model,
            },
        };
        using var req = new HttpRequestMessage(
            HttpMethod.Post, engineBase + "/generate")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body, JsonOptions),
                Encoding.UTF8, "application/json"),
        };
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return new Result { Ok = false, Error = $"生成服务 HTTP {(int)resp.StatusCode}：{Snippet(raw)}" };

        ResponseDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ResponseDto>(raw);
        }
        catch (Exception ex)
        {
            return new Result { Ok = false, Error = "生成服务响应异常：" + ex.GetBaseException().Message };
        }
        if (dto == null)
            return new Result { Ok = false, Error = "生成服务返回空响应" };
        return new Result
        {
            Ok = dto.Ok,
            Error = dto.Error ?? "",
            Id = dto.Id ?? "",
            Title = dto.Title ?? "",
            Subtitle = dto.Subtitle ?? "",
            Duration = dto.Duration,
            Warnings = dto.Warnings ?? [],
            HtmlBase64 = dto.HtmlBase64 ?? "",
            StoryboardJson = dto.Storyboard.ValueKind == JsonValueKind.Object
                ? dto.Storyboard.GetRawText()
                : "",
        };
    }

    /// <summary>识别图片里的题目：只回题干与答案，老师核对后再生成。</summary>
    public static async Task<ExtractResult> ExtractAsync(
        byte[] image, string mime, Endpoint endpoint, CoursewareTags? tags, CancellationToken ct)
    {
        var engineBase = AppSettings.LessonEngineUrl.TrimEnd('/');
        if (!Uri.TryCreate(engineBase, UriKind.Absolute, out var engineUri))
            return new ExtractResult { Ok = false, Error = "讲题引擎地址无效" };
        // Key 只发给本机引擎；远程/校园服务器应自己持有 Key，客户端不再外传。
        var apiKey = engineUri.IsLoopback ? endpoint.ApiKey : "";
        var body = new
        {
            image_base64 = Convert.ToBase64String(image),
            image_mime = mime,
            // 学科决定识别提示词（数学题会要求还原根号/分数，语文英语只要求原文照录）
            context = new
            {
                grade = tags?.Grade ?? "",
                subject = tags?.Subject ?? "",
            },
            llm = new
            {
                base_url = endpoint.BaseUrl,
                api_key = apiKey,
                model = endpoint.Model,
            },
        };
        using var req = new HttpRequestMessage(
            HttpMethod.Post, engineBase + "/extract")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body, JsonOptions),
                Encoding.UTF8, "application/json"),
        };
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return new ExtractResult { Ok = false, Error = $"识别服务 HTTP {(int)resp.StatusCode}：{Snippet(raw)}" };

        ExtractDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ExtractDto>(raw);
        }
        catch (Exception ex)
        {
            return new ExtractResult { Ok = false, Error = "识别服务响应异常：" + ex.GetBaseException().Message };
        }
        if (dto == null)
            return new ExtractResult { Ok = false, Error = "识别服务返回空响应" };
        return new ExtractResult
        {
            Ok = dto.Ok,
            Error = dto.Error ?? "",
            Problem = dto.Problem ?? "",
            Answer = dto.Answer ?? "",
            Grade = dto.Grade ?? "",
            Warnings = dto.Warnings ?? [],
        };
    }

    /// <summary>探测生成服务是否在线。</summary>
    public static async Task<(bool Ok, string Detail)> ProbeAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(
                AppSettings.LessonEngineUrl.TrimEnd('/') + "/health", ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            return resp.IsSuccessStatusCode
                ? (true, "讲题引擎已连接")
                : (false, $"讲题引擎返回 HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return (false, "未连接讲题引擎：" + ex.GetBaseException().Message);
        }
    }

    /// <summary>年级 → 引擎用的学段（引擎只认小学 / 初中 / 高中）。</summary>
    private static string StageOf(string? grade) => grade switch
    {
        "一年级" or "二年级" or "三年级" or "四年级" or "五年级" or "六年级" => "小学",
        "高一" or "高二" or "高三" => "高中",
        _ => "初中",
    };

    /// <summary>
    /// 把引擎返回的 HTML 存进课件库，旁边写一份元数据供列表读取。
    /// <paramref name="targetPath"/> 非空时覆盖这份课件（旧版先备份到 <c>.nova/versions</c>），
    /// 否则按标题新建一份。
    /// </summary>
    public static string SaveLesson(
        Result result,
        CoursewareTags? tags = null,
        string? titleOverride = null,
        string? targetPath = null,
        SourceInfo? source = null)
    {
        var dir = AppSettings.GetLessonFolder();
        Directory.CreateDirectory(dir);
        var title = (titleOverride ?? "").Trim();
        if (title.Length == 0) title = result.Title;

        string path;
        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            path = targetPath!;
            BackupVersion(path);
        }
        else
        {
            var baseName = SafeName(title);
            path = Path.Combine(dir, baseName + ".html");
            for (var i = 2; File.Exists(path); i++)
                path = Path.Combine(dir, $"{baseName} ({i}).html");
        }

        File.WriteAllBytes(path, Convert.FromBase64String(result.HtmlBase64));
        WriteSidecar(path, result, tags, title, source);
        return path;
    }

    /// <summary>读课件 sidecar 里保存的“源”：题目 / 答案 / 分镜。旧版课件没有时为 null。</summary>
    public static SourceInfo? ReadSource(string htmlPath)
    {
        try
        {
            var sidecar = Path.ChangeExtension(htmlPath, ".json");
            if (!File.Exists(sidecar)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(sidecar));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("source", out var src) || src.ValueKind != JsonValueKind.Object)
                return null;
            var info = new SourceInfo
            {
                Problem = Str(src, "problem"),
                Answer = Str(src, "answer"),
                Title = Str(src, "title"),
                Model = Str(src, "model"),
                StoryboardJson = src.TryGetProperty("storyboard", out var sb) && sb.ValueKind == JsonValueKind.Object
                    ? sb.GetRawText()
                    : "",
            };
            return info.HasContent ? info : null;
        }
        catch { return null; }
    }

    private static string Str(JsonElement root, string key)
        => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "")
            : "";

    /// <summary>覆盖前把旧版 HTML + sidecar 留一份，改坏了还能找回。</summary>
    private static void BackupVersion(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var folder = Path.Combine(AppSettings.GetLessonFolder(), ".nova", "versions");
            Directory.CreateDirectory(folder);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var name = $"{Path.GetFileNameWithoutExtension(path)}-{stamp}.html";
            File.Copy(path, Path.Combine(folder, name), overwrite: true);
            var sidecar = Path.ChangeExtension(path, ".json");
            if (File.Exists(sidecar))
                File.Copy(sidecar, Path.Combine(folder, Path.ChangeExtension(name, ".json")), overwrite: true);
        }
        catch { /* 备份失败不阻断更新 */ }
    }

    /// <summary>
    /// 写 sidecar：保留已有字段，补上标题 / 时长 / 标签 / 源。
    /// 源（题目、答案、分镜）只在本次带来源时写入，避免旧字段被清空。
    /// </summary>
    private static void WriteSidecar(
        string path, Result result, CoursewareTags? tags, string title, SourceInfo? source)
    {
        try
        {
            var sidecar = Path.ChangeExtension(path, ".json");
            JsonObject obj;
            try
            {
                obj = File.Exists(sidecar)
                    ? (JsonNode.Parse(File.ReadAllText(sidecar)) as JsonObject ?? new JsonObject())
                    : new JsonObject();
            }
            catch { obj = new JsonObject(); }

            obj["title"] = title;
            if (result.Subtitle.Length > 0) obj["subtitle"] = result.Subtitle;
            if (result.Duration > 0) obj["duration"] = result.Duration;
            obj["warnings"] = new JsonArray(result.Warnings.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            if (!obj.ContainsKey("created")) obj["created"] = DateTime.Now.ToString("s");
            obj["updated"] = DateTime.Now.ToString("s");

            // 本次归类：显式写进 sidecar，清单、共享、手机端立刻按年级 / 章节归位
            if (tags is not null)
            {
                SetIf(obj, "term", tags.Term);
                SetIf(obj, "grade", tags.Grade);
                SetIf(obj, "subject", tags.Subject);
                SetIf(obj, "textbook", tags.Textbook);
                SetIf(obj, "chapter", tags.ChapterId);
                SetIf(obj, "chapter_name", tags.ChapterName);
                if (tags.ChapterPath.Length > 0)
                    obj["chapter_path"] = new JsonArray(tags.ChapterPath
                        .Split('/', StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            }

            if (source is not null)
            {
                var src = new JsonObject
                {
                    ["problem"] = source.Problem,
                    ["answer"] = source.Answer,
                    ["title"] = title,
                    ["model"] = source.Model,
                    ["saved_at"] = DateTime.Now.ToString("s"),
                };
                if (source.StoryboardJson.Length > 0 || result.StoryboardJson.Length > 0)
                {
                    var raw = result.StoryboardJson.Length > 0 ? result.StoryboardJson : source.StoryboardJson;
                    try { src["storyboard"] = JsonNode.Parse(raw); } catch { /* 分镜坏了就不存 */ }
                }
                obj["source"] = src;
            }

            TeachingContext.Current.Apply(obj, "lesson");
            File.WriteAllText(sidecar, obj.ToJsonString(SidecarJsonOpts));
        }
        catch { /* 元数据失败不影响播放 */ }
    }

    private static void SetIf(JsonObject obj, string key, string value)
    {
        if (value.Length > 0) obj[key] = value;
    }

    private static readonly JsonSerializerOptions SidecarJsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string SafeName(string title)
    {
        var name = (title ?? "").Trim();
        if (name.Length == 0) name = "讲题课件";
        foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
        return name.Length > 80 ? name[..80] : name;
    }

    private static string Snippet(string text)
        => text.Length <= 300 ? text : text[..300] + "…";
}

/// <summary>
/// 讲题引擎随包分发时为单文件 exe（NovaLessonEngine.exe，放在 Nova 目录）。
/// 生成前先探测；本机地址且未运行时自动拉起，老师不用记命令行。
/// </summary>
public static class LessonEngineLauncher
{
    private static readonly object Gate = new();
    private static System.Diagnostics.Process? _process;

    public static string ExePath => Path.Combine(AppContext.BaseDirectory, "NovaLessonEngine.exe");

    public static async Task<(bool Ok, string Detail)> EnsureRunningAsync(CancellationToken ct)
    {
        var probe = await LessonEngineClient.ProbeAsync(ct);
        if (probe.Ok) return probe;

        if (!Uri.TryCreate(AppSettings.LessonEngineUrl, UriKind.Absolute, out var uri) || !uri.IsLoopback)
            return probe;
        if (!File.Exists(ExePath))
            return (false, probe.Detail + "（未找到 NovaLessonEngine.exe，请把它放到 Nova 安装目录）");

        lock (Gate)
        {
            if (_process is { HasExited: false }) return (false, "讲题引擎正在启动，请稍候再试");
            // 上一次会话留下的引擎可能已经卡死（端口还占着、却不再响应 /health），
            // 新版引擎不允许两个实例绑同一端口，会直接退出；这里先把无响应的旧进程清掉。
            KillStaleEngines();
            try
            {
                var logPath = Path.Combine(App.DataRoot, "lesson-engine.log");
                var psi = new System.Diagnostics.ProcessStartInfo(ExePath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = AppContext.BaseDirectory,
                };
                psi.ArgumentList.Add("--port");
                psi.ArgumentList.Add(uri.Port.ToString());

                var process = new System.Diagnostics.Process { StartInfo = psi };
                process.OutputDataReceived += (_, e) => AppendLog(logPath, e.Data);
                process.ErrorDataReceived += (_, e) => AppendLog(logPath, e.Data);
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                _process = process;
            }
            catch (Exception ex)
            {
                return (false, "启动讲题引擎失败：" + ex.GetBaseException().Message);
            }
        }

        // 单文件 exe 首次启动要解包，留足时间
        for (var i = 0; i < 60; i++)
        {
            if (ct.IsCancellationRequested) break;
            await Task.Delay(500, ct);
            var again = await LessonEngineClient.ProbeAsync(ct);
            if (again.Ok) return (true, "讲题引擎已启动");
        }
        return (false, "讲题引擎启动超时，请手动运行 NovaLessonEngine.exe 后重试");
    }

    /// <summary>清掉本机已经无响应的旧引擎（只动安装目录里的 NovaLessonEngine.exe，不碰别的端口）。</summary>
    private static void KillStaleEngines()
    {
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("NovaLessonEngine"))
            {
                try
                {
                    if (p.HasExited) continue;
                    var path = p.MainModule?.FileName;
                    if (!string.Equals(path, ExePath, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill(true);
                }
                catch { /* 进程刚好退出或没权限：忽略，继续启动 */ }
            }
        }
        catch { /* 枚举失败不影响启动 */ }
    }

    private static void AppendLog(string path, string? line)
    {
        if (string.IsNullOrEmpty(line)) return;
        try { File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] {line}\r\n"); } catch { /* 日志失败不影响运行 */ }
    }
}
