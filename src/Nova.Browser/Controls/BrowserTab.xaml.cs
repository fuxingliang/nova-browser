using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using WinFormsWebView2 = Microsoft.Web.WebView2.WinForms.WebView2;

namespace Nova.Browser.Controls;

/// <summary>
/// 一个浏览器标签页：内部持有一个 WebView2 实例，负责渲染网页。
/// 每个标签页 = 一个独立渲染进程（由 WebView2 管理），互不拖累。
/// </summary>
public partial class BrowserTab : UserControl, INotifyPropertyChanged, IDisposable
{
    private bool _isSelected;
    private string _title = "新标签页";

    public event PropertyChangedEventHandler? PropertyChanged;

    // 向主窗口广播标签页状态变化
    public event EventHandler<string>? TitleChanged;
    public event EventHandler<string>? UrlChanged;
    public event EventHandler<bool>? LoadingChanged;
    public event EventHandler? NavigationStateChanged;
    /// <summary>网页请求新窗口（target=_blank / window.open）时触发，由主窗口开新标签页。
    /// Activate=false 表示后台打开（不抢焦点）；超拽等主动操作传 true 前台打开。</summary>
    public event EventHandler<(string Url, bool Activate)>? NewWindowRequested;
    /// <summary>鼠标手势识别完成时触发，参数是动作名（back/forward/reload/stop/close/newtab）。</summary>
    public event EventHandler<string>? GestureCommand;

    /// <summary>浏览器进程 / 渲染进程崩溃时触发。浏览器进程崩溃后内核 getter 会抛异常，
    /// 所有访问点都走 TryCore() 安全短路，程序本身不会死；这里仅用于 UI 提示与自动恢复。</summary>
    public event EventHandler? RenderProcessCrashed;

    /// <summary>页面查找会话状态变化（匹配总数 / 当前匹配序号），供外壳更新自绘查找栏计数。</summary>
    public event EventHandler<(int Count, int Index)>? FindStateChanged;

    /// <summary>浏览器状态栏文本变化（链接悬停预览 URL / 等待资源等），供外壳底部状态栏显示。</summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>发生一次全新导航（非后退/前进/锚点）时触发，供外壳记录浏览历史。</summary>
    public event EventHandler<(string Url, string Title)>? PageVisited;

    /// <summary>标签音频状态变化（是否在播放 / 是否静音），供外壳标签栏显示/更新喇叭图标。</summary>
    public event EventHandler<(bool Playing, bool Muted)>? AudioStateChanged;

    public int TabId { get; set; }

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public string Title
    {
        get => _title;
        private set { _title = value; OnPropertyChanged(); }
    }

    public string Url { get; private set; } = "";

    /// <summary>
    /// 会话恢复的懒加载地址：标签先以占位标题显示、不加载网页，
    /// 点击（选中）该标签时才真正导航。置 null 表示无待加载地址。
    /// </summary>
    public string? PendingUrl { get; set; }

    /// <summary>WebView2 控件实例（WinForms 版，HWND 托管于 XAML 的 WindowsFormsHost）。</summary>
    private WinFormsWebView2 WebView { get; } = new();

    /// <summary>独立板书页是否已挂上「课堂工具本轮名单」事件（避免重复订阅）。</summary>
    private bool _boardRoundHooked;
    private BoardPhoneWindow? _boardPhoto;   // 板书页的手机拍照会话（二维码画在页面右下角，不另开窗口）

    // 自维护的浏览历史（SDK 未开放 CoreWebView2.History，按 SourceChanged 自己记录）
    private readonly List<(string Url, string Title)> _history = [];
    private int _historyIndex = -1;
    private bool _restoredHistory; // 是否经 RestoreHistory 注入过历史（恢复标签）：后退走重载，避免 BFCache 半加载快照白屏

    public IReadOnlyList<(string Url, string Title)> BackHistory
        => _historyIndex <= 0 ? Array.Empty<(string, string)>() : _history.GetRange(0, _historyIndex);

    public IReadOnlyList<(string Url, string Title)> ForwardHistory
        => _historyIndex >= _history.Count - 1
            ? Array.Empty<(string, string)>()
            : _history.GetRange(_historyIndex + 1, _history.Count - _historyIndex - 1);

    /// <summary>关闭标签时缓存用：完整后退链 + 当前页（最旧→最新，含当前页）。
    /// 懒标签（还没导航）返回待导航地址；恢复时据此重建后退历史。</summary>
    public IReadOnlyList<string> HistoryUrls
    {
        get
        {
            if (_history.Count == 0)
                return string.IsNullOrEmpty(PendingUrl) ? Array.Empty<string>() : [PendingUrl];
            var end = _historyIndex < 0 ? _history.Count : _historyIndex + 1;
            return _history.Take(end).Select(x => x.Url).ToList();
        }
    }

    /// <summary>
    /// 恢复关闭标签时注入完整浏览历史（最旧→最新，含当前页）。
    /// 后退/前进由自维护历史驱动（Navigate 到相邻 URL 重新加载，等价"地址栏换 URL + 重新加载"），
    /// 无需重建内核历史栈：恢复瞬间完成、后退内容完整（不走内核 BFCache 半加载快照）。
    /// </summary>
    public void RestoreHistory(IReadOnlyList<string> urls)
    {
        var list = urls.Where(u => !string.IsNullOrEmpty(u)).ToList();
        if (list.Count == 0) return;
        _history.Clear();
        foreach (var u in list) _history.Add((u, ""));
        _historyIndex = _history.Count - 1;
        _restoredHistory = true; // 恢复标签：后退走重载（不依赖内核历史，杜绝半加载快照白屏）
        NavigationStateChanged?.Invoke(this, EventArgs.Empty); // 刷新后退/前进按钮状态
    }

    /// <summary>可否后退：自维护历史里有前一项（不依赖内核历史栈，恢复标签后立即可用）。</summary>
    public bool CanGoBack => _historyIndex > 0;

    /// <summary>可否前进：自维护历史里有后一项。</summary>
    public bool CanGoForward => _historyIndex >= 0 && _historyIndex < _history.Count - 1;
    public bool IsLoading { get; private set; }

    // ===== 标签静音（喇叭图标） =====

    private bool _audioPlaying; // 页面当前是否有视频/音频在播放（页面 JS 事件上报）
    private bool _passwordPromptOpen; // 保存密码弹窗防重入（连续提交不重复弹）

    /// <summary>当前是否播放音频（事件驱动上报，非轮询）。</summary>
    public bool IsAudioPlaying => _audioPlaying;

    /// <summary>当前是否静音。</summary>
    public bool IsMuted => TryCore()?.IsMuted ?? false;

    /// <summary>切换静音（喇叭图标点击 / 标签右键菜单）。</summary>
    public void ToggleMute()
    {
        var core = TryCore();
        if (core == null) return;
        core.IsMuted = !core.IsMuted;
        AudioStateChanged?.Invoke(this, (_audioPlaying, core.IsMuted));
    }

    // ===== 页面缩放（Ctrl±/0、地址栏百分比） =====

    /// <summary>缩放比例变化（用户操作 / 站点记忆套用），供外壳更新地址栏百分比显示。</summary>
    public event EventHandler<double>? ZoomChanged;

    /// <summary>当前缩放比例（内核不可用时按 1.0；API 在 WinForms 控件上，等价于内核 Controller.ZoomFactor）。</summary>
    public double ZoomFactor
    {
        get
        {
            try { return WebView.ZoomFactor; }
            catch { return 1.0; }
        }
    }

    /// <summary>放大 / 缩小 / 重置（每次 ±10%，Chrome 手感）。</summary>
    public void ZoomIn() => SetZoom(ZoomFactor * 1.1);
    public void ZoomOut() => SetZoom(ZoomFactor / 1.1);
    public void ResetZoom() => SetZoom(1.0);

    /// <summary>设置缩放比例（钳制 25%~500%），并广播变化供外壳显示/记忆。</summary>
    public void SetZoom(double factor)
    {
        if (TryCore() == null) return; // 内核不可用直接短路（控件属性访问依赖内核）
        try
        {
            WebView.ZoomFactor = Math.Clamp(factor, 0.25, 5.0);
            ZoomChanged?.Invoke(this, WebView.ZoomFactor);
        }
        catch { /* 缩放不可用则忽略 */ }
    }

    /// <summary>导航完成后按"站点缩放记忆"套用（仅 http/https 有 host）。</summary>
    public void ApplySiteZoomIfNeeded()
    {
        var core = TryCore();
        if (core == null) return;
        var host = HostOf(core.Source);
        if (host == null) return;
        if (AppSettings.SiteZooms.TryGetValue(host, out var z) && Math.Abs(z - 1.0) > 0.001)
        {
            try
            {
                WebView.ZoomFactor = Math.Clamp(z, 0.25, 5.0);
                ZoomChanged?.Invoke(this, WebView.ZoomFactor);
            }
            catch { /* 缩放不可用则忽略 */ }
        }
    }

    /// <summary>站点缩放记忆用的 host 键：http/https 返回域名；
    /// 本地 NTP 新标签页用固定键 "nova-ntp"（用户对 NTP 的缩放也记忆）；
    /// 其余协议（阅读页等）返回 null，不参与站点缩放记忆。</summary>
    private static string? HostOf(string url)
    {
        try
        {
            var u = new Uri(url);
            if (u.Scheme is "http" or "https") return u.Host;
            if (u.Scheme == "file" && string.Equals(
                    Path.GetFileName(u.LocalPath), "ntp.html", StringComparison.OrdinalIgnoreCase))
                return "nova-ntp";
            return null;
        }
        catch { return null; }
    }

    // ===== 密码管理器（登录检测 / 自动填充） =====

    /// <summary>
    /// 登录表单监听脚本：表单提交时若含密码框且用户名/密码已填，postMessage 上报
    /// {kind:'nova-password', username, password} 供外壳弹"保存密码"。
    /// 用户名字段优先按 name/id 特征（user/login/email/account/name），兜底取密码框前的文本输入。
    /// </summary>
    private const string PasswordWatchScript = """
        (function () {
          if (window.__novaPwdWatch) return;
          window.__novaPwdWatch = true;
          function findUser(f) {
            var inputs = f.querySelectorAll('input');
            var firstText = null;
            for (var i = 0; i < inputs.length; i++) {
              var el = inputs[i];
              var t = (el.type || 'text').toLowerCase();
              if (t === 'password') continue;
              if (t !== 'text' && t !== 'email' && t !== 'tel' && t !== '') continue;
              if (!firstText) firstText = el;
              var n = ((el.name || '') + ' ' + (el.id || '')).toLowerCase();
              if (n.indexOf('user') >= 0 || n.indexOf('login') >= 0 || n.indexOf('email') >= 0 ||
                  n.indexOf('account') >= 0 || t === 'email' || t === 'tel') return el;
            }
            return firstText;
          }
          document.addEventListener('submit', function (e) {
            var f = e.target;
            if (!f || f.tagName !== 'FORM') return;
            var pass = f.querySelector('input[type=password]');
            if (!pass || !pass.value) return;
            var user = findUser(f);
            if (!user || !user.value) return;
            window.chrome.webview.postMessage(JSON.stringify({
              kind: 'nova-password', username: user.value, password: pass.value
            }));
          }, true);
        })();
        """;

    /// <summary>自动填充脚本模板：{0}=用户名 {1}=密码（JsonSerializer 嵌入），幂等只填空表单。</summary>
    private const string PasswordFillScript = """
        (function (u, p) {
          if (!u || !p) return;
          var forms = document.querySelectorAll('form');
          for (var fi = 0; fi < forms.length; fi++) {
            var f = forms[fi];
            var pass = f.querySelector('input[type=password]');
            if (!pass || pass.value) continue;
            var inputs = f.querySelectorAll('input');
            var user = null;
            for (var i = 0; i < inputs.length; i++) {
              var el = inputs[i];
              if (el === pass) break;
              var t = (el.type || 'text').toLowerCase();
              if (t === 'text' || t === 'email' || t === 'tel' || t === '') { user = el; break; }
            }
            if (user) { user.value = u; pass.value = p; }
            else { pass.value = p; }
            try { user && user.dispatchEvent(new Event('input', { bubbles: true })); } catch (e) {}
            try { pass.dispatchEvent(new Event('input', { bubbles: true })); } catch (e) {}
          }
        })({0}, {1});
        """;

    /// <summary>自动填充：当前 host 有密码记录则延迟注入填充（等页面动态表单渲染，多次尝试）。
    /// 受设置"密码自动保存"总开关控制。</summary>
    private void AutoFillPassword()
    {
        if (!AppSettings.PasswordAutosaveEnabled) return;
        var core = TryCore();
        if (core == null) return;
        var host = HostOf(core.Source);
        if (host == null) return;
        var entries = PasswordStore.ForHost(host);
        if (entries.Count == 0) return;
        var e = entries[0];
        var js = string.Format(PasswordFillScript,
            JsonSerializer.Serialize(e.Username), JsonSerializer.Serialize(e.Password));
        _ = FillLaterAsync(core, host, js);
    }

    /// <summary>延迟多次填充（600ms/1.6s/3s），期间页面跳到别的 host 则放弃；内核失效由异常短路。</summary>
    private static async Task FillLaterAsync(CoreWebView2 core, string host, string js)
    {
        foreach (var ms in new[] { 600, 1600, 3000 })
        {
            await Task.Delay(ms);
            try
            {
                if (HostOf(core.Source) != host) return; // 已跳走，放弃填充
                await core.ExecuteScriptAsync(js);
            }
            catch { return; }
        }
    }

    // ===== 打印 / 开发者工具 =====

    /// <summary>按当前设置应用密码自动保存开关（设置面板保存后对全部标签广播，实时生效）。</summary>
    public void ApplyPasswordAutosave()
    {
        // 密码保存/填充由 Nova 自建密码管理器接管；内核自动保存固定关闭，避免双弹窗
        try { WebView.CoreWebView2.Profile.IsPasswordAutosaveEnabled = false; }
        catch { /* 内核不可用则忽略 */ }
    }

    /// <summary>打印当前页面（Ctrl+P / 标签右键菜单）：调出打印 UI。</summary>
    public void Print()
    {
        var core = TryCore();
        if (core == null) return;
        try { core.ShowPrintUI(CoreWebView2PrintDialogKind.Browser); }
        catch { /* 打印 UI 不可用则忽略 */ }
    }

    /// <summary>打开开发者工具窗口（F12 / 标签右键菜单）。</summary>
    public void OpenDevTools()
    {
        var core = TryCore();
        if (core == null) return;
        try { core.OpenDevToolsWindow(); }
        catch { /* DevTools 不可用则忽略 */ }
    }

    /// <summary>
    /// 安全获取内核：浏览器进程崩溃后访问 CoreWebView2 会抛 InvalidOperationException
    /// （而不是返回 null），在定时器 / 事件处理器等任何代码路径里都不捕获的话会杀死整个程序。
    /// 这里统一捕获，返回 null 表示内核不可用（崩溃后所有操作安全变为无操作）。
    /// </summary>
    private CoreWebView2? TryCore()
    {
        try { return WebView.CoreWebView2; }
        catch { return null; }
    }

