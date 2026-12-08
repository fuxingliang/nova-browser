/*!
 * Nova 渲染器插件 · journey（线段图 / 行程图）  v2.1.1
 * 协议：renderers/v2
 * 数据契约：schema.json → definitions.slide.properties.journey
 *
 * 改动要点（v1.0.0 → v2.0.0，按 Trae《交版契约》25 条）
 *   [1] 改名 segment → journey（避开 geo.shapes[].type 的 segment）
 *   [2] beats 语义统一为「包含式」：第 k 拍显示所有 beat ≤ k 的元素
 *   [3][4][5] 字段边界全部硬校验，非法直接抛错进兜底，**绝不静默退化**
 *   [6] 去掉「色带只画一条」的隐式规则，改普通逐拍元素
 *   [7] 不再按 ctx.beat 过滤：**一次输出全部元素**，逐拍元素加 data-pbeat，显隐交给 Nova
 *   [8] 根节点不做定位/宽度假设；高度由内容自然决定
 *   [9] 颜色/字号全部走 Nova CSS 变量（亮暗两套的前提）
 *  [10] 公式写 \( … \) 交给 MathJax（用 foreignObject 承载，不用 tspan 手写斜体）
 *  [11] SVG id 一律 ctx.uid 前缀；ctx.uid 缺失直接抛错
 *  [12] 纯函数：禁随机数 / 时间戳 / DOM 查询 / 网络请求 / 内联事件
 *  [13] 动画 requestAnimationFrame + stop() + prefers-reduced-motion
 *  [14] 兜底带 data-renderer-error，异常不穿过插件边界
 */
