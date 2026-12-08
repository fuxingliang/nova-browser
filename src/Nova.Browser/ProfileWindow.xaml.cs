using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace Nova.Browser;

/// <summary>
/// 账号基本信息：姓名 / 手机号 / 学校只读（学校来自激活时绑定的单位），
/// 任教年级与科目可自助维护（云端 user_teaching，一位老师可跨年级、跨科目多条）。
/// </summary>
public partial class ProfileWindow : Window
{
    /// <summary>与服务端 core/auth.py 的 CAMPUS_GRADES 保持一致。</summary>
    private static readonly string[] Grades =
    [
        "一年级", "二年级", "三年级", "四年级", "五年级", "六年级",
        "七年级", "八年级", "九年级",
        "高一", "高二", "高三",
    ];

    /// <summary>与服务端 core/auth.py 的 CAMPUS_SUBJECTS 保持一致。</summary>
    private static readonly string[] Subjects =
    [
        "语文", "数学", "英语", "物理", "化学", "生物",
        "道德与法治", "历史", "地理", "科学",
        "信息技术", "体育", "音乐", "美术", "劳动", "心理",
    ];

    private readonly CampusAuth _auth;

    public ProfileWindow(CampusAuth auth)
    {
        InitializeComponent();
        _auth = auth;

        NameText.Text = string.IsNullOrWhiteSpace(auth.RealName) ? "（未填写）" : auth.RealName;
        PhoneText.Text = string.IsNullOrWhiteSpace(auth.Phone) ? "（未绑定）" : auth.Phone;
        SchoolText.Text = !string.IsNullOrWhiteSpace(auth.OrgName)
            ? auth.OrgName
            : auth.IsAdminAccount ? "管理员账号（不绑定学校）" : "未绑定单位";

        foreach (var t in auth.Teaching) AddRow(t.Grade, t.Subject);
        if (TeachRows.Children.Count == 0) AddRow();

        // 从网页右上角菜单打开时，键盘焦点通常还留在 WebView2 里：强制激活本窗口并落到第一行下拉框
        Loaded += (_, _) =>
        {
            Activate();
            Topmost = true;
            Topmost = false;
            if (TeachRows.Children.Count > 0 && TeachRows.Children[0] is StackPanel row &&
                row.Children.Count > 0 && row.Children[0] is ComboBox box)
                box.Focus();
            else
                Focus();
        };
    }

    /// <summary>添加一行「年级 + 科目」；默认值取七年级 / 数学。</summary>
    private void AddRow(string? grade = null, string? subject = null)
    {
        var gradeBox = new ComboBox
        {
            Width = 150, Height = 32,
            ItemsSource = Grades,
            SelectedItem = grade is not null && Array.IndexOf(Grades, grade) >= 0 ? grade : Grades[6],
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        var subjectBox = new ComboBox
        {
            Width = 150, Height = 32, Margin = new Thickness(10, 0, 0, 0),
            ItemsSource = Subjects,
            SelectedItem = subject is not null && Array.IndexOf(Subjects, subject) >= 0 ? subject : Subjects[1],
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        var remove = new Button
        {
            Content = "移除", Width = 60, Height = 32, Margin = new Thickness(10, 0, 0, 0),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = (System.Windows.Media.Brush)FindResource("Theme.TextMuted"),
            Cursor = System.Windows.Input.Cursors.Hand,
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 10),
        };
        row.Children.Add(gradeBox);
        row.Children.Add(subjectBox);
        row.Children.Add(remove);
        remove.Click += (_, _) => TeachRows.Children.Remove(row);

        TeachRows.Children.Add(row);
    }

    private void AddRow_Click(object sender, RoutedEventArgs e)
    {
        if (TeachRows.Children.Count >= 20)
        {
            StatusText.Text = "最多添加 20 条任教信息。";
            return;
        }
        AddRow();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var items = new List<CampusAuth.TeachingItem>();
        foreach (var child in TeachRows.Children)
        {
            if (child is not StackPanel row) continue;
            var grade = (row.Children[0] as ComboBox)?.SelectedItem as string;
            var subject = (row.Children[1] as ComboBox)?.SelectedItem as string;
            if (string.IsNullOrEmpty(grade) || string.IsNullOrEmpty(subject)) continue;
            var item = new CampusAuth.TeachingItem(grade, subject);
            if (!items.Contains(item)) items.Add(item);
        }

        SaveButton.IsEnabled = false;
        StatusText.Text = "正在保存…";
        var (ok, err) = await _auth.SaveTeachingAsync(items);
        SaveButton.IsEnabled = true;
        if (!ok)
        {
            StatusText.Text = CampusAuth.ErrorText(err);
            return;
        }
        DialogResult = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
