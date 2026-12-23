using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>
/// 评分标准管理窗口：维护一组可复用的评分标准（名称 + 阅卷要求 + 逐得分点清单）。
/// 得分点支持「粘贴文本自动解析」，也可导入/导出文件。
/// 可编辑「全局标准」（设置里的 <see cref="AppSettings.Rubrics"/>，供自动阅卷用），
/// 或「本卷标准」（某场考试这张试卷专属，随场次落盘）。
/// </summary>
public partial class RubricWindow : Window
{
    /// <summary>当前编辑的标准列表（全局或本卷）。</summary>
    private readonly IList<MarkingRubric> _rubrics;
    /// <summary>true = 编辑全局标准（决定「当前选中」是否写回 AppSettings.RubricId、是否至少保留一套）。</summary>
    private readonly bool _global;
    /// <summary>落盘回调（全局 = AppSettings.Save；本卷 = 保存场次）。</summary>
    private readonly Action _persist;
    /// <summary>当前正在编辑的标准。</summary>
    private MarkingRubric? _current;
    /// <summary>程序化改动界面（切换标准/新建）时抑制 TextChanged 的重复处理。</summary>
    private bool _loading;

    /// <summary>编辑全局标准（「自动阅卷」入口）。</summary>
    public RubricWindow(Window owner) : this(owner, AppSettings.Rubrics, true, AppSettings.Save, "评分标准管理") { }

    /// <summary>编辑某张试卷自己的标准集（「切割方案制作」入口）。</summary>
    public RubricWindow(Window owner, IList<MarkingRubric> rubrics, Action persist, string header = "本卷评分标准")
        : this(owner, rubrics, false, persist, header) { }

    private RubricWindow(Window owner, IList<MarkingRubric> rubrics, bool global, Action persist, string header)
    {
        InitializeComponent();
        Owner = owner;
        _rubrics = rubrics;
        _global = global;
        _persist = persist;
        Title = header;
        HeaderText.Text = header;
        RubricList.ItemsSource = _rubrics;
        var idx = _rubrics.Count > 0 ? 0 : -1;
        if (_global)
            for (var i = 0; i < _rubrics.Count; i++)
                if (_rubrics[i].Id == AppSettings.RubricId) { idx = i; break; }
        RubricList.SelectedIndex = idx;   // 触发 SelectionChanged → 载入编辑器
    }

