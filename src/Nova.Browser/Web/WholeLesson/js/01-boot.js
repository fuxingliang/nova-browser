  // ── 课堂偏好：字号 / 版式 / 亮暗，记在本机，下次上课沿用 ──
  const PREF_KEY = "nova.whole.prefs.v3";
  const OLD_PREF_KEY = "nova.whole.prefs.v2";
  const LAYOUTS = [["3", "三栏"], ["2", "两栏"], ["board", "板书优先"]];
  // 逐条默认开：课件按「一个节拍一件事」推进（几何图的作图步骤也按节拍出），老师可随时点「逐条」关掉
  const prefs = { fs: 1, zoom: 1, layout: "3", theme: "light", steps: true, focus: false, penW: 4.2, penC: "#eef3ee", grid: false, palm: true, skipText: false, proj: false, v: 3 };
  try {
    Object.assign(prefs, JSON.parse(localStorage.getItem(PREF_KEY) || localStorage.getItem(OLD_PREF_KEY) || "{}"));
  } catch(e){}
  // 聚焦 / 跳读已撤掉（页面本身只留课堂内容，这两个补丁让翻页不可预期）：旧版本存下的开关一律关掉
  prefs.focus = false;
  prefs.skipText = false;
  // v4：默认逐条（一个节拍一件事，几何作图也分步出），老师手动关掉后写回本地，不再覆盖
  if (prefs.v !== 4){ prefs.v = 4; prefs.steps = true; }
  if (typeof prefs.fs !== "number" || !(prefs.fs > 0.5 && prefs.fs < 3)) prefs.fs = 1;
  if (typeof prefs.zoom !== "number" || !(prefs.zoom > 0.5 && prefs.zoom < 3)) prefs.zoom = 1;
  if (prefs.theme !== "dark") prefs.theme = "light";
  if (typeof prefs.steps !== "boolean") prefs.steps = true;
  if (typeof prefs.focus !== "boolean") prefs.focus = true;
  if (typeof prefs.penW !== "number" || prefs.penW < 1 || prefs.penW > 12) prefs.penW = 4.2;
  if (typeof prefs.penC !== "string" || !/^#[0-9a-f]{6}$/i.test(prefs.penC)) prefs.penC = "#eef3ee";
  if (typeof prefs.grid !== "boolean") prefs.grid = false;
  if (typeof prefs.palm !== "boolean") prefs.palm = true;
  if (typeof prefs.skipText !== "boolean") prefs.skipText = true;   // 跳读：默认跳过只有文字说明的页

  // URL 参数：?page=3&theme=dark&scale=1.15&layout=2 —— 分享、试色、逐页截图都能直接定位
  let startAt = 0;
  try {
    const sp = new URLSearchParams(location.search);
    const scale = parseFloat(sp.get("scale"));
    if (!isNaN(scale) && scale > 0.5 && scale < 3) prefs.fs = scale;
    const zoom = parseFloat(sp.get("zoom"));
    if (!isNaN(zoom) && zoom > 0.5 && zoom < 3) prefs.zoom = zoom;
    if (sp.get("theme") === "dark" || sp.get("theme") === "light") prefs.theme = sp.get("theme");
    const layout = sp.get("layout");
    if (layout && LAYOUTS.some(function(x){ return x[0] === layout; })) prefs.layout = layout;
    const page = parseInt(sp.get("page") || "", 10);
    if (page > 0) startAt = page - 1;
    const hash = parseInt((location.hash || "").replace("#", ""), 10);
    if (hash > 0) startAt = hash - 1;
    if (sp.get("steps") === "0") prefs.steps = false;
    if (sp.get("steps") === "1") prefs.steps = true;
  } catch(e){}

  function savePrefs(){ try { localStorage.setItem(PREF_KEY, JSON.stringify(prefs)); } catch(e){} }
  function applyPrefs(){
    document.documentElement.style.setProperty("--scale", String(prefs.fs));
    if (typeof prefs.bw === "number" && prefs.bw >= 240 && prefs.bw <= 1200)
      document.documentElement.style.setProperty("--board-w", prefs.bw + "px");
    document.body.classList.remove("layout-2", "layout-board");
    if (prefs.layout === "2") document.body.classList.add("layout-2");
    if (prefs.layout === "board") document.body.classList.add("layout-board");
    document.body.classList.toggle("theme-dark", prefs.theme === "dark");
    document.body.classList.toggle("board-grid", !!prefs.grid);
    for (let k = 0; k < LAYOUTS.length; k++)
      if (LAYOUTS[k][0] === prefs.layout && $("layoutBtn")) $("layoutBtn").textContent = LAYOUTS[k][1];
    if ($("themeBtn")) $("themeBtn").textContent = prefs.theme === "dark" ? "亮色" : "暗色";
    if ($("stepsMode")) $("stepsMode").classList.toggle("on", prefs.steps);
    document.body.classList.toggle("focus-on", !!prefs.focus);
    document.body.classList.toggle("proj", !!prefs.proj);
    if ($("focusBtn")) $("focusBtn").classList.toggle("on", !!prefs.focus);
    if ($("skipBtn")) $("skipBtn").classList.toggle("on", !!prefs.skipText);
    // 主题 / 字号 / 版式一变，几何图的纸面和线条要跟着换色、画布尺寸也要按新栏宽重算
    // （paintGeos 不是 paintGeo：写错函数名会被 try/catch 吞掉 → 暗色切亮色后线条还是浅色，看不见）
    if (window.__novaEmbedTheme) window.__novaEmbedTheme();   // 包间教具同步换暗/亮
    setTimeout(function(){
      try { paintGeos((!tlMode || !prefs.steps) ? null : (stepAt[i] || 1)); } catch(e){}
    }, 60);
  }
  function bumpScale(d){
    prefs.fs = Math.round(Math.max(0.8, Math.min(2, prefs.fs + d * 0.1)) * 100) / 100;
    applyPrefs(); savePrefs();
    setTimeout(fitStage, 40);
  }
  function nextLayout(){
    let at = 0;
    for (let k = 0; k < LAYOUTS.length; k++) if (LAYOUTS[k][0] === prefs.layout) at = k;
    prefs.layout = LAYOUTS[(at + 1) % LAYOUTS.length][0];
    applyPrefs(); savePrefs();
    setTimeout(fitStage, 40);
    setTimeout(sizeInk, 80);
  }
  function toggleTheme(){
    prefs.theme = prefs.theme === "dark" ? "light" : "dark";
    applyPrefs(); savePrefs();
  }
  // 投影模式：把教师层全部收起（P 进入 / 退出，Esc 也能退出），第一次进入时提示一次
  function toggleProj(){
    prefs.proj = !prefs.proj;
    applyPrefs(); savePrefs();
    setTimeout(fitStage, 40);
    setTimeout(sizeInk, 80);
    if (prefs.proj) toast("投影模式：已收起教师层（按 P 或 Esc 退出）");
  }
  if ($("projExit")) $("projExit").onclick = toggleProj;
  function toggleFullscreen(){
    try {
      if (document.fullscreenElement) document.exitFullscreen();
      else if (document.documentElement.requestFullscreen) document.documentElement.requestFullscreen();
    } catch(e){}
  }

  // ── 播放器控制条（讲题课件的 dock）把字号 / 版式下发到页面：接住它，两套控件才不打架 ──
  window.__novaSetFontScale = function(o){
    if (!o || typeof o.base !== "number") return;
    prefs.fs = Math.round(Math.max(0.8, Math.min(2.2, o.base)) * 100) / 100;
    applyPrefs(); savePrefs();
    setTimeout(fitStage, 40);
  };
  window.__novaApplyZoom = function(z){
    const v = Number(z);
    if (!isFinite(v) || v <= 0) return;
    prefs.zoom = Math.round(Math.max(0.5, Math.min(3, v / 100)) * 100) / 100;
    applyPrefs(); savePrefs();
    setTimeout(fitStage, 40);
  };

  // 扁平化：页 → (页, 环节)
  const flat = [];
  (D.cycles || []).forEach(function(c, ci){
    (c.slides || []).forEach(function(s){ flat.push({ s: s, ci: ci, c: c }); });
  });

  // ── 跳读：焦点模式下"值得停一下"的页 ──
  // 只有文字说明的页（情境铺垫、过渡语）在聚焦时几乎没有可看的东西，翻过去就行；
  // 有题 / 图 / 公式 / 表格的页才停下来。首尾两页必停（学习目标页与小结 / 作业页）。
  function focusWorthy(s){
    return (s.blocks || []).some(function(b){
      const t = (b.type || "text").toLowerCase();
      return t === "problem" || t === "image" || t === "video" || t === "audio" || t === "geo";
    });
  }
  function skipOn(){ return !!prefs.focus && !!prefs.skipText; }
  function focusSeq(){
    const seq = [];
    for (let k = 0; k < flat.length; k++)
      if (k === 0 || k === flat.length - 1 || focusWorthy(flat[k].s)) seq.push(k);
    return seq.length ? seq : null;
  }
  function pageText(){
    const seq = skipOn() ? focusSeq() : null;
    if (!seq) return (i + 1) + " / " + flat.length;
    const at = seq.indexOf(i);
    return (at >= 0 ? (at + 1) : (i + 1)) + " / " + seq.length + " · 全 " + flat.length;
  }

  let i = Math.max(0, Math.min(startAt, flat.length - 1));
  let boardQs = [], qIdx = 0;   // 本页题目（最多 8 道）+ 单题模式下看第几道
  let qMulti = false;           // 「多个」：题号可以多选，几道题一起横排显示
  let qSel = [];                // 多选中的题号（升序）
  let qSol = 1;                 // 一题多解：当前是第几块板书（1..4）
  let showQ = false;            // 板书顶部的题目条：默认收起，进全屏自动展开
  let qScope = "";              // 题目作用域：每题一套独立手写（第 1 题沿用本页原手写）
  let units = [], shown = 0, revealAllNext = false;
  const left = {};          // 每个环节首次进入时的剩余秒数
  let clockTimer = null;
  let waitDur = 0, waitLeft = 0, waitTimer = null;   // 「等一等」计时

  // ── 页级闸门（deck v3）：答案 / 结论默认不进 DOM，揭示才渲染 ──
  // 揭示状态按页序号记，翻页返回保留（老师回看不能重新提问）；不写 localStorage，换机器各自从头开始。
  const revealDone = {};
  let gateOpen = true;      // 本页此刻是否允许出答案 / 步骤（渲染 blockHtml 时读）
  let v3Now = false;        // 当前页是否页级模型（答案由揭示闸门控制，不再单独点「答案」）

  // ── 步骤时间线（nova.wholelesson/4）：本页所有元素带 data-bstep，单一游标 stepAt[i] 推进 ──
  // 替代旧的「逐条 units」和「揭示闸门」两套机制：点击 = 游标 +1，渲染 = f(页, 当前步)。
  const stepAt = {};        // 每页当前步（翻页返回保留）
  let tlMode = false;       // 当前页是否走时间线（render 时按 stepCount 设置；blockHtml 生成时读）

  function isV3(s){
    return !!(s && (s.type || s.do || (s.reveal && s.reveal.length)));
  }
  // 揭示条数：有揭示条目按条数走
  function gateCount(s){
    if (!s) return 0;
    return (s.reveal || []).length;
  }
  function gateShown(s, idx){ return Math.min(revealDone[idx] || 0, gateCount(s)); }

  // ── 页级交互件（P1）：拖拽分类 / 滑块探究 / 翻牌判断 ──
  // 交互状态按页序号记（翻页返回保留），只在本机内存里，不写云端。
  const widgetState = {};
  function wState(s, idx){
    const w = s && s.widget;
    if (!w) return null;
    let st = widgetState[idx];
    if (!st || st.kind !== w.kind){
      st = { kind: w.kind };
      if (w.kind === "drag-sort"){
        st.placed = {};
        st.checks = 0;      // 老师点了多少次「检查」；前两次只报错几张，第三次才标出错的卡
        st.showBad = false;
        st.msg = "";
        st.ok = false;
      }
      if (w.kind === "slider"){
        st.value = Number(w.initial);   // 翻页回来滑块值保留
      }
      widgetState[idx] = st;
    }
    return st;
  }
  // 滑块读数求值：只认 k±v / v±k / k×v（与 Check 的白名单同一文法），不做任意 eval
  function sliderEval(expr, v){
    const s = String(expr || "").replace(/\s/g, "").replace(/×/g, "*");
    if (/^-?\d+(?:\.\d+)?$/.test(s)) return parseFloat(s);   // 纯常数：不变量常驻读出
    let m = s.match(/^(-?\d+(?:\.\d+)?)([+\-*])v$/);
    if (m){ const k = parseFloat(m[1]); return m[2] === "+" ? k + v : m[2] === "-" ? k - v : k * v; }
    m = s.match(/^v([+\-])(-?\d+(?:\.\d+)?)$/);
    if (m){ const k = parseFloat(m[2]); return m[1] === "+" ? v + k : v - k; }
    return NaN;
  }
  function sliderFmt(x){
    if (!isFinite(x)) return "—";
    return Number.isInteger(x) ? String(x) : String(Math.round(x * 10) / 10);
  }
  function widgetHtml(s, idx){
    const w = s.widget;
    if (!w) return "";
    // 编辑器打开时按「数据里的正确筐」摆卡片，老师看到的就是要校对的内容
    const editW = !!window.__novaWidgetEdit;
    const st = wState(s, idx) || {};
    // 交互件作为时间线上的一步：到步才出现（内部仍可正常拖拽 / 翻牌 / 滑杆）
    const ws = s.widgetStep | 0;
    const wroot = function(cls){
      const g = tlMode && ws > 0;
      return '<div class="' + cls + (g ? ' rv' : '') + '"' + (g ? ' data-bstep="' + ws + '"' : '') + '>';
    };
    // 拖拽卡上的文字：整张都是纯式子才交给 MathJax；中英/公式混写的交给 rich()（分段处理，不会整段包错）
    // 已经写成 \( … \) / \[ … \] 的（灵犀的 yaml 就这样写）直接交给 rich()，不能再包一层——否则会渲染出 \(\(…\)\)
    const cardText = function(t){
      const x = String(t || "");
      if (/^\s*\\\([\s\S]*\\\)\s*$/.test(x) || /^\s*\\\[[\s\S]*\\\]\s*$/.test(x)) return rich(x);
      const hasCjk = /[\u4e00-\u9fff\uff00-\uffef]/.test(x);
      const mathy = !hasCjk &&
        (/[\\^_]/.test(x) || (/^[0-9a-zA-Z+\-*/=().\\{}^_ ]+$/.test(x) && x.indexOf("=") >= 0));
      return mathy ? '\\(' + esc(x) + '\\)' : rich(x);
    };
    if (w.kind === "drag-sort"){
      const bins = w.bins || [], items = w.items || [];
      const placedN = Object.keys(st.placed || {}).length;
      const allPlaced = placedN >= items.length;
      const isBad = function(ii){
        return !!(st.showBad && items[ii] && items[ii].bin >= 0 && st.placed[ii] !== items[ii].bin);
      };
      let tray = "";
      items.forEach(function(it, ii){
        const home = editW ? (it.bin >= 0 && it.bin < bins.length ? it.bin : -1) : null;
        if (editW ? home < 0 : st.placed[ii] == null)
          tray += '<span class="witem" data-wi="' + ii + '">' + cardText(it.text) + '</span>';
      });
      let binsHtml = "";
      bins.forEach(function(b, bi){
        let inner = "";
        items.forEach(function(it, ii){
          const home = editW ? (it.bin >= 0 && it.bin < bins.length ? it.bin : -1) : null;
          if (editW ? home === bi : st.placed[ii] === bi)
            inner += '<span class="witem done' + (isBad(ii) ? " bad" : "") + '" data-wi="' + ii + '">' +
                     cardText(it.text) + '</span>';
        });
        binsHtml += '<div class="wbin" data-bin="' + bi + '"><div class="wbint">' + rich(b) + '</div>' +
                    '<div class="wbinbody">' + inner + '</div></div>';
      });
      // 老师控制检查时机：全部放好才有「检查」，前两次只报错几张，不指认哪张
      const btn = editW ? "" :
        '<button class="wcheck" type="button" data-check' + (allPlaced ? '' : ' disabled') + '>' +
        (allPlaced ? "检查" : "检查 · 已放 " + placedN + "/" + items.length) + '</button>';
      const desc = editW
        ? "编辑态：拖动卡片可改它所在的筐；点文字直接改。"
        : (!allPlaced
            ? "拖动卡片到筐里（也可以点卡片、再点筐）；放完先别急着看对错，点「检查」。"
            : (st.msg ? "" : "全部放好了 —— 先请同学说理由，老师再点「检查」。"));
      const msg = st.msg
        ? '<div class="wmsg' + (st.ok ? " ok" : "") + '">' + esc(st.msg) + '</div>'
        : "";
      return wroot("widget wdrag") + '<div class="wtray' + (tray ? "" : " gone") + '">' + tray + '</div>' +
             '<div class="wbins">' + binsHtml + '</div>' + btn + (editW ? "" : msg) +
             '<div class="wdesc">' + desc + '</div></div>';
    }
    if (w.kind === "slider"){
      // 常驻交互件：进页就在（wroot 对 slider 的 widgetStep=0 不加 rv）；foot 走揭示闸门
      const val = (st.value != null && isFinite(st.value)) ? st.value : Number(w.initial);
      const unit = esc(w.unit || "");
      const ro = (w.readouts || []).map(function(r, ri){
        return '<div class="wro"><span class="wrol">' + rich(r.label || "") + '</span>' +
               '<span class="wrov" data-rov="' + ri + '">' + sliderFmt(sliderEval(r.expr, val)) + unit + '</span></div>';
      }).join("");
      return wroot("widget wslide") +
        '<div class="wshead"><span class="wslabel">' + rich(w.label || "") + '</span>' +
        '<span class="wsval" data-wsval>' + sliderFmt(val) + unit + '</span></div>' +
        '<input class="wsrange" type="range" data-wsrange min="' + Number(w.min) + '" max="' + Number(w.max) +
          '" step="' + Number(w.step) + '" value="' + val + '">' +
        '<div class="wros">' + ro + '</div>' +
        '<div class="wdesc">拖动滑块，观察读数怎么变；不变量结论点「下一步」揭示。</div></div>';
    }
    return "";
  }
  // 拖拽件全部落位且答对：把揭示卡推进到解锁条件满足的位置
  function unlockReveal(whens){
    const s = flat[i] && flat[i].s;
    if (!s) return;
    const list = s.reveal || [];
    // 时间线页：把游标推进到满足条件的揭示卡（只放这些卡，后面的内容不动）
    if (tlMode){
      let target = stepAt[i] || 0;
      list.forEach(function(r){
        const cond = (r.when || "click").toLowerCase();
        if (whens.indexOf(cond) >= 0 && (r.step | 0) > target) target = r.step | 0;
      });
      if (target > (stepAt[i] || 0)){
        stepAt[i] = target;
        const added = growReveal(target);
        applyStep(target);
        if (added.length) typeset(added);
      }
      return;
    }
    const before = revealDone[i] || 0;
    let n = before;
    while (n < list.length){
      const cond = (list[n].when || "click").toLowerCase();
      if (whens.indexOf(cond) < 0) break;
      n++;
    }
    if (n > before){
      revealDone[i] = n;
      render(true);
    }
  }
  // 绑定本页拖拽件：Pointer 事件（一体机触摸不触发页面滚动），放错不判定，允许再拖出来改。
  function bindWidget(){
    if (window.__novaWidgetEdit) return;   // 编辑器里交互件只做编辑，不跑课堂交互
    const s = flat[i] && flat[i].s;
    const w = s && s.widget;
    if (!w) return;
    if (w.kind === "slider"){
      const root = $("body").querySelector(".wslide");
      if (!root) return;
      const st = wState(s, i);
      const range = root.querySelector("[data-wsrange]");
      if (!range) return;
      const upd = function(){
        const v = parseFloat(range.value);
        st.value = v;
        const hv = root.querySelector("[data-wsval]");
        if (hv) hv.textContent = sliderFmt(v) + (w.unit || "");
        root.querySelectorAll("[data-rov]").forEach(function(el){
          const r = (w.readouts || [])[+el.getAttribute("data-rov")];
          if (r) el.textContent = sliderFmt(sliderEval(r.expr, v)) + (w.unit || "");
        });
        // 几何联动：坐标算式引用 v 的点动起来，构造点/图元/标注每帧重算重画
        try { paintGeos(null); } catch(e){}
      };
      range.addEventListener("input", upd);
      upd();
      return;
    }
    if (w.kind !== "drag-sort") return;
    const root = $("body").querySelector(".widget");
    if (!root) return;
    const st = wState(s, i);
    // 拖拽分类
    const items = w.items || [];
    let sel = -1;
    let ghost = null, curItem = null, startX = 0, startY = 0, moved = false;
    const markSel = function(el){
      root.querySelectorAll(".witem.sel").forEach(function(x){ x.classList.remove("sel"); });
      if (el) el.classList.add("sel");
      sel = el ? +el.getAttribute("data-wi") : -1;
    };
    const binAt = function(x, y){
      const el = document.elementFromPoint(x, y);
      return el && el.closest ? el.closest("[data-bin]") : null;
    };
    // 落位只代表「表态」，不判对错：拖错也留在筐里，允许再拖出来改。
    // 对错由老师点「检查」揭晓，前两次只报错几张，第三次才标出错的卡。
    const place = function(idx, binIdx){
      const it = items[idx];
      if (!it) return;
      st.placed[idx] = binIdx;
      st.msg = ""; st.showBad = false; st.ok = false;   // 重新摆过，上一次检查结果作废
      sel = -1;
      render(true);
    };
    const check = function(){
      if (Object.keys(st.placed).length < items.length) return;
      st.checks = (st.checks || 0) + 1;
      let bad = 0;
      items.forEach(function(it, ii){
        if (it.bin >= 0 && st.placed[ii] !== it.bin) bad++;
      });
      st.ok = bad === 0;
      st.showBad = !st.ok && st.checks >= 3;
      st.msg = st.ok
        ? items.length + " 张都放对了 —— 请一位同学说清分类的理由。"
        : (st.checks < 3
            ? items.length + " 张里还有 " + bad + " 张要再看：回到定义，哪几张不满足条件？"
            : "标红的 " + bad + " 张再看一遍：它们各自卡在哪个条件上？");
      if (st.ok) unlockReveal(["all-placed", "correct"]);
      render(true);
    };
    const onMove = function(ev){
      if (!ghost) return;
      if (Math.abs(ev.clientX - startX) > 6 || Math.abs(ev.clientY - startY) > 6) moved = true;
      ghost.style.left = ev.clientX + "px";
      ghost.style.top = ev.clientY + "px";
      const bin = binAt(ev.clientX, ev.clientY);
      root.querySelectorAll(".wbin").forEach(function(b){ b.classList.toggle("hot", b === bin); });
    };
    const onUp = function(ev){
      document.removeEventListener("pointermove", onMove);
      document.removeEventListener("pointerup", onUp);
      document.removeEventListener("pointercancel", onUp);
      if (ghost){ ghost.remove(); ghost = null; }
      if (curItem) curItem.style.opacity = "";
      root.querySelectorAll(".wbin").forEach(function(b){ b.classList.remove("hot"); });
      const el = curItem; curItem = null;
      if (!el) return;
      if (!moved){ markSel(el); return; }
      const bin = binAt(ev.clientX, ev.clientY);
      if (!bin) return;
      place(+el.getAttribute("data-wi"), +bin.getAttribute("data-bin"));
    };
    // 托盘里的卡和已经放进筐里的卡都能再拖（放错不判，允许改）
    root.querySelectorAll(".witem").forEach(function(el){
      el.addEventListener("pointerdown", function(ev){
        ev.preventDefault();
        curItem = el; moved = false; startX = ev.clientX; startY = ev.clientY;
        ghost = el.cloneNode(true);
        ghost.classList.add("drag");
        ghost.style.left = ev.clientX + "px";
        ghost.style.top = ev.clientY + "px";
        document.body.appendChild(ghost);
        el.style.opacity = ".35";
        document.addEventListener("pointermove", onMove);
        document.addEventListener("pointerup", onUp);
        document.addEventListener("pointercancel", onUp);
      });
    });
    root.querySelectorAll(".wbin").forEach(function(bin){
      bin.addEventListener("click", function(ev){
        // 点筐里的卡片是「选中它」，不要当成「放进这个筐」
        if (ev.target && ev.target.closest && ev.target.closest(".witem")) return;
        if (sel < 0) return;
        const idx = sel; markSel(null);
        place(idx, +bin.getAttribute("data-bin"));
      });
    });
    const cbtn = root.querySelector("[data-check]");
    if (cbtn) cbtn.addEventListener("click", function(ev){ ev.preventDefault(); check(); });
  }

  function esc(s){
    return String(s == null ? "" : s).replace(/[&<>"']/g, function(c){
      return {"&":"&amp;","<":"&lt;",">":"&gt;","\"":"&quot;","'":"&#39;"}[c];
    });
  }
  // 模型有时把裸 LaTeX 直接写进中文（\frac{1}{x}=2、x^{2}=4），浏览器不认识。
  // 把「含 LaTeX 命令或 ^{} / _{} 的一段非中文文字」包进 \( … \)，已经是公式段的不动。
  function mathify(s){
    let text = String(s == null ? "" : s);
    // 模型有时把中文也包进公式段（\(−3x从右边移到左边变成+3x\)）：含中文的定界符拆掉，只留原文
    text = text.replace(/\\\(([\s\S]*?)\\\)/g, function(m, inner){
      return /[\u4e00-\u9fff]/.test(inner) ? inner : m;
    });
    if (!text) return text;
    const parts = text.split(/(\\\([\s\S]*?\\\)|\\\[[\s\S]*?\\\])/);
    // 数学专业排版（灵犀《版式与视觉规范》§10.2 / §10.3）：下面两类纯文字片段也送进 MathJax，
    // 这样变量是斜体、减号两侧有间距、负号紧贴数字（文字里写 "3-4=-1" 会渲染成 3 − 4 = −1）。
    const CJK = "\u4e00-\u9fff，。、；：？！“”‘’（）《》【】…—";
    const arith = /[^\u4e00-\u9fff，。、；：？！“”‘’（）《》【】…—\s]+/g;
    const lone = new RegExp("(^|[\\s" + CJK + "])([A-Za-z])(?=$|[\\s" + CJK + "])", "g");
    for (let k = 0; k < parts.length; k++){
      if (k % 2 === 1) continue;                       // 已经是 \( … \) / \[ … \] 的段
      if (/[\\^_]/.test(parts[k])) parts[k] = parts[k].replace(
        /[0-9A-Za-z+\-*\/=().,\[\]{}^_\\ \t−×·]*?(?:\\[A-Za-z]+|[\^_]\{[^{}]*\}|[\^_]\|[^|\n]{1,16}\||[\^_]\([^)\n]{1,24}\)|[A-Za-z0-9]\^[A-Za-z0-9]|[A-Za-z0-9]_[A-Za-z0-9])[0-9A-Za-z+\-*\/=().,\[\]{}^_\\ \t−×·]*/g,
        function(m){
          const core = m.trim();
          if (!core) return m;
          const lead = m.slice(0, m.indexOf(core));
          const tail = m.slice(lead.length + core.length);
          return lead + '\\(' + core + '\\)' + tail;
        });
      // ① 算式：含数字 + 至少一个 = / + / × / ÷ / −（1-2 这种范围不给包，免得变成减号）
      parts[k] = parts[k].replace(arith, function(m){
        const core = m.replace(/[.,;:!?)]+$/, "");
        const tail = m.slice(core.length);
        if (!/[0-9]/.test(core) || !/[=+×÷−]/.test(core)) return m;
        if (/^[A-Za-z]+$/.test(core)) return m;
        return '\\(' + core + '\\)' + tail;
      });
      // ② 中文句子里的单个字母（「右边就没有 x 了」）：变量统一斜体
      parts[k] = parts[k].replace(lone, function(m, pre, ch){ return pre + '\\(' + ch + '\\)'; });
    }
    return parts.join("");
  }
  // 修复旧编辑器留下的「两层颜色标记错位」写法：==hot:A==kw:B==== → ==hot:A====kw:B==，
  // 否则字面色名（kw: 等）会裸在屏幕上；反复替换到稳定，覆盖多层嵌套。
  function repairMarks(s){
    const re = /==((?:hot|ok|accent|kw|box|ink):)?([^\n=]+?)==((?:hot|ok|accent|kw|box|ink):)([^\n=]+?)====/g;
    let prev;
    for (let guard = 0; guard < 8; guard++){
      prev = s;
      s = s.replace(re, (m, c1, t1, c2, t2) => "==" + (c1 || "") + t1 + "====" + c2 + t2 + "==");
      if (s === prev) break;
    }
    return s;
  }
  // 行内强调：**关键词** → 紫加粗，==重点== → 红下划线；
  // ==ok:文字== / ==accent:…== / ==kw:…== / ==box:…== / ==ink:…== 指定语义色（老师选中字点色扣生成）。
  // 先把标记整体换成占位符再走 mathify：否则 ==0.5+1== 这类会被当成算式包进公式、标记失效。
  function rich(s){
    // 字面 \n（反斜杠 + n）当换行：yaml 里漏转义、或旧课件里存的是两字符换行标记时，
    // 不处理会被 mathify 当成 LaTeX 命令、MathJax 标红「\n」；(?![A-Za-z]) 保住 \ne / \neq / \nabla
    const text = repairMarks(String(s == null ? "" : s).replace(/\\n(?![A-Za-z])/g, "\n"));
    const segs = [];
    const prot = text
      .replace(/\*\*([^*\n]+)\*\*/g, function(m, t){
        segs.push({ k: "kw", c: "", t: t });
        return "\u9fa4" + (segs.length - 1) + "\u9fa5";
      })
      .replace(/==(?:(hot|ok|accent|kw|box|ink):)?([^\n]+?)==/g, function(m, c, t){
        segs.push({ k: "hot", c: c || "", t: t });
        return "\u9fa4" + (segs.length - 1) + "\u9fa5";
      });
    // \u9fa4 / \u9fa5 是汉字：mathify 的算式正则在它们处断开，占位符不会被包进公式
    return esc(mathify(prot)).replace(/\u9fa4(\d+)\u9fa5/g, function(m, i){
      const g = segs[+i];
      if (!g) return "";
      const tag = g.k === "kw" ? "b" : "u";
      const cls = g.k + (g.c ? " c-" + g.c : "");
      return "<" + tag + ' class="' + cls + '">' + rich(g.t) + "</" + tag + ">";
    }).replace(/\r?\n/g, '<br>');
  }
  // 解答用数学符号推理：把口语化的「因为 / 所以」换成 ∵ / ∴，让板书更像教材例题
  function mathWords(s){
    return String(s == null ? "" : s)
      .replace(/因为/g, "∵")
      .replace(/所以/g, "∴");
  }

  // 公式块的多行：模型常写 \\ 当行分隔，但 TeX 的展示公式里裸 \\ 不换行，
  // 只有 aligned / gathered 环境才断行；带换行或 \\ 又不在环境里的，自动包一层。
  function displayTex(tex){
    const x = String(tex || "");
    const multi = /\n/.test(x) || (/\\\\/.test(x) && !/\\begin\{/.test(x));
    if (!multi) return x;
    return "\\begin{aligned}" + x.replace(/\r?\n/g, "\\\\") + "\\end{aligned}";
  }
  // ── 内容块 ──
  // 时间线：只有当前页走时间线时，元素才带 .rv / data-bstep（旧页保持原样，不会被藏起来）
  function tlCls(n, base){
    const x = base || "";
    return (tlMode && n > 0) ? (x ? x + " rv" : "rv") : x;
  }
  function tlAttr(n){ return (tlMode && n > 0) ? ' data-bstep="' + n + '"' : ''; }
  function blockHtml(b){
    const t = (b.type || "text").toLowerCase();
    if (t === "problem"){
      // 做减法：题目块只保留题干与题号标记。
      // 「提示」「逐行分析(1,2,3…)」「答案」都不再显示——分析交给老师现场讲，
      // 规范解答统一放在 reveal（揭示卡）里，按步骤逐条出来。
      const stepBase = b.step | 0;
      let h = '<div class="' + tlCls(stepBase, "problem") + '"' + tlAttr(stepBase) + '>';
      if (b.badge) h += '<div class="badge">' + esc(b.badge) + '</div>';
      h += '<div class="q">' + rich(b.text || "") + '</div>';
      return h + '</div>';
    }
    // 重点框：判定 / 性质 / 结论，一框多条（caption 当标题，items 当条目）
    if (t === "box"){
      const xs = (b.items && b.items.length) ? b.items : (b.text ? [b.text] : []);
      if (!xs.length && !b.caption) return "";
      let h = '<div class="' + tlCls(b.step, "box") + '"' + tlAttr(b.step) + '>';
      if (b.caption) h += '<div class="boxt">' + rich(b.caption) + '</div>';
      if (xs.length) h += '<ul class="boxu">' +
        xs.map(function(x){ return '<li>' + rich(x) + '</li>'; }).join('') + '</ul>';
      return h + '</div>';
    }
    if (t === "image"){
      var imgSrc = b.src || "";
      return '<figure class="' + tlCls(b.step, "img") + '"' + tlAttr(b.step) + '><img src="' + esc(imgSrc) + '" alt="">' +
             (imgSrc ? '<button class="imgzoom" type="button" title="全屏查看（看清细节）" aria-label="全屏查看">⛶</button>' : '') +
             (b.caption ? '<figcaption>' + esc(b.caption) + '</figcaption>' : '') + '</figure>';
    }
    if (t === "video"){
      return '<figure class="' + tlCls(b.step, "media") + '"' + tlAttr(b.step) + '><video controls preload="metadata" src="' + esc(b.src || "") + '"></video>' +
             (b.caption ? '<figcaption>' + esc(b.caption) + '</figcaption>' : '') + '</figure>';
    }
    if (t === "audio"){
      return '<figure class="' + tlCls(b.step, "media") + '"' + tlAttr(b.step) + '><audio controls preload="metadata" src="' + esc(b.src || "") + '"></audio>' +
             (b.caption ? '<figcaption>' + esc(b.caption) + '</figcaption>' : '') + '</figure>';
    }
    if (t === "geo") return geoHtml(b);
    // 分栏容器（type=cols）：一页里左右分栏的卡片容器，每栏可放小标题 + 正文 + 图片 + 配色。
    // 编辑器在每栏右上角加「🖼 加图 / 🎨 换色 / ✕ 删栏」按钮（__novaEdMark 只在编辑页设置）。
    if (t === "cols"){
      const rawCols = Array.isArray(b.columns) ? b.columns : [];
      const shown = [];
      rawCols.forEach(function(c, i){
        if (c && (c.title || c.text || c.img)) shown.push({ c: c, i: i });
      });
      if (!shown.length) return "";
      const ed = !!window.__novaEdMark;
      let h = '<div class="' + tlCls(b.step, "cols cols-n" + Math.min(4, shown.length)) + '"' + tlAttr(b.step) + '>';
      shown.forEach(function(sh){
        const c = sh.c, ci = sh.i;
        const tone = String(c.tone || "").toLowerCase();
        const toneCls = (tone === "green" || tone === "red" || tone === "amber" || tone === "blue") ? " tone-" + tone : "";
        h += '<div class="col' + toneCls + '" data-col="' + ci + '">';
        if (ed) h += '<div class="col-ed">' +
          '<button type="button" data-col-act="img" data-col="' + ci + '" title="插入 / 更换图片">🖼</button>' +
          (c.img ? '<button type="button" data-col-act="noimg" data-col="' + ci + '" title="移除图片">🚫</button>' : '') +
          '<button type="button" data-col-act="tone" data-col="' + ci + '" title="切换栏目配色">🎨</button>' +
          (shown.length > 1 ? '<button type="button" data-col-act="del" data-col="' + ci + '" title="删除这一栏">✕</button>' : '') +
          '</div>';
        if (c.title) h += '<div class="col-t" data-col-f="title">' + rich(c.title) + '</div>';
        if (c.img) h += '<figure class="col-fig"><img src="' + esc(c.img) + '" alt="' + esc(c.caption || "") + '">' +
                        (c.caption ? '<figcaption data-col-f="caption">' + esc(c.caption) + '</figcaption>' : '') + '</figure>';
        if (c.text) h += '<div class="col-b" data-col-f="text">' + rich(c.text) + '</div>';
        h += '</div>';
      });
      return h + '</div>';
    }
    const style = (b.style || "bullets").toLowerCase();
    // 模型有时把 lead/paragraph 写成 items 数组：取第一条，不要让整块变空
    const one = String(b.text || (b.items && b.items.length ? b.items[0] : "") || "");
    if (style === "paragraph") return '<p class="' + tlCls(b.step, "para") + '"' + tlAttr(b.step) + '>' + rich(one) + '</p>';
    if (style === "lead") return '<div class="' + tlCls(b.step, "lead") + '"' + tlAttr(b.step) + '>' + rich(one) + '</div>';
    const items = b.items || [];
    if (!items.length) return b.text ? '<p class="' + tlCls(b.step, "para") + '"' + tlAttr(b.step) + '>' + rich(b.text) + '</p>' : '';
    const base = b.step | 0;
    return '<ul class="bullets">' + items.map(function(x, i){
      const s2 = base + i;
      return '<li class="' + tlCls(s2, "") + '"' + tlAttr(s2) + '>' + rich(x) + '</li>';
    }).join('') + '</ul>';
  }

