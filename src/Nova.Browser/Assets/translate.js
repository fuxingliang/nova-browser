/* Nova 网页整页翻译脚本（借鉴 vllm_5090D 的 translateClientScript，改为 postMessage 桥接）
 *
 * 由外壳（BrowserTab）在每次文档创建时注入到所有 http(s) 页面。
 * 页面脚本只负责收集/上屏，翻译请求全部走桥接发给外壳：
 *   页面 → 外壳: {kind:'nova-translate', id, texts:[...]}        请求翻译一批
 *   页面 → 外壳: {kind:'nova-translate-lookup', id, texts:[...]} 纯缓存查询
 *   外壳 → 页面: {kind:'nova-translate', id, idx, orig, zh}      一条译文完成（zh 为空串 = 失败，退避重试）
 *   外壳 → 页面: {kind:'nova-translate-done', id}                整批完成
 *   外壳 → 页面: {kind:'nova-translate-lookup', id, results:[]}  缓存查询结果
 *
 * 特性（沉浸式翻译式）：
 * - 短语级合并：React 常把一个短语拆成多个相邻文本节点，合并成完整短语再翻译
 * - 双语对照：原文不动，译文小号自适应颜色紧随其后；纯中模式隐藏原文
 * - 视口增量：IntersectionObserver 只翻看到的内容（含 800px 预热）
 * - 占位反馈：待翻短语出现转圈占位，结果到达原位替换
 * - SPA 增量：MutationObserver 监听新增/改写内容继续翻译
 * - 右侧悬浮窗：可上下拖动，hover 展开 双语/纯中/纯英 选项
 */