    /// <summary>当前可用内核（进程崩溃后为 null）。供 Cookie 导入等外部功能访问。</summary>
    public CoreWebView2? CurrentCore => TryCore();

    // ===== 页面查找（Ctrl+F） =====

    /// <summary>
    /// JS 回退查找：不依赖 WebView2 新版 Find API（旧运行时没有），自研高亮方案。
    /// 闭包状态存 window.__novaFindState：文本节点按匹配切成 <mark> 包裹，计数后
    /// 逐个跳转并滚动到视口。每次调用前若未安装则先安装（幂等）。
    /// </summary>
    private const string FindInstallScript = @"
var st = window.__novaFindState || (window.__novaFindState = {marks: [], current: -1});
function novaClear() {
  for (var i = st.marks.length - 1; i >= 0; i--) {
    var m = st.marks[i], p = m.parentNode;
    if (p) { p.replaceChild(document.createTextNode(m.textContent), m); p.normalize(); }
  }
  st.marks = []; st.current = -1;
}
function novaEsc(s) { return s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'); }
function novaRun(text, ci) {
  novaClear();
  if (!text) return {count: 0, index: -1};
  var re = new RegExp(novaEsc(text), ci ? 'g' : 'gi');
  var walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
  var nodes = [], n;
  while ((n = walker.nextNode())) nodes.push(n);
  for (var i = 0; i < nodes.length; i++) {
    var node = nodes[i];
    if (!node.nodeValue) continue;
    var parent = node.parentNode;
    if (!parent) continue;
    var tag = parent.tagName;
    if (tag === 'MARK' || tag === 'SCRIPT' || tag === 'STYLE' || tag === 'NOSCRIPT' ||
        tag === 'TEXTAREA' || tag === 'SELECT' || tag === 'IFRAME') continue;
    var str = node.nodeValue;
    if (str.toLowerCase().indexOf(text.toLowerCase()) < 0) continue;
    re.lastIndex = 0;
    var frag = document.createDocumentFragment(), last = 0, m, made = 0;
    while ((m = re.exec(str)) !== null) {
      if (m[0].length === 0) { re.lastIndex++; continue; }
      if (m.index > last) frag.appendChild(document.createTextNode(str.slice(last, m.index)));
      var mark = document.createElement('mark');
      mark.textContent = m[0];
      frag.appendChild(mark);
      st.marks.push(mark);
      last = m.index + m[0].length;
      made = 1;
    }
    if (!made) continue;
    if (last < str.length) frag.appendChild(document.createTextNode(str.slice(last)));
    parent.replaceChild(frag, node);
  }
  st.current = -1;
  return {count: st.marks.length, index: -1};
}
function novaGo(off) {
  if (!st.marks.length) return {count: 0, index: -1};
  st.current = (st.current + off + st.marks.length) % st.marks.length;
  for (var i = 0; i < st.marks.length; i++) {
    var mk = st.marks[i];
    if (!mk.parentNode) continue;
    mk.style.background = i === st.current ? 'rgb(255,179,0)' : 'rgba(255,213,79,0.45)';
    mk.style.color = '#000000';
  }
  var cur = st.marks[st.current];
  if (cur && cur.scrollIntoView) { try { cur.scrollIntoView({block:'center'}); } catch (e2) { cur.scrollIntoView(); } }
  return {count: st.marks.length, index: st.current + 1};
}
window.__novaFind = {run: novaRun, go: novaGo, clear: novaClear};
";

    /// <summary>视频站（抖音等）免点击换视频：页面加载后把键盘焦点给 &lt;video&gt;（这些站的上下箭头
    /// 换视频依赖播放器焦点），并在按方向键时重新聚焦（点击评论区等导致焦点丢失后仍能换视频）。
    /// IIFE + 全局标记去重，多次导航只安装一次。</summary>
    private const string VideoFocusScript = @"
(function () {
  try {
    if (window.__novaVideoFocusInstalled) return;
    window.__novaVideoFocusInstalled = true;
    function focusVideo() {
      var v = document.querySelector('video');
      if (v && document.activeElement !== v) {
        v.setAttribute('tabindex', '-1');
        v.focus({ preventScroll: true });
      }
    }
    focusVideo();
    document.addEventListener('keydown', function (e) {
      if (e.key === 'ArrowUp' || e.key === 'ArrowDown') focusVideo();
    }, true);
  } catch (e) {}
})();
";

    /// <summary>Find API 是否可用（新版运行时才支持；内核崩溃时短路返回 false 走 JS 回退）。</summary>
    private bool FindApiAvailable
    {
        get
        {
            try { return TryCore()?.Find != null; }
            catch { return false; }
        }
    }

    /// <summary>在当前页面启动查找会话（隐藏 SDK 默认查找条，用外壳自绘查找栏）。
    /// Find API 可用 → 用它；否则 JS 高亮回退。空白文本 → 只停掉旧会话。</summary>
    public async Task FindStartAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) { FindStop(); return; }
        if (FindApiAvailable)
        {
            try
            {
                var core = TryCore()!;
                var opts = core.Environment.CreateFindOptions();
                opts.FindTerm = text;
                opts.SuppressDefaultFindDialog = true; // 隐藏 SDK 默认查找条，外壳自绘
                opts.ShouldHighlightAllMatches = true;
                await core.Find!.StartAsync(opts);
                return;
            }
            catch { /* 启动失败 → 走 JS 回退 */ }
        }
        // JS 回退：查找并自动跳到第一个匹配
        await JsFindAsync(
            $"var r = window.__novaFind.run({JsonSerializer.Serialize(text)}, false);" +
            " return r.count > 0 ? window.__novaFind.go(1) : r;");
    }

    public void FindNext()
    {
        if (FindApiAvailable) { try { TryCore()!.Find!.FindNext(); } catch { } return; }
        _ = JsFindAsync("return window.__novaFind.go(1);");
    }

    /// <summary>视频页（抖音等）免点击换视频：给 WebView 键盘焦点（页面文档获得焦点，
    /// 方向键才能进页面），并注入脚本把焦点进一步给 &lt;video&gt;（这些站换视频依赖播放器焦点）。</summary>
    public void FocusPageForKeys()
    {
        try
        {
            WebView.Focus(); // WinForms 控件 Focus → HWND 键盘焦点 → 页面收到方向键
            WebView.CoreWebView2.ExecuteScriptAsync(VideoFocusScript);
        }
        catch { }
    }

    /// <summary>把键盘焦点交给页面（不注入脚本）：供外壳代按快捷键（例如「送 AI」的 Ctrl+V）。</summary>
    public void FocusPage()
    {
        try { WebView.Focus(); } catch { }
    }

    /// <summary>
    /// 把页内最像「聊天输入框」的可编辑元素聚焦（取可见、面积最大的 textarea / contenteditable），
    /// 供外壳代按 Ctrl+V 把截图粘进 DeepSeek / 通义 等 AI 网页的输入框。
    /// </summary>
    public async Task<bool> FocusComposerAsync()
    {
        const string js = @"(function(){
  var list = [].slice.call(document.querySelectorAll('textarea,[contenteditable=""true""]'));
  var best = null, bestArea = 0;
  for (var i = 0; i < list.length; i++){
    var el = list[i], r = el.getBoundingClientRect();
    if (r.width < 40 || r.height < 16) continue;
    var cs = getComputedStyle(el);
    if (cs.visibility === 'hidden' || cs.display === 'none' || cs.opacity === '0') continue;
    var a = r.width * r.height;
    if (a > bestArea){ bestArea = a; best = el; }
  }
  if (!best) return false;
  try { best.focus(); } catch(e){}
  try { best.scrollIntoView({ block: 'center' }); } catch(e){}
  return true;
})()";
        try
        {
            var core = TryCore();
            if (core is null) return false;
            await core.ExecuteScriptAsync(js);
            return true;
        }
        catch { return false; }
    }

    public void FindPrevious()
    {
        if (FindApiAvailable) { try { TryCore()!.Find!.FindPrevious(); } catch { } return; }
        _ = JsFindAsync("return window.__novaFind.go(-1);");
    }

    /// <summary>停止查找并清除高亮（关闭查找栏 / 切换标签时调用）。</summary>
    public void FindStop()
    {
        if (FindApiAvailable) { try { TryCore()!.Find!.Stop(); } catch { } return; }
        _ = JsFindAsync("window.__novaFind.clear(); return null;");
    }

    /// <summary>执行 JS 查找操作并把 {count, index} 上报给外壳（更新查找栏计数）。</summary>
    private async Task JsFindAsync(string op)
    {
        var core = TryCore();
        if (core == null) return;
        try
        {
            var res = await core.ExecuteScriptAsync(
                "(function(){ if(!window.__novaFind){ " + FindInstallScript + " } " + op + " })()");
            if (string.IsNullOrEmpty(res)) return;
            using var doc = JsonDocument.Parse(res);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            var count = doc.RootElement.TryGetProperty("count", out var c) ? c.GetInt32() : 0;
            var index = doc.RootElement.TryGetProperty("index", out var i) ? i.GetInt32() : -1;
            FindStateChanged?.Invoke(this, (count, index));
        }
        catch { /* 查找失败静默 */ }
    }

    private void RaiseFindState(CoreWebView2Find? find)
    {
        if (find == null) return;
        FindStateChanged?.Invoke(this, (find.MatchCount, find.ActiveMatchIndex));
    }

    // ===== 阅读模式 =====
    private string? _readerOriginalUrl;    // 进入阅读模式前的原网址
    private string? _pendingReaderPayload; // 待注入 reader 页的文章 JSON（注入后清空）
    private string? _readerLastPayload;    // 本次阅读的正文快照——设置改动后重导航可再次注入，退出才清空
    private bool _autoReaderAfterLoad;     // 阅读模式翻章：新章节加载完成后自动再次进入阅读模式
    private DateTime _suspendRetryAt;      // 后台节流：挂起失败（音频等）后 30s 内不再重试
    public bool IsReaderMode => TryCore() is { } c && IsReaderUrl(c.Source);

    /// <summary>
    /// 会话保存用地址：懒标签返回待导航地址；阅读模式返回原网址
    /// （否则重启恢复会还原成没有正文的 reader 空页）。
    /// </summary>
    public string SessionUrl
    {
        get
        {
            if (!string.IsNullOrEmpty(PendingUrl)) return PendingUrl;
            if (IsReaderMode && _readerOriginalUrl != null) return _readerOriginalUrl;
            return Url;
        }
    }

    public BrowserTab()
    {
        InitializeComponent();
        // WinForms 版控件（HWND 托管）：网页渲染在 WebView2 独立进程，主进程零 D3D，
        // 避开 NVIDIA 覆盖层“未知 exe + D3D 设备 = 游戏”的误判提醒（WPF 版控件走 D3DImage 会中招）
        WebView.Dock = System.Windows.Forms.DockStyle.Fill;
        WebViewHost.Child = WebView;
        // 加载瞬间先显示底色，避免网页内容（黑字）在深色背景上不可读；
        // 底色跟随"页面背景色调"设置（未选染色时为纯白），NTP/阅读页有自身 CSS 不受影响。
        WebView.DefaultBackgroundColor = ParseHexColor(AppSettings.PageBgTint.ColorHex) ?? System.Drawing.Color.White;
    }

    private bool _initStarted; // 防重复启动初始化（NewTab 直启 / EnsureInitialized 懒启 共用）

    /// <summary>
    /// 懒标签专用：真正被选中/显示时才创建内核并加载待导航地址。
    /// 会话恢复时 N 个后台标签若同时跑本方法 = N 份 CoreWebView2 并发初始化（启动卡顿主因），故推迟到点击。
    /// </summary>
    public void EnsureInitialized(string userDataFolder)
    {
        if (_initStarted || TryCore() != null) return;
        var url = PendingUrl ?? ""; // 带待导航地址：初始化完成即直接导航，无需再走末尾 NavigatePending
        _initStarted = true;
        _ = InitializeAsync(url, userDataFolder);
    }

    /// <summary>
    /// 初始化内核并打开首个页面。userDataFolder 让所有标签共享 Cookie。
    /// </summary>
    public async Task InitializeAsync(string url, string userDataFolder)
    {
        _initStarted = true;
        // 可选调试端口：仅当环境变量 NOVA_CDP_PORT 显式指定端口号时才开放（默认关闭）。
        // 供外部调试/自动化接入；Chromium 默认只监听 127.0.0.1，且不放开跨源访问。
        var cdpArg = "";
        if (int.TryParse(Environment.GetEnvironmentVariable("NOVA_CDP_PORT"), out var cdpPort)
            && cdpPort is > 0 and <= 65535)
            cdpArg = $" --remote-debugging-port={cdpPort}";
        // --no-first-run 等参数：全新 UserDataFolder 冷启动时禁止显示 Edge 首次运行页
        WebView.CreationProperties = new Microsoft.Web.WebView2.WinForms.CoreWebView2CreationProperties
        {
            UserDataFolder = userDataFolder,
            // 渲染级优化：GPU 光栅化（页面滚动/合成更流畅）、禁用 Chromium 窗口遮挡探测
            // （减少每帧 CPU 开销）、关闭 Edge 首次运行页
            AdditionalBrowserArguments =
                "--no-first-run --no-default-browser-check " +
                "--disable-features=msEdgeFirstRunExperience,CalculateNativeWinOcclusion " +
                "--enable-gpu-rasterization " +
                // 自动播放策略：不要求用户手势——视频站（抖音等）进入即带声自动播放（用户要求默认不静音）
                "--autoplay-policy=no-user-gesture-required" +
                cdpArg
        };
        await WebView.EnsureCoreWebView2Async();

        // 进程崩溃监听：渲染进程崩溃（页面变灰）→ 通知外壳自动刷新恢复；
        // 浏览器进程崩溃（灾难性）→ 通知外壳提示，且此后所有 CoreWebView2 访问
        // 经 TryCore() 安全短路，程序不会跟着死掉（新标签/新窗口会拉起新内核）。
        WebView.CoreWebView2.ProcessFailed += (_, _) =>
        {
            IsLoading = false;
            LoadingChanged?.Invoke(this, false);
            RenderProcessCrashed?.Invoke(this, EventArgs.Empty);
        };

        // 查找会话状态变化（匹配总数 / 当前匹配序号）→ 外壳更新自绘查找栏计数。
        // 旧运行时无 Find API 时 CoreWebView2.Find 为 null，查找栏静默失效，不影响浏览。
        try
        {
            var find = WebView.CoreWebView2.Find;
            if (find != null)
            {
                find.MatchCountChanged += (_, _) => RaiseFindState(find);
                find.ActiveMatchIndexChanged += (_, _) => RaiseFindState(find);
            }
        }
        catch { /* 运行时版本过低：无 Find API，忽略 */ }

        // 下载接管：取消内核自带下载器，全部转交自研多线程分段引擎（DownloadTask）。
        // 默认弹"下载确认"对话框：文件名可编辑、保存目录可浏览、来源 URL 可复制；
        // 勾选"始终保存此类文件"后该扩展名不再询问，直接保存到默认目录。
        WebView.CoreWebView2.DownloadStarting += (_, e) =>
        {
            e.Handled = true;   // 不显示内核默认下载 UI
            e.Cancel = true;    // 默认取消；http(s) 转交自研引擎，blob:/data: 再放开
            var op = e.DownloadOperation;
            try
            {
                // 该版本无 SuggestedFileName：取操作对象默认完整路径的文件名部分
                var name = System.IO.Path.GetFileName(op.ResultFilePath);
                if (string.IsNullOrWhiteSpace(name)) name = "download";
                var ext = System.IO.Path.GetExtension(name).ToLowerInvariant();

                // 下载前询问：开关开启且该扩展名未被"始终保存"记忆 → 弹确认框
                string? path;
                if (AppSettings.DownloadConfirmEnabled && !AppSettings.DownloadAutoSaveExtensions.Contains(ext))
                {
                    var dlg = new DownloadConfirmWindow(name, (long)(op.TotalBytesToReceive ?? 0),
                        op.MimeType ?? "", op.Uri, AppSettings.GetDownloadFolder())
                    {
                        Owner = System.Windows.Window.GetWindow(this),
                    };
                    if (dlg.ShowDialog() != true) return; // 用户取消
                    if (dlg.AlwaysSave && !string.IsNullOrEmpty(dlg.Extension))
                    {
                        AppSettings.DownloadAutoSaveExtensions.Add(dlg.Extension);
                        AppSettings.Save();
                    }
                    path = dlg.ResultPath;
                }
                else
                {
                    // 免确认路径：默认目录
                    path = System.IO.Path.Combine(AppSettings.GetDownloadFolder(), name);
                }
                if (string.IsNullOrWhiteSpace(path)) return;

                var uri = op.Uri ?? "";
                if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    StartEngineDownloadAsync(uri, path);
                }
                else
                {
                    // blob:/data: 无法用 HttpClient 取：让内核照常下载。
                    // 直接把内核的保存路径指向老师选的位置——若先落默认下载目录再跨盘搬移，
                    // 完成回调与文件落盘存在时序竞争，会被误判为“失败”（文件其实已下完）。
                    path = DownloadManager.UniqueDownloadPath(path);
                    try
                    {
                        var dir = System.IO.Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                        e.ResultFilePath = path;
                    }
                    catch { /* 目标不可写：退回内核默认目录，由 AttachNative 兜底搬移 */ }
                    e.Cancel = false;
                    DownloadManager.AttachNative(op, path);
                }
            }
            catch { /* 目录不可用：静默丢弃，不弹系统对话框 */ }
        };

        // 彻底关闭 WebView2 原生右键菜单（浏览器进程级别，JS 拦不住它）。
        // 菜单交给外壳手势系统接管：识别成手势 → 吞掉；普通点击 → 网页自定义菜单照常。
        WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;

        // 永远隐藏内核内置状态栏（页面左下角自绘的链接悬停 URL 条）：
        // 外壳有自己的状态栏（由下方 StatusBarTextChanged 事件驱动），原生条不关会在底部
        // 叠出两条 URL。IsStatusBarEnabled 只隐藏原生 UI，不影响事件触发；
        // 该属性必须在内核初始化之后设置才生效（XAML 里设置无效）。
        WebView.CoreWebView2.Settings.IsStatusBarEnabled = false;

        // 密码管理：Nova 自建密码管理器接管（登录检测 + 自动填充），
        // 内核自动保存固定关闭，避免与自建"保存密码"弹窗重复
        try
        {
            WebView.CoreWebView2.Profile.IsPasswordAutosaveEnabled = false;
        }
        catch { /* 内核不支持则忽略 */ }

        // 广告猎手：请求级拦截。命中内置规则 → 返回 204 空响应（广告资源加载失败即不显示）。
        // 开关在事件内实时读取，设置面板保存后立刻生效，无需重启。
        WebView.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        WebView.CoreWebView2.WebResourceRequested += (_, e) =>
        {
            if (!AppSettings.AdBlockEnabled) return;                          // 总开关关闭
            if (e.ResourceContext == CoreWebView2WebResourceContext.Document) return; // 主文档不拦
            if (!AdBlock.IsBlocked(e.Request.Uri)) return;
            e.Response = WebView.CoreWebView2.Environment.CreateWebResourceResponse(
                null, 204, "No Content", null);
        };

        // 地址变化（含前进/后退/页面跳转），并维护自己的历史链
        WebView.CoreWebView2.SourceChanged += (_, _) =>
        {
            var newUrl = WebView.CoreWebView2.Source;
            if (newUrl == "about:blank") return; // 初始空白页不记入历史

            // 与当前页相同（锚点跳转/刷新）：不产生新历史
            if (_historyIndex >= 0 && _history[_historyIndex].Url == newUrl) return;

            // 后退到上一条
            if (_historyIndex > 0 && _history[_historyIndex - 1].Url == newUrl)
            {
                _historyIndex--;
                Url = newUrl;
                UrlChanged?.Invoke(this, Url);
                return;
            }

            // 前进到下一条
            if (_historyIndex >= 0 && _historyIndex < _history.Count - 1 &&
                _history[_historyIndex + 1].Url == newUrl)
            {
                _historyIndex++;
                Url = newUrl;
                UrlChanged?.Invoke(this, Url);
                return;
            }

            // 全新导航：截断前进分支后追加
            if (_historyIndex >= 0)
                _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
            _history.Add((newUrl, WebView.CoreWebView2.DocumentTitle));
            _historyIndex = _history.Count - 1;

            Url = newUrl;
            UrlChanged?.Invoke(this, Url);
            PageVisited?.Invoke(this, (newUrl, WebView.CoreWebView2.DocumentTitle)); // 供外壳记录浏览历史
        };

        // 网页标题变化
        WebView.CoreWebView2.DocumentTitleChanged += (_, _) =>
        {
            var t = WebView.CoreWebView2.DocumentTitle;
            if (!string.IsNullOrWhiteSpace(t) && t != Title)
            {
                Title = t;
                TitleChanged?.Invoke(this, Title);
            }
            // 同步更新历史里当前条目的标题
            if (_historyIndex >= 0)
            {
                var (u, _) = _history[_historyIndex];
                _history[_historyIndex] = (u, t);
            }
        };

        // 状态栏文本（链接悬停预览 URL / 等待资源等）→ 外壳底部状态栏显示
        try
        {
            WebView.CoreWebView2.StatusBarTextChanged += (_, _) =>
            {
                // #region debug-point A:engine-status-text
                DebugReport.Post("A:engine-status-text", "PT1 内核 StatusBarTextChanged", $"text=[{WebView.CoreWebView2.StatusBarText}]", $"tabUrl=[{Url}]");
                // #endregion
                StatusChanged?.Invoke(this, WebView.CoreWebView2.StatusBarText);
            };
        }
        catch { /* 状态栏文本不可用则忽略 */ }

        // 缩放比例变化（Ctrl+滚轮/Ctrl± 由内核处理）→ 外壳更新地址栏百分比显示
        try
        {
            WebView.ZoomFactorChanged += (_, _) =>
                ZoomChanged?.Invoke(this, WebView.ZoomFactor);
        }
        catch { /* 缩放事件不可用则忽略 */ }

        // 开始加载
        WebView.CoreWebView2.NavigationStarting += (_, _) =>
        {
            IsLoading = true;
            LoadingChanged?.Invoke(this, true);
        };

        // 加载完成（e.IsSuccess 可用于将来显示错误页）
        WebView.CoreWebView2.NavigationCompleted += async (_, _) =>
        {
            IsLoading = false;
            LoadingChanged?.Invoke(this, false);
            NavigationStateChanged?.Invoke(this, EventArgs.Empty);
            ApplySiteZoomIfNeeded(); // 站点缩放记忆：导航后自动套用该站点的缩放比例
            AutoFillPassword();      // 密码管理器：该站点有记录则自动填充登录表单
            // 阅读模式：导航到 reader 页后注入提取的文章正文
            if (IsReaderUrl(WebView.CoreWebView2.Source) && _pendingReaderPayload is { } payload)
            {
                _pendingReaderPayload = null;
                try
                {
                    await WebView.CoreWebView2.ExecuteScriptAsync(
                        $"window.__novaReaderSet && window.__novaReaderSet({payload});");
                }
                catch { }
                HideReaderTransition(); // 正文已注入，放行阅读页
            }
            // 阅读模式翻章：新章节加载完成后自动提取并再次进入阅读模式
            else if (_autoReaderAfterLoad)
            {
                _autoReaderAfterLoad = false;
                var ok = await EnterReaderModeAsync();
                if (!ok) HideReaderTransition(); // 提取失败：放行原网页
            }
            // 独立板书：把课堂工具里已经抽好的本轮名单补推给页面（重新打开 / 刷新后姓名还在）
            if (IsBoardPage(WebView.CoreWebView2.Source))
            {
                HookBoardRound();
                _ = PushBoardRoundAsync(ClassroomToolsWindow.CurrentRound);
            }
            // 视频站（抖音等）免点击换视频：可见标签导航完成即给页面/视频键盘焦点
            if (IsVisible) FocusPageForKeys();
        };

        // 新窗口请求（target=_blank / window.open）：交给外壳在前台新标签页打开，
        // 否则 WebView2 默认会丢给系统默认浏览器（比如 Edge）。
        WebView.CoreWebView2.NewWindowRequested += (_, e) =>
        {
            var uri = e.Uri;
            e.Handled = true; // 阻止默认行为
            NewWindowRequested?.Invoke(this, (uri, true));
        };

        // 站点权限（摄像头/麦克风/位置/通知…）：记忆命中直接放行/拒绝；
        // 未记忆则弹窗询问（允许/拒绝/记住并允许/记住并拒绝）。
        WebView.CoreWebView2.PermissionRequested += (_, e) =>
        {
            try
            {
                var kind = e.PermissionKind.ToString();
                var host = HostOf(e.Uri);
                if (host == null) { e.State = CoreWebView2PermissionState.Deny; return; }
                if (SitePermissions.Get(host, kind) is { } memo)
                {
                    e.State = memo ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
                    return;
                }
                switch (PermissionPromptWindow.Ask(Window.GetWindow(this), host, kind))
                {
                    case PermissionPromptWindow.Choice.Allow:
                        e.State = CoreWebView2PermissionState.Allow;
                        break;
                    case PermissionPromptWindow.Choice.AllowRemember:
                        e.State = CoreWebView2PermissionState.Allow;
                        SitePermissions.Set(host, kind, true);
                        break;
                    case PermissionPromptWindow.Choice.DenyRemember:
                        e.State = CoreWebView2PermissionState.Deny;
                        SitePermissions.Set(host, kind, false);
                        break;
                    default: // Deny / Esc
                        e.State = CoreWebView2PermissionState.Deny;
                        break;
                }
            }
            catch { e.State = CoreWebView2PermissionState.Deny; }
        };

        // 鼠标手势 + 超级拖拽：两者都是 WebView2 独立渲染窗口内的事件，
        // WPF 收不到，所以注入 JS 监听，把结果 postMessage 回来统一处理。
        // 消息格式：手势是纯动作名（"back"），拖拽是 JSON（{"type":"drag","kind":...,"data":...}）。
        WebView.CoreWebView2.WebMessageReceived += (_, e) =>
        {
            var msg = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(msg)) return;

            if (msg.StartsWith("{")) // 超级拖拽 / 阅读页返回（JSON 消息）
            {
                using var doc = System.Text.Json.JsonDocument.Parse(msg);
                if (doc.RootElement.TryGetProperty("kind", out var kindEl))
                {
                    var kind = kindEl.GetString();
                    if (kind == "open-link" && doc.RootElement.TryGetProperty("url", out var urlEl))
                        NewWindowRequested?.Invoke(this, (urlEl.GetString()!, true)); // 拖链接 → 前台新标签
                    else if (kind == "search" && doc.RootElement.TryGetProperty("query", out var qEl))
                        NewWindowRequested?.Invoke(this, (AppSettings.SearchUrl(qEl.GetString()!), true)); // 拖文字 → 前台搜索
                    else if (kind == "reader-exit")
                        ExitReaderMode(); // 阅读页"返回原文"
                    else if (kind == "reader-chapter" && doc.RootElement.TryGetProperty("url", out var chEl))
                        AutoReaderChapter(chEl.GetString()!); // 阅读页左右键/按钮翻章
                    else if (kind == "reader-pref")
                        HandleReaderPref(doc.RootElement); // 阅读页顶栏快捷按钮：配色/栏宽/字号变更 → 持久化
                    else if (kind == "nova-audio" && doc.RootElement.TryGetProperty("playing", out var playingEl))
                    {
                        // 页面视频/音频播放状态变化 → 外壳更新标签喇叭图标
                        _audioPlaying = playingEl.GetBoolean();
                        AudioStateChanged?.Invoke(this, (_audioPlaying, TryCore()?.IsMuted ?? false));
                    }
                    else if (kind == "nova-password" && !_passwordPromptOpen
                             && doc.RootElement.TryGetProperty("username", out var pwdUserEl)
                             && doc.RootElement.TryGetProperty("password", out var pwdPassEl))
                    {
                        // 登录表单提交 → 弹"保存密码"（受设置总开关控制；防重入）
                        _passwordPromptOpen = true;
                        try
                        {
                            var host = HostOf(Url);
                            var username = pwdUserEl.GetString() ?? "";
                            var password = pwdPassEl.GetString() ?? "";
                            if (host != null && password.Length > 0 && AppSettings.PasswordAutosaveEnabled)
                            {
                                var exists = PasswordStore.ForHost(host)
                                    .FirstOrDefault(x => x.Username == username) != null;
                                var choice = PasswordSavePromptWindow.Ask(
                                    Window.GetWindow(this), host, username, exists);
                                if (choice == PasswordSavePromptWindow.Choice.Save)
                                    PasswordStore.Save(new PasswordEntry
                                    {
                                        Host = host,
                                        Username = username,
                                        Password = password,
                                    });
                            }
                        }
                        finally { _passwordPromptOpen = false; }
                    }
                    else if (kind == "ntp-get-cards")
                    {
                        // 新标签页请求卡片 → 回复当前列表（含用户增删改/排序的持久化数据）
                        WebView.CoreWebView2.PostWebMessageAsJson(
                            "{\"kind\":\"ntp-cards\",\"cards\":" + NtpCards.ToJson() + "}");
                    }
                    else if (kind == "ntp-save-cards" && doc.RootElement.TryGetProperty("cards", out var cardsEl))
                    {
                        try
                        {
                            var list = cardsEl.EnumerateArray()
                                .Select(x => new NtpCard
                                {
                                    Name = x.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                                    Url = x.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "",
                                    Icon = x.TryGetProperty("icon", out var i) ? i.GetString() ?? "" : "",
                                    Mode = x.TryGetProperty("mode", out var m) ? m.GetString() ?? "color" : "color",
                                    Color = x.TryGetProperty("color", out var c) ? c.GetString() ?? "" : "",
                                }).ToList();
                            NtpCards.Save(list); // 持久化，与浏览数据分离（一键清理不误删）
                        }
                        catch { /* 非法数据忽略 */ }
                    }
                    else if (kind == "nova-translate" && doc.RootElement.TryGetProperty("texts", out var trEl))
                    {
                        // 本地 AI 网页翻译：外壳把待翻文本交给本地 LLM，逐条回传（页面侧逐条上屏）
                        var id = doc.RootElement.TryGetProperty("id", out var trIdEl) ? trIdEl.GetInt32() : 0;
                        var texts = trEl.EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                        _ = TranslateBatchAsync(id, texts);
                    }
                    else if (kind == "nova-translate-lookup" && doc.RootElement.TryGetProperty("texts", out var lkEl))
                    {
                        // 纯缓存查询：命中的立即回传，缺失的继续走翻译
                        var id = doc.RootElement.TryGetProperty("id", out var lkIdEl) ? lkIdEl.GetInt32() : 0;
                        var texts = lkEl.EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                        var results = texts.Select(LlmClient.Lookup).ToList();
                        TryCore()?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                        {
                            kind = "nova-translate-lookup",
                            id,
                            results,
                        }));
                    }
                }
                return;
            }

            if (msg == "nova-input-focus")
            {
                PhoneInputService.NoteWebInputFocused(this); // 手机输入：记住网页里最近点过的输入框
                return;
            }

            if (msg == "nova-board-paste")
            {
                _ = PasteImageToBoardAsync();
                return;
            }

            if (msg == "nova-board-photo")
            {
                // 独立板书：手机扫码拍照 → 直接贴到黑板（只收图，不做识别）
                // 二维码画在板书页右下角（底部按钮条上方），不弹居中窗口；收起二维码也不停收图
                if (IsBoardPage(WebView.CoreWebView2.Source)) _ = ShowBoardPhotoOverlayAsync();
                return;
            }

            if (msg == "nova-board-cloud")
            {
                // 独立板书「云图」：从云端最近的拍照 / 截图里多选，铺到当前黑板
                if (IsBoardPage(WebView.CoreWebView2.Source)) BoardCloudImagesWindow.ShowFor(this);
                return;
            }

            if (msg == "nova-board-questions")
            {
                // 板书「＋题目」→「云端习题」：取回最近 30 道，多选追加到题目组
                if (IsBoardPage(WebView.CoreWebView2.Source)) BoardCloudQuestionsWindow.ShowFor(this);
                return;
            }

            if (msg == "nova-board-q-image-paste")
            {
                // 题目编辑器里点「识别图片」：外壳读剪贴板，识别成带 LaTeX 的题目文字回填
                if (IsBoardPage(WebView.CoreWebView2.Source)) _ = RecognizeBoardQuestionFromClipboardAsync();
                return;
            }

            if (msg.StartsWith("nova-board-q-image:", StringComparison.Ordinal))
            {
                // 题目编辑器里 Ctrl+V 的截图（页面自己压过图）
                if (IsBoardPage(WebView.CoreWebView2.Source))
                    _ = RecognizeBoardQuestionAsync(msg["nova-board-q-image:".Length..]);
                return;
            }

            if (msg.StartsWith("nova-board-qs:", StringComparison.Ordinal))
            {
                // 题目保存后把「这次新加的」同步到云端习题（已有的不重复传）
                if (IsBoardPage(WebView.CoreWebView2.Source))
                    _ = UploadBoardQuestionsAsync(msg["nova-board-qs:".Length..]);
                return;
            }

            if (msg.StartsWith("nova-board-img:", StringComparison.Ordinal))
            {
                // 板书页自己加了一张本机图（＋图片 / 拖进来 / 页内 Ctrl+V）：顺手存一份到云端。
                // 外壳贴进来的图（拍照 / 粘贴 / 云图）不走这条，避免重复上传。
                if (IsBoardPage(WebView.CoreWebView2.Source))
                    _ = BoardCloudImages.UploadAsync(msg["nova-board-img:".Length..], "shot");
                return;
            }

            if (msg == "nova-board-pick")
            {
                // 独立板书「点名」：打开课堂工具抽人，抽到的名单会回推到黑板上（解1～解4）
                if (IsBoardPage(WebView.CoreWebView2.Source)) OpenBoardPick();
                return;
            }

            if (msg.StartsWith("stu:", StringComparison.Ordinal))
            {
                // 板书上点了同学的名字：表扬 / 待改进 / 违纪 / 请假 / 换人，转给课堂工具处理
                if (IsBoardPage(WebView.CoreWebView2.Source))
                {
                    var parts = msg.Split(':');
                    if (parts.Length >= 3 && int.TryParse(parts[2], out var slot) && slot > 0)
                        ClassroomToolsWindow.ActOnSlot(slot, parts[1]);
                }
                return;
            }

            if (msg == "nova-board-split" || msg == "nova-board-shot" || msg == "nova-board-fullscreen"
                || msg == "nova-board-lesson")
            {
                // 独立板书底部按钮：分栏（同 F10）/ 截图（同 F1）/ 全屏（同 F11）/ 回课件 都由主窗实现，这里转交
                if (IsBoardPage(WebView.CoreWebView2.Source)) GestureCommand?.Invoke(this, msg);
                return;
            }

            if (msg.StartsWith("nova-tour:", StringComparison.Ordinal))
            {
                // 内置教程页的「打开 XX 并开始引导」：只认本地 tutorial/index.html 发来的，别的网页一律不理
                if (IsTutorialPage(WebView.CoreWebView2.Source)) GestureCommand?.Invoke(this, msg);
                return;
            }

            GestureCommand?.Invoke(this, msg); // 鼠标手势
        };
        await WebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(GestureScript);
        await WebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(DragScript);
        await WebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(AdHideScript);
        await WebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(PagePrefsScript);
        await WebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(AudioWatchScript); // 标签静音：音频状态上报
        await WebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(PasswordWatchScript); // 密码管理器：登录表单监听
        await WebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(InputFocusWatchScript); // 手机输入：上报网页输入框焦点

        // 本地 AI 网页翻译（整页双语对照）：开关控制注入；脚本自身只对 http(s) 页面生效
        if (AppSettings.LlmTranslateEnabled)
        {
            try
            {
                var translateJs = System.IO.File.ReadAllText(
                    System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "translate.js"));
                await WebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(translateJs);
            }
            catch { /* 脚本缺失不影响其他功能 */ }
        }
        await ApplyAdBlockSettingAsync(); // 按当前开关同步元素隐藏状态
        await ApplyPagePrefsAsync();      // 设置页面列宽 / 字体偏好（改设置后可再次调用）

        if (!string.IsNullOrEmpty(url))
            Navigate(url);
        else
            NavigatePending(); // 懒标签：初始化完成时若已被点击选中，立即导航
    }

    /// <summary>当前页是不是独立板书（只对这个页面开放剪贴板 / 手机拍照等外壳能力）。</summary>
    public static bool IsBoardPage(string? url)
        => url?.Contains("/board/blackboard.html", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>当前页是不是内置「使用教程」页（只对它开放「打开工具并开始引导」这类外壳能力）。</summary>
    private static bool IsTutorialPage(string? url)
        => url?.Contains("/tutorial/index.html", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// 把一张图（data URL）贴到板书上；调用方已确认是板书页。
    /// </summary>
    /// <param name="uploadToCloud">是否顺手存一份到云端（手机拍照 / 粘贴截图要存；从云端取回来的不要再存）</param>
    /// <param name="kind">photo = 手机拍照；shot = 电脑截图 / 粘贴</param>
    public async Task<bool> AddBoardImageAsync(string dataUrl, bool uploadToCloud = true, string kind = "shot")
        => await AddBoardImageAtAsync(dataUrl, uploadToCloud, kind) >= 0;

    /// <summary>
    /// 同 <see cref="AddBoardImageAsync"/>，但返回这张图在板书图片列表里的下标（失败 -1）。
    /// 云图多选插入后要回到第一张，靠这个下标和 <see cref="SetBoardImageIndexAsync"/>。
    /// </summary>
    public async Task<int> AddBoardImageAtAsync(string dataUrl, bool uploadToCloud = true, string kind = "shot")
    {
        var core = TryCore();
        if (core is null || !IsBoardPage(core.Source)) return -1;
        try
        {
            var raw = await core.ExecuteScriptAsync(
                "window.__novaBoardAddImage && window.__novaBoardAddImage(" +
                JsonSerializer.Serialize(dataUrl) + ")");
            if (uploadToCloud) _ = BoardCloudImages.UploadAsync(dataUrl, kind);
            // 页面返回新图的下标；取不到就按「成功」处理（老页面没有返回值）
            return int.TryParse((raw ?? "").Trim().Trim('"'), out var idx) ? idx : 0;
        }
        catch { return -1; }
    }

    /// <summary>把板书图片切到指定下标（云图多选插入后回到第一张，‹ › 按勾选顺序翻）。</summary>
    public async Task SetBoardImageIndexAsync(int index)
    {
        var core = TryCore();
        if (core is null || !IsBoardPage(core.Source)) return;
        try
        {
            await core.ExecuteScriptAsync(
                "window.__novaBoardGotoImage && window.__novaBoardGotoImage(" + index + ")");
        }
        catch { /* 页面已切换时忽略 */ }
    }

    /// <summary>把云端习题追加到板书题目组（板书页负责保存 + 重新渲染）。</summary>
    public async Task<bool> AddBoardQuestionsAsync(IReadOnlyList<string> bodies)
    {
        var core = TryCore();
        if (core is null || !IsBoardPage(core.Source)) return false;
        if (bodies.Count == 0) return true;
        try
        {
            var raw = await core.ExecuteScriptAsync(
                "window.__novaBoardAddQuestions && window.__novaBoardAddQuestions(" +
                JsonSerializer.Serialize(bodies) + ")");
            return raw is not null and not "null" and not "false";
        }
        catch { return false; }
    }

    /// <summary>
    /// 独立板书页的「粘贴图片」：一体机没有键盘，由外壳读剪贴板，把图片直接回传给黑板当背景。
    /// 只接受数据目录里 board/blackboard.html 的请求，别的网页发同名字消息一律不理。
    /// </summary>
    private async Task PasteImageToBoardAsync()
    {
        try
        {
            var core = TryCore();
            if (core is null) return;
            if (!Uri.TryCreate(Url, UriKind.Absolute, out var u) || !u.IsFile) return;
            var boardDir = Path.GetFullPath(Path.Combine(App.DataRoot, "board")) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(u.LocalPath).StartsWith(boardDir, StringComparison.OrdinalIgnoreCase)) return;

            var data = ClipboardImageDataUrl();
            if (data is null)
            {
                await core.ExecuteScriptAsync(
                    "window.__novaBoardToast && __novaBoardToast('剪贴板里没有图片，用＋图片选一张')");
                return;
            }
            await AddBoardImageAsync(data, uploadToCloud: true, kind: "shot");
        }
        catch { /* 剪贴板被别的程序占用时忽略 */ }
    }

    /// <summary>读剪贴板图片，按 1800px 压成 JPEG data URL；没有图片返回 null。</summary>
    private static string? ClipboardImageDataUrl()
    {
        try
        {
            var img = System.Windows.Clipboard.GetImage();
            if (img is null) return null;
            System.Windows.Media.Imaging.BitmapSource src = img;
            if (src.PixelWidth > 1800)
            {
                var scale = 1800.0 / src.PixelWidth;
                src = new System.Windows.Media.Imaging.TransformedBitmap(
                    src, new System.Windows.Media.ScaleTransform(scale, scale));
            }
            var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(src));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
        }
        catch { return null; }
    }

    /// <summary>题目编辑器「识别图片」：读剪贴板里的题目截图，交给识图模型转成带 LaTeX 的文字。</summary>
    private async Task RecognizeBoardQuestionFromClipboardAsync()
    {
        var core = TryCore();
        if (core is null) return;
        var data = ClipboardImageDataUrl();
        if (data is null)
        {
            await core.ExecuteScriptAsync(
                "window.__novaBoardQStatus && window.__novaBoardQStatus('剪贴板里没有图片：先截图或复制题目图片，再点「识别图片」')");
            return;
        }
        await RecognizeBoardQuestionAsync(data);
    }

    /// <summary>识图并回填到题目编辑框；失败时把原因显示在编辑框下方。</summary>
    private async Task RecognizeBoardQuestionAsync(string dataUrl)
    {
        var core = TryCore();
        if (core is null) return;
        try
        {
            await core.ExecuteScriptAsync(
                "window.__novaBoardQStatus && window.__novaBoardQStatus('正在识别题目…（约 10–40 秒）')");
        }
        catch { return; }
        var (text, error) = await BoardQuestionAi.RecognizeAsync(dataUrl);
        try
        {
            await core.ExecuteScriptAsync(text is null
                ? "window.__novaBoardQStatus && window.__novaBoardQStatus(" +
                  JsonSerializer.Serialize("识别失败：" + error) + ")"
                : "window.__novaBoardQRecognized && window.__novaBoardQRecognized(" +
                  JsonSerializer.Serialize(text) + ")");
        }
        catch { /* 板书页已关掉 */ }
    }

    /// <summary>题目保存后，把这次新加的题同步到云端习题（已有的不重复传）。</summary>
    private async Task UploadBoardQuestionsAsync(string json)
    {
        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(json);
            if (list is null) return;
            foreach (var body in list)
                if (!string.IsNullOrWhiteSpace(body)) await BoardCloudQuestions.PutAsync(body);
        }
        catch { /* 教室里网络不稳时不打断保存 */ }
    }

    /// <summary>独立板书「点名」：打开课堂工具抽人；抽到的名单随后推到黑板（解1～解4 上显示学号姓名）。</summary>
    private void OpenBoardPick()
    {
        var owner = Window.GetWindow(this) ?? Application.Current?.MainWindow;
        if (owner is null) return;
        ClassroomToolsWindow.ShowOrActivate(owner);
        HookBoardRound();                                  // 新开的窗口：先订阅再补推一次当前名单
        _ = PushBoardRoundAsync(ClassroomToolsWindow.CurrentRound);
    }

    /// <summary>只订阅一次：课堂工具每轮抽人变化 → 推给板书页。</summary>
    private void HookBoardRound()
    {
        if (_boardRoundHooked) return;
        _boardRoundHooked = true;
        ClassroomToolsWindow.RoundChanged += OnBoardRoundChanged;
    }

    private void OnBoardRoundChanged(ClassroomToolsWindow.RoundStudent[] names)
        => _ = PushBoardRoundAsync(names);

    /// <summary>把本轮上台名单推给板书页（页面侧的 __novaSetStudents 负责分到各块板书并显示姓名）。</summary>
    private async Task PushBoardRoundAsync(ClassroomToolsWindow.RoundStudent[] names)
    {
        var core = TryCore();
        if (core is null || !IsBoardPage(core.Source)) return;
        try
        {
            var json = JsonSerializer.Serialize(
                (names ?? []).Select(n => new { no = n.No ?? "", name = n.Name ?? "" }));
            await core.ExecuteScriptAsync(
                "window.__novaSetStudents && window.__novaSetStudents(" + json + ")");
        }
        catch { /* 导航间隙执行失败：下次 NavigationCompleted 会再推 */ }
    }

    public void Navigate(string input) => TryCore()?.Navigate(ResolveUrl(input));

    /// <summary>
    /// 板书页「拍照」：起一个收图会话（不弹窗口），把二维码画到页面右下角、底部按钮条上方。
    /// 收起二维码只隐藏卡片，会话继续接收；照片到了顺手更新「已收到 N 张」。
    /// </summary>
    private async Task ShowBoardPhotoOverlayAsync()
    {
        var win = BoardPhoneWindow.EnsureFor(this);
        if (!ReferenceEquals(_boardPhoto, win))
        {
            if (_boardPhoto is not null) _boardPhoto.PhotoAdded -= OnBoardPhotoAdded;
            _boardPhoto = win;
            win.PhotoAdded += OnBoardPhotoAdded;
        }
        await win.StartSessionAsync();
        var core = TryCore();
        if (core is null) return;
        try
        {
            var png = win.Url.Length > 0 ? QrCodeHelper.CreatePng(win.Url, 6) : null;
            var uri = png is null ? "" : "data:image/png;base64," + Convert.ToBase64String(png);
            await core.ExecuteScriptAsync(
                "window.__novaBoardPhotoOpen && window.__novaBoardPhotoOpen(" +
                JsonSerializer.Serialize(uri) + "," +
                JsonSerializer.Serialize(win.Url) + "," +
                JsonSerializer.Serialize(win.Hint) + ")");
        }
        catch { /* 导航间隙执行失败：下次点「拍照」再画 */ }
    }

    private void OnBoardPhotoAdded(int count)
    {
        var core = TryCore();
        if (core is null) return;
        try
        {
            _ = core.ExecuteScriptAsync(
                "window.__novaBoardPhotoStatus && window.__novaBoardPhotoStatus(" + count + ")");
        }
        catch { /* 页面已切走 */ }
    }

    /// <summary>手机输入：把文字插入网页当前焦点输入框（不触发页面其他行为）。</summary>
    public async Task<bool> InsertTextAtFocusAsync(string text)
    {
        var core = TryCore();
        if (core == null) return false;

        var payload = System.Text.Json.JsonSerializer.Serialize(text);
        var script = $$"""
            (function () {
              // 电脑上没点过输入框时，自动挑页面里最大的可见对话输入框（DeepSeek 等的对话框）
              function pick() {
                var list = [].slice.call(document.querySelectorAll('textarea,[contenteditable="true"]'));
                var best = null, bestArea = 0;
                for (var i = 0; i < list.length; i++) {
                  var el = list[i], r = el.getBoundingClientRect();
                  if (r.width < 40 || r.height < 16) continue;
                  var cs = getComputedStyle(el);
                  if (cs.visibility === 'hidden' || cs.display === 'none' || cs.opacity === '0') continue;
                  if (el.disabled || el.readOnly) continue;
                  var a = r.width * r.height;
                  if (a > bestArea) { bestArea = a; best = el; }
                }
                return best;
              }
              var el = document.activeElement;
              var tag = (el && el.tagName ? el.tagName : '').toLowerCase();
              var editable = !!el && (el.isContentEditable || tag === 'input' || tag === 'textarea')
                             && !el.disabled && !el.readOnly;
              if (!editable) el = pick();
              if (!el) return 'no-focus';
              el.focus();
              var value = {{payload}};
              var ok = false;
              try { ok = document.execCommand('insertText', false, value); } catch (e) { ok = false; }
              if (!ok && !el.isContentEditable) {
                try {
                  var start = el.selectionStart == null ? el.value.length : el.selectionStart;
                  var end = el.selectionEnd == null ? start : el.selectionEnd;
                  el.setRangeText(value, start, end, 'end');
                  ok = true;
                } catch (e) { ok = false; }
              }
              if (!ok) return 'not-editable';
              el.dispatchEvent(new Event('input', { bubbles: true }));
              el.dispatchEvent(new Event('change', { bubbles: true }));
              return 'ok';
            })()
            """;

        try
        {
            var result = await core.ExecuteScriptAsync(script);
            return string.Equals(result?.Trim('"'), "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// 消费懒加载地址：内核已就绪则立即导航；未就绪则由 EnsureInitialized 启动的
    /// InitializeAsync 携带待导航地址完成时直接导航（点击/显示即初始化，不丢网页）。
    /// </summary>
    public void NavigatePending()
    {
        if (string.IsNullOrEmpty(PendingUrl)) return;
        if (TryCore() == null) return; // 初始化未完成：末尾会自动消费
        var url = PendingUrl;
        PendingUrl = null;
        Navigate(url);
    }
    /// <summary>后退：恢复的标签 → 导航到自维护历史前一项（重新加载，内容完整）；
    /// 普通标签 → 内核 GoBack（BFCache 秒回，速度快）。指针回移由 SourceChanged 匹配 URL 自动完成。</summary>
    public void GoBack()
    {
        var core = TryCore();
        if (core == null) return;
        if (_restoredHistory)
        {
            if (_historyIndex <= 0) return;
            var url = _history[_historyIndex - 1].Url;
            try { core.Navigate(url); } catch { /* 内核不可用忽略 */ }
            return;
        }
        try { core.GoBack(); } catch { /* 内核不可用忽略 */ }
    }

    /// <summary>前进：恢复的标签 → 导航到自维护历史后一项；普通标签 → 内核 GoForward。</summary>
    public void GoForward()
    {
        var core = TryCore();
        if (core == null) return;
        if (_restoredHistory)
        {
            if (_historyIndex < 0 || _historyIndex >= _history.Count - 1) return;
            var url = _history[_historyIndex + 1].Url;
            try { core.Navigate(url); } catch { /* 内核不可用忽略 */ }
            return;
        }
        try { core.GoForward(); } catch { /* 内核不可用忽略 */ }
    }
    /// <summary>本地 AI 网页翻译批次：逐条翻译，每条完成立刻回传页面（渐进上屏，不等整批）。</summary>
    private async Task TranslateBatchAsync(int id, List<string> texts)
    {
        if (texts.Count == 0) return;
        try
        {
            await LlmClient.TranslateBatchAsync(texts, (idx, zh, ok) =>
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    var core = TryCore();
                    if (core == null) return;
                    // 失败（zh 为空串）也照常回传：页面侧据此安排退避重试，而不是永久跳过该条
                    core.PostWebMessageAsJson(JsonSerializer.Serialize(new
                    {
                        kind = "nova-translate",
                        id,
                        idx,
                        orig = texts[idx],
                        zh,
                    }));
                });
            }, CancellationToken.None);
        }
        catch { /* 服务不可用：页面按原文收尾 */ }
        finally
        {
            _ = Dispatcher.BeginInvoke(() =>
                TryCore()?.PostWebMessageAsJson($"{{\"kind\":\"nova-translate-done\",\"id\":{id}}}"));
        }
    }

    public void Reload() => TryCore()?.Reload();
    public void Stop() => TryCore()?.Stop();

    /// <summary>主动把当前档案的 NTP 卡片推给新标签页（切换账号档案后即时生效，避免显示上一账号的网址）。</summary>
    public void PushNtpCards()
    {
        if (Url?.Contains("ntp.html", StringComparison.OrdinalIgnoreCase) != true) return;
        try
        {
            TryCore()?.PostWebMessageAsJson("{\"kind\":\"ntp-cards\",\"cards\":" + NtpCards.ToJson() + "}");
        }
        catch { /* 页面未就绪时忽略，页面加载后会自行请求 */ }
    }

    // ==================== 阅读模式 ====================

    /// <summary>本地阅读页地址（?r=1 仅作标记，便于识别）；带配色/栏宽/字号偏好：配色留空则跟随浏览器主题。</summary>
    private static string ReaderPageUrl
    {
        get
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "reader.html").Replace('\\', '/');
            var theme = string.IsNullOrEmpty(AppSettings.ReaderThemeId) ? ThemeManager.Id : AppSettings.ReaderThemeId;
            return "file:///" + path + "?r=1&theme=" + theme
                + "&w=" + AppSettings.ReaderColumnWidthEm
                + "&fs=" + AppSettings.ReaderFontScalePct;
        }
    }

    private static bool IsReaderUrl(string u)
        => u.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)
           && u.Contains("/reader.html", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 进入阅读模式：在当前页面执行正文提取 → 导航到本地 reader 页（导航完成后注入正文）。
    /// 提取失败（页面无可读正文 / 导航间隙）返回 false，页面不动。
    /// </summary>
    public async Task<bool> EnterReaderModeAsync()
    {
        var core = TryCore();
        if (core == null) return false;
        if (IsReaderUrl(core.Source)) return true; // 已在阅读模式
        try
        {
            var json = await core.ExecuteScriptAsync(ExtractArticleScript);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean()) return false;

            _readerOriginalUrl = core.Source;
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                url = _readerOriginalUrl,
                title = Prop(doc.RootElement, "title") ?? "",
                siteName = Prop(doc.RootElement, "siteName") ?? "",
                byline = Prop(doc.RootElement, "byline") ?? "",
                prevUrl = Prop(doc.RootElement, "prevUrl") ?? "",
                nextUrl = Prop(doc.RootElement, "nextUrl") ?? "",
                content = Prop(doc.RootElement, "content") ?? ""
            });
            _pendingReaderPayload = payload;
            _readerLastPayload = payload; // 留存快照：阅读偏好变更导致重导航时重新注入
            ShowReaderTransition(); // 收起当前页，避免空白阅读页闪现
            core.Navigate(ReaderPageUrl);
            return true;
        }
        catch
        {
            return false; // 页面未就绪 / 导航间隙：忽略
        }
    }

    /// <summary>退出阅读模式：阅读页是历史里的前进项，返回即可还原原文页面。</summary>
    public void ExitReaderMode()
    {
        var core = TryCore();
        if (core == null) return;
        if (IsReaderUrl(core.Source) && core.CanGoBack) core.GoBack();
        _readerOriginalUrl = null;
        _pendingReaderPayload = null;
        _readerLastPayload = null;
    }

    /// <summary>
    /// 阅读偏好（配色/栏宽/字号）变更后即时应用：当前标签处于阅读模式则带新参数
    /// 重新导航，NavigationCompleted 用留存快照再次注入正文（不丢内容）。
    /// </summary>
    public void ApplyReaderPrefs()
    {
        var core = TryCore();
        if (core == null || !IsReaderUrl(core.Source)) return;
        if (_readerLastPayload == null) return; // 尚未成功进入过阅读模式（无正文可注入）
        _pendingReaderPayload = _readerLastPayload;
        _autoReaderAfterLoad = false; // 偏好重导航不应触发翻章流程
        ShowReaderTransition();
        core.Navigate(ReaderPageUrl);
    }

    /// <summary>阅读页顶栏快捷按钮的偏好回报：校验后写入 AppSettings 并落盘（该页内已即时生效，无需重导航）。</summary>
    private void HandleReaderPref(System.Text.Json.JsonElement root)
    {
        if (root.TryGetProperty("theme", out var tEl) && tEl.GetString() is string t
            && Array.IndexOf(AppSettings.ReaderThemeIds, t) >= 0)
            AppSettings.ReaderThemeId = t;
        if (root.TryGetProperty("w", out var wEl))
            AppSettings.ReaderColumnWidthEm = Math.Clamp(wEl.GetInt32(), 0, 120);
        if (root.TryGetProperty("fs", out var fsEl))
            AppSettings.ReaderFontScalePct = Math.Clamp(fsEl.GetInt32(), 80, 160);
        AppSettings.Save();
    }

    /// <summary>
    /// 阅读模式翻章（起点等小说站）：导航到新章节地址，等它加载完成后
    /// （NavigationCompleted 里 _autoReaderAfterLoad）自动提取并再次进入阅读模式，
    /// 实现"右箭头下一章 / 左箭头上一章"的连续阅读。提取失败则停留在普通章节页。
    /// </summary>
    private void AutoReaderChapter(string url)
    {
        if (string.IsNullOrEmpty(url)) return;
        _autoReaderAfterLoad = true;
        ShowReaderTransition(); // 换章：先收起原网页，加载与提取全程不可见
        Navigate(url);
    }

    // ===== 阅读模式过渡（防闪屏） =====

    /// <summary>过渡期间收起 WebView：换章 / 进阅读模式时先隐藏网页，直到阅读页正文
    /// 注入完成（或提取失败）再放出来，避免原网页 / 空白阅读页在切换瞬间闪现。</summary>
    private void ShowReaderTransition()
    {
        WebView.Visible = false;
        ReaderTransition.Visibility = Visibility.Visible;
    }

    private void HideReaderTransition()
    {
        WebView.Visible = true;
        ReaderTransition.Visibility = Visibility.Collapsed;
    }

    // ===== 后台标签节流（挂起 / 唤醒） =====

    /// <summary>
    /// 挂起标签（浏览器"休眠标签页"）：暂停脚本定时器与动画、最小化 CPU 占用，
    /// 内存可被系统回收复用。要求控制器不可见（后台标签已 Collapsed，天然满足）。
    /// 切回时 Resume() 立即恢复，页面状态原样保留。
    /// </summary>
    public async Task<bool> SuspendAsync()
    {
        var core = TryCore();
        if (core == null || core.IsSuspended || IsVisible) return false;
        // 加载中 / 阅读模式过渡期不挂起，否则流程被冻结
        if (IsLoading || _autoReaderAfterLoad || _pendingReaderPayload != null) return false;
        if (DateTime.Now < _suspendRetryAt) return false;
        try
        {
            if (await core.TrySuspendAsync())
            {
                _suspendRetryAt = default;
                return true;
            }
            // 返回 false：页面正在播放音频 / 占用 WebSocket 等，暂不能挂起，稍后重试
            _suspendRetryAt = DateTime.Now.AddSeconds(30);
            return false;
        }
        catch (Exception)
        {
            // IsVisible 尚未同步到内核（瞬时状态）：下一轮节流再试
            return false;
        }
    }

    /// <summary>唤醒挂起的标签（选中 / 显示时立即调用，页面状态原样恢复）。</summary>
    public void Resume()
    {
        _suspendRetryAt = default;
        var core = TryCore();
        if (core is not { IsSuspended: true }) return;
        try { core.Resume(); }
        catch { /* 内核不可用则忽略 */ }
    }

    /// <summary>清除本标签的浏览数据：Cookie / 缓存 / 存储等（WebView2 全站）+ 自维护的历史链。</summary>
    public async Task ClearBrowsingDataAsync()
    {
        _history.Clear();
        _historyIndex = -1;
        NavigationStateChanged?.Invoke(this, EventArgs.Empty); // 刷新后退/前进按钮
        var core = TryCore();
        if (core is null) return;
        try
        {
            await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllSite);
        }
        catch { /* 内核不可用 / 挂起中：下次再清 */ }
    }

    public void Dispose()
    {
        if (_boardRoundHooked)
        {
            ClassroomToolsWindow.RoundChanged -= OnBoardRoundChanged;
            _boardRoundHooked = false;
        }
        if (_boardPhoto is not null)
        {
            _boardPhoto.PhotoAdded -= OnBoardPhotoAdded;
            _boardPhoto.End();
            _boardPhoto = null;
        }
        WebView.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 设置面板改了广告猎手开关后调用：实时切换元素隐藏状态。
    /// 请求级拦截每次请求都实时读开关，无需额外处理。
    /// </summary>
    public async Task ApplyAdBlockSettingAsync()
    {
        if (TryCore() is not { } core) return;
        var flag = AppSettings.AdBlockEnabled ? "true" : "false";
        try
        {
            await core.ExecuteScriptAsync(
                $"window.__novaAdHideEnabled = {flag}; window.__novaAdHideApply && window.__novaAdHideApply();");
        }
        catch { /* 导航间隙偶发执行失败可忽略，新页面注入脚本时按开关应用 */ }
    }

    /// <summary>
    /// 应用页面偏好（列宽限制 / 默认字号 / 最小字号 / 页面字体）。
    /// 读取 AppSettings 当前值；被注入的 PagePrefsScript 在每个新文档创建时自动套用，
    /// 这里负责"当前已打开的页面"实时生效。
    /// </summary>
    public async Task ApplyPagePrefsAsync()
    {
        // WebView 加载空白区底色跟随背景色调（未选染色时为纯白，避免黑字深底不可读）
        var tint = AppSettings.PageBgTint.ColorHex;
        try
        {
            WebView.DefaultBackgroundColor = ParseHexColor(tint) ?? System.Drawing.Color.White;
        }
        catch { /* 控件尚未就绪可忽略 */ }

        if (TryCore() is not { } core) return;
        try
        {
            var prefs = System.Text.Json.JsonSerializer.Serialize(new
            {
                maxWidth = AppSettings.MaxPageWidth,
                fontSize = AppSettings.PageFontSize,
                minFontSize = AppSettings.MinPageFontSize,
                fontFamily = AppSettings.PageFontFamily,
                bgTint = tint ?? ""
            });
            await core.ExecuteScriptAsync(
                $"window.__novaPagePrefs = {prefs}; window.__novaPrefsApply && window.__novaPrefsApply();");
        }
        catch { /* 导航间隙忽略，新页面注入时会按当前设置应用 */ }
    }

    /// <summary>解析 #RRGGBB 色值；null / 非法格式返回 null。</summary>
    private static System.Drawing.Color? ParseHexColor(string? hex)
    {
        if (string.IsNullOrEmpty(hex)) return null;
        try
        {
            var h = hex.TrimStart('#');
            return System.Drawing.Color.FromArgb(
                Convert.ToInt32(h.Substring(0, 2), 16),
                Convert.ToInt32(h.Substring(2, 2), 16),
                Convert.ToInt32(h.Substring(4, 2), 16));
        }
        catch { return null; }
    }

    /// <summary>
    /// 转交自研下载引擎：先从 WebView2 CookieManager 取目标 URL 的 Cookie（登录态必需），
    /// 再异步启动分段下载任务。
    /// </summary>
    private async void StartEngineDownloadAsync(string url, string path)
    {
        string? cookieHeader = null;
        try
        {
            var cookies = await WebView.CoreWebView2.CookieManager.GetCookiesAsync(url);
            if (cookies != null && cookies.Count > 0)
                cookieHeader = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
        }
        catch { /* 拿不到 Cookie 就匿名下载 */ }
        // Referer 必须带上：不少图片/文件 CDN 会拒绝没有来源页的直连请求（403）
        DownloadManager.Start(url, path, AppSettings.DownloadSegments, cookieHeader,
            WebView.Source?.ToString());
    }

    /// <summary>
    /// 整页截图（右键）。Chromium 整页捕获的机制是"临时把视口扩到整个内容大小再渲染"，
    /// 必然引起一次页面重排（闪烁）——这是内核固有行为，Chrome DevTools / Playwright
    /// 的 fullPage 同样如此，无法完全消除。优先用 captureBeyondViewport（部分内核无需
    /// 显式撑视口），尺寸不足才回退显式撑视口。
    /// </summary>
    public async Task<byte[]?> CaptureFullPageAsync()
    {
        var (png, _, _) = await CaptureFullPageCoreAsync();
        return png;
    }

    /// <summary>整页捕获核心：返回 PNG + 内容 CSS 尺寸（供选区裁剪换算比例）。失败返回 (null,0,0)。</summary>
    private async Task<(byte[]? Png, double CssW, double CssH)> CaptureFullPageCoreAsync()
    {
        var core = TryCore();
        if (core is null) return (null, 0, 0);
        try
        {
            // 1. 内容尺寸（contentSize 单位 CSS px）
            var layout = await core.CallDevToolsProtocolMethodAsync("Page.getLayoutMetrics", "{}");
            using var doc = System.Text.Json.JsonDocument.Parse(layout);
            if (!doc.RootElement.TryGetProperty("contentSize", out var size)) return (null, 0, 0);
            var w = Math.Ceiling(size.GetProperty("width").GetDouble());
            var h = Math.Ceiling(size.GetProperty("height").GetDouble());
            if (w <= 0 || h <= 0) return (null, 0, 0);

            // 2. 优先 captureBeyondViewport；部分内核无 clip 时只截视口（尺寸不足）→ 撑视口兜底
            var png = await CaptureBeyondViewportAsync();
            if (png != null && PngSize(png) is (int pw, int ph) && pw >= w * 0.99 && ph >= h * 0.99)
                return (png, w, h);

            var overrideJson = $"{{\"width\":{w},\"height\":{h},\"deviceScaleFactor\":1,\"mobile\":false}}";
            await core.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride", overrideJson);
            try
            {
                return (await CaptureBeyondViewportAsync(), w, h);
            }
            finally
            {
                await core.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}");
            }
        }
        catch { return (null, 0, 0); }
    }

    /// <summary>captureBeyondViewport 截图：Chrome 忽略窗口约束，按文档完整内容渲染。</summary>
    private async Task<byte[]?> CaptureBeyondViewportAsync()
    {
        var core = TryCore();
        if (core is null) return null;
        var shot = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot",
            "{\"format\":\"png\",\"fromSurface\":true,\"captureBeyondViewport\":true}");
        return Base64ToPng(shot);
    }

    /// <summary>直接读 PNG 头（IHDR chunk）拿像素尺寸，无需完整解码。</summary>
    private static (int W, int H)? PngSize(byte[] png)
    {
        // PNG: 8 字节签名 + IHDR 长度(4) + "IHDR"(4) + 宽(4) + 高(4)
        if (png.Length < 24 || png[0] != 0x89 || png[1] != 0x50) return null;
        var w = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        var h = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        return w > 0 && h > 0 ? (w, h) : null;
    }

    /// <summary>
    /// 资源嗅探：收集当前页面加载过的图片/视频/音频（performance 资源表 + DOM 元素）。
    /// 返回的元素含 URL / 类型 / 名称 / 尺寸 / 传输大小，供嗅探窗口展示与一键下载。
    /// </summary>
    public async Task<IReadOnlyList<PageResource>> GetPageResourcesAsync()
    {
        var core = TryCore();
        if (core is null) return Array.Empty<PageResource>();
        try
        {
            var json = await core.ExecuteScriptAsync(SniffScript);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
                return Array.Empty<PageResource>();
            var list = new List<PageResource>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var url = el.GetProperty("u").GetString();
                var type = el.GetProperty("t").GetString();
                if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(type)) continue;
                list.Add(new PageResource(
                    url, type,
                    Prop(el, "n") ?? "",
                    PropInt(el, "w"), PropInt(el, "h"), PropLong(el, "s")));
            }
            return list;
        }
        catch
        {
            return Array.Empty<PageResource>(); // 页面未就绪 / 导航间隙：返回空列表
        }
    }

    /// <summary>取指定 URL 域名的 Cookie（下载资源时带上，绕过防盗链 / 登录限制）。</summary>
    public async Task<string> GetCookieHeaderAsync(string url)
    {
        var core = TryCore();
        if (core is null) return "";
        try
        {
            var cookies = await core.CookieManager.GetCookiesAsync(url);
            var parts = new List<string>();
            foreach (var c in cookies) parts.Add($"{c.Name}={c.Value}");
            return string.Join("; ", parts);
        }
        catch
        {
            return "";
        }
    }

    private static string? Prop(System.Text.Json.JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
            ? v.GetString() : null;

    private static int PropInt(System.Text.Json.JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number
            ? v.GetInt32() : 0;

    private static long PropLong(System.Text.Json.JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number
            ? v.GetInt64() : 0;

    private static byte[]? Base64ToPng(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("data", out var data) &&
               data.ValueKind == System.Text.Json.JsonValueKind.String
            ? Convert.FromBase64String(data.GetString()!)
            : null;
    }

    /// <summary>手机输入：网页里点进可编辑元素时通知外壳，外壳据此决定文字填给谁。</summary>
    private const string InputFocusWatchScript = """
        (function () {
          if (window.__novaInputFocusWatch) return;
          window.__novaInputFocusWatch = true;
          document.addEventListener('focusin', function (e) {
            var el = e.target;
            if (!el) return;
            var tag = (el.tagName || '').toLowerCase();
            if (tag === 'input' || tag === 'textarea' || el.isContentEditable) {
              if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage('nova-input-focus');
            }
          }, true);
        })();
        """;

    /// <summary>
    /// 鼠标手势脚本（Maxthon 灵魂）：按住右键画线，松开后把识别出的动作名 postMessage 给外壳。
    /// 方向约定：←后退 →前进 ↓刷新 ↑停止 ↓→关闭标签 ↑↓新建标签。
    /// 注入到每个页面的 document 创建时，靠 window.__novaGesture 防止重复绑定。
    /// </summary>
    private const string GestureScript = """
        (function () {
          if (window.__novaGesture) return;
          window.__novaGesture = true;

          const SVG_NS = 'http://www.w3.org/2000/svg';
          const MIN_DIST = 30;   // 最小手势位移(px)，小于则视为普通右键点击
          const STEP = 12;       // 方向采样步长，压缩抖动

          let active = false;
          let points = [];
          let overlay = null;
          let line = null;
          let blockMenu = false;   // 手势成功后才阻止右键菜单

          function dirName(dx, dy) {
            if (Math.abs(dx) >= Math.abs(dy)) return dx > 0 ? 'right' : 'left';
            return dy > 0 ? 'down' : 'up';
          }

          function recognize() {
            if (points.length < 2) return null;
            const first = points[0], last = points[points.length - 1];
            if (Math.hypot(last.x - first.x, last.y - first.y) < MIN_DIST) return null;

            const dirs = [];
            let prev = first;
            for (let i = 1; i < points.length; i++) {
              const p = points[i];
              if (Math.hypot(p.x - prev.x, p.y - prev.y) < STEP) continue;
              const d = dirName(p.x - prev.x, p.y - prev.y);
              if (dirs[dirs.length - 1] !== d) dirs.push(d);
              prev = p;
            }
            const key = dirs.join('-');
            const map = {
              'left': 'back', 'right': 'forward',
              'down': 'reload', 'up': 'stop',
              'down-right': 'close', 'up-down': 'newtab'
            };
            return map[key] || null;
          }

          // 画圈手势（退出登录）：足够大、接近圆、首尾闭合、累计转角 ≥ 300°，只认一个方向。
          function turnTotal(pts) {
            let total = 0, prev = null;
            for (let i = 1; i < pts.length; i++) {
              const dx = pts[i].x - pts[i - 1].x, dy = pts[i].y - pts[i - 1].y;
              if (Math.hypot(dx, dy) < 6) continue;
              if (prev) total += Math.atan2(prev.x * dy - prev.y * dx, prev.x * dx + prev.y * dy);
              prev = { x: dx, y: dy };
            }
            return total;
          }

          function isCircle(pts) {
            if (pts.length < 24) return false;
            let minX = 1e9, maxX = -1e9, minY = 1e9, maxY = -1e9, len = 0;
            for (let i = 0; i < pts.length; i++) {
              const p = pts[i];
              if (p.x < minX) minX = p.x;
              if (p.x > maxX) maxX = p.x;
              if (p.y < minY) minY = p.y;
              if (p.y > maxY) maxY = p.y;
              if (i) len += Math.hypot(p.x - pts[i - 1].x, p.y - pts[i - 1].y);
            }
            const w = maxX - minX, h = maxY - minY, d = Math.max(w, h);
            if (d < 180 || d > 1400) return false;            // 太小是写字/批注，太大是乱划
            if (Math.min(w, h) < d * 0.45) return false;      // 扁长轨迹不是圆
            // 用包围盒椭圆的周长（Ramanujan 近似）判断“绕了一圈”，手画椭圆也算圆
            const ea = w / 2, eb = h / 2, eh = ((ea - eb) / (ea + eb)) ** 2;
            const perimeter = Math.PI * (ea + eb) * (1 + 3 * eh / (10 + Math.sqrt(4 - 3 * eh)));
            if (len < perimeter * 0.85) return false;
            const f = pts[0], l = pts[pts.length - 1];
            if (Math.hypot(l.x - f.x, l.y - f.y) > d * 0.35) return false; // 首尾要闭合
            return Math.abs(turnTotal(pts)) >= Math.PI * 1.7; // ≥ 306°
          }

          function removeOverlay() {
            if (overlay && overlay.parentNode) overlay.parentNode.removeChild(overlay);
            overlay = null; line = null;
          }

          function updateLine() {
            if (!line) return;
            let s = '';
            for (const p of points) s += (s ? ' ' : '') + p.x + ',' + p.y;
            line.setAttribute('points', s);
          }

          document.addEventListener('mousedown', (e) => {
            if (e.button !== 2) return;
            active = true;
            blockMenu = true;   // 按下瞬间就屏蔽菜单，覆盖整个拖拽过程（拖拽中 contextmenu 也会触发）
            points = [];
            overlay = document.createElementNS(SVG_NS, 'svg');
            overlay.setAttribute('style', 'position:fixed;left:0;top:0;width:100%;height:100%;z-index:2147483647;pointer-events:none;');
            line = document.createElementNS(SVG_NS, 'polyline');
            line.setAttribute('fill', 'none');
            line.setAttribute('stroke', '#8AB4F8');
            line.setAttribute('stroke-width', '2.5');
            line.setAttribute('stroke-linecap', 'round');
            line.setAttribute('stroke-linejoin', 'round');
            overlay.appendChild(line);
            document.documentElement.appendChild(overlay);
            points.push({ x: e.clientX, y: e.clientY });
            e.preventDefault();
          }, true);

          document.addEventListener('mousemove', (e) => {
            if (!active) return;
            points.push({ x: e.clientX, y: e.clientY });
            updateLine();
          }, true);

          document.addEventListener('mouseup', (e) => {
            if (!active || e.button !== 2) return;
            active = false;
            // 先认画圈：命中就退出登录，不再按方向手势处理
            const action = isCircle(points) ? 'logout' : recognize();
            removeOverlay();
            const moved = points.length >= 2 &&
              Math.hypot(points[points.length - 1].x - points[0].x,
                         points[points.length - 1].y - points[0].y) > 10;
            points = [];
            if (action) {
              if (window.chrome && window.chrome.webview) {
                window.chrome.webview.postMessage(action);
              }
            }
            // 按住右键移动过（哪怕手势没识别成功）→ 是"手势尝试"，吞掉菜单；
            // 几乎没动的右键单击 → 恢复网页菜单。
            blockMenu = moved;
          }, true);

          // 手势期间吞掉右键菜单：preventDefault 拦浏览器默认菜单，
          // stopImmediatePropagation 拦网页自定义 oncontextmenu 菜单（它们在目标阶段执行）。
          // 普通右键点击（blockMenu=false）则两样都不做，网页菜单照常。
          document.addEventListener('contextmenu', (e) => {
            if (blockMenu) {
              e.preventDefault();
              e.stopImmediatePropagation();
            }
          }, true);

          // 触摸屏（教室一体机）：三指画圈退出登录。
          // 以前是单指画圈——可课堂上老师用手指 / 笔圈一个图形、圈一段解答太常见，
          // 直径一过 180px 就被判成「退出登录」，账号在讲题途中被踢掉（手机随后显示电脑离线）。
          // 现在单指 / 笔的触摸完全不参与；必须三指同时按下、三指中心画出完整的圈才退出。
          // 鼠标右键画圈（电脑）保持原样。
          let tActive = false, tPoints = [], tIds = [], tPos = {}, tTakeover = false, lastLogout = 0;

          function postLogout() {
            const now = Date.now();
            if (now - lastLogout < 1500) return;
            lastLogout = now;
            if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage('logout');
          }

          function resetTouch() {
            tActive = false; tTakeover = false;
            tPoints = []; tIds = []; tPos = {};
          }

          function pushTouchCenter() {
            let x = 0, y = 0;
            for (const id of tIds) {
              const p = tPos[id];
              if (!p) return;
              x += p.x; y += p.y;
            }
            tPoints.push({ x: x / tIds.length, y: y / tIds.length });
          }

          document.addEventListener('touchstart', (e) => {
            // 只有「恰好三指」才进入手势：两指是缩放 / 滚动，单指是书写 / 圈图
            if (e.touches.length !== 3) { resetTouch(); return; }
            tActive = true; tTakeover = false;
            tPoints = []; tIds = []; tPos = {};
            for (const t of e.touches) {
              tIds.push(t.identifier);
              tPos[t.identifier] = { x: t.clientX, y: t.clientY };
            }
          }, { capture: true, passive: true });

          document.addEventListener('touchmove', (e) => {
            if (!tActive) return;
            for (const t of e.changedTouches) {
              if (tPos[t.identifier]) tPos[t.identifier] = { x: t.clientX, y: t.clientY };
            }
            pushTouchCenter();
            if (!tTakeover && tPoints.length > 10 && Math.abs(turnTotal(tPoints)) > Math.PI / 4) tTakeover = true;
            // 三指画圈的这段时间别让页面同时缩放 / 滚动
            if (tTakeover && e.cancelable) e.preventDefault();
          }, { capture: true, passive: false });

          document.addEventListener('touchend', (e) => {
            if (!tActive) return;
            let left = 0;
            for (const t of e.touches) if (tPos[t.identifier]) left++;
            if (left > 0) return;   // 还有手指没抬：等全部抬起再判定
            const pts = tPoints.slice();
            resetTouch();
            if (isCircle(pts)) postLogout();
          }, { capture: true, passive: true });

          document.addEventListener('touchcancel', resetTouch, { capture: true, passive: true });
        })();
        """;

    /// <summary>
    /// 超级拖拽脚本（Maxthon 灵魂）：
    /// - 链接：按下即拖（一次拖拽），松开 → 新标签打开；
    /// - 文字：二次拖拽——先正常选中文字（变蓝）→ 松开无事 → 再按住已选中的文字拖动
    ///   （选中文本虚影跟随鼠标）→ 松开 → 搜索引擎搜索。
    /// 链接拖拽显示提示气泡；文字拖拽显示被拖文字的虚影。识别成功通过 postMessage(JSON) 通知外壳。
    /// </summary>
    private const string DragScript = """
        (function () {
          if (window.__novaDrag) return;
          window.__novaDrag = true;

          const DRAG_THRESHOLD = 6;  // 移动超过该距离(px)才算"拖"
          let drag = null;           // 当前拖拽状态
          let bubble = null;         // 链接拖拽的提示气泡
          let ghost = null;          // 文字拖拽的跟随虚影
          let justDragged = false;   // 刚发生过拖拽：抑制随后必然触发的 click

          function showBubble(text, x, y) {
            if (!bubble) {
              bubble = document.createElement('div');
              bubble.setAttribute('style',
                'position:fixed;z-index:2147483647;pointer-events:none;' +
                'background:#171D24;color:#C7D0DA;font:12px/1.6 "Segoe UI",sans-serif;' +
                'padding:2px 10px;border-radius:4px;border:1px solid #313B48;' +
                'box-shadow:0 2px 8px rgba(0,0,0,.35);white-space:nowrap;');
              document.documentElement.appendChild(bubble);
            }
            bubble.textContent = text;
            bubble.style.left = (x + 10) + 'px';
            bubble.style.top = (y + 12) + 'px';
          }

          function hideBubble() {
            if (bubble) { bubble.remove(); bubble = null; }
          }

          function showGhost(text, x, y) {
            if (!text) return;
            hideGhost();
            ghost = document.createElement('div');
            ghost.setAttribute('style',
              'position:fixed;z-index:2147483646;pointer-events:none;' +
              'color:#C7D0DA;font:13px/1.5 "Segoe UI",sans-serif;opacity:.85;' +
              'padding:2px 8px;border-radius:4px;border:1px solid #8AB4F8;' +
              'background:rgba(23,29,36,.82);white-space:nowrap;' +
              'max-width:45vw;overflow:hidden;text-overflow:ellipsis;');
            ghost.textContent = text;
            document.documentElement.appendChild(ghost);
            moveGhost(x, y);
          }

          function moveGhost(x, y) {
            if (!ghost) return;
            ghost.style.left = (x + 12) + 'px';
            ghost.style.top = (y + 14) + 'px';
          }

          function hideGhost() {
            if (ghost) { ghost.remove(); ghost = null; }
          }

          function send(obj) {
            if (window.chrome && window.chrome.webview) {
              window.chrome.webview.postMessage(JSON.stringify(obj));
            }
          }

          // 鼠标按下位置是否落在当前选中区域内（且选区非空）
          function isPointInSelection(x, y) {
            const sel = window.getSelection();
            if (!sel || sel.isCollapsed) return false;
            if (!sel.toString().trim()) return false;
            // 策略1：caretRangeFromPoint 精确判定（选区跨 iframe 等会抛异常，已保护）
            try {
              const caret = document.caretRangeFromPoint ? document.caretRangeFromPoint(x, y) : null;
              if (caret) {
                for (let i = 0; i < sel.rangeCount; i++) {
                  const r = sel.getRangeAt(i);
                  if (r.collapsed) continue;
                  if (r.compareBoundaryPoints(Range.START_TO_END, caret) <= 0 &&
                      r.compareBoundaryPoints(Range.END_TO_START, caret) >= 0) return true;
                }
              }
            } catch (_) { /* 降级到策略2 */ }
            // 策略2：选区外接矩形兜底。宁可误判为"在选区内"启动超拽，
            // 也不能漏判——漏判会让浏览器原生拖拽抢跑（大圈 + 松开无响应）。
            for (let i = 0; i < sel.rangeCount; i++) {
              const rect = sel.getRangeAt(i).getBoundingClientRect();
              if (rect && rect.width > 0 && rect.height > 0 &&
                  x >= rect.left && x <= rect.right && y >= rect.top && y <= rect.bottom) return true;
            }
            return false;
          }

          document.addEventListener('mousedown', (e) => {
            if (e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey) return;
            // 输入框/可编辑区域内不启用超拽，避免干扰文字编辑
            const t = e.target;
            if (t && (t.tagName === 'INPUT' || t.tagName === 'TEXTAREA' || t.isContentEditable)) return;
            // 可拖拽元素（如 NTP 卡片 draggable=true）让位给页面自己的 HTML5 拖拽排序，超拽不介入
            if (t && t.closest && t.closest('[draggable="true"]')) return;
            const a = e.target.closest ? e.target.closest('a[href]') : null;
            const link = a ? (a.href || '') : '';
            drag = {
              x: e.clientX, y: e.clientY,
              // 链接：按下即拖（一次拖拽）
              link: link && !/^(javascript:|#)/.test(link) ? link : null,
              // 文字：只有按在"已选中"区域内才启动（二次拖拽：先选后拖）
              text: null,
              active: false
            };
            if (!drag.link) {
              const selText = (window.getSelection() || '').toString().trim();
              if (selText && isPointInSelection(e.clientX, e.clientY)) {
                drag.text = selText.slice(0, 200);
                // 阻止浏览器收起选区 / 启动原生拖拽，把这次操作留给超拽
                e.preventDefault();
              } else {
                drag = null; // 普通新建选区，完全交给浏览器
              }
            }
          }, true);

          document.addEventListener('mousemove', (e) => {
            if (!drag) return;
            if (!drag.active) {
              if (Math.hypot(e.clientX - drag.x, e.clientY - drag.y) < DRAG_THRESHOLD) return;
              drag.active = true;
              // 阻止浏览器默认拖拽（比如拖链接到地址栏/新标签会覆盖导航）
              e.preventDefault();
              if (drag.link) showBubble('在标签页打开', e.clientX, e.clientY);
              else showGhost(drag.text || '', e.clientX, e.clientY);
            } else if (drag.link) {
              showBubble('在标签页打开', e.clientX, e.clientY);
            } else {
              moveGhost(e.clientX, e.clientY); // 虚影跟随鼠标
            }
          }, true);

          document.addEventListener('mouseup', (e) => {
            if (!drag) return;
            const d = drag; drag = null;
            hideBubble(); hideGhost();
            if (!d.active) return;  // 没拖：链接=普通点击，文字=选完字松手，都交给浏览器
            justDragged = true;

            if (d.link) {
              send({ kind: 'open-link', url: d.link });
            } else {
              const sel = (window.getSelection() || '').toString().trim();
              const query = (sel || d.text || '').slice(0, 200);
              if (query) send({ kind: 'search', query: query });
              window.getSelection().removeAllRanges();
            }
          }, true);

          // 按下已选文字/链接拖动时，浏览器原生的 HTML5 拖拽（dragstart）会抢跑：
          // 一旦进入原生拖拽模式，mousemove/mouseup 就不再派发给我们，还会显示
          // 系统拖拽光标。趁 drag 还在（我们正要超拽）立刻拦掉它。
          document.addEventListener('dragstart', (e) => {
            if (drag) {
              e.preventDefault();
              e.stopImmediatePropagation();
            }
          }, true);

          // 兜底：万一浏览器原生拖拽仍然抢跑（拖拽模式下 mouseup 不再派发），
          // dragend 必然触发，用它完成搜索/开链接，保证松开左键必有响应。
          document.addEventListener('dragend', (e) => {
            if (!drag) return;
            const d = drag; drag = null;
            hideBubble(); hideGhost();
            if (!d.active) return;
            justDragged = true;
            if (d.link) {
              send({ kind: 'open-link', url: d.link });
            } else {
              const sel = (window.getSelection() || '').toString().trim();
              const query = (sel || d.text || '').slice(0, 200);
              if (query) send({ kind: 'search', query: query });
              window.getSelection().removeAllRanges();
            }
          }, true);

          // 拖拽松开后浏览器总会补发一个 click，阻止它，避免链接被点开/文字被点中
          document.addEventListener('click', (e) => {
            if (justDragged) {
              justDragged = false;
              e.preventDefault();
              e.stopImmediatePropagation();
            }
          }, true);
        })();
        """;

    /// <summary>
    /// 广告元素隐藏脚本：注入 CSS 规则把常见广告元素（类名/id 特征，保守选择避免误伤）
    /// 直接 display:none。CSS 选择器由浏览器原生应用，动态加载的广告也能自动隐藏，
    /// 无需 MutationObserver。通过 window.__novaAdHideEnabled 控制开关，
    /// window.__novaAdHideApply() 重新应用。与请求级拦截互补：请求拦截掐断广告网络请求，
    /// 这里隐藏页面里已经渲染的广告占位元素。
    /// </summary>
    private const string AdHideScript = """
        (function () {
          if (window.__novaAdHide) return;
          window.__novaAdHide = true;

          var css = [
            // 常见 id 特征（广告位/容器）
            '#ads', '#ad', '#adbox', '#advert', '#advertise', '#advertisement',
            '#adsense', '#adwrap', '#adv', '#ad_top', '#ad_bottom', '#ad_left', '#ad_right',
            '[id^="ad_"]', '[id^="ad-"]', '[id^="ads_"]', '[id^="ads-"]',
            '[id^="advert"]', '[id*="advert"]', '[id^="ggad"]', '[id^="gbanner"]',
            // 常见 class 特征（类选择器按空格分词精确匹配，.ads 不会误伤 "downloads" 之类）
            '.ad', '.ads', '.adbox', '.advert', '.ad-banner', '.banner-ad', '.adsbygoogle',
            '.ad-container', '.ad_wrap', '.adWrap', '.advertise', '.ad-area', '.adArea',
            '.ad-inner', '.ad-item', '.ad-slot', '.adSlot', '.ads-list', '.ads-row',
            '.advertisement', '.ad-wrap', '.adv-box', '.adv_banner', '.advArea',
            '.ggad', '.gg-box', '.gg-wrap', '.gbanner', '.adsense',
            '.sponsor', '.sponsored', '.sponsors',
            '[class*="ad-"]', '[class*="ads-"]', '[class*="advert"]',
            '[class*="ad_b"]', '[class*="gg-"]', '[class*="sponsor"]'
          ].join(',\n');

          function apply() {
            var enabled = window.__novaAdHideEnabled !== false;
            var style = document.getElementById('nova-ad-hide-style');
            if (!style) {
              style = document.createElement('style');
              style.id = 'nova-ad-hide-style';
              (document.head || document.documentElement).appendChild(style);
            }
            style.textContent = enabled ? css + ' { display: none !important; }' : '';
          }

          window.__novaAdHideEnabled = true;
          window.__novaAdHideApply = apply;
          apply();
        })();
        """;

    /// <summary>
    /// 音频状态监听脚本：页面有 video/audio 播放（未静音、音量>0）时 postMessage 上报
    /// {kind:'nova-audio', playing}，供外壳在标签栏显示喇叭图标 / 自动识别播放中标签。
    /// 事件驱动（play/pause/ended/volumechange/emptied），零轮询成本。
    /// </summary>
    private const string AudioWatchScript = """
        (function () {
          if (window.__novaAudioWatch) return;
          window.__novaAudioWatch = true;
          function check() {
            var playing = false;
            var els = document.querySelectorAll('video,audio');
            for (var i = 0; i < els.length; i++) {
              var e = els[i];
              if (!e.paused && !e.muted && e.volume > 0) { playing = true; break; }
            }
            if (window.__novaAudioLast !== playing) {
              window.__novaAudioLast = playing;
              window.chrome.webview.postMessage(
                JSON.stringify({ kind: 'nova-audio', playing: playing }));
            }
          }
          document.addEventListener('play', check, true);
          document.addEventListener('pause', check, true);
          document.addEventListener('ended', check, true);
          document.addEventListener('volumechange', check, true);
          document.addEventListener('emptied', check, true);
          window.addEventListener('load', check, true);
          setTimeout(check, 900);
        })();
        """;

    /// <summary>
    /// 页面偏好脚本：列宽限制（html>body 限宽居中）、默认字号、最小字号、页面字体、背景色调。
    /// 读 window.__novaPagePrefs（外壳 ApplyPagePrefsAsync 注入），改动后重新 apply 即时生效。
    /// 本地页面（NTP / 阅读页）跳过——它们有自己的排版，不受此影响。
    /// </summary>
    private const string PagePrefsScript = """
        (function () {
          if (window.__novaPagePrefsScript) return;
          window.__novaPagePrefsScript = true;
          window.__novaPagePrefs = window.__novaPagePrefs || {};

          function apply() {
            var p = window.__novaPagePrefs || {};
            var style = document.getElementById('nova-page-prefs');
            if (!style) {
              style = document.createElement('style');
              style.id = 'nova-page-prefs';
              (document.head || document.documentElement).appendChild(style);
            }
            var css = '';
            if (!/^file:/.test(location.protocol)) {
              if (p.maxWidth > 0)
                css += 'html>body{max-width:' + p.maxWidth + 'px !important;margin-left:auto !important;margin-right:auto !important;}';
              if (p.fontSize > 0)
                css += 'html{font-size:' + p.fontSize + 'px !important;}';
              if (p.minFontSize > 0)
                css += '*{font-size:max(' + p.minFontSize + 'px,1em) !important;}';
              if (p.fontFamily)
                css += 'body{font-family:"' + p.fontFamily + '" !important;}';
              // 护眼背景色调：只染 html（画布底色），不覆盖站点自己定义的 body/区块背景，
              // 深色设计稿等有意着色的页面不受影响；未设背景的网站由纯白变为柔和色调。
              if (p.bgTint)
                css += 'html{background-color:' + p.bgTint + ' !important;}';
            }
            style.textContent = css;
          }

          window.__novaPrefsApply = apply;
          apply();
        })();
        """;

    /// <summary>
    /// 资源嗅探脚本：页面就绪后执行一次，收集加载过的图片/视频/音频。
    /// 来源 = performance 资源表（含传输大小）+ DOM 元素扫描（含 &lt;picture&gt;/&lt;video&gt;/&lt;audio&gt;
    /// 的 source 子标签与 lazy 图片的 currentSrc）。按 URL 去重，只保留可下载的 http(s) 资源。
    /// 每条 {u:URL, t:image|video|audio, n:名称, w/h:图片原始尺寸, s:传输大小(字节)}。
    /// </summary>
    private const string SniffScript = """
        (function () {
          const out = [];
          const seen = new Set();
          const NAME_RE = /\.([a-z0-9]{2,5})(\?|#|$)/i;

          function nameOf(u) {
            try {
              const seg = decodeURIComponent(new URL(u).pathname).split('/').pop();
              if (seg) return seg;
            } catch (_) {}
            return u;
          }

          function typeOf(url, initiator) {
            if (initiator === 'image' || initiator === 'video' || initiator === 'audio') return initiator;
            const m = url.match(NAME_RE);
            const ext = m ? m[1].toLowerCase() : '';
            if (['png','jpg','jpeg','gif','webp','bmp','svg','ico','avif'].includes(ext)) return 'image';
            if (['mp4','webm','ogv','m4v','mov'].includes(ext)) return 'video';
            if (['mp3','wav','ogg','m4a','aac','flac','opus'].includes(ext)) return 'audio';
            return '';
          }

          function add(u, t, n, w, h) {
            if (!u || !/^https?:/i.test(u)) return;
            if (seen.has(u)) return;
            seen.add(u);
            const entry = performance.getEntriesByName(u).pop();
            out.push({
              u: u, t: t,
              n: n || nameOf(u),
              w: w || 0, h: h || 0,
              s: entry && entry.transferSize > 0 ? entry.transferSize : 0
            });
          }

          for (const e of performance.getEntriesByType('resource')) {
            const t = typeOf(e.name, e.initiatorType);
            if (t) add(e.name, t, '', 0, 0);
          }

          for (const img of document.images)
            add(img.currentSrc || img.src, 'image', img.alt || img.title || '', img.naturalWidth, img.naturalHeight);
          for (const v of document.querySelectorAll('video'))
            add(v.currentSrc || v.src, 'video', '', v.videoWidth, v.videoHeight);
          for (const a of document.querySelectorAll('audio'))
            add(a.currentSrc || a.src, 'audio', '', 0, 0);
          for (const s of document.querySelectorAll('picture source, video source, audio source')) {
            const p = s.parentElement;
            if (!p) continue;
            const t = p.tagName === 'PICTURE' ? 'image' : p.tagName === 'VIDEO' ? 'video' : 'audio';
            add(s.src, t, '', 0, 0);
          }

          // 直接返回数组：ExecuteScriptAsync 会序列化返回值，手动 stringify 会双重编码
          return out;
        })();
        """;

    /// <summary>
    /// 阅读模式正文提取脚本：自研启发式（不依赖外部 Readability.js）——
    /// 候选 = body / article / main / 文本较多的 div·section，按"正文长度 + 段落数 - 链接密度"打分，
    /// 语义标签加分；取最高分且不嵌套的最优者。克隆后清理导航/广告/表单/脚本等噪音元素，
    /// 剥离全部内联样式（原网页 position/float/负 margin 会原样带到阅读页造成重叠）、
    /// on* 事件属性与 javascript:/data: 链接（防注入，注入 reader 页时内联脚本不会执行，
    /// 事件属性是主要风险）。相对地址留给 reader 页按原网址补全（图片带原页面 Referer，防盗链）。
    /// 返回 {ok, url, title, siteName, byline, content}。
    /// </summary>
    private const string ExtractArticleScript = """
        (function () {
          try {
            const BAD = 'script,style,noscript,template,iframe,svg,canvas,form,button,select,input,textarea,nav,aside,footer,header';
            const AD_RE = /(^|[\s_-])(ad|ads|advert|advertising|banner|promo|sponsor|social|share|comment|related|recommend|widget)([\s_-]|$)/i;

            function textLen(el) {
              return (el.innerText || el.textContent || '').replace(/\s+/g, ' ').trim().length;
            }
            function linkLen(el) {
              let s = 0;
              el.querySelectorAll('a').forEach(a => { s += (a.innerText || a.textContent || '').trim().length; });
              return s;
            }
            function score(el) {
              const t = textLen(el);
              if (t < 100) return 0;
              const p = el.querySelectorAll('p').length;
              const density = t > 0 ? linkLen(el) / t : 1;
              const base = Math.min(30, t / 100) + Math.min(20, p * 2);
              const bonus = (el.tagName === 'ARTICLE' || el.tagName === 'MAIN') ? 12 : (el.tagName === 'DIV' || el.tagName === 'SECTION') ? 4 : 0;
              return (base + bonus) * Math.max(0, 1 - density);
            }

            const cands = [];
            function consider(el) {
              if (!el || el.nodeType !== 1) return;
              const s = score(el);
              if (s > 0) cands.push({ el, s });
            }
            consider(document.body);
            consider(document.querySelector('article'));
            consider(document.querySelector('main'));
            document.querySelectorAll('div, section').forEach(consider);

            cands.sort((a, b) => b.s - a.s);
            let best = null;
            for (let i = 0; i < cands.length; i++) {
              const c = cands[i];
              let dup = false;
              for (let j = 0; j < i; j++) {
                if (cands[j].el === c.el || cands[j].el.contains(c.el)) { dup = true; break; }
              }
              if (!dup) { best = c.el; break; }
            }
            if (!best || textLen(best) < 120) return { ok: false };

            const clone = best.cloneNode(true);
            clone.removeAttribute('style'); // 根容器也剥掉内联样式
            clone.querySelectorAll(BAD).forEach(n => n.parentNode && n.parentNode.removeChild(n));
            clone.querySelectorAll('*').forEach(el => {
              const cls = (typeof el.className === 'string' ? el.className : (el.className && el.className.baseVal) || '') || '';
              const id = el.id || '';
              if (AD_RE.test(cls) || AD_RE.test(id)) { el.parentNode && el.parentNode.removeChild(el); return; }
              // 剥掉全部内联样式：阅读页不加载原站样式表，原网页的
              // position:absolute / float / 负 margin 等内联样式是正文重叠的唯一来源，
              // 排版统一交给阅读页自带 CSS
              el.removeAttribute('style');
              for (let k = 0; k < el.attributes.length; k++) {
                if (/^on/i.test(el.attributes[k].name)) el.removeAttribute(el.attributes[k].name);
              }
              if (el.tagName === 'A' && el.getAttribute('href') &&
                  /^(javascript|vbscript|data):/i.test(el.getAttribute('href').trim()))
                el.removeAttribute('href');
            });
            // 清掉既无文字也无图片的空壳元素
            clone.querySelectorAll('div, section, span').forEach(n => {
              if (!n.querySelector('img, video, a') && !n.textContent.replace(/\s+/g, ''))
                n.parentNode && n.parentNode.removeChild(n);
            });

            function meta(name) {
              const el = document.querySelector('meta[name="' + name + '"], meta[property="' + name + '"]');
              return el ? (el.getAttribute('content') || '').trim() : '';
            }
            const siteName = meta('og:site_name') || meta('application-name') || document.location.hostname;
            const byline = meta('author') || meta('article:author') || meta('og:author');

            // 章节翻页链接（起点等小说站）：按链接文字/标题匹配"上一章/下一章/下一页/prev/next"，
            // 排除指向当前页的锚点链接。供阅读页左右方向键 + 顶栏按钮翻章。
            function chapterLink(re) {
              for (const a of document.querySelectorAll('a[href]')) {
                if (!/^https?:/i.test(a.href)) continue;
                const txt = (a.innerText || a.textContent || '').replace(/\s+/g, '');
                const title = (a.getAttribute('title') || '').replace(/\s+/g, '');
                const href = a.href.split('#')[0];
                const cur = location.href.split('#')[0];
                if (href && href !== cur && (re.test(txt) || re.test(title))) return a.href;
              }
              return '';
            }
            const prevUrl = chapterLink(/^(上一章|上一页|上章|上一節|prev|previous)/i);
            const nextUrl = chapterLink(/^(下一章|下一页|下章|下一節|next)/i);

            // 直接返回对象：ExecuteScriptAsync 会把返回值序列化成 JSON，
            // 再手动 JSON.stringify 会双重编码，外壳解析得到的是字符串而不是对象
            return {
              ok: true,
              url: document.location.href,
              title: (document.title || '').trim(),
              siteName,
              byline,
              prevUrl,
              nextUrl,
              content: clone.innerHTML
            };
          } catch (e) {
            return { ok: false };
          }
        })();
        """;

    /// <summary>
    /// 把地址栏输入解析成真实 URL：
    /// 带协议 → 直接用；看起来像域名 → 补 https://；否则 → 转搜索引擎。
    /// </summary>
    private static string ResolveUrl(string input)
    {
        input = input.Trim();
        if (input.Length == 0) return "about:blank";
        if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return input;
        if (!input.Contains(' ') && input.Contains('.'))
            return "https://" + input;
        return AppSettings.SearchUrl(input);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// <summary>
/// 嗅探到的页面资源。Type 为 image / video / audio；Width/Height 为图片原始像素
/// （视频为视频分辨率，音频为 0）；Size 为网络传输字节数（performance 数据，可能为 0）。
/// </summary>
public sealed record PageResource(
    string Url, string Type, string Name,
    int Width, int Height, long Size);

// #region debug-point helper (statusbar-url-stuck 会话插桩，调试结束后整体删除)
/// <summary>调试日志上报器：把事件 POST 到本地 Debug Server（.dbg\statusbar-url-stuck.env 可改写地址）。仅插桩用，不含业务逻辑。</summary>
internal static class DebugReport
{
    private const string BuildTag = "fix1-dedup";
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly Lazy<(string Url, string Session)> _cfg = new(LoadConfig);

    private static (string Url, string Session) LoadConfig()
    {
        var url = "http://127.0.0.1:7777/event";
        var session = "statusbar-url-stuck";
        try
        {
            var content = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), ".dbg", "statusbar-url-stuck.env"));
            foreach (var raw in content.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("DEBUG_SERVER_URL=", StringComparison.Ordinal)) url = line.Substring("DEBUG_SERVER_URL=".Length).Trim();
                else if (line.StartsWith("DEBUG_SESSION_ID=", StringComparison.Ordinal)) session = line.Substring("DEBUG_SESSION_ID=".Length).Trim();
            }
        }
        catch { /* env 文件不存在则用默认值 */ }
        return (url, session);
    }

    public static void Post(string location, string msg, string text = "", string extra = "")
    {
        try
        {
            var (url, session) = _cfg.Value;
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                sessionId = session,
                runId = "pre",
                hypothesisId = location.Split(':')[0],
                location,
                msg = $"[DEBUG][{BuildTag}] {msg}",
                data = new { text, extra, pid = System.Diagnostics.Process.GetCurrentProcess().Id },
                buildTag = BuildTag
            });
            var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(json))
            };
            _ = Task.Run(async () =>
            {
                try { await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, System.Threading.CancellationToken.None); }
                catch { /* 调试上报失败不影响业务 */ }
            });
        }
        catch { /* 插桩代码绝不影响业务 */ }
    }
}
// #endregion
