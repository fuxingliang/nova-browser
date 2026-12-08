using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Nova.Browser;

/// <summary>章节下拉里的一项：册 / 章 / 节，缩进表示层级。</summary>
internal sealed class ChapterPick
{
    public TeachingCurriculum.Node Node { get; init; } = new();
    public bool IsSection { get; init; }
    public string Name => Node.Id.Length == 0
        ? "（不指定章节）"
        : (IsSection ? "　" + Node.Name : Node.Name);
    public override string ToString() => Name;
}

/// <summary>要共享的一份资料：路径 + 标题 + 现有标签。</summary>
internal sealed record CoursewareShareTarget(string Path, string Title, CoursewareTags Tags);

/// <summary>
/// 整课课件 / 教案 / 练习单共用的课件操作：章节下拉、共享、归类、改名、删除、打开课件库。
/// 讲题课件窗口有自己的一套（已验收），这里只给另外三个窗口复用。
/// </summary>
internal static class CoursewareActions
{
    public const string NoChoice = "不限";

    public static string ComboValue(ComboBox box)
        => box.SelectedItem as string is { } s && s != NoChoice ? s : "";

    public static List<ChapterPick> ChapterOptions(string grade, string subject)
    {
        var list = new List<ChapterPick> { new() };
        try
        {
            foreach (var chapter in TeachingCurriculum.Chapters(grade, subject, null))
            {
                list.Add(new ChapterPick { Node = chapter });
                foreach (var section in chapter.Children)
                    list.Add(new ChapterPick { Node = section, IsSection = true });
            }
        }
        catch { /* 教材树不可用时只留“不指定章节” */ }
        return list;
    }

    /// <summary>按年级 / 学科重建章节下拉；keepId 能在新列表里找到时保持原来的选择。</summary>
    public static void FillChapters(ComboBox box, string grade, string subject, string keepId)
    {
        var list = ChapterOptions(grade, subject);
        box.ItemsSource = list;
        var keep = keepId.Length == 0
            ? null
            : list.FirstOrDefault(x => string.Equals(x.Node.Id, keepId, StringComparison.OrdinalIgnoreCase));
        box.SelectedItem = keep ?? list[0];
    }

    /// <summary>表单里的年级 / 学科 + 章节下拉 → 写进课件的标签（章节带祖先链）。</summary>
    public static CoursewareTags Tags(string grade, string subject, ComboBox chapterBox)
    {
        var term = TeachingContext.Current.Term;
        if (chapterBox.SelectedItem is not ChapterPick { Node.Id.Length: > 0 } pick)
            return new CoursewareTags
            {
                Term = term, Grade = grade, Subject = subject,
                Textbook = TeachingCurriculum.PreferredTextbook(grade, subject),
            };

        var fromNode = CoursewareTags.FromNode(pick.Node, term);
        return new CoursewareTags
        {
            Term = term,
            Grade = grade.Length > 0 ? grade : fromNode.Grade,
            Subject = subject.Length > 0 ? subject : fromNode.Subject,
            Textbook = fromNode.Textbook,
            ChapterId = fromNode.ChapterId,
            ChapterName = fromNode.ChapterName,
            ChapterPath = fromNode.ChapterPath,
        };
    }

    // ══════════════════ 共享 ══════════════════

    public static void OpenShareMenu(Window owner, UIElement anchor, IReadOnlyList<CoursewareShareTarget> targets,
        CoursewareTags fallback, Action<string> status)
    {
        if (targets.Count == 0)
        {
            status("先在左边选资料");
            return;
        }

        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Top };
        menu.SetResourceReference(Control.BackgroundProperty, "Theme.Panel");
        menu.SetResourceReference(Control.ForegroundProperty, "Theme.TextPrimary");
        menu.SetResourceReference(Control.BorderBrushProperty, "Theme.Border");

