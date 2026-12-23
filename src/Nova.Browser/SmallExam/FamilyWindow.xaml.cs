using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Nova.Browser;

/// <summary>
/// 老师查看某个学生的家长（家人共享）：显示完整手机号（方便联系）、来源与绑定时间，可逐个移除。
/// 规则：一个学生最多 3 个可查看账号（老师发码 + 家长邀请合计）。
/// </summary>
public partial class FamilyWindow : Window
{
    private readonly string _studentKey;
    private readonly string _studentDisplay;
    private List<SmallExamCloud.FamilyMember> _items = [];
    private bool _busy;

    /// <summary>移除过家长后触发，让外面的绑定列表刷新人数。</summary>
    public event Action? Changed;

    public FamilyWindow(string studentKey, string studentDisplay, Window owner)
    {
        InitializeComponent();
        Owner = owner;
        _studentKey = studentKey ?? "";
        _studentDisplay = studentDisplay ?? "";
        StudentText.Text = _studentDisplay;
        Loaded += async (_, _) => await ReloadAsync();
    }

    private async System.Threading.Tasks.Task ReloadAsync()
    {
        if (_busy) return;
        _busy = true;
        StatusText.Text = "正在读取家长绑定…";
        var (ok, error, items, used, limit) = await SmallExamCloud.FamilyAsync(_studentKey);
        _busy = false;
        if (!ok)
        {
            StatusText.Text = "读取失败：" + Hint(error);
            return;
        }
        _items = items;
        MemberList.ItemsSource = _items;
        CountText.Text = $"已绑定 {used}/{limit} 位家长"
                         + (used >= limit ? " · 名额已满，如需更换请先移除一位" : $" · 还可邀请 {limit - used} 位");
        StatusText.Text = _items.Count == 0
            ? "还没有家长绑定。可回到列表点「生成绑定码」发给家长；家长绑定后也能在手机端邀请家人。"
            : "家长邀请的家人同样占一个名额；一码一人，移除后对方立刻看不到成绩。";
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if ((sender as FrameworkElement)?.Tag is not SmallExamCloud.FamilyMember m) return;
        if (!ConfirmDialog.Ask(this, "移除这位家长？",
                $"{m.Display}（{m.PhoneMasked}）将不能再查看「{_studentDisplay}」的成绩。\n\n"
                + "移除后可以重新发码或让家长重新邀请再绑。",
                okText: "移除", cancelText: "取消",
                note: "只解除绑定关系，不删除家长账号，也不影响其他学生的绑定。"))
            return;

        _busy = true;
        StatusText.Text = $"正在移除 {m.Display}…";
        var (ok, error) = await SmallExamCloud.UnbindAsync(_studentKey, m.UserNo);
        _busy = false;
        if (!ok)
        {
            StatusText.Text = "移除失败：" + Hint(error);
            return;
        }
        Changed?.Invoke();
        await ReloadAsync();
        StatusText.Text = $"已移除 {m.Display}。";
    }

    /// <summary>
    /// 给这个学生重新发一张绑定码：作废手上没用过的旧码，生成全新的一张。
    /// 家长绑错了人时，先在上方「移除」，再点这里把新码发给正确的家长。
    /// </summary>
    private async void Regen_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!ConfirmDialog.Ask(this, "重新生成绑定码？",
                $"将为「{_studentDisplay}」生成一张新的家长绑定码。\n\n"
                + "这个学生手上还没用过的旧码会立即作废。",
                okText: "生成新码", cancelText: "取消",
                note: "已绑定的家长不受影响。若之前有家长绑错了孩子，请先在上方「移除」，再把新码发给对的人。"))
            return;

        _busy = true;
        StatusText.Text = "正在生成新的绑定码…";
        var bc = await SmallExamCloud.NewBindCodeAsync(_studentKey, 30, forceNew: true);
        _busy = false;
        if (!bc.Ok)
        {
            StatusText.Text = "生成失败：" + Hint(bc.Error);
            return;
        }
        StatusText.Text = $"已生成新码（{SmallExamCloud.DateText(bc.ExpiresAt)} 前有效），这个学生手上的旧码已作废。";
        new ParentCodeWindow(
            bc.StudentName.Length > 0 ? bc.StudentName : _studentDisplay,
            bc.StudentNo,
            bc.ClassName,
            bc.Code, SmallExamCloud.BuildParentUrl(bc.Code), bc.ExpiresAt)
        { Owner = this }.ShowDialog();
        Changed?.Invoke();
    }

    private static string Hint(string error) => error switch
    {
        "not_bound" => "这位家长已经不在绑定里了。",
        "unknown_student" => "这个学生不在你的名下（可能已被删除或换了班级）。",
        "invalid_token" => "登录已过期，请重新登录。",
        "score_cloud" => "当前单位未开通「成绩上云」。",
        "student_full" => "这个学生已绑满 3 位家长，请先移除一位再发码。",
        _ => error.Length > 0 ? error : "请稍后重试。",
    };

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
