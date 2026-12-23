using System.Text;
using System.Text.RegularExpressions;

namespace Nova.Browser.Agent.Aid;

/// <summary>静态检查发现的一条问题；Severity = error / warn / info。</summary>
public sealed record AidIssue(string Code, string Message, string Severity);

/// <summary>
/// 外部教具（自包含单文件 HTML）静态检查：外链、联网 API、危险 API、体积、自适应、触屏与主题约定。
/// 确定性检查为主；运行期渲染与 DOM 量测由 AidRenderService 完成。
/// </summary>
public static class AidLint
{
    public const long MaxBytes = 5 * 1024 * 1024;

    public static List<AidIssue> Lint(string html)
    {
        var issues = new List<AidIssue>();
        var src = html ?? "";
        var bytes = Encoding.UTF8.GetByteCount(src);

        if (bytes > MaxBytes)
            issues.Add(new("size", $"教具体积 {bytes / 1024.0 / 1024.0:F1} MB，超过 5 MB 上限", "error"));

        var noComments = Regex.Replace(src, "<!--[\\s\\S]*?-->", " ");
        // 去掉 SVG/XML 命名空间声明，避免把 w3.org 的 schema 地址误判成外链
        var cleaned = Regex.Replace(noComments, @"xmlns(?:\s*:\w+)?\s*=\s*[""']https?://www\.w3\.org/[^""']*[""']", " ");

        // ── 外链 ──
        var extUrls = new List<string>();
        void AddUrl(string raw)
        {
            var hit = (raw ?? "").Trim();
            if (hit.Length == 0) return;
            if (hit.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
            if (hit.StartsWith("#", StringComparison.Ordinal)) return;
            if (Regex.IsMatch(hit, @"^(?:https?:)?//(?:www\.)?w3\.org/", RegexOptions.IgnoreCase)) return;
            if (extUrls.Contains(hit)) return;
            extUrls.Add(hit);
        }
        foreach (Match m in Regex.Matches(cleaned, @"(?:src|href)\s*=\s*[""']((?:https?:)?//[^""']+)[""']", RegexOptions.IgnoreCase))
            AddUrl(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(cleaned, @"url\(\s*[""']?((?:https?:)?//[^)""']+)[""']?\s*\)", RegexOptions.IgnoreCase))
            AddUrl(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(cleaned, @"@import\s+(?:url\()?\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase))
            AddUrl(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(cleaned, @"https?://[A-Za-z0-9._~:/?#\[\]@!$&'()*+,;=%-]+"))
            AddUrl(m.Value.TrimEnd(')', ';', ',', '"', '\''));
        if (extUrls.Count > 0)
            issues.Add(new("external_url",
                "检测到外链（必须断网可用、零外链）：" + string.Join("、", extUrls.Take(4)) + (extUrls.Count > 4 ? " 等" : ""),
                "error"));

        // ── 联网 API / 危险 API ──
        if (Regex.IsMatch(cleaned, @"\bfetch\s*\(|\bXMLHttpRequest\b|\bnew\s+WebSocket\b|\bEventSource\b", RegexOptions.IgnoreCase))
            issues.Add(new("remote_fetch", "检测到 fetch / XMLHttpRequest / WebSocket / EventSource 等联网 API", "error"));
        if (Regex.IsMatch(cleaned, @"\beval\s*\(|\bnew\s+Function\s*\("))
            issues.Add(new("dangerous_api", "检测到 eval( / new Function(", "error"));
        if (Regex.IsMatch(cleaned, @"\bdocument\s*\.\s*write\s*\(", RegexOptions.IgnoreCase))
            issues.Add(new("dangerous_api", "检测到 document.write(", "error"));
        if (Regex.IsMatch(cleaned, @"\b(?:window|self)\s*\.\s*(?:top|parent)\b"))
            issues.Add(new("top_parent_access", "检测到访问 window.top / window.parent（沙盒内禁止越权）", "error"));
        if (Regex.IsMatch(cleaned, @"\blocalStorage\b"))
            issues.Add(new("storage", "使用了 localStorage：嵌入沙盒时可能不可用，建议不要依赖本地存储", "warn"));

        // ── 自适应 / 视图 ──
        if (!Regex.IsMatch(cleaned, @"<meta[^>]+name\s*=\s*[""']viewport[""']", RegexOptions.IgnoreCase))
            issues.Add(new("viewport_missing", "缺少 <meta name=\"viewport\">，容器自适应可能异常", "warn"));
        if (!Regex.IsMatch(cleaned, @"<html\b", RegexOptions.IgnoreCase) || !Regex.IsMatch(cleaned, @"</html\s*>", RegexOptions.IgnoreCase))
            issues.Add(new("html_shell", "缺少完整的 <html>…</html> 骨架", "warn"));
        foreach (Match m in Regex.Matches(cleaned, @"(?:^|[;{""'])\s*(?:min-)?width\s*:\s*(\d{3,})px", RegexOptions.IgnoreCase))
        {
            if (int.TryParse(m.Groups[1].Value, out var w) && w > 900)
            {
                issues.Add(new("fixed_width", $"发现固定像素宽度 {w}px（超过 900px），在小屏 / 右侧窄栏可能越界；建议改用 100% / max-width", "warn"));
                break;
            }
        }

        // ── 交互 / 触屏 ──
        var hasCanvas = Regex.IsMatch(cleaned, @"<canvas\b", RegexOptions.IgnoreCase);
        var hasRange = Regex.IsMatch(cleaned, @"type\s*=\s*[""']range[""']", RegexOptions.IgnoreCase);
        var hasListeners = Regex.IsMatch(cleaned, @"addEventListener\s*\(\s*[""'](?:pointer|mouse|touch)", RegexOptions.IgnoreCase);
        var hasInputs = Regex.IsMatch(cleaned, @"<(?:button|input|select)\b", RegexOptions.IgnoreCase);
        var interactive = hasCanvas || hasRange || hasListeners || hasInputs ||
                          Regex.IsMatch(cleaned, @"\bonclick\s*=|\bonpointerdown\s*=", RegexOptions.IgnoreCase);
        var hasPointer = Regex.IsMatch(cleaned, @"\bonpointer(?:down|move|up)\b|addEventListener\s*\(\s*[""']pointer", RegexOptions.IgnoreCase);
        if (interactive && !hasPointer)
            issues.Add(new("pointer_events", "有交互元素但未使用 Pointer Events（pointerdown/pointermove/pointerup），触屏 / 一体机兼容性差", "warn"));
        if (interactive && !Regex.IsMatch(cleaned, @"touch-action\s*:", RegexOptions.IgnoreCase))
            issues.Add(new("touch_action", "缺少 touch-action:none，触屏拖动可能触发页面滚动", "warn"));

        // ── 命中区（静态启发：按钮类规则里固定 height/min-height < 44）──
        var hitWarned = false;
        foreach (Match rule in Regex.Matches(cleaned, @"([^{}]{1,200})\{([^{}]*)\}"))
        {
            var sel = rule.Groups[1].Value;
            if (!Regex.IsMatch(sel, @"button|\.btn|chip|tab|card|item", RegexOptions.IgnoreCase)) continue;
            var body = rule.Groups[2].Value;
            foreach (Match hm in Regex.Matches(body, @"(?:^|[;\s])(?:min-)?height\s*:\s*(\d+(?:\.\d+)?)px", RegexOptions.IgnoreCase))
            {
                if (double.TryParse(hm.Groups[1].Value, out var h) && h > 0 && h < 44)
                {
                    issues.Add(new("small_hit_target", $"可点控件高度 {h}px（< 44px），触屏不好点", "warn"));
                    hitWarned = true;
                    break;
                }
            }
            if (hitWarned) break;
        }

        // ── hover / 重置 / 主题 / 全屏 / 字号 ──
        if (Regex.IsMatch(cleaned, @":hover\b"))
            issues.Add(new("hover_dependency", "样式里用了 :hover：触屏没有悬浮态，请确认关键操作 / 提示不依赖 hover", "warn"));
        if (!Regex.IsMatch(cleaned, @"重置|重来|重新开始|清空|\breset\b|\brestart\b", RegexOptions.IgnoreCase))
            issues.Add(new("no_reset", "未发现重置按钮或重置函数（需要提供「重置 / 重来」）", "warn"));
        if (!Regex.IsMatch(cleaned, @"data-theme|nova-theme|prefers-color-scheme", RegexOptions.IgnoreCase))
            issues.Add(new("no_theme", "未检测到主题适配（data-theme / nova-theme / prefers-color-scheme）", "warn"));
        var mentionsPrefers = Regex.IsMatch(cleaned, @"prefers-color-scheme", RegexOptions.IgnoreCase);
        var hasThemeHook = Regex.IsMatch(cleaned, @"\[[^\]]*data-(?:nova-)?theme", RegexOptions.IgnoreCase) ||
                           Regex.IsMatch(cleaned, @"[""']nova-theme[""']", RegexOptions.IgnoreCase);
        if (mentionsPrefers && !hasThemeHook)
            issues.Add(new("theme_contract",
                "暗色主题只写了 prefers-color-scheme：Nova 的主题由 data-theme / nova-theme 事件控制（首帧会设置 html[data-theme=\"dark\"]），请用 [data-theme=\"dark\"] 覆盖 CSS 变量并监听 nova-theme 事件",
                "warn"));
        if (!Regex.IsMatch(cleaned, @"\brequestFullscreen\b|\bwebkitRequestFullscreen\b|\bfullscreenElement\b", RegexOptions.IgnoreCase))
            issues.Add(new("no_fullscreen",
                "未发现全屏按钮 / Fullscreen API（requestFullscreen）：教室大屏投影时建议在右下角提供全屏按钮（按钮 ≥44px）",
                "warn"));
        double? smallestFont = null;
        foreach (Match fm in Regex.Matches(cleaned, @"font-size\s*:\s*(\d+(?:\.\d+)?)px", RegexOptions.IgnoreCase))
        {
            if (double.TryParse(fm.Groups[1].Value, out var px) && px >= 6 && px < 18 &&
                (smallestFont is null || px < smallestFont))
                smallestFont = px;
        }
        if (smallestFont is not null)
            issues.Add(new("small_font",
                $"发现 {smallestFont:0.#}px 的小字号：投影 / 后排看不清，关键文字建议 ≥24–28px（最小不低于 18px）",
                "warn"));

        return issues;
    }
}