(function () {
  // 只在最外层文档创建悬浮窗：登录二维码等 iframe 里不能重复生成（全局只允许一个）
  try {
    if (window.top !== window.self) { window.__novaTranslateLoaded = true; return; }
  } catch (err) { return; }
  if (window.__novaTranslateLoaded) return;
  window.__novaTranslateLoaded = true;
  // 仅 http/https 页面启用（NTP / 阅读页 / 电视页等本地页不加载翻译悬浮窗）
  if (location.protocol !== "https:" && location.protocol !== "http:") return;

  var SKIP_TAGS = {
    SCRIPT: 1, STYLE: 1, NOSCRIPT: 1, TEXTAREA: 1, INPUT: 1, SELECT: 1,
    OPTION: 1, PRE: 1, CODE: 1, KBD: 1, SAMP: 1, VAR: 1, IFRAME: 1,
    SVG: 1, CANVAS: 1, VIDEO: 1, AUDIO: 1
  };
  var IDENT_RE = /^[A-Za-z0-9_.\-\\/:%@#=+~\\\\]+$/;
  var ATTRS = ["title", "placeholder"];
  var MODE_KEY = "nova-translate-mode";   // "dual" | "zh"
  var POS_KEY = "nova-translate-pos";     // 悬浮窗 top 像素
  var BLOCK_DISPLAYS = { block: 1, "list-item": 1, table: 1, flex: 1, grid: 1, "flow-root": 1 };
  var FLUSH_SIZE = 40;        // 每次送翻的文本条数
  var FLUSH_DELAY = 350;      // 批量聚合窗口（毫秒）

  var on = false;
  var working = false;
  var runId = 0;
  var failCount = 0;
  var zhOnly = false;

  var memCache = {};          // orig -> zh（会话内内存缓存）
  var textIndex = {};         // orig -> [entry]
  var entries = [];           // { kind:"n"|"a", ... }
  var queue = [];             // 待翻的唯一文本（插入序）
  var queuedSet = {};
  var inFlightSet = {};
  var hotSet = {};
  var appliedCount = 0;
  var flushTimer = null;
  var io = null;
  var anchorTexts = null;
  var mo = null;
  var moTimer = null;

  var msgSeq = 0;             // 桥接消息序号
  var pendingReqs = {};       // id -> {take, handled}
  var lookupPending = {};     // id -> {runId, uniq}
  var failTimes = {};         // orig -> 连续失败次数（退避重试，超过 MAX_FAIL 才放弃按原文收尾）

  function hasLatin(s) { return /[A-Za-z]/.test(s); }

  function translatable(s) {
    var t = (s || "").trim();
    if (t.length < 2 || t.length > 4000) return false;
    if (!hasLatin(t)) return false;
    if (IDENT_RE.test(t)) return false;
    return true;
  }

  function skippedAncestor(el) {
    var p = el;
    while (p && p !== document.documentElement) {
      if (SKIP_TAGS[p.tagName] || p.isContentEditable) return true;
      if (p.hasAttribute && p.hasAttribute("data-notranslate")) return true;
      p = p.parentElement;
    }
    return false;
  }

  function injectStyle() {
    if (document.getElementById("ntl-style")) return;
    var st = document.createElement("style");
    st.id = "ntl-style";
    st.setAttribute("data-notranslate", "");
    st.textContent =
      ".ntl-zh{font-size:.92em;font-weight:400;}" +
      ".ntl-zh.ntl-block{display:block;margin-top:1px;}" +
      ".ntl-zh.ntl-inline{margin-left:6px;}" +
      ".ntl-orig-hidden{display:none;}" +
      ".ntl-loading{display:inline-flex;align-items:center;}" +
      ".ntl-loading.ntl-block{display:flex;margin-top:2px;}" +
      ".ntl-loading.ntl-inline{margin-left:6px;}" +
      ".ntl-spin{width:11px;height:11px;border-radius:50%;border:2px solid rgba(45,212,191,0.25);" +
      "border-top-color:#2dd4bf;animation:ntl-rot .8s linear infinite;}" +
      "@keyframes ntl-rot{to{transform:rotate(360deg)}}";
    (document.head || document.documentElement).appendChild(st);
  }

  // ── 收集（短语级合并） ──
  var MERGE_TAGS = { B: 1, I: 1, EM: 1, STRONG: 1, SMALL: 1, MARK: 1, SUB: 1, SUP: 1, U: 1, S: 1, SPAN: 1, A: 1 };

  function partCandidate(v) {
    var t = (v || "").trim();
    if (t.length < 1) return false;
    return translatable(v) || IDENT_RE.test(t);
  }

  function isInlineTextOnly(el) {
    if (!MERGE_TAGS[el.tagName]) return false;
    if (el.hasAttribute("data-notranslate") || el.isContentEditable) return false;
    for (var c = el.firstChild; c; c = c.nextSibling) {
      if (c.nodeType !== 3) return false;
    }
    return partCandidate(el.textContent || "");
  }

  function flushRun(run, parent, out) {
    if (!run.length) return;
    var text = "";
    for (var i = 0; i < run.length; i++) {
      var it = run[i];
      text += it.nodeType === 3 ? (it.nodeValue || "") : (it.textContent || "");
    }
    var orig = text.replace(/\s+/g, " ").trim();
    if (translatable(orig)) {
      out.push({ kind: "n", nodes: run.slice(), parent: parent, orig: orig, applied: false, zhEl: null, phEl: null });
    }
  }

  function scanElement(el, out) {
    if (SKIP_TAGS[el.tagName] || el.isContentEditable) return;
    if (el.hasAttribute && el.hasAttribute("data-notranslate")) return;
    var run = [];
    var child = el.firstChild;
    while (child) {
      var nt = child.nodeType;
      if (nt === 3) {
        var n = child;
        var v = n.nodeValue || "";
        if (!v.trim()) {
          // 纯空白：不参与也不打断
        } else if (!n.__ntl && partCandidate(v)) {
          n.__ntl = 1;
          run.push(n);
        } else {
          flushRun(run, el, out);
          run = [];
        }
      } else if (nt === 1) {
        var ce = child;
        if (ce.__ntl) {
          flushRun(run, el, out);
          run = [];
        } else if (isInlineTextOnly(ce)) {
          ce.__ntl = 1;
          run.push(ce);
        } else {
          flushRun(run, el, out);
          run = [];
          scanElement(ce, out);
        }
      }
      child = child.nextSibling;
    }
    flushRun(run, el, out);
  }

  function collect(root, out) {
    if (root && root.nodeType === 1 && !skippedAncestor(root)) {
      scanElement(root, out);
    }
    if (root && root.querySelectorAll) {
      var els = root.querySelectorAll("[title],[placeholder]");
      for (var i = 0; i < els.length; i++) {
        var el = els[i];
        if (skippedAncestor(el)) continue;
        for (var a = 0; a < ATTRS.length; a++) {
          var attr = ATTRS[a];
          var v = el.getAttribute(attr);
          if (v && translatable(v) && !el.hasAttribute("data-ntl-orig-" + attr)) {
            out.push({ kind: "a", el: el, attr: attr, orig: v.trim(), applied: false });
          }
        }
      }
    }
  }

  function entryConnected(e) {
    if (e.kind === "a") return e.el.isConnected;
    var ns = e.nodes;
    for (var i = 0; i < ns.length; i++) { if (!ns[i].isConnected) return false; }
    return true;
  }

  function registerEntries(list) {
    if (!list.length) return;
    entries = entries.concat(list);
    for (var i = 0; i < list.length; i++) {
      var e = list[i];
      if (!textIndex[e.orig]) textIndex[e.orig] = [];
      textIndex[e.orig].push(e);
      var cached = memCache[e.orig];
      if (cached) { applyEntry(e, cached); }
      else if (on) { enqueue(e); }
    }
    updateProgress();
    if (on) scheduleFlush();
  }

  function enqueue(e) {
    if (queuedSet[e.orig]) return;
    queuedSet[e.orig] = true;
    queue.push(e.orig);
    observeAnchor(e);
  }

  // ── 视口监听 ──
  function ensureIo() {
    if (io || !("IntersectionObserver" in window)) return;
    anchorTexts = new WeakMap();
    io = new IntersectionObserver(function (items) {
      for (var i = 0; i < items.length; i++) {
        var el = items[i].target;
        io.unobserve(el);
        var map = anchorTexts.get(el);
        if (!map) continue;
        for (var o in map) {
          if (!queuedSet[o]) continue;
          hotSet[o] = 1;
          if (working) {
            var list = textIndex[o];
            if (list) {
              for (var k = 0; k < list.length; k++) insertPlaceholder(list[k]);
            }
          }
        }
      }
      if (working) scheduleFlush();
    }, { rootMargin: "800px 0px 800px 0px", threshold: 0 });
  }

  function observeAnchor(e) {
    ensureIo();
    if (!io) { hotSet[e.orig] = 1; if (working) insertPlaceholder(e); return; }
    var anchor = e.kind === "n" ? e.parent : e.el;
    if (!anchor) { hotSet[e.orig] = 1; return; }
    var map = anchorTexts.get(anchor);
    if (!map) { map = {}; anchorTexts.set(anchor, map); io.observe(anchor); }
    map[e.orig] = 1;
  }

  // ── 批量翻译队列（postMessage 桥接） ──
  function settle(orig, zh) {
    delete inFlightSet[orig];
    delete queuedSet[orig];
    delete hotSet[orig];
    delete failTimes[orig];
    var at = queue.indexOf(orig);
    if (at >= 0) queue.splice(at, 1);
    memCache[orig] = zh;
    applyByText(orig, zh);
  }

  // 失败退避重试：外壳回传空译文（限流/超时/服务断连）时不永久跳过，
  // 留在队列中按递增延迟下轮重试；连续 MAX_FAIL 次仍失败才按原文收尾。
  var MAX_FAIL = 4;

  function retryFailed(orig) {
    delete inFlightSet[orig];
    if (!queuedSet[orig]) return; // 已被取消/还原清出队列：不复活
    var f = (failTimes[orig] || 0) + 1;
    failTimes[orig] = f;
    if (!on || f >= MAX_FAIL) { settle(orig, orig); return; }
    delete hotSet[orig]; // 保留 queuedSet/queue → 下一轮 flush 会重新取到它
    setTimeout(function () { scheduleFlush(); }, 700 * f);
  }

  function scheduleFlush() {
    if (flushTimer || !working) return;
    flushTimer = setTimeout(flush, FLUSH_DELAY);
  }

  function flush() {
    flushTimer = null;
    if (!working) return;
    var myRun = runId;

    var hot = [], cold = [];
    for (var i = 0; i < queue.length; i++) {
      var o = queue[i];
      if (inFlightSet[o]) continue;
      if (hotSet[o]) hot.push(o); else cold.push(o);
    }
    var take = hot.concat(cold).slice(0, FLUSH_SIZE);
    if (!take.length) { maybeDone(); return; }
    for (var t = 0; t < take.length; t++) inFlightSet[take[t]] = 1;
    setPill("busy", "翻译中 " + appliedCount + "/" + entries.length);

    var id = ++msgSeq;
    pendingReqs[id] = { take: take, handled: {} };
    window.chrome.webview.postMessage(JSON.stringify({ kind: "nova-translate", id: id, texts: take }));
  }

  function isBusy() {
    if (queue.length > 0) return true;
    for (var k in inFlightSet) return true;
    return false;
  }

  function maybeDone() {
    if (!on) return;
    updateProgress();
  }

  // ── 上屏 ──
  function displayVariant(el) {
    var disp = "";
    try { disp = window.getComputedStyle(el).display; } catch (err) {}
    return BLOCK_DISPLAYS[disp] ? "block" : "inline";
  }

  function pickZhColor(el) {
    var p = el;
    while (p && p !== document.documentElement) {
      var bg = "";
      try { bg = window.getComputedStyle(p).backgroundColor; } catch (err) {}
      var m = bg && bg.match(/rgba?\(([^)]+)\)/);
      if (m) {
        var parts = m[1].split(",");
        var alpha = parts.length > 3 ? parseFloat(parts[3]) : 1;
        if (alpha > 0.1) {
          var lum = 0.299 * parseFloat(parts[0]) + 0.587 * parseFloat(parts[1]) + 0.114 * parseFloat(parts[2]);
          return lum > 140 ? "#111827" : "#f1f5f9";
        }
      }
      p = p.parentElement;
    }
    return "#111827";
  }

  function insertPlaceholder(e) {
    if (e.kind !== "n" || e.phEl || e.zhEl || e.applied) return;
    if (!entryConnected(e)) return;
    var last = e.nodes[e.nodes.length - 1];
    var holder = last.parentNode;
    if (!holder) return;
    var span = document.createElement("span");
    span.className = displayVariant(e.parent) === "block" ? "ntl-loading ntl-block" : "ntl-loading ntl-inline";
    span.setAttribute("data-notranslate", "");
    var dot = document.createElement("span");
    dot.className = "ntl-spin";
    span.appendChild(dot);
    try { holder.insertBefore(span, last.nextSibling); } catch (err) { return; }
    e.phEl = span;
  }

  function removeAllPlaceholders() {
    for (var i = 0; i < entries.length; i++) {
      var e = entries[i];
      if (e.phEl) { try { e.phEl.remove(); } catch (err) {} e.phEl = null; }
    }
  }

  function applyEntry(e, zh) {
    if (e.applied) return;
    if (zh === e.orig) {
      e.applied = true;
      if (e.phEl) { try { e.phEl.remove(); } catch (err) {} e.phEl = null; }
      return;
    }
    if (!entryConnected(e)) return;
    if (e.kind === "n") {
      var cls = displayVariant(e.parent) === "block" ? "ntl-zh ntl-block" : "ntl-zh ntl-inline";
      var span = e.phEl;
      if (span) {
        span.className = cls;
        span.textContent = zh;
        e.phEl = null;
      } else {
        var last = e.nodes[e.nodes.length - 1];
        var holder = last.parentNode;
        if (!holder) return;
        span = document.createElement("span");
        span.className = cls;
        span.setAttribute("data-notranslate", "");
        span.textContent = zh;
        try { holder.insertBefore(span, last.nextSibling); } catch (err) { return; }
      }
      span.style.color = pickZhColor(e.parent);
      e.zhEl = span;
    } else {
      if (e.el.hasAttribute("data-ntl-orig-" + e.attr)) return;
      e.el.setAttribute("data-ntl-orig-" + e.attr, e.orig);
      e.el.setAttribute(e.attr, zh);
    }
    e.applied = true;
    appliedCount++;
    if (zhOnly) hideOrigEntry(e);
  }

  function applyByText(orig, zh) {
    var list = textIndex[orig];
    if (!list) return;
    for (var i = 0; i < list.length; i++) applyEntry(list[i], zh);
  }

  // ── 显示模式 ──
  function hideOrigEntry(e) {
    if (e.kind !== "n" || e.hidden || !e.applied || !e.zhEl) return;
    for (var i = 0; i < e.nodes.length; i++) {
      var n = e.nodes[i];
      var holder = n.parentNode;
      if (!holder) continue;
      if (n.nodeType === 3) {
        var w = document.createElement("span");
        w.className = "ntl-orig-hidden";
        w.setAttribute("data-notranslate", "");
        try { holder.insertBefore(w, n); w.appendChild(n); } catch (err) {}
      } else if (n.nodeType === 1) {
        if (!e.prevDisp) e.prevDisp = [];
        e.prevDisp.push({ el: n, d: n.style.display });
        n.style.display = "none";
      }
    }
    e.hidden = true;
  }

  function showOrigEntry(e) {
    if (e.kind !== "n" || !e.hidden) return;
    for (var i = 0; i < e.nodes.length; i++) {
      var n = e.nodes[i];
      if (n.nodeType === 3) {
        var w = n.parentNode;
        if (w && w.nodeType === 1 && w.className === "ntl-orig-hidden" && w.parentNode) {
          try { w.parentNode.insertBefore(n, w); w.remove(); } catch (err) {}
        }
      }
    }
    if (e.prevDisp) {
      for (var j = 0; j < e.prevDisp.length; j++) {
        try { e.prevDisp[j].el.style.display = e.prevDisp[j].d; } catch (err2) {}
      }
      e.prevDisp = null;
    }
    e.hidden = false;
  }

  function applyModeToAll() {
    for (var i = 0; i < entries.length; i++) {
      var e = entries[i];
      if (!e.applied) continue;
      if (zhOnly) hideOrigEntry(e); else showOrigEntry(e);
    }
  }

  // ── 启动 / 停止 / 还原 ──
  function start() {
    runId++;
    on = true;
    working = true;
    failCount = 0;
    failTimes = {}; // 重新点"翻译"：此前放弃过的条目获得新一轮重试机会
    injectStyle();
    setPill("busy", "翻译中 0/0");
    observerStart();

    if (entries.length === 0) {
      var list = [];
      collect(document.body, list);
      registerEntries(list);
      lookupCached(list);
    } else {
      entries = entries.filter(entryConnected);
      appliedCount = 0;
      for (var i = 0; i < entries.length; i++) {
        var e = entries[i];
        e.applied = false;
        e.zhEl = null;
        e.phEl = null;
        e.hidden = false;
        e.prevDisp = null;
        var zh = memCache[e.orig];
        if (zh) applyEntry(e, zh);
        else enqueue(e);
      }
      updateProgress();
      if (queue.length) scheduleFlush(); else maybeDone();
    }
  }

  function lookupCached(list) {
    var myRun = runId;
    var uniq = [], seen = {};
    for (var i = 0; i < list.length; i++) {
      var o = list[i].orig;
      if (!seen[o] && !memCache[o]) { seen[o] = 1; uniq.push(o); }
    }
    if (!uniq.length) { if (queue.length) scheduleFlush(); else maybeDone(); return; }
    var id = ++msgSeq;
    lookupPending[id] = { runId: myRun, uniq: uniq };
    window.chrome.webview.postMessage(JSON.stringify({ kind: "nova-translate-lookup", id: id, texts: uniq }));
  }

  function cancelWork() {
    runId++;
    var ids = Object.keys(pendingReqs);
    for (var i = 0; i < ids.length; i++) delete pendingReqs[ids[i]];
    if (flushTimer) { clearTimeout(flushTimer); flushTimer = null; }
    queue = [];
    queuedSet = {};
    inFlightSet = {};
    hotSet = {};
    removeAllPlaceholders();
    updateProgress();
  }

  function restorePage() {
    runId++;
    working = false;
    if (flushTimer) { clearTimeout(flushTimer); flushTimer = null; }
    removeAllPlaceholders();
    for (var i = 0; i < entries.length; i++) {
      var e = entries[i];
      if (e.kind === "n") {
        showOrigEntry(e);
        if (e.zhEl) { try { e.zhEl.remove(); } catch (err) {} e.zhEl = null; }
      } else if (e.applied) {
        try {
          e.el.setAttribute(e.attr, e.orig);
          e.el.removeAttribute("data-ntl-orig-" + e.attr);
        } catch (err) {}
      }
      e.applied = false;
    }
    queue = [];
    queuedSet = {};
    inFlightSet = {};
    hotSet = {};
    appliedCount = 0;
    if (io) io.disconnect();
    io = null;
    on = false;
    setPill("off", "翻译");
  }

  // ── SPA 增量 ──
  function invalidateUnder(rootEl) {
    if (!rootEl || entries.length === 0) return;
    var kept = [];
    for (var i = 0; i < entries.length; i++) {
      var e = entries[i];
      var hit = false;
      try { hit = e.kind === "a" ? rootEl.contains(e.el) : rootEl.contains(e.nodes[0]); } catch (err) {}
      if (!hit) { kept.push(e); continue; }
      if (e.kind === "n") {
        showOrigEntry(e);
        if (e.zhEl) { try { e.zhEl.remove(); } catch (err2) {} }
        if (e.phEl) { try { e.phEl.remove(); } catch (err3) {} }
        for (var j = 0; j < e.nodes.length; j++) { try { delete e.nodes[j].__ntl; } catch (err4) {} }
      } else {
        try {
          if (e.applied) e.el.setAttribute(e.attr, e.orig);
          e.el.removeAttribute("data-ntl-orig-" + e.attr);
        } catch (err5) {}
      }
      var list = textIndex[e.orig];
      if (list) {
        var at = list.indexOf(e);
        if (at >= 0) list.splice(at, 1);
        if (list.length === 0) {
          delete textIndex[e.orig];
          delete queuedSet[e.orig];
          delete hotSet[e.orig];
          delete inFlightSet[e.orig];
          var qi = queue.indexOf(e.orig);
          if (qi >= 0) queue.splice(qi, 1);
        }
      }
    }
    entries = kept;
    appliedCount = 0;
    for (var m = 0; m < entries.length; m++) if (entries[m].applied) appliedCount++;
  }

  function observerStart() {
    if (mo || !document.body) return;
    var pendingRoots = [];
    var pendingDirty = [];
    var firstAt = 0;
    var MAX_WAIT = 1500;

    function takeDirty(el) {
      if (!el || el.nodeType !== 1) return;
      if (el.__ntlDirty) return;
      el.__ntlDirty = 1;
      pendingDirty.push(el);
    }

    function processBatch() {
      moTimer = null;
      var roots = pendingRoots;
      var dirty = pendingDirty;
      pendingRoots = [];
      pendingDirty = [];
      firstAt = 0;
      if (!on) return;
      var list = [];
      for (var d = 0; d < dirty.length; d++) {
        var el = dirty[d];
        try { delete el.__ntlDirty; } catch (err) {}
        if (!el.isConnected || skippedAncestor(el)) continue;
        invalidateUnder(el);
        collect(el, list);
      }
      for (var k = 0; k < roots.length; k++) {
        var r = roots[k];
        if (!r.isConnected) continue;
        collect(r, list);
      }
      registerEntries(list);
      if (on && queue.length) scheduleFlush();
    }

    mo = new MutationObserver(function (muts) {
      if (!on) return;
      for (var i = 0; i < muts.length; i++) {
        var mut = muts[i];
        if (mut.type === "characterData") {
          var pe = mut.target.parentElement;
          if (pe && pe.className === "ntl-orig-hidden") pe = pe.parentElement;
          takeDirty(pe);
        } else {
          var added = mut.addedNodes;
          for (var j = 0; j < added.length; j++) {
            var n = added[j];
            if (n.nodeType === 1 && !n.hasAttribute("data-notranslate") &&
                !n.classList.contains("ntl-zh") && !n.classList.contains("ntl-orig-hidden")) pendingRoots.push(n);
          }
        }
      }
      if (pendingRoots.length === 0 && pendingDirty.length === 0) return;
      if (!firstAt) firstAt = Date.now();
      if (moTimer) clearTimeout(moTimer);
      var wait = Date.now() - firstAt >= MAX_WAIT ? 0 : 500;
      moTimer = setTimeout(processBatch, wait);
    });
    mo.observe(document.body, { childList: true, subtree: true, characterData: true });
  }

  // ── 右侧悬浮窗（可上下拖动，hover 展开选项） ──
  var pillWrap = null;
  var pill = null;
  var pillLabel = null;
  var panel = null;
  var dragActive = false;

  function setModeButtons() {
    if (!panel) return;
    var btns = panel.querySelectorAll(".ntl-mode");
    for (var i = 0; i < btns.length; i++) {
      var b = btns[i];
      var act = b.getAttribute("data-mode") === (zhOnly ? "zh" : "dual");
      b.style.background = act ? "rgba(45,212,191,0.18)" : "transparent";
      b.style.color = act ? "#5eead4" : "#cbd5e1";
    }
  }

  function ensurePill() {
    if (pillWrap) return;
    pillWrap = document.createElement("div");
    pillWrap.id = "nova-translate-wrap";
    pillWrap.setAttribute("data-notranslate", "");
    pillWrap.style.cssText = "position:fixed;right:10px;z-index:2147483647;" +
      "display:flex;flex-direction:column;align-items:flex-end;";
    var savedTop = null;
    try { var p = parseInt(localStorage.getItem(POS_KEY), 10); if (!isNaN(p)) savedTop = p; } catch (err) {}
    if (savedTop !== null) {
      savedTop = Math.max(4, Math.min(savedTop, window.innerHeight - 90));
      pillWrap.style.top = savedTop + "px";
    } else {
      pillWrap.style.top = "50%";
      pillWrap.style.transform = "translateY(-50%)";
    }

    // 选项面板：双语 / 中文 / 还原（hover 展开；2 字收窄面板宽度，语义靠 tooltip 补）
    panel = document.createElement("div");
    panel.id = "nova-translate-panel";
    panel.style.cssText = "display:none;flex-direction:column;gap:3px;margin-bottom:6px;" +
      "background:rgba(15,23,42,0.95);border:1px solid rgba(148,163,184,0.35);" +
      "border-radius:10px;padding:5px;box-shadow:0 6px 20px rgba(0,0,0,0.5);";
    function addMode(text, mode, title) {
      var b = document.createElement("div");
      b.className = "ntl-mode";
      b.setAttribute("data-mode", mode);
      b.style.cssText = "padding:6px 14px;border-radius:7px;font:12px/1 system-ui,sans-serif;" +
        "cursor:pointer;user-select:none;white-space:nowrap;color:#cbd5e1;";
      b.textContent = text;
      b.title = title;
      b.addEventListener("click", function () {
        if (mode === "en") { restorePage(); return; }
        zhOnly = mode === "zh";
        try { localStorage.setItem(MODE_KEY, zhOnly ? "zh" : "dual"); } catch (err) {}
        if (!on) start();
        applyModeToAll();
        setModeButtons();
      });
      panel.appendChild(b);
    }
    addMode("双语", "dual", "原文+译文");
    addMode("中文", "zh", "隐藏原文");
    addMode("还原", "en", "恢复英文");
    panel.style.display = "none";

    pill = document.createElement("div");
    pill.id = "nova-translate-pill";
    pill.title = "点击翻译";
    pill.style.cssText = "display:flex;align-items:center;gap:6px;padding:7px 14px;border-radius:999px;" +
      "background:rgba(15,23,42,0.92);border:1px solid rgba(148,163,184,0.35);" +
      "color:#e2e8f0;font:12px/1 system-ui,sans-serif;cursor:pointer;user-select:none;" +
      "box-shadow:0 4px 16px rgba(0,0,0,0.45);";
    pillLabel = document.createElement("span");
    pillLabel.textContent = "译";
    pill.appendChild(pillLabel);
    pill.addEventListener("click", function () {
      if (!on) { start(); }
      else if (isBusy()) { cancelWork(); }
      else { restorePage(); }
    });
    // 上下拖动
    var startY = 0, startTop = 0;
    pill.addEventListener("pointerdown", function (ev) {
      dragActive = true;
      startY = ev.clientY;
      var rect = pillWrap.getBoundingClientRect();
      startTop = rect.top;
      pillWrap.style.transform = "";
      pillWrap.style.top = startTop + "px";
      ev.preventDefault();
      try { document.body.style.userSelect = "none"; } catch (err) {}
      function move(ev2) {
        var next = startTop + (ev2.clientY - startY);
        next = Math.max(4, Math.min(window.innerHeight - 90, next));
        pillWrap.style.top = next + "px";
      }
      function up() {
        dragActive = false;
        document.removeEventListener("pointermove", move);
        document.removeEventListener("pointerup", up);
        try { document.body.style.userSelect = ""; } catch (err) {}
        try { localStorage.setItem(POS_KEY, pillWrap.style.top.replace("px", "")); } catch (err) {}
      }
      document.addEventListener("pointermove", move);
      document.addEventListener("pointerup", up);
    });
    // hover 展开 / 收起
    var hideTimer = null;
    pillWrap.addEventListener("mouseenter", function () {
      if (hideTimer) { clearTimeout(hideTimer); hideTimer = null; }
      panel.style.display = "flex";
    });
    pillWrap.addEventListener("mouseleave", function () {
      hideTimer = setTimeout(function () {
        if (!dragActive) panel.style.display = "none";
      }, 300);
    });

    pillWrap.appendChild(panel);
    pillWrap.appendChild(pill);
    (document.body || document.documentElement).appendChild(pillWrap);
    setModeButtons();
  }

  function updateModeBtn() { /* 模式状态显示在面板按钮上（setModeButtons） */ }

  function setPill(state, text) {
    ensurePill();
    pillLabel.textContent = text;
    pill.title = state === "off" ? "点击翻译"
      : state === "busy" ? "点击停止本批翻译"
      : "点击还原";
    pill.style.borderColor = state === "on"
      ? "rgba(52,211,153,0.65)"
      : "rgba(148,163,184,0.35)";
    pill.style.color = state === "busy" ? "#94a3b8" : "#e2e8f0";
  }

  function updateProgress() {
    if (!on) return;
    if (isBusy()) {
      setPill("busy", "翻译中 " + appliedCount + "/" + entries.length);
    } else {
      setPill("on", "还原");
    }
  }

  // ── 外壳桥接消息 ──
  function onHostMessage(e) {
    var d = e.data;
    if (typeof d !== "object" || !d) return;
    if (d.kind === "nova-translate" && typeof d.id === "number") {
      var req = pendingReqs[d.id];
      if (!req) return;
      if (typeof d.idx === "number" && typeof d.orig === "string") {
        if (req.handled[d.orig]) return;
        req.handled[d.orig] = 1;
        delete inFlightSet[d.orig];
        // zh 非空 → 成功上屏；空串 → 外壳明确标记失败（限流/超时），走退避重试而非永久跳过
        if (typeof d.zh === "string" && d.zh.length) settle(d.orig, d.zh);
        else retryFailed(d.orig);
        updateProgress();
      }
      return;
    }
    if (d.kind === "nova-translate-done") {
      var req2 = pendingReqs[d.id];
      if (!req2) return;
      for (var i = 0; i < req2.take.length; i++) {
        var o = req2.take[i];
        // 未收到单独回传（整批异常/标签切换）：按失败退避重试，而不是直接永久跳过
        if (!req2.handled[o]) retryFailed(o);
      }
      delete pendingReqs[d.id];
      failCount = 0;
      updateProgress();
      if (queue.length) scheduleFlush(); else maybeDone();
      return;
    }
    if (d.kind === "nova-translate-lookup") {
      var st = lookupPending[d.id];
      if (!st) return;
      delete lookupPending[d.id];
      if (st.runId !== runId) return;
      var results = d.results;
      if (results && results.length) {
        for (var j = 0; j < st.uniq.length && j < results.length; j++) {
          var zh = results[j];
          if (typeof zh === "string" && zh) {
            memCache[st.uniq[j]] = zh;
            applyByText(st.uniq[j], zh);
            delete queuedSet[st.uniq[j]];
            var at = queue.indexOf(st.uniq[j]);
            if (at >= 0) queue.splice(at, 1);
            delete inFlightSet[st.uniq[j]];
          }
        }
      }
      updateProgress();
      if (queue.length) scheduleFlush(); else maybeDone();
      return;
    }
  }

  function init() {
    var savedMode = "";
    try { savedMode = localStorage.getItem(MODE_KEY) || ""; } catch (e) {}
    zhOnly = savedMode === "zh";
    ensurePill();
    setPill("off", "翻译");
    try { window.chrome.webview.addEventListener("message", onHostMessage); } catch (err) {}
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", init);
  } else {
    init();
  }
})();
