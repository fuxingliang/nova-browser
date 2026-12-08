using System;
using System.IO;
using System.Text;

namespace Nova.Browser;

/// <summary>
/// 内置「使用教程」页：讲清小考线与自动阅卷各自要准备什么、按什么顺序做。
/// <para>
/// 和板书页一样：每次打开重写一份 HTML 到数据目录，用 file:// 在标签里打开。
/// 页面里的按钮通过 postMessage 交给外壳：<c>nova-tour:small-exam</c> / <c>nova-tour:auto-mark</c>
/// 会直接打开对应窗口并开始界面内引导。
/// </para>
/// </summary>
public static class TutorialHtml
{
    /// <summary>写一份教程页并返回本地路径（每次打开重写，文案改了下次打开就是新的）。</summary>
    public static string SavePage()
    {
        var dir = Path.Combine(App.DataRoot, "tutorial");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "index.html");
        File.WriteAllText(path, Template, new UTF8Encoding(false));
        return path;
    }

    /// <summary>教程页地址（带状态参数，页面顶部据此显示「已登录 / 已配模型」）。</summary>
    public static string Url(bool campusLoggedIn, bool modelReady, string focus = "")
    {
        var path = SavePage();
        var q = "?campus=" + (campusLoggedIn ? "1" : "0") + "&model=" + (modelReady ? "1" : "0");
        if (!string.IsNullOrEmpty(focus)) q += "&focus=" + Uri.EscapeDataString(focus);
        return new Uri(path).AbsoluteUri + q;
    }

    private const string Template = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Nova 使用教程</title>
