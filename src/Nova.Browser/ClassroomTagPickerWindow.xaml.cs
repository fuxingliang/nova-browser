using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 记一条课堂表现时的标签选择：大按钮面板，点一下即记录。
/// 一体机上没有精确的鼠标指针，下拉菜单很难点中（还会被窗口边缘压掉半截），所以做成整屏面板。
/// </summary>
public partial class ClassroomTagPickerWindow : Window
{
    public sealed record TagOption(string Key, string Label);

    private string _kind = "praise";

    /// <summary>选中的类型：praise / improve / violation。</summary>
    public string Kind => _kind;

    /// <summary>选中的标签 key，取消时为空。</summary>
    public string TagKey { get; private set; } = "";

    public ClassroomTagPickerWindow(Window? owner, string student, string kind)
    {
        InitializeComponent();
        if (owner is not null)
        {
            Owner = owner;
            if (owner.Topmost) Topmost = true;
        }
        StudentText.Text = student;
        SetKind(kind);
    }

    private void SetKind(string kind)
    {
        _kind = kind;

        foreach (var (btn, k) in new[]
                 {
                     (PraiseKind, "praise"), (ImproveKind, "improve"), (ViolationKind, "violation"),
                 })
        {
            var on = k == kind;
            btn.Background = (Brush)FindResource(on ? "Theme.AccentSoft" : "Theme.Bg");
            btn.BorderBrush = (Brush)FindResource(on ? "Theme.AccentStrong" : "Theme.Border");
            btn.BorderThickness = new Thickness(on ? 2 : 1);
            btn.FontWeight = on ? FontWeights.Bold : FontWeights.Normal;
        }

        KindText.Text = ObservationTags.KindLabel(kind);
        TagList.ItemsSource = ObservationTags.For(kind)
            .Select(t => new TagOption(t.Key, t.Label))
            .ToList();
    }

    private void Kind_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string kind }) SetKind(kind);
    }

    private void Tag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TagOption option }) return;
        TagKey = option.Key;
        DialogResult = true;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
