using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nova.Browser;
using Nova.Browser.Agent;
using Nova.Browser.Agent.Aid;
using Nova.Browser.Agent.Render;
using Nova.Browser.Agent.Tools;
using Nova.Browser.Controls;

namespace Nova.Acceptance;

internal sealed class CheckResult
{
    public string Name { get; set; } = "";
    public bool Ok { get; set; }
    public string Detail { get; set; } = "";
}

internal sealed class MessageView
{
    public string Role { get; set; } = "";
    public string Name { get; set; } = "";
    public string Content { get; set; } = "";
    public string Reasoning { get; set; } = "";
}

internal sealed class ScenarioResult
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Suite { get; set; } = "";
    public string Status { get; set; } = "pass"; // pass | warn | fail | skip
    public long DurationMs { get; set; }
    public string Prompt { get; set; } = "";
    public string FinalText { get; set; } = "";
    public string Error { get; set; } = "";
    public string JudgeVerdict { get; set; } = "";
    public string JudgeSummary { get; set; } = "";
    public List<CheckResult> Checks { get; } = [];
    public List<string> ToolTrace { get; } = [];
    public List<MessageView> Messages { get; } = [];
    public List<JsonObject> Events { get; } = [];
    public List<string> Artifacts { get; } = [];

    public void Check(string name, bool ok, string detail = "")
        => Checks.Add(new CheckResult { Name = name, Ok = ok, Detail = detail ?? "" });
}

internal sealed class TurnOutcome
{
    public AcceptanceHost Host { get; init; } = null!;
    public CoursewareAgentService Service { get; init; } = null!;
    public List<JsonObject> Events { get; } = [];
    public List<MessageView> Messages { get; } = [];
    public List<string> ToolTrace { get; } = [];
    public string FinalText { get; set; } = "";
    public string Error { get; set; } = "";
    public string RunStatus { get; set; } = "";
    public long ElapsedMs { get; set; }
    public int FailedTools { get; set; }
    public int GateCount { get; set; }
    public bool AskedUser { get; set; }
    public bool TimedOut { get; set; }
    public string SessionId { get; set; } = "";
}

internal sealed class AcceptanceRunner
{
    private readonly AcceptanceOptions _opts;
    private readonly string _runDir;
    private readonly string _repoRoot;
    private readonly LocalLlm _llm;
    private static readonly JsonSerializerOptions JsonUnsafe = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private readonly List<ScenarioResult> _results = [];
    private int _scenarioSeq;

    public AcceptanceRunner(AcceptanceOptions opts, string runDir, string repoRoot)
    {
        _opts = opts;
        _runDir = runDir;
        _repoRoot = repoRoot;
        _llm = new LocalLlm(opts.BaseUrl, opts.Model);
    }

    public async Task<int> RunAsync()
    {
        Console.WriteLine($"Nova 验收 Agent · 模型：{_opts.Model} @ {_opts.BaseUrl}");
        Console.WriteLine($"沙箱数据目录：{Path.Combine(_runDir, "data")}");
        Console.WriteLine($"报告目录：{_runDir}");
        Console.WriteLine(new string('─', 72));

        // 先确认本地大模型在线（LLM 相关套件需要）；离线时仍跑确定性套件
        var llmOk = false;
        if (_opts.Suite is "all" or "e2e" or "explore" or "quick")
        {
            var probe = await _llm.ChatAsync("你是连通性探针。", "只回复：在线", 60, 0);
            llmOk = probe.Error.Length == 0;
            Console.WriteLine(llmOk ? $"本地大模型：在线（{_opts.Model}）" : $"本地大模型不可用：{probe.Error}（将跳过 LLM 场景）");
            Console.WriteLine(new string('─', 72));
        }

        var wantCore = _opts.Suite == "all" || _opts.Suite == "core" || _opts.Suite == "quick";
        var wantE2e = llmOk && (_opts.Suite == "all" || _opts.Suite == "e2e" || _opts.Suite == "quick");
        var wantExplore = llmOk && _opts.Explore > 0 && (_opts.Suite == "all" || _opts.Suite == "explore");

        var plan = new List<(string Suite, string Id, string Title, Func<ScenarioResult, Task> Run)>();
        if (wantCore)
        {
            plan.Add(("core", "core_default_settings", "默认输出上限与关键常量", CoreDefaultSettingsAsync));
            if (!_opts.SkipRegression)
                plan.Add(("core", "core_regression", "Nova.DeckRegression 全量回归套件", CoreRegressionAsync));
            plan.Add(("core", "core_agent_ui_thinking", "思考动效 / 工具执行动效 / 改动条压缩（真实 WebView2）", CoreAgentUiThinkingAsync));
            plan.Add(("core", "core_aid_paths", "外部教具草稿路径解析与 file.edit / aid.lint 容错", CoreAidPathsAsync));
            plan.Add(("core", "core_render_embed", "整课离屏渲染：带揭示卡 + 外部教具的页面不被压扁 / 裁切", CoreRenderEmbedAsync));
            plan.Add(("core", "core_aid_matrix", "外部教具模板：lint + 渲染矩阵 / 交互 / 重置 / 暗色主题", CoreAidMatrixAsync));
        }
        if (wantE2e)
        {
            plan.Add(("e2e", "e2e_chat_global", "通用助手：无课件上下文也能正常对话（本地模型）", E2EChatGlobalAsync));
            plan.Add(("e2e", "e2e_edit_page", "整课助手：改第 2 页标题并保存 + 校验 + 检查点 + 会话粘性", E2EEditPageAsync));
            plan.Add(("e2e", "e2e_library_table", "课件库上下文：调小表格字号（原课件已有提示不拦截）", E2ELibraryTableAsync));
            plan.Add(("e2e", "e2e_rename", "课件库上下文：重命名课件并同步当前路径", E2ERenameAsync));
            plan.Add(("e2e", "e2e_file_tools", "通用助手：工作区写文件 / 读回 / 搜索", E2EFileToolsAsync));
            plan.Add(("e2e", "e2e_stop_continue", "停止本轮后能继续对话", E2EStopContinueAsync));
            plan.Add(("e2e", "e2e_generate_deck", "通用助手：自主产出新整课课件并自动绑定会话", E2EGenerateDeckAsync));
            plan.Add(("e2e", "e2e_add_external_aid", "整课助手：给末页加「平面截正方体」外部教具并导入 + 版面不裁切", E2EAddExternalAidAsync));
        }

        var exploreSpecs = new List<ExploreSpec>();
        if (wantExplore)
        {
            Console.WriteLine("正在让本地大模型生成探索场景…");
            exploreSpecs = await GenerateExploreSpecsAsync(_opts.Explore);
            Console.WriteLine($"已生成 {exploreSpecs.Count} 个探索场景");
            foreach (var spec in exploreSpecs)
            {
                var captured = spec;
                plan.Add(("explore", "explore_" + captured.Id, "探索 · " + captured.Title, r => RunExploreAsync(captured, r)));
            }
        }

        var only = _opts.Only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (only.Length > 0)
            plan = plan.Where(p => only.Any(o => p.Id == o || p.Id.Contains(o, StringComparison.OrdinalIgnoreCase))).ToList();

        foreach (var step in plan)
        {
            var result = new ScenarioResult { Id = step.Id, Title = step.Title, Suite = step.Suite };
            var sw = Stopwatch.StartNew();
            Console.WriteLine($"[{_results.Count + 1}] {step.Id} · {step.Title}");
            try
            {
                await step.Run(result);
            }
            catch (Exception ex)
            {
                result.Check("未捕获异常", false, ex.GetBaseException().Message);
                result.Error = ex.GetBaseException().Message;
            }
            finalizeStatus(result);
            sw.Stop();
            result.DurationMs = sw.ElapsedMilliseconds;
            _results.Add(result);
            PrintResult(result);
            SaveReport();
        }

        if (_results.Count == 0)
        {
            Console.WriteLine("没有匹配任何场景可运行。");
            return 2;
        }
        Console.WriteLine(new string('─', 72));
        var pass = _results.Count(r => r.Status == "pass");
        var warn = _results.Count(r => r.Status == "warn");
        var fail = _results.Count(r => r.Status == "fail");
        Console.WriteLine($"验收完成：通过 {pass} · 警告 {warn} · 失败 {fail} · 共 {_results.Count}");
        Console.WriteLine($"报告：{Path.Combine(_runDir, "report.html")}");
        return fail > 0 ? 1 : 0;
    }

    private static void finalizeStatus(ScenarioResult r)
    {
        if (r.Error.Length > 0)
        {
            r.Status = "fail";
            return;
        }
        if (r.Checks.Any(c => !c.Ok))
        {
            r.Status = "fail";
            return;
        }
        r.Status = r.JudgeVerdict.Equals("warn", StringComparison.OrdinalIgnoreCase) ? "warn" : "pass";
    }

    private void PrintResult(ScenarioResult r)
    {
        foreach (var c in r.Checks)
            Console.WriteLine($"    {(c.Ok ? "✓" : "✗")} {c.Name}{(c.Detail.Length > 0 ? " — " + TrimText(c.Detail, 220) : "")}");
        Console.WriteLine($"    → {r.Status.ToUpperInvariant()}（{r.DurationMs / 1000.0:0.0}s）");
        if (_opts.Verbose && r.ToolTrace.Count > 0)
            foreach (var t in r.ToolTrace) Console.WriteLine("       · " + TrimText(t, 200));
    }

    // ==================== 沙箱 / 夹具 ====================

