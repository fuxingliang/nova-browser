using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>
/// WSL 下载目录选择窗口：浏览 \\wsl.localhost\&lt;发行版&gt; SMB 共享（WSL2 自动提供，
/// 发行版运行中才可访问；\\wsl.localhost 根目录本身不可枚举，发行版列表经 wsl -l -v 获取）。
/// 支持上一级 / 进入 / 新建文件夹 / 直接选择当前目录。
/// 选中的路径写回设置后，浏览器下载直接落到 Ubuntu ext4，llama.cpp 可原生读取。
/// </summary>
public partial class WslFolderPickerWindow : Window
{
    private const string WslRoot = @"\\wsl.localhost";

    private string _current = WslRoot;
    private bool _loading;

    /// <summary>选中的 WSL 路径（DialogResult=false 时为 null）。</summary>
    public string? SelectedPath { get; private set; }

    public WslFolderPickerWindow(string? initialPath = null)
    {
        InitializeComponent();
        if (AppSettings.IsWslPath(initialPath) && Directory.Exists(initialPath))
            _current = initialPath!.TrimEnd('\\');
        PathBox.Text = _current;
        Loaded += async (_, _) =>
        {
            _loading = true;
            LoadDistros();
            await EnsureRunningAsync();   // 无运行中发行版则自动启动默认发行版并等待共享出现
            EnsureAtDistroRoot();
            SelectDistroForCurrentPath();
            _loading = false;
            Refresh();
        };
    }

    /// <summary>填充发行版下拉（来自 wsl -l -v；\\wsl.localhost 根不可枚举，问 WSL 本身最可靠）。</summary>
    private void LoadDistros()
    {
        DistroBox.Items.Clear();
        foreach (var name in ListDistroNames())
            DistroBox.Items.Add(name);
        if (DistroBox.Items.Count == 0)
            StatusText.Text = "未检测到 WSL 发行版：请先安装/配置 WSL（wsl --install），或直接用 Windows 下载目录";
    }

    /// <summary>有发行版但都没运行 → 自动启动第一个（默认发行版），避免用户手动去终端敲 wsl。</summary>
    private async System.Threading.Tasks.Task EnsureRunningAsync()
    {
        var names = DistroBox.Items.Cast<string>().ToList();
        if (names.Count == 0 || names.Any(IsDistroUp)) return;
        var target = names[0];
        StatusText.Text = $"正在启动 {target}（首次启动约需数秒）…";
        StartDistro(target);
        for (var i = 0; i < 20; i++)
        {
            await System.Threading.Tasks.Task.Delay(500);
            if (IsDistroUp(target)) return;
        }
        StatusText.Text = $"启动 {target} 超时：请先在终端执行 wsl 启动，再点刷新";
    }

