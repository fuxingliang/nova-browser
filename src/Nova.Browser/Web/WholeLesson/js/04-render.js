  // ── 渲染器插件（renderers/）：没有插件 / 抛异常 / 返回值不是字符串 → 纯文本兜底，绝不白屏 ──
  function renderPlugin(type, data, ctx){
    const r = window.NovaRenderers && window.NovaRenderers[type];
    try {
      if (!r || typeof r.render !== "function") throw new Error("插件未加载：" + type);
      const html = r.render(data, ctx);
      if (typeof html !== "string" || !html) throw new Error("render 未返回字符串");
      return html;
    } catch (e) {
      try { console.warn("[renderer] " + type + " 渲染失败，已降级：", e); } catch (_) {}
      return '<div class="plug-fallback" data-renderer-error="' + esc(type) + '">（' +
             esc(type) + ' 渲染异常，已降级）</div>';
    }
  }
  // ── 外部教具（包间）：iframe 高度 =「剩余内容区 × height」，0 = 占满；窗口缩放后重算 ──
  function embedFitFrames(){
    const stage = $("stage"), wrap = $("pagewrap");
    if (!stage) return;
    const zoom = Math.max(0.5, Math.min(2, parseFloat(wrap && wrap.style.zoom) || 1));
    document.querySelectorAll(".embedbox[data-emb-ratio]").forEach(function(box){
      const frame = box.querySelector("iframe");
      if (!frame) return;
      const raw = Number(box.getAttribute("data-emb-ratio")) || 0;
      const ratio = raw > 0 ? Math.max(0.25, Math.min(1, raw)) : 1;
      // offsetTop 链是布局像素；乘 zoom 才是屏幕上的位置。剩余可见高度 ÷ zoom = 要写的 CSS 高度
      let top = 0, n = box;
      while (n && n !== stage){ top += n.offsetTop || 0; n = n.offsetParent; }
      const availVisual = Math.max(220, stage.clientHeight - top * zoom - 12);
      frame.style.height = Math.round(availVisual / zoom * ratio) + "px";
    });
  }
  window.__novaEmbedFitAll = embedFitFrames;
  // ── 包间主题：把播放器当前明暗与调色板推给 sandbox 里的教具 ──
  // 教具侧约定（两种都支持）：根节点写 data-theme / data-nova-theme，并收到 nova-theme 事件 / postMessage。
  // vars 只随消息下发，不自动改教具的 CSS 变量（避免盖掉教具自己的暗色调色板）。
  function embedThemeVars(){
    const cs = getComputedStyle(document.body);
    const names = ["--paper", "--card", "--card2", "--line", "--ink", "--ink2", "--muted",
                   "--hot", "--accent", "--accent-soft", "--ok", "--ok-bg", "--ok-line",
                   "--warm-bg", "--warm-line", "--warm-ink", "--box-bg", "--box-line", "--kw"];
    const vars = {};
    names.forEach(function(n){
      const v = cs.getPropertyValue(n).trim();
      if (v) vars[n] = v;
    });
    if (vars["--paper"]) vars["--bg"] = vars["--paper"];   // 教具常用别名
    return vars;
  }
  function novaEmbedTheme(){
    const dark = document.body.classList.contains("theme-dark");
    const msg = { kind: "nova-theme", theme: dark ? "dark" : "light", dark: dark, vars: embedThemeVars() };
    (window.__novaEmbedFrames || []).forEach(function(f){
      try { if (f.contentWindow) f.contentWindow.postMessage(msg, "*"); } catch(_) {}
    });
  }
  window.__novaEmbedTheme = novaEmbedTheme;
  // iframe 载入时把当前主题塞进去（首帧渲染前就生效，避免白底闪一下）
  function embedThemeBoot(){
    const dark = document.body.classList.contains("theme-dark");
    const json = JSON.stringify({ kind: "nova-theme", theme: dark ? "dark" : "light", dark: dark, vars: embedThemeVars() })
      .replace(/</g, "\\u003c");
    return '<script>(function(){' +
      'function a(m){if(!m||m.kind!=="nova-theme")return;var r=document.documentElement;' +
      'var t=m.theme==="dark"?"dark":"light";' +
      'r.setAttribute("data-theme",t);r.setAttribute("data-nova-theme",t);' +
      'r.style.colorScheme=t;' +
      'try{window.dispatchEvent(new CustomEvent("nova-theme",{detail:m}));}catch(_){}}' +
      // 同步补发一次 message：教具里已有的 message 监听（如可旋转立体）在首帧就把主题应用上，避免先亮后暗
      'function n(m){a(m);try{window.dispatchEvent(new MessageEvent("message",{data:m}));}catch(_){}}' +
      'window.addEventListener("message",function(e){a(e.data);},false);' +
      'n(' + json + ');' +
      '})();<\/script>';
  }
  // 教具 iframe 拿走焦点后，方向键 / PageUp / PageDown 进不到课件：在教具里挂一个只转发的键盘桥
  window.__novaEmbedFrames = window.__novaEmbedFrames || [];
  const embedKeyBridge = '<script>document.addEventListener("keydown",function(e){' +
    'if(e.key==="ArrowRight"||e.key==="ArrowLeft"||e.key==="PageDown"||e.key==="PageUp"||e.key===" "){' +
    'try{parent.postMessage({kind:"nova-embed-key",key:e.key},"*")}catch(_){}}},true);<\/script>';
  window.addEventListener("message", function(ev){
    const d = ev && ev.data;
    if (!d || d.kind !== "nova-embed-key") return;
    const from = (window.__novaEmbedFrames || []).some(function(f){ return f.contentWindow === ev.source; });
    if (!from) return;   // 只认本页包间 iframe 发来的
    try {
      window.dispatchEvent(new KeyboardEvent("keydown", { key: String(d.key || ""), bubbles: true }));
    } catch(_) {}
  });
  // ── 渲染 ──
  function render(keepReveal){
    const item = flat[i];
    if (!item){ return; }
    const s = item.s, c = item.c;
    stopDistribute();
    $("lessonTitle").innerHTML = esc(D.title || "整课课件") +
      '<span>' + esc([D.grade, D.chapter, (D.duration || 45) + " 分钟"].filter(Boolean).join(" · ")) + '</span>';
    $("kick").innerHTML = '<span class="no">' + (item.ci + 1) + '</span>' + esc(c.label) +
      '<span class="min">· ' + (c.minutes || 0) + ' 分钟</span>';
    $("title").textContent = s.title || "";
    // ── 页级闸门（deck v3）：先定本页答案能不能出，再渲染内容块 ──
    v3Now = isV3(s);
    // 步骤时间线页：全部元素一次渲染、带 data-bstep，由单一游标 applyStep 控制显示，
    // 不再用「揭示闸门」的渲染时裁剪，也不再用「逐条 units」的 DOM 扫描。
    tlMode = (s.stepCount | 0) > 0;
    // 时间线：先定本页游标。揭示卡要在渲染正文之前就知道「到哪张」，没到的揭示先不进 DOM，
    // 这样每页只有当前步可见的内容参与排版与 MathJax，翻页不会因为塞了整页答案而变慢。
    let tlCur = 0;
    if (tlMode){
      const max = s.stepCount | 0;
      // 编辑态（窗口里设了 __novaEdMark）且没开「预览」：整页展开到最后一步，
      // 否则第 2 步以后的元素在编辑区里是隐藏的，选不中也改不了
      if (window.__novaEdMark && !prefs.steps) stepAt[i] = max;
      else if (!keepReveal) stepAt[i] = (!prefs.steps || revealAllNext) ? max : Math.min(1, max);
      if (stepAt[i] == null) stepAt[i] = Math.min(1, max);
      stepAt[i] = Math.max(0, Math.min(stepAt[i], max));
      revealAllNext = false;
      tlCur = stepAt[i];
    }
    const gateN = v3Now ? gateCount(s) : 0;
    const gateAt = v3Now ? gateShown(s, i) : 0;
    gateOpen = tlMode ? true : (!v3Now || gateN === 0 || gateAt >= gateN);
    // 参考层：讲解 / 归纳 / 提醒默认收起，主区只留题；老师按「参考」才展开
    const rawBlocks = s.blocks || [];
    // 块级字号 / 字体 / 颜色（编辑器里改的）：zoom 会跟着重新排版，不会像 transform 那样和旁边文字重叠
    // 颜色只认语义色（与 C# NormColor 同一套），走主题变量，亮暗自动跟随
    const COLOR_VAR = { hot:"--hot", ok:"--ok", accent:"--accent", kw:"--kw", box:"--box-ink", ink:"--ink" };
    const blkStyle = function(b){
      const css = [];
      const z = Number(b && b.scale);
      if (z && Math.abs(z - 1) > 0.005) css.push("zoom:" + z);
      const f = String((b && b.font) || "").replace(/[^A-Za-z0-9 ]/g, "");
      if (f) css.push("font-family:'" + f + "',serif");
      const col = String((b && b.color) || "").toLowerCase();
      if (COLOR_VAR[col]){
        css.push("color:var(" + COLOR_VAR[col] + ")");
        // 揭示卡正文自带 color:var(--ok-ink)：在卡片/块上换掉这个变量，卡内文字才跟着变
        css.push("--ok-ink:var(" + COLOR_VAR[col] + ")");
      }
      return css.length ? ' style="' + css.join(";") + '"' : "";
    };
    // 揭示卡的块级字号 / 字体：和正文块同一套机制（编辑器里 A−A＋ / 字体下拉改的）
    const revStyle = blkStyle;
    // 额外元素（并列条目 / 对比卡 / 结论条）的块级字号 / 字体：和块同一套写法（scale→zoom、font→font-family）
    const xStyle = function(x){
      return blkStyle({ scale: x && x.scale, font: x && x.font });
    };
    // 额外元素的步号：>0 且是时间线页时，按步出现（与块同一套 .rv / data-bstep 机制）
    const xStepCls = function(st){ return tlMode && (st | 0) > 0 ? " rv" : ""; };
    const xStepAttr = function(st){ return tlMode && (st | 0) > 0 ? ' data-bstep="' + (st | 0) + '"' : ""; };
    // 新式封面（灵犀《封面规范》）：六要素齐全，整屏独立排版；水印直接写 Unicode，不走 MathJax
    const coverHtml = function(){
      const name = D.lessonName || D.title || "";
      const v = String(D.coverVariant || "").toUpperCase();
      const variant = v === "A" || v === "B" ? v : (name.length > 6 ? "B" : "A");
      // 封面各行字号（编辑器选中某一行 A−A＋ 改的）：用 zoom 缩放，不破坏原有版式。
      // 设计默认：A 版式的小字行按老师 5.2 复习课调整过的比例放大（老师仍可在编辑器里逐行改回去）。
      const dflt = { brand: 2, edition: 2, chapter: 2.3, no: 1.7, period: 2.5, org: 2.5 };
      const csz = function(f){
        const m = D.coverScales || {};
        const has = (m[f] != null && Number(m[f]) > 0);
        const n = has ? Number(m[f]) : (variant === "A" ? (dflt[f] || 1) : 1);
        return (n && Math.abs(n - 1) > 0.005) ? ' style="zoom:' + n + '"' : "";
      };
      const brand = esc(D.brand || "Nova 课件").replace("课件", "<em>课件</em>");
      // 各行文字走一遍行内标记（**加粗** / ==ok:上色==）：老师在编辑器里给「总第 n 课时」这类字上过色，
      // 以前走 esc 会把标记原样印在封面上（==ok== 露出来）
      const cvText = function(t){ return t ? rich(String(t)) : ""; };
      const chapter = cvText(D.chapter);
      const no = cvText(D.lessonNo);
      const period = cvText(D.period);
      const org = cvText(D.org);
      const edition = cvText(D.edition);
      const wm = D.coverWatermark ? '<div class="cover-wm" data-cf="wm"' + csz("wm") + '>' + esc(D.coverWatermark) + '</div>' : "";
      const long = name.length > 10 ? " cover-long" : "";
      const lesson = '<div class="cover-lesson" data-cf="lesson"' + csz("lesson") + '>' + rich(name) + '</div>';
      if (variant === "B"){
        return '<div class="cover cover-b' + long + '" data-cover="1">' + wm +
          '<div class="cover-top"><span class="cover-brand" data-cf="brand"' + csz("brand") + '>' + brand + '</span>' +
          '<span class="cover-sep"></span><span class="cover-edition" data-cf="edition"' + csz("edition") + '>' + edition + '</span></div>' +
          (chapter ? '<div class="cover-chapter" data-cf="chapter"' + csz("chapter") + '>' + chapter + '</div>' : '') +
          (no ? '<div class="cover-no" data-cf="no"' + csz("no") + '>' + no + '</div>' : '') +
          lesson +
          (period ? '<div class="cover-period" data-cf="period"' + csz("period") + '>' + period + '</div>' : '') +
          '<div class="cover-rule"></div>' +
          (org ? '<div class="cover-org" data-cf="org"' + csz("org") + '>' + org + '</div>' : '') +
          '</div>';
      }
      return '<div class="cover cover-a' + long + '" data-cover="1">' + wm +
        '<div class="cover-top"><span class="cover-brand" data-cf="brand"' + csz("brand") + '>' + brand + '</span>' +
        '<span class="cover-edition" data-cf="edition"' + csz("edition") + '>' + edition + '</span></div>' +
        (chapter ? '<div class="cover-chapter" data-cf="chapter"' + csz("chapter") + '>' + chapter + '</div>' : '') +
        (no ? '<div class="cover-no" data-cf="no"' + csz("no") + '>' + no + '</div>' : '') +
        lesson +
        (period ? '<div class="cover-period" data-cf="period"' + csz("period") + '>' + period + '</div>' : '') +
        '<div class="cover-rule"></div>' +
        (org ? '<div class="cover-org" data-cf="org"' + csz("org") + '>' + org + '</div>' : '') +
        '</div>';
    };
    const blkHtml = function(b){
      let h = blockHtml(b);
      if (!h) return "";
      const st = blkStyle(b);
      if (st) h = h.replace(/^<([a-zA-Z][\w-]*)/, '<$1' + st);
      // 编辑器（DeckEditorHtml）在页面里打开时，用注释标出每个块的数据下标；
      // 注释不参与排版，播放时这段走不到（__novaEdMark 只在编辑页设置）
      return window.__novaEdMark ? '<!--b:' + rawBlocks.indexOf(b) + '-->' + h : h;
    };
    const bodyEl = $("body");
    bodyEl.className = "";
    // 封面单独排：大标题居中 + 教材定位 + 目标卡（不留 2/3 空白）
    const isCover = (s.type || "").toLowerCase() === "cover";
    // 新式封面（灵犀《封面规范》）：meta 里写了 period / lesson_name / lesson_no / brand 就整屏独立排版；
    // 老课件没这些字段，继续走上面那套 is-cover（标题 + 目标卡），不影响已生成的课件
    const coverMode = isCover && !!(D.period || D.lessonName || D.lessonNo || D.brand);
    document.body.classList.toggle("is-cover", isCover && !coverMode);
    document.body.classList.toggle("cover-on", coverMode);
    // 交互件按「先说明、后动手」排：题干 / 说明块在前，拖拽件紧跟在说明下面
    let leadWidget = "";
    if (v3Now && s.widget){
      if (s.widget.kind === "slider"){
        // 滑块+几何联动：画布在上、滑块在下（学生先看图再拖）
        leadWidget = rawBlocks.map(blkHtml).join("") + widgetHtml(s, i);
      } else {
        let leadN = 0;
        while (leadN < rawBlocks.length && rawBlocks[leadN] &&
               rawBlocks[leadN].type !== "problem") leadN++;
        // 题干必须在卡片之前：有题干时，交互件排到题干后面（否则学生先看到卡片、题目还没出现）
        if (leadN < rawBlocks.length) leadN++;
        leadWidget = rawBlocks.slice(0, leadN).map(blkHtml).join("") +
                     widgetHtml(s, i) +
                     rawBlocks.slice(leadN).map(blkHtml).join("");
      }
    }
    bodyEl.innerHTML = leadWidget || rawBlocks.map(blkHtml).join("");
    // deck v3：页顶写清「学生这一页要做什么」；交互件已在正文里按「先说明、后动手」排好
    let headHtml = "";
    if (v3Now && s.do)
      headHtml += '<div class="task"><b>学生做</b><span>' + rich(s.do) + '</span></div>';
    if (v3Now && s.widget && !leadWidget) headHtml += widgetHtml(s, i);
    if (headHtml) bodyEl.insertAdjacentHTML("afterbegin", headHtml);
    // 封面：教材定位 + 目标卡（目标不是答案，直接可见，不再走揭示闸门）。新式封面走 coverHtml()
    if (isCover && !coverMode){
      const metaLine = [D.textbook, D.chapter].filter(Boolean).join(" · ");
      if (metaLine) bodyEl.insertAdjacentHTML("afterbegin", '<div class="covermeta">' + esc(metaLine) + '</div>');
      const goals = (s.reveal || []).filter(function(r){ return r && r.content; });
      if (goals.length)
        bodyEl.insertAdjacentHTML("beforeend", '<div class="covergoals">' +
          goals.map(function(r){ return '<div class="cg">' + rich(mathWords(r.content)) + '</div>'; }).join("") +
          '</div>');
    }
    // 教材插图：与题干并排（right/left）或上下（top/bottom）；缺图（data 为空）不渲染，由校验器报
    const figs = (s.figures || []);
    if (figs.length){
      const prob = bodyEl.querySelector(".problem");
      figs.forEach(function(f, fi){
        if (!f || !f.data) return;
        const lay = String(f.layout || "right").toLowerCase();
        const raw = Math.round((Number(f.width) || 0.3) * 100);
        // 左右并排：占题干宽度的 15%–45%；上下整行：允许到 100%（老师仍可用 A−A＋ 调小）；
        // 没有题干块的页也按 width 显示，否则插图工具条上的「大小」看起来完全没反应
        const w = lay === "right" || lay === "left" ? Math.max(15, Math.min(45, raw)) : Math.max(15, Math.min(100, raw));
        const fig = document.createElement("figure");
        fig.className = "fig";
        fig.setAttribute("data-fig", fi);
        fig.innerHTML = '<img src="' + f.data + '" alt="' + esc(f.alt || f.caption || "") + '">' +
                        (f.caption ? '<figcaption>' + esc(f.caption) + '</figcaption>' : '');
        if (prob && (lay === "right" || lay === "left")){
          // 同一页的左右图放进同一个两栏栅格：题干在左/右，图贴边
          let grid = prob.parentElement;
          if (!grid || !grid.classList || !grid.classList.contains("q-grid")){
            grid = document.createElement("div");
            grid.className = "q-grid";
            prob.parentNode.insertBefore(grid, prob);
            grid.appendChild(prob);
          }
          grid.style.gridTemplateColumns = lay === "left" ? (w + "% 1fr") : ("1fr " + w + "%");
          if (lay === "left") grid.insertBefore(fig, prob); else grid.appendChild(fig);
        } else if (prob && lay === "top"){
          if (w < 100) fig.style.cssText = "width:" + w + "%;margin:0 auto";
          prob.parentNode.insertBefore(fig, prob);
        } else if (prob){
          if (w < 100) fig.style.cssText = "width:" + w + "%;margin:0 auto";
          prob.parentNode.insertBefore(fig, prob.nextSibling);
        } else {
          if (w < 100) fig.style.cssText = "width:" + w + "%;margin:0 auto";
          bodyEl.appendChild(fig);
        }
      });
    }
    // 外部教具（包间）：构建期已把自包含 HTML 内联进页面数据，这里装进 sandbox iframe。
    // 用 srcdoc 属性赋值（不拼 HTML 属性字符串）：教具里的结束脚本标签 / 引号都不会破页。
    const emb = s.embed;
    if (emb && (emb.html || emb.alt || emb.caption)){
      const lay = String(emb.layout || "bottom").toLowerCase();
      const box = document.createElement("div");
      box.className = "embedbox";
      box.setAttribute("data-edx", "embed");
      box.setAttribute("data-emb-ratio", String(emb.height || 0));
      const edit = !!window.__novaEdMark;
      box.innerHTML = edit
        ? '<div class="embed-bar"><span class="eb-tag">外部教具</span>' +
          '<span class="embed-cap" contenteditable="true" data-emb-cap>' + esc(emb.caption || "") + '</span>' +
          '<button type="button" class="embed-del" data-emb-del>删除</button></div>'
        : "";
      if (emb.html){
        const frame = document.createElement("iframe");
        frame.className = "embed-frame";
        // 只给 allow-scripts：教具能跑自己的动画/拖拽，但碰不到课件 DOM，也不能跳转顶层
        frame.setAttribute("sandbox", "allow-scripts");
        frame.setAttribute("allow", "fullscreen");
        frame.setAttribute("title", emb.alt || emb.caption || "外部教具");
        frame.srcdoc = (emb.html || "") + embedThemeBoot() + embedKeyBridge;
        frame.addEventListener("load", novaEmbedTheme);
        box.appendChild(frame);
        window.__novaEmbedFrames.push(frame);
      } else {
        box.insertAdjacentHTML("beforeend", '<div class="embed-missing">' +
          esc(emb.alt || "外部教具未加载") + (emb.src ? '（' + esc(emb.src) + '）' : "") + '</div>');
      }
      if (!edit && emb.caption){
        const cap = document.createElement("div");
        cap.className = "embed-cap";
        cap.textContent = emb.caption;
        box.appendChild(cap);
      }
      if (edit){
        const capEl = box.querySelector("[data-emb-cap]");
        if (capEl) capEl.addEventListener("blur", function(){
          if (window.__novaEdEmbedCaption) window.__novaEdEmbedCaption(capEl.textContent);
        });
        const del = box.querySelector("[data-emb-del]");
        if (del) del.addEventListener("click", function(ev){
          ev.preventDefault(); ev.stopPropagation();
          if (window.__novaEdDeleteEmbed) window.__novaEdDeleteEmbed();
        });
      }
      const prob = bodyEl.querySelector(".problem");
      if (prob && (lay === "right" || lay === "left")){
        let grid = prob.parentElement;
        if (!grid || !grid.classList || !grid.classList.contains("q-grid")){
          grid = document.createElement("div");
          grid.className = "q-grid";
          prob.parentNode.insertBefore(grid, prob);
        }
        grid.style.gridTemplateColumns = lay === "left" ? "55% 1fr" : "1fr 55%";
        if (lay === "left") grid.insertBefore(box, prob); else grid.appendChild(box);
      } else if (prob && lay === "top"){
        prob.parentNode.insertBefore(box, prob);
      } else {
        // 默认 bottom：放在正文最后，教具吃掉整页剩余高度，后面的块不会被挤到屏幕外
        bodyEl.appendChild(box);
      }
      embedFitFrames();
    }
    // 表格（table，灵犀《Nova-table 表格元素规范》）：表题 / 表头 1–2 行（可跨列）/ 数据行 /
    // 对齐（默认首列 left、其余 center）/ 高亮（1 基）/ 脚注。表格是题干的一部分，紧跟题干与插图。
    // 空单元格写 &nbsp;（否则留空待填的表会塌）；列数按 span 累加，不能用 row.length。
    const tb = s.table;
    if (tb && ((tb.head || []).length || (tb.rows || []).length)){
      const cellSpan = function(c){ return c && c.span > 1 ? (c.span | 0) : 1; };
      const rowWidth = function(row){ return (row || []).reduce(function(a, c){ return a + cellSpan(c); }, 0); };
      const headRows = tb.head || [];
      const dataRows = tb.rows || [];
      const ncol = rowWidth(headRows.length ? headRows[0] : dataRows[0]);
      const align = (tb.align && tb.align.length)
        ? tb.align
        : Array.from({ length: ncol }, function(_, i){ return i === 0 ? "left" : "center"; });
      const alCls = function(i){
        const a = String(align[i] || (i === 0 ? "left" : "center")).toLowerCase();
        return a === "left" ? "al-l" : a === "right" ? "al-r" : "al-c";
      };
      const hl = tb.highlight || {};
      const hlRows = new Set((hl.rows || []).map(Number));
      const hlCols = new Set((hl.cols || []).map(Number));
      const hlCells = new Set((hl.cells || []).map(String));
      const cellHtml = function(c){
        const t = c && typeof c === "object" ? String(c.t == null ? "" : c.t) : String(c == null ? "" : c);
        return t === "" ? "&nbsp;" : rich(mathWords(t));
      };
      let th = '<div class="tbl-wrap' + xStepCls(s.tableStep) + '" data-edx="table"' + xStepAttr(s.tableStep) +
               xStyle({ scale: s.tableScale, font: s.tableFont }) + '>';
      if (tb.caption) th += '<div class="tbl-cap">' + rich(mathWords(tb.caption)) + '</div>';
      th += '<table class="tbl">';
      if (headRows.length){
        th += '<thead>';
        headRows.forEach(function(row, ri){
          th += '<tr data-ts="head" data-r="' + ri + '">';
          let col = 1;
          (row || []).forEach(function(c, ci){
            const sp = cellSpan(c);
            const cls = ["mid", alCls(col - 1)];
            if (hlCols.has(col)) cls.push("hl");
            th += '<th class="' + cls.join(" ") + '" data-c="' + ci + '"' +
                  (sp > 1 ? ' colspan="' + sp + '"' : "") + '>' + cellHtml(c) + '</th>';
            col += sp;
          });
          th += '</tr>';
        });
        th += '</thead>';
      }
      if (dataRows.length){
        th += '<tbody>';
        dataRows.forEach(function(row, ri){
          const rIdx = ri + 1;
          th += '<tr data-ts="rows" data-r="' + ri + '">';
          let col = 1;
          (row || []).forEach(function(c, ci){
            const cls = [alCls(col - 1)];
            if (hlRows.has(rIdx) || hlCols.has(col) || hlCells.has(rIdx + "-" + col)) cls.push("hl");
            th += '<td class="' + cls.join(" ") + '" data-c="' + ci + '">' + cellHtml(c) + '</td>';
            col += cellSpan(c);
          });
          th += '</tr>';
        });
        th += '</tbody>';
      }
      th += '</table>';
      if (tb.note) th += '<div class="tbl-note">' + rich(mathWords(tb.note)) + '</div>';
      bodyEl.insertAdjacentHTML("beforeend", th + '</div>');
    }
    // 渲染器插件（renderers/ 里的实验组件）：插件只产片段，外壳 / 步号 / 缩放 / 显隐由 Nova 包；
    // 一次渲染全部内容，逐拍元素由 applyStep 按 data-pbeat 统一显隐（不重渲染，版面高度稳定）。
    (D.plugins || []).forEach(function(pl){
      const pdata = pl && s[pl.type];
      if (!pdata) return;
      const pstep = s[pl.type + "Step"] | 0;
      const uid = "p" + i + "-" + pl.type;
      let ph = '<div class="plug plug-' + pl.type + xStepCls(pstep) + '" data-edx="' + pl.type +
               '" data-pbase="' + pstep + '"' + xStepAttr(pstep) +
               xStyle({ scale: s[pl.type + "Scale"], font: s[pl.type + "Font"] }) + '>';
      ph += renderPlugin(pl.type, pdata, { uid: uid, beat: null });
      ph += '</div>';
      bodyEl.insertAdjacentHTML("beforeend", ph);
    });
    // 分配律展开（distribute，灵犀《distribute 字段规范》）：原式一整行 + ↓ + 结果。
    // 三行共用一个 grid、逐列严格对齐；首项 justify-self:center，其余项 start（负号才能一刀齐平）。
    const dst = s.distribute;
    if (dst && String(dst.factor || "").trim() && (dst.terms || []).length){
      const terms = dst.terms || [];
      const n = terms.length;
      const anim = String(dst.animate || "").toUpperCase() === "B";
      const txt = function(v){ return v ? rich(mathWords(v)) : ""; };
      // 字号 / 字体与列模板合并成同一个 style（两个 style 属性会互相覆盖，列模板就丢了）
      const dstCss = ["grid-template-columns:auto repeat(" + n + ",auto) auto"];
      const dstZoom = Number(s.distributeScale);
      if (dstZoom && Math.abs(dstZoom - 1) > 0.005) dstCss.push("zoom:" + dstZoom);
      const dstFont = String(s.distributeFont || "").replace(/[^A-Za-z0-9 ]/g, "");
      if (dstFont) dstCss.push("font-family:'" + dstFont + "',serif");
      let dh = '<div class="dst' + (anim ? " dst-anim" : "") + xStepCls(s.distributeStep) + '" data-edx="distribute"' +
               xStepAttr(s.distributeStep) + ' data-anim="' + (anim ? "B" : "") + '"' +
               ' style="' + dstCss.join(";") + '">';
      // 行 1：6( x −2000 ) 一整行（括号各自一格，紧贴内容）
      dh += '<div class="dst-src" style="grid-row:1;grid-column:1">' +
            '<span class="dst-fac" data-f="factor">' + txt(dst.factor) + '</span>' +
            '<span class="dst-paren">(</span></div>';
      terms.forEach(function(t, k){
        const col = k + 2;
        dh += '<span class="dst-term" data-di="' + k + '" data-f="before" style="grid-row:1;grid-column:' +
              col + ';justify-self:' + (k === 0 ? "center" : "start") + '">' + txt(t.before) + '</span>';
      });
      dh += '<div class="dst-src" style="grid-row:1;grid-column:' + (n + 2) + '">' +
            '<span class="dst-paren">)</span></div>';
      // 行 2：逐项向下箭头（变号的项标红）
      terms.forEach(function(t, k){
        dh += '<span class="dst-arrow' + (t.changed ? " chg" : "") + '" style="grid-row:2;grid-column:' +
              (k + 2) + '">↓</span>';
      });
      // 行 3：乘开结果，与行 1 逐列对齐
      terms.forEach(function(t, k){
        const col = k + 2;
        dh += '<span class="dst-res' + (t.changed ? " chg" : "") + '" data-di="' + k + '" data-f="after" ' +
              'style="grid-row:3;grid-column:' + col + ';justify-self:' + (k === 0 ? "center" : "start") + '">' +
              txt(t.after) + '</span>';
      });
      dh += '</div>';
      if (dst.note) dh += '<div class="dst-note" data-f="note">' + txt(dst.note) + '</div>';
      if (anim) dh += '<button class="dst-replay" type="button">重播</button>';
      bodyEl.insertAdjacentHTML("beforeend", dh);
      if (anim){
        const box = bodyEl.querySelector('.dst-anim');
        if (box){
          const btn = bodyEl.querySelector(".dst-replay");
          if (btn) btn.addEventListener("click", function(ev){ ev.stopPropagation(); playDistribute(box); });
          // 有时间线时等到「分配律展开」那一步再播；否则进页就播
          dstPending = tlMode && (s.distributeStep | 0) > (stepAt[i] | 0)
            ? { step: s.distributeStep | 0, box: box } : null;
          if (!dstPending) setTimeout(function(){ playDistribute(box); }, 260);
        }
      }
    }
    // 流程条（steps，灵犀《steps 纵向流水线 v4》）：一条式子从上往下连续推，
    // 动作（红）缩进挂在式子下方、说明（灰）在动作右侧；只有显式 steps_layout: horizontal
    // 才走 2 步横向卡片（先后不能读成并列）。步数超限由校验器报，渲染层不静默丢步。
    const stepItems = (s.steps || []).filter(function(x){ return x && (String(x.title || "").trim() || String(x.formula || "").trim()); });
    if (stepItems.length){
      const N = stepItems.length;
      const ORDINAL = ["第一步", "第二步", "第三步", "第四步", "第五步"];
      const layCfg = String(s.stepsLayout || "").toLowerCase();
      const lay = layCfg === "horizontal" ? "horizontal" : "vertical";
      const head = ' data-edx="steps"';
      const txt = function(v){ return v ? rich(mathWords(v)) : ""; };
      if (lay === "horizontal"){
        let sh = '<div class="stp2' + xStepCls(s.stepsStep) + '"' + head + xStepAttr(s.stepsStep) +
                 xStyle({ scale: s.stepsScale, font: s.stepsFont }) + '>';
        stepItems.forEach(function(x, k){
          if (k > 0) sh += '<div class="stp-mid">→</div>';
          sh += '<div class="stp-card" data-si="' + k + '">' +
                '<div class="stp-label" data-f="label">' + esc(x.label || ORDINAL[k] || String(k + 1)) + '</div>' +
                '<div class="stp-title" data-f="title">' + txt(x.title) + '</div>' +
                (x.formula ? '<div class="stp-formula" data-f="formula">' + txt(x.formula) + '</div>' : '') +
                '<div class="stp-arrow">↓</div>' +
                (x.result ? '<div class="stp-result" data-f="result">' + txt(x.result) + '</div>' : '') +
                (x.note ? '<div class="stp-note" data-f="note">' + txt(x.note) + '</div>' : '') +
                '</div>';
        });
        bodyEl.insertAdjacentHTML("beforeend", sh + '</div>');
      } else {
        // 式子序列：第 1 步用 formula，之后全部用上一步的 result（steps[k].formula 只在 k=0 用）
        const fs = [0, 0, 42, 37, 34, 31, 28][Math.max(2, Math.min(N, 6))];
        const css = ["--fs:" + fs + "px"];
        const z = +(s.stepsScale || 0);
        if (z && Math.abs(z - 1) > 0.005) css.push("zoom:" + z);
        const ff = String(s.stepsFont || "").replace(/[^A-Za-z0-9 ]/g, "");
        if (ff) css.push("--ff:'" + ff + "',serif");
        // 最后一式：解完了（x = 数字）才绿色高亮；停在半路（如 3x−4x=−25−20）不高亮
        const solvedOf = function(v){
          return /^\s*[a-zA-Z]\s*=/.test(String(v || "").replace(/\\\(|\\\)/g, ""));
        };
        const tail = String(stepItems[N - 1].result || "");
        // 逐行往下推：每一行式子 / 每一行动作各占一拍；容器不整块隐藏（子行用 visibility 占位）
        const lineCls = function(i){ return tlMode && (s.stepsStep | 0) > 0 ? " rv" : ""; };
        const lineAttr = function(i){
          return tlMode && (s.stepsStep | 0) > 0 ? ' data-bstep="' + ((s.stepsStep | 0) + i) + '"' : "";
        };
        // 等号竖直对齐（灵犀《版式与视觉规范》§10.1）：把式子按「顶层等号」切成左项 / = / 右项 三格，
        // 左项右对齐、右项左对齐；三格的第一列宽由 flowEqAlign() 统一钉成像素值，所有 = 才落在同一条竖线上。
        // 数学外壳 \( … \) 先摘掉，切完再逐段包回去（否则 = 会切在数学环境之外）。
        const eqCells = function(v, isFinal){
          const raw0 = String(v || "");
          const mm = raw0.match(/^\s*(\\\(|\\\[)([\s\S]*?)(\\\)|\\\])\s*$/);
          const open = mm ? mm[1] : "", close = mm ? mm[3] : "";
          const raw = mm ? mm[2] : raw0;
          let depth = 0, at = -1;
          for (let i = 0; i < raw.length; i++){
            const ch = raw.charAt(i);
            if (ch === "\\"){ i++; continue; }          // 跳过 \text / \le 这类命令
            if (ch === "{") depth++;
            else if (ch === "}") depth = Math.max(0, depth - 1);
            else if (ch === "=" && depth === 0){ at = i; break; }
          }
          const part = function(t){
            const x = String(t || "").replace(/^\s+|\s+$/g, "");
            return x ? txt(open ? open + x + close : x) : "";
          };
          const pill = function(h){ return isFinal ? '<span class="flw-pill">' + h + '</span>' : h; };
          if (at < 0) return '<span class="flw-all">' + txt(raw0) + '</span>';
          return '<span class="flw-l">' + pill(part(raw.slice(0, at))) + '</span>' +
                 '<span class="flw-eqs">' + pill("=") + '</span>' +
                 '<span class="flw-r">' + pill(part(raw.slice(at + 1))) + '</span>';
        };
        let li = 0;
        let sh = '<div class="flw"' + head + ' style="' + css.join(";") + '">';
        for (let k = 0; k < N; k++){
          const st = stepItems[k];
          const eq = k === 0 ? (st.formula || st.result || "")
                             : (stepItems[k - 1].result || st.formula || "");
          // 数据校验：上一步的 result 应当就是这一步的 formula，不等多半是 YAML 写漏 / 写反
          if (k > 0 && st.formula && stepItems[k - 1].result && st.formula !== stepItems[k - 1].result)
            console.warn("[steps] 第 " + (k + 1) + " 步的 formula 与上一步 result 不一致：",
                         st.formula, "≠", stepItems[k - 1].result);
          // 最后一步没写 result 时，收在这一行式子上（不高亮：还没走到终点）
          sh += '<div class="flw-eq' + lineCls(li) + '"' + lineAttr(li) +
                ' data-si="' + (k === 0 ? 0 : k - 1) + '" data-f="' +
                (k === 0 ? "formula" : "result") + '">' + eqCells(eq, false) + '</div>';
          li++;
          sh += '<div class="flw-op' + (k === N - 1 ? " end" : "") + lineCls(li) + '"' + lineAttr(li) +
                ' data-si="' + k + '">' +
                '<span class="flw-arw">↓</span>' +
                '<span class="flw-act" data-f="title">' + esc(st.title) + '</span>' +
                (st.note ? '<span class="flw-note" data-f="note">' + txt(st.note) + '</span>' : '') +
                '</div>';
          li++;
        }
        if (tail){
          sh += '<div class="flw-eq' + (solvedOf(tail) ? " final" : "") + lineCls(li) + '"' + lineAttr(li) +
                ' data-si="' + (N - 1) + '" data-f="result">' + eqCells(tail, true) + '</div>';
        }
        bodyEl.insertAdjacentHTML("beforeend", sh + '</div>');
      }
    }
    // 并列条目（题组 / 多问 / 分层题）：`标签｜正文`，grid 两列做悬挂缩进；
    // 一次性全显示、不参与揭示（学生先看全 5 道题，再逐条看答案）
    const listItems = (s.items || []).filter(function(x){ return x && String(x).trim().length; });
    if (listItems.length){
      const N = listItems.length;
      let lh = '<ol class="ilist' + xStepCls(s.itemsStep) + '" data-count="' + N + '" data-edx="items"' +
               xStepAttr(s.itemsStep) + xStyle({ scale: s.itemsScale, font: s.itemsFont }) + '>';
      for (let k = 0; k < N; k++){
        const raw = String(listItems[k]);
        const bar = raw.indexOf("\uFF5C");          // 全角竖线 U+FF5C
        const tag = bar >= 0 ? raw.slice(0, bar).trim() : "";
        const txt0 = bar >= 0 ? raw.slice(bar + 1).trim() : raw.trim();
        // data-layer 取标签首字母（B / C / D），只用来上色；无标签时显示序号
        const layer = /^[A-Za-z]/.test(tag) ? tag.charAt(0).toUpperCase() : "";
        let txt;
        try { txt = rich(mathWords(txt0)); } catch (e) { txt = esc(txt0); }
        lh += '<li class="li-item"' + (layer ? ' data-layer="' + layer + '"' : "") + ' data-i="' + k + '">' +
              '<span class="li-badge">' + esc(tag || String(k + 1)) + '</span>' +
              '<span class="li-text">' + txt + '</span></li>';
      }
      lh += '</ol>';
      bodyEl.insertAdjacentHTML("beforeend", lh);
      // 悬挂缩进：列宽取本页最宽的徽章（「必做 1」这种 4 字标签也放得下），所有行共用同一个值
      let maxW = 0;
      bodyEl.querySelectorAll(".ilist .li-badge").forEach(function(b){
        maxW = Math.max(maxW, b.getBoundingClientRect().width);
      });
      const colW = maxW > 0 ? Math.ceil(maxW + 8) + "px" : "3.2em";
      bodyEl.querySelectorAll(".ilist .li-item").forEach(function(li){
        li.style.gridTemplateColumns = colW + " 1fr";
      });
      // 数据完整性硬校验：有 N 条就必须出现 N 条 —— 静默丢题比版面溢出严重，不许「通过」
      const rendered = bodyEl.querySelectorAll(".ilist .li-item").length;
      if (rendered !== N){
        const msg = "第 " + (i + 1) + " 页「" + (s.title || "") + "」并列条目 " + N + " 条，只渲染了 " + rendered + " 条";
        window.__novaItemsError = msg;
        bodyEl.insertAdjacentHTML("afterbegin",
          '<div style="color:#c0392b;font-weight:800;padding:6px 12px">' + esc(msg) + '</div>');
        throw new Error(msg);
      }
    }
    // 对比卡 / 卡片网格共用同一张卡（灵犀《对比卡最小实现》的 DOM 契约）：
    // .cmp-card(cmp-a/cmp-b/cmp-bad/cmp-good/cmp-warn) > .cmp-h(i+head) / .cmp-tag / .cmp-row / .cmp-body / .cmp-res / .cmp-verdict / .cmp-f
    const toneCls = function(c){
      const t = String(c.tone || "blue").toLowerCase();
      // 对错验证（有 rows / result / verdict）用 bad / good，方法对比用 a / b
      const check = !!((c.rows || []).length || c.result || c.verdict);
      if (t === "red") return "cmp-bad";
      if (t === "amber") return "cmp-warn";
      if (t === "green") return check ? "cmp-good" : "cmp-b";
      if (t === "blue") return "cmp-a";
      return check ? "cmp-good" : "cmp-b";
    };
    const cmpCard = function(c, ci, step, allowGeo){
      let h = '<div class="cmp-card ' + toneCls(c) + xStepCls(step || 0) + '" data-ci="' + ci + '"' +
              xStepAttr(step || 0) + '>';
      h += '<div class="cmp-h"><i>' + esc(c.mark || "") + '</i>' + rich(c.head || "") + '</div>';
      if (c.tag) h += '<div class="cmp-tag">' + rich(c.tag) + '</div>';
      // 卡片小图（card geo）：head 之下、body 之上；恒为静态全画（无 anim / step）
      const cg = allowGeo ? c.geo : null;
      if (cg && ((cg.shapes || []).length || (cg.marks || []).length)){
        const gd = JSON.stringify({ shapes: cg.shapes || [], marks: cg.marks || [], objects: cg.objects || [] });
        h += '<div class="cmp-fig">' +
             '<canvas class="geocv" data-mini="1" data-geo="' + esc(gd) + '"></canvas>' +
             (cg.caption ? '<div class="cmp-fig-cap">' + esc(cg.caption) + '</div>' : '') +
             '</div>';
      }
      const rows = c.rows || [];
      if (rows.length) rows.forEach(function(r, ri){ h += '<div class="cmp-row" data-ri="' + ri + '">' + rich(mathWords(r)) + '</div>'; });
      else if (c.body) h += '<div class="cmp-body">' + rich(mathWords(c.body)) + '</div>';
      if (c.result) h += '<div class="cmp-res">' + rich(mathWords(c.result)) + '</div>';
      if (c.verdict) h += '<div class="cmp-verdict">' + esc(c.verdict) + '</div>';
      if (c.formula) h += '<div class="cmp-f">' + rich(c.formula) + '</div>';
      return h + '</div>';
    };
    const hasCardContent = function(c){
      return c && (c.head || c.mark || c.body || (c.rows || []).length || c.formula);
    };
    // 对比卡（YAML compare）：恰好两张并排 + 中间 VS
    const cmps = (s.compare || []).filter(hasCardContent);
    if (cmps.length >= 2){
      bodyEl.insertAdjacentHTML("beforeend",
        '<div class="cmp2' + xStepCls(s.compareStep) + '" data-edx="compare"' + xStepAttr(s.compareStep) +
        xStyle({ scale: s.compareScale, font: s.compareFont }) + '>' +
        cmpCard(cmps[0], 0) + '<div class="cmp-mid">VS</div>' + cmpCard(cmps[1], 1) + '</div>');
    }
    // 结论条是独立元素：任何页型写了 footer 都要画出来。
    // 原来嵌在「对比卡 ≥2 张」分支里，practice / cardgrid 页的结论条根本不渲染，
    // 但注册表照样给它占一拍 —— 老师插入结论条后看不见它，还多一拍点了没反应。
    if (s.footer)
      bodyEl.insertAdjacentHTML("beforeend",
        '<div class="cmp-foot' + xStepCls(s.footerStep) + '" data-edx="footer"' + xStepAttr(s.footerStep) +
        xStyle({ scale: s.footerScale, font: s.footerFont }) + '>' + rich(mathWords(s.footer)) + '</div>');
    // 卡片网格（YAML cardGrid）：1–8 张卡自动布局，布局全由 CSS 按 data-cards 决定；
    // 2 张且 vs=true 时中间加 VS（= 对比卡）；超过 8 张只画前 8 张（校验器提示拆页）
    const cgs = (s.cardGrid || []).filter(hasCardContent);
    if (cgs.length > 0){
      const n = Math.min(cgs.length, 8);
      const vs = !!s.cardGridVs && n === 2;
      // 逐卡揭示：每张卡各占一拍（按 ①②③④ 顺序）；整组模式仍是整块 1 拍
      const base = s.cardGridStep | 0;
      const each = !!s.cardGridEach && n > 1 && base > 0;
      let gh = '<div class="cg' + (each ? "" : xStepCls(base)) + '" data-edx="cardgrid" data-cards="' + n +
               '" data-vs="' + (vs ? 1 : 0) + '"' + (each ? ' data-each="1"' : "") + xStepAttr(base) +
               xStyle({ scale: s.cardGridScale, font: s.cardGridFont }) + '>';
      for (let ci = 0; ci < n; ci++){
        gh += cmpCard(cgs[ci], ci, each ? base + ci : 0, true);
        if (vs && ci === 0) gh += '<div class="cmp-mid">VS</div>';
      }
      bodyEl.insertAdjacentHTML("beforeend", gh + '</div>');
    }
    // 新式封面：整屏独立排版，不复用内容页骨架（没有「学生做」、没有题干块、没有目标卡）
    if (coverMode){
      bodyEl.innerHTML = coverHtml();
      bodyEl.className = "cover-host";
    }
    // 移项搬家图（moveVisual）：上下两行方程 + 交叉箭头 + 定义黄框 + 依据绿条（静态、不飞）。
    // 有搬家图时不再渲染 reveals（搬家图替代文字描述）。
    if (!isCover && s.moveVisual && s.moveVisual.before && s.moveVisual.after){
      const mvTone = {};
      (s.moveVisual.moves || []).forEach(function(m){ if (m && m.id) mvTone[m.id] = (m.tone === "accent" ? "accent" : "hot"); });
      const mvRow = function(text){
        return String(text || "").replace(/\{(\w+)\}([\s\S]*?)\{\/\1\}/g, function(_, id, inner){
          const tone = mvTone[id] || "hot";
          return '<span class="mv-hl mv-' + tone + '" data-mv-id="' + id + '">' + esc(inner) + '</span>';
        });
      };
      const mvDef = String(s.moveVisual.definition || "").replace(/\*\*([\s\S]+?)\*\*/g, "<b>$1</b>");
      const mvBasis = String(s.moveVisual.basis || "");
      // 三段各占一步：图（moveVisualStep）→ 定义（+1）→ 依据（+2），讲完整个概念再往下
      const mvStep = s.moveVisualStep | 0;
      const defStep = mvStep > 0 && mvDef ? mvStep + 1 : 0;
      const basisStep = mvStep > 0 && mvBasis ? (mvDef ? mvStep + 2 : mvStep + 1) : 0;
      // 外层 .mv 带 data-edx，编辑器里整件可选中 / 改步号 / 删除；里面各字段带 data-mvf 就地改字
      let mh = '<div class="mv" data-edx="movevisual">';
      mh += '<div class="mv-wrap' + xStepCls(mvStep) + '"' + xStepAttr(mvStep) + '>';
      mh += '<div class="mv-row mv-before" data-mvf="before">' + mvRow(s.moveVisual.before) + '</div>';
      mh += '<div class="mv-row mv-after" data-mvf="after">' + mvRow(s.moveVisual.after) + '</div>';
      mh += '<svg class="mv-arrows"><defs>' +
            '<marker id="mvAHot" markerWidth="14" markerHeight="14" refX="10" refY="7" orient="auto" markerUnits="userSpaceOnUse">' +
            '<path d="M1,1 L12,7 L1,13 Z" class="mv-mk-hot"/></marker>' +
            '<marker id="mvAAcc" markerWidth="14" markerHeight="14" refX="10" refY="7" orient="auto" markerUnits="userSpaceOnUse">' +
            '<path d="M1,1 L12,7 L1,13 Z" class="mv-mk-accent"/></marker>' +
            '</defs>';
      (s.moveVisual.moves || []).forEach(function(m){
        if (!m || !m.id) return;
        const tone = m.tone === "accent" ? "accent" : "hot";
        mh += '<path class="mv-a-' + tone + '" data-mv-from="' + m.id +
              '" marker-end="url(#' + (tone === "accent" ? "mvAAcc" : "mvAHot") + ')"/>';
      });
      mh += '</svg></div>';
      if (mvDef) mh += '<div class="mv-def' + xStepCls(defStep) + '"' + xStepAttr(defStep) + '>' +
                       '<div class="mv-def-l">定义</div>' +
                       '<div class="mv-def-t" data-mvf="definition">' + mvDef + '</div></div>';
      if (mvBasis) mh += '<div class="mv-basis' + xStepCls(basisStep) + '"' + xStepAttr(basisStep) +
                         ' data-mvf="basis">' + rich(mathWords(mvBasis)) + '</div>';
      mh += '</div>';
      bodyEl.insertAdjacentHTML("beforeend", mh);
    }
    if (tlMode && !isCover && !s.moveVisual){
      // 时间线：揭示卡一次全部进 DOM，未到步的用 .rv 收起（applyStep 按 data-bstep 放出来）。
      // 这样「终态高度」量得到，vCenter 的顶边才稳定（逐条登场不跳），fitStage 也能按整页定字号。
      // 做减法：揭示卡就是「规范解答」，不再显示「揭示 1/2」标签，行与行紧密排列。
      const revAll = s.reveal || [];
      if (revAll.length){
        let rh = '<div class="revbox sol">';
        revAll.forEach(function(r, k){
          if (!r || !String(r.content || "").trim()) return;
          const rs = r.step | 0;
          rh += '<div class="rev-item' + (rs > 0 ? " rv" : "") + '" data-bstep="' + rs +
                '" data-rstep="' + rs + '" data-ridx="' + k + '"' + revStyle(r) + '>' +
                '<div class="rev-body">' + rich(mathWords(r.content || "")) + '</div></div>';
        });
        bodyEl.insertAdjacentHTML("beforeend", rh + '</div>');
      }
    } else if (!isCover && !s.moveVisual && v3Now && gateAt > 0 && (s.reveal || []).length){
      const revAll = s.reveal;
      let rh = '<div class="revbox sol">';
      for (let k = 0; k < Math.min(gateAt, revAll.length); k++){
        const r = revAll[k] || {};
        rh += '<div class="rev-item" data-ridx="' + k + '"' + revStyle(r) + '><div class="rev-body">' + rich(mathWords(r.content || "")) + '</div></div>';
      }
      bodyEl.insertAdjacentHTML("beforeend", rh + '</div>');
    }
    // 易错对比卡（errorPair）：讲完解答才「关闭」错误 —— 排在揭示之后，一步整件出现。
    // 正确在左绿 ✓、错误在右红 ✗；只高亮「变的那一处符号」，各配一句错因，底部一句铁律。
    if (!isCover && s.errorPair && (s.errorPair.right || {}).body && (s.errorPair.wrong || {}).body){
      // 高亮：按 hl 里的原文子串切分式子，命中段单独包一层底色 span。
      // MathJax 不认 \( … \) 内部的 HTML，所以先把式子拆成多段行内公式再分别排版。
      const hlFormula = function(raw, marks, cls){
        const text = String(raw || "");
        const ms = (marks || []).map(function(x){ return String(x || ""); }).filter(function(x){ return x.length; });
        if (!ms.length) return rich(mathWords(text));
        const wrap = text.match(/^\s*(\\\(|\\\[)([\s\S]*?)(\\\)|\\\])\s*$/);
        const inner = wrap ? wrap[2] : text;
        const spans = [];
        ms.forEach(function(mk){
          let from = 0, at;
          while ((at = inner.indexOf(mk, from)) >= 0){ spans.push([at, at + mk.length]); from = at + mk.length; }
        });
        if (!spans.length) return rich(mathWords(text));
        spans.sort(function(a, b){ return a[0] - b[0]; });
        const merged = [];
        spans.forEach(function(sp){
          const last = merged[merged.length - 1];
          if (last && sp[0] <= last[1]) last[1] = Math.max(last[1], sp[1]);
          else merged.push([sp[0], sp[1]]);
        });
        let html = "", pos = 0;
        const piece = function(a, b, isHl){
          if (b <= a) return "";
          const seg = '\\(' + inner.slice(a, b) + '\\)';
          return isHl ? '<span class="' + cls + '">' + seg + '</span>' : seg;
        };
        merged.forEach(function(sp){ html += piece(pos, sp[0], false) + piece(sp[0], sp[1], true); pos = sp[1]; });
        return html + piece(pos, inner.length, false);
      };
      const sideCard = function(side, cls, badge, sideName){
        let h = '<div class="cmp-card ' + cls + '" data-side="' + sideName + '">';
        h += '<div class="cmp-h"><i>' + badge + '</i>' + rich(side.head || "") + '</div>';
        h += '<div class="cmp-body">' +
             hlFormula(side.body, side.hl, cls === "cmp-good" ? "cmp-hl-ok" : "cmp-hl-bad") + '</div>';
        if (side.why) h += '<div class="cmp-why">' + rich(mathWords(side.why)) + '</div>';
        return h + '</div>';
      };
      // data-edx：编辑器据此选中 / 双击改字（字段表在 DeckExtras 注册表里）
      let eh = '<div class="errp' + xStepCls(s.errorPairStep) + '"' + xStepAttr(s.errorPairStep) +
               ' data-edx="errorpair"' + xStyle({ scale: s.errorPairScale, font: s.errorPairFont }) + '>';
      if (s.errorPair.question) eh += '<div class="errp-q">' + rich(mathWords(s.errorPair.question)) + '</div>';
      eh += '<div class="cmp2">' + sideCard(s.errorPair.right, "cmp-good", "✓", "right") +
            '<div class="cmp-mid">VS</div>' + sideCard(s.errorPair.wrong, "cmp-bad", "✗", "wrong") + '</div>';
      if (s.errorPair.foot) eh += '<div class="cmp-foot">' + rich(mathWords(s.errorPair.foot)) + '</div>';
      bodyEl.insertAdjacentHTML("beforeend", eh + '</div>');
    }
    // 整页有没有可以聚焦的东西（题 / 图 / 音视频）；没有就不强行聚焦，免得投影上只剩标题
    document.body.classList.toggle("focusable", focusWorthy(s));
    // 本页题目：板书顶部按题号切换，每题一套独立手写；题目条默认收起，全屏时自动展开
    boardQs = pageQuestions();
    if (qIdx >= boardQs.length) qIdx = 0;
    renderQView();
    syncQScope();
    applyQShow();

    // 板书条目已删除（1.9.133）：课件右侧不再有与揭示联动的板书稿
    if (tlMode){
      // 时间线：用一条游标推进，按钮/浮标显示「下一步 n/N」
      const max = s.stepCount | 0;
      const cur = stepAt[i] || 0;
      const full = cur >= max;
      const label = full ? "已到本页末步" : "下一步 " + Math.min(cur + 1, max) + "/" + max;
      $("reveal").hidden = max <= 1;
      $("reveal").textContent = label;
      $("reveal").classList.toggle("on", full);
      // 两侧已有「下一步」按钮，浮动的「下一步」快捷重复了，时间线页不再显示
      if ($("revealChip")) $("revealChip").hidden = true;
    } else if (v3Now){
      const full = gateN > 0 && gateAt >= gateN;
      $("reveal").hidden = gateN === 0;
      $("reveal").textContent = full ? "已揭示 " + gateN + "/" + gateN : "揭示 " + gateAt + "/" + gateN;
      $("reveal").classList.toggle("on", full);
      if ($("revealChip")){
        $("revealChip").hidden = full || gateN === 0;
        $("revealChip").textContent = "揭示 " + (gateAt + 1) + "/" + gateN;
      }
    } else {
      // 旧课件（v2）没有揭示闸门：不显示「答案」按钮
      $("reveal").hidden = true;
      if ($("revealChip")) $("revealChip").hidden = true;
    }

    // 逐条登场：一页里每个内容块算一个节拍，项目符号按条拆开；
    // 分栏版式按「左栏 → 右栏」的顺序，图形再按作图步骤拆成多档（作图过程本身就是讲解节奏）。
    // deck v3 同样按节拍出：但「学生做」条与交互件常驻（拖拽 / 翻牌 / 滑块要先看到全部对象），
    // 答案与结论仍由揭示闸门控制，不参与逐条。
    units = [];
    if (prefs.steps && !tlMode){
      const walk = function(root){
        Array.prototype.forEach.call(root.children, function(el){
          if (!el.classList) return;
          if (el.classList.contains("bullets")){
            Array.prototype.forEach.call(el.children, function(li){ units.push({ el: li }); });
            return;
          }
          // 流程卡（.flw）：容器本身不算节拍，它的每一行（式子 / 动作+说明）各算一拍
          // （.flw 是 flex column，拆子行不会破坏布局；旧 v2 页也就能一行行往下推）
          if (el.classList.contains("flw")){
            Array.prototype.forEach.call(el.children, function(c){ units.push({ el: c }); });
            return;
          }
          // 「学生做」条、交互件、揭示卡各自常驻或自带出现动画，不再按节拍拆；
          // 页级额外元素（D.exCss 来自注册表：并列条目 / 对比卡 / 结论条 / 分配律 / 易错卡 /
          // 搬家图 / 横向流程卡）一次性全显示，也不拆节拍
          if (el.classList.contains("task") ||
              el.classList.contains("widget") || el.classList.contains("revbox") ||
              (D.exCss || []).some(function(c){ return el.classList.contains(c); })) return;
          if (el.classList.contains("pgL") || el.classList.contains("pgR")){ walk(el); return; }
          // 例题：题干一个节拍
          if (el.classList.contains("problem")){
            units.push({ el: el });
            return;
          }
          if ((el.textContent || "").trim() || el.querySelector("svg,img,video,audio")) units.push({ el: el });
        });
      };
      walk($("body"));
    }
    if (tlMode){
      applyStep(tlCur);
    } else {
      if (!keepReveal){
        shown = (!prefs.steps || revealAllNext) ? units.length : (units.length ? 1 : 0);
        revealAllNext = false;
      }
      if (shown > units.length) shown = units.length;
      applyReveal();
    }
    // 交互件每次重渲染后重新绑定（落位 / 翻面 / 滑块值都从 widgetState 还原）
    try { bindWidget(); } catch(e){}
    // 几何图：时间线页按当前步逐档画，普通页一次画完（静图）
    try { paintGeos(tlMode ? tlCur : null); } catch(e){}
    // 搬家图箭头：每次重渲染都重算（编辑器里改字 / 改字号后会直接 E.render，不一定走 fitStage）
    try { drawMoveVisuals(); } catch(e){}

    $("stage").scrollTop = 0;
    setTimeout(function(){   // 换页后重画该页的板书墨迹 / 批注
      if (window.__inkReady){ boardInk.dropSelection(); stageInk.dropSelection(); }
      sizeInk();
    }, 30);

    // 环节导航（底部横排）
    const nav = [];
    (D.cycles || []).forEach(function(cc, ci){
      const cls = ci === item.ci ? "chip now" : (ci < item.ci ? "chip done" : "chip");
      nav.push('<button class="' + cls + '" data-ci="' + ci + '"><em>' + (ci + 1) + '</em>' +
               esc(cc.label) + '<em>' + (cc.minutes || 0) + '′</em></button>');
    });
    $("cycles").innerHTML = nav.join("");
    const nowChip = $("cycles").querySelector(".chip.now");
    if (nowChip && nowChip.scrollIntoView) nowChip.scrollIntoView({ block: "nearest", inline: "nearest" });

    // 板书里也常写公式：和正文一起排版，否则会露出原始 LaTeX
    typeset([$("body")]);
    tickClock();
  }

  function applyReveal(){
    for (let k = 0; k < units.length; k++){
      const u = units[k], el = u.el || u;
      el.classList.add("rv");
      el.classList.toggle("in", k < shown);
    }
    // 项目符号是逐条拆开的：一条都没登场时，连 ul 一起藏起来，免得留一段空白
    if (prefs.steps){
      Array.prototype.forEach.call($("body").querySelectorAll(".bullets"), function(el){
        let any = false;
        Array.prototype.forEach.call(el.children, function(li){ if (li.classList.contains("in")) any = true; });
        el.style.display = any ? "" : "none";
      });
    }
    if ($("page"))
      $("page").textContent = pageText() +
        (prefs.steps && units.length > 1 ? " · " + shown + "/" + units.length : "");
    updateNav();
  }

  // 时间线：把「已到步、还没进 DOM」的揭示卡追加进来（只追加，不重建整页）。
  // 返回新追加的元素，交给 typeset 只排这几张，避免整页 MathJax 重排。
  function growReveal(cur){
    const s = flat[i] && flat[i].s;
    const box = document.querySelector("#body .revbox");
    const added = [];
    if (!s || !box) return added;
    const revAll = s.reveal || [];
    for (let k = 0; k < revAll.length; k++){
      const r = revAll[k] || {};
      const rs = r.step | 0;
      if (rs > 0 && cur < rs) continue;
      if (box.querySelector('[data-ridx="' + k + '"]')) continue;
      const div = document.createElement("div");
      div.className = "rev-item";
      div.setAttribute("data-rstep", String(rs));
      div.setAttribute("data-ridx", String(k));
      const z = Number(r.scale);
      const f = String(r.font || "").replace(/[^A-Za-z0-9 ]/g, "");
      if (z && Math.abs(z - 1) > 0.005) div.style.zoom = String(z);
      if (f) div.style.fontFamily = "'" + f + "',serif";
      div.innerHTML = '<div class="rev-body">' + rich(mathWords(r.content || "")) + '</div>';
      box.appendChild(div);
      added.push(div);
    }
    if (added.length) box.style.display = "";
    return added;
  }