<style>
  :root{
    --bg:#0f1216; --panel:#171d24; --panel2:#1d252e; --line:#2a333e;
    --fg:#e9eef4; --muted:#93a1b1; --pri:#3b82f6; --ok:#2f9e5c; --warn:#c2761a;
  }
  *{box-sizing:border-box}
  body{margin:0;background:var(--bg);color:var(--fg);
       font-family:"Microsoft YaHei UI","Microsoft YaHei",system-ui,sans-serif;line-height:1.7}
  .wrap{max-width:980px;margin:0 auto;padding:34px 26px 60px}
  h1{font-size:24px;margin:0 0 6px}
  .lead{color:var(--muted);font-size:14px;margin:0 0 18px}
  .status{display:flex;gap:10px;flex-wrap:wrap;margin:0 0 22px}
  .pill{font-size:12.5px;padding:6px 12px;border-radius:999px;border:1px solid var(--line);
        background:var(--panel);color:var(--muted)}
  .pill.ok{color:#bfe7cd;border-color:#2f5c43;background:#17251d}
  .pill.bad{color:#f0c9a6;border-color:#5c4426;background:#251d14}
  .nav{display:flex;gap:8px;flex-wrap:wrap;margin:0 0 26px}
  .nav a{font-size:13px;color:var(--fg);text-decoration:none;padding:7px 14px;border-radius:8px;
         border:1px solid var(--line);background:var(--panel2)}
  .nav a:hover{border-color:var(--pri)}
  section{margin:0 0 34px;scroll-margin-top:16px}
  h2{font-size:18px;margin:0 0 4px;display:flex;align-items:center;gap:8px}
  h2 .tag{font-size:11.5px;font-weight:400;color:var(--muted);border:1px solid var(--line);
          border-radius:6px;padding:1px 7px}
  .sub{color:var(--muted);font-size:13.5px;margin:0 0 14px}
  .card{background:var(--panel);border:1px solid var(--line);border-radius:12px;padding:16px 18px;margin:0 0 12px}
  .card h3{font-size:14.5px;margin:0 0 8px}
  ul.checks{list-style:none;margin:0;padding:0}
  ul.checks li{display:flex;gap:10px;align-items:flex-start;padding:7px 0;border-bottom:1px dashed var(--line);font-size:13.5px}
  ul.checks li:last-child{border-bottom:0}
  ul.checks input{margin:5px 0 0;accent-color:var(--pri);width:15px;height:15px}
  ul.checks .why{display:block;color:var(--muted);font-size:12.5px;margin-top:2px}
  .steps{counter-reset:s;display:grid;grid-template-columns:1fr 1fr;gap:10px}
  @media (max-width:760px){.steps{grid-template-columns:1fr}}
  .step{position:relative;background:var(--panel2);border:1px solid var(--line);border-radius:10px;padding:13px 15px 13px 46px}
  .step:before{counter-increment:s;content:counter(s);position:absolute;left:13px;top:12px;
      width:22px;height:22px;border-radius:50%;background:var(--pri);color:#fff;font-size:12px;
      display:flex;align-items:center;justify-content:center;font-weight:600}
  .step b{display:block;font-size:13.8px;margin-bottom:3px}
  .step span{color:var(--muted);font-size:12.8px}
  .btns{display:flex;gap:10px;flex-wrap:wrap;margin:14px 0 0}
  button{font-family:inherit;font-size:13.5px;padding:10px 18px;border-radius:9px;cursor:pointer;
         border:1px solid var(--line);background:var(--panel2);color:var(--fg)}
  button.main{background:var(--pri);border-color:var(--pri);color:#fff;font-weight:600}
  button:hover{filter:brightness(1.1)}
  details{background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:11px 15px;margin:8px 0 0}
  details summary{cursor:pointer;font-size:13.5px;font-weight:600;list-style:none}
  details summary::-webkit-details-marker{display:none}
  details summary:after{content:"＋";float:right;color:var(--muted);font-weight:400}
  details[open] summary:after{content:"－"}
  details .ans{color:var(--muted);font-size:13px;padding:8px 0 2px}
  table{width:100%;border-collapse:collapse;font-size:13px;margin-top:8px}
  th,td{border:1px solid var(--line);padding:8px 10px;text-align:left;vertical-align:top}
  th{background:var(--panel2);font-weight:600}
  code{background:#12181f;border:1px solid var(--line);border-radius:5px;padding:1px 6px;font-size:12.5px}
  .foot{color:var(--muted);font-size:12px;text-align:center;margin-top:34px}
  .kbd{display:inline-block;border:1px solid var(--line);border-radius:5px;padding:0 6px;font-size:12px;background:#12181f}
</style>
</head>
<body>
<div class="wrap">

  <h1>Nova 使用教程</h1>
  <p class="lead">两个最常用的教学工具：<b>小考线</b>（纸质小考 → 拍照 → 判分 → 成绩）和 <b>自动阅卷</b>（智学网阅卷页 → 一份份自动判）。
     下面按「要准备什么 → 按什么顺序做 → 卡住了怎么办」讲，配了界面内的分步引导，跟着点一遍就会了。</p>

  <div class="status" id="status"></div>

  <div class="nav">
    <a href="#smallexam">小考线</a>
    <a href="#automark">自动阅卷</a>
    <a href="#model">判分模型（重要）</a>
  </div>

  <!-- ══════════════ 小考线 ══════════════ -->
  <section id="smallexam">
    <h2>小考线 <span class="tag">教学 ▾ → 小考线阅卷</span></h2>
    <p class="sub">一张纸质卷，手机拍一遍，Nova 自动切题判分，导出成绩、给家长看批改图。判断不了的地方可以人工复阅改分。</p>

    <div class="card">
      <h3>① 先准备这四件事（缺一件就会卡住）</h3>
      <ul class="checks" data-store="prep-smallexam">
        <li><input type="checkbox" data-k="campus"><div>登录校园账号（教学菜单里的工具都要登录）
          <span class="why">没登录会先弹登录框；授权过期要先用续期码续期。</span></div></li>
        <li><input type="checkbox" data-k="roster"><div>班级名册里有学生
          <span class="why">有学号才能自动认人、算应收人数和缺交名单；名册在「教学 → 班级与名册」维护。</span></div></li>
        <li><input type="checkbox" data-k="phone"><div>手机和电脑连同一个 Wi-Fi
          <span class="why">拍照走教室局域网，不经过云端；不同网就扫不出页面。</span></div></li>
        <li><input type="checkbox" data-k="model"><div>配好判分模型（本地或云端）
          <span class="why">只影响「判分」这一步；拍照、切题不需要模型。详见下面的「判分模型」。</span></div></li>
      </ul>
    </div>

    <div class="card">
      <h3>② 完整流程（左侧五个环节，顺序不限但建议按这个来）</h3>
      <div class="steps">
        <div class="step"><b>考试信息</b><span>填名称 / 日期 / 年级 / 科目 / 班级。这些字会进成绩表，也会显示在家长手机上，写清楚。</span></div>
        <div class="step"><b>切割方案</b><span>拿一张空白卷当底图，把每道题的答题区框出来，一题一框。同一张卷子只做一次，以后复用。</span></div>
        <div class="step"><b>收答卷</b><span>点「收答卷」出二维码，手机扫码拍照。第 1 页写清姓名学号就能自动认人；第 2 页起自动跟着认。</span></div>
        <div class="step"><b>判分</b><span>逐题调模型打分，可暂停 / 继续。点学生能看每题切图和得分，不对可人工复阅改分。</span></div>
        <div class="step"><b>导出 / 上云</b><span>导出成绩表；「成绩上云」后家长用绑定码在手机看成绩、批改图、参考答案。</span></div>
        <div class="step"><b>批改图（可选）</b><span>整页合成图：每题标出得分与核心答案，红勾表示全对。重新生成后记得重新上传云端。</span></div>
      </div>
      <div class="btns">
        <button class="main" onclick="tour('small-exam')">打开小考线，开始界面引导</button>
        <button onclick="copyText('小考线', this)">复制这段给同事</button>
      </div>
    </div>

    <div class="card">
      <h3>③ 常见问题</h3>
      <details><summary>没做切割方案，能直接判分吗？</summary>
        <div class="ans">不能。切题靠方案里的题框，没方案就没法把一张卷切成一道一道题。同一张卷子只需要做一次，以后这个场次直接复用。</div></details>
      <details><summary>两个班分两次拍的，会不会变成两场考试？</summary>
        <div class="ans">不会。云端的判定是「同名 + 同日期 + 同科目 + 同年级 + 同一老师」→ 认成同一场，两个班的成绩合并保留，家长端只有一个链接。</div></details>
      <details><summary>手机上有的学生只有 1 张批改图 / 缺页？</summary>
        <div class="ans">先看「收答卷」里的缺页列表，把漏的那页重拍（重拍会就地覆盖，不会多出一份）。批改图要记得重新上传云端。</div></details>
      <details><summary>家长说看不到成绩？</summary>
        <div class="ans">三件事：① 「成绩上云」传过没有；② 家长有没有绑定码（学生 → 生成绑定码）；③ 想看答案的话，上传时要勾「家长端显示完整参考答案」。</div></details>
    </div>
  </section>

  <!-- ══════════════ 自动阅卷 ══════════════ -->
  <section id="automark">
    <h2>自动阅卷 <span class="tag">教学 ▾ → 自动阅卷（当前阅卷页）</span></h2>
    <p class="sub">对 Nova 当前标签页里的智学网阅卷页，循环「抓答题卡图 → 调模型判分 → 填分 →（可选）提交」，一份一份跑完整班。</p>

    <div class="card">
      <h3>① 先准备这三件事</h3>
      <ul class="checks" data-store="prep-automark">
        <li><input type="checkbox" data-k="site"><div>在 Nova 的标签页里登录智学网、打开阅卷页
          <span class="why">自动阅卷读的是「当前这个标签页」，换别的浏览器没用。</span></div></li>
        <li><input type="checkbox" data-k="model"><div>配好判分模型（要能看图的模型）
          <span class="why">本地 llama.cpp / vLLM 免费；云端 OpenAI 兼容的视觉模型更快。</span></div></li>
        <li><input type="checkbox" data-k="rubric"><div>核对评分标准（每题的答案和得分点）
          <span class="why">标准不对，判分一定不对。可以用 Word / 文本导入，或粘贴参考答案截图让模型读。</span></div></li>
      </ul>
    </div>

    <div class="card">
      <h3>② 完整流程</h3>
      <div class="steps">
        <div class="step"><b>选评分标准</b><span>下拉里选这一场对应的标准；点「管理标准…」新建或导入。</span></div>
        <div class="step"><b>选判分模型</b><span>「管理模型…」里维护端点；默认用 Nova 设置里的模型。</span></div>
        <div class="step"><b>滚到答题卡</b><span>把答题卡滚到屏幕中间、缩放到看得清，Nova 取页面上最大的可见答题区。</span></div>
        <div class="step"><b>第一次关自动提交</b><span>逐份核对分数，确认判得准再打开自动提交跑整班。</span></div>
        <div class="step"><b>点开始</b><span>自动判下一份；状态栏写清楚进度与卡点，随时可停。</span></div>
        <div class="step"><b>导出 CSV</b><span>和智学网上的分逐条对账，有问题的单独改。</span></div>
      </div>
      <div class="btns">
        <button class="main" onclick="tour('auto-mark')">打开自动阅卷，开始界面引导</button>
        <button onclick="copyText('自动阅卷', this)">复制这段给同事</button>
      </div>
    </div>

    <div class="card">
      <h3>③ 常见问题</h3>
      <details><summary>提示「找不到答题卡图片」？</summary>
        <div class="ans">把答题卡滚到屏幕中间、等图片加载完再点开始；Nova 认图片、画布、CSS 背景图和 iframe，但看不到屏幕外面的。</div></details>
      <details><summary>判得慢？</summary>
        <div class="ans">三个旋钮：「送图长边」调小（如 1200）省带宽和 token；设置里的「阅卷并发」与推理服务的并行槽位数对齐；能本地跑就换本地模型。</div></details>
      <details><summary>会不会误提交？</summary>
        <div class="ans">默认建议关自动提交，每份停下来让你点「提交并继续」。开启自动提交后，判完即提交，不核对。</div></details>
      <details><summary>它和「小考线」有什么区别？</summary>
        <div class="ans">小考线管「纸质卷拍照 + 自己切题 + 自己的成绩体系」；自动阅卷管「已经在智学网里的电子阅卷任务」，只负责判分并填分。两者用的是同一套判分模型配置。</div></details>
    </div>
  </section>

  <!-- ══════════════ 模型 ══════════════ -->
  <section id="model">
    <h2>判分模型 <span class="tag">两个工具都要用</span></h2>
    <p class="sub">判分靠大模型看学生的答题图。模型没配好时，拍照、切题、浏览都能用，只有「判分」这一步会停住并提示。</p>

    <div class="card">
      <h3>在哪配</h3>
      <table>
        <tr><th>位置</th><th>用途</th></tr>
        <tr><td><code>设置 → 本地 AI</code></td><td>全局默认模型（网页翻译、判分都可用）。填服务地址 + 模型名，API Key 加密保存在本机。</td></tr>
        <tr><td><code>自动阅卷 → 管理模型…</code></td><td>给阅卷单独指定几个端点（可加云端视觉模型），不影响翻译用的模型。</td></tr>
        <tr><td><code>自动阅卷 → 送图长边</code></td><td>发给模型的图长边上限：越小越快越省钱，太小会看不清小字。</td></tr>
        <tr><td><code>设置 → 本地 AI → 阅卷并发</code></td><td>一份卷内同时判几题。建议和推理服务的并行槽位一致（默认 4）。</td></tr>
      </table>
    </div>

    <div class="card">
      <h3>本地还是云端？</h3>
      <table>
        <tr><th></th><th>本地模型</th><th>云端模型</th></tr>
        <tr><td>费用</td><td>免费（用自己电脑的显卡）</td><td>按量计费</td></tr>
        <tr><td>速度</td><td>看显卡；整班可能要十几分钟</td><td>快，并发高</td></tr>
        <tr><td>隐私</td><td>数据不出教室</td><td>学生答卷会上传到服务商</td></tr>
        <tr><td>适合</td><td>日常小考、敏感数据</td><td>大考、赶时间</td></tr>
      </table>
      <p class="sub" style="margin:10px 0 0">任何 OpenAI 兼容服务都能接（llama.cpp / vLLM / 各家云 API）。模型必须能看图，纯文本模型判不了。</p>
    </div>

    <div class="card">
      <h3>一句话记住判分口径</h3>
      <ul class="checks">
        <li><div>选择题、填空题：只看答案对不对<span class="why">所以标准里的答案要写准，写「B」而不是「选 B，因为…」。</span></div></li>
        <li><div>解答题：看关键步骤和结果<span class="why">标准里写清每步给几分，模型按步骤给分；过程对结果错也能拿步骤分。</span></div></li>
        <li><div>文科简答 / 作文：按要点覆盖与分档<span class="why">标准里列要点关键词，模型按覆盖数量给分。</span></div></li>
      </ul>
      <div class="btns">
        <button onclick="tour('model-help')">看配置位置</button>
      </div>
    </div>
  </section>

  <div class="foot">教程随版本更新；工具界面里的「上手引导」按钮可以随时重看。</div>
</div>

<script>
(function(){
  "use strict";
  var qs = new URLSearchParams(location.search);
  var campus = qs.get("campus") === "1";
  var model = qs.get("model") === "1";

  // 顶部状态：让老师一眼知道「还差什么」
  var st = document.getElementById("status");
  st.innerHTML =
    '<span class="pill ' + (campus ? "ok" : "bad") + '">校园账号：' + (campus ? "已登录" : "未登录") + '</span>' +
    '<span class="pill ' + (model ? "ok" : "bad") + '">判分模型：' + (model ? "已配置" : "还没配") + '</span>' +
    '<span class="pill">手机拍照：和电脑同一 Wi-Fi</span>';

  // 准备清单的勾选记在本机（关掉再打开还在）
  document.querySelectorAll("ul.checks[data-store]").forEach(function(list){
    var key = "nova.tutorial." + list.getAttribute("data-store");
    var saved = {};
    try { saved = JSON.parse(localStorage.getItem(key) || "{}") || {}; } catch(e){}
    list.querySelectorAll("input[data-k]").forEach(function(box){
      box.checked = !!saved[box.getAttribute("data-k")];
      box.addEventListener("change", function(){
        saved[box.getAttribute("data-k")] = box.checked;
        try { localStorage.setItem(key, JSON.stringify(saved)); } catch(e){}
      });
    });
  });

  // 「打开 XX 并开始引导」：交给外壳打开真窗口、并在窗口上启动分步引导
  window.tour = function(which){
    if (which === "model-help"){
      alert("配置位置：\n· 设置 → 本地 AI：全局默认模型\n· 自动阅卷 → 管理模型…：阅卷专用端点\n· 自动阅卷 → 送图长边：发给模型的图多大\n· 设置 → 本地 AI → 阅卷并发：同时判几题");
      return;
    }
    try {
      if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage("nova-tour:" + which);
    } catch(e){}
  };

  window.copyText = function(which, btn){
    var text = which === "小考线"
      ? "小考线：教学 ▾ → 小考线阅卷 → ①考试信息（名称/日期/班级）②切割方案（一题一框，只做一次）③收答卷（手机扫码，同一 Wi-Fi，第 1 页写姓名学号）④判分（需配模型，可暂停）⑤导出/成绩上云（家长用绑定码看）。"
      : "自动阅卷：Nova 里登录智学网并打开阅卷页 → 自动阅卷窗口 → 选评分标准 → 选判分模型 → 把答题卡滚到屏幕中间 → 第一次关「自动提交」逐份核对 → 点开始 → 结束后导出 CSV 对账。";
    try { navigator.clipboard.writeText(text); } catch(e){}
    if (btn){
      var t = btn.textContent;
      btn.textContent = "已复制";
      setTimeout(function(){ btn.textContent = t; }, 1200);
    }
  };

  // 从工具窗口带过来的 focus：直接滚到对应章节
  var focus = qs.get("focus") || "";
  if (focus === "automark") document.getElementById("automark").scrollIntoView();
  else if (focus === "model") document.getElementById("model").scrollIntoView();
  else if (focus === "smallexam") document.getElementById("smallexam").scrollIntoView();
})();
</script>
</body>
</html>
""";
}
