using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>教学 ▾ → 写作规范：看版本/自检、导出工作副本、双闸校验 yaml。</summary>
public partial class ContractWindow : Window
{
    public ContractWindow()
    {
        InitializeComponent();
        var bad = ContractPack.Verify();
        HeadText.Text = $"contractVersion {ContractPack.ContractVersion} · Nova {typeof(ContractPack).Assembly.GetName().Version} · 模板 {WholeLessonHtml.TemplateVersion}"
            + (bad == 0 ? " · 自检通过" : bad < 0 ? " · 未落盘（点导出或重启自愈）" : $" · {bad} 个文件哈希不符（重启自愈）");
    }

    private void Validate_Click(object sender, RoutedEventArgs e)
    {
        var text = YamlBox.Text;
        if (text.StartsWith("把 lesson.yaml")) text = "";
        ResultList.Items.Clear();
        if (string.IsNullOrWhiteSpace(text)) { ResultList.Items.Add("先贴 yaml 或选文件"); return; }
        var errs = ContractPack.ValidateYaml(text);
        if (errs.Count == 0) ResultList.Items.Add("双闸通过：schema 0 error · Check 0 issue");
        else foreach (var x in errs) ResultList.Items.Add(x);
    }

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "lesson yaml|*.yaml;*.yml|所有文件|*.*" };
        if (dlg.ShowDialog() == true)
        {
            YamlBox.Text = File.ReadAllText(dlg.FileName);
            Validate_Click(sender, e);
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Nova讲题课件", ".nova", "contract-export");
        ContractPack.ExportTo(dir);
        ResultList.Items.Clear();
        ResultList.Items.Add("已导出：" + dir);
        System.Diagnostics.Process.Start("explorer.exe", dir);
    }

    private void OpenDir_Click(object sender, RoutedEventArgs e) =>
        System.Diagnostics.Process.Start("explorer.exe", ContractPack.InstallDir);

    private void CopyBundle_Click(object sender, RoutedEventArgs e)
    {
        var p = Path.Combine(ContractPack.InstallDir, "bundle.md");
        if (!File.Exists(p)) { ResultList.Items.Add("bundle 未落盘：重启 Nova 自愈"); return; }
        Clipboard.SetText(File.ReadAllText(p));
        ResultList.Items.Clear();
        ResultList.Items.Add("bundle.md 已复制（粘进任何大模型上下文即可写）");
    }
}