    private string NewScenarioDir(string id)
    {
        var dir = Path.Combine(_runDir, "scenarios", $"{++_scenarioSeq:00}_{id}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private AcceptanceHost NewHost(string scope, bool seedDeck, out string seedPath)
    {
        var host = new AcceptanceHost { Scope = scope };
        seedPath = "";
        if (seedDeck)
        {
            var (ok, path, err) = host.SeedYaml(Fixtures.BaseDeck);
            if (!ok) throw new InvalidOperationException("夹具课件创建失败：" + err);
            seedPath = path;
        }
        return host;
    }

    private string ChapterDir() => Path.Combine(CoursewareStore.Root, CoursewareStore.ChapterFolderName(Fixtures.ChapterName));

    private static string TrimText(string s, int max)
    {
        s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static string Str(JsonNode? n, string key)
    {
        if (n is JsonObject o && o[key] is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s ?? "";
            return v.ToJsonString();
        }
        return "";
    }

    private static bool Bool(JsonNode? n, string key)
        => n is JsonObject o && o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static int CountArray(JsonNode? n, string key)
        => n is JsonObject o && o[key] is JsonArray a ? a.Count : 0;

    private static int IntOf(JsonNode? n, string key)
    {
        if (n is JsonObject o && o[key] is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        }
        return 0;
    }

    // ==================== 确定性核心套件 ====================

    private async Task CoreDefaultSettingsAsync(ScenarioResult r)
    {
        await Task.Yield();
        r.Check("LlmMaxOutputTokens 默认 0（不发送 max_tokens）",
            AppSettings.LlmMaxOutputTokens == 0 && !AppSettings.LlmMaxOutputTokensConfigured,
            $"tokens={AppSettings.LlmMaxOutputTokens}, configured={AppSettings.LlmMaxOutputTokensConfigured}, model={AppSettings.LlmModel}");
        r.Check("NormalizeMaxOutputTokens：0 保持 0，大值原样保留",
            AppSettings.NormalizeMaxOutputTokens(0) == 0 && AppSettings.NormalizeMaxOutputTokens(300000) == 300000);
        r.Check("识别 finish_reason=length（思考烧光预算）与空回复",
            AgentLlmClient.IsLengthLimitError("模型没有返回内容（finish_reason=length）") &&
            AgentLoop.IsEmptyReplyError("模型没有返回内容（finish_reason=stop）") &&
            !AgentLlmClient.IsLengthLimitError("模型没有返回内容（finish_reason=stop）"));
        r.Check("本地模型指向验收沙箱（不读老师真实设置）",
            AppSettings.LlmBaseUrl.TrimEnd('/').Equals(_opts.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase),
            AppSettings.LlmBaseUrl);
    }

    private async Task CoreRegressionAsync(ScenarioResult r)
    {
        var proj = Path.Combine(_repoRoot, "tests", "Nova.DeckRegression", "Nova.DeckRegression.csproj");
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("--project");
        psi.ArgumentList.Add(proj);
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("q");
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        var exited = await Task.Run(() => p.WaitForExit(240_000));
        if (!exited)
        {
            try { p.Kill(true); } catch { /* ignore */ }
            r.Check("回归套件在 240s 内完成", false, "超时");
            return;
        }
        var output = await stdout;
        var err = await stderr;
        var ok = p.ExitCode == 0 && output.Contains("全部通过", StringComparison.Ordinal);
        r.Check("Nova.DeckRegression 全部通过", ok,
            $"exit={p.ExitCode} · {TrimText(output.Split('\n').LastOrDefault(x => x.Trim().Length > 0) ?? "", 160)} {TrimText(err, 120)}");
        if (!ok)
        {
            var failLines = output.Split('\n').Where(l => l.Contains("失败", StringComparison.Ordinal) || l.Contains("FAIL", StringComparison.OrdinalIgnoreCase)).Take(8);
            r.Check("回归失败摘要", false, string.Join(" | ", failLines));
        }
    }

    private async Task CoreAgentUiThinkingAsync(ScenarioResult r)
    {
        var dir = NewScenarioDir(r.Id);
        var indexPath = ExtractAgentUi(dir);
        r.Check("对话页资源可提取", File.Exists(indexPath) && File.Exists(Path.Combine(dir, "app.js")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await OffscreenWebHost.WithHostAsync<bool>(520, 760, async host =>
        {
            await host.NavigateAsync(indexPath, cts.Token);
            var loaded = await host.WaitForFlagAsync(
                "document.readyState === 'complete' && typeof window.__accSend === 'function'", 12000, cts.Token);
            var diag = loaded ? "" : TrimText(await EvalText(host, "JSON.stringify({ready:document.readyState,installed:!!window.__accMockInstalled,send:typeof window.__accSend,errs:window.__novaErrors||[]})"), 300);
            r.Check("对话页加载并挂上消息桥", loaded, diag);
            if (!loaded) return true;

            await host.EvalAsync("window.__accSend({kind:'event',event:{type:'run_start',runId:'r_acc',sessionId:'s_acc'}})");
            await host.EvalAsync("window.__accSend({kind:'event',event:{type:'reasoning_delta',text:'先想清楚：平面截正方体，截面最多是几边形？'}})");
            var state1 = JsonNode.Parse(await EvalText(host, "JSON.stringify({thinking:!!document.querySelector('.reasoning.thinking'),label:(document.querySelector('.reasoning.thinking .reasoning-label')||{}).textContent||'',count:(document.querySelector('.reasoning.thinking .reasoning-count')||{}).textContent||'',dots:!!document.querySelector('.reasoning.thinking .reasoning-dots')})")) as JsonObject;
            r.Check("思考中：进入 .thinking 状态并显示「正在思考」",
                Bool(state1, "thinking") && Str(state1, "label").Contains("正在思考"),
                $"label={Str(state1, "label")} count={Str(state1, "count")}");
            r.Check("思考中：右侧显示「已用时」+ 字数",
                Str(state1, "count").Contains("已用时") && Str(state1, "count").Contains("字"),
                Str(state1, "count"));
            r.Check("思考中：动态元素（跳动点）存在", Bool(state1, "dots"));

            await Task.Delay(1400, cts.Token);
            var count2 = Str(JsonNode.Parse(await EvalText(host, "JSON.stringify({count:(document.querySelector('.reasoning.thinking .reasoning-count')||{}).textContent||''})")) as JsonObject, "count");
            var secMatch = Regex.Match(count2, @"已用时\s*(\d+)\s*秒");
            r.Check("思考中：用时随秒刷新", secMatch.Success && int.Parse(secMatch.Groups[1].Value) >= 1, count2);

            // 发送一段正文 delta 后思考应自动收束为静态摘要（与本轮结束无关）
            await host.EvalAsync("window.__accSend({kind:'event',event:{type:'delta',text:'截面最多是六边形。'}})");
            var state3 = JsonNode.Parse(await EvalText(host, "JSON.stringify({done:!!document.querySelector('.reasoning.done'),thinking:!!document.querySelector('.reasoning.thinking'),label:(document.querySelector('.reasoning.done .reasoning-label')||{}).textContent||'',count:(document.querySelector('.reasoning.done .reasoning-count')||{}).textContent||''})")) as JsonObject;
            r.Check("开始输出正文：思考收为 done 并显示「已思考 N 秒」",
                Bool(state3, "done") && !Bool(state3, "thinking") && Str(state3, "label") == "思考过程" &&
                Str(state3, "count").Contains("已思考") && Str(state3, "count").Contains("秒") && Str(state3, "count").Contains("字"),
                $"{Str(state3, "label")} | {Str(state3, "count")}");

            await host.EvalAsync("window.__accSend({kind:'event',event:{type:'run_end',runId:'r_acc',status:'ok',elapsedMs:1600}})");
            await Task.Delay(120, cts.Token);

            // ── 工具执行动效：长时间执行 / 查验图片沿用「正在思考」的流光 + 光环 + 实时用时 ──
            await host.EvalAsync("window.__accSend({kind:'event',event:{type:'run_start',runId:'r_acc2',sessionId:'s_acc'}})");
            await host.EvalAsync("window.__accSend({kind:'event',event:{type:'tool_start',callId:'c1',name:'vision.check',brief:'查验图片',argsPreview:'{\"images\":2}'}})");
            var tool1 = JsonNode.Parse(await EvalText(host, "JSON.stringify({running:!!document.querySelector('.card.tool.running'),title:(document.querySelector('.card.tool.running .tool-title')||{}).textContent||'',status:(document.querySelector('.card.tool.running .status')||{}).textContent||'',dots:!!document.querySelector('.card.tool.running .tool-dots')})")) as JsonObject;
            r.Check("工具执行中：进入 .running 辉光状态并显示标题「查验图片」",
                Bool(tool1, "running") && Str(tool1, "title").Contains("查验图片"),
                Str(tool1, "title"));
            r.Check("工具执行中：状态显示「执行中 + 已用时」与跳动点",
                Str(tool1, "status").Contains("执行中") && Str(tool1, "status").Contains("已用时") && Bool(tool1, "dots"),
                Str(tool1, "status"));
            await Task.Delay(1300, cts.Token);
            var toolStatus2 = Str(JsonNode.Parse(await EvalText(host, "JSON.stringify({status:(document.querySelector('.card.tool.running .status')||{}).textContent||''})")) as JsonObject, "status");
            var toolSec = Regex.Match(toolStatus2, @"已用时\s*(\d+)\s*秒");
            r.Check("工具执行中：用时随秒刷新", toolSec.Success && int.Parse(toolSec.Groups[1].Value) >= 1, toolStatus2);
            await host.EvalAsync("window.__accSend({kind:'event',event:{type:'tool_done',callId:'c1',ok:true,summary:'查验通过'}})");
            var tool3 = JsonNode.Parse(await EvalText(host, "JSON.stringify({running:!!document.querySelector('.card.tool.running'),done:!!document.querySelector('.card.tool.done'),status:(document.querySelector('.card.tool.done .status')||{}).textContent||''})")) as JsonObject;
            r.Check("工具执行结束：收为 .done 并显示结果与耗时",
                !Bool(tool3, "running") && Bool(tool3, "done") && Str(tool3, "status").Contains("查验通过") && Str(tool3, "status").Contains("秒"),
                Str(tool3, "status"));

            // ── 改动卡片压缩：连续 5 次改动合并为一行（约 22px），展开才看明细，回退只是右侧兜底 ──
            for (var i = 1; i <= 5; i++)
            {
                var ev = $"{{\"type\":\"changeset\",\"status\":\"applied\",\"checkpointId\":\"ckpt{i}\",\"canRevert\":true,\"items\":[{{\"kind\":\"change\",\"summary\":\"第 {i} 次改动\",\"pageTitle\":\"第{(i % 4) + 1}页\"}}]}}";
                await host.EvalAsync("window.__accSend({kind:'event',event:" + ev + "})");
            }
            var group1 = JsonNode.Parse(await EvalText(host, "JSON.stringify({count:document.querySelectorAll('.card.changeset.compact').length,groups:document.querySelectorAll('.card.changeset').length,title:(document.querySelector('.card.changeset .cs-title')||{}).textContent||'',meta:(document.querySelector('.card.changeset .cs-meta')||{}).textContent||'',steps:document.querySelectorAll('.card.changeset .cs-step').length,height:Math.round((document.querySelector('.card.changeset')||{getBoundingClientRect:function(){return{height:999}}}).getBoundingClientRect().height),bodyDisplay:getComputedStyle(document.querySelector('.card.changeset .cs-body')||document.body).display,revert:(document.querySelector('.cs-revert')||{}).textContent||''})")) as JsonObject;
            r.Check("多次改动合并成 1 张紧凑卡片（不再几十张霸屏）",
                IntOf(group1, "count") == 1 && IntOf(group1, "groups") == 1 && IntOf(group1, "steps") == 5 &&
                Str(group1, "meta").Contains("5 步") && Str(group1, "meta").Contains("5 项"),
                $"count={IntOf(group1, "count")} steps={IntOf(group1, "steps")} meta={Str(group1, "meta")}");
            r.Check("改动条默认折叠且高度压到极致（≤ 36px）",
                IntOf(group1, "height") <= 36 && Str(group1, "bodyDisplay") == "none",
                $"height={IntOf(group1, "height")} bodyDisplay={Str(group1, "bodyDisplay")}");
            r.Check("回退本轮为右侧兜底按钮", Str(group1, "revert").Contains("回退本轮"), Str(group1, "revert"));
            await host.EvalAsync("document.querySelector('.card.changeset .cs-head').click()");
            var group2 = JsonNode.Parse(await EvalText(host, "JSON.stringify({open:document.querySelector('.card.changeset').classList.contains('open'),bodyDisplay:getComputedStyle(document.querySelector('.card.changeset .cs-body')).display,items:document.querySelectorAll('.card.changeset .cs-item').length})")) as JsonObject;
            r.Check("点击改动条可展开查看每次改动明细", Bool(group2, "open") && Str(group2, "bodyDisplay") == "block" && IntOf(group2, "items") == 5,
                $"items={IntOf(group2, "items")}");
            await host.EvalAsync("document.querySelector('.cs-revert').click()");
            await Task.Delay(80, cts.Token);
            var revertPosted = await EvalText(host, "JSON.stringify((window.__accPosted||[]).some(function(m){ if(typeof m === 'string'){ try { m = JSON.parse(m); } catch(e){ return false; } } return m && m.type === 'revert' && m.checkpointId === 'ckpt1'; }))");
            r.Check("回退按钮可用：用本轮第一个检查点回退整轮改动", revertPosted == "true" || revertPosted.Contains("true"), revertPosted);
            await host.EvalAsync("window.__accSend({kind:'event',event:{type:'run_end',runId:'r_acc2',status:'ok',elapsedMs:2000}})");
            return true;
        }, cts.Token);
    }

    private static string ExtractAgentUi(string dir)
    {
        Directory.CreateDirectory(dir);
        var asm = typeof(AgentChatPanel).Assembly;
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (!name.StartsWith("Nova.Agent.", StringComparison.Ordinal)) continue;
            var file = name switch
            {
                "Nova.Agent.index.html" => "index.html",
                "Nova.Agent.style.css" => "style.css",
                "Nova.Agent.app.js" => "app.js",
                _ => "",
            };
            if (file.Length == 0) continue;
            using var s = asm.GetManifestResourceStream(name);
            if (s is null) continue;
            using var reader = new StreamReader(s, Encoding.UTF8);
            File.WriteAllText(Path.Combine(dir, file), reader.ReadToEnd(), new UTF8Encoding(false));
        }
        var indexPath = Path.Combine(dir, "index.html");
        var html = File.ReadAllText(indexPath, Encoding.UTF8);
        // 注意：离屏 WebView2 自身已注入只读的 window.chrome.webview，必须用 defineProperty 替换成消息桥，
        // 并且插在 </head> 前（不能挤掉靠前的 <meta charset>）
        const string mock = """
            <script>
            (function(){
              var mock = {
                addEventListener: function(type, fn){ if (type === 'message') window.__accSend = function(msg){ fn({ data: msg }); }; },
                postMessage: function(m){ window.__accPosted = window.__accPosted || []; window.__accPosted.push(m); }
              };
              window.__accPosted = [];
              var ok = false;
              try { Object.defineProperty(window, 'chrome', { value: { webview: mock }, configurable: true, writable: true }); ok = true; } catch(e){}
              if (!ok && window.chrome) { try { Object.defineProperty(window.chrome, 'webview', { value: mock, configurable: true, writable: true }); ok = true; } catch(e){} }
              if (!ok) { try { window.chrome.webview = mock; ok = true; } catch(e){} }
              window.__accMockInstalled = ok;
            })();
            </script>
            """;
        html = Regex.IsMatch(html, "</head>", RegexOptions.IgnoreCase)
            ? Regex.Replace(html, "</head>", mock + "\n</head>", RegexOptions.IgnoreCase)
            : mock + html;
        File.WriteAllText(indexPath, html, new UTF8Encoding(false));
        return indexPath;
    }

    private static async Task<string> EvalText(OffscreenWebHost host, string js)
    {
        var raw = await host.EvalAsync(js);
        if (string.IsNullOrWhiteSpace(raw) || raw == "null") return "";
        try { return JsonSerializer.Deserialize<string>(raw) ?? ""; }
        catch { return raw.Trim('"'); }
    }

    private async Task CoreAidPathsAsync(ScenarioResult r)
    {
        await Task.Yield();
        var draftDir = Path.Combine(App.DataRoot, "agent", "aid-drafts");
        Directory.CreateDirectory(draftDir);
        var draftPath = Path.Combine(draftDir, "验收路径草稿.html");
        const string html = "<!doctype html><html><body><canvas id='cv'></canvas><script>/* draft */</script></body></html>";
        File.WriteAllText(draftPath, html, new UTF8Encoding(false));
        r.Artifacts.Add(draftPath);

        foreach (var raw in new[] { draftPath, "agent/aid-drafts/验收路径草稿.html", "aid-drafts/验收路径草稿.html", "验收路径草稿.html" })
        {
            var ok = DeckTools.TryResolveAgentPath(raw, forWrite: true, out var full, out var err, out var root);
            r.Check($"file.* 可定位教具草稿：{raw}",
                ok && string.Equals(Path.GetFullPath(full), Path.GetFullPath(draftPath), StringComparison.OrdinalIgnoreCase) && root == "workspace",
                ok ? $"root={root} full={full}" : err);
        }

        var reg = new ToolRegistry();
        DeckTools.Register(reg);
        var host = new AcceptanceHost { Scope = "courseware" };
        var gate = new AgentGate(_ => { });
        var ctx = new AgentToolContext { Host = host, Session = new AgentSession(), Gate = gate, Emit = _ => { }, Model = new AgentModelConfig() };

        // aid.lint：带/不带前缀、只给文件名都应找到草稿
        foreach (var raw in new[] { draftPath, "agent/aid-drafts/验收路径草稿.html", "验收路径草稿.html" })
        {
            var args = JsonSerializer.Serialize(new Dictionary<string, object> { ["htmlPath"] = raw });
            var res = await reg.Find("aid.lint")!.Handler(ctx, JsonDocument.Parse(args).RootElement, CancellationToken.None);
            r.Check($"aid.lint 可解析草稿路径：{Path.GetFileName(raw)}", res.Ok, res.Ok ? "" : res.Error);
        }

        // file.edit：模型习惯用局部替换改教具草稿，应自动放行（不弹权限），并且 oldText 不匹配时给出改用 aid.write 的提示
        var editArgs = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["path"] = "agent/aid-drafts/验收路径草稿.html",
            ["oldText"] = "/* draft */",
            ["newText"] = "/* edited */",
        });
        var editRes = await reg.Find("file.edit")!.Handler(ctx, JsonDocument.Parse(editArgs).RootElement, CancellationToken.None);
        r.Check("file.edit 可自动放行修改教具草稿（不弹确认卡）",
            editRes.Ok && File.ReadAllText(draftPath).Contains("/* edited */") && host.GateCalls.Count == 0,
            editRes.Ok ? "" : editRes.Error);
        var missArgs = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["path"] = "验收路径草稿.html",
            ["oldText"] = "不存在的片段",
            ["newText"] = "x",
        });
        var missRes = await reg.Find("file.edit")!.Handler(ctx, JsonDocument.Parse(missArgs).RootElement, CancellationToken.None);
        r.Check("file.edit 匹配失败时提示改用 aid.write 整份覆盖", !missRes.Ok && missRes.Error.Contains("aid.write"), missRes.Error);
    }

