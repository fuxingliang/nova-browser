namespace Nova.Browser.Agent.Aid;

/// <summary>
/// 外部教具（自包含 HTML 教具）写作规范与最小骨架模板。
/// 供 aid.guide 工具返回给模型；模板本身通过 AidLint 与矩阵检查，可直接改写。
/// </summary>
public static class AidGuide
{
    /// <summary>规范正文（模型写 HTML 前先读）。</summary>
    public const string Spec = """
【外部教具（embed）写作与测试规范 · Nova】

一、交付形态
- 一份自包含单文件 HTML（≤5MB），断网可用；零外链：禁止 http(s)://、//cdn、外链字体 / 图片 / 脚本、@import、url(http...)。
- 禁止联网 API（fetch / XMLHttpRequest / WebSocket / EventSource）、eval / new Function / document.write、访问 window.top / window.parent。
- 运行在 sandbox iframe（allow-scripts）里：不要依赖 localStorage / cookie / sessionStorage；所有资源内联（SVG / canvas / data: 图片）。
- 教具只用于课堂重交互（拖拽、滑块、3D / 仿真、动态演示）。普通图片 / 视频 / 简单文字用 figures / video / 卡片表格，不要写成教具。
- 不写 anim / duration（动画都在教具内部）；页面上只通过 embed: {src, caption, layout, height} 引入。
- 教具落位：草稿在 DataRoot/agent/aid-drafts/；成品统一由 aid.import 写到当前课件所在章节目录的 assets/教具/<名称>.html（同章课件可复用；同页再次导入原地替换）。不要手工把桌面 / 草稿里的教具 HTML 复制进 cloud/uXXXX，也不要放进 assets/教材；lesson.yaml、教案 .md 是源文件，不要写进课件库。

二、与 Nova 播放器对接（主题 / 容器 / 键盘）
- 容器会按布局给 iframe 固定宽高并跟随窗口缩放；HTML 根节点要 height:100%; margin:0，主体用 flex 布局自适应，不要写超过 900px 的固定宽度。
- 主题：播放器会在首帧给 html 设置 data-theme="dark"/"light" 与 data-nova-theme，并派发 nova-theme 事件（event.detail = {kind:"nova-theme", theme, dark, vars}）与同名 postMessage；换主题时会再次发送。
  · 推荐做法：把配色写成 CSS 变量，在 :root 给亮色默认值，[data-theme="dark"], [data-nova-theme="dark"] 给暗色覆盖；同时监听 nova-theme 事件（可同步更新 canvas 等脚本绘制的颜色）。
  · 不要只写 @media (prefers-color-scheme: dark)：Nova 的主题由 data-theme / nova-theme 控制，只写媒体查询会导致暗色主题不生效。
  · 可用调色板变量（消息 vars 里也会下发）：--bg/--paper、--card、--card2、--line、--ink、--ink2、--muted、--hot、--accent、--accent-soft、--ok、--ok-bg、--ok-line、--warm-bg、--warm-line、--warm-ink、--box-bg、--box-line、--kw。
- 投影态：body 可能带 proj 类（投影放大），可针对 body.proj 适当放大字号。
- 键盘：方向键 / PageUp / PageDown / 空格由播放器桥接翻页，教具里不要拦截这些键做别的用途。

三、触控与交互
- 一律用 Pointer Events（pointerdown / pointermove / pointerup + setPointerCapture），并设置 touch-action:none；有交互元素时两者缺一不可。
- 所有可点控件（按钮 / 滑块 / 可点卡片）最小 44×44px（建议按钮高 ≥52px、宽 ≥96px）。
- 关键操作不能依赖 :hover（触屏没有悬浮态）；提示信息直接显示。
- 必须提供「重置」按钮（文字或函数含 重置 / 重来 / 清空 / reset），把步数、数据、图形全部恢复到初始状态。
- 演示逻辑要可被自动探测：按钮用 <button>、滑块用 <input type=range>、拖拽区用 <canvas> 或带 touch-action:none 的元素；也支持在矩阵测试时用 actions 精确指定。

四、投影与版面（老师硬要求，务必遵守）
- 关键文字（标题、提示、刻度、标签、按钮、结论）字号 ≥24–28px：后排和投影都能看清；最小字号不要小于 18px。
- 右下角固定放一个「全屏」按钮（⛶），调用 document.documentElement.requestFullscreen() / document.exitFullscreen()（带 try/catch），按钮 ≥44px。
- 按钮位置必须固定：提示 / 步骤文本放在独立区域（如按钮行上方或固定宽度侧栏），绝不能插在两个按钮之间——文字变长会让按钮左右跳动。
- 主视图 flex:1 占满剩余高度；SVG 用 viewBox + preserveAspectRatio="xMidYMid meet"；Canvas 按容器尺寸 × devicePixelRatio 设置 width/height 并监听 resize 重绘。
- 小视口 960×400、窄视口 720×700 也要完整显示：不横向 / 纵向滚动，不裁切、不重叠（文字别压刻度 / 图形）。
- 按钮行、提示行、主视图用 flex 分块，不要 absolute 重叠定位（除全屏按钮贴右下角外）。

五、推荐工作流（写入 → 静态检查 → 渲染矩阵 → 识图 → 导入）
1. aid.guide 读本规范与骨架模板 → aid.write 写草稿（会自动附带 lint 结果）→ 按需 file.read 看草稿。
2. aid.lint(htmlPath)：要求 0 error，尽量 0 warning；按 issues 修。
3. aid.render_matrix(htmlPath[, sizes, themes, proj, actions])：默认 4 尺寸 × 亮/暗 × 初始/交互/重置 截图 + DOM 量测，返回 metrics：
   - layout：overflow / outOfView / clipped / overlap / hitTargetsSmall / fontMinPx / consoleErrors
   - interactionIssues：交互后状态没有变化（点错元素或操作无效；默认探测会点第一个按钮、改滑块、拖画布，复杂教具请传 actions 指定真实操作）
   - resetIssues：点重置后未回到初始状态
   - themeIssues：暗色主题下背景 / 文字颜色没变化（未真正适配暗色）
   - actions：自定义动作执行日志（含「失败：…」请修正选择器）
   actions 格式示例（数组，按顺序执行，最多 20 条）：
     [{"action":"click","selector":"#btnNext"},
      {"action":"set","selector":"#rng","value":"70"},
      {"action":"drag","selector":"#cv","from":[0.35,0.5],"to":[0.65,0.5]},
      {"action":"key","key":"ArrowRight"},
      {"action":"eval","js":"window.step = 3; render();"},
      {"action":"wait","ms":200}]
   说明：click 也可写 {"action":"click","text":"下一步"} 按文字找按钮；drag 的 from/to 是相对元素宽高的 0–1 坐标；set 对 range/input/select/checkbox 生效。
4. aid.verify_visual(htmlPath) 会自动挑选最近一次矩阵截图做多模态验收（也可显式传 shots）；按返回 issues 修。
5. 修改后重跑 2–4（通常 1–2 轮），通过后 aid.import(htmlPath, pageTitle, embed{...})，老师确认后挂入页面。
   同一页已有教具时再次 import 会原地替换教具文件并保留原 caption / layout / height（可显式覆盖），不会生成 -2 / -3 副本。

六、aid.import 参数建议
- layout：bottom（默认，整行最宽，适合大多数演示）；左右分栏用 left/right。
- height：剩余内容区高度占比 0.25–1；建议 0.45–0.65（说明多时 0.6），不写 = 占满。
- caption：≤40 字，写清操作引导（如「拖一拖，看展开图怎么折成正方体」）。
- pageTitle：目标页标题（包含即可，必须能匹配到页面）。

七、常见返工清单
- 暗色主题没生效（只写了 prefers-color-scheme / 写死 #fff 背景）→ 用 CSS 变量 + [data-theme="dark"] 覆盖。
- 文字压在刻度 / 图形上（坐标估算重叠）→ 给文字留独立区域或调 viewBox / 字号。
- 字号 <20px、按钮 <44px、提示文字夹在两个按钮之间导致按钮跳动。
- 缺少重置 / 全屏按钮；重置只清数据没清画布或步数。
- 固定像素宽度导致 960×400 / 720×700 溢出；canvas 未按 DPR 与容器尺寸重绘。
- 用了 touch / mouse 事件而非 Pointer Events，或漏了 touch-action:none。
""";

