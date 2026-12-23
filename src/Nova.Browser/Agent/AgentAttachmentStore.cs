using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nova.Browser.Agent;

/// <summary>
/// 对话附件落盘：原图 + 缩略图存 DataRoot/agent/attachments/&lt;sessionId&gt;/，
/// 会话 JSON 只存相对路径与元数据（不把 base64 塞进消息正文，避免会话文件膨胀）。
/// </summary>
public static class AgentAttachmentStore
{
    public const int MaxBytes = 8 * 1024 * 1024;
    public const int MaxPerMessage = 4;
    public const int ThumbMaxSide = 360;

    public static string Root => Path.Combine(App.DataRoot, "agent", "attachments");

    /// <summary>存储相对路径 → 绝对路径；越出附件根目录一律拒绝。</summary>
    public static string FullPath(string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel)) return "";
        try
        {
            var root = Path.GetFullPath(Root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(App.DataRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : "";
        }
        catch { return ""; }
    }

    /// <summary>解析 data:image/...;base64 数据并落盘，返回附件元数据。</summary>
    public static AgentAttachment? SaveDataUrl(string sessionId, string dataUrl, string name, out string error)
    {
        error = "";
        var sid = SafeSegment(sessionId);
        if (sid.Length == 0) { error = "没有会话，无法保存图片"; return null; }
        if (string.IsNullOrWhiteSpace(dataUrl)) { error = "图片内容为空"; return null; }
        var comma = dataUrl.IndexOf(',');
        var head = comma > 0 ? dataUrl[..comma] : "";
        if (!head.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ||
            !head.Contains(";base64", StringComparison.OrdinalIgnoreCase))
        {
            error = "只支持图片（PNG / JPG / GIF / BMP）";
            return null;
        }
        var mime = head[5..];
        var semi = mime.IndexOf(';');
        if (semi >= 0) mime = mime[..semi];
        mime = mime.Trim().ToLowerInvariant();
        var ext = mime switch
        {
            "image/png" => "png",
            "image/jpeg" or "image/jpg" => "jpg",
            "image/gif" => "gif",
            "image/bmp" => "bmp",
            _ => "",
        };
        if (ext.Length == 0) { error = "不支持的图片格式：" + mime; return null; }
        byte[] bytes;
        try { bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]); }
        catch { error = "图片数据解码失败"; return null; }
        if (bytes.Length == 0) { error = "图片内容为空"; return null; }
        if (bytes.Length > MaxBytes)
        {
            error = $"图片过大（{bytes.Length / 1024 / 1024}MB），单张最多 {MaxBytes / 1024 / 1024}MB";
            return null;
        }
        return SaveBytes(sid, bytes, mime, ext, name, out error);
    }

    /// <summary>原始字节落盘（原图 + 缩略图），返回附件元数据。</summary>
    public static AgentAttachment? SaveBytes(string sessionId, byte[] bytes, string mime, string ext, string name, out string error)
    {
        error = "";
        var sid = SafeSegment(sessionId);
        if (sid.Length == 0) { error = "没有会话，无法保存图片"; return null; }
        var id = "a_" + Guid.NewGuid().ToString("N")[..12];
        var relDir = "agent/attachments/" + sid;
        var dir = Path.Combine(Root, sid);
        var originalRel = relDir + "/" + id + "." + ext;
        var thumbRel = relDir + "/" + id + "_thumb.png";
        var originalPath = Path.Combine(dir, id + "." + ext);
        var thumbPath = Path.Combine(dir, id + "_thumb.png");
        int w = 0, h = 0;
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(originalPath, bytes);
            var frame = BitmapFrame.Create(new MemoryStream(bytes), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            w = frame.PixelWidth;
            h = frame.PixelHeight;
            SaveThumbnail(frame, thumbPath);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(originalPath)) File.Delete(originalPath); } catch { /* 清理失败忽略 */ }
            try { if (File.Exists(thumbPath)) File.Delete(thumbPath); } catch { /* 清理失败忽略 */ }
            error = "图片无法读取：" + ex.GetBaseException().Message;
            return null;
        }
        if (!File.Exists(thumbPath)) thumbRel = "";
        return new AgentAttachment
        {
            Id = id,
            Kind = "image",
            Name = string.IsNullOrWhiteSpace(name) ? ("图片." + ext) : TrimName(name),
            Mime = mime,
            Path = originalRel,
            Thumb = thumbRel,
            Size = bytes.Length,
            Width = w,
            Height = h,
        };
    }

    private static void SaveThumbnail(BitmapSource src, string path)
    {
        BitmapSource bmp = src;
        var max = Math.Max(src.PixelWidth, src.PixelHeight);
        if (max > ThumbMaxSide)
        {
            var k = (double)ThumbMaxSide / max;
            bmp = new TransformedBitmap(src, new ScaleTransform(k, k));
        }
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    public static byte[]? ReadBytes(AgentAttachment? a)
    {
        if (a is null) return null;
        var p = FullPath(a.Path);
        if (p.Length == 0 || !File.Exists(p)) return null;
        try { return File.ReadAllBytes(p); }
        catch { return null; }
    }

    /// <summary>给前端的缩略图 data URL（历史恢复 / 预览）。</summary>
    public static string ThumbnailDataUrl(AgentAttachment? a)
    {
        if (a is null) return "";
        var useThumb = a.Thumb.Length > 0;
        var p = FullPath(useThumb ? a.Thumb : a.Path);
        if (p.Length == 0 || !File.Exists(p)) return "";
        try
        {
            var bytes = File.ReadAllBytes(p);
            var mime = useThumb ? "image/png" : a.Mime;
            return "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
        }
        catch { return ""; }
    }

    public static void DeleteAttachment(AgentAttachment? a)
    {
        if (a is null) return;
        try { var p = FullPath(a.Path); if (p.Length > 0 && File.Exists(p)) File.Delete(p); } catch { /* 忽略 */ }
        try { var t = FullPath(a.Thumb); if (t.Length > 0 && File.Exists(t)) File.Delete(t); } catch { /* 忽略 */ }
    }

    public static void DeleteMessageAttachments(IEnumerable<AgentMessage> messages)
    {
        foreach (var m in messages)
        {
            if (m.Attachments is not { Count: > 0 }) continue;
            foreach (var a in m.Attachments) DeleteAttachment(a);
        }
    }

    /// <summary>删除整个会话的附件目录（会话被删除时调用）。</summary>
    public static void DeleteSession(string? sessionId)
    {
        var sid = SafeSegment(sessionId);
        if (sid.Length == 0) return;
        try
        {
            var dir = Path.Combine(Root, sid);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch { /* 清理失败不影响会话删除 */ }
    }

    private static string SafeSegment(string? s)
    {
        var t = (s ?? "").Trim();
        if (t.Length == 0) return "";
        foreach (var ch in t)
            if (ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(ch))
                return "";
        return t;
    }

    private static string TrimName(string name)
    {
        var t = name.Replace("\r", " ").Replace("\n", " ").Trim();
        return t.Length <= 80 ? t : t[..80];
    }
}