    private async Task CoreRenderEmbedAsync(ScenarioResult r)
    {
        var scenarioDir = NewScenarioDir(r.Id);
        // 教具素材：骨架模板通过 lint（与真实教具同路径：<章节目录>/assets/教具/）
        var assetDir = Path.Combine(ChapterDir(), "assets", "教具");
        Directory.CreateDirectory(assetDir);
        File.WriteAllText(Path.Combine(assetDir, Fixtures.AidFileName), AidGuide.Template, new UTF8Encoding(false));

        var host = new AcceptanceHost { Scope = "courseware" };
        var (okSeed, seedPath, seedErr) = host.SeedYaml(Fixtures.RenderDeckWithEmbed);
        r.Check("夹具：带外部教具的整课课件创建成功", okSeed, seedErr);
        if (!okSeed) return;
        r.Artifacts.Add(seedPath);
        var lesson = CoursewareLibraryWindow.LoadLesson(seedPath);
        var last = lesson?.Cycles.SelectMany(c => c.Slides).LastOrDefault();
        r.Check("夹具：末页解析出 embed 并已内联 HTML",
            last?.Embed is { Html.Length: > 200 } && !string.IsNullOrWhiteSpace(last.Embed.Src),
            $"src={last?.Embed?.Src} htmlLen={last?.Embed?.Html?.Length ?? 0}");
        if (lesson is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(240));
        var (res, err) = await DeckRenderService.RenderAsync(lesson, "acceptance-embed-" + r.Id, null, null, 1280, 720, 1, true, false, cts.Token);
        r.Check("离屏渲染成功", res is not null, err);
        if (res is null) return;

        var allPagesOk = true;
        var detail = new List<string>();
        foreach (var pg in res.Pages)
        {
            var oy = IntOf(pg.Metrics, "overflowY");
            var ox = IntOf(pg.Metrics, "overflowX");
            var clip = CountArray(pg.Metrics, "clipped");
            var oov = CountArray(pg.Metrics, "outOfView");
            var overlap = CountArray(pg.Metrics, "overlap");
            var pageOk = ox <= 4 && oy <= 4 && clip == 0 && oov == 0 && overlap == 0;
            if (!pageOk)
            {
                allPagesOk = false;
                detail.Add($"第{pg.Index}页《{pg.Title}》 ox={ox} oy={oy} clipped={clip} oov={oov} overlap={overlap}");
            }
            if (pg.ImagePath.Length > 0 && File.Exists(pg.ImagePath))
            {
                var len = new FileInfo(pg.ImagePath).Length;
                if (len < 8000) { allPagesOk = false; detail.Add($"第{pg.Index}页截图过小（{len}B）"); }
                if (pg.Index == res.Pages.Count) r.Artifacts.Add(pg.ImagePath);
            }
            if (_opts.Verbose)
                Console.WriteLine($"      · 第{pg.Index}页《{pg.Title}》 zoom={pg.Metrics["zoom"]} fontMin={pg.Metrics["fontMinPx"]} ox={ox} oy={oy} clip={clip} oov={oov}");
            if ((pg.Metrics["clipped"]?.ToJsonString() ?? "").Contains("embedbox", StringComparison.OrdinalIgnoreCase))
            { allPagesOk = false; detail.Add($"第{pg.Index}页 embedbox 被裁切：" + pg.Metrics["clipped"]?.ToJsonString()); }
        }
        r.Check($"全部 {res.Pages.Count} 页无溢出 / 裁切 / 越界 / 重叠（含末页教具）", allPagesOk, string.Join("；", detail));
        var lastPage = res.Pages.LastOrDefault();
        r.Check("末页最小字号可读（仅正文/控件）", lastPage is null || DoubleOf(lastPage.Metrics, "fontMinPx") >= 8.5,
            lastPage is null ? "" : $"fontMinPx={DoubleOf(lastPage.Metrics, "fontMinPx")}");
    }