        var hint = new MenuItem
        {
            Header = fallback.IsEmpty
                ? "提示：还没选年级 / 学科，共享到备课组前先在上方选好"
                : $"标签：{fallback.Summary}",
            IsEnabled = false,
            FontSize = 10.5,
        };
        hint.SetResourceReference(Control.ForegroundProperty, "Theme.TextMuted");
        menu.Items.Add(hint);
        menu.Items.Add(new Separator());
        foreach (var (scope, label) in new[]
                 {
                     ("group", "共享到备课组（同年级同科目）"),
                     ("grade", "共享到本年级"),
                     ("school", "共享到全校"),
                 })
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => status(await ShareAsync(targets, scope, fallback, status));
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    public static async Task<string> ShareAsync(IReadOnlyList<CoursewareShareTarget> targets, string scope,
        CoursewareTags fallback, Action<string> status)
    {
        int ok = 0, fail = 0;
        string firstError = "", scopeLabel = "";
        foreach (var target in targets)
        {
            var tags = target.Tags;
            // 资料自己没标签、但上方「这份资料属于」有：先补写 sidecar，再共享
            if (!tags.HasGradeSubject && fallback.HasGradeSubject)
            {
                CoursewareStore.ApplyTags(target.Path, fallback);
                tags = fallback;
            }
            if (scope == "group" && !tags.HasGradeSubject)
            {
                fail++;
                firstError = "先在上方「这份资料属于」里选年级 / 学科";
                continue;
            }
            if (scope == "grade" && tags.Grade.Length == 0)
            {
                fail++;
                firstError = "先在上方「这份资料属于」里选年级";
                continue;
            }

            status($"正在共享：{target.Title}");
            var (good, error, _, _, label) = await TeachingCloud.ShareAsync(target.Path, scope, tags);
            if (good) { ok++; scopeLabel = label; }
            else { fail++; if (firstError.Length == 0) firstError = error; }
        }

        return ok > 0
            ? $"已共享 {ok} 份到{scopeLabel}" + (fail > 0 ? $"，{fail} 份失败：{firstError}" : "（内容相同的会自动去重）")
            : "共享失败：" + (firstError.Length > 0 ? firstError : "未知错误");
    }

    // ══════════════════ 归类 / 改名 / 删除 ══════════════════

    public static async Task<string> ApplyTagsAsync(IReadOnlyList<CoursewareItem> items, CoursewareTags tags)
    {
        if (items.Count == 0) return "先在左边选资料";
        if (tags.IsEmpty) return "先在上方选年级 / 学科 / 章节";
        var (ok, failed) = await CoursewareStore.ApplyTagsAsync(items, tags);
        return $"已把 {ok} 份标成「{tags.Summary}」" + (failed > 0 ? $"，{failed} 份失败" : "");
    }

    public static async Task<(string Message, string Path)> RenameAsync(Window owner, IReadOnlyList<CoursewareItem> items)
    {
        if (items.Count != 1) return ("重命名一次只改一份；请只选一份。", "");
        var item = items[0];
        var name = TextPromptWindow.Ask(owner, "重命名", "新名称（不用写 .html）", item.Title,
            "改名会同步云端，避免下次同步又出现一份旧的");
        if (name is null) return ("", "");
        var (ok, error, path) = await CoursewareStore.RenameAsync(item, name);
        return (ok ? "已重命名为：" + Path.GetFileNameWithoutExtension(path) : "重命名失败：" + error, path);
    }

    public static async Task<string> DeleteAsync(Window owner, IReadOnlyList<CoursewareItem> items)
    {
        if (items.Count == 0) return "先在左边选资料";
        var what = items.Count == 1 ? $"「{items[0].Title}」" : $"选中的 {items.Count} 份资料";
        if (MessageBox.Show(owner,
                $"把{what}移到回收站？\n\n云端副本会一并删掉；本地可在「课件库 → 回收站…」里恢复。",
                "删除资料", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return "";

        int ok = 0;
        string firstError = "";
        foreach (var item in items)
        {
            var (good, error) = await CoursewareStore.TrashAsync(item);
            if (good) ok++;
            else if (firstError.Length == 0) firstError = error;
        }
        return $"已移到回收站 {ok} 份" + (firstError.Length > 0 ? "：" + firstError : "");
    }

    public static void ShowInFolder(CoursewareItem? item, Action<string> status)
    {
        var folder = item is null
            ? CoursewareStore.Root
            : Path.GetDirectoryName(item.Path) ?? CoursewareStore.Root;
        try { Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true }); }
        catch (Exception ex) { status("打开文件夹失败：" + ex.GetBaseException().Message); }
    }

    // ══════════════════ 窗口入口 ══════════════════

    public static void OpenLibrary(Window owner)
    {
        new CoursewareLibraryWindow(owner).ShowDialog();
    }

    public static void OpenSharedLibrary(Window owner)
    {
        new SharedLibraryWindow(owner).ShowDialog();
    }
}