    /// <summary>最小可用骨架模板（通过 AidLint 与矩阵检查，可直接改写业务内容）。</summary>
    public const string Template = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<title>教具标题</title>
<style>
  :root{
    --bg:#ffffff; --card:#f5f7fa; --line:#cfd6df; --ink:#1d2430; --ink2:#4a5568;
    --muted:#7a8699; --accent:#1f4e79; --hot:#c0392b; --ok:#1e8449; --tip-bg:#eef3f9;
  }
  [data-theme="dark"], [data-nova-theme="dark"]{
    --bg:#10161a; --card:#18222a; --line:#2f3d48; --ink:#e6efea; --ink2:#b8c8c0;
    --muted:#8fa39a; --accent:#ffd279; --hot:#ff7a6b; --ok:#7ee0a2; --tip-bg:#1d2a33;
  }
  *{box-sizing:border-box; -webkit-tap-highlight-color:transparent;}
  html,body{margin:0;padding:0;height:100%;}
  body{background:var(--bg); color:var(--ink); font-family:"Microsoft YaHei","PingFang SC",sans-serif;
       display:flex; flex-direction:column; overflow:hidden; touch-action:none;}
  #stage{flex:1 1 auto; min-height:0; padding:8px;}
  canvas{display:block; width:100%; height:100%; background:var(--card); border:1px solid var(--line);
         border-radius:12px; touch-action:none;}
  #tip{flex:0 0 auto; min-height:44px; padding:6px 14px; font-size:26px; line-height:1.35;
       color:var(--ink2); background:var(--tip-bg); text-align:center;
       white-space:nowrap; overflow:hidden; text-overflow:ellipsis;}
  #bar{position:relative; flex:0 0 auto; display:flex; gap:12px; align-items:center;
       justify-content:center; padding:10px 96px 12px 12px;}
  button{min-height:52px; min-width:104px; padding:0 20px; border:0; border-radius:10px;
         background:var(--accent); color:#fff; font-size:26px; font-weight:700;
         cursor:pointer; user-select:none;}
  button.secondary{background:var(--muted);}
  button:disabled{opacity:.45; cursor:default;}
  #btnFs{position:absolute; right:12px; bottom:12px; min-width:56px; padding:0 12px; background:var(--hot);}
  body.proj #tip{font-size:28px;}