    private void RubricList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (RubricList.SelectedItem is not MarkingRubric r) return;
        CommitCurrent();                 // 先保存上一套的编辑，切换不丢改动
        _current = r;
        if (_global) AppSettings.RubricId = r.Id;
        _persist();
        LoadEditor(r);
    }

    /// <summary>把编辑框内容写回当前标准并落盘（名称留空则兜底为"(未命名)"）。</summary>
    private void CommitCurrent()
    {
        if (_current is null) return;
        var name = RNameBox.Text.Trim();
        _current.Name = name.Length > 0 ? name : "(未命名)";
        _current.Requirements = RReqBox.Text.Trim();
        // 只在文本确实被改过时才重新解析：否则会把「导入参考答案时带出的题型等元数据」在未编辑时抹掉
        if (Normalize(RItemsBox.Text) != Normalize(RubricFormat.RenderItems(_current.Items)))
            _current.Items = RubricFormat.ParseItems(RItemsBox.Text);
        _persist();
        RubricList.Items.Refresh();      // 名称可能变了，刷新左侧列表文本
    }

    /// <summary>统一换行（WPF TextBox 用 \r\n，渲染用 \n），便于比较文本是否被改动。</summary>
    private static string Normalize(string s) => (s ?? "").Replace("\r\n", "\n");

    private void LoadEditor(MarkingRubric r)
    {
        _loading = true;
        RNameBox.Text = r.Name;
        RReqBox.Text = r.Requirements;
        RItemsBox.Text = RubricFormat.RenderItems(r.Items);
        _loading = false;
        UpdatePreview();
    }

    private void RItemsBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        UpdatePreview();
    }

    /// <summary>实时显示解析结果（得分点数与合计满分），让老师一眼确认录入无误。</summary>
    private void UpdatePreview()
    {
        var items = RubricFormat.ParseItems(RItemsBox.Text);
        if (items.Count == 0)
        {
            RPreview.Text = "尚未识别到得分点。每行示例：18(1) 4分 正确结果为 0；也可以把整段参考答案原文粘进来，点右边「AI 整理」让大模型拆成得分点。";
            return;
        }
        var total = items.Sum(i => i.Max);
        var zero = items.Count(i => i.Max <= 0);
        var msg = $"识别到 {items.Count} 个得分点，合计 {total} 分。";
        if (zero > 0) msg += $"（有 {zero} 个未填满分）";
        RPreview.Text = msg;
    }

    /// <summary>把「得分点」文本框里粘贴的整段参考答案原文交给大模型拆成得分点（规则解析认不出的自由格式）。</summary>
    private async void AiParseButton_Click(object sender, RoutedEventArgs e)
    {
        var text = (RItemsBox.Text ?? "").Trim();
        if (text.Length == 0)
        {
            StatusText.Text = "先把参考答案 / 评分标准文本粘贴到下面的得分点文本框里，再点「AI 整理」。";
            return;
        }
        var quick = RubricFormat.ParseItems(text);
        if (quick.Count > 0)
        {
            RPreview.Text = $"已经是可识别的得分点格式（{quick.Count} 个），无需 AI 整理。";
            return;
        }
        if (!AnswerKeyAi.IsAvailable)
        {
            StatusText.Text = "还没配置判分模型：先在「自动阅卷 → 管理模型…」加一个模型，再回来点 AI 整理。";
            return;
        }
        AiParseButton.IsEnabled = false;
        try
        {
            StatusText.Text = "正在用大模型把文本整理成得分点…";
            var ai = await AnswerKeyAi.ParseItemsAsync(text, RNameBox.Text.Trim(), CancellationToken.None);
            if (!ai.Ok || ai.Rubric is not { Items.Count: > 0 })
            {
                StatusText.Text = "AI 整理失败：" + ai.Error + "。可继续手工按「18(1) 4分 要点」每行一条录入。";
                return;
            }
            var items = ai.Rubric.Items;
            if (_current is not null)
            {
                _current.Items = items;
                if ((_current.Requirements ?? "").Trim().Length == 0 && ai.Rubric.Requirements.Trim().Length > 0)
                {
                    _current.Requirements = ai.Rubric.Requirements;
                    RReqBox.Text = ai.Rubric.Requirements;
                }
                _persist();
            }
            RItemsBox.Text = RubricFormat.RenderItems(items);
            UpdatePreview();
            StatusText.Text = $"已由大模型整理：{items.Count} 个得分点，合计 {_current?.TotalMax ?? items.Sum(i => i.Max)} 分。可直接在文本框核对 / 微调。"
                + (ai.Warnings.Count > 0 ? "\n请核对：\n· " + string.Join("\n· ", ai.Warnings.Take(10)) : "");
        }
        catch (Exception ex)
        {
            StatusText.Text = "AI 整理失败：" + ex.Message;
        }
        finally
        {
            AiParseButton.IsEnabled = true;
        }
    }

    private void NewButton_Click(object sender, RoutedEventArgs e)
    {
        CommitCurrent();
        var r = new MarkingRubric { Name = "新标准", Requirements = RubricFormat.DefaultRequirements };
        _rubrics.Add(r);
        SelectRubric(r);
        RNameBox.Focus();
        RNameBox.SelectAll();
        StatusText.Text = "已新建，请填名称与得分点。";
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        CommitCurrent();
        var r = new MarkingRubric
        {
            Name = _current.Name + " 副本",
            Requirements = _current.Requirements,
            Items = _current.Items.Select(i => new RubricItem { Label = i.Label, Max = i.Max, Points = i.Points, Kind = i.Kind }).ToList(),
        };
        _rubrics.Add(r);
        SelectRubric(r);
        StatusText.Text = "已复制。";
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        if (_global && _rubrics.Count <= 1)
        {
            StatusText.Text = "至少保留一套标准。";
            return;
        }
        if (MessageBox.Show(this, $"删除标准「{_current.Name}」？", "评分标准管理",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _rubrics.Remove(_current);
        _current = null;
        if (_rubrics.Count > 0)
        {
            SelectRubric(_rubrics[0]);
        }
        else
        {
            _loading = true;
            RubricList.SelectedIndex = -1;
            RNameBox.Text = "";
            RReqBox.Text = "";
            RItemsBox.Text = "";
            _loading = false;
            UpdatePreview();
        }
        StatusText.Text = "已删除。";
    }

    /// <summary>选中并载入一套标准（抑制重复处理，统一走这里）。</summary>
    private void SelectRubric(MarkingRubric r)
    {
        if (_global) AppSettings.RubricId = r.Id;
        _persist();
        RubricList.Items.Refresh();
        _loading = true;
        RubricList.SelectedItem = r;
        _loading = false;
        _current = r;
        LoadEditor(r);
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        CommitCurrent();
        StatusText.Text = $"已保存：{_current.Name}（{_current.Items.Count} 个得分点，合计 {_current.TotalMax} 分）";
    }

    /// <summary>
    /// 导入一套标准：支持 Word 参考答案（.docx）、文本 / Markdown / CSV，以及参考答案截图（png/jpg/bmp/webp）。
    /// 配了判分模型时一律先让大模型读（截图直接用识图模型读出题号 / 满分 / 得分点），
    /// 并用题号连续性 / 满分对账校验；没有模型或解析失败时才回退规则解析（截图没有回退）。
    /// </summary>
    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "参考答案（Word / 文本 / 截图）|*.docx;*.txt;*.md;*.csv;*.png;*.jpg;*.jpeg;*.bmp;*.webp"
                   + "|Word 参考答案 (*.docx)|*.docx|文本 / Markdown / CSV|*.txt;*.md;*.csv"
                   + "|截图 / 照片 (*.png;*.jpg;*.jpeg;*.bmp;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        string text = "";
        IReadOnlyDictionary<int, DocxReader.DocxImage> images = new Dictionary<int, DocxReader.DocxImage>();
        byte[]? shot = null;
        var shotMime = "";
        try
        {
            if (IsImageFile(dlg.FileName)) { shot = File.ReadAllBytes(dlg.FileName); shotMime = MimeOf(dlg.FileName); }
            else if (Path.GetExtension(dlg.FileName).Equals(".docx", StringComparison.OrdinalIgnoreCase))
            {
                var read = DocxReader.Read(dlg.FileName);
                text = read.Text;
                images = read.Images;
            }
            else text = File.ReadAllText(dlg.FileName);
        }
        catch (Exception ex) { StatusText.Text = "读取失败：" + ex.Message; return; }

        CommitCurrent();
        var notes = new List<string>();
        MarkingRubric? rubric = null;

        // ① 截图：只有大模型能读，没有回退
        if (shot is not null)
        {
            ShowShot(shot, shotMime);
            if (!AnswerKeyAi.IsAvailable)
            {
                StatusText.Text = "截图已经放好，但还没配置判分模型：先在「自动阅卷 → 管理模型…」加一个识图模型再导入。";
                return;
            }
            var slices = MakeSlices(shot, shotMime);
            StatusText.Text = slices.Count > 1
                ? $"正在分段用大模型读这张参考答案截图（共 {slices.Count} 段）…"
                : "正在用大模型读这张参考答案截图（题号 / 满分 / 得分点）…";
            var ai = await AnswerKeyAi.ParseImageSlicesAsync(slices,
                Path.GetFileNameWithoutExtension(dlg.FileName), CancellationToken.None);
            if (!ai.Ok || ai.Rubric is null)
            {
                StatusText.Text = "没从截图里读出得分点：" + ai.Error + "。可以换一张更清楚的截图，或改用 Word / 文本导入。";
                return;
            }
            var preview = ai.Summary
                          + (ai.Warnings.Count > 0 ? "\n\n请核对：\n· " + string.Join("\n· ", ai.Warnings.Take(10)) : "")
                          + "\n\n应用这份解析结果吗？应用后可在下方文本框继续修改。";
            if (MessageBox.Show(this, preview, "AI 读截图",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                StatusText.Text = "已取消，没有新增标准（截图留着，可以再试一次）。";
                return;
            }
            rubric = ai.Rubric;
            notes.Add(ai.Summary);
            notes.AddRange(ai.Warnings);
        }
        // ② 文本 / Word：大模型结构化（首选），失败才回退规则解析
        else if (AnswerKeyAi.IsAvailable)
        {
            StatusText.Text = "正在用大模型解析参考答案（表格/一行多题/题总分与小问分都能识别）…";
            var ai = await AnswerKeyAi.ParseAsync(text, Path.GetFileNameWithoutExtension(dlg.FileName), CancellationToken.None);
            if (ai.Ok && ai.Rubric is not null)
            {
                var preview = ai.Summary
                              + (ai.Warnings.Count > 0 ? "\n\n请核对：\n· " + string.Join("\n· ", ai.Warnings.Take(10)) : "")
                              + "\n\n应用这份解析结果吗？应用后可在下方文本框继续修改。";
                if (MessageBox.Show(this, preview, "AI 解析参考答案",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    StatusText.Text = "已取消应用 AI 解析结果，未改动现有标准。";
                    return;
                }
                rubric = ai.Rubric;
                notes.Add(ai.Summary);
                notes.AddRange(ai.Warnings);
            }
            else
            {
                notes.Add("AI 解析未完成（" + ai.Error + "），已改用基础解析，请重点核对题号与总分。");
            }
        }
        else
        {
            notes.Add("未配置判分模型，已用基础解析：遇到表格、一行多题等排版可能识别不全，请核对题号与总分。");
        }

        // ③ 规则解析（回退）：与旧版行为一致
        if (rubric is null)
        {
            var (req, items) = RubricFormat.Parse(text);
            if (req.Trim().Length == 0) req = RubricFormat.DefaultRequirements;
            if (items.Count == 0)
            {
                StatusText.Text = "没有从文件里识别到得分点。请确认每道题的得分点行以「题号 + 满分 + 要点」开头（如「18(1) 4分 正确结果为 0」），或在下方文本框手动录入。\n"
                                  + string.Join("\n", notes);
                return;
            }
            var name = RubricFormat.ParseName(text);
            if (name.Length == 0) name = Path.GetFileNameWithoutExtension(dlg.FileName);
            rubric = new MarkingRubric { Name = name, Requirements = req, Items = items };
        }

        // ④ 读不到文字的图片（老版公式的 WMF 图、直接贴的图）交给多模态模型转成文本
        var converted = await ConvertImageFormulasAsync(rubric.Items, images);

        _rubrics.Add(rubric);
        SelectRubric(rubric);
        var unread = rubric.Items.Count(i => DocxReader.HasUnread(i.Points));
        StatusText.Text = $"已导入「{rubric.Name}」：{rubric.Items.Count} 个得分点，合计 {rubric.TotalMax} 分。可对照预览微调。"
            + (notes.Count > 0 ? "\n" + string.Join("\n", notes) : "")
            + (converted > 0 ? $"\n其中 {converted} 处图片公式由大模型识别成文本，请核对。" : "")
            + (unread > 0
                ? $"\n注意：仍有 {unread} 题含未能识别的内容（已标为 〖?…〗），请打开核对并手工补一句。"
                : "");
    }

    // ==================== 参考答案截图：粘贴 / 拖入 / 选文件 ====================

    private static readonly string[] ImageExts = [".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif"];

    private static bool IsImageFile(string path) => ImageExts.Contains(Path.GetExtension(path).ToLowerInvariant());

    private static string MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => "image/jpeg",
    };

    /// <summary>截图太大就先缩到长边 2000px 再发（快、省 token）；失败按原图发，不影响识别。</summary>
    private static (byte[] Data, string Mime) ShrinkShot(byte[] data, string mime)
    {
        try
        {
            using var ms = new MemoryStream(data);
            var frame = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var longEdge = Math.Max(frame.PixelWidth, frame.PixelHeight);
            BitmapSource bmp = frame;
            if (longEdge > 2000)
            {
                var scale = 2000.0 / longEdge;
                bmp = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
            }
            if (bmp.Format != PixelFormats.Bgr24)
            {
                bmp = new FormatConvertedBitmap(bmp, PixelFormats.Bgr24, null, 0);
            }
            var enc = new JpegBitmapEncoder { QualityLevel = 88 };
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var outMs = new MemoryStream();
            enc.Save(outMs);
            return (outMs.ToArray(), "image/jpeg");
        }
        catch { return (data, mime); }
    }

    private byte[]? _shotData;
    private string _shotMime = "";
    private bool _shotBusy;

    private void ShowShot(byte[] data, string mime)
    {
        _shotData = data;
        _shotMime = mime;
        try
        {
            ShotImage.Source = BitmapFrame.Create(new MemoryStream(data), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
        catch { ShotImage.Source = null; /* 预览画不出来不影响识别 */ }
        ShotThumb.Visibility = Visibility.Visible;
        ShotRecognizeButton.Visibility = Visibility.Visible;
        ShotClearButton.Visibility = Visibility.Visible;
        ShotHint.Visibility = Visibility.Collapsed;
        ShotRecognizeButton.IsEnabled = true;
    }

    /// <summary>截好的图只放到框里，不调用模型；要不要识别由老师点「识别」决定（避免反复花 token）。</summary>
    private void LoadShot((byte[] Data, string Mime) shot) => ShowShot(shot.Data, shot.Mime);

    /// <summary>
    /// 长图按「宽 : 段高 ≈ 1 : 1.15」切成多段（重叠 8%），每段再缩到长边 2000px。
    /// 一张长截图整张缩下去字就糊了；分段读才看得清，跨段重复的题号在合并时去重。
    /// </summary>
    private static List<(byte[] Data, string Mime)> MakeSlices(byte[] data, string mime)
    {
        var single = new List<(byte[] Data, string Mime)> { (data, mime) };
        try
        {
            BitmapSource frame;
            using (var ms = new MemoryStream(data))
                frame = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var w = frame.PixelWidth;
            var h = frame.PixelHeight;
            if (w <= 0 || h <= 0 || h <= w * 1.8) return single;   // 不算长图：整张发

            var sliceH = (int)(w * 1.15);
            var overlap = Math.Max(40, (int)(sliceH * 0.08));
            var step = Math.Max(200, sliceH - overlap);
            var list = new List<(byte[] Data, string Mime)>();
            for (var y = 0; y < h; y += step)
            {
                var sh = Math.Min(sliceH, h - y);
                if (sh < 80) break;
                var crop = new CroppedBitmap(frame, new Int32Rect(0, y, w, sh));
                var enc = new JpegBitmapEncoder { QualityLevel = 88 };
                enc.Frames.Add(BitmapFrame.Create(crop));
                using var outMs = new MemoryStream();
                enc.Save(outMs);
                list.Add(ShrinkShot(outMs.ToArray(), "image/jpeg"));
            }
            return list.Count > 1 ? list : single;
        }
        catch { return single; }
    }

    private void ShotClearButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _shotData = null;
        _shotMime = "";
        ShotImage.Source = null;
        ShotThumb.Visibility = Visibility.Collapsed;
        ShotRecognizeButton.Visibility = Visibility.Collapsed;
        ShotClearButton.Visibility = Visibility.Collapsed;
        ShotHint.Visibility = Visibility.Visible;
        StatusText.Text = "已移除截图（已识别出的文字不动）。";
    }

    private void ShotZone_Click(object sender, MouseButtonEventArgs e)
    {
        if (_shotData is not null) { OpenShotPreview(); return; }   // 已经放过图：点一下看大图，不再识别
        if (!Clipboard.ContainsImage())
        {
            StatusText.Text = "剪贴板里没有图片：先截图（Win+Shift+S，或 Nova 的「截图」/ F1），再点这里按 Ctrl+V。";
            return;
        }
        var shot = ClipboardShot();
        if (shot is null) { StatusText.Text = "没读到剪贴板里的图片，换一张再试。"; return; }
        LoadShot(shot.Value);
        StatusText.Text = "截图已放好；点右边「识别」再让大模型读（不会自动调用模型）。";
    }

    /// <summary>
    /// 看大图：滚轮缩放、按住拖动、双击 1:1、Esc 关闭。
    /// 很长的参考答案截图也能一路往下拖，不用再靠缩略图猜。
    /// </summary>
    private void OpenShotPreview()
    {
        if (_shotData is null) return;
        BitmapSource bmp;
        try { bmp = BitmapFrame.Create(new MemoryStream(_shotData), BitmapCreateOptions.None, BitmapCacheOption.OnLoad); }
        catch { return; }

        var area = SystemParameters.WorkArea;
        var win = new Window
        {
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Background = Brushes.Black,
            ShowInTaskbar = false,
            Title = "看大图",
            Width = area.Width * 0.9,
            Height = area.Height * 0.9,
        };

        var img = new Image { Source = bmp, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var holder = new Grid { Background = Brushes.Black };
        holder.Children.Add(img);
        var sv = new ScrollViewer
        {
            Content = holder,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.Black,
            Padding = new Thickness(0),
        };

        // 初始缩放到「宽或高刚好放得下」，长图从顶部开始看
        var fit = Math.Min((win.Width - 40) / bmp.PixelWidth, (win.Height - 90) / bmp.PixelHeight);
        var z = fit < 1 ? fit : 1;
        void Apply() => img.LayoutTransform = new ScaleTransform(z, z);
        Apply();

        sv.PreviewMouseWheel += (_, e) =>
        {
            var old = z;
            z = Math.Clamp(z * (e.Delta > 0 ? 1.15 : 1 / 1.15), 0.1, 6);
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset / old * z);
            sv.ScrollToVerticalOffset(sv.VerticalOffset / old * z);
            Apply();
            e.Handled = true;
        };

        Point? start = null;
        double h0 = 0, v0 = 0;
        holder.MouseLeftButtonDown += (_, e) =>
        {
            start = e.GetPosition(sv);
            h0 = sv.HorizontalOffset;
            v0 = sv.VerticalOffset;
            holder.CaptureMouse();
        };
        holder.MouseMove += (_, e) =>
        {
            if (start is null) return;
            var p = e.GetPosition(sv);
            sv.ScrollToHorizontalOffset(h0 - (p.X - start.Value.X));
            sv.ScrollToVerticalOffset(v0 - (p.Y - start.Value.Y));
        };
        holder.MouseLeftButtonUp += (_, __) => { start = null; holder.ReleaseMouseCapture(); };
        sv.MouseDoubleClick += (_, __) => { z = Math.Abs(z - 1) < 0.01 ? fit : 1; Apply(); };

        var bar = new DockPanel { Height = 34, Background = Brushes.Black };
        var close = new Button { Content = "关闭", Width = 76, Margin = new Thickness(0, 0, 8, 0) };
        close.Click += (_, __) => win.Close();
        DockPanel.SetDock(close, Dock.Right);
        bar.Children.Add(close);
        bar.Children.Add(new TextBlock
        {
            Text = "滚轮缩放 · 按住拖动 · 双击 1:1 · Esc 关闭",
            Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0), FontSize = 12,
        });

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(sv);
        win.Content = root;
        win.KeyDown += (_, k) => { if (k.Key == Key.Escape) win.Close(); };
        win.ShowDialog();
    }

    private void ShotRecognizeButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;   // 别再冒泡到截图框（那里是"看大图"）
        if (_shotBusy) { StatusText.Text = "上一张还在识别，稍等一下…"; return; }
        if (_shotData is null) { StatusText.Text = "先贴一张截图（Ctrl+V 或拖进来）。"; return; }
        if (_current is null) { StatusText.Text = "先新建或选中一套标准，再识别。"; return; }
        _ = RecognizeShotAsync(_shotData, _shotMime);
    }

    private void ShotZone_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        var file = files.FirstOrDefault(IsImageFile);
        if (file is null) { StatusText.Text = "拖进来的不是图片：支持 PNG / JPG / BMP / WEBP。"; return; }
        try
        {
            LoadShot((File.ReadAllBytes(file), MimeOf(file)));
            StatusText.Text = "截图已放好；点右边「识别」再让大模型读（不会自动调用模型）。";
        }
        catch (Exception ex) { StatusText.Text = "读取图片失败：" + ex.Message; }
    }

    /// <summary>窗口级 Ctrl+V：剪贴板里是图片（且不是从 Word 复制的图文）就先放进截图框，等老师点「识别」。</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (!Clipboard.ContainsImage() || Clipboard.ContainsText()) return;
        var shot = ClipboardShot();
        if (shot is null) return;
        e.Handled = true;
        LoadShot(shot.Value);
        StatusText.Text = "截图已放好；点右边「识别」再让大模型读（不会自动调用模型）。";
    }

    private static (byte[] Data, string Mime)? ClipboardShot()
    {
        var img = Clipboard.GetImage();
        if (img is null) return null;
        try
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(img));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return (ms.ToArray(), "image/png");
        }
        catch { return null; }
    }

    /// <summary>点「识别」后：把截图交给大模型读成得分点，写回当前标准；先让人确认，绝不静默覆盖。</summary>
    private async Task RecognizeShotAsync(byte[] data, string mime)
    {
        if (!AnswerKeyAi.IsAvailable)
        {
            StatusText.Text = "截图已经放好，但还没配置判分模型：先在「自动阅卷 → 管理模型…」加一个识图模型。";
            return;
        }
        if (_current is null) { StatusText.Text = "先新建或选中一套标准，再识别。"; return; }
        _shotBusy = true;
        ShotRecognizeButton.IsEnabled = false;
        try
        {
            var slices = MakeSlices(data, mime);
            if (slices.Count > 1)
            {
                var ask = MessageBox.Show(this,
                    $"这张截图很长（会分 {slices.Count} 段读）。整张缩成一张会看不清，分段更准，但要多调用 {slices.Count} 次模型。\n\n分段识别吗？（选「否」就整张一次读完）",
                    "长截图", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (ask == MessageBoxResult.Cancel) return;
                if (ask == MessageBoxResult.No) slices = new List<(byte[] Data, string Mime)> { (data, mime) };
            }
            StatusText.Text = slices.Count > 1
                ? $"正在分段用大模型读取（共 {slices.Count} 段）…"
                : "正在用大模型读这张截图（题号 / 满分 / 得分点）…";
            var r = await AnswerKeyAi.ParseImageSlicesAsync(slices, RNameBox.Text.Trim(), CancellationToken.None);
            if (!r.Ok || r.Rubric is null)
            {
                StatusText.Text = "没读出来：" + r.Error + "；可以换一张更清楚的截图再点「识别」。";
                return;
            }
            var after = r.Rubric.Items;
            var hasOld = RItemsBox.Text.Trim().Length > 0;
            var msg = r.Summary
                      + (r.Warnings.Count > 0 ? "\n\n请核对：\n· " + string.Join("\n· ", r.Warnings.Take(10)) : "")
                      + (hasOld ? "\n\n现在的得分点会整段替换成截图读出来的内容。" : "")
                      + "\n\n应用吗？";
            if (MessageBox.Show(this, msg, "从截图读得分点",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                StatusText.Text = "已取消，得分点未改动（截图留着，方便重试）。";
                return;
            }
            CommitCurrent();
            _loading = true;
            RItemsBox.Text = RubricFormat.RenderItems(after);
            if (RNameBox.Text.Trim().Length == 0) RNameBox.Text = r.Rubric.Name;
            _loading = false;
            _current.Items = after;
            _current.Name = RNameBox.Text.Trim().Length > 0 ? RNameBox.Text.Trim() : _current.Name;
            _persist();
            RubricList.Items.Refresh();
            UpdatePreview();
            StatusText.Text = $"已从截图读出 {after.Count} 个得分点，合计 {after.Sum(i => i.Max)} 分，请核对后点「保存」。";
        }
        catch (Exception ex) { StatusText.Text = "读图失败：" + ex.Message; }
        finally
        {
            _shotBusy = false;
            ShotRecognizeButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 把参考答案里「读不到文字」的图片交给多模态模型转成一行纯文本，写回该题的得分点。
    /// 没配模型或识别失败时保留 <see cref="DocxReader.ImageMarker"/> 占位，由老师手工补——绝不静默判错。
    /// 返回成功识别的处数。
    /// </summary>
    private async Task<int> ConvertImageFormulasAsync(
        List<RubricItem> items, IReadOnlyDictionary<int, DocxReader.DocxImage> images)
    {
        var indexes = items.SelectMany(i => DocxReader.ReferencedImageIndexes(i.Points))
            .Distinct().OrderBy(n => n).ToList();
        if (indexes.Count == 0) return 0;

        var endpoint = AppSettings.LlmEndpoints.FirstOrDefault(x => x.Id == AppSettings.LlmMarkingEndpointId);
        var model = (endpoint?.Model ?? "").Trim();
        if (model.Length == 0) model = AppSettings.LlmMarkingModel.Trim();
        if (model.Length == 0)
        {
            StatusText.Text = $"有 {indexes.Count} 处图片公式待识别，但还没配置判分模型，已保留 〖?图N〗 占位，请手工录入。";
            return 0;
        }

        var done = 0;
        for (var k = 0; k < indexes.Count; k++)
        {
            if (!images.TryGetValue(indexes[k], out var img)) continue;
            StatusText.Text = $"正在用大模型识别图片公式…（{k + 1}/{indexes.Count}）";
            var (text, _) = await LlmClient.ChatWithImageAsync(
                ImageToTextPrompt, img.Mime, Convert.ToBase64String(img.Data),
                model, CancellationToken.None, endpoint);
            if (string.IsNullOrWhiteSpace(text)) continue;
            var oneLine = string.Join(" ", text.Trim().Trim('`')
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
            if (oneLine.Length == 0) continue;
            foreach (var it in items)
                it.Points = DocxReader.ReplaceImageMarker(it.Points, indexes[k], oneLine);
            done++;
        }
        return done;
    }

    private const string ImageToTextPrompt =
        "这是一个参考答案里的公式截图。请把它转写成一行纯文本：分式用 a/b，上标用 a^b，下标用 a_b，根号用 √(x)。"
        + "只输出内容本身，不要解释、不要 markdown 代码块。";

    /// <summary>把当前标准导出为可读的 Markdown/文本（再导入即可还原）。</summary>
    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        CommitCurrent();
        var dlg = new SaveFileDialog
        {
            Filter = "Markdown 文本|*.md|纯文本|*.txt",
            FileName = SafeName(_current.Name) + ".md",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var text = "# 名称：" + _current.Name + Environment.NewLine + RubricFormat.Render(_current);
            File.WriteAllText(dlg.FileName, text, new UTF8Encoding(true)); // 带 BOM，记事本打开不乱码
            StatusText.Text = "已导出：" + dlg.FileName;
        }
        catch (Exception ex) { StatusText.Text = "导出失败：" + ex.Message; }
    }

    private static string SafeName(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Trim().Length > 0 ? s : "评分标准";
    }

    /// <summary>填入一段示例得分点（照格式改成自己的题号/满分/要点即可），解决「不知道怎么输入」。</summary>
    private void SampleButton_Click(object sender, RoutedEventArgs e)
    {
        if (RItemsBox.Text.Trim().Length > 0 &&
            MessageBox.Show(this, "用示例替换当前得分点内容？", "评分标准管理",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        RItemsBox.Text = RubricFormat.RenderItems(MarkingRubric.BuiltinDefault().Items);
        StatusText.Text = "已填入示例：把题号、满分、要点改成你的即可（每行一个得分点）。";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        CommitCurrent();
        Close();
    }
}
