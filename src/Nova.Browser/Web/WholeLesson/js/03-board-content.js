  // ── 板书：整节课一块黑板，按环节分区累积；只画「已写出」的行，本页还剩几行写在按钮上 ──
  // 本页所有题目（带小标签），最多 8 道：板书顶部可以一道道切着看，每题一套手写
  // 行内公式：模型习惯写 $...$，课件模板用 \(...\)，这里统一转一下，MathJax 才认得
  function mdMath(s){
    return String(s == null ? "" : s)
      .replace(/\$\$([^$]+)\$\$/g, "\\[$1\\]")
      .replace(/\$([^$]+)\$/g, "\\($1\\)");
  }
  function pageQuestions(){
    const out = Array.prototype.map.call(document.querySelectorAll("#body .problem"), function(p){
      const q = p.querySelector(".q");
      const text = q ? (q.textContent || "").trim() : "";
      if (!text) return null;
      const b = p.querySelector(".badge");
      return { badge: b ? (b.textContent || "").trim() : "", text: text };
    }).filter(Boolean);
    // 兜底内容也进题目库：错例 / 追问 / 同型变式各一张卡，全屏后像题目一样翻、写、批注
    const blocks = ((flat[i] && flat[i].s && flat[i].s.blocks) || [])
      .filter(function(b){ return (b.type || "").toLowerCase() === "problem"; });
    const multiQ = blocks.length > 1;
    blocks.forEach(function(b, bi){
      const pre = multiQ ? ("第" + (bi + 1) + "题 · ") : "";
      const tag = "fb" + bi;
      const mis = (b.mistakes || []).filter(function(m){ return m && (m.why || m.work || m.fix); });
      const fus = (b.followups || []).filter(Boolean);
      const vars = (b.variants || []).filter(function(v){ return v && v.text; });
      if (mis.length) out.push({ badge: pre + "错例", fb: tag, text: mis.map(function(m, k){
        return (mis.length > 1 ? (k + 1) + "、" : "") + mdMath(m.why || "") +
          (m.work ? "\n学生常这样写：" + mdMath(m.work) : "") +
          (m.fix ? "\n正确做法：" + mdMath(m.fix) : "");
      }).join("\n\n") });
      if (fus.length) out.push({ badge: pre + "追问", fb: tag, text: fus.map(function(t, k){
        return (k + 1) + "、" + mdMath(t);
      }).join("\n") });
      if (vars.length) out.push({ badge: pre + "变式", fb: tag, text: vars.map(function(v, k){
        return (vars.length > 1 ? (k + 1) + "、" : "") + mdMath(v.text || "") +
          (v.hint ? "\n提示：" + mdMath(v.hint) : "");
      }).join("\n\n") });
    });
    return out.slice(0, 8);
  }
  // 题目区：单题（点哪个看哪个）或多选（「多个」打开后，题号可同时选几道）
  // 本轮上台的学生（由课堂工具推过来），按抽到的顺序排队
  let students = [];
  // 每一块「独立板书页」各登记一位学生：页 × 题目组合 × 解1～4 × 多题里的第几块，
  // 和手写一样一块一块各存各的（切组合、切解法、开关「多个」都是不同的层）
  const layerStu = {};
  // 「学号 姓名」：板书上一眼对上人，老师点名评价不用再翻名单
  function stuKeyOf(s){ return s ? ((s.no || "").trim() || (s.name || "").trim()) : ""; }
  function stuText(s){
    if (!s) return "";
    const no = (s.no || "").trim(), nm = (s.name || "").trim();
    return no && nm ? no + " " + nm : (nm || no);
  }
  function stuOfKey(key){
    if (!key) return null;
    for (let k = 0; k < students.length; k++) if (stuKeyOf(students[k]) === key) return students[k];
    return null;
  }
  // 这个人在本轮名单里排第几（1 起）：板书上点名字评价时用它回传给课堂工具
  function slotOf(key){
    for (let k = 0; k < students.length; k++) if (stuKeyOf(students[k]) === key) return k + 1;
    return 0;
  }
  let pendingSwapFrom = "";   // 点了「换人」的那位：等新同学推到板书时，顶替他的位置
  // 这一层的键：页 | 题目组合 | 解法 | 多题里的第几块（单题恒为 0）
  function layerKeyAt(sol, j){
    const block = (qMulti && shownQs().length > 1) ? j : 0;
    return String(i) + "|" + baseScopeNoSol() + "|" + sol + "|" + block;
  }
  // 这一层的人：第一次用时从本轮名单里随机挑一位「还没被别的层用过」的；
  // 本轮名单用完了就空着，等老师再抽人，绝不重复使用同一位同学
  function layerStuAt(sol, j){
    const key = layerKeyAt(sol, j);
    let who = layerStu[key];
    if (who && !stuOfKey(who)){ delete layerStu[key]; who = ""; }
    if (!who){
      const all = students.map(stuKeyOf).filter(Boolean);
      if (!all.length) return "";
      const used = {};
      Object.keys(layerStu).forEach(function(k2){
        if (k2 !== key && layerStu[k2]) used[layerStu[k2]] = 1;
      });
      const free = all.filter(function(k2){ return !used[k2]; });
      if (!free.length) return "";   // 本轮没有没用过的人了：空着等抽人
      who = free[Math.floor(Math.random() * free.length)];
      layerStu[key] = who;
    }
    return who;
  }
  function qHeadHtml(k, q, key){
    const s = stuOfKey(key);
    const nm = stuText(s);
    const slot = slotOf(key);
    const multi = qMulti && shownQs().length > 1;
    const pre = multi ? "" : ("解" + qSol + " · ");
    const who = nm && slot
      ? '<span class="qwho" data-slot="' + slot + '" data-key="' + esc(key) +
        '" title="点一下：表扬 / 待改进 / 违纪 / 请假 / 换人">' + esc(pre + nm) + '</span>' : '';
    return '<div class="qhd"><b>' + (k + 1) + '</b>' +
      (q.badge ? '<span>' + esc(q.badge) + '</span>' : '') + who + '</div>';
  }
  // 当前要显示的题号（升序）；多选一个都没选时退回单题
  function shownQs(){
    if (!boardQs.length) return [];
    if (!qMulti) return [qIdx];
    const list = qSel.filter(function(k){ return k >= 0 && k < boardQs.length; }).sort(function(a, b){ return a - b; });
    return list.length ? list : [qIdx];
  }
  // 排版：横着排，最多 4 个一行，排满再换行（2 个两列、3 个三列、4 个四列）
  function shownGrid(n){
    const cols = n <= 1 ? 1 : Math.min(n, 4);
    return { cols: cols, rows: Math.ceil(n / cols) };
  }
  // 视图状态总数 = 单题 n 种（多个关）+ 多个组合 2ⁿ−1 种（多个开）
  // 两道题 = 2 + 3 = 5 种；三道 = 3 + 7 = 10 种；四道 = 4 + 15 = 19 种；最多八道 = 8 + 255 = 263 种。
  // 每一种状态各有一套手写（一题多解 / 几个同学各写一块）。
  function viewStates(){
    const n = boardQs.length, st = [];
    for (let k = 0; k < n; k++) st.push({ multi: false, sel: [k] });
    for (let size = 1; size <= n; size++){
      (function walk(start, acc){
        if (acc.length === size){ st.push({ multi: true, sel: acc.slice() }); return; }
        for (let k = start; k < n; k++){ acc.push(k); walk(k + 1, acc); acc.pop(); }
      })(0, []);
    }
    return st;
  }
  function currentSel(){
    if (!qMulti) return [qIdx];
    const list = qSel.slice().sort(function(a, b){ return a - b; });
    return list.length ? list : [qIdx];
  }
  function stateIndexOf(){
    const cur = currentSel(), list = viewStates();
    for (let k = 0; k < list.length; k++){
      const s = list[k];
      if (s.multi !== qMulti || s.sel.length !== cur.length) continue;
      let same = true;
      for (let t = 0; t < cur.length; t++) if (s.sel[t] !== cur[t]) same = false;
      if (same) return k;
    }
    return 0;
  }
  function applyState(s){
    qMulti = s.multi;
    if (s.multi) qSel = s.sel.slice();
    else { qIdx = s.sel[0]; qSel = []; }
    renderQView();
    syncQScope();
    applyQShow();
    // 换一种组合 = 另一套手写：书写区回到第 1 页
    if (window.__novaBoardGoPage) window.__novaBoardGoPage(1);
  }
  // ‹ › 逐种翻：单题 1..n → 两两组合 → 三三组合 …（每种都有独立手写）
  function stepState(d){
    const list = viewStates();
    if (list.length < 2) return;
    let k = stateIndexOf() + d;
    if (k < 0) k = list.length - 1;
    if (k >= list.length) k = 0;
    applyState(list[k]);
  }
  function renderQView(){
    const box = $("qlist");
    if (!box) return;
    if (qIdx >= boardQs.length) qIdx = 0;
    if (qIdx < 0) qIdx = 0;
    const list = shownQs();
    const grid = shownGrid(list.length);
    box.style.setProperty("--qcols", String(grid.cols));
    box.style.setProperty("--qrows", String(grid.rows));
    box.innerHTML = list.map(function(k, j){
      // 每一块板书页各自一位同学：单题按解1～解4，多题按屏幕上第几块；
      // 兜底卡（错例 / 追问 / 变式）是老师的预案，不占抽人名额
      const q = boardQs[k] || {};
      const key = q.fb ? "" : layerStuAt(qSol, j);
      return '<div class="qblk' + (q.fb ? " qfb" : "") + '">' + qHeadHtml(k, boardQs[k], key) +
        '<div class="qtext">' + esc(boardQs[k].text) + '</div></div>';
    }).join("");
    const states = boardQs.length > 1 ? viewStates() : [];
    // 「解1」：一题多解 —— 点一下换下一块板书（解1→解2→解3→解4），和题目组合互不干扰
    let tabsHtml = boardQs.length
      ? '<button data-sol="1" class="qsol' + (qSol > 1 ? " on" : "") +
        '" title="一题多解：点一下换下一块板书（解 1 / 2 / 3 / 4），每种解法各写各的">解' + qSol + '</button>' +
        '<button data-cmp="1" class="qsol' +
        '" title="同屏对比：把解1～解4 已经写好的板书并排摆出来（点一格就回到那块继续写）">同屏</button>'
      : "";
    if (boardQs.length > 1){
      tabsHtml +=
        '<button data-state="-1" class="qnav" title="上一种组合">‹</button>' +
        '<button data-state="1" class="qnav" title="下一种组合（单题 → 两两 → 三三 …）">›</button>' +
        '<span class="qcnt" title="视图状态：单题 ' + boardQs.length + ' 种 + 多个组合 ' +
          (states.length - boardQs.length) + ' 种，每种各有一套手写">' +
          (stateIndexOf() + 1) + ' / ' + states.length + '</span>' +
        '<button data-multi="1" class="' + (qMulti ? "on" : "") +
          '" title="多个：题号可以多选，几道题一起横排显示，各留一块答题区">多个</button>' +
        boardQs.map(function(q, k){
          const on = qMulti ? qSel.indexOf(k) >= 0 : (k === qIdx);
          // 兜底卡用中文名当题号（错例 / 追问 / 变式），比数字一眼认得出
          const lab = q.fb ? String(q.badge || "").split("·").pop().trim() : String(k + 1);
          return '<button data-q="' + k + '" class="' + (on ? "on" : "") + (q.fb ? " fbq" : "") +
            '" title="' + esc(q.text.slice(0, 40)) + '">' + esc(lab) + '</button>';
        }).join("");
    }
    $("qtabs").innerHTML = tabsHtml;
    if ($("pinQ")){
      $("pinQ").disabled = !boardQs.length;
      $("pinQ").classList.toggle("on", !!showQ && boardQs.length > 0);
    }
    typeset([box]);
  }
  // 题目作用域：单题第 2 题起各自一套手写；多选按「选中的组合」各存一套；再叠一层解法号
  function syncQScope(){
    let next = "";
    if (boardQs.length > 1){
      if (qMulti) next = "@m" + shownQs().join("-");
      else if (qIdx > 0) next = "@q" + qIdx;
    }
    if (qSol > 1) next += "@s" + qSol;   // 解 2/3/4：另起一块黑板，解 1 = 本页默认板书
    // 独立板书：背景图也算「一道题」，每张图一套自己的手写（切 ‹ › 不会串）
    if (typeof window.__novaBoardImgScope === "function"){
      try { next += window.__novaBoardImgScope() || ""; } catch(e){}
    }
    if (next === qScope) return;
    qScope = next;
    if (window.__inkReady){ boardInk.paint(); stageInk.paint(); }
  }
  // 独立板书页用：切了背景图之后重新套一次手写作用域
  window.__novaBoardSyncScope = syncQScope;
  function applyQShow(){
    const on = !!showQ && boardQs.length > 0;
    document.body.classList.toggle("showq", on);
    document.body.classList.toggle("qmulti", on && shownQs().length > 1);
    if ($("pinQ")) $("pinQ").classList.toggle("on", on);
  }
  // 独立板书页用：把外面粘贴的题目灌进板书题目库（题目就是页面里的 .problem 块）。
  // 返回题目数；失败返回 -1。每次整批替换，保证题号与手写分块跟题目一一对应。
  window.__novaBoardSetQuestions = function(list){
    try {
      Array.prototype.forEach.call(document.querySelectorAll(".problem[data-nova-q]"),
        function(el){ el.remove(); });
      const body = $("body");
      const qs = (list || []).map(function(x){ return String(x == null ? "" : x).trim(); })
        .filter(function(x){ return x.length > 0; });
      qs.forEach(function(text, k){
        const d = document.createElement("div");
        d.className = "problem";
        d.setAttribute("data-nova-q", "1");
        d.innerHTML = '<div class="badge">题目' + (qs.length > 1 ? " " + (k + 1) : "") +
          '</div><div class="q"></div>';
        const q = d.querySelector(".q");
        if (q) q.textContent = mdMath(text);
        body.appendChild(d);
      });
      boardQs = pageQuestions();
      if (qIdx >= boardQs.length) qIdx = 0;
      if (boardQs.length) showQ = true;
      renderQView();
      syncQScope();
      applyQShow();
      return boardQs.length;
    } catch(e){ return -1; }
  };
  // 独立板书页用：笔色跟着板底走——白板默认深笔、黑板默认白粉笔；有浅色题图时也换深笔。
  // 老师自己选的颜色如果本来就看得很清楚，就不动它。
  window.__novaBoardFitPen = function(lightBg){
    try {
      const m = /^#([0-9a-f]{6})$/i.exec(String(prefs.penC || ""));
      if (!m) return "";
      const v = parseInt(m[1], 16);
      const lum = (0.299 * ((v >> 16) & 255) + 0.587 * ((v >> 8) & 255) + 0.114 * (v & 255)) / 255;
      const darkTheme = document.body.classList.contains("theme-dark");
      let next = null;
      if (lightBg && lum > 0.6) next = "#1b1b1b";
      if (!lightBg){
        if (darkTheme && lum < 0.4) next = "#eef3ee";
        if (!darkTheme && lum > 0.6) next = "#1f2937";   // 亮色 = 白板，白粉笔写上去看不见
      }
      if (!next) return prefs.penC;
      prefs.penC = next;
      savePrefs();
      refreshPenUI();
      return next;
    } catch(e){ return ""; }
  };
  // 独立板书页用：切到指定笔色（拍照 / 云图 / 粘贴插入讲评图后默认红笔）。
  // 老师随后仍可点色板或取色器改回去，这里只负责把「插入图片」这个动作的默认笔色定好。
  window.__novaBoardUsePen = function(color){
    try {
      const v = String(color || "");
      if (!/^#[0-9a-f]{6}$/i.test(v)) return false;
      prefs.penC = v.toLowerCase();
      savePrefs();
      refreshPenUI();
      return true;
    } catch(e){ return false; }
  };
  // 独立板书页用：亮色 / 暗色切换（复用整课的主题逻辑，笔色跟着换，返回当前模式）
  window.__novaBoardToggleTheme = function(){
    try { toggleTheme(); return prefs.theme; } catch(e){ return ""; }
  };
  // 独立板书页用：默认开手写 + 粗笔，亮色黑笔 / 暗色白笔。
  // 笔的颜色 / 粗细只在第一次（升级后第一次）改，之后尊重老师自己选过的笔。
  window.__novaBoardDefaults = function(){
    try {
      const FKEY = "nova.board.defaults.v1";
      let fresh = false;
      try { fresh = !localStorage.getItem(FKEY); } catch(e){ fresh = false; }
      if (fresh){
        prefs.penW = 6.8;   // 粗笔
        prefs.penC = document.body.classList.contains("theme-dark") ? "#eef3ee" : "#1b1b1b";
        savePrefs();
        try { localStorage.setItem(FKEY, "1"); } catch(e){}
      }
      refreshPenUI();
      if (!boardPen){
        boardPen = true;
        geoOn = false; selectOn = false; eraseOn = false;
        applyInk();
        refreshTabMarks();
      }
      return true;
    } catch(e){ return false; }
  };
