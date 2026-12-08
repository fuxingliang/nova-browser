using System.Windows;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>
/// 导入 Word / PDF 时先问一句：转成教案还是练习单。
/// 结果就是课件库里的目标文件夹（教案 / 练习单）。
/// </summary>
public partial class DocImportWindow : Window
{
    public string? Kind { get; private set; }

    private DocImportWindow(string hint)
    {
        InitializeComponent();
        HintText.Text = hint;
    }

    /// <summary>返回「教案」或「练习单」；取消返回 null。</summary>
    public static string? Ask(Window owner, int count)
    {
        var hint = count <= 1
            ? "这份文件会转成 A4 打印版 HTML，可以直接打印或另存 PDF。"
            : $"选中的 {count} 份文件会各转成一份 A4 打印版 HTML。";
        var window = new DocImportWindow(hint) { Owner = owner };
        return window.ShowDialog() == true ? window.Kind : null;
    }

    private void Plan_Click(object sender, RoutedEventArgs e)
    {
        Kind = "教案";
        DialogResult = true;
    }

    private void Sheet_Click(object sender, RoutedEventArgs e)
    {
        Kind = "练习单";
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();
}
