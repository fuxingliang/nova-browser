using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;

namespace Nova.Browser;

/// <summary>
/// 校园服务器的 TLS 信任策略。
///
/// 服务器使用自签证书（没有域名、未做 ICP 备案），因此客户端不依赖系统 CA 校验，
/// 而是**内置证书指纹做 pinning**：只信任内置的那一张（或几张）证书。
///
/// 为什么这样反而更严格：普通 HTTPS 只要求"任意受信 CA 签发的证书"通过，
/// 而这里只认固定指纹 —— 即使攻击者拿到一张正规 CA 签发的证书也会被拒绝。
/// 因此可有效防止校园网内的抓包与中间人攻击；并且不校验有效期（信任根是指纹，而非时间）。
/// </summary>
internal static class CampusTls
{
    /// <summary>校园服务器主机。只有这些主机会走指纹校验；其它地址一律走系统默认校验，避免削弱浏览器整体安全性。</summary>
    public static readonly HashSet<string> PinnedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "110.42.242.125",
    };

    /// <summary>内置服务主机（IP 与域名）：只用于把误写成 http 的地址升级为 https，不代表都做指纹校验。</summary>
    public static readonly HashSet<string> BuiltInHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "110.42.242.125",
        "novaxingsha.com",
        "www.novaxingsha.com",
    };

    /// <summary>
    /// 受信任证书的 SHA-256 指纹（大写十六进制、无冒号）。
    /// 第 1 个为当前证书；后续可预置"备用指纹"，用于将来换证时的平滑过渡（先发带新指纹的客户端，再换服务器证书）。
    /// </summary>
    private static readonly HashSet<string> Pins = new(StringComparer.OrdinalIgnoreCase)
    {
        "591C64D975676BB1BB19AA3CCF22F923DF0B5AC396403360E87C7622DBBC6FF2",
    };

    /// <summary>创建带指纹校验的 HttpClient（仅对 <see cref="PinnedHosts"/> 生效）。</summary>
    public static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            // 校园 API 的响应（尤其是 /nova/files/get 里整份 base64 课件）服务器会 gzip，
            // 打开自动解压后，HttpClient 会自己带 Accept-Encoding 并还原内容。
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ServerCertificateCustomValidationCallback = (req, cert, chain, errors) =>
            {
                try
                {
                    if (cert is null) return false;
                    var host = req?.RequestUri?.Host ?? "";
                    if (PinnedHosts.Contains(host))
                    {
                        // 校园服务器：只比对指纹（忽略有效期 / 主机名 / 链），实现严格 pinning
                        var fp = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
                        return Pins.Contains(fp);
                    }
                }
                catch
                {
                    // 校验过程异常：退回系统默认校验，绝不无条件放行
                }
                return errors == SslPolicyErrors.None;
            },
        };
        return new HttpClient(handler) { Timeout = timeout };
    }

    /// <summary>
    /// 规范化校园服务器地址：内置校园服务器若写成 http（默认端口），自动升级为 https。
    /// 非校园服务器或自定义端口原样返回（不擅自改动用户的配置）。
    /// </summary>
    public static string NormalizeServerBase(string? value)
    {
        var s = (value ?? "").Trim().TrimEnd('/');
        if (s.Length == 0) return s;
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return s;
        try
        {
            var u = new Uri(s);
            if ((u.IsDefaultPort || u.Port == 80) && BuiltInHosts.Contains(u.Host))
                return "https://" + u.Host;
        }
        catch
        {
            // 非法地址：原样返回，交由调用方提示
        }
        return s;
    }
}
