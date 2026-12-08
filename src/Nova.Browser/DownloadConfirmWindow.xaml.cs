using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>
/// 下载确认对话框：文件名可编辑、保存目录可浏览选择、来源 URL 可复制，
/// 支持"始终保存此类文件不再询问"。确认后通过 ResultPath 返回最终保存路径。
/// </summary>
public partial class DownloadConfirmWindow : Window
{
    /// <summary>用户确认的最终保存路径（取消时为 null）。</summary>
    public string? ResultPath { get; private set; }

    /// <summary>用户勾选"始终保存此类文件"。</summary>
    public bool AlwaysSave => AlwaysCheck.IsChecked == true;

    /// <summary>文件扩展名（含点，小写），用于"始终保存"记忆。</summary>
    public string Extension { get; }

    private readonly string _defaultDir;
    private readonly string _suggestedName;

    public DownloadConfirmWindow(string fileName, long totalBytes, string mimeType, string url, string defaultDir)
    {
        InitializeComponent();
        _defaultDir = defaultDir;
        _suggestedName = fileName;
        Extension = Path.GetExtension(fileName).ToLowerInvariant();

        FileNameBox.Text = fileName;
        FolderBox.Text = defaultDir;
        UrlBox.Text = url;
        UpdateFullPath();
        UpdateInfoText(totalBytes, mimeType);
        // "始终保存此类文件"只对可执行/文档等值得记住的类型有意义，脚本类一律显示但不默认
        AlwaysCheck.Visibility = Visibility.Visible;

        Loaded += (_, _) => FileNameBox.SelectAll();
    }

    private void UpdateFullPath()
    {
        var name = FileNameBox.Text.Trim();
        var full = string.IsNullOrWhiteSpace(name) ? "" : Path.Combine(FolderBox.Text.Trim(), name);
        FullPathText.Text = string.IsNullOrEmpty(full) ? "" : "将保存到：" + full;
        SaveButton.IsEnabled = !string.IsNullOrWhiteSpace(name);
    }

    private static string DescribeMime(string mimeType)
    {
        return mimeType switch
        {
            "application/pdf" => "PDF 文档",
            "application/zip" => "ZIP 压缩包",
            "application/x-rar-compressed" => "RAR 压缩包",
            "application/x-7z-compressed" => "7Z 压缩包",
            "application/msword" => "Word 文档",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => "Word 文档",
            "application/vnd.ms-excel" => "Excel 表格",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => "Excel 表格",
            "application/vnd.ms-powerpoint" => "PowerPoint 演示",
            "application/vnd.openxmlformats-officedocument.presentationml.presentation" => "PowerPoint 演示",
            "text/plain" => "纯文本",
            "text/html" => "网页",
            "image/png" => "PNG 图片",
            "image/jpeg" => "JPEG 图片",
            "image/gif" => "GIF 图片",
            "image/webp" => "WebP 图片",
            "audio/mpeg" => "MP3 音频",
            "video/mp4" => "MP4 视频",
            "video/x-matroska" => "MKV 视频",
            "application/octet-stream" => "二进制文件",
            _ => string.IsNullOrWhiteSpace(mimeType) ? "未知类型" : mimeType,
        };
    }

    private void UpdateInfoText(long totalBytes, string mimeType)
    {
        var desc = DescribeMime(mimeType);
        var size = totalBytes > 0 ? DownloadItem.FormatBytes(totalBytes) : "未知大小";
        InfoText.Text = $"类型：{desc}    大小：{size}";
    }

    private void FileNameBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateFullPath();

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择保存位置",
            FolderName = FolderBox.Text.Trim(),
        };
        if (dlg.ShowDialog(this) == true)
        {
            FolderBox.Text = dlg.FolderName;
            UpdateFullPath();
        }
    }

    /// <summary>用 Windows 原生目录选择器浏览 WSL 保存目录（\\wsl.localhost\&lt;发行版&gt;…），可直接浏览/新建/管理。</summary>
    private void WslBrowse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var start = AppSettings.GetWslBrowseStart(FolderBox.Text.Trim());
            var dlg = new OpenFolderDialog { Title = "选择 WSL 保存位置" };
            if (Directory.Exists(start)) dlg.InitialDirectory = start;
            if (dlg.ShowDialog(this) == true)
            {
                FolderBox.Text = dlg.FolderName;
                UpdateFullPath();
            }
        }
        catch { /* 无法定位 WSL 目录（如未装 WSL / 发行版未运行）时保持原值 */ }
    }

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(UrlBox.Text);
            CopyUrlButton.Content = "已复制";
        }
        catch { /* 剪贴板被占用等 */ }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var dir = FolderBox.Text.Trim();
        var name = FileNameBox.Text.Trim();
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name))
        {
            MessageBox.Show(this, "请填写完整的文件名和保存位置。", "Nova", MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }
        try { Directory.CreateDirectory(dir); } catch { }
        ResultPath = Path.Combine(dir, name);
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
