using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>
/// 敏感凭据库：DPAPI(CurrentUser) 加密存储（HF token、WebDAV 密码等）。
/// 本机当前用户无需主密码即可解密，与 Windows 凭据管理器同级保护。
/// 文件：%LocalAppData%\Nova\secrets.dat —— 与 settings.json（非敏感设置）分离，
/// 避免把密钥明文写进配置文件。
/// </summary>
public static class SecretStore
{
    private static readonly string StorePath = Path.Combine(App.DataRoot, "secrets.dat");

    private static Dictionary<string, string> _secrets = [];

    /// <summary>Hugging Face 用户 token（read 权限即可；加速下载 + 私有/gated 模型）。</summary>
    public const string KeyHfToken = "hf_token";

    /// <summary>WebDAV 密码（坚果云授权码）。</summary>
    public const string KeyWebDavPassword = "webdav_password";

    /// <summary>校园版登录会话 token（学校服务器签发；DPAPI 加密保存，不落明文）。</summary>
    public const string KeyCampusToken = "campus_token";

    /// <summary>手机端总入口的固定令牌（让手机保存的链接在 Nova 重启后仍然有效）。</summary>
    public const string KeyHubToken = "hub_token";

    /// <summary>本地 AI 服务 API Key（OpenAI 兼容接口的 Bearer 鉴权）。按服务地址独立存放，键形如 llm_api_key|{规范化地址}；
    /// 旧版单一槽位 llm_api_key 在 Load 时自动迁移到"当前配置的服务地址"后停用。</summary>
    public const string KeyLlmApiKey = "llm_api_key";

    /// <summary>启动时读一次；解密失败（换用户/损坏）回退空库，不崩溃。</summary>
    public static void Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return;
            var enc = File.ReadAllBytes(StorePath);
            var bytes = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(bytes));
            if (dict != null) _secrets = dict;
        }
        catch { /* 解密失败回退空库 */ }

        // 旧版迁移：单一全局槽位 → 按服务地址独立槽位。把老 Key 绑定到"当前配置的服务地址"，
        // 之后废除全局槽位（各厂商密钥从此互不串扰）。
        if (_secrets.TryGetValue(KeyLlmApiKey, out var legacy) && !string.IsNullOrEmpty(legacy))
        {
            _secrets[LlmKeySlot(AppSettings.LlmBaseUrl)] = legacy;
            _secrets.Remove(KeyLlmApiKey);
            Save();
        }
    }

    private static void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_secrets));
            var enc = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(StorePath, enc);
        }
        catch { /* 写失败不影响使用 */ }
    }

    /// <summary>读取密钥（不存在返回空串）。</summary>
    public static string Get(string key)
        => _secrets.TryGetValue(key, out var v) ? v ?? "" : "";

    /// <summary>写入密钥；空值视为清除。</summary>
    public static void Set(string key, string value)
    {
        value = value ?? "";
        if (string.IsNullOrEmpty(value)) _secrets.Remove(key);
        else _secrets[key] = value;
        Save();
    }

    /// <summary>Hugging Face token 快捷读写。</summary>
    public static string HfToken
    {
        get => Get(KeyHfToken);
        set => Set(KeyHfToken, value);
    }

    /// <summary>WebDAV 密码快捷读写。</summary>
    public static string WebDavPassword
    {
        get => Get(KeyWebDavPassword);
        set => Set(KeyWebDavPassword, value);
    }

    /// <summary>服务地址的 Key 槽位：规范化（去空白/末尾斜杠、小写）后拼接，同一厂商不同写法归一。</summary>
    private static string LlmKeySlot(string? baseUrl)
        => KeyLlmApiKey + "|" + (baseUrl ?? "").Trim().TrimEnd('/').ToLowerInvariant();

    /// <summary>读取某服务地址的 API Key（未配置返回空串）。</summary>
    public static string GetLlmKey(string? baseUrl) => Get(LlmKeySlot(baseUrl));

    /// <summary>保存某服务地址的 API Key（空值清除该条目）。各厂商独立存放，切换服务互不覆盖。</summary>
    public static void SetLlmKey(string? baseUrl, string value) => Set(LlmKeySlot(baseUrl), value);
}
