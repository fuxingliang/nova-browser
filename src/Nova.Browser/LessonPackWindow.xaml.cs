using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Nova.Browser;

/// <summary>
/// 备课包：一个课题的「教案 / 整堂课件 / 练习单」放在同一处。
/// 教案先定目标、重难点与环节，整课与练习生成时会把教案内容带进提示词；
/// 三份资料的 sidecar 都写 pack_id，换电脑后仍能汇总。
/// </summary>
public partial class LessonPackWindow : Window
{
    private List<LessonPack> _packs = [];
    private LessonPack? _selected;
    private LessonPlayerWindow? _player;

    public LessonPackWindow(Window owner, LessonPack? initial = null)
    {
        InitializeComponent();
        Owner = owner;
        Loaded += (_, _) =>
        {
            var ctx = TeachingContext.Current;
            var bits = new[] { ctx.Grade, ctx.Subject, ctx.ChapterName }.Where(x => x.Length > 0);
            ContextText.Text = "当前教学进度：" + (bits.Any() ? string.Join(" · ", bits) : "未选择（可在教学工作台顶部设置）");
            if (initial is not null)
            {
                TopicBox.Text = initial.Title;
                LessonPack.SaveManifest(initial);
            }
            Reload(initial?.Id);
        };
    }

    private void Reload(string? selectId)
    {
        _packs = LessonPack.ListAll();
        PackList.ItemsSource = null;
        PackList.ItemsSource = _packs;
        EmptyText.Visibility = _packs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListStatus.Text = _packs.Count > 0 ? $"共 {_packs.Count} 个备课包" : "";

        var pick = _packs.FirstOrDefault(p => p.Id == selectId) ?? _packs.FirstOrDefault();
        PackList.SelectedItem = pick;
        Show(pick);
    }

    private void Show(LessonPack? pack)
    {
        _selected = pack;
        PackDetail.Visibility = pack is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyDetail.Visibility = pack is null ? Visibility.Visible : Visibility.Collapsed;
        if (pack is null) return;

        PackTitle.Text = pack.Title.Length > 0 ? pack.Title : "未命名课题";
        PackMeta.Text = pack.MetaText;
        OutdatedText.Visibility = pack.WholeOutdated || pack.SheetOutdated
            ? Visibility.Visible : Visibility.Collapsed;
        OutdatedText.Text = pack.WholeOutdated && pack.SheetOutdated
            ? "教案更新过，整堂课件与练习单可能已过时；建议按新教案重新生成。"
            : pack.WholeOutdated
                ? "教案更新过，整堂课件可能已过时；建议按新教案重新生成。"
                : "教案更新过，练习单可能已过时；建议按新教案重新生成。";

        SetRole(PlanStatus, PlanOpenButton, PlanGenButton, "生成教案", pack.HasPlan, pack.PlanPath, pack.PlanAt);
        SetRole(WholeStatus, WholeOpenButton, WholeGenButton, "生成整课", pack.HasWhole, pack.WholePath, pack.WholeAt);
        WholePlayButton.IsEnabled = pack.HasWhole;
        SetRole(SheetStatus, SheetOpenButton, SheetGenButton, "生成练习", pack.HasSheet, pack.SheetPath, pack.SheetAt);

        // 课堂讲评：有就看/播，没有就跳去讲评窗口
        ReviewOpenButton.IsEnabled = pack.HasReview;
        ReviewPlayButton.IsEnabled = pack.HasReview;
        ReviewGenButton.Content = pack.HasReview ? "重新讲评" : "去讲评";
        ReviewStatus.Text = pack.HasReview
            ? $"已生成 · {pack.ReviewAt:MM-dd HH:mm} · {Path.GetFileName(pack.ReviewPath)}"
            : "还没讲评（在课堂里拍照后生成）";
        var summary = pack.ReviewSummaryText;
        ReviewSummary.Text = summary;
        ReviewSummary.Visibility = summary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        ShareButton.IsEnabled = pack.HasPlan || pack.HasWhole || pack.HasSheet || pack.HasReview;
    }

    // ==================== 共享这一课 ====================

    private void ShareButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var paths = new List<string>();
        if (_selected.HasPlan) paths.Add(_selected.PlanPath);
        if (_selected.HasWhole) paths.Add(_selected.WholePath);
        if (_selected.HasSheet) paths.Add(_selected.SheetPath);
        if (_selected.HasReview) paths.Add(_selected.ReviewPath);
        if (paths.Count == 0)
        {
            StatusText.Text = "这一课还没有可共享的资料。";
            return;
        }

