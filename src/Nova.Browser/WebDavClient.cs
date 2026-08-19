using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 极简 WebDAV 客户端：只用同步备份文件需要的三个方法（PUT 上传 / GET 下载 / MKCOL 建目录），
/// HTTP 基本认证（坚果云 WebDAV 用"账号 + 第三方应用授权码"）。
/// </summary>
public static class WebDavClient
{
    /// <summary>云端同步目录（坚果云 WebDAV 根下的 Nova 专用目录，避免和用户其他文件混在一起）。</summary>
    public const string CloudFolder = "Nova";

    /// <summary>云端备份文件名。</summary>
    public const string CloudBackupFile = "nova-backup.nova";

    /// <summary>组合出云端文件的完整相对路径，如 "Nova/nova-backup.nova"。</summary>
    public static string CloudFilePath => $"{CloudFolder}/{CloudBackupFile}";

    private static HttpClient MakeClient(string user, string password)
    {
        var client = new HttpClient(new HttpClientHandler
        {
            Credentials = new NetworkCredential(user, password), // 自动带 Basic 认证头
        });
        client.Timeout = TimeSpan.FromSeconds(30);
        return client;
    }

    /// <summary>上传文件（PUT）。</summary>
    public static async Task UploadAsync(string serverUrl, string user, string password, string relativePath, byte[] data)
    {
        using var client = MakeClient(user, password);
        using var resp = await client.PutAsync(MakeUri(serverUrl, relativePath), new ByteArrayContent(data));
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>下载文件（GET）。</summary>
    public static async Task<byte[]> DownloadAsync(string serverUrl, string user, string password, string relativePath)
    {
        using var client = MakeClient(user, password);
        using var resp = await client.GetAsync(MakeUri(serverUrl, relativePath));
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync();
    }

    /// <summary>创建目录（MKCOL）。目录已存在时服务端返回 405，视为成功。</summary>
    public static async Task MkcolAsync(string serverUrl, string user, string password, string relativePath)
    {
        using var client = MakeClient(user, password);
        var req = new HttpRequestMessage(new HttpMethod("MKCOL"), MakeUri(serverUrl, relativePath));
        using var resp = await client.SendAsync(req);
        if ((int)resp.StatusCode is not (201 or 405)) // 201 Created / 405 Method Not Allowed(已存在)
            resp.EnsureSuccessStatusCode();
    }

    private static Uri MakeUri(string serverUrl, string relativePath)
    {
        var baseUri = new Uri(serverUrl.TrimEnd('/') + "/");
        return new Uri(baseUri, relativePath.TrimStart('/'));
    }
}
