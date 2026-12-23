using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Nova.Browser;

/// <summary>
/// 模型服务管理窗口：维护云端 / 本地大模型端点（显示名 + 服务地址 + 模型名 + Key）。
/// 添加的模型同时供 AI 助手（课件生成/修改/问答）与自动阅卷使用，不再只藏在阅卷流程里。
/// 保存即写入 AppSettings（settings.json）；Key 经 SecretStore（DPAPI）按服务地址加密保存。
/// </summary>
public partial class MarkingModelWindow : Window
{
    private readonly ObservableCollection<LlmEndpoint> _items = [];
    /// <summary>当前正在编辑的端点；null = 新建状态。</summary>
    private LlmEndpoint? _current;
    /// <summary>程序内同步列表选中项时置 true，避免 SelectionChanged 把刚输入的 Key 清掉。</summary>
    private bool _syncing;

    /// <summary>常用服务：选中即填好地址与模型名，用户只需填一次 API Key。</summary>
    private sealed class ProviderPreset
    {
        public string Label { get; init; } = "";
        public string Name { get; init; } = "";
        public string Url { get; init; } = "";
        public string Model { get; init; } = "";
    }

    private static readonly ProviderPreset[] Presets =
    [
        new() { Label = "DeepSeek（deepseek-flash）", Name = "DeepSeek", Url = "https://api.deepseek.com/v1", Model = "deepseek-flash" },
        new() { Label = "DeepSeek 推理（deepseek-v4-pro）", Name = "DeepSeek 推理", Url = "https://api.deepseek.com/v1", Model = "deepseek-v4-pro" },
        new() { Label = "智谱 GLM 视觉（glm-4.5v）", Name = "智谱 GLM", Url = "https://open.bigmodel.cn/api/paas/v4", Model = "glm-4.5v" },
        new() { Label = "阿里通义千问视觉（qwen3-vl-plus）", Name = "通义千问", Url = "https://dashscope.aliyuncs.com/compatible-mode/v1", Model = "qwen3-vl-plus" },
        new() { Label = "月之暗面 Kimi 视觉（moonshot-v1-8k-vision-preview）", Name = "Kimi", Url = "https://api.moonshot.cn/v1", Model = "moonshot-v1-8k-vision-preview" },
        new() { Label = "火山方舟豆包视觉（doubao-1.5-vision-pro-32k）", Name = "豆包", Url = "https://ark.cn-beijing.volces.com/api/v3", Model = "doubao-1.5-vision-pro-32k" },
        new() { Label = "硅基流动 Qwen2.5-VL（Qwen/Qwen2.5-VL-72B-Instruct）", Name = "硅基流动", Url = "https://api.siliconflow.cn/v1", Model = "Qwen/Qwen2.5-VL-72B-Instruct" },
        new() { Label = "OpenAI（gpt-4o-mini）", Name = "OpenAI", Url = "https://api.openai.com/v1", Model = "gpt-4o-mini" },
        new() { Label = "腾讯混元视觉（hunyuan-vision）", Name = "腾讯混元", Url = "https://api.hunyuan.cloud.tencent.com/v1", Model = "hunyuan-vision" },
        new() { Label = "本地模型（llama.cpp / vLLM）", Name = "本地模型", Url = "http://127.0.0.1:8000/v1", Model = "" },
    ];