    /// <summary>静默启动指定发行版（-- true 立即退出，VM 留在后台）。</summary>
    private static void StartDistro(string name)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("wsl", $"-d {name} -- true")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch { /* 启动失败由轮询结果反映 */ }
    }

    /// <summary>解析 wsl -l -v 输出中的发行版名（* 开头 = 运行中；跳过表头与无法识别的行）。</summary>
    private static string[] ListDistroNames()
    {
        try
        {
            var psi = new ProcessStartInfo("wsl", "-l -v")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                // wsl.exe 实际输出 UTF-16LE（Windows 系统工具惯例），必须用 Unicode 解码，
                // 否则每个 ASCII 字符后跟 NUL 字节导致发行版名全部被过滤（列表为空）
                StandardOutputEncoding = System.Text.Encoding.Unicode,
            };
            using var p = Process.Start(psi);
            if (p == null) return [];
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(8000))
            {
                try { p.Kill(); } catch { }
                return [];
            }
            var names = new List<string>();
            foreach (var raw in output.Split('\n'))
            {
                var name = raw.TrimStart('*').Trim().Split(' ')[0].Trim();
                if (name.Length == 0 || name is "NAME" or "名称") continue;
                // 发行版名只含字母数字/-_.（同时过滤掉编码错乱时读出的表头乱码）
                if (name.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))) continue;
                names.Add(name);
            }
            return names.Distinct().ToArray();
        }
        catch { return []; } // 未安装 WSL / wsl 命令不可用
    }

    /// <summary>发行版运行中 = 其 SMB 共享可访问。</summary>
    private static bool IsDistroUp(string name)
    {
        try { return Directory.Exists($@"{WslRoot}\{name}"); }
        catch { return false; }
    }

    /// <summary>\\wsl.localhost 根不可枚举：当前路径仍是根时，落到第一个运行中的发行版。</summary>
    private void EnsureAtDistroRoot()
    {
        if (_current != WslRoot) return;
        var pick = DistroBox.Items.Cast<string>().FirstOrDefault(IsDistroUp);
        if (pick != null)
        {
            _current = $@"{WslRoot}\{pick}";
            PathBox.Text = _current;
        }
    }

    /// <summary>选中当前路径对应的发行版；对不上则默认第一个运行中的（_loading 期间不触发导航）。</summary>
    private void SelectDistroForCurrentPath()
    {
        var parts = _current.Trim('\\').Split('\\');
        var idx = parts.Length >= 2 ? DistroBox.Items.IndexOf(parts[1]) : -1;
        if (idx < 0)
        {
            var running = DistroBox.Items.Cast<string>().FirstOrDefault(IsDistroUp);
            idx = running != null ? DistroBox.Items.IndexOf(running) : (DistroBox.Items.Count > 0 ? 0 : -1);
        }
        DistroBox.SelectedIndex = idx;
    }

    /// <summary>刷新目录列表（路径取自 PathBox，允许用户直接编辑）。</summary>
    private void Refresh()
    {
        var path = PathBox.Text.Trim();
        if (path.Length == 0) path = _current;
        DirList.Items.Clear();
        try
        {
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException();
            _current = path.TrimEnd('\\');
            var parent = Directory.GetParent(_current);
            // 发行版根目录的上一级就是不可枚举的 \\wsl.localhost 根：不给".."，换发行版用上方下拉
            var atDistroRoot = parent != null && parent.FullName.TrimEnd('\\') == WslRoot.TrimEnd('\\');
            if (parent != null && !atDistroRoot)
                DirList.Items.Add("..");
            foreach (var sub in Directory.GetDirectories(_current))
                DirList.Items.Add(sub);
            StatusText.Text = DirList.Items.Count == 0
                ? "该目录没有子目录，可直接选择为下载目录"
                : $"共 {DirList.Items.Count} 项，双击进入目录";
        }
        catch
        {
            StatusText.Text = path.TrimEnd('\\') == WslRoot.TrimEnd('\\')
                ? "根目录 \\wsl.localhost 不可枚举：请从上方下拉选择发行版，或输入完整路径（如 \\wsl.localhost\\Ubuntu-22.04\\home\\fxl）"
                : $"无法访问：{path}（WSL 路径需发行版运行中，可先在终端执行 wsl 启动）";
        }
    }

    private void DistroBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DistroBox.SelectedItem is not string d) return;
        PathBox.Text = $@"{WslRoot}\{d}";
        Refresh();
    }

    private void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Refresh();
    }

    /// <summary>刷新：重新枚举发行版（可拾取刚启动的）+ 重列当前目录。</summary>
    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        _loading = true;
        LoadDistros();
        await EnsureRunningAsync();
        EnsureAtDistroRoot();
        SelectDistroForCurrentPath();
        _loading = false;
        Refresh();
    }

    private void DirList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DirList.SelectedItem is not string s) return;
        if (s == "..")
        {
            var p = Directory.GetParent(_current);
            if (p == null || p.FullName.TrimEnd('\\') == WslRoot.TrimEnd('\\')) return;
            PathBox.Text = p.FullName;
        }
        else PathBox.Text = s;
        Refresh();
    }

    private void UpButton_Click(object sender, RoutedEventArgs e)
    {
        var p = Directory.GetParent(_current);
        if (p == null || p.FullName.TrimEnd('\\') == WslRoot.TrimEnd('\\')) return;
        PathBox.Text = p.FullName;
        Refresh();
    }

    /// <summary>在当前目录下新建文件夹（SMB 共享上同样生效，落到 Ubuntu ext4）。</summary>
    private void NewDirButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new PromptInputWindow("新建文件夹", $"在 { _current } 下新建：", "models", this);
        if (dlg.ShowDialog() != true) return;
        var name = dlg.Input!;
        if (name.Any(Path.GetInvalidFileNameChars().Contains))
        {
            MessageBox.Show(this, "文件夹名包含非法字符。", "新建文件夹",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            var full = Path.Combine(_current, name);
            Directory.CreateDirectory(full);
            PathBox.Text = full;
            Refresh();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法创建文件夹：{ex.Message}", "新建文件夹",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SelectButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedPath = _current;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