</style>
</head>
<body>
<div id="stage"><canvas id="cv"></canvas></div>
<div id="tip">拖动圆点，或点「下一步」看演示</div>
<div id="bar">
  <button id="btnNext">下一步</button>
  <button id="btnReset" class="secondary">重置</button>
  <button id="btnFs" aria-label="全屏">⛶</button>
</div>
<script>
(function(){
  function applyTheme(t){
    var dark = t === "dark";
    document.documentElement.setAttribute("data-theme", dark ? "dark" : "light");
    document.documentElement.setAttribute("data-nova-theme", dark ? "dark" : "light");
    // 主题切换后画布要用新配色重绘（否则暗色下首次截图仍是亮色画面，重置后又变暗，被判定为重置不一致）
    try { draw(); } catch(_){}
  }
  window.addEventListener("nova-theme", function(e){ if (e && e.detail && e.detail.theme) applyTheme(e.detail.theme); });
  window.addEventListener("message", function(e){ if (e && e.data && e.data.kind === "nova-theme" && e.data.theme) applyTheme(e.data.theme); });

  var cv = document.getElementById("cv"), ctx = cv.getContext("2d");
  var tip = document.getElementById("tip"), btnNext = document.getElementById("btnNext");
  var btnReset = document.getElementById("btnReset"), btnFs = document.getElementById("btnFs");
  var TIPS = ["拖动圆点，或点「下一步」看演示", "第 1 步：把圆点拖到目标位置", "第 2 步：观察位置变化并说出结论"];
  var step = 0, ball = { x: 0.25, y: 0.5 }, drag = false;

  function resize(){
    var dpr = window.devicePixelRatio || 1;
    var r = cv.getBoundingClientRect();
    var w = Math.max(1, Math.round(r.width * dpr)), h = Math.max(1, Math.round(r.height * dpr));
    if (cv.width !== w || cv.height !== h){ cv.width = w; cv.height = h; }
    draw();
  }
  function palette(){
    var cs = getComputedStyle(document.body);
    return {
      bg: cs.getPropertyValue("--card").trim() || "#f5f7fa",
      line: cs.getPropertyValue("--line").trim() || "#cfd6df",
      dot: cs.getPropertyValue(step >= 2 ? "--ok" : "--hot").trim() || "#c0392b",
      ink: cs.getPropertyValue("--ink").trim() || "#1d2430"
    };
  }
  function draw(){
    var c = palette(), w = cv.width, h = cv.height;
    ctx.clearRect(0, 0, w, h);
    ctx.fillStyle = c.bg; ctx.fillRect(0, 0, w, h);
    ctx.strokeStyle = c.line; ctx.lineWidth = 2;
    ctx.beginPath(); ctx.moveTo(w * 0.08, h * 0.5); ctx.lineTo(w * 0.92, h * 0.5); ctx.stroke();
    var bx = w * ball.x, by = h * ball.y, r = Math.max(14, Math.min(w, h) * 0.045);
    ctx.beginPath(); ctx.arc(bx, by, r, 0, Math.PI * 2); ctx.fillStyle = c.dot; ctx.fill();
    ctx.fillStyle = c.ink; ctx.font = "26px 'Microsoft YaHei', sans-serif"; ctx.textBaseline = "top";
    ctx.fillText("x = " + (ball.x * 10).toFixed(1), w * 0.08, h * 0.08);
  }
  function moveTo(e){
    var r = cv.getBoundingClientRect();
    ball.x = Math.max(0.05, Math.min(0.95, (e.clientX - r.left) / Math.max(1, r.width)));
    ball.y = Math.max(0.08, Math.min(0.92, (e.clientY - r.top) / Math.max(1, r.height)));
  }
  cv.addEventListener("pointerdown", function(e){
    drag = true; try { cv.setPointerCapture(e.pointerId); } catch(_){} moveTo(e); draw();
  });
  cv.addEventListener("pointermove", function(e){ if (drag){ moveTo(e); draw(); } });
  cv.addEventListener("pointerup", function(){ drag = false; });
  cv.addEventListener("pointercancel", function(){ drag = false; });

  function render(){ tip.textContent = TIPS[step] || TIPS[0]; btnNext.disabled = step >= TIPS.length - 1; draw(); }
  btnNext.addEventListener("click", function(){ if (step < TIPS.length - 1){ step++; render(); } });
  btnReset.addEventListener("click", function(){ step = 0; ball = { x: 0.25, y: 0.5 }; render(); });
  btnFs.addEventListener("click", function(){
    try {
      if (document.fullscreenElement) (document.exitFullscreen || function(){}).call(document);
      else (document.documentElement.requestFullscreen || function(){}).call(document.documentElement);
    } catch(_){}
  });
  window.addEventListener("resize", resize);
  resize();
  render();
})();
</script>
</body>
</html>
""";
}