(function (global) {
  "use strict";

  /* ══════════════════════════════════════════════════════════
     0. 常量
     ══════════════════════════════════════════════════════════ */
  var TYPE = "journey";
  var VERSION = "2.1.1";
  var PROTOCOL = "renderers/v2";

  var VB_W = 1100;              // viewBox 宽（坐标系，非实际像素）
  var VB_H = 204;               // viewBox 高（v2.1.0：点名 + 时间两行，压到最省）
  var AXIS_Y = 84;
  var Y_ARROW_TOP = 26;         // level 1（跨段上层）
  var Y_ARROW_LOW = 54;         // level 0（贴轴）
  var Y_BAND = 100;             // 高亮色带 level 0（贴轴）
  var Y_BAND_GAP = 13;          // 色带每级下沉量（嵌套段错层，否则长的盖住短的）
  var Y_NAME = 156;             // 点名（色带 level 1 底 122，名字顶 139，间隙 17）
  var Y_TIME = 186;             // 时间（点名下方一行，间隙 4；null = 该点不显示）
  var PAD_L = 70;
  var PAD_R = 1030;

  // 语义色 → Nova CSS 变量（[9] 禁止硬编码）
  var TONE_VAR = {
    unk: "var(--accent)",       // 未知量（x）
    hot: "var(--hot)",          // 已知量 / 关键点
    ok: "var(--ok)"             // 算出来了
  };
  var TONE_KEYS = Object.keys(TONE_VAR);

  var MIN_POINTS = 2;
  var MAX_POINTS = 6;

  /* ══════════════════════════════════════════════════════════
     1. 工具（纯函数）
     ══════════════════════════════════════════════════════════ */
  function esc(s) {
    return String(s == null ? "" : s).replace(/[&<>"]/g, function (c) {
      return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c];
    });
  }

  /** 估算标签宽度（viewBox 单位）。render 必须是纯函数，不能用 measureText。 */
  function estWidth(s) {
    var t = String(s == null ? "" : s);
    var w = 0;
    for (var i = 0; i < t.length; i++) {
      var code = t.charCodeAt(i);
      // CJK 全角 ≈ 26；ASCII ≈ 14；数学斜体区 ≈ 20
      if (code >= 0x4e00 && code <= 0x9fff) w += 26;
      else if (code >= 0x1d400 && code <= 0x1d7ff) w += 20;
      else w += 14;
    }
    return Math.max(28, w + 20);
  }

  function isPosNum(v) {
    return typeof v === "number" && isFinite(v) && v > 0;
  }

  /* ══════════════════════════════════════════════════════════
     2. 校验（[3][4][5] 硬边界，非法抛错，绝不静默）
     ══════════════════════════════════════════════════════════ */
  /**
   * 逐字段降级（v2.1.1）。
   *
   * <p>Nova 编辑器不做白名单校验，老师手滑写错一个 tone 就是常态。若拿 validate 一刀切，
   * 整张图会退化成错误块 —— 那是「白屏」的另一种写法。所以：**能降级的降级，只有
   * 结构不可用（点数不足）才走兜底块**。
   *
   * <table>
   *   <tr><th>非法输入</th><th>降级为</th></tr>
   *   <tr><td>tone 不认识</td><td>spans → hot / bands → ok / actors → unk</td></tr>
   *   <tr><td>level 越界</td><td>clamp 到 0（只有 1 才算错层）</td></tr>
   *   <tr><td>beat 非正整数</td><td>undefined（= 一直显示）</td></tr>
   *   <tr><td>from / to 越界或相等</td><td>跳过该条（其余照画）</td></tr>
   *   <tr><td>times 非数组 / 长度不符</td><td>按点数补齐 null</td></tr>
   *   <tr><td>focus 越界</td><td>0（无关键点）</td></tr>
   * </table>
   *
   * <p>纯函数：不修改入参，返回新对象。
   */
  function normalize(raw) {
    var d = raw || {};
    var pts = Array.isArray(d.points) ? d.points : [];
    var n = pts.length;

    /** 1..n 的整数，非法返回 0 */
    function idx(v) {
      var x = Number(v);
      return (isFinite(x) && x >= 1 && x <= n && x % 1 === 0) ? x : 0;
    }
    /** 白名单外回落默认色 */
    function tone(t, dft) { return TONE_VAR[t] ? t : dft; }
    /** 只有 1 才算错层 */
    function level(v) { return Number(v) === 1 ? 1 : 0; }
    /** ≥1 的整数，否则 undefined（= 一直显示） */
    function beat(v) {
      var x = Number(v);
      return (isFinite(x) && x >= 1 && x % 1 === 0) ? x : undefined;
    }
    /** 时间：null / "" / "null" 都算「不标」 */
    function time(v) {
      if (v == null) return null;
      var t = String(v).trim();
      return (t === "" || t.toLowerCase() === "null") ? null : t;
    }

    var out = {
      caption: (typeof d.caption === "string") ? d.caption : "",
      points: pts.map(function (p) { return (p == null) ? "" : String(p); }),
      lengths: Array.isArray(d.lengths) ? d.lengths.map(Number) : [],
      focus: idx(d.focus),
      times: [],
      timesBeat: beat(d.timesBeat),
      spans: [],
      bands: [],
      motion: null
    };

    // 时间按点数补齐：编辑器留空 = 该点不标
    var srcTimes = Array.isArray(d.times) ? d.times : [];
    for (var i = 0; i < n; i++) out.times.push(time(srcTimes[i]));

    (Array.isArray(d.spans) ? d.spans : []).forEach(function (sp) {
      if (!sp) return;
      var a = idx(sp.from), b = idx(sp.to);
      if (!a || !b || a === b) return;        // 越界/相等 → 丢掉这一条，不牵连整图
      out.spans.push({
        from: a, to: b,
        label: (sp.label == null) ? "" : String(sp.label),
        tone: tone(sp.tone, "hot"),
        level: level(sp.level),
        beat: beat(sp.beat)
      });
    });

    (Array.isArray(d.bands) ? d.bands : []).forEach(function (bd) {
      if (!bd) return;
      var a = idx(bd.from), b = idx(bd.to);
      if (!a || !b || a === b) return;
      out.bands.push({
        from: a, to: b,
        eq: (bd.eq == null) ? "" : String(bd.eq),
        note: (bd.note == null) ? "" : String(bd.note),
        tone: tone(bd.tone, "ok"),
        level: level(bd.level),
        beat: beat(bd.beat)
      });
    });

    if (d.motion && typeof d.motion === "object") {
      var m = { duration: Number(d.motion.duration) || 0, actors: [] };
      (Array.isArray(d.motion.actors) ? d.motion.actors : []).forEach(function (ac) {
        if (!ac) return;
        var a = idx(ac.from), b = idx(ac.to);
        if (!a || !b) return;
        m.actors.push({
          name: (ac.name == null) ? "" : String(ac.name),
          from: a, to: b,
          tone: tone(ac.tone, "unk"),
          offset: Number(ac.offset) || 0
        });
      });
      out.motion = m.actors.length ? m : null;
    }

    return out;
  }

  function validate(data) {
    var errs = [];
    if (!data || typeof data !== "object" || Array.isArray(data)) {
      return ["data 必须是对象"];
    }

    // ── points ──
    var pts = data.points;
    if (!Array.isArray(pts)) {
      errs.push("points 必须是数组");
      return errs;                       // 后面全靠 n，先退回
    }
    if (pts.length < MIN_POINTS || pts.length > MAX_POINTS) {
      errs.push("points 必须 " + MIN_POINTS + "~" + MAX_POINTS + " 个，实际 " + pts.length);
    }
    var n = pts.length;
    pts.forEach(function (p, i) {
      if (p !== null && typeof p !== "string") {
        errs.push("points[" + i + "] 必须是字符串或 null，实际 " + JSON.stringify(p));
      }
    });

    // ── lengths（必须 n-1 个正数；YAML 写成字符串要报错，不许退化成等分）──
    if (data.lengths != null) {
      if (!Array.isArray(data.lengths)) {
        errs.push("lengths 必须是数字数组，实际 " + JSON.stringify(data.lengths));
      } else if (data.lengths.length !== n - 1) {
        errs.push("lengths 必须 " + (n - 1) + " 个（n-1），实际 " + data.lengths.length);
      } else {
        data.lengths.forEach(function (v, i) {
          if (!isPosNum(v)) {
            errs.push("lengths[" + i + "] 必须是正数，实际 " + JSON.stringify(v) +
                      "（YAML 里别加引号）");
          }
        });
      }
    }

    // ── from/to（必须 1..n 且 from ≠ to）──
    function checkIdx(obj, path) {
      if (!obj || typeof obj !== "object") {
        errs.push(path + " 必须是对象");
        return;
      }
      ["from", "to"].forEach(function (k) {
        var v = obj[k];
        if (typeof v !== "number" || !Number.isInteger(v) || v < 1 || v > n) {
          errs.push(path + "." + k + " 必须是 1~" + n + " 的整数，实际 " + JSON.stringify(v));
        }
      });
      if (obj.from === obj.to) {
        errs.push(path + " 的 from 与 to 不能相同（长度为 0）");
      }
    }
    ["spans", "bands"].forEach(function (key) {
      if (data[key] == null) return;
      if (!Array.isArray(data[key])) {
        errs.push(key + " 必须是数组");
        return;
      }
      data[key].forEach(function (o, i) { checkIdx(o, key + "[" + i + "]"); });
    });
    if (data.motion) {
      var actors = data.motion.actors;
      if (!Array.isArray(actors)) {
        errs.push("motion.actors 必须是数组");
      } else {
        if (actors.length < 1 || actors.length > 4) {
          errs.push("motion.actors 必须 1~4 个，实际 " + actors.length);
        }
        actors.forEach(function (a, i) { checkIdx(a, "motion.actors[" + i + "]"); });
      }
    }

    // ── tone（只认 unk/hot/ok，非法报错）──
    ["spans", "bands"].forEach(function (key) {
      (data[key] || []).forEach(function (o, i) {
        if (o && o.tone != null && TONE_KEYS.indexOf(o.tone) < 0) {
          errs.push(key + "[" + i + "].tone 非法：" + JSON.stringify(o.tone) +
                    "（只允许 " + TONE_KEYS.join(" / ") + "）");
        }
      });
    });
    ((data.motion && data.motion.actors) || []).forEach(function (a, i) {
      if (a && a.tone != null && TONE_KEYS.indexOf(a.tone) < 0) {
        errs.push("motion.actors[" + i + "].tone 非法：" + JSON.stringify(a.tone));
      }
    });

    // ── focus / level / beat ──
    if (data.focus != null) {
      if (typeof data.focus !== "number" || !Number.isInteger(data.focus) ||
          data.focus < 1 || data.focus > n) {
        errs.push("focus 必须是 1~" + n + " 的整数，实际 " + JSON.stringify(data.focus));
      }
    }
    ["spans", "bands"].forEach(function (key) {
      (data[key] || []).forEach(function (o, i) {
        if (o && o.level != null && o.level !== 0 && o.level !== 1) {
          errs.push(key + "[" + i + "].level 只能是 0 或 1，实际 " + JSON.stringify(o.level));
        }
        if (o && o.beat != null && (!Number.isInteger(o.beat) || o.beat < 1)) {
          errs.push(key + "[" + i + "].beat 必须是 ≥1 的整数，实际 " + JSON.stringify(o.beat));
        }
      });
    });

    // ── times（点下方时间）/ timesBeat ──
    if (data.times != null) {
      if (!Array.isArray(data.times)) {
        errs.push("times 必须是数组（与 points 等长，null = 该点不标时间）");
      } else if (data.times.length !== n) {
        errs.push("times 长度必须 = points 长度（" + n + "），实际 " + data.times.length);
      } else {
        data.times.forEach(function (t, i) {
          if (t != null && (typeof t !== "string" || t.length > 8)) {
            errs.push("times[" + i + "] 必须是 ≤8 字的字符串或 null，实际 " + JSON.stringify(t));
          }
        });
      }
    }
    if (data.timesBeat != null && (!Number.isInteger(data.timesBeat) || data.timesBeat < 1)) {
      errs.push("timesBeat 必须是 ≥1 的整数，实际 " + JSON.stringify(data.timesBeat));
    }

    // ── caption / 长度 ──
    if (data.caption != null && (typeof data.caption !== "string" || data.caption.length > 20)) {
      errs.push("caption 必须 ≤20 字的字符串");
    }

    return errs;
  }

  /* ══════════════════════════════════════════════════════════
     3. 布局（按 lengths 比例摊点）
     ══════════════════════════════════════════════════════════ */
  function layout(lengths, n) {
    var pos = [];
    var span = PAD_R - PAD_L;
    var ok = Array.isArray(lengths) && lengths.length === n - 1 &&
             lengths.every(isPosNum);

    if (!ok) {
      for (var i = 0; i < n; i++) pos.push(PAD_L + span * (i / (n - 1)));
      return pos;
    }
    var total = lengths.reduce(function (a, b) { return a + b; }, 0);
    var acc = 0;
    pos.push(PAD_L);
    for (var j = 0; j < lengths.length; j++) {
      acc += lengths[j];
      pos.push(PAD_L + span * (acc / total));
    }
    return pos;
  }

  /* ══════════════════════════════════════════════════════════
     4. SVG 零件（[10] 标签走 foreignObject → MathJax）
     ══════════════════════════════════════════════════════════ */
  function defs(uid) {
    var h = "<defs>";
    TONE_KEYS.forEach(function (k) {
      // [11] id 一律 uid 前缀，一页两张图不串味
      h += '<marker id="' + uid + "-ar-" + k + '" viewBox="0 0 10 10" refX="9" refY="5"' +
           ' markerWidth="6.5" markerHeight="6.5" orient="auto-start-reverse">' +
           '<path d="M0,0 L10,5 L0,10 z" fill="' + TONE_VAR[k] + '"/></marker>';
    });
    return h + "</defs>";
  }

  /** 图内文字：foreignObject + HTML，让 MathJax 能吃到 \( … \) */
  function foLabel(x, yCenter, text, colorVar, cls) {
    var w = estWidth(text);
    var hgt = 34;
    return '<foreignObject x="' + (x - w / 2) + '" y="' + (yCenter - hgt / 2) + '"' +
           ' width="' + w + '" height="' + hgt + '" style="overflow:visible">' +
             '<div xmlns="http://www.w3.org/1999/xhtml" class="' + cls + '"' +
             ' style="color:' + colorVar + '">' + esc(text) + "</div>" +
           "</foreignObject>";
  }

  /**
   * 时间标注：点名下方一行（10:00 / 13:00 / 15:00）。
   * <p>`times[i]` 与 `points[i]` 一一对应，`null` / `""` = 该点不标时间。
   * 拍号统一走顶层 `timesBeat`（时间是一组条件，一起给比一个个挤更合课堂节奏）。
   */
  function drawTimes(pos, times, beatAttr) {
    var h = "";
    for (var i = 0; i < times.length; i++) {
      var t = times[i];
      // 兼容 "null" 字符串：YamlDotNet 把 YAML 的 null 序列化成了字符串 "null"
      if (t == null || t === "" || String(t).toLowerCase() === "null") continue;
      h += '<g data-ti="' + (i + 1) + '"' + beatAttr + ">" +
             foLabel(pos[i], Y_TIME, t, "var(--muted)", "jv-time") +
           "</g>";
    }
    return h;
  }

  function drawAxis(pos, names, focusIdx, uid, beatAttr) {
    var h = "";
    var L = pos[0];
    var R = pos[pos.length - 1];

    // 双横线（教材特征）
    h += '<line x1="' + L + '" y1="' + (AXIS_Y - 5) + '" x2="' + R + '" y2="' + (AXIS_Y - 5) + '"' +
         ' stroke="var(--ink2)" stroke-width="2"/>';
    h += '<line x1="' + L + '" y1="' + (AXIS_Y + 5) + '" x2="' + R + '" y2="' + (AXIS_Y + 5) + '"' +
         ' stroke="var(--ink2)" stroke-width="2"/>';

    for (var i = 0; i < pos.length; i++) {
      var name = names[i];
      if (name == null || name === "") continue;        // 隐藏点
      var isFocus = (i === focusIdx);
      var color = isFocus ? "var(--hot)" : "var(--ink2)";
      h += '<g data-pi="' + (i + 1) + '"' + beatAttr + ">" +
             '<line x1="' + pos[i] + '" y1="' + (AXIS_Y - 14) + '"' +
                   ' x2="' + pos[i] + '" y2="' + (AXIS_Y + 14) + '"' +
                   ' stroke="' + color + '" stroke-width="' + (isFocus ? 3.4 : 2.4) + '"/>' +
             foLabel(pos[i], Y_NAME - 8, name, color, "jv-name" + (isFocus ? " jv-name--focus" : "")) +
           "</g>";
    }
    return h;
  }

  function drawSpan(pos, sp, i, uid, beatAttr) {
    var a = pos[sp.from - 1];
    var b = pos[sp.to - 1];
    if (a == null || b == null || a === b) return "";
    var y = (sp.level === 1) ? Y_ARROW_TOP : Y_ARROW_LOW;
    var tone = sp.tone || "hot";
    var color = TONE_VAR[tone];
    var mid = (a + b) / 2;

    return '<g data-si="' + (i + 1) + '"' + beatAttr + ">" +
             '<line x1="' + a + '" y1="' + y + '" x2="' + b + '" y2="' + y + '"' +
                   ' stroke="' + color + '" stroke-width="2.2"' +
                   ' marker-start="url(#' + uid + "-ar-" + tone + ')"' +
                   ' marker-end="url(#' + uid + "-ar-" + tone + ')"/>' +
             // 标签抬高 22，压在线上方，靠底色遮断（不用白描边，[9]）
             foLabel(mid, y - 20, sp.label, color, "jv-label") +
           "</g>";
  }

  function drawBand(pos, bd, i, beatAttr) {
    var a = pos[bd.from - 1];
    var b = pos[bd.to - 1];
    if (a == null || b == null || a === b) return "";
    var tone = bd.tone || "ok";
    return '<g data-bi="' + (i + 1) + '"' + beatAttr + ">" +
             // level 错层：0 = 贴轴，1 = 下沉 13（嵌套段如「1→2」套在「1→4」里，
             // 两条画同一 y 会被长的盖住，看不出是两条）
             '<rect x="' + a + '" y="' + (Y_BAND + (bd.level || 0) * Y_BAND_GAP) + '" width="' + (b - a) + '" height="9"' +
                   ' rx="4.5" fill="' + TONE_VAR[tone] + '"/>' +
           "</g>";
  }

  function drawActor(pos, ac, i, uid, beatAttr) {
    var x = pos[ac.from - 1] + (ac.offset || 0);
    var tone = ac.tone || "unk";
    var c = TONE_VAR[tone];
    return '<g class="jv-actor" data-ai="' + (i + 1) + '"' + beatAttr + ">" +
             '<circle cx="' + x + '" cy="' + (AXIS_Y - 30) + '" r="17"' +
                   ' fill="var(--card)" stroke="' + c + '" stroke-width="2.6"/>' +
             foLabel(x, AXIS_Y - 30, ac.name, c, "jv-actor-label") +
           "</g>";
  }

  /* ══════════════════════════════════════════════════════════
     5. 兜底（[14] 异常不穿过插件边界）
     ══════════════════════════════════════════════════════════ */
  function fallback(data, errs) {
    var msg = Array.isArray(errs) ? errs.join("；") : String(errs || "未知错误");
    var plain = "";
    try { plain = text(data); } catch (e) { plain = ""; }
    if (global.console && console.warn) {
      console.warn("[journey] 渲染失败，已降级：", msg);
    }
    return '<div class="jv-fallback" data-renderer-error="' + TYPE + '">' +
             (plain ? esc(plain) : "（线段图数据异常）") +
             '<span class="jv-fallback-reason">' + esc(msg) + "</span>" +
           "</div>";
  }

  /* ══════════════════════════════════════════════════════════
     6. render（[7] 一次输出全部元素；[12] 纯函数）
     ══════════════════════════════════════════════════════════ */
  function render(raw, ctx) {
    try {
      // [11] ctx.uid 必填
      if (!ctx || !ctx.uid) {
        return fallback(raw, ["ctx.uid 必填（SVG id 靠它去重）"]);
      }

      // v2.1.1：**先降级再画** —— 单个字段写错（tone 拼错、from 越界）只丢那一条，
      // 不牵连整张图。只有点数不足这种结构性问题才退化成兜底块。
      var data = normalize(raw);
      if (data.points.length < MIN_POINTS) {
        return fallback(raw, ["points 至少 " + MIN_POINTS + " 个，实际 " + data.points.length + " 个"]);
      }

      var n = data.points.length;
      var pos = layout(data.lengths, n);
      var uid = String(ctx.uid).replace(/[^a-zA-Z0-9_-]/g, "");
      var focusIdx = (typeof data.focus === "number") ? data.focus - 1 : -1;

      // [2] 包含式：data-pbeat="k" 表示「第 k 拍出现」；无 beat = 一直显示
      function pb(beat) {
        return (typeof beat === "number" && beat > 0) ? ' data-pbeat="' + beat + '"' : "";
      }

      var h = '<div class="jv-wrap">';
      if (data.caption) {
        h += '<div class="jv-cap">' + esc(data.caption) + "</div>";
      }

      h += '<svg class="jv-svg" viewBox="0 0 ' + VB_W + " " + VB_H + '"' +
           ' role="img" aria-label="' + esc(data.caption || "线段图") + '">';
      h += defs(uid);
      h += drawAxis(pos, data.points, focusIdx, uid, "");
      h += drawTimes(pos, data.times || [], pb(data.timesBeat));

      (data.spans || []).forEach(function (sp, i) {
        h += drawSpan(pos, sp, i, uid, pb(sp.beat));
      });
      (data.bands || []).forEach(function (bd, i) {
        h += drawBand(pos, bd, i, pb(bd.beat));
      });
      ((data.motion && data.motion.actors) || []).forEach(function (ac, i) {
        h += drawActor(pos, ac, i, uid, "");
      });

      h += "</svg>";

      // data-ei = 过滤后的序号（编辑器按行定位）；data-bi = **原始 bands 下标（1 基）**
      // 两者都留：ei 给「第几行式子」用，bi 给「写回哪条 band」用（Trae 2026-11-28 要求）
      var eqBands = [];
      (data.bands || []).forEach(function (bd, bi) {
        if (bd && bd.eq) eqBands.push({ band: bd, origIndex: bi + 1 });
      });
      if (eqBands.length) {
        h += '<div class="jv-eqs">';
        eqBands.forEach(function (item, i) {
          var bd = item.band;
          h += '<div class="jv-eq" data-ei="' + (i + 1) + '"' +
                 ' data-bi="' + item.origIndex + '"' + pb(bd.beat) + ">" +
                 esc(bd.eq) +
                 (bd.note ? '<span class="jv-note">' + esc(bd.note) + "</span>" : "") +
               "</div>";
        });
        h += "</div>";
      }
      h += "</div>";
      return h;
    } catch (err) {
      return fallback(data, err);
    }
  }

  /* ══════════════════════════════════════════════════════════
     7. 契约成员
     ══════════════════════════════════════════════════════════ */

  /** 总拍数 = 所有元素 beat 的最大值（[22] 空拍不能被生产出来） */
  function beats(raw) {
    var m = 0;
    try {
      var data = normalize(raw);
      ["spans", "bands"].forEach(function (k) {
        (data[k] || []).forEach(function (o) {
          if (o && typeof o.beat === "number" && o.beat > m) m = o.beat;
        });
      });
      if (typeof data.timesBeat === "number" && data.timesBeat > m) m = data.timesBeat;
    } catch (e) { /* 保持 1 */ }
    return m || 1;
  }

  /** 纯文本（降级 / 搜索 / 无障碍） */
  function text(raw) {
    try {
      var data = normalize(raw);
      var parts = [];
      if (data.caption) parts.push(data.caption);
      (data.points || []).forEach(function (p) { if (p) parts.push(p); });
      (data.times || []).forEach(function (t) { if (t) parts.push(t); });
      (data.spans || []).forEach(function (s) { if (s.label) parts.push(s.label); });
      (data.bands || []).forEach(function (b) {
        if (b.eq) parts.push(b.eq);
        if (b.note) parts.push(b.note);
      });
      ((data.motion && data.motion.actors) || []).forEach(function (a) {
        if (a.name) parts.push(a.name);
      });
      return parts.join(" ");
    } catch (e) {
      return "";
    }
  }

  /** 版面预算：给 width（实际像素），返回估算高度 */
  function estimateHeight(data, width) {
    try {
      var w = (typeof width === "number" && width > 0) ? width : VB_W;
      var k = w / VB_W;                                  // viewBox 缩放比
      var capH = data.caption ? 30 * k : 0;
      var svgH = VB_H * k;
      // v2.1.1：`.jv-eqs` 已横排（flex-direction:row），高度按**一行**算，不按条数累加
      var eqs = (data.bands || []).filter(function (b) { return !!b.eq; }).length;
      var eqH = eqs ? (42 * k + 10 * k) : 0;
      return Math.round(capH + svgH + eqH);
    } catch (e) {
      return VB_H;
    }
  }

  /** 默认数据（编辑器「插入」用） */
  function defaults() {
    return {
      caption: "图 5.2-1",
      points: ["王家庄", "青山", "翠湖", "绿水"],
      lengths: [180, 50, 70],
      focus: 3,
      times: ["10:00", "13:00", null, "15:00"],
      timesBeat: 3,
      spans: [
        { from: 1, to: 3, label: "x km", tone: "unk", level: 1, beat: 1 },
        { from: 2, to: 3, label: "50 km", beat: 2 },
        { from: 3, to: 4, label: "70 km", beat: 2 }
      ],
      bands: [
        { from: 1, to: 4, eq: "王家庄到绿水 = x + 70", note: "用时 5 h", beat: 4 },
        { from: 1, to: 2, eq: "王家庄到青山 = x − 50", note: "用时 3 h", level: 1, beat: 4 }
      ]
    };
  }

  /* ══════════════════════════════════════════════════════════
     8. 动画（[13] rAF + stop + reduced-motion）
     ══════════════════════════════════════════════════════════ */
  function animate(root, data, ctx) {
    try {
      data = normalize(data || {});
      if (!root || !data.motion || !data.motion.actors) return function () {};
      var reduce = global.matchMedia &&
                   global.matchMedia("(prefers-reduced-motion: reduce)").matches;

      var n = data.points.length;
      var pos = layout(data.lengths, n);
      var actors = data.motion.actors;
      var groups = root.querySelectorAll(".jv-actor");
      var dur = Math.max(400, Math.min(8000, data.motion.duration || 2200));
      var raf = null;
      var stopped = false;

      function frame(t) {
        if (stopped) return;
        actors.forEach(function (ac, i) {
          var g = groups[i];
          if (!g) return;
          var x1 = pos[ac.from - 1];
          var x2 = pos[ac.to - 1];
          var x = x1 + (x2 - x1) * t + (ac.offset || 0);
          var c = g.querySelector("circle");
          var fo = g.querySelector("foreignObject");
          if (c) c.setAttribute("cx", x);
          if (fo) fo.setAttribute("x", x - parseFloat(fo.getAttribute("width")) / 2);
        });
      }

      // reduced-motion：直接终态
      if (reduce) {
        frame(1);
        return function () {};
      }

      var t0 = null;
      function step(now) {
        if (stopped) return;
        if (t0 === null) t0 = now;
        var t = Math.min(1, (now - t0) / dur);
        frame(t);
        if (t < 1) raf = global.requestAnimationFrame(step);
      }
      raf = global.requestAnimationFrame(step);

      return function stop() {
        stopped = true;
        if (raf) global.cancelAnimationFrame(raf);
      };
    } catch (err) {
      if (global.console && console.warn) console.warn("[journey] 动画失败：", err);
      return function () {};
    }
  }

  /* ══════════════════════════════════════════════════════════
     9. CSS（[9] 全部走 Nova 变量，亮暗两套通吃）
     ══════════════════════════════════════════════════════════ */
  var css = [
    /* flex:0 0 auto —— 防止在 Nova 的 flex 容器里被压扁（SVG 高度必须按 viewBox 比例） */
    ".jv-wrap{display:flex;flex-direction:column;width:100%;min-width:0;flex:0 0 auto;",
    "  font-family:inherit;color:var(--ink)}",
    ".jv-cap{font-size:calc(21px * var(--scale,1));color:var(--muted);font-weight:700;",
    "  text-align:center;margin-bottom:calc(9px * var(--scale,1));line-height:1.4}",
    ".jv-svg{width:100%;height:auto;display:block;overflow:visible;flex-shrink:0}",

    /* 图内文字（foreignObject 承载，MathJax 可渲染 \( \)） */
    ".jv-label{font-size:26px;font-weight:800;line-height:34px;text-align:center;",
    "  white-space:nowrap;font-family:inherit;",
    "  display:inline-block}",
    ".jv-name{font-size:24px;font-weight:700;line-height:34px;text-align:center;",
    "  white-space:nowrap;font-family:inherit}",
    ".jv-name--focus{font-weight:900}",
    ".jv-time{font-size:22px;font-weight:700;line-height:34px;text-align:center;",
    "  white-space:nowrap;font-family:inherit;display:inline-block}",
    ".jv-actor-label{font-size:17px;font-weight:900;line-height:34px;text-align:center;",
    "  white-space:nowrap;font-family:inherit}",

    /* 式子 */
    /* 横排：两条 band 的式子并排，省高度（一页要塞题干 + 表格 + 图） */
    ".jv-eqs{display:flex;flex-direction:row;flex-wrap:wrap;justify-content:center;",
    "  gap:calc(8px * var(--scale,1)) calc(112px * var(--scale,1));",
    "  margin-top:calc(10px * var(--scale,1))}",
    ".jv-eq{font-size:calc(30px * var(--scale,1));font-weight:900;color:var(--ok);",
    "  letter-spacing:.02em;line-height:1.35}",
    ".jv-note{font-size:calc(21px * var(--scale,1));font-weight:700;color:var(--muted);",
    "  margin-left:calc(16px * var(--scale,1));letter-spacing:0}",

    /* 兜底（[14]） */
    ".jv-fallback{padding:14px 18px;border:1px dashed var(--hot);border-radius:10px;",
    "  background:var(--card);color:var(--hot);font-size:calc(20px * var(--scale,1));",
    "  font-weight:700;line-height:1.6}",
    ".jv-fallback-reason{display:block;margin-top:6px;font-size:calc(15px * var(--scale,1));",
    "  font-weight:400;color:var(--muted)}"
  ].join("\n");

  /* ══════════════════════════════════════════════════════════
     10. 注册（[18] 导出全部契约成员）
     ══════════════════════════════════════════════════════════ */
  global.NovaRenderers = global.NovaRenderers || {};
  global.NovaRenderers[TYPE] = {
    name: "线段图",
    version: VERSION,
    protocol: PROTOCOL,
    css: css,
    render: render,
    beats: beats,
    text: text,
    estimateHeight: estimateHeight,
    animate: animate,
    defaults: defaults,
    // 附加：校验函数（segmentcheck 可直接调）
    validate: validate,
    // 附加：字段选择器（[16] 只依赖 data-* 属性）
    selectors: {
      point: "[data-pi]",
      span: "[data-si]",
      band: "[data-bi]",
      eq: "[data-ei]",
      actor: "[data-ai]",
      beat: "[data-pbeat]"
    }
  };
})(typeof window !== "undefined" ? window : this);