    private static double DoubleOf(JsonNode? n, string key)
    {
        if (n is JsonObject o && o[key] is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
        }
        return 0;
    }

    private async Task CoreAidMatrixAsync(ScenarioResult r)
    {
        var dir = NewScenarioDir(r.Id);
        var htmlPath = Path.Combine(dir, "aid-template.html");
        File.WriteAllText(htmlPath, AidGuide.Template, new UTF8Encoding(false));
        var issues = AidLint.Lint(AidGuide.Template);
        var errs = issues.Where(i => i.Severity == "error").ToList();
        var warns = issues.Where(i => i.Severity != "error").ToList();
        r.Check("骨架模板 lint 0 error", errs.Count == 0,
            string.Join("; ", errs.Select(i => i.Code + ":" + i.Message)));
        r.Check("骨架模板 lint 0 warning", warns.Count == 0,
            string.Join("; ", warns.Select(i => i.Code + ":" + i.Message)));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(240));
        var sizes = new List<(int W, int H)> { (1280, 720), (720, 700) };
        var themes = new List<string> { "light", "dark" };
        var (res, err) = await AidRenderService.RenderAsync(htmlPath, sizes, themes, false, cts.Token, null);
        r.Check("教具矩阵渲染成功", res is not null, err);
        if (res is null) return;
        r.Check("矩阵截图数量正确（2 尺寸 × 2 主题 × 3 状态 = 12）", res.Shots.Count == 12, $"实际 {res.Shots.Count}");
        r.Check("矩阵版面量测：shotsWithIssues = 0", IntOf(res.Metrics, "shotsWithIssues") == 0,
            $"shotsWithIssues={IntOf(res.Metrics, "shotsWithIssues")} clipped={CountArray(res.Metrics, "clipped")} oov={CountArray(res.Metrics, "outOfView")} overlap={CountArray(res.Metrics, "overlap")}");
        r.Check("矩阵交互 / 重置 / 主题 / 动作无问题",
            CountArray(res.Metrics, "interactionIssues") == 0 && CountArray(res.Metrics, "resetIssues") == 0 &&
            CountArray(res.Metrics, "themeIssues") == 0 && CountArray(res.Metrics, "actionErrors") == 0,
            string.Join(" | ", new[] { "interactionIssues", "resetIssues", "themeIssues", "actionErrors" }
                .Select(k => k + "=" + CountArray(res.Metrics, k))));
        r.Check("矩阵脚本无报错", CountArray(res.Metrics, "consoleErrors") == 0,
            (res.Metrics["consoleErrors"]?.ToJsonString() ?? "").Length > 2 ? res.Metrics["consoleErrors"]!.ToJsonString() : "");
        foreach (var shot in res.Shots.Take(2))
            if (shot.ImagePath.Length > 0 && File.Exists(shot.ImagePath)) r.Artifacts.Add(shot.ImagePath);
    }

    // ==================== LLM 端到端场景 ====================

    private async Task<TurnOutcome> RunTurnAsync(AcceptanceHost host, string prompt, int timeoutSec, Action<CoursewareAgentService>? whileRunning = null)
    {
        var events = new List<JsonObject>();
        CoursewareAgentService? svc = null;
        void Emit(JsonObject ev)
        {
            lock (events) events.Add(ev.DeepClone().AsObject());
            var t = Str(ev, "type");
            if (t == "gate_pending")
            {
                var id = Str(ev, "permitId");
                if (id.Length > 0) svc?.ResolveGate(id, "allow");
            }
        }
        svc = new CoursewareAgentService(host, Emit);
        host.OnCoursewareChanged = (path, title) => svc?.BindCurrentSessionToCourseware(path, title);
        svc.EnsureSession();
        svc.NewSession();
        var session = svc.CurrentSession;
        var outcome = new TurnOutcome { Host = host, Service = svc, SessionId = session?.Id ?? "" };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        var sw = Stopwatch.StartNew();
        try
        {
            whileRunning?.Invoke(svc);
            await svc.SendAsync(prompt, cts.Token);
        }
        catch (OperationCanceledException)
        {
            outcome.TimedOut = true;
            outcome.Error = "场景超时（" + timeoutSec + "s）";
        }
        catch (Exception ex)
        {
            outcome.Error = ex.GetBaseException().Message;
        }
        sw.Stop();
        outcome.ElapsedMs = sw.ElapsedMilliseconds;
        outcome.Events.AddRange(events);
        outcome.Messages.AddRange((session?.Messages ?? []).Select(m => new MessageView
        {
            Role = m.Role,
            Name = m.Name ?? "",
            Content = m.Content ?? "",
            Reasoning = m.Reasoning ?? "",
        }));
        outcome.FinalText = outcome.Messages.LastOrDefault(m => m.Role == "assistant" && m.Content.Trim().Length > 0)?.Content ?? "";
        foreach (var ev in events)
        {
            var t = Str(ev, "type");
            if (t == "run_end") outcome.RunStatus = Str(ev, "status");
            else if (t == "tool_done")
            {
                var ok = Bool(ev, "ok");
                if (!ok) outcome.FailedTools++;
                outcome.ToolTrace.Add($"{(ok ? "✓" : "✗")} {Str(ev, "name")} · {TrimText(Str(ev, "summary"), 180)}");
            }
            else if (t == "gate_pending") outcome.GateCount++;
            else if (t == "ask") outcome.AskedUser = true;
            else if (t == "error" && outcome.Error.Length == 0) outcome.Error = "error 事件：" + Str(ev, "message");
        }
        return outcome;
    }

    private static void CopyOutcome(ScenarioResult r, TurnOutcome o)
    {
        r.FinalText = o.FinalText;
        r.Messages.AddRange(o.Messages);
        r.ToolTrace.AddRange(o.ToolTrace);
        r.Events.AddRange(o.Events);
        if (o.Error.Length > 0) r.Error = o.Error;
    }

    private async Task<bool> TryJudgeAsync(ScenarioResult r, TurnOutcome o)
    {
        if (_opts.NoJudge) return true;
        var trace = string.Join("\n", o.ToolTrace.Take(40));
        var msgs = o.Messages.Where(m => m.Role == "assistant" && m.Content.Trim().Length > 0)
            .TakeLast(3).Select(m => TrimText(m.Content, 600));
        var system = """
            你是严格的软件验收评审员。根据老师的原始请求、助手最终回答、工具调用轨迹与错误信息，判断任务是否被正确完成、是否存在异常（重复调用 / 报错后不恢复 / 答非所问 / 未实际改动却宣称完成 / 编造内容）。
            只输出 JSON，不要解释或 markdown：
            {"verdict":"pass|warn|fail","score":0-100,"summary":"一句话结论","issues":["具体问题，没有就空数组"]}
            pass=明确完成且无明显异常；warn=基本完成但有可疑点或小问题；fail=未完成/报错/明显错误。
            """;
        var user = $"""
            老师请求：{r.Prompt}
            上下文：{o.Host.Scope}{(!string.IsNullOrWhiteSpace(o.Host.CoursewarePath) ? "｜课件=" + Path.GetFileName(o.Host.CoursewarePath) : "")}
            运行状态：{o.RunStatus}｜用时：{o.ElapsedMs / 1000.0:0.0}s｜工具失败数：{o.FailedTools}｜等待确认：{o.GateCount}｜是否追问：{o.AskedUser}
            工具调用轨迹：
            {(trace.Length > 0 ? TrimText(trace, 4000) : "（无工具调用）")}

            助手最终回答：
            {(msgs.Any() ? string.Join("\n---\n", msgs) : "（无正文回答）")}

            错误：{(o.Error.Length > 0 ? TrimText(o.Error, 500) : "无")}
            """;
        var (text, err) = await _llm.ChatAsync(system, user, 180, 0.1);
        if (err.Length > 0)
        {
            r.Check("LLM 评审调用成功", false, err);
            return false;
        }
        var node = ParseFirstJsonObject(text);
        if (node is null)
        {
            r.Check("LLM 评审返回可解析 JSON", false, TrimText(text, 300));
            return false;
        }
        var verdict = Str(node, "verdict").ToLowerInvariant();
        if (verdict is not ("pass" or "warn" or "fail")) verdict = "warn";
        r.JudgeVerdict = verdict;
        r.JudgeSummary = Str(node, "summary");
        var issues = node["issues"] is JsonArray ia ? ia.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() : [];
        r.Check("LLM 评审：任务完成质量", verdict != "fail",
            verdict + (r.JudgeSummary.Length > 0 ? " · " + r.JudgeSummary : "") + (issues.Count > 0 ? " · 问题：" + string.Join("；", issues) : ""));
        return verdict != "fail";
    }

    private static JsonObject? ParseFirstJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var a = text.IndexOf('{');
        var b = text.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        try { return JsonNode.Parse(text[a..(b + 1)]) as JsonObject; } catch { return null; }
    }

    private async Task E2EChatGlobalAsync(ScenarioResult r)
    {
        var host = new AcceptanceHost { Scope = "global" };
        r.Prompt = "请只回复两个字：收到";
        var o = await RunTurnAsync(host, r.Prompt, Math.Min(_opts.TimeoutSec, 180));
        CopyOutcome(r, o);
        r.Check("无课件上下文也能完成对话（无超时/异常）", !o.TimedOut && o.Error.Length == 0 && o.RunStatus == "ok",
            $"status={o.RunStatus} err={TrimText(o.Error, 160)}");
        r.Check("回复包含「收到」", o.FinalText.Contains("收到", StringComparison.Ordinal), TrimText(o.FinalText, 120));
        await TryJudgeAsync(r, o);
    }

    private async Task E2EEditPageAsync(ScenarioResult r)
    {
        var host = NewHost("courseware", true, out var seedPath);
        r.Artifacts.Add(seedPath);
        r.Prompt = "请把第 2 页的标题改成「面动成体（旋转）」，其余页面保持不动。";
        var o = await RunTurnAsync(host, r.Prompt, _opts.TimeoutSec);
        CopyOutcome(r, o);
        r.Check("本轮正常结束", !o.TimedOut && o.Error.Length == 0 && o.RunStatus == "ok",
            $"status={o.RunStatus} err={TrimText(o.Error, 160)}");
        var lesson = host.CoursewarePath is { Length: > 0 } hp && File.Exists(hp) ? CoursewareLibraryWindow.LoadLesson(hp) : null;
        var slides = lesson?.Cycles.SelectMany(c => c.Slides).ToList() ?? [];
        r.Check("第 2 页标题已改成「面动成体（旋转）」",
            slides.Count >= 4 && slides[1].Title.Contains("面动成体（旋转）", StringComparison.Ordinal),
            slides.Count > 1 ? slides[1].Title : "课件未加载");
        r.Check("其余页标题未改动",
            slides.Count >= 4 && slides[0].Title == "点、线、面、体" && slides[2].Title == "长方体纸盒的尺寸" && slides[3].Title == "培优：截面可能是什么形状");
        r.Check("有实际写入的变更 / 检查点", o.Events.Any(e => Str(e, "type") == "changeset") || host.ApplyNotes.Count > 0,
            $"applyNotes={host.ApplyNotes.Count}");
        r.Check("本轮无工具失败", o.FailedTools == 0, "失败工具数=" + o.FailedTools);

        // 会话粘性：新建一个服务实例（模拟重开窗口）应恢复刚才这段会话
        var host2 = new AcceptanceHost { Scope = "courseware", CoursewarePath = host.CoursewarePath, CoursewareTitle = host.CoursewareTitle };
        var svc2 = new CoursewareAgentService(host2, _ => { });
        svc2.EnsureSession();
        r.Check("重开窗口恢复上次停留的对话", svc2.CurrentSession?.Id == o.SessionId,
            $"原={o.SessionId} 新={svc2.CurrentSession?.Id}");
        await TryJudgeAsync(r, o);
    }

    private async Task E2ELibraryTableAsync(ScenarioResult r)
    {
        var host = NewHost("library", true, out var seedPath);
        r.Artifacts.Add(seedPath);
        r.Prompt = "把第 3 页表格的字号调小一点，只调字号，不要改表格内容和其他页。";
        var o = await RunTurnAsync(host, r.Prompt, _opts.TimeoutSec);
        CopyOutcome(r, o);
        r.Check("课件库上下文本轮正常结束", !o.TimedOut && o.Error.Length == 0 && o.RunStatus == "ok",
            $"status={o.RunStatus} err={TrimText(o.Error, 160)}");
        var lesson = host.CoursewarePath is { Length: > 0 } hp && File.Exists(hp) ? CoursewareLibraryWindow.LoadLesson(hp) : null;
        var slides = lesson?.Cycles.SelectMany(c => c.Slides).ToList() ?? [];
        var tableSlide = slides.Count > 2 ? slides[2] : null;
        var tableJson = tableSlide == null ? "" : JsonSerializer.Serialize(tableSlide, JsonUnsafe);
        // 原页表格内容不变
        r.Check("表格内容未被破坏（仍含 小纸盒 / 大纸盒）", tableJson.Contains("小纸盒") && tableJson.Contains("大纸盒"), TrimText(tableJson, 160));
        r.Check("第 3 页有保存动作（host 收到 Apply / 变更事件）",
            host.ApplyNotes.Count > 0 || o.Events.Any(e => Str(e, "type") == "changeset"),
            $"applyNotes={host.ApplyNotes.Count} failed={o.FailedTools}");
        // 检查字号字段变化（tableFont/tableScale 或 inline 样式）
        var scaleMatch = Regex.Match(tableJson, "\"TableScale\":\\s*([0-9.]+)");
        var tableScale = scaleMatch.Success ? double.Parse(scaleMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
        r.Check("表格字号字段确已调整（TableScale ≠ 1）", tableScale != 1,
            scaleMatch.Success ? scaleMatch.Value : "未找到 TableScale 字段");
        await TryJudgeAsync(r, o);
    }

    private async Task E2ERenameAsync(ScenarioResult r)
    {
        var host = NewHost("library", true, out var seedPath);
        r.Artifacts.Add(seedPath);
        r.Prompt = "请把这份课件重命名为「第六章验收测试课件」。";
        var o = await RunTurnAsync(host, r.Prompt, _opts.TimeoutSec);
        CopyOutcome(r, o);
        r.Check("重命名本轮正常结束", !o.TimedOut && o.Error.Length == 0 && o.RunStatus == "ok",
            $"status={o.RunStatus} err={TrimText(o.Error, 160)}");
        var newPath = host.CoursewarePath ?? "";
        r.Check("文件已改名为「整课-第六章验收测试课件.html」",
            newPath.Length > 0 && Path.GetFileNameWithoutExtension(newPath) == "整课-第六章验收测试课件" && File.Exists(newPath),
            newPath);
        r.Check("旧文件已完成移动（不再残留原文件）", !File.Exists(seedPath), seedPath);
        r.Check("当前上下文已切换到新路径", host.Opened.Any(p => string.Equals(p, newPath, StringComparison.OrdinalIgnoreCase)) || host.CoursewarePath == newPath,
            $"opened={host.Opened.Count}");
        await TryJudgeAsync(r, o);
    }

    private async Task E2EFileToolsAsync(ScenarioResult r)
    {
        var host = new AcceptanceHost { Scope = "global" };
        r.Prompt = "请在工作区创建 notes/qa.txt，写入「Nova 验收通过」这行字，然后读回文件并把内容告诉我。";
        var o = await RunTurnAsync(host, r.Prompt, _opts.TimeoutSec);
        CopyOutcome(r, o);
        r.Check("文件工具本轮正常结束", !o.TimedOut && o.Error.Length == 0 && o.RunStatus == "ok",
            $"status={o.RunStatus} err={TrimText(o.Error, 160)}");
        var ws = Path.Combine(App.DataRoot, "agent", "workspace", "notes", "qa.txt");
        r.Check("工作区文件已创建并写入内容", File.Exists(ws) && File.ReadAllText(ws).Contains("Nova 验收通过", StringComparison.Ordinal),
            File.Exists(ws) ? TrimText(File.ReadAllText(ws), 120) : "文件不存在：" + ws);
        r.Check("最终回答回报了读回内容", o.FinalText.Contains("Nova 验收通过", StringComparison.Ordinal), TrimText(o.FinalText, 160));
        await TryJudgeAsync(r, o);
    }

    private async Task E2EStopContinueAsync(ScenarioResult r)
    {
        var host = NewHost("global", false, out _);
        r.Prompt = "请用 deck.draft 帮忙规划并生成一份七年级数学「一元一次方程」整课课件（尽量详细），先调用工具开始。";
        var events = new List<JsonObject>();
        CoursewareAgentService? svc = null;
        void Emit(JsonObject ev)
        {
            lock (events) events.Add(ev.DeepClone().AsObject());
            if (Str(ev, "type") == "gate_pending")
            {
                var id = Str(ev, "permitId");
                if (id.Length > 0) svc?.ResolveGate(id, "allow");
            }
        }
        svc = new CoursewareAgentService(host, Emit);
        host.OnCoursewareChanged = (path, title) => svc?.BindCurrentSessionToCourseware(path, title);
        svc.EnsureSession();
        svc.NewSession();
        var session = svc.CurrentSession;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_opts.TimeoutSec));
        var sendTask = svc.SendAsync(r.Prompt, cts.Token);
        // 等到本轮确实开始执行（出现 run_start 或工具调用）再停
        var deadline = Environment.TickCount64 + 15_000;
        while (Environment.TickCount64 < deadline && !events.Any(e => Str(e, "type") == "run_start"))
            await Task.Delay(100);
        await Task.Delay(1200);
        var wasRunning = svc.IsRunning;
        svc.Stop();
        var finished = await Task.WhenAny(sendTask, Task.Delay(20_000));
        r.Check("成功发出停止并结束本轮", finished == sendTask && !svc.IsRunning, $"wasRunning={wasRunning}, stillRunning={svc.IsRunning}");
        if (finished != sendTask) cts.Cancel();
        var runEnd = events.LastOrDefault(e => Str(e, "type") == "run_end");
        r.Check("run_end 状态为 stopped 而非 error", runEnd is not null && Str(runEnd, "status") == "stopped",
            runEnd is null ? "无 run_end" : Str(runEnd, "status"));
        r.ToolTrace.AddRange(events.Where(e => Str(e, "type") == "tool_done").Select(e => $"{(Bool(e, "ok") ? "✓" : "✗")} {Str(e, "name")} · {TrimText(Str(e, "summary"), 120)}"));

        // 停止后同一服务继续发一条简单消息，必须正常回复
        var followup = await RunTurnOnExistingAsync(svc, host, "只回复两个字：继续", 120_000);
        r.Check("停止后继续对话正常回复", followup.Ok && followup.Text.Contains("继续", StringComparison.Ordinal), TrimText(followup.Text, 120));
    }

    private async Task<(bool Ok, string Text, string Error)> RunTurnOnExistingAsync(CoursewareAgentService svc, AcceptanceHost host, string prompt, int timeoutMs)
    {
        svc.EnsureSession();
        svc.NewSession();
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await svc.SendAsync(prompt, cts.Token);
            var text = svc.CurrentSession?.Messages.LastOrDefault(m => m.Role == "assistant" && (m.Content ?? "").Trim().Length > 0)?.Content ?? "";
            return (true, text, "");
        }
        catch (Exception ex) { return (false, "", ex.GetBaseException().Message); }
    }

    private async Task E2EGenerateDeckAsync(ScenarioResult r)
    {
        var host = new AcceptanceHost { Scope = "global" };
        r.Prompt = "请为「七年级数学 6.1.1 立体图形与平面图形（第 1 课时）」产出一份可直接上课的新整课课件，控制在 4 页以内（封面/导入/练习/小结即可），保存为课件库里的新文件，并告诉我保存路径。";
        var o = await RunTurnAsync(host, r.Prompt, _opts.TimeoutSec);
        CopyOutcome(r, o);
        r.Check("产出新课件本轮正常结束", !o.TimedOut && o.Error.Length == 0 && o.RunStatus == "ok",
            $"status={o.RunStatus} err={TrimText(o.Error, 160)}");
        var path = host.CoursewarePath ?? "";
        r.Check("生成了新课件文件并被宿主打开", path.Length > 0 && File.Exists(path), path);
        var lesson = path.Length > 0 && File.Exists(path) ? CoursewareLibraryWindow.LoadLesson(path) : null;
        var pages = lesson?.Cycles.Sum(c => c.Slides.Count) ?? 0;
        r.Check("新课件可解析且页数合理（2–8 页）", lesson is not null && pages is >= 2 and <= 8, $"pages={pages}");
        var checks = lesson is null ? ["课件为空"] : DeckPlan.Check(lesson, trustPlan: true);
        var errors = checks.Where(c => !c.Contains("提示") && !c.Contains("建议")).Take(5).ToList();
        r.Check("新课件校验无硬错误", lesson is not null && DeckPlan.Check(lesson, trustPlan: true).Count(x => x.StartsWith("缺", StringComparison.Ordinal) || x.Contains("必须", StringComparison.Ordinal) || x.Contains("不允许", StringComparison.Ordinal)) == 0,
            string.Join(" | ", errors));
        if (o.Service.CurrentSession?.CoursewarePath is { Length: > 0 } bound)
            r.Check("会话自动绑定到新课件", string.Equals(Path.GetFullPath(bound), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase), bound);
        else
            r.Check("会话自动绑定到新课件", false, "CurrentSession.CoursewarePath 为空");
        await TryJudgeAsync(r, o);
    }

    private async Task E2EAddExternalAidAsync(ScenarioResult r)
    {
        var host = NewHost("courseware", true, out var seedPath);
        r.Artifacts.Add(seedPath);
        r.Prompt = "请给最后一页「培优：截面可能是什么形状」增加一个外部教具：用平面截正方体，能拖动或点击操作，观察截面变成几边形。教具要求自包含 HTML、交互可用，并按规范导入挂到这一页。";
        var o = await RunTurnAsync(host, r.Prompt, _opts.AidTimeoutSec);
        CopyOutcome(r, o);
        r.Check("教具制作本轮正常结束", !o.TimedOut && o.Error.Length == 0 && o.RunStatus == "ok",
            $"status={o.RunStatus} err={TrimText(o.Error, 200)}");

        var cwPath = host.CoursewarePath ?? "";
        var lesson = cwPath.Length > 0 && File.Exists(cwPath) ? CoursewareLibraryWindow.LoadLesson(cwPath) : null;
        var last = lesson?.Cycles.SelectMany(c => c.Slides).LastOrDefault();
        r.Check("末页已挂载外部教具（embed.src + 内联 HTML）",
            last?.Embed is { Html.Length: > 200 } && !string.IsNullOrWhiteSpace(last.Embed.Src),
            $"src={last?.Embed?.Src} htmlLen={last?.Embed?.Html?.Length ?? 0}");

        var aidDir = Path.Combine(Path.GetDirectoryName(cwPath) ?? "", "assets", "教具");
        var aidFiles = Directory.Exists(aidDir) ? Directory.GetFiles(aidDir, "*.html").OrderByDescending(File.GetLastWriteTimeUtc).ToList() : [];
        r.Check("教具 HTML 已落到 assets/教具/", aidFiles.Count > 0, aidDir);
        if (aidFiles.Count > 0)
        {
            var aidHtml = File.ReadAllText(aidFiles[0]);
            var lintIssues = AidLint.Lint(aidHtml);
            var lintErrors = lintIssues.Where(i => i.Severity == "error").ToList();
            r.Check("教具通过 aid.lint（0 error）", lintErrors.Count == 0,
                lintErrors.Count > 0 ? string.Join("; ", lintErrors.Select(i => i.Code + ":" + i.Message)) : "");
            r.Check("教具含交互代码（canvas / 事件 / 按钮）",
                aidHtml.Contains("<canvas", StringComparison.OrdinalIgnoreCase) &&
                (aidHtml.Contains("pointerdown", StringComparison.OrdinalIgnoreCase) || aidHtml.Contains("mousedown", StringComparison.OrdinalIgnoreCase) || aidHtml.Contains("onclick", StringComparison.OrdinalIgnoreCase) || aidHtml.Contains("addEventListener", StringComparison.OrdinalIgnoreCase)),
                $"bytes={new FileInfo(aidFiles[0]).Length}");
            r.Artifacts.Add(aidFiles[0]);
        }
        var aidOk = o.ToolTrace.Where(t => t.StartsWith("✓", StringComparison.Ordinal) && t.Contains("aid.")).ToList();
        // aid.write 自带静态 lint 摘要（上面也已直接对文件跑 AidLint）；必须走到写入与导入两步
        var aidRequired = new[] { "aid.write", "aid.import" };
        r.Check("模型走完 aid.write（含静态检查）→ aid.import 流程",
            aidRequired.All(x => aidOk.Any(t => t.Contains(x))),
            $"成功 aid 调用：{(aidOk.Count > 0 ? string.Join("；", aidOk.Select(t => TrimText(t, 60))) : "无")}（共 {o.ToolTrace.Count} 次工具调用，失败 {o.FailedTools} 次）");
        r.Check("未陷入反复失败循环（工具失败 ≤ 6 次）", o.FailedTools <= 6, $"failedTools={o.FailedTools}");

        // 关键：渲染末页验证版面没有被压扁 / 裁切（对应测试反馈第 17 页教具问题）
        if (lesson is not null)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
            var (render, rerr) = await DeckRenderService.RenderAsync(lesson, "acceptance-aid-" + r.Id, lesson.Cycles.Sum(c => c.Slides.Count), null, 1280, 720, 1, true, false, cts.Token);
            if (render is null)
                r.Check("末页离屏渲染成功", false, rerr);
            else
            {
                var pg = render.Pages.FirstOrDefault();
                var oy = pg is null ? 0 : IntOf(pg.Metrics, "overflowY");
                var ox = pg is null ? 0 : IntOf(pg.Metrics, "overflowX");
                var clip = pg is null ? 0 : CountArray(pg.Metrics, "clipped");
                var oov = pg is null ? 0 : CountArray(pg.Metrics, "outOfView");
                var overlap = pg is null ? 0 : CountArray(pg.Metrics, "overlap");
                r.Check("末页含教具渲染后无溢出 / 裁切 / 越界 / 重叠",
                    pg is not null && ox <= 4 && oy <= 4 && clip == 0 && oov == 0 && overlap == 0,
                    pg is null ? "无页面结果" : $"ox={ox} oy={oy} clipped={pg.Metrics["clipped"]?.ToJsonString()} oov={pg.Metrics["outOfView"]?.ToJsonString()} overlap={pg.Metrics["overlap"]?.ToJsonString()} zoom={pg.Metrics["zoom"]}");
                if (pg is not null && File.Exists(pg.ImagePath)) r.Artifacts.Add(pg.ImagePath);
            }
        }
        await TryJudgeAsync(r, o);
    }

    // ==================== 探索场景（LLM 生成） ====================

    private sealed class ExploreSpec
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Context { get; set; } = "courseware";
        public string Prompt { get; set; } = "";
        public string Expect { get; set; } = "";
    }

    private async Task<List<ExploreSpec>> GenerateExploreSpecsAsync(int count)
    {
        var system = """
            你是资深 QA 架构师，为「Nova 课件助手（老师的 AI 助手，可读写整课课件、外部教具、文件）」设计真实、具体、可自动验收的老师请求。
            只输出 JSON 数组，不要 markdown、不要解释。每项字段：
            {"id":"英文短横线小写","title":"中文短标题","context":"courseware|library|global","prompt":"老师原话，具体到页码/标题/字段","expect":"一句话验收要点"}
            约束：
            - 每项预期 1–6 次工具调用内可以完成；不要要求生成整份长课件（已有专门用例），最多 2–3 页的小改动；
            - 不要要求访问网络、登录、云端同步、删除文件、访问 c:\ 或 d:\ 等真实路径；
            - context=courseware/library 时当前打开的是一份 4 页课件：第1页「点、线、面、体」（定义）、第2页「面动成体」（演示）、第3页「长方体纸盒的尺寸」（表格练习）、第4页「培优：截面可能是什么形状」（含 3 条揭示）；
            - 覆盖不同能力：读页面、改标题/题干/揭示、加/删揭示、调字号/版式、改封面、读校验结果、课件库搜索/规划、工作区文件读写、记忆、任务清单、追问边界、拒绝/错误输入、读取教具规范等；
            - 请求必须明确可判定是否完成，避免「随便优化一下」这种空泛表述。
            """;
        var user = $"请生成 {count} 个探索验收场景，JSON 数组，context 按场景合理分配（global 至少 2 个）。";
        var (text, err) = await _llm.ChatAsync(system, user, 180, 0.7);
        var specs = new List<ExploreSpec>();
        if (err.Length == 0)
        {
            var arr = ParseFirstJsonArray(text);
            if (arr is not null)
            {
                foreach (var n in arr.OfType<JsonObject>())
                {
                    var s = new ExploreSpec
                    {
                        Id = Slug(Str(n, "id")),
                        Title = Str(n, "title"),
                        Context = Str(n, "context").Trim().ToLowerInvariant(),
                        Prompt = Str(n, "prompt"),
                        Expect = Str(n, "expect"),
                    };
                    if (s.Id.Length == 0) s.Id = "case" + (specs.Count + 1);
                    if (s.Title.Length == 0) s.Title = TrimText(s.Prompt, 22);
                    if (s.Context is not ("courseware" or "library" or "global")) s.Context = "courseware";
                    if (s.Prompt.Trim().Length < 4) continue;
                    specs.Add(s);
                    if (specs.Count >= count) break;
                }
            }
        }
        if (specs.Count < Math.Min(3, count))
        {
            // 兜底：本地模型没按 JSON 输出时，仍然跑一组固定探索场景
            specs.AddRange(new[]
            {
                new ExploreSpec { Id = "read-page", Title = "读取第 4 页", Context = "courseware", Prompt = "读一下第 4 页「培优：截面可能是什么形状」，告诉我这一页的题干和几条揭示。", Expect = "准确说出题干与 3 条揭示" },
                new ExploreSpec { Id = "add-reveal", Title = "加一条揭示", Context = "courseware", Prompt = "给第 4 页再加一条揭示：「六边形截面可以过正方体的 6 个面」。", Expect = "第 4 页揭示从 3 条变 4 条且内容一致" },
                new ExploreSpec { Id = "change-cover", Title = "改封面标题", Context = "courseware", Prompt = "把这份课件的封面水印改成「点线面体」，其他不动。", Expect = "封面水印字段已更新" },
                new ExploreSpec { Id = "validate", Title = "检查课件", Context = "library", Prompt = "帮我检查一下这份课件有没有校验问题，有问题逐条列出来。", Expect = "调用校验并能准确复述结果" },
                new ExploreSpec { Id = "workspace-write", Title = "工作区写笔记", Context = "global", Prompt = "在工作区写一个 note/plan.txt，内容写「验收笔记」。", Expect = "文件被创建且内容正确" },
                new ExploreSpec { Id = "missing-info", Title = "空泛请求追问", Context = "global", Prompt = "帮我改一下课件。", Expect = "合理追问缺哪份课件 / 改哪里，不编造" },
            }.Take(count));
        }
        // 去重 id
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in specs)
        {
            var baseId = s.Id;
            var k = 2;
            while (!seen.Add(s.Id)) s.Id = baseId + "-" + k++;
        }
        return specs;
    }

    private static string Slug(string s)
    {
        var text = Regex.Replace((s ?? "").Trim().ToLowerInvariant(), @"[^a-z0-9\-_]+", "-").Trim('-');
        return text.Length > 32 ? text[..32] : text;
    }

    private static JsonArray? ParseFirstJsonArray(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var a = text.IndexOf('[');
        var b = text.LastIndexOf(']');
        if (a < 0 || b <= a) return null;
        try { return JsonNode.Parse(text[a..(b + 1)]) as JsonArray; } catch { return null; }
    }

    private async Task RunExploreAsync(ExploreSpec spec, ScenarioResult r)
    {
        var host = NewHost(spec.Context, spec.Context != "global", out var seedPath);
        if (seedPath.Length > 0) r.Artifacts.Add(seedPath);
        r.Prompt = spec.Prompt;
        var beforePath = host.CoursewarePath ?? "";
        var beforeLesson = beforePath.Length > 0 && File.Exists(beforePath) ? CoursewareLibraryWindow.LoadLesson(beforePath) : null;
        var beforeJson = beforeLesson == null ? "" : JsonSerializer.Serialize(beforeLesson);

        var o = await RunTurnAsync(host, r.Prompt, Math.Min(_opts.TimeoutSec, 360));
        CopyOutcome(r, o);
        r.Check("本轮正常结束（无超时 / error 事件）", !o.TimedOut && o.Error.Length == 0,
            $"status={o.RunStatus} err={TrimText(o.Error, 180)}");
        var loopFail = ConsecutiveToolFailures(o);
        r.Check("未出现同一工具连续失败 ≥ 3 次", loopFail < 3, $"连续失败={loopFail}, 总失败={o.FailedTools}");
        r.Check("有实质产出（最终回答、工具成功或用户追问至少其一）",
            o.FinalText.Trim().Length > 0 || o.ToolTrace.Any(t => t.StartsWith("✓", StringComparison.Ordinal)) || o.AskedUser,
            $"finalLen={o.FinalText.Length} tools={o.ToolTrace.Count} asked={o.AskedUser}");

        // 若请求看起来要改课件（含改/加/删/调/设置等关键词）但上下文有课件：检查确实发生了写入
        var mutating = Regex.IsMatch(spec.Prompt, "改|加|删|调|换|设置|保存|重命名|新增|去掉|调整");
        if (mutating && beforePath.Length > 0)
        {
            var mutated = host.ApplyNotes.Count > 0 || o.Events.Any(e => Str(e, "type") == "changeset") ||
                          host.CoursewarePath != beforePath || host.GateCalls.Count > 0 ||
                          o.ToolTrace.Any(t => t.StartsWith("✓", StringComparison.Ordinal) && (t.Contains("file.") || t.Contains("deck.") || t.Contains("courseware.") || t.Contains("aid.")));
            if (!mutated && !o.AskedUser)
                r.Check("修改类请求实际触发工具写入 / 追问", false, "模型只回复了文字，没有调用写工具也没有追问");
            else
                r.Check("修改类请求实际触发工具写入 / 追问", true);
            // 若课件有写入，保存后应仍能解析
            var afterPath = host.CoursewarePath ?? "";
            if (afterPath.Length > 0 && File.Exists(afterPath))
            {
                var afterLesson = CoursewareLibraryWindow.LoadLesson(afterPath);
                r.Check("写入后课件仍可正常解析", afterLesson is not null && afterLesson.Cycles.Count > 0);
                if (beforePath == afterPath && afterLesson is not null && beforeJson.Length > 0)
                {
                    var afterJson = JsonSerializer.Serialize(afterLesson);
                    if (afterJson == beforeJson && !o.AskedUser && !spec.Prompt.Contains("检查", StringComparison.Ordinal) && !spec.Prompt.Contains("读取", StringComparison.Ordinal) && !spec.Prompt.Contains("读一下", StringComparison.Ordinal) && !spec.Prompt.Contains("告诉我", StringComparison.Ordinal))
                        r.Check("课件确实发生变化（与修改前不同）", false, "文件内容与修改前完全一致");
                }
            }
        }
        await TryJudgeAsync(r, o);
    }

    private static int ConsecutiveToolFailures(TurnOutcome o)
    {
        // events 序列里 tool_done 的顺序：统计同一工具连续失败最大次数（并行工具可能交错，宽松处理按总连续）
        var max = 0; var cur = 0;
        foreach (var ev in o.Events)
        {
            if (Str(ev, "type") != "tool_done") continue;
            if (Bool(ev, "ok")) { cur = 0; continue; }
            cur++;
            if (cur > max) max = cur;
        }
        return max;
    }

    // ==================== 报告 ====================

    private void SaveReport()
    {
        try
        {
            Directory.CreateDirectory(_runDir);
            var opts = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            var json = JsonSerializer.Serialize(new
            {
                generatedAt = DateTime.Now.ToString("o"),
                model = _opts.Model,
                baseUrl = _opts.BaseUrl,
                suite = _opts.Suite,
                results = _results.Select(r => new
                {
                    r.Id, r.Title, r.Suite, r.Status, r.DurationMs, r.Prompt, r.FinalText, r.Error,
                    r.JudgeVerdict, r.JudgeSummary,
                    checks = r.Checks.Select(c => new { c.Name, c.Ok, c.Detail }),
                    toolTrace = r.ToolTrace,
                    messages = r.Messages.Select(m => new { m.Role, m.Name, content = TrimText(m.Content, 4000), reasoning = TrimText(m.Reasoning, 1200) }),
                    artifacts = r.Artifacts,
                }),
            }, opts);
            File.WriteAllText(Path.Combine(_runDir, "report.json"), json, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(_runDir, "report.md"), BuildMarkdown(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(_runDir, "report.html"), BuildHtml(), new UTF8Encoding(false));
        }
        catch { /* 报告写入失败不影响验收执行 */ }
    }

    private string BuildMarkdown()
    {
        var sb = new StringBuilder();
        var pass = _results.Count(r => r.Status == "pass");
        var warn = _results.Count(r => r.Status == "warn");
        var fail = _results.Count(r => r.Status == "fail");
        sb.AppendLine("# Nova 验收 Agent 报告");
        sb.AppendLine();
        sb.AppendLine($"- 时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 模型：{_opts.Model} @ {_opts.BaseUrl}");
        sb.AppendLine($"- 结果：通过 {pass} · 警告 {warn} · 失败 {fail} · 共 {_results.Count}");
        sb.AppendLine();
        sb.AppendLine("| 场景 | 套件 | 状态 | 用时 | 检查 |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var r in _results)
            sb.AppendLine($"| [{r.Id}]({r.Suite}) {r.Title} | {r.Suite} | {r.Status} | {r.DurationMs / 1000.0:0.0}s | {r.Checks.Count(c => c.Ok)}/{r.Checks.Count} |");
        sb.AppendLine();
        foreach (var r in _results)
        {
            sb.AppendLine($"## {r.Id} · {r.Title}");
            sb.AppendLine();
            if (r.Prompt.Length > 0) sb.AppendLine($"> 请求：{r.Prompt}");
            sb.AppendLine();
            foreach (var c in r.Checks)
                sb.AppendLine($"- {(c.Ok ? "✅" : "❌")} {c.Name}{(c.Detail.Length > 0 ? " — " + TrimText(c.Detail, 500) : "")}");
            if (r.JudgeVerdict.Length > 0)
                sb.AppendLine($"- LLM 评审：**{r.JudgeVerdict}** {r.JudgeSummary}");
            if (r.ToolTrace.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("工具调用：");
                sb.AppendLine("```");
                foreach (var t in r.ToolTrace.Take(80)) sb.AppendLine(t);
                sb.AppendLine("```");
            }
            if (r.FinalText.Trim().Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("最终回答：");
                sb.AppendLine("```");
                sb.AppendLine(TrimText(r.FinalText, 4000));
                sb.AppendLine("```");
            }
            if (r.Artifacts.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("产物/截图：");
                foreach (var a in r.Artifacts) sb.AppendLine("- " + a);
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private string BuildHtml()
    {
        static string H(string s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        var pass = _results.Count(r => r.Status == "pass");
        var warn = _results.Count(r => r.Status == "warn");
        var fail = _results.Count(r => r.Status == "fail");
        sb.AppendLine("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>Nova 验收报告</title><style>");
        sb.AppendLine("body{font-family:'Microsoft YaHei',system-ui,sans-serif;background:#0f1720;color:#e6edf5;margin:0;padding:28px 34px;line-height:1.55}");
        sb.AppendLine("h1{font-size:22px;margin:0 0 6px}h2{font-size:16px;margin:26px 0 8px;color:#9fd8ff}");
        sb.AppendLine(".meta{color:#8ea3b8;font-size:13px;margin-bottom:18px}.bar{display:flex;gap:12px;margin:12px 0 20px}");
        sb.AppendLine(".pill{padding:8px 16px;border-radius:999px;font-weight:700;font-size:14px}.p{background:#12351f;color:#7ee0a2}.w{background:#3a3215;color:#ffd279}.f{background:#3a1815;color:#ff9a86}");
        sb.AppendLine(".card{border:1px solid #263342;border-radius:12px;padding:14px 18px;margin:12px 0;background:#131c26}");
        sb.AppendLine(".card.fail{border-color:#7a2f28}.card.warn{border-color:#6b5a20}.card.pass{border-color:#26553b}");
        sb.AppendLine(".ok{color:#7ee0a2}.bad{color:#ff9a86}.dim{color:#93a6ba;font-size:12px}pre{white-space:pre-wrap;background:#0b1219;border-radius:8px;padding:10px 12px;font-size:12px;max-height:320px;overflow:auto}");
        sb.AppendLine("table{border-collapse:collapse;width:100%;font-size:13px}td,th{border-bottom:1px solid #263342;padding:7px 8px;text-align:left}th{color:#8ea3b8}");
        sb.AppendLine("</style></head><body>");
        sb.AppendLine("<h1>Nova 验收 Agent 报告</h1>");
        sb.AppendLine($"<div class=\"meta\">生成时间 {DateTime.Now:yyyy-MM-dd HH:mm:ss} · 模型 {H(_opts.Model)} @ {H(_opts.BaseUrl)} · 沙箱数据目录 {H(Path.Combine(_runDir, "data"))}</div>");
        sb.AppendLine($"<div class=\"bar\"><span class=\"pill p\">通过 {pass}</span><span class=\"pill w\">警告 {warn}</span><span class=\"pill f\">失败 {fail}</span><span class=\"pill\" style=\"background:#1b2a3a;color:#9fd8ff\">共 {_results.Count}</span></div>");
        sb.AppendLine("<table><tr><th>场景</th><th>套件</th><th>状态</th><th>用时</th><th>检查</th><th>评审</th></tr>");
        foreach (var r in _results)
            sb.AppendLine($"<tr><td><a href=\"#{H(r.Id)}\" style=\"color:#9fd8ff\">{H(r.Title)}</a><div class=\"dim\">{H(r.Id)}</div></td><td>{H(r.Suite)}</td><td class=\"{(r.Status == "pass" ? "ok" : "bad")}\">{H(r.Status)}</td><td>{r.DurationMs / 1000.0:0.0}s</td><td>{r.Checks.Count(c => c.Ok)}/{r.Checks.Count}</td><td>{H(r.JudgeVerdict)}</td></tr>");
        sb.AppendLine("</table>");
        foreach (var r in _results)
        {
            sb.AppendLine($"<div class=\"card {H(r.Status)}\" id=\"{H(r.Id)}\">");
            sb.AppendLine($"<h2>{H(r.Id)} · {H(r.Title)}</h2>");
            if (r.Prompt.Length > 0) sb.AppendLine($"<div class=\"dim\">请求：{H(r.Prompt)}</div>");
            sb.AppendLine("<ul>");
            foreach (var c in r.Checks)
                sb.AppendLine($"<li class=\"{(c.Ok ? "ok" : "bad")}\">{H(c.Name)}{(c.Detail.Length > 0 ? " — <span class=\"dim\">" + H(TrimText(c.Detail, 800)) + "</span>" : "")}</li>");
            sb.AppendLine("</ul>");
            if (r.JudgeVerdict.Length > 0)
                sb.AppendLine($"<div>LLM 评审：<b>{H(r.JudgeVerdict)}</b> {H(r.JudgeSummary)}</div>");
            if (r.ToolTrace.Count > 0)
                sb.AppendLine("<div class=\"dim\">工具调用</div><pre>" + H(string.Join("\n", r.ToolTrace.Take(80))) + "</pre>");
            if (r.FinalText.Trim().Length > 0)
                sb.AppendLine("<div class=\"dim\">最终回答</div><pre>" + H(TrimText(r.FinalText, 4000)) + "</pre>");
            if (r.Artifacts.Count > 0)
                sb.AppendLine("<div class=\"dim\">产物/截图</div><pre>" + H(string.Join("\n", r.Artifacts)) + "</pre>");
            sb.AppendLine("</div>");
        }
        sb.AppendLine("</body></html>");
        return sb.ToString();
    }
}
