using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using Nova.Browser;

namespace Nova.Acceptance;

internal sealed class AcceptanceOptions
{
    public string Suite { get; set; } = "all";       // all | core | e2e | explore | quick
    public int Explore { get; set; } = 6;
    public int TimeoutSec { get; set; } = 420;
    public int AidTimeoutSec { get; set; } = 720;
    public string BaseUrl { get; set; } = "http://localhost:8000/v1";
    public string Model { get; set; } = "qwen4-35b-a3b";
    public string Only { get; set; } = "";
    public string OutDir { get; set; } = "";
    public bool NoJudge { get; set; }
    public bool SkipRegression { get; set; }
    public bool Verbose { get; set; }
    public bool ShowHelp { get; set; }

    public static AcceptanceOptions Parse(string[] args)
    {
        var o = new AcceptanceOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var a = (args[i] ?? "").Trim();
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (a.ToLowerInvariant())
            {
                case "-h" or "--help" or "/?": o.ShowHelp = true; break;
                case "--suite": o.Suite = Next().Trim().ToLowerInvariant(); break;
                case "--explore":
                    if (int.TryParse(Next(), out var n)) o.Explore = Math.Clamp(n, 0, 30);
                    break;
                case "--timeout":
                    if (int.TryParse(Next(), out var t)) o.TimeoutSec = Math.Clamp(t, 30, 3600);
                    break;
                case "--aid-timeout":
                    if (int.TryParse(Next(), out var at)) o.AidTimeoutSec = Math.Clamp(at, 60, 3600);
                    break;
                case "--base-url": o.BaseUrl = Next().Trim(); break;
                case "--model": o.Model = Next().Trim(); break;
                case "--only": o.Only = Next().Trim(); break;
                case "--out": o.OutDir = Next().Trim(); break;
                case "--no-judge": o.NoJudge = true; break;
                case "--no-regression": o.SkipRegression = true; break;
                case "--verbose": o.Verbose = true; break;
            }
        }
        return o;
    }
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var opts = AcceptanceOptions.Parse(args);
        if (opts.ShowHelp) { PrintHelp(); return 0; }

        var repoRoot = FindRepoRoot();
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var outRoot = opts.OutDir.Length > 0 ? Path.GetFullPath(opts.OutDir) : Path.Combine(repoRoot, ".acceptance", "runs");
        var runDir = Path.Combine(outRoot, "run-" + stamp);
        var dataDir = Path.Combine(runDir, "data");
        Directory.CreateDirectory(dataDir);
        // 所有 Nova 静态路径（App.DataRoot / AppSettings / 会话 / 看板 / 渲染缓存）都在沙箱里，不碰老师真实数据
        Environment.SetEnvironmentVariable("NOVA_DATA_DIR", dataDir);
        Environment.SetEnvironmentVariable("NOVA_ALLOW_MULTI", "1");

        WriteSandboxSettings(dataDir, opts);
        AppSettings.Load();

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var exit = 0;
        app.Startup += async (_, _) =>
        {
            try
            {
                var runner = new AcceptanceRunner(opts, runDir, repoRoot);
                exit = await runner.RunAsync();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[acceptance] 运行异常：" + ex);
                exit = 2;
            }
            finally
            {
                app.Shutdown();
            }
        };
        app.Run();
        return exit;
    }

    private static void WriteSandboxSettings(string dataDir, AcceptanceOptions opts)
    {
        var dto = new
        {
            LlmBaseUrl = opts.BaseUrl,
            LlmModel = opts.Model,
            LlmEndpoints = Array.Empty<object>(),
            LlmMaxOutputTokens = 0,
            LlmMaxOutputTokensConfigured = false,
            LlmReasoningEffort = "auto",
            LlmProfileCloudEnabled = false,
            LlmTranslateEnabled = false,
            CampusServerBase = "",
        };
        File.WriteAllText(Path.Combine(dataDir, "settings.json"),
            JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    private static string FindRepoRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "src", "Nova.Browser"))) return dir.FullName;
            }
        }
        return Directory.GetCurrentDirectory();
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            Nova 验收 Agent（本地大模型 + 确定性检查）

            用法：dotnet run --project tests\Nova.Acceptance\Nova.Acceptance.csproj -- [选项]

              --suite <all|core|e2e|explore|quick>   运行哪一组（默认 all = core + e2e + explore）
              --explore <N>                         让本地大模型生成多少个探索场景（默认 6，0=关闭）
              --timeout <秒>                        每个 LLM 场景超时（默认 420）
              --aid-timeout <秒>                    外部教具场景超时（默认 720）
              --base-url <url>                      本地大模型地址（默认 http://localhost:8000/v1）
              --model <id>                          模型名（默认 qwen4-35b-a3b）
              --only <id1,id2>                      只跑指定场景 id
              --out <目录>                          报告根目录（默认 <仓库>\.acceptance\runs）
              --no-judge                            不做 LLM 回答质量评审
              --no-regression                       跳过 Nova.DeckRegression 回归套件
              --verbose                             打印事件细节

            说明：自动在沙箱数据目录（NOVA_DATA_DIR）里跑，不改动 d:\nova\data 等老师真实数据；
                  每个场景独立夹具、独立会话；报告输出 report.json / report.md / report.html。
            """);
    }
}
