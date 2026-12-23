/* Nova 课件助手对话区：与 WPF 宿主通过 WebView2 postMessage(JSON) 通信 */
(function () {
  'use strict';

  var messagesEl = document.getElementById('messages');
  var inputEl = document.getElementById('input');
  var sendBtn = document.getElementById('sendBtn');
  var modelBtn = document.getElementById('modelBtn');
  var modelLabel = document.getElementById('modelLabel');
  var modelMenu = document.getElementById('modelMenu');
  var modelPicker = document.getElementById('modelPicker');
  var ctxTitle = document.getElementById('ctxTitle');
  var ctxMeter = document.getElementById('ctxMeter');
  var ctxBtn = document.getElementById('ctxBtn');
  var ctxPop = document.getElementById('ctxPop');
  var taskQuickWrap = document.getElementById('taskQuickWrap');
  var taskQuickBtn = document.getElementById('taskQuickBtn');
  var taskQuickPop = document.getElementById('taskQuickPop');
  var taskQuickCount = document.getElementById('taskQuickCount');
  var taskQuickTitle = document.getElementById('taskQuickTitle');
  var taskQuickFrac = document.getElementById('taskQuickFrac');
  var taskQuickBar = document.getElementById('taskQuickBar');
  var taskQuickList = document.getElementById('taskQuickList');
  var taskQuickJump = document.getElementById('taskQuickJump');
  var ctxPct = document.getElementById('ctxPct');
  var ctxPopValue = document.getElementById('ctxPopValue');
  var ctxPopMeta = document.getElementById('ctxPopMeta');
  var ctxRingFg = document.getElementById('ctxRingFg');
  var ctxCompress = document.getElementById('ctxCompress');
  var CTX_RING_CIRC = 47.1239;
  var historyBtn = document.getElementById('historyBtn');
  var newChatBtn = document.getElementById('newChatBtn');
  var panelWidthBtn = document.getElementById('panelWidthBtn');
  var panelWidthMenu = document.getElementById('panelWidthMenu');
  var sessionDrawer = document.getElementById('sessionDrawer');
  var sessionCloseBtn = document.getElementById('sessionCloseBtn');
  var newSessionBtn = document.getElementById('newSessionBtn');
  var sessionSearch = document.getElementById('sessionSearch');
  var sessionList = document.getElementById('sessionList');
  var clearSessionBtn = document.getElementById('clearSessionBtn');
  var cleanSessionsBtn = document.getElementById('cleanSessionsBtn');
  var attachBtn = document.getElementById('attachBtn');
  var imageInput = document.getElementById('imageInput');
  var pendingAttachmentsEl = document.getElementById('pendingAttachments');
  var composerBox = document.getElementById('composerBox');
  var approvalPicker = document.getElementById('approvalPicker');
  var approvalBtn = document.getElementById('approvalBtn');
  var approvalLabel = document.getElementById('approvalLabel');
  var approvalMenu = document.getElementById('approvalMenu');
  var waitingBar = document.getElementById('waitingBar');
  var waitingText = document.getElementById('waitingText');
  var waitingJump = document.getElementById('waitingJump');
  var cameraBtn = document.getElementById('cameraBtn');
  var webSearchBtn = document.getElementById('webSearchBtn');
  var webSearchState = document.getElementById('webSearchState');
  var photoQrCard = document.getElementById('photoQrCard');
  var photoQrImg = document.getElementById('photoQrImg');
  var photoQrHint = document.getElementById('photoQrHint');
  var photoQrStatus = document.getElementById('photoQrStatus');
  var photoQrClose = document.getElementById('photoQrClose');
  var webSearchOn = false;
  var photoQrOpen = false;
  var photoSessionOn = false;

  var running = false;
  var currentAssistant = null; // { bubble, reasoning }
  var toolCards = {};
  var currentChangeset = null; // 本轮改动合并条：连续多次改动只占一行，展开才看明细
  var currentProcess = null; // 本轮任务过程容器：{ wrap, details, meta, body, toolCount, failCount, startedAt, waiting }
  var runStartChildIndex = -1;
  var runStartedAt = 0;
  var runTimer = null;
  var artifactSeen = {}; // 产物去重（同一条产物在一次会话里只展示一次）
  var waitingTargetEl = null;
  var queuedReply = '';
  var taskCard = null;
  var currentTasks = [];
  var TASK_STATUS = {
    todo: { icon: '○', label: '待办' },
    doing: { icon: '◐', label: '进行中' },
    done: { icon: '✓', label: '已完成' },
    blocked: { icon: '!', label: '受阻' }
  };
  var approval = {
    mode: 'auto',
    askDelete: true,
    askConflict: true,
    askCloud: true,
    askRawFile: true,
    askRename: false,
    concurrency: 4
  };
  var APPROVAL_META = {
    manual: { label: '手动审批', desc: '重要操作由你确认', icon: '✋' },
    auto: { label: '自动审批', desc: '自动执行，仅在必要时询问你', icon: '🛡' },
    full: { label: '完全访问', desc: '不经审批，直接在本机运行', icon: '⚡' },
    custom: { label: '自定义', desc: '按勾选规则决定是否询问', icon: '⚙' }
  };
  var authorizedDirs = [];
  var models = [];
  var currentModelIndex = 0;
  var emptyHint = null;
  var sessions = [];
  var sessionGroupLabel = '对话';
  var collapsedGroups = {};
  var currentSessionId = '';
  var sessionLimit = 15;
  var sessionQuery = '';
  var renamingId = '';
  var confirmingDeleteId = '';
  var footConfirm = '';
  var footTimer = null;
  var pendingAttachments = [];

  function post(obj) {
    try {
      window.chrome.webview.postMessage(JSON.stringify(obj));
    } catch (e) { /* 在浏览器里预览时忽略 */ }
  }

  function scrollBottom() {
    // 有等待用户决定的卡片时，保证它完整露在输入框上方（不再被底栏 / 快捷标签挡住）
    if (waitingTargetEl && waitingTargetEl.isConnected) {
      var mr = messagesEl.getBoundingClientRect();
      var cr = waitingTargetEl.getBoundingClientRect();
      if (cr.bottom > mr.bottom - 6 || cr.top < mr.top) {
        messagesEl.scrollTop += cr.bottom - mr.bottom + 10;
        return;
      }
    }
    messagesEl.scrollTop = messagesEl.scrollHeight;
  }

  function revealWaitingCard() {
    var el = waitingTargetEl;
    if (!el || !el.isConnected) return;
    requestAnimationFrame(function () {
      if (waitingTargetEl !== el || !el.isConnected) return;
      var mr = messagesEl.getBoundingClientRect();
      var cr = el.getBoundingClientRect();
      if (cr.bottom > mr.bottom - 6 || cr.top < mr.top) {
        messagesEl.scrollTop += cr.bottom - mr.bottom + 10;
      }
    });
  }

  // 点击 Windows 通知条返回窗口时：滚到等待决策/确认的卡片并高亮；否则回到最新消息
  function focusFromNotice(target) {
    var sel = target === 'ask' ? '.card.ask' : target === 'gate' ? '.card.gate' : '';
    var el = null;
    if (sel) {
      var all = messagesEl.querySelectorAll(sel);
      if (all.length) el = all[all.length - 1];
    }
    if (el) {
      el.scrollIntoView({ behavior: 'smooth', block: 'center' });
      el.classList.add('flash');
      setTimeout(function () { el.classList.remove('flash'); }, 1800);
    } else {
      scrollBottom();
    }
    try { if (inputEl) inputEl.focus({ preventScroll: true }); } catch (e) { /* ignore */ }
  }

  // ── 时间统计辅助 ──
  function pad2(n) { return (n < 10 ? '0' : '') + n; }
  function fmtHHMM(input) {
    var d = input ? new Date(input) : new Date();
    if (isNaN(d.getTime())) d = new Date();
    return pad2(d.getHours()) + ':' + pad2(d.getMinutes());
  }
  function fmtDuration(ms) {
    var secs = Math.max(0, Math.round((ms || 0) / 1000));
    if (secs < 60) return secs + ' 秒';
    var m = Math.floor(secs / 60), s = secs % 60;
    if (m < 60) return m + ' 分 ' + s + ' 秒';
    return Math.floor(m / 60) + ' 小时 ' + (m % 60) + ' 分';
  }
  function fmtShortDuration(ms) {
    var msn = Math.max(0, ms || 0);
    if (msn < 60000) return Math.max(0.1, msn / 1000).toFixed(1) + ' 秒';
    return fmtDuration(msn);
  }
  function fmtClock(ms) {
    var secs = Math.max(0, Math.floor((ms || 0) / 1000));
    var m = Math.floor(secs / 60), s = secs % 60;
    return m + ':' + pad2(s);
  }

  function esc(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  // ── Markdown 渲染（离线轻量实现：标题 / 段落 / 粗体斜体删除线 / 行内代码 / 代码块 / 列表 /
  //    引用 / 表格 / 链接 / 分隔线；所有文本先转义再生成标签，避免 HTML 注入）──
  function mdInline(raw) {
    var s = esc(raw);
    var codes = [];
    s = s.replace(/`([^`\n]+)`/g, function (_, c) {
      var i = codes.length;
      codes.push('<code>' + c + '</code>');
      return '\u0001C' + i + '\u0001';
    });
    s = s.replace(/\[([^\]]+)\]\((https?:\/\/[^\s)]+|mailto:[^\s)]+)\)/g, function (_, txt, url) {
      return '<a href="' + url + '" target="_blank" rel="noopener noreferrer">' + txt + '</a>';
    });
    s = s.replace(/\*\*\*([^*\n]+)\*\*\*/g, '<strong><em>$1</em></strong>');
    s = s.replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>');
    s = s.replace(/(^|[^\w*])\*([^*\n]+)\*(?=[^\w*]|$)/g, '$1<em>$2</em>');
    s = s.replace(/~~([^~\n]+)~~/g, '<del>$1</del>');
    s = s.replace(/\u0001C(\d+)\u0001/g, function (_, i) { return codes[Number(i)] || ''; });
    return s;
  }

  function renderText(text) {
    var raw = String(text == null ? '' : text).replace(/\r\n?/g, '\n');
    var blocks = [];
    raw = raw.replace(/```([^\n`]*)\n([\s\S]*?)```/g, function (_, lang, code) {
      var idx = blocks.length;
      var label = String(lang || '').trim();
      var head = label ? '<span class="md-code-lang">' + esc(label) + '</span>' : '';
      blocks.push('<div class="md-code">' + head +
        '<button type="button" class="md-copy" title="复制代码">复制</button>' +
        '<pre><code>' + esc(code.replace(/\n$/, '')) + '</code></pre></div>');
      return '\u0000B' + idx + '\u0000';
    });

    function isTableSep(line) {
      return /^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)+\|?\s*$/.test(line || '');
    }
    function splitRow(line) {
      var t = String(line || '').trim();
      if (t.charAt(0) === '|') t = t.slice(1);
      if (t.charAt(t.length - 1) === '|') t = t.slice(0, -1);
      return t.split('|').map(function (c) { return c.trim(); });
    }
    function tableAligns(sep) {
      return splitRow(sep).map(function (c) {
        var l = c.charAt(0) === ':';
        var r = c.charAt(c.length - 1) === ':';
        return l && r ? 'center' : r ? 'right' : l ? 'left' : '';
      });
    }

    var lines = raw.split('\n');
    var out = [];
    var para = [];
    var openList = null;
    function emitPara() {
      if (!para.length) return;
      out.push('<p>' + para.map(mdInline).join('<br>') + '</p>');
      para = [];
    }
    function closeList() {
      if (openList) { out.push('</' + openList + '>'); openList = null; }
    }

    var i = 0;
    while (i < lines.length) {
      var line = lines[i];
      var trimmed = line.trim();

      if (!trimmed) { emitPara(); closeList(); i++; continue; }

      var bm = /^\s*\u0000B(\d+)\u0000\s*$/.exec(line);
      if (bm) { emitPara(); closeList(); out.push(blocks[Number(bm[1])] || ''); i++; continue; }

      var hm = /^(#{1,6})\s+(.*)$/.exec(trimmed);
      if (hm) {
        emitPara(); closeList();
        var lv = hm[1].length;
        out.push('<h' + lv + '>' + mdInline(hm[2].replace(/\s+#+\s*$/, '')) + '</h' + lv + '>');
        i++; continue;
      }

      if (/^([-*_])(\s*\1){2,}$/.test(trimmed)) { emitPara(); closeList(); out.push('<hr>'); i++; continue; }

      if (trimmed.indexOf('|') >= 0 && i + 1 < lines.length && isTableSep(lines[i + 1])) {
        emitPara(); closeList();
        var heads = splitRow(line);
        var aligns = tableAligns(lines[i + 1]);
        var html = '<div class="md-table-wrap"><table class="md-table"><thead><tr>';
        heads.forEach(function (c, ci) {
          html += '<th' + (aligns[ci] ? ' style="text-align:' + aligns[ci] + '"' : '') + '>' + mdInline(c) + '</th>';
        });
        html += '</tr></thead><tbody>';
        i += 2;
        while (i < lines.length && lines[i].trim() !== '' && lines[i].indexOf('|') >= 0) {
          if (/^\s*\u0000B\d+\u0000/.test(lines[i])) break;
          var cells = splitRow(lines[i]);
          html += '<tr>';
          for (var cj = 0; cj < heads.length; cj++) {
            html += '<td' + (aligns[cj] ? ' style="text-align:' + aligns[cj] + '"' : '') + '>' + mdInline(cells[cj] || '') + '</td>';
          }
          html += '</tr>';
          i++;
        }
        html += '</tbody></table></div>';
        out.push(html);
        continue;
      }

      if (/^>\s?/.test(trimmed)) {
        emitPara(); closeList();
        var quote = [];
        while (i < lines.length && /^\s*>\s?/.test(lines[i])) {
          quote.push(lines[i].replace(/^\s*>\s?/, ''));
          i++;
        }
        out.push('<blockquote>' + renderText(quote.join('\n')) + '</blockquote>');
        continue;
      }

      var um = /^\s*[-*+]\s+(.*)$/.exec(line);
      var om = /^\s*(\d+)[.)]\s+(.*)$/.exec(line);
      if (um || om) {
        emitPara();
        var type = um ? 'ul' : 'ol';
        if (openList && openList !== type) closeList();
        if (!openList) { out.push('<' + type + '>'); openList = type; }
        out.push('<li>' + mdInline(um ? um[1] : om[2]) + '</li>');
        i++; continue;
      }

      closeList();
      para.push(trimmed);
      i++;
    }
    emitPara();
    closeList();
    return out.join('');
  }

  function setRunning(v) {
    running = v;
    // 发送 / 停止合并为同一个按钮（主流智能体交互）：运行中显示 ■ 停止，空闲显示 ↑ 发送
    if (sendBtn) {
      sendBtn.classList.toggle('stop', v);
      sendBtn.textContent = v ? '■' : '↑';
      sendBtn.title = v ? '停止本轮任务' : '发送';
      sendBtn.setAttribute('aria-label', v ? '停止' : '发送');
      sendBtn.disabled = false;
    }
    if (attachBtn) attachBtn.disabled = v;
    if (imageInput) imageInput.disabled = v;
    renderTaskQuick();
  }

  function hideEmpty() {
    if (emptyHint && emptyHint.parentNode) {
      emptyHint.parentNode.removeChild(emptyHint);
    }
    emptyHint = null;
  }

  var readOnlyMode = false;
  var defaultPlaceholder = inputEl ? (inputEl.getAttribute('placeholder') || '') : '';
  var roPlaceholder = '问点什么吧：总结网页、翻译、概念解释、解题思路…（生成 / 修改课件请点顶栏「教学」）';
  function emptyHintText() {
    return readOnlyMode
      ? '当前是上网形态：我可以帮你问答、总结网页、翻译或讲解思路（不修改课件）。要生成 / 修改课件，请点顶栏「教学」（或按 Ctrl+Shift+E）进入教学形态。'
      : '我是 Nova 课件助手。可以让我改课件（如「第 3 页改成拖拽分类」），也可以先选一份课件再对话。';
  }

  function showEmptyHint() {
    if (messagesEl.children.length > 0) return;
    emptyHint = document.createElement('div');
    emptyHint.className = 'empty-hint';
    emptyHint.textContent = emptyHintText();
    messagesEl.appendChild(emptyHint);
  }

  function addBubble(cls, html) {
    hideEmpty();
    var el = document.createElement('div');
    el.className = 'msg ' + cls;
    el.innerHTML = html;
    messagesEl.appendChild(el);
    scrollBottom();
    return el;
  }

  function renderMessageImages(el, attachments) {
    if (!attachments || !attachments.length) return;
    var imgs = attachments.filter(function (a) { return a && a.thumb; });
    if (!imgs.length) return;
    var box = document.createElement('div');
    box.className = 'msg-images';
    imgs.forEach(function (a) {
      var img = document.createElement('img');
      img.className = 'msg-img';
      img.src = a.thumb;
      img.alt = a.name || '图片';
      img.title = (a.name || '图片') + (a.width && a.height ? '（' + a.width + '×' + a.height + '）' : '');
      box.appendChild(img);
    });
    el.appendChild(box);
  }

  function addUser(text, attachments, createdAt) {
    addBubble('user', '');
    var el = messagesEl.lastElementChild;
    var hasImgs = attachments && attachments.some(function (a) { return a && a.thumb; });
    if (!(text === '（图片）' && hasImgs)) el.textContent = text || '';
    renderMessageImages(el, attachments);
    var tm = document.createElement('span');
    tm.className = 'msg-time';
    tm.textContent = fmtHHMM(createdAt);
    el.appendChild(tm);
  }

  function addNotice(text) {
    addBubble('notice', '');
    messagesEl.lastElementChild.textContent = text;
  }

  function addError(text) {
    addBubble('error', esc(text));
  }

  function ensureAssistant() {
    hideEmpty();
    if (currentAssistant) return currentAssistant;
    var wrap = document.createElement('div');
    wrap.className = 'msg assistant';
    var reasoning = document.createElement('details');
    reasoning.className = 'reasoning';
    reasoning.hidden = true;
    var rsummary = document.createElement('summary');
    rsummary.className = 'reasoning-summary';
    var rico = document.createElement('span');
    rico.className = 'reasoning-ico';
    var rlabel = document.createElement('span');
    rlabel.className = 'reasoning-label';
    rlabel.textContent = '思考过程';
    var rdots = document.createElement('span');
    rdots.className = 'reasoning-dots';
    rdots.innerHTML = '<i></i><i></i><i></i>';
    var rcount = document.createElement('span');
    rcount.className = 'reasoning-count';
    rsummary.appendChild(rico);
    rsummary.appendChild(rlabel);
    rsummary.appendChild(rdots);
    rsummary.appendChild(rcount);
    var rbody = document.createElement('div');
    rbody.className = 'reasoning-body';
    reasoning.appendChild(rsummary);
    reasoning.appendChild(rbody);
    var bubble = document.createElement('div');
    wrap.appendChild(reasoning);
    wrap.appendChild(bubble);
    (currentProcess ? currentProcess.body : messagesEl).appendChild(wrap);
    currentAssistant = {
      wrap: wrap,
      bubble: bubble,
      reasoning: reasoning,
      reasoningLabel: rlabel,
      reasoningCount: rcount,
      reasoningBody: rbody,
      raw: '',
      reasoningRaw: '',
      thinkingStartedAt: 0,
      thinkingTimer: null
    };
    scrollBottom();
    return currentAssistant;
  }

  function appendDelta(text) {
    var a = ensureAssistant();
    finishThinking(a);
    a.raw += text;
    a.bubble.innerHTML = renderText(a.raw);
    scrollBottom();
  }

  // 丢弃当前流式助手气泡（模型输出的残缺工具调用片段，Agent 会自动重试）
  function discardAssistant() {
    if (!currentAssistant) return;
    stopThinkingTimer(currentAssistant);
    if (currentAssistant.wrap && currentAssistant.wrap.parentNode)
      currentAssistant.wrap.parentNode.removeChild(currentAssistant.wrap);
    currentAssistant = null;
  }

  function fmtReasoningCount(n) {
    n = Math.max(0, Number(n) || 0);
    if (n >= 1000) return (n / 1000).toFixed(1).replace(/\.0$/, '') + 'k 字';
    return n + ' 字';
  }

  function stopThinkingTimer(a) {
    if (a && a.thinkingTimer) {
      clearInterval(a.thinkingTimer);
      a.thinkingTimer = null;
    }
  }

  // 思考摘要右侧：进行中显示「已用时 12 秒 · 345 字」，结束后显示「已思考 12 秒 · 345 字」
  function paintReasoningMeta(a) {
    if (!a || !a.reasoningCount) return;
    var thinking = a.reasoning.classList.contains('thinking');
    var elapsed = a.thinkingStartedAt ? Math.max(0, Date.now() - a.thinkingStartedAt) : 0;
    var secs = Math.floor(elapsed / 1000) * 1000;
    var parts = [];
    if (thinking || elapsed > 0) parts.push((thinking ? '已用时 ' : '已思考 ') + fmtDuration(secs));
    if (a.reasoningRaw.length > 0) parts.push(fmtReasoningCount(a.reasoningRaw.length));
    a.reasoningCount.textContent = parts.join(' · ');
  }

  function appendReasoning(text) {
    var a = ensureAssistant();
    a.reasoning.hidden = false;
    if (!a.reasoning.classList.contains('thinking')) {
      a.reasoning.classList.add('thinking');
      a.reasoning.classList.remove('done');
      if (a.reasoningLabel) a.reasoningLabel.textContent = '正在思考';
      a.thinkingStartedAt = Date.now();
      stopThinkingTimer(a);
      a.thinkingTimer = setInterval(function () {
        if (a.reasoning.classList.contains('thinking')) paintReasoningMeta(a);
        else stopThinkingTimer(a);
      }, 500);
    }
    a.reasoningRaw += text;
    a.reasoningBody.textContent = a.reasoningRaw;
    paintReasoningMeta(a);
  }

  // 思考结束：把正在闪烁的「正在思考」收成静态摘要（工具开始 / 开始输出正文 / 本轮结束都会调用）
  function finishThinking(a) {
    if (!a || !a.reasoning || !a.reasoning.classList.contains('thinking')) return;
    stopThinkingTimer(a);
    a.reasoning.classList.remove('thinking');
    a.reasoning.classList.add('done');
    if (a.reasoningLabel) a.reasoningLabel.textContent = '思考过程';
    paintReasoningMeta(a);
  }

  // ── 任务过程折叠：本轮工具调用与中间叙述收进「执行过程」，完成后自动折叠，只突出最终汇报与产物 ──
  function updateProcessMeta(proc, runningText) {
    if (!proc) return;
    var label = proc.waiting === 'ask' ? '⏸ 等待您的选择'
      : proc.waiting === 'gate' ? '⏸ 等待确认'
      : (runningText || '执行中');
    var parts = [label, proc.toolCount + ' 步'];
    if (running) {
      var base = proc.startedAt || runStartedAt || Date.now();
      parts.push(fmtClock(Date.now() - base));
    }
    if (proc.failCount > 0) parts.push(proc.failCount + ' 步失败');
    proc.meta.textContent = parts.join(' · ');
  }

  function startRunTimer() {
    stopRunTimer();
    runTimer = setInterval(function () {
      if (running && currentProcess) updateProcessMeta(currentProcess, '执行中');
    }, 1000);
  }

  function stopRunTimer() {
    if (runTimer) { clearInterval(runTimer); runTimer = null; }
  }

  function ensureProcess() {
    if (currentProcess) return currentProcess;
    hideEmpty();
    var before = Array.prototype.slice.call(messagesEl.children);
    var wrap = document.createElement('div');
    wrap.className = 'run-process';
    var details = document.createElement('details');
    details.className = 'process running';
    details.open = true;
    var summary = document.createElement('summary');
    summary.className = 'process-summary';
    var title = document.createElement('span');
    title.className = 'process-title';
    title.textContent = '执行过程';
    var meta = document.createElement('span');
    meta.className = 'process-meta';
    meta.textContent = '执行中 · 0 步';
    summary.appendChild(title);
    summary.appendChild(meta);
    var body = document.createElement('div');
    body.className = 'process-body';
    details.appendChild(summary);
    details.appendChild(body);
    wrap.appendChild(details);
    messagesEl.appendChild(wrap);
    // 把本轮开始后已经写出的中间叙述气泡搬进过程区（最终回答在 run_end 时再移出来）
    if (runStartChildIndex >= 0) {
      for (var i = runStartChildIndex; i < before.length; i++) {
        var k = before[i];
        if (!k || k === wrap || !k.parentNode) continue;
        if (k.classList && k.classList.contains('msg') && k.classList.contains('assistant')) {
          body.appendChild(k);
        }
      }
    }
    currentProcess = {
      wrap: wrap, details: details, meta: meta, body: body,
      toolCount: 0, failCount: 0, startedAt: runStartedAt || Date.now(), waiting: null
    };
    updateProcessMeta(currentProcess, '执行中');
    return currentProcess;
  }

  function beginRun() {
    finishThinking(currentAssistant);
    currentProcess = null;
    currentAssistant = null;
    currentChangeset = null;
    runStartChildIndex = messagesEl.children.length;
    runStartedAt = Date.now();
    startRunTimer();
  }

  function endRun(ev) {
    var proc = currentProcess;
    currentProcess = null;
    currentChangeset = null;
    runStartChildIndex = -1;
    stopRunTimer();
    settleToolCards();
    var ms = (ev && Number(ev.elapsedMs)) || (runStartedAt ? Date.now() - runStartedAt : 0);
    var dur = fmtDuration(ms);
    var fail = proc && proc.failCount > 0 ? ' · ' + proc.failCount + ' 步失败' : '';
    var waitingKind = proc && proc.waiting ? proc.waiting : null;
    if (proc) {
      // 最终回答从过程区搬回消息流：过程折叠在摘要（上面），回答与产物留在外面
      if (currentAssistant && currentAssistant.wrap && currentAssistant.wrap.parentNode === proc.body) {
        messagesEl.appendChild(currentAssistant.wrap);
      }
      if (proc.toolCount === 0) {
        var kids = Array.prototype.slice.call(proc.body.children);
        kids.forEach(function (k) { if (k.parentNode) messagesEl.insertBefore(k, proc.wrap); });
        if (proc.wrap.parentNode) proc.wrap.parentNode.removeChild(proc.wrap);
      } else {
        proc.details.classList.remove('running');
        proc.details.classList.toggle('done', !waitingKind);
        proc.details.open = false;
        var head = waitingKind === 'ask' ? '⏸ 等待您的选择'
          : waitingKind === 'gate' ? '⏸ 等待确认'
          : '已完成';
        proc.meta.textContent = head + ' · ' + proc.toolCount + ' 步 · ' + dur + fail;
      }
    }
    // 回合统计：本轮用时 / 步数 / 结束时间，放在最终回答下方
    var stats = document.createElement('div');
    stats.className = 'turn-stats' + (waitingKind ? ' waiting' : '');
    var parts = ['⏱ 用时 ' + dur];
    if (proc && proc.toolCount > 0) parts.push(proc.toolCount + ' 步' + fail);
    parts.push(fmtHHMM() + (waitingKind === 'ask' ? ' 暂停 · 等待您的选择' : waitingKind === 'gate' ? ' 暂停 · 等待确认' : ' 完成'));
    stats.textContent = parts.join(' · ');
    messagesEl.appendChild(stats);
    scrollBottom();
  }

  function stopToolTimer(t) {
    if (t && t.timer) { clearInterval(t.timer); t.timer = null; }
  }

  function paintToolRunning(t) {
    if (!t || !t.running) return;
    var secs = Math.floor((Date.now() - t.startedAt) / 1000) * 1000;
    t.status.textContent = '执行中 · 已用时 ' + fmtDuration(secs);
  }

  function addToolCard(callId, name, brief, argsPreview) {
    hideEmpty();
    var proc = ensureProcess();
    var card = document.createElement('div');
    card.className = 'card tool running';
    var head = document.createElement('div');
    head.className = 'card-head';
    var title = document.createElement('span');
    title.className = 'tool-title';
    title.textContent = '⚙ ' + (brief || name);
    var dots = document.createElement('span');
    dots.className = 'tool-dots';
    dots.innerHTML = '<i></i><i></i><i></i>';
    var status = document.createElement('span');
    status.className = 'status';
    status.textContent = '执行中 · 已用时 0 秒';
    head.appendChild(title);
    head.appendChild(dots);
    head.appendChild(status);
    card.appendChild(head);
    var details = document.createElement('details');
    var summary = document.createElement('summary');
    summary.textContent = '参数';
    var body = document.createElement('div');
    body.className = 'card-body';
    body.textContent = argsPreview || '{}';
    details.appendChild(summary);
    details.appendChild(body);
    card.appendChild(details);
    proc.body.appendChild(card);
    proc.toolCount++;
    updateProcessMeta(proc, '执行中');
    var t = { card: card, status: status, details: details, proc: proc, startedAt: Date.now(), running: true, timer: null };
    t.timer = setInterval(function () {
      if (t.running) paintToolRunning(t);
      else stopToolTimer(t);
    }, 500);
    toolCards[callId] = t;
    finishThinking(currentAssistant);
    currentAssistant = null;
    scrollBottom();
  }

  function finishToolCard(callId, ok, summary) {
    var t = toolCards[callId];
    if (!t) return;
    stopToolTimer(t);
    t.running = false;
    var ms = t.startedAt ? (Date.now() - t.startedAt) : 0;
    t.card.classList.remove('running');
    t.card.classList.add(ok ? 'done' : 'fail');
    t.status.textContent = (ok ? '✓ ' : '✗ ') + (summary || (ok ? '完成' : '失败')) + ' · ' + fmtShortDuration(ms);
    t.status.className = 'status ' + (ok ? 'ok' : 'fail');
    if (!ok && t.proc && !t.failedCounted) {
      t.failedCounted = true;
      t.proc.failCount++;
      updateProcessMeta(t.proc, '执行中');
    }
    scrollBottom();
  }

  // 本轮结束 / 被停止时，把还没收到 tool_done 的卡片收掉，避免计时器和流光一直挂着
  function settleToolCards() {
    Object.keys(toolCards).forEach(function (id) {
      var t = toolCards[id];
      if (!t || !t.running) return;
      stopToolTimer(t);
      t.running = false;
      t.card.classList.remove('running');
      t.card.classList.add('done');
      t.status.textContent = '已停止';
      t.status.className = 'status';
    });
  }

  // 改动卡片压缩：同一次任务里连续多次改动合并成一行（默认只显示「本轮改动 · N 步 · M 项 · 页码」），
  // 点开才看每次改了哪些页；回退按钮只作为兜底放在这一行右侧。
  function addChangeSet(ev) {
    hideEmpty();
    var items = ev.items || [];
    var pending = ev.status === 'pending';
    var canMerge = !pending && currentChangeset &&
      currentChangeset.card === messagesEl.lastElementChild &&
      currentChangeset.card.parentNode === messagesEl;
    var group = canMerge ? currentChangeset : null;
    if (!group) {
      var card = document.createElement('div');
      card.className = 'card changeset compact' + (pending ? ' pending open' : '');
      var head = document.createElement('div');
      head.className = 'cs-head';
      var caret = document.createElement('span');
      caret.className = 'cs-caret';
      caret.textContent = '▸';
      var title = document.createElement('span');
      title.className = 'cs-title';
      var meta = document.createElement('span');
      meta.className = 'cs-meta';
      head.appendChild(caret);
      head.appendChild(title);
      head.appendChild(meta);
      var body = document.createElement('div');
      body.className = 'cs-body';
      card.appendChild(head);
      card.appendChild(body);
      group = {
        card: card, head: head, title: title, meta: meta, body: body,
        btn: null, count: 0, itemCount: 0, pages: [], pending: pending,
        firstCheckpointId: ev.checkpointId || '', canRevert: !!(ev.canRevert && ev.checkpointId)
      };
      if (group.canRevert) {
        var btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'cs-revert';
        btn.textContent = '↺ 回退本轮';
        btn.title = '回退本轮的全部改动（兜底用）';
        btn.onclick = function (e) {
          if (e && e.stopPropagation) e.stopPropagation();
          if (btn.disabled) return;
          post({ type: 'revert', checkpointId: group.firstCheckpointId || ev.checkpointId });
          btn.disabled = true;
          btn.textContent = '已请求回退';
        };
        head.appendChild(btn);
        group.btn = btn;
      }
      head.onclick = function (e) {
        if (e.target && e.target.closest && e.target.closest('.cs-revert')) return;
        card.classList.toggle('open');
      };
      messagesEl.appendChild(card);
      currentChangeset = pending ? null : group;
    }
    group.count++;
    group.itemCount += items.length;
    var step = document.createElement('div');
    step.className = 'cs-step';
    var stepTitle = document.createElement('div');
    stepTitle.className = 'cs-step-title';
    stepTitle.textContent = (ev.source === 'polish' ? '自动打磨' : (pending ? '待确认改动' : '第 ' + group.count + ' 次改动')) +
      (items.length > 0 ? ' · ' + items.length + ' 项' : '');
    step.appendChild(stepTitle);
    items.forEach(function (it) {
      var row = document.createElement('div');
      row.className = 'cs-item ' + (it.kind || 'change');
      var prefix = it.kind === 'add' ? '+ ' : it.kind === 'remove' ? '− ' : '';
      row.textContent = prefix + (it.summary || it.pageTitle || '');
      step.appendChild(row);
      if (it.pageTitle && group.pages.indexOf(it.pageTitle) < 0) group.pages.push(it.pageTitle);
    });
    group.body.appendChild(step);
    group.title.textContent = pending ? '待确认改动'
      : (group.count === 1 && ev.source === 'polish' ? '自动打磨结果' : '本轮改动');
    var parts = [];
    if (pending) parts.push('待确认');
    if (group.count > 1) parts.push(group.count + ' 步');
    if (group.itemCount > 0) parts.push(group.itemCount + ' 项');
    if (group.pages.length > 0) parts.push(group.pages.length > 2 ? ('共 ' + group.pages.length + ' 页') : group.pages.join('、'));
    group.meta.textContent = parts.join(' · ');
    scrollBottom();
    finishThinking(currentAssistant);
    currentAssistant = null;
  }

  // ── 需要用户决定：提问 / 确认卡与底部等待条（任务暂停，必须由用户选择才会继续）──
  function briefText(s, max) {
    var t = String(s || '').replace(/\s+/g, ' ').trim();
    return t.length > max ? t.slice(0, max) + '…' : t;
  }

  function refreshWaitingBar() {
    if (!waitingBar) return;
    var pending = messagesEl.querySelectorAll('.card.ask.waiting, .card.gate.waiting');
    if (!pending.length) {
      var nearBottom = messagesEl.scrollHeight - messagesEl.scrollTop - messagesEl.clientHeight < 120;
      waitingBar.hidden = true;
      waitingTargetEl = null;
      if (nearBottom) messagesEl.scrollTop = messagesEl.scrollHeight;
      return;
    }
    var last = pending[pending.length - 1];
    waitingTargetEl = last;
    var isGate = last.classList.contains('gate');
    waitingBar.hidden = false;
    waitingBar.classList.toggle('warn', isGate);
    if (waitingText) {
      waitingText.textContent = '任务已暂停，' + (isGate ? '等待您确认：' : '等待您的选择：') + (last.dataset.brief || '');
    }
    if (waitingJump) waitingJump.textContent = isGate ? '前往确认' : '前往选择';
    // 等待条出现会压缩消息区高度，等布局稳定后把决策卡滚到完整可见，避免被底部区域挡住
    revealWaitingCard();
  }

  function resolveCard(card, label) {
    if (!card) return;
    var doneLabel = label || '已处理';
    card.classList.remove('waiting');
    card.classList.add('resolved', 'collapsed');
    Array.prototype.forEach.call(card.querySelectorAll('button'), function (b) { b.disabled = true; });
    var badge = card.querySelector('.decision-badge');
    if (badge) badge.textContent = '✓ ' + doneLabel;
    var line = card.querySelector('.decision-collapsed');
    if (!line) {
      line = document.createElement('div');
      line.className = 'decision-collapsed';
      card.appendChild(line);
    }
    line.innerHTML = '';
    var mark = document.createElement('span');
    mark.className = 'dc-mark';
    mark.textContent = '✓';
    line.appendChild(mark);
    var headText = '';
    var gt = card.querySelector('.gate-title');
    if (gt) headText = String(gt.textContent || '').trim();
    if (!headText) {
      var aq = card.querySelector('.ask-question');
      if (aq) headText = briefText(aq.textContent || '', 42);
    }
    if (!headText) headText = card.classList.contains('gate') ? '需要确认' : '需要您决定';
    var title = document.createElement('span');
    title.className = 'dc-title';
    title.textContent = headText;
    title.title = headText;
    line.appendChild(title);
    var pick = document.createElement('span');
    pick.className = 'dc-pick' + (/拒绝|取消|失败/.test(doneLabel) ? ' deny' : '');
    pick.textContent = '· ' + doneLabel;
    pick.title = doneLabel;
    line.appendChild(pick);
    var bodyEl = card.querySelector('.card-body');
    card.title = headText + ' · ' + doneLabel + (bodyEl ? '\n' + String(bodyEl.textContent || '') : '');
    if (waitingTargetEl === card) waitingTargetEl = null;
    refreshWaitingBar();
  }

  function resolvePendingDecisions(label) {
    var pending = messagesEl.querySelectorAll('.card.ask.waiting, .card.gate.waiting');
    Array.prototype.forEach.call(pending, function (c) { resolveCard(c, label || '已回复'); });
  }

  function addGate(ev) {
    hideEmpty();
    // 共享运行时会把 gate_pending 多播给所有面板；同面板重复收到同一 permitId 不重复建卡
    if (ev.permitId) {
      var exist = messagesEl.querySelectorAll('.card.gate');
      for (var i = 0; i < exist.length; i++) {
        if (exist[i].dataset.permitId === ev.permitId) return;
      }
    }
    var card = document.createElement('div');
    card.className = 'card gate waiting';
    card.dataset.permitId = ev.permitId;
    card.dataset.brief = briefText('需要确认：' + (ev.action || ev.tool), 48);
    var head = document.createElement('div');
    head.className = 'card-head';
    var title = document.createElement('span');
    title.className = 'gate-title';
    title.textContent = '需要确认：' + (ev.action || ev.tool);
    head.appendChild(title);
    var badge = document.createElement('span');
    badge.className = 'decision-badge';
    badge.textContent = '⏸ 等待您确认 · 任务已暂停';
    head.appendChild(badge);
    card.appendChild(head);
    var body = document.createElement('div');
    body.className = 'card-body';
    body.textContent = (ev.summary || '') + (ev.risk ? '\n' + ev.risk : '');
    card.appendChild(body);
    var actions = document.createElement('div');
    actions.className = 'actions';
    var defs = [
      { act: 'allow', label: '允许本次', cls: 'primary' },
      { act: 'always', label: '本会话总是允许', cls: '' },
      { act: 'trust', label: '以后信任', cls: '' },
      { act: 'deny', label: '拒绝', cls: 'danger' },
    ];
    defs.forEach(function (d) {
      var b = document.createElement('button');
      b.type = 'button';
      b.textContent = d.label;
      b.className = d.cls;
      b.onclick = function () {
        resolveCard(card, '已选择：' + d.label);
        post({ type: 'permit', permitId: ev.permitId, action: d.act });
      };
      actions.appendChild(b);
    });
    card.appendChild(actions);
    if (currentProcess) {
      currentProcess.waiting = 'gate';
      updateProcessMeta(currentProcess, '执行中');
    }
    messagesEl.appendChild(card);
    scrollBottom();
    stopThinkingTimer(currentAssistant);
    currentAssistant = null;
    refreshWaitingBar();
  }

  function addAsk(ev) {
    hideEmpty();
    var card = document.createElement('div');
    card.className = 'card ask waiting';
    card.dataset.brief = briefText(ev.question || '', 48);
    var head = document.createElement('div');
    head.className = 'card-head';
    var badge = document.createElement('span');
    badge.className = 'decision-badge';
    badge.textContent = '⏸ 需要您决定 · 任务已暂停';
    head.appendChild(badge);
    card.appendChild(head);
    var body = document.createElement('div');
    body.className = 'card-body ask-question';
    body.textContent = ev.question || '';
    card.appendChild(body);
    var opts = (ev.options || []).filter(function (x) { return !!x; });
    if (opts.length > 0) {
      var actions = document.createElement('div');
      actions.className = 'actions';
      opts.forEach(function (text, idx) {
        var b = document.createElement('button');
        b.type = 'button';
        b.textContent = text;
        b.title = '点击选择并继续任务';
        if (idx === 0) b.className = 'primary';
        b.onclick = function () {
          resolveCard(card, '已选择：' + text);
          // 若模型还在收尾（running），等本轮结束再自动发出选择，避免点击被忽略
          if (running) queuedReply = text;
          else sendText(text);
        };
        actions.appendChild(b);
      });
      card.appendChild(actions);
    }
    if (currentProcess) {
      currentProcess.waiting = 'ask';
      updateProcessMeta(currentProcess, '执行中');
    }
    messagesEl.appendChild(card);
    scrollBottom();
    stopThinkingTimer(currentAssistant);
    currentAssistant = null;
    refreshWaitingBar();
  }

  function closeGate(permitId, decision) {
    var cards = messagesEl.querySelectorAll('.card.gate');
    var label = decision === 'deny' ? '已拒绝' : decision === 'always' ? '本会话总是允许' : decision === 'trust' ? '以后信任' : '已允许';
    Array.prototype.forEach.call(cards, function (card) {
      if (card.dataset.permitId !== permitId) return;
      if (card.classList.contains('resolved')) return;
      resolveCard(card, label);
    });
    if (currentProcess && currentProcess.waiting === 'gate') {
      currentProcess.waiting = null;
      updateProcessMeta(currentProcess, '执行中');
    }
  }

  function taskCounts(tasks) {
    var done = 0, blocked = 0, doing = 0;
    (tasks || []).forEach(function (t) {
      if (t.status === 'done') done++;
      else if (t.status === 'blocked') blocked++;
      else if (t.status === 'doing') doing++;
    });
    return { done: done, blocked: blocked, doing: doing, total: (tasks || []).length };
  }

  // ── 任务清单卡片：显示多份课件 / 多步骤任务的进度（不随执行过程折叠）──
  function renderTaskCard(tasks) {
    currentTasks = Array.isArray(tasks) ? tasks.slice() : [];
    if (!tasks || !tasks.length) {
      if (taskCard && taskCard.parentNode) taskCard.parentNode.removeChild(taskCard);
      taskCard = null;
      renderTaskQuick();
      return;
    }
    hideEmpty();
    if (!taskCard) {
      taskCard = document.createElement('div');
      taskCard.className = 'card tasks';
    }
    var c = taskCounts(tasks);
    var pct = c.total ? Math.round((c.done / c.total) * 100) : 0;
    taskCard.className = 'card tasks' +
      (c.total > 0 && c.done === c.total ? ' all-done' : '') +
      (c.blocked ? ' has-blocked' : '') +
      (c.doing ? ' has-doing' : '');
    taskCard.innerHTML = '';
    var head = document.createElement('div');
    head.className = 'card-head task-head';
    var titleWrap = document.createElement('span');
    titleWrap.className = 'task-head-title';
    var hIc = document.createElement('span');
    hIc.className = 'task-head-ic';
    hIc.textContent = '◈';
    var title = document.createElement('span');
    title.textContent = '任务清单';
    titleWrap.appendChild(hIc);
    titleWrap.appendChild(title);
    var meta = document.createElement('span');
    meta.className = 'task-meta-pill' + (c.total > 0 && c.done === c.total ? ' all-done' : '');
    meta.textContent = c.done + ' / ' + c.total + (c.blocked ? ' · ' + c.blocked + ' 受阻' : '');
    head.appendChild(titleWrap);
    head.appendChild(meta);
    taskCard.appendChild(head);
    var progRow = document.createElement('div');
    progRow.className = 'task-progress-row';
    var prog = document.createElement('div');
    prog.className = 'task-progress';
    var bar = document.createElement('div');
    bar.className = 'task-progress-bar';
    bar.style.width = pct + '%';
    prog.appendChild(bar);
    var pctEl = document.createElement('span');
    pctEl.className = 'task-progress-pct';
    pctEl.textContent = pct + '%';
    progRow.appendChild(prog);
    progRow.appendChild(pctEl);
    taskCard.appendChild(progRow);
    var list = document.createElement('div');
    list.className = 'task-list';
    tasks.forEach(function (t) {
      var row = document.createElement('div');
      var stKey = TASK_STATUS[t.status] ? t.status : 'todo';
      row.className = 'task-item ' + stKey;
      var ic = document.createElement('span');
      ic.className = 'task-ic';
      ic.textContent = TASK_STATUS[stKey].icon;
      ic.title = TASK_STATUS[stKey].label;
      var tx = document.createElement('div');
      tx.className = 'task-tx';
      var nm = document.createElement('div');
      nm.className = 'task-title';
      nm.textContent = t.title || '';
      tx.appendChild(nm);
      if (t.note) {
        var nt = document.createElement('div');
        nt.className = 'task-note';
        nt.textContent = t.note;
        tx.appendChild(nt);
      }
      row.appendChild(ic);
      row.appendChild(tx);
      list.appendChild(row);
    });
    taskCard.appendChild(list);
    if (currentProcess && currentProcess.wrap && currentProcess.wrap.parentNode === messagesEl) {
      messagesEl.insertBefore(taskCard, currentProcess.wrap);
    } else {
      messagesEl.appendChild(taskCard);
    }
    renderTaskQuick();
    scrollBottom();
  }

  // ── 右上角任务进度快捷按钮（悬停显示完成情况，鼠标移入弹层不消失）──
  function renderTaskQuick() {
    if (!taskQuickBtn) return;
    var c = taskCounts(currentTasks);
    var allDone = c.total > 0 && c.done === c.total;
    taskQuickBtn.classList.toggle('has-tasks', c.total > 0);
    taskQuickBtn.classList.toggle('all-done', allDone);
    taskQuickBtn.classList.toggle('has-blocked', c.blocked > 0);
    taskQuickBtn.classList.toggle('idle', c.total === 0);
    taskQuickBtn.classList.toggle('running', running && c.total > 0 && !allDone);
    if (taskQuickCount) {
      taskQuickCount.hidden = c.total === 0;
      taskQuickCount.textContent = c.done + '/' + c.total;
    }
    if (taskQuickPop) {
      taskQuickPop.className = 'top-pop task-quick-pop' +
        (allDone ? ' all-done' : '') + (c.blocked ? ' has-blocked' : '');
    }
    if (taskQuickTitle) {
      taskQuickTitle.textContent = c.total === 0 ? '暂无任务清单'
        : c.blocked ? '有受阻任务'
        : allDone ? '任务已全部完成'
        : c.doing ? '任务执行中' : '等待开始';
    }
    if (taskQuickFrac) taskQuickFrac.textContent = c.total === 0 ? '—' : (c.done + ' / ' + c.total);
    if (taskQuickBar) taskQuickBar.style.width = (c.total ? Math.round(c.done / c.total * 100) : 0) + '%';
    if (taskQuickList) {
      taskQuickList.innerHTML = '';
      if (!c.total) {
        var empty = document.createElement('div');
        empty.className = 'tq-empty';
        empty.textContent = '发起多步骤任务后，这里会实时显示每项任务的完成情况。';
        taskQuickList.appendChild(empty);
      } else {
        currentTasks.forEach(function (t) {
          var stKey = TASK_STATUS[t.status] ? t.status : 'todo';
          var row = document.createElement('div');
          row.className = 'tq-item ' + stKey;
          var ic = document.createElement('span');
          ic.className = 'tq-ic';
          ic.textContent = TASK_STATUS[stKey].icon;
          var tx = document.createElement('div');
          tx.className = 'tq-tx';
          var tt = document.createElement('div');
          tt.className = 'tq-tt';
          tt.textContent = t.title || '';
          tx.appendChild(tt);
          if (t.note) {
            var tn = document.createElement('div');
            tn.className = 'tq-tn';
            tn.textContent = t.note;
            tx.appendChild(tn);
          }
          row.appendChild(ic);
          row.appendChild(tx);
          taskQuickList.appendChild(row);
        });
      }
    }
    if (taskQuickJump) taskQuickJump.hidden = !taskCard || !taskCard.parentNode;
  }

  // 通用悬停弹层：鼠标停留 280ms 才收起，移进弹层立刻恢复；点击触发按钮可固定/取消固定
  function setupHoverPopover(wrap, trigger, pop, opts) {
    if (!wrap || !trigger || !pop) return null;
    opts = opts || {};
    var closeTimer = null;
    var pinned = false;
    function cancel() { if (closeTimer) { clearTimeout(closeTimer); closeTimer = null; } }
    function show() {
      cancel();
      wrap.classList.add('open');
      if (opts.onShow) { try { opts.onShow(); } catch (e) { /* ignore */ } }
    }
    function hide() {
      cancel();
      pinned = false;
      wrap.classList.remove('open');
      wrap.classList.remove('pinned');
    }
    function scheduleHide() {
      cancel();
      if (pinned) return;
      closeTimer = setTimeout(function () {
        if (!pinned) wrap.classList.remove('open');
      }, 280);
    }
    wrap.addEventListener('pointerenter', show);
    wrap.addEventListener('pointerleave', scheduleHide);
    pop.addEventListener('pointerenter', show);
    trigger.addEventListener('click', function (e) {
      e.preventDefault();
      e.stopPropagation();
      if (pinned) hide();
      else { pinned = true; wrap.classList.add('pinned'); show(); }
    });
    document.addEventListener('click', function (e) {
      if (wrap.classList.contains('open') && !wrap.contains(e.target)) hide();
    });
    return { show: show, hide: hide, isOpen: function () { return wrap.classList.contains('open'); } };
  }

  if (waitingJump) {
    waitingJump.addEventListener('click', function () {
      var target = waitingTargetEl;
      if (!target) return;
      target.scrollIntoView({ behavior: 'smooth', block: 'center' });
      target.classList.add('flash');
      setTimeout(function () { target.classList.remove('flash'); }, 1500);
    });
  }

  // ── 产物（只展示关键产物：课件 / 讲评 / 讲题；单行紧凑，点击查看）──
  var ARTIFACT_KINDS = {
    deck: '课件',
    review: '讲评',
    lecture: '讲题'
  };
  function addArtifact(ev) {
    var kind = String(ev.kind || '');
    var path = String(ev.path || '');
    var key = kind + '|' + path;
    if (artifactSeen[key]) return;
    artifactSeen[key] = true;
    var card = document.createElement('button');
    card.type = 'button';
    card.className = 'card artifact';
    card.title = '点击查看：' + path;
    var head = document.createElement('span');
    head.className = 'artifact-kind';
    head.textContent = ARTIFACT_KINDS[kind] || '产物';
    card.appendChild(head);
    var body = document.createElement('span');
    body.className = 'card-body';
    body.textContent = ev.title || '';
    card.appendChild(body);
    var pathEl = document.createElement('span');
    pathEl.className = 'path';
    pathEl.textContent = path;
    card.appendChild(pathEl);
    var open = document.createElement('span');
    open.className = 'artifact-open';
    open.textContent = '查看 ›';
    card.appendChild(open);
    card.addEventListener('click', function () {
      post({ type: 'open_artifact', path: path, kind: kind });
    });
    messagesEl.appendChild(card);
    scrollBottom();
  }

  // ── 对话管理与维护（抽屉：列表 / 搜索 / 新建 / 切换 / 改名 / 删除 / 清空 / 清理空对话）──
  function fmtSessionTime(iso) {
    if (!iso) return '';
    var d = new Date(iso);
    if (isNaN(d.getTime())) return '';
    var now = new Date();
    var diff = (now.getTime() - d.getTime()) / 1000;
    if (diff >= 0 && diff < 60) return '刚刚';
    if (diff >= 0 && diff < 3600) return Math.max(1, Math.floor(diff / 60)) + ' 分钟前';
    var hm = function (x) {
      var h = x.getHours(), m = x.getMinutes();
      return (h < 10 ? '0' : '') + h + ':' + (m < 10 ? '0' : '') + m;
    };
    if (d.toDateString() === now.toDateString()) return hm(d);
    var y = new Date(now.getTime() - 86400000);
    if (d.toDateString() === y.toDateString()) return '昨天 ' + hm(d);
    if (d.getFullYear() === now.getFullYear()) return (d.getMonth() + 1) + '月' + d.getDate() + '日';
    return d.getFullYear() + '/' + (d.getMonth() + 1) + '/' + d.getDate();
  }

  function resetFootConfirm() {
    footConfirm = '';
    if (footTimer) { clearTimeout(footTimer); footTimer = null; }
    clearSessionBtn.classList.remove('confirming');
    clearSessionBtn.textContent = '清空当前对话';
    cleanSessionsBtn.classList.remove('confirming');
    cleanSessionsBtn.textContent = '清理空对话';
  }

  function sessionGroupOf(s) {
    var key = s.groupKey || ('scope:' + String(s.scope || '').toLowerCase());
    var label = s.groupLabel ||
      (key === 'scope:global' ? '通用助手'
        : (key === 'scope:library' ? '课件库与工作台' : (sessionGroupLabel || '对话')));
    return { key: key, label: label };
  }

  function buildSessionItem(s, groupLabel) {
    var item = document.createElement('div');
    item.className = 'session-item' +
      (s.id === currentSessionId ? ' active' : '') +
      (confirmingDeleteId === s.id ? ' confirming' : '');
    item.dataset.id = s.id;
    var main = document.createElement('div');
    main.className = 'session-main';

    if (renamingId === s.id) {
      var input = document.createElement('input');
      input.className = 'session-title-input';
      input.type = 'text';
      input.value = s.title || '';
      input.maxLength = 60;
      var done = false;
      var commit = function (save) {
        if (done) return;
        done = true;
        var val = input.value.trim();
        renamingId = '';
        if (save && val && val !== (s.title || '')) {
          s.title = val;
          post({ type: 'rename_session', id: s.id, title: val });
        }
        renderSessions();
      };
      input.addEventListener('click', function (e) { e.stopPropagation(); });
      input.addEventListener('keydown', function (e) {
        if (e.key === 'Enter') { e.preventDefault(); e.stopPropagation(); commit(true); }
        else if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); commit(false); }
      });
      input.addEventListener('blur', function () { commit(true); });
      main.appendChild(input);
      setTimeout(function () { input.focus(); input.select(); }, 0);
    } else {
      var title = document.createElement('div');
      title.className = 'session-title';
      title.textContent = s.title || '新对话';
      title.title = s.title || '';
      var meta = document.createElement('div');
      meta.className = 'session-meta';
      if (s.status === 'error') {
        var er = document.createElement('span');
        er.className = 'err';
        er.textContent = '!';
        er.title = '上一轮出错';
        meta.appendChild(er);
      }
      var tm = document.createElement('span');
      tm.textContent = fmtSessionTime(s.updatedAt);
      meta.appendChild(tm);
      if (s.messageCount > 0) {
        var mc = document.createElement('span');
        mc.textContent = s.messageCount + ' 条消息';
        meta.appendChild(mc);
      }
      if (s.coursewareName && s.coursewareName !== groupLabel) {
        var cn = document.createElement('span');
        cn.className = 'session-course';
        cn.textContent = s.coursewareName;
        cn.title = '所属课件：' + s.coursewareName;
        meta.appendChild(cn);
      }
      main.appendChild(title);
      main.appendChild(meta);
    }
    item.appendChild(main);

    if (renamingId !== s.id) {
      var ops = document.createElement('div');
      ops.className = 'session-ops';
      var renameBtn = document.createElement('button');
      renameBtn.type = 'button';
      renameBtn.className = 'session-op';
      renameBtn.textContent = '改名';
      renameBtn.title = '重命名';
      renameBtn.addEventListener('click', function (e) {
        e.stopPropagation();
        if (running) { addNotice('请先等本轮完成或点停止，再重命名对话'); return; }
        confirmingDeleteId = '';
        renamingId = s.id;
        renderSessions();
      });
      var delBtn = document.createElement('button');
      delBtn.type = 'button';
      delBtn.className = 'session-op danger' + (confirmingDeleteId === s.id ? ' confirming' : '');
      delBtn.textContent = confirmingDeleteId === s.id ? '确认删除' : '删除';
      delBtn.title = confirmingDeleteId === s.id ? '再点一次确认删除' : '删除这个对话';
      delBtn.addEventListener('click', function (e) {
        e.stopPropagation();
        if (running) { addNotice('请先等本轮完成或点停止，再删除对话'); return; }
        var id = s.id;
        if (confirmingDeleteId === id) {
          confirmingDeleteId = '';
          post({ type: 'delete_session', id: id });
        } else {
          confirmingDeleteId = id;
          renderSessions();
          setTimeout(function () {
            if (confirmingDeleteId === id) { confirmingDeleteId = ''; renderSessions(); }
          }, 3000);
        }
      });
      ops.appendChild(renameBtn);
      ops.appendChild(delBtn);
      item.appendChild(ops);
    }

    item.addEventListener('click', function () {
      if (renamingId === s.id) return;
      if (s.id === currentSessionId) { closeDrawer(); return; }
      if (running) { addNotice('请先等本轮完成或点停止，再切换对话'); return; }
      confirmingDeleteId = '';
      post({ type: 'switch_session', id: s.id });
      closeDrawer();
    });
    return item;
  }

  function renderSessions() {
    if (!sessionList) return;
    sessionList.innerHTML = '';
    var q = sessionQuery.trim().toLowerCase();
    var filtered = sessions.filter(function (s) {
      if (!q) return true;
      var hay = [s.title || '', s.coursewareName || '', s.groupLabel || ''].join(' ').toLowerCase();
      return hay.indexOf(q) >= 0;
    });

    var head = document.createElement('div');
    head.className = 'session-group-title';
    var label = document.createElement('span');
    label.textContent = q ? '搜索结果' : '全部历史对话';
    var cnt = document.createElement('span');
    cnt.className = 'count';
    cnt.textContent = '（' + filtered.length + '）';
    head.appendChild(label);
    head.appendChild(cnt);
    sessionList.appendChild(head);

    if (filtered.length === 0) {
      var empty = document.createElement('div');
      empty.className = 'session-empty';
      empty.textContent = q ? '没有匹配的对话' : '还没有对话，点上方「新建对话」开始';
      sessionList.appendChild(empty);
      return;
    }

    // 自动分组：同一章节目录下的课件归为一组；当前会话所在组置顶，其余按最近更新时间
    var order = [];
    var map = {};
    filtered.forEach(function (s) {
      var g = sessionGroupOf(s);
      if (!map[g.key]) { map[g.key] = { key: g.key, label: g.label, items: [] }; order.push(map[g.key]); }
      map[g.key].items.push(s);
    });
    var curKey = '';
    for (var i = 0; i < order.length; i++) {
      if (order[i].items.some(function (x) { return x.id === currentSessionId; })) { curKey = order[i].key; break; }
    }
    if (curKey) {
      order.sort(function (a, b) {
        if (a.key === curKey) return -1;
        if (b.key === curKey) return 1;
        return 0;
      });
    }
    var flat = [];
    order.forEach(function (g) { flat = flat.concat(g.items); });
    var shown = flat.slice(0, sessionLimit);

    order.forEach(function (grp) {
      var items = grp.items.filter(function (s) { return shown.indexOf(s) >= 0; });
      if (items.length === 0) return;
      var isCurrentGroup = grp.key === curKey;
      var collapsed = !q && !isCurrentGroup && !!collapsedGroups[grp.key];

      var gh = document.createElement('div');
      gh.className = 'session-group-head' + (isCurrentGroup ? ' current' : '') + (collapsed ? ' collapsed' : '');
      gh.title = isCurrentGroup ? grp.label : '点击展开 / 折叠该组';
      var arrow = document.createElement('span');
      arrow.className = 'arrow';
      arrow.textContent = collapsed ? '▸' : '▾';
      var gl = document.createElement('span');
      gl.className = 'label';
      gl.textContent = grp.label;
      var gc = document.createElement('span');
      gc.className = 'count';
      gc.textContent = '（' + grp.items.length + '）';
      gh.appendChild(arrow);
      gh.appendChild(gl);
      gh.appendChild(gc);
      if (isCurrentGroup) {
        var badge = document.createElement('span');
        badge.className = 'current-badge';
        badge.textContent = '当前';
        gh.appendChild(badge);
      } else {
        gh.addEventListener('click', function () {
          collapsedGroups[grp.key] = !collapsedGroups[grp.key];
          renderSessions();
        });
      }
      sessionList.appendChild(gh);
      if (collapsed) return;
      items.forEach(function (s) { sessionList.appendChild(buildSessionItem(s, grp.label)); });
    });

    if (filtered.length > shown.length) {
      var more = document.createElement('button');
      more.type = 'button';
      more.className = 'session-more';
      more.textContent = '加载更多（还有 ' + (filtered.length - shown.length) + ' 个）';
      more.onclick = function () { sessionLimit += 20; renderSessions(); };
      sessionList.appendChild(more);
    }
  }

  function openDrawer() {
    if (!sessionDrawer) return;
    sessionDrawer.hidden = false;
    if (sessionSearch) sessionSearch.value = sessionQuery;
    post({ type: 'list_sessions' });
    renderSessions();
  }

  function closeDrawer() {
    if (!sessionDrawer) return;
    sessionDrawer.hidden = true;
    renamingId = '';
    confirmingDeleteId = '';
    resetFootConfirm();
  }

  function requestNewSession() {
    if (running) { addNotice('请先等本轮完成或点停止，再新建对话'); return; }
    resetFootConfirm();
    confirmingDeleteId = '';
    post({ type: 'new_session' });
    closeDrawer();
  }

  // ── 图片输入：选择 / 粘贴 / 拖入 → data URL 交给宿主落盘，待发送预览由宿主回传 ──
  function renderPendingAttachments() {
    if (!pendingAttachmentsEl) return;
    pendingAttachmentsEl.innerHTML = '';
    if (!pendingAttachments.length) {
      pendingAttachmentsEl.hidden = true;
      return;
    }
    pendingAttachmentsEl.hidden = false;
    pendingAttachments.forEach(function (a) {
      var item = document.createElement('div');
      item.className = 'pending-item';
      item.title = a.name || '图片';
      if (a.thumb) {
        var img = document.createElement('img');
        img.src = a.thumb;
        img.alt = a.name || '图片';
        item.appendChild(img);
      } else {
        var ph = document.createElement('span');
        ph.className = 'pending-name';
        ph.textContent = a.name || '图片';
        item.appendChild(ph);
      }
      var rm = document.createElement('button');
      rm.type = 'button';
      rm.className = 'pending-remove';
      rm.title = '移除图片';
      rm.textContent = '×';
      rm.addEventListener('click', function (e) {
        e.stopPropagation();
        if (running) return;
        post({ type: 'remove_attachment', id: a.id });
      });
      item.appendChild(rm);
      pendingAttachmentsEl.appendChild(item);
    });
  }

  function attachFiles(files) {
    if (running) { addNotice('请先等本轮完成或点停止，再添加图片'); return; }
    var list = Array.prototype.slice.call(files || []).filter(function (f) {
      return f && ((f.type && /^image\//i.test(f.type)) || /\.(png|jpe?g|gif|bmp)$/i.test(f.name || ''));
    });
    if (!list.length) { addNotice('只支持图片文件（PNG / JPG / GIF / BMP）'); return; }
    var room = 4 - pendingAttachments.length;
    if (room <= 0) { addNotice('一次最多添加 4 张图片'); return; }
    if (list.length > room) {
      addNotice('一次最多添加 4 张图片，已取前 ' + room + ' 张');
      list = list.slice(0, room);
    }
    list.forEach(function (file) {
      if (file.size > 8 * 1024 * 1024) {
        addNotice('图片「' + (file.name || '图片') + '」超过 8MB，已跳过');
        return;
      }
      var reader = new FileReader();
      reader.onload = function () {
        post({ type: 'attach_image', name: file.name || '粘贴图片.png', dataUrl: String(reader.result || '') });
      };
      reader.onerror = function () { addNotice('读取图片失败：' + (file.name || '图片')); };
      reader.readAsDataURL(file);
    });
  }

  function applyTheme(vars) {
    if (!vars) return;
    var root = document.documentElement;
    Object.keys(vars).forEach(function (k) {
      root.style.setProperty('--' + k, vars[k]);
    });
    // 给原生控件（滚动条 / 选区等）一个与主题一致的 color-scheme
    var bg = vars.bg || vars['bg'] || '';
    var m = /^#([0-9a-f]{6})$/i.exec(bg);
    if (m) {
      var n = parseInt(m[1], 16);
      var r = (n >> 16) & 255, g = (n >> 8) & 255, b = n & 255;
      var lum = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255;
      root.style.colorScheme = lum > 0.55 ? 'light' : 'dark';
    }
  }

  function modelTitle(m) {
    return (m && (m.name || m.label || m.model)) || '选择模型';
  }

  function modelCtx(m) {
    return (m && m.context) || {};
  }

  // 模型与上下文设置面板：当前模型信息（本地/云端、真实模型名、上下文来源与上限）+ 模型列表 + 上下文长度设置
  function renderModelMenu() {
    if (!modelMenu) return;
    modelMenu.innerHTML = '';
    var cur = models[currentModelIndex] || null;

    var head = document.createElement('div');
    head.className = 'model-panel-head';
    var ht = document.createElement('span');
    ht.className = 'model-panel-title';
    ht.textContent = '模型与上下文设置';
    var rf = document.createElement('button');
    rf.type = 'button';
    rf.className = 'model-panel-link';
    rf.textContent = '重新探测';
    rf.title = '重新从网关探测模型目录与上下文长度';
    rf.onclick = function (e) { e.stopPropagation(); post({ type: 'refresh_model_context' }); };
    head.appendChild(ht);
    head.appendChild(rf);
    modelMenu.appendChild(head);

    // 云端大模型便捷入口：不用绕到小考线里配置，在模型菜单里直接添加/管理
    var allLocal = models.length === 0 || models.every(function (m) { return !!m.local; });
    var manage = document.createElement('button');
    manage.type = 'button';
    manage.className = 'model-manage-btn';
    manage.textContent = allLocal
      ? '＋ 添加云端大模型（DeepSeek / 通义 / Kimi…）'
      : '＋ 添加 / 管理云端模型…';
    manage.title = '添加或管理云端大模型（服务地址、模型名、API Key）；保存后即可在下方选择使用';
    manage.onclick = function (e) {
      e.stopPropagation();
      closeModelMenu();
      post({ type: 'open_model_manager' });
    };
    modelMenu.appendChild(manage);

    if (cur) {
      var cx = modelCtx(cur);
      var manual = Number(cx.manual) || 0;
      var detected = !!cx.detected;
      var box = document.createElement('div');
      box.className = 'model-current';
      var nm = document.createElement('div');
      nm.className = 'model-current-name';
      nm.textContent = modelTitle(cur);
      var md = document.createElement('div');
      md.className = 'model-current-id';
      md.textContent = (cur.model || '—') + (cur.baseUrl ? ' · ' + cur.baseUrl : '');
      var badges = document.createElement('div');
      badges.className = 'model-badges';
      var bLocal = document.createElement('span');
      bLocal.className = 'model-badge' + (cur.local ? ' accent' : '');
      bLocal.textContent = cur.local ? '本地模型' : '云端模型';
      var bCtx = document.createElement('span');
      bCtx.className = 'model-badge' + (manual <= 0 && !detected ? ' warn' : '');
      var ctxLabel = manual > 0 ? '手动' : (detected ? '自动探测' : '未探测');
      bCtx.textContent = '上下文 ' + fmtTokens(Number(cx.limit) || 0) + ' · ' + ctxLabel;
      badges.appendChild(bLocal);
      badges.appendChild(bCtx);
      box.appendChild(nm);
      box.appendChild(md);
      box.appendChild(badges);
      if (manual <= 0 && !detected) {
        var warn = document.createElement('div');
        warn.className = 'model-warn';
        warn.textContent = '未探测到上下文长度：请手动选择，否则到 80% 不会自动压缩（会按默认 1M 估算，可能超过模型上限）。';
        box.appendChild(warn);
      }
      modelMenu.appendChild(box);
    }

    var secList = document.createElement('div');
    secList.className = 'model-panel-sec';
    secList.textContent = '选择模型';
    modelMenu.appendChild(secList);

    models.forEach(function (m, i) {
      var item = document.createElement('button');
      item.type = 'button';
      item.className = 'model-item' + (i === currentModelIndex ? ' active' : '');
      item.title = modelTitle(m) + (m.model ? '（' + m.model + '）' : '');
      var check = document.createElement('span');
      check.className = 'check';
      check.textContent = i === currentModelIndex ? '✓' : '';
      var main = document.createElement('span');
      main.className = 'model-item-main';
      var nm2 = document.createElement('span');
      nm2.className = 'model-item-name';
      nm2.textContent = modelTitle(m);
      var sub = document.createElement('span');
      sub.className = 'model-item-sub';
      var cx2 = modelCtx(m);
      var parts = [];
      if (m.model) parts.push(m.model);
      if (Number(cx2.limit) > 0) {
        var tag = Number(cx2.manual) > 0 ? '手动' : (cx2.detected ? '自动' : '待探测');
        parts.push(fmtTokens(cx2.limit) + ' · ' + tag);
      }
      sub.textContent = parts.join(' · ');
      main.appendChild(nm2);
      main.appendChild(sub);
      item.appendChild(check);
      item.appendChild(main);
      item.onclick = function (e) {
        e.stopPropagation();
        if (i === currentModelIndex) return;
        currentModelIndex = i;
        modelLabel.textContent = modelTitle(m);
        post({ type: 'pick_model', index: i });
        renderModelMenu();
      };
      modelMenu.appendChild(item);
    });

    if (cur) {
      var cx3 = modelCtx(cur);
      var manual3 = Number(cx3.manual) || 0;
      var secCtx = document.createElement('div');
      secCtx.className = 'model-panel-sec';
      secCtx.textContent = '上下文长度（当前模型）';
      modelMenu.appendChild(secCtx);

      var presets = [
        [0, '自动探测' + (cx3.detected && cx3.auto ? '（' + fmtTokens(cx3.auto) + '）' : '（未探测到）')],
        [32768, '32K'], [65536, '64K'], [131072, '128K'], [262144, '256K'],
        [524288, '512K'], [1048576, '1M']
      ];
      var selVal = 'custom';
      if (manual3 <= 0) selVal = '0';
      else if (presets.some(function (p) { return p[0] === manual3; })) selVal = String(manual3);

      var row = document.createElement('div');
      row.className = 'model-context-row';
      var lb = document.createElement('label');
      lb.textContent = '上限';
      var sel = document.createElement('select');
      presets.forEach(function (p) {
        var o = document.createElement('option');
        o.value = String(p[0]);
        o.textContent = p[1];
        if (selVal === o.value) o.selected = true;
        sel.appendChild(o);
      });
      var oc = document.createElement('option');
      oc.value = 'custom';
      oc.textContent = '自定义…';
      if (selVal === 'custom') oc.selected = true;
      sel.appendChild(oc);
      row.appendChild(lb);
      row.appendChild(sel);
      modelMenu.appendChild(row);

      var customRow = document.createElement('div');
      customRow.className = 'model-context-custom';
      customRow.hidden = selVal !== 'custom';
      var inp = document.createElement('input');
      inp.type = 'number';
      inp.min = '4096';
      inp.max = '4000000';
      inp.step = '1024';
      inp.placeholder = '输入 token 数，例如 512000';
      inp.value = manual3 > 0 ? String(manual3) : '';
      var applyBtn = document.createElement('button');
      applyBtn.type = 'button';
      applyBtn.textContent = '应用';
      function applyCustom() {
        var v = parseInt(inp.value, 10);
        if (!v || v < 4096 || v > 4000000) { inp.focus(); return; }
        post({ type: 'set_model_context', baseUrl: cur.baseUrl, model: cur.model, tokens: v });
      }
      applyBtn.onclick = function (e) { e.stopPropagation(); applyCustom(); };
      inp.onkeydown = function (e) {
        if (e.key === 'Enter') { e.preventDefault(); e.stopPropagation(); applyCustom(); }
      };
      customRow.appendChild(inp);
      customRow.appendChild(applyBtn);
      modelMenu.appendChild(customRow);

      sel.onchange = function (e) {
        e.stopPropagation();
        if (sel.value === 'custom') { customRow.hidden = false; inp.focus(); return; }
        customRow.hidden = true;
        post({ type: 'set_model_context', baseUrl: cur.baseUrl, model: cur.model, tokens: parseInt(sel.value, 10) || 0 });
      };

      var hint = document.createElement('div');
      hint.className = 'model-context-hint';
      hint.textContent = '达到上限的 80% 时 Nova 会自动把早期对话压缩成摘要（保留最近约 15% 原文）；上下文设置不准确会导致自动压缩太晚或太早。';
      modelMenu.appendChild(hint);
    }
  }

  function openModelMenu() {
    renderModelMenu();
    modelMenu.hidden = false;
    modelBtn.classList.add('open');
  }

  function closeModelMenu() {
    modelMenu.hidden = true;
    modelBtn.classList.remove('open');
  }

  function fmtTokens(n) {
    n = Math.max(0, Number(n) || 0);
    if (n >= 1000000) return (n / 1000000).toFixed(2).replace(/\.?0+$/, '') + 'M';
    if (n >= 1000) return Math.round(n / 1000) + 'K';
    return String(n);
  }

  function updateContextUsage(u) {
    if (!u) return;
    var used = Math.max(0, Number(u.usedTokens) || 0);
    var max = Math.max(1, Number(u.maxTokens) || 1000000);
    var pct = Math.max(0, Math.min(100, Math.round(used * 100 / max)));
    var pctText = pct + '%';
    ctxPct.textContent = pctText;
    ctxPopValue.textContent = pctText + ' of ' + fmtTokens(max);
    var manual = Number(u.manual) || 0;
    var detected = !!u.detected;
    if (ctxPopMeta) {
      var meta;
      if (manual > 0) meta = '上限来源：手动设置' + (u.autoTokens ? '（自动探测为 ' + fmtTokens(u.autoTokens) + '）' : '');
      else if (detected) meta = '上限来源：自动探测' + (u.source && u.source !== 'manual' && u.source !== 'default' ? '（' + u.source + '）' : '');
      else meta = '未探测到上下文长度：请点模型菜单手动设置';
      ctxPopMeta.textContent = meta;
      ctxPopMeta.className = 'ctx-pop-meta' + ((manual <= 0 && !detected) ? ' warn' : '');
    }
    ctxRingFg.style.strokeDashoffset = String(CTX_RING_CIRC * (1 - pct / 100));
    ctxRingFg.style.stroke = pct >= 80 ? 'var(--danger)' : pct >= 60 ? 'var(--warn)' : 'var(--accent)';
    if (ctxBtn) ctxBtn.title = pct >= 80
      ? '上下文已接近上限（达到 80% 会自动压缩）'
      : '上下文使用率';
  }

  function updateState(state) {
    if (!state) return;
    if (state.running === true && !running) setRunning(true);
    var ctx = state.context || {};
    var title = ctx.title || '';
    var scope = ctx.scope || '';
    var prefix = scope === 'global' ? '当前网页：'
      : scope === 'teach' ? '教学：'
      : scope === 'workbench' ? '工作台：'
      : (scope === 'library' ? '课件库：' : '当前课件：');
    var fallback = scope === 'global' ? 'Nova 浏览器助手' : (scope === 'teach' ? 'Nova 教学助手' : 'Nova 课件助手');
    ctxTitle.textContent = title ? (prefix + title) : fallback;
    ctxTitle.title = ctx.path || '';
    readOnlyMode = !!state.readOnlyMode;
    if (readOnlyMode) {
      ctxTitle.textContent = '[只读] ' + ctxTitle.textContent;
      ctxTitle.title = (ctx.path ? ctx.path + '\n' : '') +
        '上网形态下 AI 只做问答 / 总结 / 翻译；点顶栏「教学」（或按 Ctrl+Shift+E）进入教学形态后可生成 / 修改课件';
    }
    if (inputEl) inputEl.setAttribute('placeholder', readOnlyMode ? roPlaceholder : defaultPlaceholder);
    if (emptyHint && emptyHint.parentNode) emptyHint.textContent = emptyHintText();
    if (state.contextUsage) updateContextUsage(state.contextUsage);
    if (Array.isArray(state.models)) {
      models = state.models;
      if (typeof state.modelIndex === 'number' && state.modelIndex >= 0 && state.modelIndex < models.length) {
        currentModelIndex = state.modelIndex;
      } else if (currentModelIndex >= models.length) {
        currentModelIndex = 0;
      }
      modelLabel.textContent = modelTitle(models[currentModelIndex]);
      var curM = models[currentModelIndex];
      var tip = modelTitle(curM);
      if (curM) {
        if (curM.model) tip += '（' + curM.model + '）';
        var cxu = modelCtx(curM);
        if (Number(cxu.limit) > 0) {
          tip += ' · 上下文 ' + fmtTokens(cxu.limit) +
            (Number(cxu.manual) > 0 ? '（手动）' : (cxu.detected ? '（自动）' : '（未探测）'));
        }
      }
      modelBtn.title = tip;
      renderModelMenu();
    }
    if (state.theme) applyTheme(state.theme);
    if (typeof state.webSearch === 'boolean') {
      webSearchOn = state.webSearch;
      updateWebSearchButton();
    }
    if (Array.isArray(state.dirs)) {
      authorizedDirs = state.dirs;
      if (approvalMenu && !approvalMenu.hidden) renderApprovalMenu();
    }
    if (state.approval) {
      approval.mode = state.approval.mode || 'auto';
      approval.askDelete = state.approval.askDelete !== false;
      approval.askConflict = state.approval.askConflict !== false;
      approval.askCloud = state.approval.askCloud !== false;
      approval.askRawFile = state.approval.askRawFile !== false;
      approval.askRename = state.approval.askRename === true;
      approval.concurrency = Number(state.approval.concurrency) || 4;
      updateApprovalButton();
      if (approvalMenu && !approvalMenu.hidden) renderApprovalMenu();
    }
  }

  // ── 联网搜索开关（输入框下方，默认关闭）与拍照二维码卡片（右下角）──
  function updateWebSearchButton() {
    if (!webSearchBtn) return;
    webSearchBtn.classList.toggle('on', webSearchOn);
    if (webSearchState) webSearchState.textContent = webSearchOn ? '开' : '关';
    webSearchBtn.title = webSearchOn
      ? '联网搜索已开启：助手可用 DeepSeek 搜索网页资料（点一下关闭）'
      : '联网搜索（默认关闭）：开启后助手可用 DeepSeek 搜索网页资料，再由当前模型整理';
  }

  function showPhotoQr(data) {
    if (!photoQrCard) return;
    if (data.open === false) { closePhotoQr(); return; }
    photoQrOpen = true;
    photoSessionOn = true;
    photoQrCard.hidden = false;
    if (cameraBtn) {
      cameraBtn.classList.add('active');
      cameraBtn.title = '拍照（已连接，点击显示/隐藏二维码）';
    }
    var qrWrap = photoQrImg ? photoQrImg.parentElement : null;
    if (data.img && photoQrImg) {
      photoQrImg.src = data.img;
      if (qrWrap) qrWrap.style.display = 'inline-block';
    } else if (data.img === '' && qrWrap) {
      qrWrap.style.display = 'none';
    } else if (!data.img && data.hint && qrWrap && !photoQrImg.getAttribute('src')) {
      qrWrap.style.display = 'none';
    }
    if (data.hint && photoQrHint) photoQrHint.textContent = data.hint;
    if (data.url && photoQrImg) photoQrImg.title = data.url;
    var n = Number(data.count) || 0;
    if (photoQrStatus) photoQrStatus.textContent = n > 0
      ? '已收到 ' + n + ' 张，已加入输入框；可以继续拍'
      : '等待手机拍照…';
  }

  // 收起二维码：只是隐藏卡片，拍照 / 打字连接保持，再点「拍照」即可重新显示
  function hidePhotoQr() {
    photoQrOpen = false;
    if (photoQrCard) photoQrCard.hidden = true;
    if (cameraBtn) cameraBtn.classList.toggle('active', photoSessionOn);
  }

  // 真正结束会话（面板关闭 / 后端通知断开）
  function closePhotoQr() {
    photoQrOpen = false;
    photoSessionOn = false;
    if (photoQrCard) photoQrCard.hidden = true;
    if (cameraBtn) {
      cameraBtn.classList.remove('active');
      cameraBtn.title = '拍照：手机扫码拍照，自动加到输入框';
    }
  }

  // 手机扫码页「打字发给助手」：把文字填进当前输入框（替换选区 / 追加到光标处）
  function insertIntoInput(text) {
    if (!inputEl || !text) return;
    var cur = inputEl.value || '';
    var start = typeof inputEl.selectionStart === 'number' ? inputEl.selectionStart : cur.length;
    var end = typeof inputEl.selectionEnd === 'number' ? inputEl.selectionEnd : cur.length;
    inputEl.value = cur.slice(0, start) + text + cur.slice(end);
    var pos = start + text.length;
    try { inputEl.selectionStart = inputEl.selectionEnd = pos; } catch (e) { /* ignore */ }
    try { inputEl.focus(); } catch (e) { /* ignore */ }
    if (running) addNotice('手机发来的文字已填入输入框；本轮结束后再发送');
  }

  // ── 审批方式（对标 Trae）：手动审批 / 自动审批 / 完全访问 / 自定义，放在输入框左下角 ──
  function updateApprovalButton() {
    if (!approvalLabel) return;
    var meta = APPROVAL_META[approval.mode] || APPROVAL_META.auto;
    approvalLabel.textContent = meta.label;
    if (approvalBtn) approvalBtn.title = '审批方式：' + meta.label + ' · ' + meta.desc;
  }

  function renderApprovalMenu() {
    if (!approvalMenu) return;
    approvalMenu.innerHTML = '';
    var title = document.createElement('div');
    title.className = 'approval-title';
    title.textContent = '如何批准 Agent 的操作？';
    approvalMenu.appendChild(title);
    ['manual', 'auto', 'full', 'custom'].forEach(function (m) {
      var meta = APPROVAL_META[m];
      var item = document.createElement('button');
      item.type = 'button';
      item.className = 'approval-item' + (approval.mode === m ? ' active' : '');
      var icon = document.createElement('span');
      icon.className = 'approval-icon';
      icon.textContent = meta.icon;
      var main = document.createElement('span');
      main.className = 'approval-main';
      var lb = document.createElement('span');
      lb.className = 'approval-item-label';
      lb.textContent = meta.label;
      var ds = document.createElement('span');
      ds.className = 'approval-item-desc';
      ds.textContent = meta.desc;
      main.appendChild(lb);
      main.appendChild(ds);
      var check = document.createElement('span');
      check.className = 'check';
      check.textContent = approval.mode === m ? '✓' : '';
      item.appendChild(icon);
      item.appendChild(main);
      item.appendChild(check);
      item.onclick = function (e) {
        e.stopPropagation();
        approval.mode = m;
        post({ type: 'set_approval', mode: m });
        updateApprovalButton();
        if (m === 'custom') renderApprovalMenu();
        else { approvalMenu.hidden = true; if (approvalBtn) approvalBtn.classList.remove('open'); }
      };
      approvalMenu.appendChild(item);
    });
    if (approval.mode === 'custom') {
      var box = document.createElement('div');
      box.className = 'approval-custom';
      var rows = [
        ['askDelete', '删除页面 / 课件'],
        ['askConflict', '覆盖老师编辑'],
        ['askCloud', '向云端发送课件内容'],
        ['askRawFile', '直接改写课件库文件'],
        ['askRename', '重命名课件']
      ];
      rows.forEach(function (r) {
        var label = document.createElement('label');
        label.className = 'approval-check';
        var cb = document.createElement('input');
        cb.type = 'checkbox';
        cb.checked = !!approval[r[0]];
        cb.onchange = function () {
          approval[r[0]] = cb.checked;
          var flags = {};
          rows.forEach(function (x) { flags[x[0]] = !!approval[x[0]]; });
          post({ type: 'set_approval', mode: 'custom', flags: flags });
        };
        var sp = document.createElement('span');
        sp.textContent = r[1];
        label.appendChild(cb);
        label.appendChild(sp);
        box.appendChild(label);
      });
      approvalMenu.appendChild(box);
    }
    var conc = document.createElement('div');
    conc.className = 'approval-concurrency';
    var cs = document.createElement('span');
    cs.textContent = '并发数（识图 / 只读工具）';
    var sel = document.createElement('select');
    [1, 2, 3, 4, 6, 8].forEach(function (n) {
      var o = document.createElement('option');
      o.value = String(n);
      o.textContent = String(n);
      if (n === approval.concurrency) o.selected = true;
      sel.appendChild(o);
    });
    sel.onchange = function () {
      approval.concurrency = parseInt(sel.value, 10) || 4;
      post({ type: 'set_approval', concurrency: approval.concurrency });
    };
    conc.appendChild(cs);
    conc.appendChild(sel);
    approvalMenu.appendChild(conc);

    // ── 工作目录（授权给课件助手读取的资料目录）──
    var dirsBox = document.createElement('div');
    dirsBox.className = 'approval-dirs';
    var dirsHead = document.createElement('div');
    dirsHead.className = 'approval-dirs-head';
    var dirsCap = document.createElement('span');
    dirsCap.textContent = '工作目录';
    var dirsTip = document.createElement('span');
    dirsTip.className = 'approval-dirs-tip';
    dirsTip.textContent = '默认只读，可勾选可写';
    dirsHead.appendChild(dirsCap);
    dirsHead.appendChild(dirsTip);
    dirsBox.appendChild(dirsHead);
    if (!authorizedDirs.length) {
      var empty = document.createElement('div');
      empty.className = 'approval-dirs-empty';
      empty.textContent = '还没有授权目录。添加后，助手可直接读取其中的资料（.docx 自动抽正文）。';
      dirsBox.appendChild(empty);
    }
    authorizedDirs.forEach(function (d) {
      var path = d.path || '';
      var row = document.createElement('div');
      row.className = 'approval-dir' + (d.exists === false ? ' missing' : '');
      var info = document.createElement('div');
      info.className = 'approval-dir-info';
      var lb = document.createElement('div');
      lb.className = 'approval-dir-label';
      lb.textContent = (d.label || '目录') + (d.exists === false ? '（不存在）' : '');
      lb.title = path;
      var pt = document.createElement('div');
      pt.className = 'approval-dir-path';
      pt.textContent = path;
      pt.title = path;
      info.appendChild(lb);
      info.appendChild(pt);
      row.appendChild(info);
      var rw = document.createElement('label');
      rw.className = 'approval-dir-writable';
      rw.title = '勾选后助手可写入该目录（仍需你确认）';
      var cb = document.createElement('input');
      cb.type = 'checkbox';
      cb.checked = !!d.writable;
      cb.onchange = function (e) {
        e.stopPropagation();
        d.writable = cb.checked;
        post({ type: 'set_authorized_dir_writable', path: path, writable: cb.checked });
      };
      var rwt = document.createElement('span');
      rwt.textContent = '可写';
      rw.appendChild(cb);
      rw.appendChild(rwt);
      row.appendChild(rw);
      var del = document.createElement('button');
      del.type = 'button';
      del.className = 'approval-dir-remove';
      del.title = '移除这个目录';
      del.textContent = '×';
      del.onclick = function (e) {
        e.stopPropagation();
        post({ type: 'remove_authorized_dir', path: path });
      };
      row.appendChild(del);
      dirsBox.appendChild(row);
    });
    var addDir = document.createElement('button');
    addDir.type = 'button';
    addDir.className = 'approval-dir-add';
    addDir.textContent = '＋ 添加工作目录…';
    addDir.onclick = function (e) {
      e.stopPropagation();
      post({ type: 'add_authorized_dir' });
    };
    dirsBox.appendChild(addDir);
    approvalMenu.appendChild(dirsBox);
  }

  function openApprovalMenu() {
    if (!approvalMenu) return;
    renderApprovalMenu();
    approvalMenu.hidden = false;
    if (approvalBtn) approvalBtn.classList.add('open');
  }

  function closeApprovalMenu() {
    if (!approvalMenu) return;
    approvalMenu.hidden = true;
    if (approvalBtn) approvalBtn.classList.remove('open');
  }

  // 会话历史恢复（跨窗口 / 重新打开时）：只回放用户输入与助手最终回答
  function loadHistory(msg) {
    if (running) return;
    messagesEl.innerHTML = '';
    emptyHint = null;
    toolCards = {};
    artifactSeen = {};
    stopThinkingTimer(currentAssistant);
    currentAssistant = null;
    currentChangeset = null;
    currentProcess = null;
    taskCard = null;
    currentTasks = [];
    renderTaskQuick();
    runStartChildIndex = -1;
    stopRunTimer();
    if (waitingBar) waitingBar.hidden = true;
    waitingTargetEl = null;
    queuedReply = '';
    if (msg && Array.isArray(msg.tasks) && msg.tasks.length) renderTaskCard(msg.tasks);
    var list = (msg && msg.messages) || [];
    var count = 0;
    list.forEach(function (m) {
      if (!m) return;
      var hasAtt = m.attachments && m.attachments.length > 0;
      if (!m.content && !hasAtt) return;
      if (m.role === 'user') { addUser(m.content, m.attachments, m.createdAt); count++; }
      else if (m.role === 'assistant') { addBubble('assistant', renderText(m.content)); count++; }
    });
    if (count === 0) showEmptyHint();
    scrollBottom();
  }

  function handleEvent(ev) {
    if (!ev || !ev.type) return;
    switch (ev.type) {
      case 'run_start':
        setRunning(true);
        beginRun();
        break;
      case 'delta':
        appendDelta(ev.text || '');
        break;
      case 'discard_delta':
        discardAssistant();
        break;
      case 'reasoning_delta':
        appendReasoning(ev.text || '');
        break;
      case 'tool_start':
        addToolCard(ev.callId, ev.name, ev.brief, ev.argsPreview);
        break;
      case 'tool_done':
        finishToolCard(ev.callId, !!ev.ok, ev.summary);
        break;
      case 'changeset':
        addChangeSet(ev);
        break;
      case 'gate_pending':
        addGate(ev);
        break;
      case 'gate_done':
        closeGate(ev.permitId, ev.decision);
        break;
      case 'ask':
        addAsk(ev);
        break;
      case 'artifact':
        addArtifact(ev);
        break;
      case 'task_update':
        renderTaskCard(ev.tasks || []);
        break;
      case 'user_replied':
        resolvePendingDecisions('已回复');
        break;
      case 'context_compressed':
        addNotice('🧠 上下文接近上限，已自动压缩：' + (Number(ev.removed) || 0) + ' 条早期对话整理为摘要（约 '
          + (Number(ev.summaryChars) || 0) + ' 字），任务继续执行…');
        break;
      case 'error':
        finishThinking(currentAssistant);
        addError(ev.message || '发生错误');
        currentAssistant = null;
        break;
      case 'run_end':
        finishThinking(currentAssistant);
        setRunning(false);
        endRun(ev);
        currentAssistant = null;
        if (messagesEl.children.length === 0) showEmptyHint();
        if (queuedReply) {
          var reply = queuedReply;
          queuedReply = '';
          setTimeout(function () { sendText(reply); }, 0);
        }
        break;
      default:
        break;
    }
  }

  window.chrome && window.chrome.webview && window.chrome.webview.addEventListener('message', function (e) {
    var data = e.data;
    if (typeof data === 'string') {
      try { data = JSON.parse(data); } catch (err) { return; }
    }
    if (!data || !data.kind) return;
    if (data.kind === 'event') {
      handleEvent(data.event);
    } else if (data.kind === 'state') {
      updateState(data);
    } else if (data.kind === 'theme') {
      applyTheme(data.vars);
    } else if (data.kind === 'notice') {
      addNotice(data.text || '');
    } else if (data.kind === 'history') {
      loadHistory(data);
    } else if (data.kind === 'sessions') {
      sessions = Array.isArray(data.sessions) ? data.sessions : [];
      currentSessionId = data.currentId || '';
      sessionGroupLabel = data.groupLabel || '对话';
      renderSessions();
    } else if (data.kind === 'pending_attachments') {
      pendingAttachments = Array.isArray(data.attachments) ? data.attachments : [];
      renderPendingAttachments();
    } else if (data.kind === 'photo_qr') {
      showPhotoQr(data);
    } else if (data.kind === 'insert_text') {
      insertIntoInput(data.text || '');
    } else if (data.kind === 'focus') {
      focusFromNotice(data.target || '');
    }
  });

  function sendText(text) {
    var t = (text == null ? inputEl.value : text).trim();
    if (running) return;
    if (!t && pendingAttachments.length === 0) return;
    resolvePendingDecisions(t ? '已回复：' + briefText(t, 40) : '已回复');
    var atts = pendingAttachments.slice();
    addUser(t || '（图片）', atts);
    setRunning(true);
    stopThinkingTimer(currentAssistant);
    currentAssistant = null;
    pendingAttachments = [];
    renderPendingAttachments();
    post({ type: 'send', text: t });
    if (text == null) inputEl.value = '';
  }

  sendBtn.addEventListener('click', function () {
    if (running) { post({ type: 'stop' }); return; }
    sendText(null);
  });
  inputEl.addEventListener('keydown', function (e) {
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
      e.preventDefault();
      sendText(null);
    }
  });
  inputEl.addEventListener('paste', function (e) {
    var cd = e.clipboardData;
    if (!cd) return;
    var files = [];
    if (cd.items) {
      for (var i = 0; i < cd.items.length; i++) {
        var it = cd.items[i];
        if (it && it.kind === 'file' && /^image\//i.test(it.type || '')) {
          var f = it.getAsFile();
          if (f) files.push(f);
        }
      }
    }
    if (files.length) {
      e.preventDefault();
      attachFiles(files);
    }
  });
  if (webSearchBtn) webSearchBtn.addEventListener('click', function () {
    webSearchOn = !webSearchOn;
    updateWebSearchButton();
    post({ type: 'set_web_search', on: webSearchOn });
  });
  if (cameraBtn) cameraBtn.addEventListener('click', function () {
    if (photoQrOpen) {
      post({ type: 'hide_camera' });
      hidePhotoQr();
    } else {
      post({ type: 'start_camera' });
    }
  });
  if (photoQrClose) photoQrClose.addEventListener('click', function () {
    post({ type: 'hide_camera' });
    hidePhotoQr();
  });
  if (attachBtn && imageInput) {
    attachBtn.addEventListener('click', function () {
      if (running) { addNotice('请先等本轮完成或点停止，再添加图片'); return; }
      imageInput.click();
    });
    imageInput.addEventListener('change', function () {
      if (imageInput.files && imageInput.files.length) attachFiles(imageInput.files);
      imageInput.value = '';
    });
  }
  updateWebSearchButton();
  if (composerBox) {
    composerBox.addEventListener('dragover', function (e) {
      if (e.dataTransfer && e.dataTransfer.types &&
          Array.prototype.indexOf.call(e.dataTransfer.types, 'Files') >= 0) {
        e.preventDefault();
        composerBox.classList.add('dragover');
      }
    });
    composerBox.addEventListener('dragleave', function (e) {
      if (!composerBox.contains(e.relatedTarget)) composerBox.classList.remove('dragover');
    });
    composerBox.addEventListener('drop', function (e) {
      if (!e.dataTransfer || !e.dataTransfer.files || !e.dataTransfer.files.length) return;
      e.preventDefault();
      e.stopPropagation();
      composerBox.classList.remove('dragover');
      attachFiles(e.dataTransfer.files);
    });
  }
  document.addEventListener('dragover', function (e) {
    if (e.dataTransfer && e.dataTransfer.types &&
        Array.prototype.indexOf.call(e.dataTransfer.types, 'Files') >= 0) e.preventDefault();
  });
  document.addEventListener('drop', function (e) {
    if (!e.dataTransfer || !e.dataTransfer.files || !e.dataTransfer.files.length) return;
    e.preventDefault();
    if (composerBox) composerBox.classList.remove('dragover');
    attachFiles(e.dataTransfer.files);
  });
  // ── 助手宽度预设菜单（一体机触屏不方便拖分隔条时用）──
  function closeWidthMenu() {
    if (panelWidthMenu) panelWidthMenu.hidden = true;
    if (panelWidthBtn) panelWidthBtn.classList.remove('open');
  }
  function markWidthPreset(action) {
    if (!panelWidthMenu) return;
    Array.prototype.forEach.call(panelWidthMenu.querySelectorAll('.wm-item'), function (b) {
      b.classList.toggle('active', action !== 'collapse' && b.dataset.w === action);
    });
  }
  try {
    var savedWidthPreset = localStorage.getItem('nova.chat.widthPreset') || '';
    if (savedWidthPreset) markWidthPreset(savedWidthPreset);
  } catch (e) { /* localStorage 不可用忽略 */ }
  if (panelWidthBtn && panelWidthMenu) {
    panelWidthBtn.addEventListener('click', function (e) {
      e.stopPropagation();
      var open = panelWidthMenu.hidden;
      panelWidthMenu.hidden = !open;
      panelWidthBtn.classList.toggle('open', open);
    });
    panelWidthMenu.addEventListener('click', function (e) {
      e.stopPropagation();
      var item = e.target && e.target.closest ? e.target.closest('.wm-item') : null;
      if (!item) return;
      var action = item.dataset.w || '';
      if (action) {
        post({ type: 'agent_width', action: action });
        if (action !== 'collapse') {
          markWidthPreset(action);
          try { localStorage.setItem('nova.chat.widthPreset', action); } catch (err) { /* ignore */ }
        }
      }
      closeWidthMenu();
    });
  }
  modelBtn.addEventListener('click', function (e) {
    e.stopPropagation();
    if (modelMenu.hidden) openModelMenu(); else closeModelMenu();
  });
  if (approvalBtn) approvalBtn.addEventListener('click', function (e) {
    e.stopPropagation();
    if (approvalMenu && approvalMenu.hidden) openApprovalMenu(); else closeApprovalMenu();
  });
  document.addEventListener('click', function (e) {
    if (!modelPicker.contains(e.target)) closeModelMenu();
    if (approvalPicker && !approvalPicker.contains(e.target)) closeApprovalMenu();
    if (panelWidthMenu && !panelWidthMenu.hidden && !panelWidthMenu.contains(e.target) && e.target !== panelWidthBtn) closeWidthMenu();
    var copyBtn = e.target && e.target.closest ? e.target.closest('.md-copy') : null;
    if (copyBtn) {
      var codeEl = copyBtn.parentNode ? copyBtn.parentNode.querySelector('pre code') : null;
      if (codeEl) {
        var txt = codeEl.textContent || '';
        try {
          if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(txt);
          } else {
            var ta = document.createElement('textarea');
            ta.value = txt;
            ta.style.position = 'fixed';
            ta.style.opacity = '0';
            document.body.appendChild(ta);
            ta.select();
            document.execCommand('copy');
            document.body.removeChild(ta);
          }
          copyBtn.textContent = '已复制';
          setTimeout(function () { copyBtn.textContent = '复制'; }, 1200);
        } catch (err) {
          copyBtn.textContent = '复制失败';
          setTimeout(function () { copyBtn.textContent = '复制'; }, 1200);
        }
      }
    }
  });
  // ── 文字缩放（Ctrl+滚轮 / Ctrl+ +−0）：只缩放正文文字，按钮、工具栏、卡片控件不跟着放大 ──
  var textScale = 1;
  try {
    var savedScale = parseFloat(localStorage.getItem('nova.chat.textScale') || '');
    if (savedScale >= 0.8 && savedScale <= 1.8) textScale = savedScale;
  } catch (e) { /* localStorage 不可用就用默认 */ }
  function applyTextScale() {
    document.documentElement.style.setProperty('--ts', textScale.toFixed(2));
  }
  function setTextScale(v) {
    textScale = Math.round(Math.max(0.8, Math.min(1.8, v)) * 100) / 100;
    applyTextScale();
    try { localStorage.setItem('nova.chat.textScale', String(textScale)); } catch (e) { /* ignore */ }
  }
  applyTextScale();
  window.addEventListener('wheel', function (e) {
    if (!e.ctrlKey || !e.deltaY) return;
    e.preventDefault();
    e.stopPropagation();
    setTextScale(textScale + (e.deltaY < 0 ? 0.05 : -0.05));
  }, { passive: false });

  var ctxHover = setupHoverPopover(ctxMeter, ctxBtn, ctxPop);
  var taskHover = setupHoverPopover(taskQuickWrap, taskQuickBtn, taskQuickPop, { onShow: renderTaskQuick });
  if (taskQuickJump) taskQuickJump.addEventListener('click', function (e) {
    e.stopPropagation();
    if (taskCard && taskCard.parentNode) {
      taskCard.scrollIntoView({ behavior: 'smooth', block: 'center' });
      taskCard.classList.add('flash');
      setTimeout(function () { taskCard && taskCard.classList.remove('flash'); }, 1500);
    }
    if (taskHover) taskHover.hide();
  });

  document.addEventListener('keydown', function (e) {
    if (e.ctrlKey && !e.altKey && !e.metaKey) {
      if (e.key === '=' || e.key === '+') { e.preventDefault(); setTextScale(textScale + 0.05); return; }
      if (e.key === '-') { e.preventDefault(); setTextScale(textScale - 0.05); return; }
      if (e.key === '0') { e.preventDefault(); setTextScale(1); return; }
    }
    if (e.key === 'Escape') {
      closeModelMenu();
      closeApprovalMenu();
      closeWidthMenu();
      if (ctxHover) ctxHover.hide();
      if (taskHover) taskHover.hide();
      if (sessionDrawer && !sessionDrawer.hidden) closeDrawer();
    }
  });
  if (historyBtn) historyBtn.addEventListener('click', function () {
    if (sessionDrawer && sessionDrawer.hidden) openDrawer(); else closeDrawer();
  });
  if (sessionCloseBtn) sessionCloseBtn.addEventListener('click', closeDrawer);
  if (newChatBtn) newChatBtn.addEventListener('click', requestNewSession);
  if (newSessionBtn) newSessionBtn.addEventListener('click', requestNewSession);
  if (sessionSearch) sessionSearch.addEventListener('input', function () {
    sessionQuery = sessionSearch.value || '';
    sessionLimit = 15;
    renderSessions();
  });
  if (clearSessionBtn) clearSessionBtn.addEventListener('click', function () {
    if (running) { addNotice('请先等本轮完成或点停止，再清空对话'); return; }
    if (footConfirm === 'clear') {
      resetFootConfirm();
      post({ type: 'clear_session' });
    } else {
      resetFootConfirm();
      footConfirm = 'clear';
      clearSessionBtn.classList.add('confirming');
      clearSessionBtn.textContent = '再点一次确认清空';
      footTimer = setTimeout(resetFootConfirm, 3000);
    }
  });
  if (cleanSessionsBtn) cleanSessionsBtn.addEventListener('click', function () {
    if (running) { addNotice('请先等本轮完成或点停止，再清理空对话'); return; }
    if (footConfirm === 'clean') {
      resetFootConfirm();
      post({ type: 'clean_empty_sessions' });
    } else {
      resetFootConfirm();
      footConfirm = 'clean';
      cleanSessionsBtn.classList.add('confirming');
      cleanSessionsBtn.textContent = '再点一次确认清理';
      footTimer = setTimeout(resetFootConfirm, 3000);
    }
  });
  ctxCompress.addEventListener('click', function (e) {
    e.stopPropagation();
    if (running) {
      addNotice('请先等本轮完成或点停止，再压缩上下文');
      return;
    }
    post({ type: 'compress' });
  });

  showEmptyHint();
  renderTaskQuick();
  post({ type: 'ready' });
})();