    public MarkingModelWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        PresetBox.ItemsSource = Presets;
        EndpointList.ItemsSource = _items;
        foreach (var ep in AppSettings.LlmEndpoints) _items.Add(ep);
        if (_items.Count > 0) EndpointList.SelectedIndex = 0;
        else BeginNew();
    }

    /// <summary>清空表单，回到"新建"状态。</summary>
    private void BeginNew()
    {
        _current = null;
        _syncing = true;
        EndpointList.SelectedItem = null;
        PresetBox.SelectedItem = null;
        _syncing = false;
        NameInput.Text = "";
        UrlInput.Text = "";
        ModelInput.Text = "";
        KeyBox.Password = "";
        StatusText.Text = "选一个常用服务（或自己填地址），填 API Key 后点「保存」即可。";
    }

    private void PresetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PresetBox.SelectedItem is not ProviderPreset p) return;
        // 选常用服务 = 新增一个模型；不覆盖列表里已选中的旧条目
        _current = null;
        _syncing = true;
        try { EndpointList.SelectedItem = null; }
        finally { _syncing = false; }
        NameInput.Text = p.Name;
        UrlInput.Text = p.Url;
        ModelInput.Text = p.Model;
        // 这个服务地址以前存过 Key 就自动带出来，省得再输一次
        var saved = AppSettings.LlmKeyFor(p.Url);
        KeyBox.Password = saved;
        StatusText.Text = saved.Length > 0
            ? $"已填入 {p.Name}；本机已记住该服务的 API Key，可直接点「测试连接」或「保存」。"
            : $"已填入 {p.Name}；填一次 API Key，点「保存」就会加密记住。";
    }

    private void EndpointList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (EndpointList.SelectedItem is not LlmEndpoint ep) return;
        _current = ep;
        NameInput.Text = ep.Name;
        UrlInput.Text = ep.BaseUrl;
        ModelInput.Text = ep.Model;
        KeyBox.Password = AppSettings.LlmKeyFor(ep.BaseUrl);
        PresetBox.SelectedItem = null;
        StatusText.Text = "";
    }

    private void NewButton_Click(object sender, RoutedEventArgs e) => BeginNew();

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var url = UrlInput.Text.Trim();
        if (url.Length == 0)
        {
            StatusText.Text = "服务地址不能为空。";
            return;
        }
        var name = NameInput.Text.Trim();
        if (name.Length == 0) name = url;   // 显示名留空则用地址兜底，避免下拉框出现空白项
        var model = ModelInput.Text.Trim();
        // 关键：先拿到输入框里的 Key。下面把列表选中项指向当前端点会触发 SelectionChanged，
        // 那里会用已保存的 Key 覆盖输入框——若此时还未保存，输入框里的 Key 就被清掉了，
        // 结果第一次保存写进去的是空 Key，用户被迫再输一次。
        var key = KeyBox.Password.Trim();
        var prevUrl = _current?.BaseUrl ?? "";

        if (_current is null)
        {
            _current = new LlmEndpoint { Name = name, BaseUrl = url, Model = model };
            _items.Add(_current);
        }
        else
        {
            _current.Name = name;
            _current.BaseUrl = url;
            _current.Model = model;
        }

        AppSettings.LlmEndpoints = [.. _items];
        if (key.Length > 0)
            AppSettings.SetLlmKey(url, key);
        else if (!string.Equals(url, prevUrl, StringComparison.OrdinalIgnoreCase))
            AppSettings.SetLlmKey(url, "");   // 换了地址又不填 Key：新地址按空 Key 记住
        AppSettings.Save();
        LlmProfileCloud.NotifyChanged();

        _syncing = true;
        try
        {
            EndpointList.SelectedItem = _current;
            EndpointList.Items.Refresh();        // 显示名/模型名变了，刷新列表文本
            KeyBox.Password = key.Length > 0 ? key : AppSettings.LlmKeyFor(url);
        }
        finally
        {
            _syncing = false;
        }
        StatusText.Text = key.Length > 0
            ? $"已保存：{_current.Display}（API Key 已加密记住，下次不用再填）{CloudHint()}"
            : $"已保存：{_current.Display}（未填 API Key，本地服务可留空）{CloudHint()}";
    }

    /// <summary>保存后的云同步提示：登录且有阅卷功能位时才会真正上传。</summary>
    private static string CloudHint()
    {
        if (!AppSettings.LlmProfileCloudEnabled) return "";
        return CampusAuth.Shared.IsLoggedIn && CampusAuth.Shared.HasFeature("marking")
            ? "；已加密同步到云端"
            : "；登录校园账号后会自动加密同步到云端";
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            StatusText.Text = "先在上方列表里选中要删除的模型。";
            return;
        }
        if (MessageBox.Show(this, $"删除模型「{_current.Display}」？", "模型服务管理",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _items.Remove(_current);
        AppSettings.LlmEndpoints = [.. _items];
        AppSettings.Save();
        LlmProfileCloud.NotifyChanged();
        BeginNew();
        StatusText.Text = "已删除。";
    }

    /// <summary>测试连接：GET {地址}/models，验证地址与 Key 是否可用（不改动已保存配置）。</summary>
    private async void TestButton_Click(object sender, RoutedEventArgs e)
    {
        var url = UrlInput.Text.Trim();
        if (url.Length == 0)
        {
            StatusText.Text = "先填服务地址。";
            return;
        }
        StatusText.Text = "正在测试连接…";
        // 输入框为空时用本机已保存的 Key（刚保存过就不用再输一遍）
        var key = KeyBox.Password.Trim();
        if (key.Length == 0) key = AppSettings.LlmKeyFor(url);
        var (ok, detail) = await LlmClient.ProbeAsync(url, key);
        StatusText.Text = (ok ? "✓ " : "✗ ") + detail;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
