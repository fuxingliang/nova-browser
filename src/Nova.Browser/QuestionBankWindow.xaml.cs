using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>
/// 校本题库：本地录入 / 筛选 / 编辑题目，按难度分层导出 A4 练习单。
/// 数据存 文档\Nova讲题课件\题库.json，后续作业与组卷模块共用。
/// </summary>
public partial class QuestionBankWindow : Window
{
    private sealed class VisionChoice
    {
        public string Label { get; init; } = "";
        public string BaseUrl { get; init; } = "";
        public string Model { get; init; } = "";
        public override string ToString() => Label;
    }

    private List<BankQuestion> _all = [];
    private BankQuestion? _current;
    private bool _loading;

    public QuestionBankWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        _all = QuestionBankStore.Load();
        BuildVisionChoices();
        RefreshList();
        NewQuestion();
    }

    private void BuildVisionChoices()
    {
        var choices = new List<VisionChoice>
        {
            new() { Label = $"Nova 默认模型（{AppSettings.LlmModel}）", BaseUrl = AppSettings.LlmBaseUrl, Model = AppSettings.LlmModel },
        };

        foreach (var ep in AppSettings.LlmEndpoints)
        {
            if (string.IsNullOrWhiteSpace(ep.BaseUrl)) continue;
            if (string.Equals(ep.BaseUrl.TrimEnd('/'), AppSettings.LlmBaseUrl.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase))
                continue;

            var model = ep.Model;
            if (string.IsNullOrWhiteSpace(model))
                AppSettings.LlmModelByBase.TryGetValue(AppSettings.LlmServiceKey(ep.BaseUrl), out model);
            choices.Add(new VisionChoice { Label = ep.Display, BaseUrl = ep.BaseUrl, Model = model ?? "" });
        }

        VisionChoiceBox.ItemsSource = choices;
        VisionChoiceBox.SelectedIndex =
            AppSettings.LlmBaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            && choices.Count > 1 ? 1 : 0;
        SyncVisionModel();
        VisionChoiceBox.SelectionChanged += (_, _) => SyncVisionModel();
    }

    private void SyncVisionModel()
    {
        if (VisionChoiceBox.SelectedItem is not VisionChoice choice) return;
        var model = choice.Model;
        if (model.Length == 0 &&
            choice.BaseUrl.Contains("bigmodel.cn", StringComparison.OrdinalIgnoreCase))
            model = "glm-4.5v";
        VisionModelBox.Text = model;
    }

    // ==================== 图片识别 ====================

    private async void ImageButton_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "选择一张题目图片…";
        var dialog = new OpenFileDialog
        {
            Title = "选择题目图片",
            Filter = "图片 (*.jpg;*.jpeg;*.png;*.webp)|*.jpg;*.jpeg;*.png;*.webp|所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true)
        {
            StatusText.Text = "已取消选择图片。";
            return;
        }

        if (VisionChoiceBox.SelectedItem is not VisionChoice choice)
        {
            StatusText.Text = "没有可用的识别端点：请先在 Nova 设置里添加模型。";
            return;
        }

        var model = VisionModelBox.Text.Trim();
        if (model.Length == 0 &&
            choice.BaseUrl.Contains("bigmodel.cn", StringComparison.OrdinalIgnoreCase))
            model = "glm-4.5v";
        if (model.Length == 0)
        {
            StatusText.Text = "该端点没有视觉模型名，请展开「识别模型（高级）」填写，例如 glm-4.5v。";
            return;
        }

        ImageButton.IsEnabled = false;
        StatusText.Text = "正在识别图片中的题目…（约 10–40 秒）";
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var (mime, base64) = ImagePrep.Load(dialog.FileName);
            var endpoint = new LlmEndpoint { Name = choice.Label, BaseUrl = choice.BaseUrl, Model = model };
            string? text = null;
            var error = "";
            for (var attempt = 0; attempt < 3; attempt++)
            {
                (text, error) = await LlmClient.ChatWithImageAsync(
                    BuildVisionPrompt(), mime, base64, model, cts.Token, endpoint);
                if (text is not null) break;
                if (error.Contains("429", StringComparison.Ordinal))
                    await Task.Delay(4000 * (attempt + 1), cts.Token);
                else
                    break;
            }

            if (text is null)
            {
                StatusText.Text = "识别失败：" + (error.Length > 0 ? error : "模型没有返回内容。");
                return;
            }

            var json = LlmJson.Extract(text);
            if (json is null)
            {
                StatusText.Text = "模型返回的内容无法解析为题目，可换一张更清晰的图片重试。";
                return;
            }

            using var doc = JsonDocument.Parse(json);
            FillFromJson(doc.RootElement);
            StatusText.Text = "已识别并填入表单，请核对题干、答案和难度后点“保存题目”。";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "识别超时。可以换一张更小的图片或稍后重试。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "识别失败：" + ex.GetBaseException().Message;
        }
        finally
        {
            ImageButton.IsEnabled = true;
        }
    }

    private static string BuildVisionPrompt() => """
        你是初中老师的题库录入助手。图片是一道题，可能带有手写解答或答案。
        请识别后输出一个 JSON 对象（不要 Markdown、不要解释）：
        {
          "grade": "年级，如八年级；无法判断就留空",
          "subject": "学科，如数学",
          "topic": "知识点，如一元一次方程的移项",
          "type": "解答题/计算题/填空题/选择题/证明题/应用题",
          "difficulty": 1,
          "question": "完整题干",
          "answer": "标准答案；图片里没有就留空",
          "analysis": "简要解析，可留空"
        }

        要求：
        - difficulty：1 基础、2 提高、3 拓展；
        - 数学式子写成 x^2、(x+1)/2，不要用 LaTeX；
        - 题干要完整抄录，不要只写“如图”；
        - 只输出 JSON。
        """;

    private void FillFromJson(JsonElement root)
    {
        string S(params string[] names)
        {
            foreach (var name in names)
                if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString() ?? "";
            return "";
        }

        var grade = S("grade");
        if (grade.Length > 0) GradeBox.Text = grade;
        var subject = S("subject");
        if (subject.Length > 0) SelectCombo(EditSubjectBox, subject);
        TopicBox.Text = S("topic");
        var type = S("type");
        if (type.Length > 0) SelectCombo(TypeBox, type);
        QuestionTextBox.Text = S("question", "q");
        AnswerBox.Text = S("answer");
        AnalysisBox.Text = S("analysis");

        var difficulty = 1;
        if (root.TryGetProperty("difficulty", out var d) && d.TryGetInt32(out var value))
            difficulty = value;
        EditDifficultyBox.SelectedIndex = Math.Clamp(difficulty, 1, 3) - 1;
    }

    // ==================== 编辑 ====================

    private void RefreshList(string? selectId = null)
    {
        var subject = ComboText(SubjectBox);
        // 筛选框：0 = 全部；编辑器：0 = 基础，需要 +1
        var difficulty = DifficultyBox.SelectedIndex;
        var query = SearchBox.Text.Trim();

        var filtered = _all.Where(q =>
                (subject == "全部学科" || q.Subject == subject) &&
                (difficulty == 0 || q.Difficulty == difficulty) &&
                (query.Length == 0 ||
                 q.Q.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 q.Topic.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(q => q.CreatedAt)
            .ToList();

        QuestionList.ItemsSource = filtered;
        CountText.Text = filtered.Count == _all.Count
            ? $"{_all.Count} 题"
            : $"{filtered.Count} / {_all.Count} 题";

        if (selectId is { Length: > 0 })
        {
            var target = filtered.FirstOrDefault(q => q.Id == selectId);
            if (target is not null) QuestionList.SelectedItem = target;
        }
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (QuestionList is null) return;
        RefreshList();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (QuestionList is null) return;
        RefreshList();
    }

    private void QuestionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || QuestionList.SelectedItem is not BankQuestion item) return;
        _current = item;
        LoadEditor(item);
        StatusText.Text = $"正在编辑：{item.Topic}";
    }

    private void LoadEditor(BankQuestion q)
    {
        _loading = true;
        GradeBox.Text = q.Grade;
        SelectCombo(EditSubjectBox, q.Subject);
        SelectCombo(EditDifficultyBox, q.DifficultyLabel);
        TopicBox.Text = q.Topic;
        SelectCombo(TypeBox, q.Type);
        QuestionTextBox.Text = q.Q;
        AnswerBox.Text = q.Answer;
        AnalysisBox.Text = q.Analysis;
        _loading = false;
    }

    private void NewButton_Click(object sender, RoutedEventArgs e) => NewQuestion();

    private void NewQuestion()
    {
        _loading = true;
        _current = null;
        QuestionList.SelectedItem = null;
        TopicBox.Text = "";
        QuestionTextBox.Text = "";
        AnswerBox.Text = "";
        AnalysisBox.Text = "";
        _loading = false;
        QuestionTextBox.Focus();
        StatusText.Text = "新题目：填好题目与答案后点“保存题目”。";
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var text = QuestionTextBox.Text.Trim();
        if (text.Length == 0)
        {
            StatusText.Text = "题目不能为空。";
            QuestionTextBox.Focus();
            return;
        }

        var question = _current ?? new BankQuestion();
        question.Grade = GradeBox.Text.Trim();
        question.Subject = ComboText(EditSubjectBox);
        question.Topic = TopicBox.Text.Trim();
        question.Type = ComboText(TypeBox);
        question.Difficulty = DifficultyIndex(EditDifficultyBox) is var d && d > 0 ? d : 1;
        question.Q = text;
        question.Answer = AnswerBox.Text.Trim();
        question.Analysis = AnalysisBox.Text.Trim();

        if (_current is null)
        {
            _all.Add(question);
            _current = question;
        }

        var ok = QuestionBankStore.Save(_all);
        RefreshList(question.Id);
        StatusText.Text = ok
            ? $"已保存：{question.Topic}（题库共 {_all.Count} 题）。"
            : "写入题库失败：请检查本机数据目录权限；本次修改只保留在窗口内。";
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            StatusText.Text = "先在左边选一道题。";
            return;
        }
        if (MessageBox.Show(this, "删除这道题？", "校本题库",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        _all.RemoveAll(q => q.Id == _current.Id);
        var ok = QuestionBankStore.Save(_all);
        NewQuestion();
        RefreshList();
        StatusText.Text = ok ? "已删除。" : "已从当前列表移除，但写回题库失败：请检查目录权限。";
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e) => Export(withHomework: false);

    private void ExportHomeworkButton_Click(object sender, RoutedEventArgs e) => Export(withHomework: true);

    private void Export(bool withHomework)
    {
        if (QuestionList.ItemsSource is not IEnumerable<BankQuestion> view)
        {
            StatusText.Text = "没有可导出的题目。";
            return;
        }
        var items = view.ToList();
        if (items.Count == 0)
        {
            StatusText.Text = "当前筛选没有题目，先换筛选条件或录入题目。";
            return;
        }

        var sheet = new Worksheet
        {
            Title = $"题库练习单 · {DateTime.Now:MM-dd}",
            Grade = items.GroupBy(q => q.Grade).OrderByDescending(g => g.Count()).First().Key,
            Subject = items.GroupBy(q => q.Subject).OrderByDescending(g => g.Count()).First().Key,
            Topic = items.GroupBy(q => q.Topic).OrderByDescending(g => g.Count()).First().Key,
            Instructions = "先独立完成，再对照参考答案订正。",
            Basic = ToQuestions(items, 1),
            Improve = ToQuestions(items, 2),
            Challenge = ToQuestions(items, 3),
            WithAnswers = true,
            WithAnalysis = true,
        };

        var folder = Path.Combine(AppSettings.GetLessonFolder(), "练习单");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"题库导出-{DateTime.Now:yyyyMMdd-HHmmss}.html");
        try
        {
            File.WriteAllText(path, TeachingDocHtml.BuildWorksheet(sheet), new UTF8Encoding(false));
            SaveSidecar(path, sheet);
            StatusText.Text = $"已导出 {items.Count} 题：{Path.GetFileName(path)}";
            if (withHomework)
                new HomeworkWindow(Owner, path, sheet.Title, sheet.Subject).Show();
            else
                Preview(path);
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.GetBaseException().Message;
        }
    }

    private static List<WorksheetQuestion> ToQuestions(List<BankQuestion> items, int difficulty) =>
        items.Where(q => q.Difficulty == difficulty)
            .Select(q => new WorksheetQuestion
            {
                Q = q.Q, Answer = q.Answer, Analysis = q.Analysis, Tip = "",
            })
            .ToList();

    private static void SaveSidecar(string path, Worksheet sheet)
    {
        TeachingContext.WriteSidecar(path, new
        {
            kind = "worksheet",
            title = sheet.Title,
            grade = sheet.Grade,
            subject = sheet.Subject,
            basic = sheet.Basic.Count,
            improve = sheet.Improve.Count,
            challenge = sheet.Challenge.Count,
            withAnswers = true,
            withAnalysis = true,
            createdAt = DateTime.Now.ToString("o"),
            html = Path.GetFileName(path),
        }, "worksheet");
    }

    private void Preview(string path)
    {
        try
        {
            if (Owner is MainWindow main) main.OpenUrlInNewTab(new Uri(path).AbsoluteUri);
            else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开失败：" + ex.Message;
        }
    }

    private static string ComboText(ComboBox box) =>
        box.SelectedItem is ComboBoxItem item ? item.Content?.ToString() ?? "" : "";

    private static int DifficultyIndex(ComboBox box) => box.SelectedIndex switch
    {
        1 => 2,
        2 => 3,
        _ => 1,
    };

    private static void SelectCombo(ComboBox box, string text)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if ((item.Content?.ToString() ?? "") == text)
            {
                box.SelectedItem = item;
                return;
            }
        }
        box.SelectedIndex = 0;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