        var menu = new ContextMenu { PlacementTarget = sender as UIElement };
        foreach (var (scope, label) in new[]
                 {
                     ("group", "共享到备课组（同年级同科目）"),
                     ("grade", "共享到本年级"),
                     ("school", "共享到全校"),
                 })
        {
            var item = new MenuItem { Header = $"{label} · {paths.Count} 份" };
            var target = scope;
            item.Click += async (_, _) => await SharePackAsync(target, paths);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async Task SharePackAsync(string scope, List<string> paths)
    {
        if (_selected is null) return;
        var pack = _selected;
        var tags = new CoursewareTags
        {
            Grade = pack.Grade,
            Subject = pack.Subject,
            Term = pack.Term,
            Textbook = pack.Textbook,
            ChapterId = pack.ChapterId,
            ChapterName = pack.ChapterName,
        };
        if (scope is "group" or "grade" && !tags.HasGradeSubject)
        {
            StatusText.Text = "这一课还没归类（年级 / 学科）：先在工作台选好年级和科目，再共享。";
            return;
        }

        int ok = 0, fail = 0;
        string firstError = "", scopeLabel = "";
        foreach (var path in paths)
        {
            StatusText.Text = $"正在共享（{ok + fail + 1}/{paths.Count}）：{Path.GetFileNameWithoutExtension(path)}";
            var (good, error, _, _, label) = await TeachingCloud.ShareAsync(path, scope, tags);
            if (good)
            {
                ok++;
                scopeLabel = label;
            }
            else
            {
                fail++;
                if (firstError.Length == 0) firstError = error;
            }
        }
        StatusText.Text = ok > 0
            ? $"已把这一课的 {ok} 份资料共享到{scopeLabel}" + (fail > 0 ? $"，{fail} 份失败：{firstError}" : "（同内容自动去重）")
            : "共享失败：" + (firstError.Length > 0 ? firstError : "未知错误");
    }

    private static void SetRole(TextBlock status, Button open, Button generate, string genLabel,
        bool has, string path, DateTime at)
    {
        open.IsEnabled = has;
        generate.Content = has ? "重新生成" : genLabel;
        if (!has)
        {
            status.Text = "还没生成";
            return;
        }
        var name = Path.GetFileName(path);
        status.Text = $"已生成 · {at:MM-dd HH:mm} · {name}";
    }

    private void PackList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => Show(PackList.SelectedItem as LessonPack);

    private void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        var title = TopicBox.Text.Trim();
        if (title.Length == 0)
        {
            StatusText.Text = "先填一个课题，例如「一元一次方程的移项」。";
            TopicBox.Focus();
            return;
        }
        var pack = LessonPack.FromContext(title, CoursewareTags.FromContext());
        LessonPack.SaveManifest(pack);
        Reload(pack.Id);
        StatusText.Text = $"已创建备课包「{pack.Title}」：先点「生成教案」，再生成整堂课件与练习单。";
    }

    private void PlanGen_Click(object sender, RoutedEventArgs e) => OpenDoc(TeachingDocKind.LessonPlan);

    /// <summary>一键备整章：教案 → 动作卡 → 课件，全部在这一条流水线里跑完。</summary>
    private void PipelineButton_Click(object sender, RoutedEventArgs e)
    {
        var win = new LessonPipelineWindow(this);
        win.Closed += (_, _) => Reload(null);
        win.Show();
    }

    private void SheetGen_Click(object sender, RoutedEventArgs e) => OpenDoc(TeachingDocKind.Worksheet);

    private void OpenDoc(TeachingDocKind kind)
    {
        var pack = _selected;
        if (pack is null) return;
        var win = new TeachingDocWindow(this, kind, pack);
        win.Closed += (_, _) => Reload(pack.Id);
        win.Show();
    }

    private void WholeGen_Click(object sender, RoutedEventArgs e)
    {
        var pack = _selected;
        if (pack is null) return;
        var win = new WholeLessonWindow(this, pack);
        win.Closed += (_, _) => Reload(pack.Id);
        win.Show();
    }

    /// <summary>去讲评：带上这一课的备课包，讲评会挂回来。</summary>
    private void ReviewGen_Click(object sender, RoutedEventArgs e)
    {
        var pack = _selected;
        if (pack is null) return;
        var win = new ClassroomReviewWindow(this, pack);
        win.Closed += (_, _) => Reload(pack.Id);
        win.Show();
    }

    private void ReviewOpen_Click(object sender, RoutedEventArgs e) => OpenPath(_selected?.ReviewPath, play: false);

    private void ReviewPlay_Click(object sender, RoutedEventArgs e) => OpenPath(_selected?.ReviewPath, play: true);

    /// <summary>查看 / 修改教案：在教案窗口里打开已生成的版本，可直接预览、导出 Word、按新要求改。</summary>
    private void PlanOpen_Click(object sender, RoutedEventArgs e)
    {
        var pack = _selected;
        if (pack is null || !pack.HasPlan || !File.Exists(pack.PlanPath))
        {
            StatusText.Text = "还没有教案，先点「生成教案」。";
            return;
        }
        var win = new TeachingDocWindow(this, TeachingDocKind.LessonPlan, pack,
            LessonPack.SidecarPath(pack.PlanPath));
        win.Closed += (_, _) => Reload(pack.Id);
        win.Show();
    }

    private void WholeOpen_Click(object sender, RoutedEventArgs e) => OpenPath(_selected?.WholePath, play: false);

    private void WholePlay_Click(object sender, RoutedEventArgs e) => OpenPath(_selected?.WholePath, play: true);

    private void SheetOpen_Click(object sender, RoutedEventArgs e) => OpenPath(_selected?.SheetPath, play: false);

    private void OpenPath(string? path, bool play)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            StatusText.Text = "文件不存在，可能已被移动或删除。";
            return;
        }
        try
        {
            if (play)
            {
                _player = new LessonPlayerWindow(path, onEdit: _ => Reload(_selected?.Id));
                _player.Show();
            }
            else
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开失败：" + ex.GetBaseException().Message;
        }
    }

    private void AttachButton_Click(object sender, RoutedEventArgs e)
    {
        var pack = _selected;
        if (pack is null)
        {
            StatusText.Text = "先在左边选一个备课包。";
            return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"把已有资料加入「{pack.Title}」",
            Filter = "课件文件 (*.html)|*.html|所有文件 (*.*)|*.*",
            InitialDirectory = AppSettings.GetLessonFolder(),
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        var (ok, error, role) = LessonPack.Attach(dlg.FileName, pack);
        if (!ok)
        {
            StatusText.Text = "加入失败：" + error;
            return;
        }
        var label = role switch { "plan" => "教案", "whole" => "整堂课件", _ => "练习单" };
        Reload(pack.Id);
        StatusText.Text = $"已把「{Path.GetFileName(dlg.FileName)}」作为{label}加入本包。";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
