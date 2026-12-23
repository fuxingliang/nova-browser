  // ── 手写墨迹层：板书与左侧批注共用一套（按页保存、撤销重做、圈选后拖动 / 双指缩放） ──
  function clampN(v, lo, hi){ return Math.min(hi, Math.max(lo, v)); }

  // 拖一下成图的工具；其余是「一个个点顶点」的工具（数字是需要的顶点数，0 = 不限）
  const DRAG_TOOLS = { segment: 1, line: 1, ray: 1, circle: 1, ellipse: 1, rect: 1, square: 1 };
  // 两点确定的图形：可以点两个点，也可以直接拖（两种方式都统一）
  const TWO_POINT = { segment: 1, line: 1, ray: 1, circle: 1, ellipse: 1, rect: 1, square: 1 };
  const TAP_COUNT = { point: 1, segment: 2, line: 2, ray: 2, circle: 2, ellipse: 2, axes: 1, numberline: 1,
                      triangle: 3, isc: 3, equ: 3, right: 3, quad: 4, parallelogram: 3, trapezoid: 3, free: 0 };

  // 解析式 → f(x)：支持 y= 前缀、x、+ - * / ^、括号、sin cos tan sqrt abs ln log
  function compileExpr(src){
    let s = String(src || "").trim().toLowerCase().replace(/^y\s*=/, "").replace(/\s+/g, "");
    if (!s) throw new Error("式子为空");
    s = s.replace(/(\d)(x|\()/g, "$1*$2").replace(/(x|\))(\d|x|\()/g, "$1*$2");

    const tokens = [];
    let k = 0;
    while (k < s.length){
      const c = s[k];
      if (/[0-9.]/.test(c)){
        let j = k;
        while (j < s.length && /[0-9.]/.test(s[j])) j++;
        tokens.push({ t: "num", v: parseFloat(s.slice(k, j)) });
        k = j;
        continue;
      }
      if (c === "x"){ tokens.push({ t: "x" }); k++; continue; }
      if ("+-*/^()".indexOf(c) >= 0){ tokens.push({ t: c }); k++; continue; }
      const m = /^(sin|cos|tan|sqrt|abs|ln|log)/.exec(s.slice(k));
      if (m){ tokens.push({ t: "fn", v: m[1] }); k += m[1].length; continue; }
      throw new Error("看不懂：" + c);
    }

    const out = [], ops = [];
    const prec = { "+": 1, "-": 1, "*": 2, "/": 2, "neg": 2.5, "^": 3 };
    let prev = null;
    tokens.forEach(function(tk){
      if (tk.t === "num" || tk.t === "x"){ out.push(tk); }
      else if (tk.t === "fn" || tk.t === "("){ ops.push(tk); }
      else if (tk.t === ")"){
        while (ops.length && ops[ops.length - 1].t !== "(") out.push(ops.pop());
        ops.pop();
        if (ops.length && ops[ops.length - 1].t === "fn") out.push(ops.pop());
      } else {
        let op = tk.t;
        if (op === "-" && (!prev || prev.t === "(" || (prev.t !== "num" && prev.t !== "x" && prev.t !== ")"))) op = "neg";
        while (op !== "neg" && ops.length){   // 一元负号直接入栈，不参与优先级比较
          const top = ops[ops.length - 1];
          const p1 = prec[top.t] || 0, p2 = prec[op] || 0;
          if ((p1 > p2) || (p1 === p2 && op !== "^")) out.push(ops.pop());
          else break;
        }
        ops.push({ t: op });
      }
      prev = tk;
    });
    while (ops.length) out.push(ops.pop());

    const FN = { sin: Math.sin, cos: Math.cos, tan: Math.tan, sqrt: Math.sqrt, abs: Math.abs, ln: Math.log, log: Math.log10 };
    return function(x){
      const st = [];
      for (let idx = 0; idx < out.length; idx++){
        const tk = out[idx];
        if (tk.t === "num") st.push(tk.v);
        else if (tk.t === "x") st.push(x);
        else if (tk.t === "neg") st.push(-st.pop());
        else if (tk.t === "fn"){ const a = st.pop(); st.push(FN[tk.v](a)); }
        else {
          const b = st.pop(), a = st.pop();
          st.push(tk.t === "+" ? a + b : tk.t === "-" ? a - b : tk.t === "*" ? a * b :
                  tk.t === "/" ? a / b : Math.pow(a, b));
        }
      }
      return st.length ? st[st.length - 1] : NaN;
    };
  }

  const inkSurfaces = [];   // 板书 / 批注两块墨迹层，字母和坐标系要跨层共用
  // 笔画仓库放在外层共享：key 已经带「页 + 题目组合 + 解法」，几块画布不会撞车；
  // 同屏对比要读取别的解法层的笔迹，就必须共用这一份。
  const inkStore = {};      // key → { strokes, shapes }
  const inkHist = {};       // key → 撤销快照栈
  const inkAspect = {};     // key → 书写时那块黑板的长宽比（同屏对比按它等比缩放，不裁边）

  function createInkSurface(canvas, keyFn){
    const ctx = canvas ? canvas.getContext("2d") : null;
    const store = inkStore;
    const hist = inkHist;
    const touches = new Map();
    let on = false, mode = "pen";   // pen 手写 / select 圈选 / erase 橡皮 / geo 画图
    let pen = null, sel = null, lasso = null, drag = null, pinch = null;
    // 多人同时上台：一根手指一支笔（各自画自己的，互不抢笔）；手掌大面积触屏当橡皮
    const pens = new Map();    // pointerId → pen
    const palms = new Map();   // pointerId → true（正在用掌擦）
    function isPalm(e){
      if (!prefs.palm || e.pointerType !== "touch") return false;
      return Math.max(e.width || 0, e.height || 0) >= 42;   // 手掌触点明显比手指大（CSS px）
    }
    let erasing = false, eraseHit = false;
    let selShape = null, geoDrag = null, geoNew = null, geoDraft = null, geoPick = null;
    let selEdge = null, selSet = [], boxSel = null;
    let pressing = false;
    let lblEdit = null;   // 正在改字母的顶点：{ shape, index }
    let lblDrag = null;   // 正在拖动的字母
    let xform = null;     // 平移 / 旋转的两步操作：{ kind, start }
    let refHeight = 0, refWidth = 0;

    // 页面 + 题目作用域：同一页的不同题目各存一套手写，切题就换一整块黑板
    // 同屏对比的镜像画布会传自己的 keyFn（锁定到某个解法层），只读不写
    function key(){
      if (keyFn) return keyFn();
      return String(i) + qScope + (canvas && canvas.id === "annot" ? "@stage" : "@board");
    }
    // 一页 = 手写笔画 + 几何图元，共用一套撤销
    function doc(){
      if (!store[key()]) store[key()] = { strokes: [], shapes: [] };
      return store[key()];
    }
    function strokes(){ return doc().strokes; }
    function shapes(){ return doc().shapes; }
    // 依附在边 / 三角形上的派生图元：宿主一动就跟着重算
    function refreshHosted(){
      const list = shapes();
      const findBy = function(id){
        for (let k = 0; k < list.length; k++) if (list[k].id === id) return list[k];
        return null;
      };
      // 连接线：两端跟着被连接的两个点走
      list.forEach(function(s){
        if (!s.link || s.link.length !== 2) return;
        const s1 = findBy(s.link[0].id), s2 = findBy(s.link[1].id);
        const p1 = s1 && s1.pts[s.link[0].vertex || 0];
        const p2 = s2 && s2.pts[s.link[1].vertex || 0];
        if (p1 && p2) s.pts = [[p1[0], p1[1]], [p2[0], p2[1]]];
      });
      list.forEach(function(s){
        if (!s.host) return;
        let host = null;
        for (let k = 0; k < list.length; k++) if (list[k].id === s.host.id){ host = list[k]; break; }
        if (!host) return;
        if (s.host.kind === "vertex"){
          const v = host.pts[s.host.vertex || 0];
          if (v) s.pts = [[v[0], v[1]]];
          return;
        }
        if (s.host.kind === "funcpt" && host.type === "func"){
          const fn = host._fn || (host._fn = safeCompile(host.expr));
          const Hc = rect().height || 1;
          const base = funcBase(host, Hc);
          const y = fn ? fn(s.host.x) : NaN;
          if (isFinite(y)) s.pts = [[(base.ox + s.host.x * base.u) / Hc, (base.oy - y * base.u) / Hc]];
          return;
        }
        if (s.host.kind && host.type === "poly" && host.pts.length === 3){
          if (s.host.kind === "centroid" || s.host.kind === "incenter" ||
              s.host.kind === "circumcenter" || s.host.kind === "orthocenter"){
            const c = centerOf(host, s.host.kind);
            if (c) s.pts = [c];
            return;
          }
          s.pts = derivedPts(host, s.host.kind, Math.min(s.host.vertex || 0, 2));
          return;
        }
        if (host.pts.length < 2) return;
        const e = Math.min(s.host.edge || 0, host.pts.length - 1);
        const a = host.pts[e], b = host.pts[(e + 1) % host.pts.length];
        // t 有值 = 边上的任意点（吸附生成）；没有 t = 中点
        const tt = (typeof s.host.t === "number") ? s.host.t : 0.5;
        s.pts = [[a[0] + (b[0] - a[0]) * tt, a[1] + (b[1] - a[1]) * tt]];
      });
    }
    // 三角形的三条派生线：顶点 k 到对边（中线 / 高 / 角平分线）
    function derivedPts(tri, kind, k){
      const a = tri.pts[k], b = tri.pts[(k + 1) % 3], c = tri.pts[(k + 2) % 3];
      if (kind === "median") return [a, [(b[0] + c[0]) / 2, (b[1] + c[1]) / 2]];
      if (kind === "alt"){
        const dx = c[0] - b[0], dy = c[1] - b[1], L2 = dx * dx + dy * dy || 1;
        const t = ((a[0] - b[0]) * dx + (a[1] - b[1]) * dy) / L2;
        return [a, [b[0] + t * dx, b[1] + t * dy]];
      }
      // 角平分线：对边交点 D 满足 BD : DC = AB : AC
      const ab = Math.hypot(b[0] - a[0], b[1] - a[1]);
      const ac = Math.hypot(c[0] - a[0], c[1] - a[1]);
      const s = ab + ac || 1;
      return [a, [(ac * b[0] + ab * c[0]) / s, (ac * b[1] + ab * c[1]) / s]];
    }
    // 三角形的四个心：重心 / 内心 / 外心 / 垂心
    function centerOf(tri, kind){
      const A = tri.pts[0], B = tri.pts[1], C = tri.pts[2];
      if (kind === "centroid"){
        return [(A[0] + B[0] + C[0]) / 3, (A[1] + B[1] + C[1]) / 3];
      }
      if (kind === "incenter"){
        const a = Math.hypot(B[0] - C[0], B[1] - C[1]);
        const b = Math.hypot(A[0] - C[0], A[1] - C[1]);
        const c = Math.hypot(A[0] - B[0], A[1] - B[1]);
        const s = a + b + c || 1;
        return [(a * A[0] + b * B[0] + c * C[0]) / s, (a * A[1] + b * B[1] + c * C[1]) / s];
      }
      const o = circumcenter(A, B, C);
      if (!o) return null;
      if (kind === "circumcenter") return o;
      // 垂心：H = A + B + C − 2O（欧拉线）
      return [A[0] + B[0] + C[0] - 2 * o[0], A[1] + B[1] + C[1] - 2 * o[1]];
    }
    function circumcenter(A, B, C){
      const d = 2 * (A[0] * (B[1] - C[1]) + B[0] * (C[1] - A[1]) + C[0] * (A[1] - B[1]));
      if (Math.abs(d) < 1e-9) return null;
      const a2 = A[0] * A[0] + A[1] * A[1];
      const b2 = B[0] * B[0] + B[1] * B[1];
      const c2 = C[0] * C[0] + C[1] * C[1];
      return [(a2 * (B[1] - C[1]) + b2 * (C[1] - A[1]) + c2 * (A[1] - B[1])) / d,
              (a2 * (C[0] - B[0]) + b2 * (A[0] - C[0]) + c2 * (B[0] - A[0])) / d];
    }
    // 宿主图形删掉后，依附点 / 交点一起清掉，避免留下孤立的点
    function pruneHosted(ids){
      const list = shapes();
      for (let k = list.length - 1; k >= 0; k--){
        const h = list[k].host;
        const cr = list[k].cross;
        const lk = list[k].link;
        if ((h && ids.indexOf(h.id) >= 0) ||
            (cr && cr.a && ids.indexOf(cr.a.id) >= 0) ||
            (cr && cr.b && ids.indexOf(cr.b.id) >= 0) ||
            (lk && lk.some(function(r){ return ids.indexOf(r.id) >= 0; }))) list.splice(k, 1);
      }
    }
    function snapStrokes(list){
      return list.map(function(st){
        return {
          pts: st.pts.map(function(p){ return [p[0], p[1]]; }),
          h: st.h || 0, pw: st.pw || 0, c: st.c || ""
        };
      });
    }
    function snapShapes(list){
      return list.map(function(sh){
        return {
          id: sh.id, type: sh.type, pts: sh.pts.map(function(p){ return [p[0], p[1]]; }),
          variant: sh.variant || "", c: sh.c || "", w: sh.w || 0, dash: !!sh.dash, h: sh.h || 0,
          letters: !!sh.letters, dims: !!sh.dims, angles: !!sh.angles, coord: !!sh.coord,
          dir: sh.dir ? [sh.dir[0], sh.dir[1]] : null,
          lbl: sh.lbl ? Object.assign({}, sh.lbl) : null,
          lblOff: sh.lblOff ? JSON.parse(JSON.stringify(sh.lblOff)) : null,
          host: sh.host ? { id: sh.host.id, edge: sh.host.edge || 0,
                            kind: sh.host.kind || "", vertex: sh.host.vertex || 0,
                            t: (typeof sh.host.t === "number") ? sh.host.t : null,
                            x: (typeof sh.host.x === "number") ? sh.host.x : null } : null,
          cross: sh.cross ? JSON.parse(JSON.stringify(sh.cross)) : null,
          link: sh.link ? sh.link.map(function(r){ return { id: r.id, vertex: r.vertex || 0 }; }) : null,
          expr: sh.expr || "", op: sh.op || "",
          axis: sh.axis || "y", v: (typeof sh.v === "number") ? sh.v : 0,
          grid: sh.grid !== false,
          o: sh.o ? [sh.o[0], sh.o[1]] : null, u: sh.u || 0
        };
      });
    }
    function snapshot(d){ return { strokes: snapStrokes(d.strokes), shapes: snapShapes(d.shapes) }; }
    function histOf(){ return hist[key()] || (hist[key()] = { snaps: [{ strokes: [], shapes: [] }], idx: 0 }); }
    function commit(){
      const h = histOf();
      h.snaps = h.snaps.slice(0, h.idx + 1);
      h.snaps.push(snapshot(doc()));
      if (h.snaps.length > 80) h.snaps.shift();
      h.idx = h.snaps.length - 1;
      if (window.__inkTouch) window.__inkTouch(canvas && canvas.id === "annot" ? "annot" : "ink");
    }
    function reload(){
      const h = histOf();
      store[key()] = snapshot(h.snaps[h.idx]);
      selShape = null;
      selEdge = null;
      selSet = [];
      boxSel = null;
      lblDrag = null;
      lblEdit = null;
    }
    function rect(){ return canvas ? canvas.getBoundingClientRect() : { left: 0, top: 0, width: 0, height: 0 }; }
    // 书写区滚动量（px）：主板书用 window.__novaBoardScrollY；
    // 同屏对比的镜像画布用 canvas.dataset.cmpPage 指定「看第几页」（按自己的页高平移）。
    function scrollPx(h){
      if (!canvas) return 0;
      if (canvas.dataset && canvas.dataset.cmpPage){
        const pg = parseInt(canvas.dataset.cmpPage, 10) || 1;
        return (pg > 1 ? pg - 1 : 0) * (h || 0);
      }
      return (canvas.id === "ink" && typeof window.__novaBoardScrollY === "number")
        ? window.__novaBoardScrollY : 0;
    }
    function dpr(){ return window.devicePixelRatio || 1; }
    function setHint(t){ const el = document.getElementById("inkHint"); if (el && t) el.textContent = t; }
    // 图形线条粗细跟随「笔型 → 笔尖」，最粗档画几何图才够醒目
    function geoWidth(){ return Math.max(2.4, prefs.penW || 4.2); }
    // 批注层是浅色页面，默认白色笔会看不见，自动换成深蓝
    function inkColor(){
      const c = prefs.penC || "#eef3ee";
      if (canvas && canvas.id === "annot" && c.toLowerCase() === "#eef3ee") return "#1f4e79";
      return c;
    }

    // 把折线磨成圆滑曲线：相邻采样点之间走「控制点 → 中点」的二次贝塞尔，
    // 快速划动时不再一节一节出折角。笔画数据仍是原来的采样点，撤销/缩放/回放都不受影响。
    function traceStroke(pts, H){
      const n = pts.length;
      if (!n) return;
      if (n === 1){
        // 单点：用一小段线让 round 线帽变成一个圆点
        ctx.moveTo(pts[0][0] * H, pts[0][1] * H);
        ctx.lineTo(pts[0][0] * H + 0.1, pts[0][1] * H);
        return;
      }
      ctx.moveTo(pts[0][0] * H, pts[0][1] * H);
      if (n === 2){
        ctx.lineTo(pts[1][0] * H, pts[1][1] * H);
        return;
      }
      for (let i = 1; i < n - 1; i++){
        const mx = (pts[i][0] + pts[i + 1][0]) * 0.5 * H;
        const my = (pts[i][1] + pts[i + 1][1]) * 0.5 * H;
        ctx.quadraticCurveTo(pts[i][0] * H, pts[i][1] * H, mx, my);
      }
      ctx.lineTo(pts[n - 1][0] * H, pts[n - 1][1] * H);
    }
    // 一帧最多重画一次：pointermove 往往比屏幕刷新密，逐条重画整层会掉帧、笔迹发涩。
    let paintQueued = false;
    function schedulePaint(){
      if (paintQueued) return;
      paintQueued = true;
      const raf = window.requestAnimationFrame || function(fn){ return setTimeout(fn, 16); };
      raf(function(){ paintQueued = false; paint(); });
    }
    // 一次 pointermove 里浏览器可能压了多个原始采样点：全部取出来，笔迹才连贯
    function pushSamples(p, e){
      let evs = null;
      try { evs = e.getCoalescedEvents ? e.getCoalescedEvents() : null; } catch(err){ evs = null; }
      if (!evs || !evs.length){ p.pts.push(norm(e)); return; }
      for (let i = 0; i < evs.length; i++) p.pts.push(norm(evs[i]));
    }

    function paint(){
      if (!ctx) return;
      const r = rect();
      if (!r.width || !r.height) return;
      // 记下真实书写层当前的长宽比（对比镜像按它等比缩进格子，不裁边不变形）
      if (!keyFn) inkAspect[key()] = r.width / r.height;
      const k = dpr();
      // 书写区可以上下滚动（见板书脚本的「上移 / 下移」）：整层手写跟着平移。
      // 批注层（annot）永远在屏幕坐标里，不参与滚动。
      const sy = scrollPx(r.height);
      ctx.setTransform(k, 0, 0, k, 0, -sy * k);
      ctx.clearRect(0, sy, r.width, r.height);
      ctx.lineCap = "round";
      ctx.lineJoin = "round";
      // 坐标按「高度」归一化：板书变宽变窄时正文只会重新折行、字号不变，
      // 所以手写也保持原尺寸原位置，和页面严格对齐；只有高度变化（展开 / 窗口缩放）才整体等比缩放
      strokes().forEach(function(st){
        if (!st.pts.length) return;
        const f = st.h ? clampN(r.height / st.h, 0.5, 2.6) : 1;
        ctx.strokeStyle = st.c || "#eef3ee";
        ctx.lineWidth = (st.pw || 4.2) * f;
        ctx.beginPath();
        traceStroke(st.pts, r.height);
        ctx.stroke();
      });
      if (sel && sel.box){
        const b = sel.box;
        const x0 = b[0] * r.height, y0 = b[1] * r.height;
        const bw = (b[2] - b[0]) * r.height, bh = (b[3] - b[1]) * r.height;
        ctx.setLineDash([6, 5]);
        ctx.lineWidth = 1.6;
        ctx.strokeStyle = "#ffd279";
        ctx.fillStyle = "rgba(255,210,121,.10)";
        ctx.fillRect(x0 - 5, y0 - 5, bw + 10, bh + 10);
        ctx.strokeRect(x0 - 5, y0 - 5, bw + 10, bh + 10);
        ctx.setLineDash([]);
      }
      if (lasso && lasso.length > 1){
        ctx.beginPath();
        lasso.forEach(function(p, idx){
          const x = p[0] * r.height, y = p[1] * r.height;
          if (idx === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
        });
        ctx.setLineDash([5, 4]);
        ctx.lineWidth = 1.4;
        ctx.strokeStyle = "rgba(255,210,121,.9)";
        ctx.stroke();
        ctx.setLineDash([]);
      }
      // 几何图元：与手写同层同坐标（按高度归一化），变宽变窄也钉在原处
      shapes().forEach(function(sh){
        if (isSelected(sh)) drawHalo(sh, r);
        drawShape(sh, r);
      });
      if (geoNew) drawShape(geoNew, r);
      if (selShape) drawHandles(selShape, r);
      // 点顶点过程中的预览：已点的点 + 跟随手指的虚线
      if (geoDraft && geoDraft.pts.length){
        const all = geoDraft.cursor ? geoDraft.pts.concat([geoDraft.cursor]) : geoDraft.pts;
        ctx.setLineDash([6, 5]);
        ctx.strokeStyle = "rgba(255,210,121,.9)";
        ctx.lineWidth = 2;
        ctx.beginPath();
        all.forEach(function(p, idx){
          const x = p[0] * r.height, y = p[1] * r.height;
          if (idx === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
        });
        ctx.stroke();
        ctx.setLineDash([]);
        geoDraft.pts.forEach(function(p){
          const x = p[0] * r.height, y = p[1] * r.height;
          ctx.beginPath();
          ctx.arc(x, y, 4, 0, Math.PI * 2);
          ctx.fillStyle = "#ffd279";
          ctx.fill();
        });
      }
      // 作垂线 / 平行线时，把选中的那条边高亮出来（点了有没有选中，一眼可见）
      if (geoPick){
        const e = edgePts(geoPick);
        ctx.save();
        ctx.setLineDash([]);
        ctx.globalAlpha = 0.5;
        ctx.strokeStyle = "#ffd279";
        ctx.lineWidth = 8;
        ctx.beginPath();
        ctx.moveTo(e.a[0], e.a[1]);
        ctx.lineTo(e.b[0], e.b[1]);
        ctx.stroke();
        ctx.restore();
      }
      // 用「选择」点中的那条边：同样高亮，作垂线 / 平行线时直接用它
      if (selEdge){
        const e = edgePts(selEdge);
        ctx.save();
        ctx.setLineDash([]);
        ctx.globalAlpha = 0.45;
        ctx.strokeStyle = "#ffd279";
        ctx.lineWidth = 9;
        ctx.beginPath();
        ctx.moveTo(e.a[0], e.a[1]);
        ctx.lineTo(e.b[0], e.b[1]);
        ctx.stroke();
        ctx.restore();
      }
      // 平移 / 旋转的起点标记（等第二下确定方向）
      if (xform && xform.start){
        const H = r.height;
        ctx.save();
        ctx.setLineDash([5, 4]);
        ctx.strokeStyle = "#ffd279";
        ctx.lineWidth = 1.8;
        ctx.beginPath();
        ctx.arc(xform.start[0] * H, xform.start[1] * H, 9, 0, Math.PI * 2);
        ctx.stroke();
        ctx.restore();
      }
      // 框选中的虚线框
      if (boxSel){
        const H = r.height;
        const x0 = Math.min(boxSel.start[0], boxSel.cur[0]) * H;
        const y0 = Math.min(boxSel.start[1], boxSel.cur[1]) * H;
        const w = Math.abs(boxSel.cur[0] - boxSel.start[0]) * H;
        const h = Math.abs(boxSel.cur[1] - boxSel.start[1]) * H;
        if (w > 2 && h > 2){
          ctx.save();
          ctx.setLineDash([6, 5]);
          ctx.strokeStyle = "#ffd279";
          ctx.lineWidth = 1.6;
          ctx.fillStyle = "rgba(255,210,121,.12)";
          ctx.fillRect(x0, y0, w, h);
          ctx.strokeRect(x0, y0, w, h);
          ctx.restore();
        }
      }
      // 多选：每个顶点画一个小点，表示这一组都能一起拖
      if (selSet.length > 1){
        ctx.save();
        ctx.setLineDash([]);
        ctx.fillStyle = "#ffd279";
        selSet.forEach(function(sh){
          sh.pts.forEach(function(q){
            ctx.beginPath();
            ctx.arc(q[0] * r.height, q[1] * r.height, 4, 0, Math.PI * 2);
            ctx.fill();
          });
        });
        ctx.restore();
      }
    }

    function drawShape(sh, r){
      if (!sh || !sh.pts || !sh.pts.length) return;
      const H = r.height;
      const P = function(p){ return [p[0] * H, p[1] * H]; };
      const f = sh.h ? clampN(H / sh.h, 0.5, 2.6) : 1;
      ctx.strokeStyle = sh.c || "#ffd279";
      ctx.lineWidth = (sh.w || 2.4) * f;
      ctx.setLineDash(sh.dash ? [16, 11] : []);
      ctx.beginPath();
      const a = P(sh.pts[0]), b = P(sh.pts[1] || sh.pts[0]);
      if (sh.type === "point"){
        const q = P(sh.pts[0]);
        ctx.arc(q[0], q[1], 7 * f, 0, Math.PI * 2);
        ctx.fillStyle = sh.c || "#ffd279";
        ctx.fill();
        ctx.lineWidth = 2;
        ctx.strokeStyle = "rgba(255,255,255,.85)";
        ctx.stroke();
        ctx.setLineDash([]);
        drawLabels(sh, r, f);
        drawCoords(sh, r);
        return;
      }
      if (sh.type === "func"){ drawFunc(sh, r); return; }
      if (sh.type === "ineq"){ drawIneq(sh, r); return; }
      if (sh.type === "axes"){ drawAxes(sh, r); return; }
      if (sh.type === "numberline"){ drawNumberLine(sh, r); return; }
      if (sh.type === "circle"){
        const rr = Math.hypot(b[0] - a[0], b[1] - a[1]);
        ctx.arc(a[0], a[1], Math.max(rr, 2), 0, Math.PI * 2);
      } else if (sh.type === "ellipse"){
        const cx = (a[0] + b[0]) / 2, cy = (a[1] + b[1]) / 2;
        ctx.ellipse(cx, cy, Math.max(1, Math.abs(b[0] - a[0]) / 2), Math.max(1, Math.abs(b[1] - a[1]) / 2), 0, 0, Math.PI * 2);
      } else if (sh.type === "line" || sh.type === "ray"){
        const dx = b[0] - a[0], dy = b[1] - a[1];
        const L = Math.hypot(dx, dy) || 1;
        const ux = dx / L, uy = dy / L;
        const big = Math.hypot(r.width, r.height) * 1.5;
        if (sh.type === "line"){
          ctx.moveTo(a[0] - ux * big, a[1] - uy * big);
          ctx.lineTo(a[0] + ux * big, a[1] + uy * big);
        } else {
          ctx.moveTo(a[0], a[1]);
          ctx.lineTo(a[0] + ux * big, a[1] + uy * big);
        }
      } else if (sh.type === "poly"){
        sh.pts.forEach(function(p, idx){
          const q = P(p);
          if (idx === 0) ctx.moveTo(q[0], q[1]); else ctx.lineTo(q[0], q[1]);
        });
        ctx.closePath();
      } else if (sh.type === "triangle"){
        const c = P(sh.pts[2] || sh.pts[1]);
        ctx.moveTo(a[0], a[1]);
        ctx.lineTo(b[0], b[1]);
        ctx.lineTo(c[0], c[1]);
        ctx.closePath();
      } else {
        ctx.moveTo(a[0], a[1]);
        ctx.lineTo(b[0], b[1]);
      }
      ctx.stroke();
      ctx.setLineDash([]);
      if (sh.type === "poly"){ drawPolyMarks(sh, r, f); drawCoords(sh, r); return; }
      if (sh.variant === "perp" && sh.dir) drawPerpMark(sh, r, f);
      if (sh.type === "circle" && sh.dims) drawCircleDims(sh, r);
      if (sh.type === "segment" && sh.dims){
        const mid = [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2];
        const d = unit(b, a);
        ctx.setLineDash([]);
        ctx.fillStyle = sh.c || "#ffd279";
        ctx.font = "12px 'Microsoft YaHei UI', sans-serif";
        ctx.textAlign = "center";
        ctx.textBaseline = "middle";
        ctx.fillText((Math.hypot(b[0] - a[0], b[1] - a[1]) / 32).toFixed(1), mid[0] - d.y * 12, mid[1] + d.x * 12);
      }
      drawLabels(sh, r, f);
      drawKeyPoints(sh, r);
      drawCoords(sh, r);
    }

    // 选中高亮：在图形下面垫一层加粗的半透明黄光，函数曲线、坐标轴也一眼能看出被选中
    function isSelected(sh){
      return sh === selShape || selSet.indexOf(sh) >= 0;
    }
    function drawHalo(sh, r){
      if (sh.type === "point"){
        const q = sh.pts[0];
        ctx.save();
        ctx.setLineDash([]);
        ctx.beginPath();
        ctx.arc(q[0] * r.height, q[1] * r.height, 17, 0, Math.PI * 2);
        ctx.fillStyle = "rgba(255,210,121,.35)";
        ctx.fill();
        ctx.restore();
        return;
      }
      const ghost = Object.assign({}, sh, {
        c: "rgba(255,210,121,.55)",
        w: (sh.w || 2.4) * 3.2,
        dash: false,
        letters: false, dims: false, angles: false, coord: false,
        lbl: null, lblOff: null, grid: false
      });
      drawShape(ghost, r);
    }

    // 关键点：线段画两个端点、射线画起点、圆画圆心、椭圆画两个焦点（直线不画）
    function drawKeyPoints(sh, r){
      const H = r.height;
      const dot = function(x, y){
        ctx.beginPath();
        ctx.arc(x, y, 5.5, 0, Math.PI * 2);
        ctx.fillStyle = sh.c || "#ffd279";
        ctx.fill();
        ctx.lineWidth = 1.6;
        ctx.strokeStyle = "rgba(255,255,255,.85)";
        ctx.stroke();
      };
      const P = function(k){ return [sh.pts[k][0] * H, sh.pts[k][1] * H]; };
      if (sh.type === "segment"){ const a = P(0), b = P(1); dot(a[0], a[1]); dot(b[0], b[1]); return; }
      if (sh.type === "ray"){ const a = P(0); dot(a[0], a[1]); return; }
      if (sh.type === "circle"){ const a = P(0); dot(a[0], a[1]); return; }
      if (sh.type === "ellipse"){
        const a = P(0), b = P(1);
        const cx = (a[0] + b[0]) / 2, cy = (a[1] + b[1]) / 2;
        const rx = Math.abs(b[0] - a[0]) / 2, ry = Math.abs(b[1] - a[1]) / 2;
        if (rx >= ry){
          const c = Math.sqrt(Math.max(0, rx * rx - ry * ry));
          dot(cx - c, cy); dot(cx + c, cy);
        } else {
          const c = Math.sqrt(Math.max(0, ry * ry - rx * rx));
          dot(cx, cy - c); dot(cx, cy + c);
        }
      }
    }

    // 顶点字母：28px，一体机后排也看得清；线段 / 圆 / 椭圆同样适用
    function drawLabels(sh, r, f){
      const lbl = sh.lbl;
      if (!lbl) return;
      const keys = Object.keys(lbl);
      if (!keys.length || !sh.pts.length) return;
      const H = r.height;
      const c = centroid(sh, H);
      ctx.save();
      ctx.setLineDash([]);
      ctx.fillStyle = sh.c || "#ffd279";
      ctx.font = "700 28px 'Microsoft YaHei UI', sans-serif";
      ctx.textAlign = "center";
      ctx.textBaseline = "middle";
      keys.forEach(function(k){
        const pos = labelAnchor(sh, parseInt(k, 10), H, c[0], c[1]);
        if (pos) ctx.fillText(lbl[k], pos[0], pos[1]);
      });
      ctx.restore();
    }
    function centroid(sh, H){
      let sx = 0, sy = 0;
      sh.pts.forEach(function(q){ sx += q[0]; sy += q[1]; });
      const n = sh.pts.length || 1;
      return [sx / n * H, sy / n * H];
    }
    // 字母位置：默认在顶点外侧 30px；单点没有方向时放右上；用户拖过就用拖动后的位置
    function labelAnchor(sh, idx, H, cx, cy){
      const q = sh.pts[idx];
      if (!q) return null;
      const p = [q[0] * H, q[1] * H];
      const d = unit(p, [cx, cy]);
      let dx = d.x * 30, dy = d.y * 30;
      if (Math.abs(d.x) < 0.02 && Math.abs(d.y) < 0.02){ dx = 24; dy = -28; }
      if (sh.type === "circle" && idx === 0){ dx = 32; dy = -32; }
      const off = sh.lblOff && sh.lblOff[idx];
      if (off){ dx = off[0] * H; dy = off[1] * H; }
      return [p[0] + dx, p[1] + dy];
    }

    // 垂线的直角小方块（画在垂足处）
    function drawPerpMark(sh, r, f){
      const H = r.height;
      const foot = [sh.pts[1][0] * H, sh.pts[1][1] * H];
      const q = [sh.pts[0][0] * H, sh.pts[0][1] * H];
      const toQ = unit(q, foot);
      const s = 12;
      ctx.setLineDash([]);
      ctx.strokeStyle = sh.c || "#ffd279";
      ctx.lineWidth = Math.max(1.2, (sh.w || 2.4) * f * 0.6);
      ctx.beginPath();
      ctx.moveTo(foot[0] + sh.dir[0] * s, foot[1] + sh.dir[1] * s);
      ctx.lineTo(foot[0] + sh.dir[0] * s + toQ.x * s, foot[1] + sh.dir[1] * s + toQ.y * s);
      ctx.lineTo(foot[0] + toQ.x * s, foot[1] + toQ.y * s);
      ctx.stroke();
    }

    // 圆 / 椭圆的半径标注
    function drawCircleDims(sh, r){
      const H = r.height;
      const a = [sh.pts[0][0] * H, sh.pts[0][1] * H], b = [sh.pts[1][0] * H, sh.pts[1][1] * H];
      const rr = Math.hypot(b[0] - a[0], b[1] - a[1]);
      ctx.save();
      ctx.setLineDash([5, 5]);
      ctx.strokeStyle = sh.c || "#ffd279";
      ctx.lineWidth = 1;
      ctx.beginPath(); ctx.moveTo(a[0], a[1]); ctx.lineTo(b[0], b[1]); ctx.stroke();
      ctx.setLineDash([]);
      ctx.fillStyle = sh.c || "#ffd279";
      ctx.font = "15px 'Microsoft YaHei UI', sans-serif";
      ctx.textAlign = "center";
      ctx.textBaseline = "middle";
      ctx.fillText("R=" + (rr / 32).toFixed(1), (a[0] + b[0]) / 2, (a[1] + b[1]) / 2 - 10);
      ctx.restore();
    }

    function unit(to, from){
      const dx = to[0] - from[0], dy = to[1] - from[1];
      const L = Math.hypot(dx, dy) || 1;
      return { x: dx / L, y: dy / L };
    }

    // 标注：顶点字母 / 边长 / 内角，外加直角小方块、等腰与等边的等长刻线
    function drawPolyMarks(sh, r, f){
      const H = r.height, n = sh.pts.length;
      if (!n) return;
      const px = sh.pts.map(function(q){ return [q[0] * H, q[1] * H]; });
      const col = sh.c || "#ffd279";
      let cx = 0, cy = 0;
      px.forEach(function(p){ cx += p[0]; cy += p[1]; });
      cx /= n; cy /= n;
      ctx.save();
      ctx.setLineDash([]);
      ctx.strokeStyle = col;
      ctx.fillStyle = col;
      ctx.lineWidth = Math.max(1.2, (sh.w || 2.4) * f * 0.6);

      if (sh.variant === "right" && n >= 3){
        const a = px[0], u = unit(px[1], a), v = unit(px[2], a), s = 15;
        ctx.beginPath();
        ctx.moveTo(a[0] + u.x * s, a[1] + u.y * s);
        ctx.lineTo(a[0] + u.x * s + v.x * s, a[1] + u.y * s + v.y * s);
        ctx.lineTo(a[0] + v.x * s, a[1] + v.y * s);
        ctx.stroke();
      }
      if (sh.variant === "equ" || sh.variant === "isc"){
        const edges = sh.variant === "equ" ? [[0, 1], [1, 2], [2, 0]] : [[1, 2], [2, 0]];
        edges.forEach(function(e){
          const p1 = px[e[0]], p2 = px[e[1]];
          const mx = (p1[0] + p2[0]) / 2, my = (p1[1] + p2[1]) / 2;
          const d = unit(p2, p1);
          ctx.beginPath();
          ctx.moveTo(mx - d.y * 7, my + d.x * 7);
          ctx.lineTo(mx + d.y * 7, my - d.x * 7);
          ctx.stroke();
        });
      }
      ctx.textAlign = "center";
      ctx.textBaseline = "middle";
      const lbl = sh.lbl || {};
      if (sh.letters || Object.keys(lbl).length){
        ctx.font = "700 28px 'Microsoft YaHei UI', sans-serif";
        for (let k = 0; k < n; k++){
          const t = lbl[k] !== undefined ? lbl[k] : (sh.letters ? String.fromCharCode(65 + (k % 26)) : "");
          if (!t) continue;
          const pos = labelAnchor(sh, k, H, cx, cy);
          if (pos) ctx.fillText(t, pos[0], pos[1]);
        }
      }
      if (sh.dims){
        ctx.font = "15px 'Microsoft YaHei UI', sans-serif";
        for (let k = 0; k < n; k++){
          const p1 = px[k], p2 = px[(k + 1) % n];
          const mx = (p1[0] + p2[0]) / 2, my = (p1[1] + p2[1]) / 2;
          const d = unit([mx, my], [cx, cy]);
          const L = (Math.hypot(p2[0] - p1[0], p2[1] - p1[1]) / 32).toFixed(1);
          ctx.fillText(L, mx + d.x * 13, my + d.y * 13);
        }
      }
      if (sh.angles && n >= 3){
        ctx.font = "15px 'Microsoft YaHei UI', sans-serif";
        for (let k = 0; k < n; k++){
          const p = px[k], q1 = px[(k + n - 1) % n], q2 = px[(k + 1) % n];
          const u = unit(q1, p), v = unit(q2, p);
          const dot = Math.max(-1, Math.min(1, u.x * v.x + u.y * v.y));
          const deg = Math.round(Math.acos(dot) * 180 / Math.PI);
          const a1 = Math.atan2(u.y, u.x);
          let delta = Math.atan2(v.y, v.x) - a1;
          while (delta > Math.PI) delta -= Math.PI * 2;
          while (delta < -Math.PI) delta += Math.PI * 2;
          const side = Math.min(Math.hypot(q1[0] - p[0], q1[1] - p[1]), Math.hypot(q2[0] - p[0], q2[1] - p[1]));
          const R = Math.max(14, Math.min(26, side * 0.32));
          ctx.beginPath();
          ctx.arc(p[0], p[1], R, a1, a1 + delta, delta < 0);
          ctx.stroke();
          const mid = a1 + delta / 2;
          ctx.fillText(deg + "°", p[0] + Math.cos(mid) * (R + 15), p[1] + Math.sin(mid) * (R + 15));
        }
      }
      ctx.restore();
    }

    // 函数图像：自带坐标轴（原点、单位刻度、x / y 正方向），按解析式逐像素采样
    function drawFunc(sh, r){
      const H = r.height;
      // 页面上有「坐标轴」就用它当基准：坐标系一移动，函数图像跟着走
      const base = funcBase(sh, H);
      const ox = base.ox, oy = base.oy, u = base.u, own = !!base.own;
      const f = sh.h ? clampN(H / sh.h, 0.5, 2.6) : 1;
      if (own) paintAxes(ox, oy, u, r);

      const fn = sh._fn || (sh._fn = safeCompile(sh.expr));
      if (!fn) return;
      ctx.strokeStyle = sh.c || "#ffd279";
      ctx.lineWidth = (sh.w || 2.4) * f;
      ctx.beginPath();
      let started = false, prevY = 0;
      for (let px = 0; px <= r.width; px += 2){
        const y = fn((px - ox) / u);
        if (!isFinite(y)){ started = false; continue; }
        const py = oy - y * u;
        if (py < -r.height * 2 || py > r.height * 3){ started = false; continue; }
        if (!started){ ctx.moveTo(px, py); started = true; }
        else if (Math.abs(py - prevY) > H * 0.7){ ctx.moveTo(px, py); }   // 渐近线断开
        else ctx.lineTo(px, py);
        prevY = py;
      }
      ctx.stroke();
      ctx.setLineDash([]);
    }
    function safeCompile(expr){ try { return compileExpr(expr); } catch(e){ return null; } }

    // 坐标轴（函数图和独立坐标系共用）：箭头、单位刻度、数字、原点 O
    // 颜色 + 透明度（区域填充用）
    function hexA(hex, a){
      const c = String(hex || "#ffd279").replace("#", "");
      const n = c.length === 3 ? c.split("").map(function(x){ return x + x; }).join("") : c;
      const r = parseInt(n.slice(0, 2), 16) || 255;
      const g = parseInt(n.slice(2, 4), 16) || 210;
      const b = parseInt(n.slice(4, 6), 16) || 121;
      return "rgba(" + r + "," + g + "," + b + "," + a + ")";
    }
    // 不等式区域：y > f(x) 填上方、y < f(x) 填下方；x > 常数 画竖线并填一侧
    function drawIneq(sh, r){
      const base = funcBase(sh, r.height);
      const dashed = sh.op === ">" || sh.op === "<";
      if (sh.axis === "x"){
        const X0 = base.ox + (sh.v || 0) * base.u;
        ctx.save();
        ctx.setLineDash([]);
        ctx.fillStyle = hexA(sh.c, 0.16);
        if (sh.op === ">" || sh.op === ">=") ctx.fillRect(X0, 0, Math.max(0, r.width - X0), r.height);
        else ctx.fillRect(0, 0, Math.max(0, Math.min(r.width, X0)), r.height);
        ctx.strokeStyle = sh.c || "#ffd279";
        ctx.lineWidth = Math.max(1.6, (sh.w || 3) * 0.55);
        ctx.setLineDash(dashed ? [8, 7] : []);
        ctx.beginPath();
        ctx.moveTo(X0, 0);
        ctx.lineTo(X0, r.height);
        ctx.stroke();
        ctx.restore();
        return;
      }
      const fn = sh._fn || (sh._fn = safeCompile(sh.expr));
      if (!fn) return;
      const above = sh.op === ">" || sh.op === ">=";
      ctx.save();
      ctx.setLineDash([]);
      ctx.fillStyle = hexA(sh.c, 0.16);
      for (let X = 0; X < r.width; X += 2){
        const y = fn((X - base.ox) / base.u);
        if (!isFinite(y)) continue;
        const Y = Math.max(-r.height, Math.min(r.height * 2, base.oy - y * base.u));
        // 屏幕上 y 轴向下：y>f 是曲线「上方」（屏幕 y 更小）
        if (above) ctx.fillRect(X, 0, 2, Math.max(0, Math.min(r.height, Y)));
        else ctx.fillRect(X, Math.max(0, Y), 2, r.height - Math.max(0, Y));
      }
      ctx.beginPath();
      ctx.strokeStyle = sh.c || "#ffd279";
      ctx.lineWidth = Math.max(1.6, (sh.w || 3) * 0.55);
      ctx.setLineDash(dashed ? [8, 7] : []);
      let started = false;
      for (let X = 0; X <= r.width; X += 2){
        const y = fn((X - base.ox) / base.u);
        if (!isFinite(y)){ started = false; continue; }
        const Y = base.oy - y * base.u;
        if (!started){ ctx.moveTo(X, Y); started = true; } else ctx.lineTo(X, Y);
      }
      ctx.stroke();
      ctx.restore();
    }
    function paintAxes(ox, oy, u, r, color){
      ctx.save();
      ctx.setLineDash([]);
      ctx.strokeStyle = color || "rgba(238,243,238,.45)";
      ctx.lineWidth = 1.4;
      ctx.beginPath();
      ctx.moveTo(0, oy); ctx.lineTo(r.width - 10, oy);
      ctx.moveTo(ox, r.height); ctx.lineTo(ox, 10);
      ctx.stroke();
      ctx.fillStyle = color || "rgba(238,243,238,.55)";
      ctx.beginPath();
      ctx.moveTo(r.width - 2, oy); ctx.lineTo(r.width - 13, oy - 5); ctx.lineTo(r.width - 13, oy + 5);
      ctx.fill();
      ctx.beginPath();
      ctx.moveTo(ox, 2); ctx.lineTo(ox - 5, 13); ctx.lineTo(ox + 5, 13);
      ctx.fill();
      ctx.font = "11px 'Microsoft YaHei UI', sans-serif";
      ctx.strokeStyle = "rgba(238,243,238,.35)";
      ctx.fillStyle = "rgba(238,243,238,.55)";
      ctx.textBaseline = "top";
      for (let n = -40; n <= 40; n++){
        if (!n) continue;
        const gx = ox + n * u, gy = oy - n * u;
        if (gx > 8 && gx < r.width - 14){
          ctx.beginPath(); ctx.moveTo(gx, oy - 4); ctx.lineTo(gx, oy + 4); ctx.stroke();
          if (Math.abs(n) <= 6){ ctx.textAlign = "center"; ctx.fillText(String(n), gx, oy + 7); }
        }
        if (gy > 14 && gy < r.height - 8){
          ctx.beginPath(); ctx.moveTo(ox - 4, gy); ctx.lineTo(ox + 4, gy); ctx.stroke();
          if (Math.abs(n) <= 6){ ctx.textAlign = "right"; ctx.fillText(String(n), ox - 7, gy - 6); }
        }
      }
      ctx.textAlign = "left";
      ctx.fillText("O", ox + 4, oy + 6);
      ctx.fillText("x", r.width - 16, oy + 8);
      ctx.fillText("y", ox + 8, 4);
      ctx.textAlign = "center";
      ctx.restore();
    }

    // 独立的坐标系图元（可以单独摆，也可以被「坐标」标注用）
    function drawAxes(sh, r){
      const H = r.height;
      const ox = sh.pts[0][0] * H, oy = sh.pts[0][1] * H, u = (sh.u || 0.05) * H;
      if (sh.grid !== false){
        ctx.save();
        ctx.setLineDash([]);
        ctx.strokeStyle = "rgba(238,243,238,.10)";
        ctx.lineWidth = 1;
        ctx.beginPath();
        for (let n = -60; n <= 60; n++){
          const gx = ox + n * u, gy = oy - n * u;
          if (gx >= 0 && gx <= r.width){ ctx.moveTo(gx, 0); ctx.lineTo(gx, r.height); }
          if (gy >= 0 && gy <= r.height){ ctx.moveTo(0, gy); ctx.lineTo(r.width, gy); }
        }
        ctx.stroke();
        ctx.restore();
      }
      paintAxes(ox, oy, u, r, sh.c === "#eef3ee" ? "rgba(238,243,238,.6)" : sh.c);
      // 选中坐标系后，x 轴上的「1」手柄可以拖：放大 / 缩小单位长度
      if (isSelected(sh)) drawUnitHandle(ox, oy, u);
    }
    // 单位长度手柄（坐标系 / 数轴共用）
    function drawUnitHandle(ox, oy, u){
      const hx = ox + u, hy = oy;
      ctx.save();
      ctx.setLineDash([]);
      ctx.beginPath();
      ctx.moveTo(ox, oy);
      ctx.lineTo(hx, hy);
      ctx.strokeStyle = "rgba(255,210,121,.85)";
      ctx.lineWidth = 2;
      ctx.stroke();
      ctx.beginPath();
      ctx.arc(hx, hy, 10, 0, Math.PI * 2);
      ctx.fillStyle = "rgba(255,210,121,.95)";
      ctx.fill();
      ctx.lineWidth = 2;
      ctx.strokeStyle = "#ffffff";
      ctx.stroke();
      ctx.fillStyle = "#1b1b1b";
      ctx.font = "700 12px 'Microsoft YaHei UI', sans-serif";
      ctx.textAlign = "center";
      ctx.textBaseline = "middle";
      ctx.fillText("1", hx, hy);
      ctx.restore();
    }
    // 数轴：一条带箭头、刻度、数字的横轴（一维，不做坐标换算）
    function drawNumberLine(sh, r){
      const H = r.height;
      const ox = sh.pts[0][0] * H, oy = sh.pts[0][1] * H, u = (sh.u || 0.05) * H;
      const col = sh.c === "#eef3ee" ? "rgba(238,243,238,.8)" : sh.c;
      ctx.save();
      ctx.setLineDash([]);
      ctx.strokeStyle = col;
      ctx.lineWidth = Math.max(1.4, (sh.w || 2) * (sh.h ? clampN(H / sh.h, 0.5, 2.6) : 1));
      ctx.beginPath();
      ctx.moveTo(0, oy);
      ctx.lineTo(r.width - 10, oy);
      ctx.stroke();
      ctx.fillStyle = col;
      ctx.beginPath();
      ctx.moveTo(r.width - 2, oy);
      ctx.lineTo(r.width - 13, oy - 5);
      ctx.lineTo(r.width - 13, oy + 5);
      ctx.fill();
      ctx.font = "12px 'Microsoft YaHei UI', sans-serif";
      ctx.textAlign = "center";
      ctx.textBaseline = "top";
      for (let n = -60; n <= 60; n++){
        const gx = ox + n * u;
        if (gx < 4 || gx > r.width - 18) continue;
        ctx.beginPath();
        ctx.moveTo(gx, oy - 5);
        ctx.lineTo(gx, oy + 5);
        ctx.stroke();
        if (Math.abs(n) <= 8) ctx.fillText(String(n), gx, oy + 7);
      }
      ctx.textAlign = "left";
      ctx.fillText("x", r.width - 16, oy + 8);
      ctx.restore();
      if (isSelected(sh)) drawUnitHandle(ox, oy, u);
    }
    function unitHandlePos(sh, H){
      return [sh.pts[0][0] * H + (sh.u || 0.05) * H, sh.pts[0][1] * H];
    }
    function pageAxes(){
      const list = pageShapes().filter(function(s){ return s.type === "axes"; });
      return list.length ? list[0] : null;
    }
    // 函数图的坐标系基准：优先页面上已有的「坐标轴」图元，没有才用自己的
    function funcBase(sh, H){
      const ax = pageAxes();
      if (ax) return { ox: ax.pts[0][0] * H, oy: ax.pts[0][1] * H, u: (ax.u || 0.05) * H };
      return { ox: sh.o[0] * H, oy: sh.o[1] * H, u: (sh.u || 0.05) * H, own: true };
    }
    // 顶点坐标：按页面上第一个坐标系换算
    function drawCoords(sh, r){
      if (!sh.coord || sh.type === "axes" || sh.type === "func") return;
      const ax = pageAxes();
      if (!ax || !sh.pts.length) return;
      const H = r.height;
      const ox = ax.pts[0][0] * H, oy = ax.pts[0][1] * H, u = (ax.u || 0.05) * H;
      if (!u) return;
      const fmt = function(v){
        const t = Math.abs(v) < 0.05 ? 0 : v;
        return (Math.round(t * 10) / 10).toFixed(1).replace(/\.0$/, "");
      };
      ctx.save();
      ctx.setLineDash([]);
      ctx.fillStyle = sh.c || "#ffd279";
      ctx.font = "700 15px 'Microsoft YaHei UI', sans-serif";
      ctx.textAlign = "left";
      ctx.textBaseline = "middle";
      // 圆只标圆心，椭圆的外框角点没有数学意义（焦点坐标后面再单独做）
      const list = sh.type === "circle" ? [sh.pts[0]] : (sh.type === "ellipse" ? [] : sh.pts);
      list.forEach(function(q){
        const px = q[0] * H, py = q[1] * H;
        ctx.fillText("(" + fmt((px - ox) / u) + ", " + fmt((oy - py) / u) + ")", px + 12, py + 18);
      });
      ctx.restore();
    }

    // 选中图元后显示顶点手柄：手柄够大，手指也好拖
    function drawHandles(sh, r){
      if (sh.type === "func") return;   // 函数图整体拖动，不给顶点手柄
      const H = r.height;
      ctx.setLineDash([]);
      sh.pts.forEach(function(p){
        const x = p[0] * H, y = p[1] * H;
        ctx.beginPath();
        ctx.arc(x, y, 8.5, 0, Math.PI * 2);
        ctx.fillStyle = "#ffffff";
        ctx.fill();
        ctx.lineWidth = 2;
        ctx.strokeStyle = "#ffd279";
        ctx.stroke();
      });
    }

    function segDist(px, py, ax, ay, bx, by){
      const dx = bx - ax, dy = by - ay;
      const len2 = dx * dx + dy * dy;
      let t = len2 ? ((px - ax) * dx + (py - ay) * dy) / len2 : 0;
      t = Math.max(0, Math.min(1, t));
      return Math.hypot(px - (ax + t * dx), py - (ay + t * dy));
    }
    function lineDist(px, py, ax, ay, bx, by, ray){
      const dx = bx - ax, dy = by - ay;
      const L = Math.hypot(dx, dy) || 1;
      let t = ((px - ax) * dx + (py - ay) * dy) / L;
      if (ray && t < 0) t = 0;
      return Math.hypot(px - (ax + dx / L * t), py - (ay + dy / L * t));
    }
    function shapeDist(sh, px, py, H){
      const P = function(k){ const q = sh.pts[k] || sh.pts[0]; return [q[0] * H, q[1] * H]; };
      const a = P(0), b = P(1);
      if (sh.type === "point") return Math.hypot(px - a[0], py - a[1]);
      if (sh.type === "circle"){
        const rr = Math.hypot(b[0] - a[0], b[1] - a[1]);
        return Math.abs(Math.hypot(px - a[0], py - a[1]) - rr);
      }
      if (sh.type === "ellipse"){
        const cx = (a[0] + b[0]) / 2, cy = (a[1] + b[1]) / 2;
        const rx = Math.max(1, Math.abs(b[0] - a[0]) / 2), ry = Math.max(1, Math.abs(b[1] - a[1]) / 2);
        const d = Math.hypot((px - cx) / rx, (py - cy) / ry);
        return Math.abs(d - 1) * Math.min(rx, ry);
      }
      if (sh.type === "line") return lineDist(px, py, a[0], a[1], b[0], b[1], false);
      if (sh.type === "ray") return lineDist(px, py, a[0], a[1], b[0], b[1], true);
      if (sh.type === "axes"){
        // 坐标系：点两条轴线或原点都能选中（网格线不算）
        return Math.min(Math.abs(py - a[1]), Math.abs(px - a[0]), Math.hypot(px - a[0], py - a[1]));
      }
      if (sh.type === "numberline"){
        return Math.min(Math.abs(py - a[1]), Math.hypot(px - a[0], py - a[1]));
      }
      if (sh.type === "func") return funcDist(sh, px, py, H);
      if (sh.type === "poly" || sh.type === "triangle"){
        let best = Infinity;
        for (let k = 0; k < sh.pts.length; k++){
          const q1 = P(k), q2 = P((k + 1) % sh.pts.length);
          best = Math.min(best, segDist(px, py, q1[0], q1[1], q2[0], q2[1]));
        }
        return best;
      }
      return segDist(px, py, a[0], a[1], b[0], b[1]);
    }
    function funcDist(sh, px, py, H){
      const r = rect();
      const fn = sh._fn || (sh._fn = safeCompile(sh.expr));
      if (!fn) return Infinity;
      const base = funcBase(sh, H);
      const ox = base.ox, oy = base.oy, u = base.u;
      let best = Infinity;
      for (let x = -ox; x <= r.width - ox; x += 6){
        const y = fn(x / u);
        if (!isFinite(y)) continue;
        best = Math.min(best, Math.hypot(px - (ox + x), py - (oy - y * u)));
      }
      return best;
    }
    // 命中：取最近的那个图形（多条函数曲线叠在一起时点哪条选哪条）
    function hitShape(p){
      const r = rect(), H = r.height, px = p[0] * H, py = p[1] * H;
      const tol = Math.max(12, H * 0.024);
      const list = shapes();
      let best = null, bd = tol;
      for (let k = list.length - 1; k >= 0; k--){
        const d = shapeDist(list[k], px, py, H);
        if (d <= bd){ bd = d; best = list[k]; }
      }
      return best;
    }
    function hitHandle(sh, p){
      if (!sh || sh.type === "func") return -1;
      const H = rect().height, px = p[0] * H, py = p[1] * H;
      for (let k = 0; k < sh.pts.length; k++){
        if (Math.hypot(sh.pts[k][0] * H - px, sh.pts[k][1] * H - py) <= 16) return k;
      }
      return -1;
    }
    // 吸附：先吸已有图元的顶点，再吸线段中点 / 交点，开着网格时最后吸网格
    function snapPoint(p){
      const r = rect(), H = r.height || 1;
      const px = p[0] * H, py = p[1] * H;
      let best = null, bd = Math.max(12, H * 0.022);
      shapes().forEach(function(sh){
        sh.pts.forEach(function(q){
          const d = Math.hypot(q[0] * H - px, q[1] * H - py);
          if (d < bd){ bd = d; best = [q[0], q[1]]; }
        });
      });
      if (!best){
        let bd2 = Math.max(10, H * 0.018);
        snapExtras(H).forEach(function(q){
          const d = Math.hypot(q[0] * H - px, q[1] * H - py);
          if (d < bd2){ bd2 = d; best = q; }
        });
      }
      if (!best){
        // 落在线上的任意位置也不落下：投影到最近的边
        let bd3 = Math.max(10, H * 0.018);
        const probe = projOnShapes(px, py, H);
        if (probe){
          const d = Math.hypot(probe[0] * H - px, probe[1] * H - py);
          if (d < bd3) best = probe;
        }
      }
      if (best) return best;
      if (prefs.grid){
        const g = 32;
        return [Math.round(px / g) * g / H, Math.round(py / g) * g / H];
      }
      return p;
    }
    // 把点投影到最近的边上（线段范围内 / 直线射线按类型裁剪），返回归一化坐标
    function projOnShapes(px, py, H){
      let best = null, bd = Infinity;
      const proj = function(a, b, kind){
        const dx = b[0] - a[0], dy = b[1] - a[1];
        const L2 = dx * dx + dy * dy || 1;
        let t = ((px - a[0]) * dx + (py - a[1]) * dy) / L2;
        if (kind === "segment") t = Math.max(0, Math.min(1, t));
        if (kind === "ray") t = Math.max(0, t);
        const q = [a[0] + t * dx, a[1] + t * dy];
        const d = Math.hypot(q[0] - px, q[1] - py);
        if (d < bd){ bd = d; best = [q[0] / H, q[1] / H]; }
      };
      shapes().forEach(function(sh){
        if (sh.type === "segment" || sh.type === "line" || sh.type === "ray"){
          proj([sh.pts[0][0] * H, sh.pts[0][1] * H], [sh.pts[1][0] * H, sh.pts[1][1] * H], sh.type);
        } else if (sh.type === "poly" || sh.type === "triangle"){
          for (let k = 0; k < sh.pts.length; k++){
            const q1 = sh.pts[k], q2 = sh.pts[(k + 1) % sh.pts.length];
            proj([q1[0] * H, q1[1] * H], [q2[0] * H, q2[1] * H], "segment");
          }
        } else if (sh.type === "func"){
          // 函数曲线：按屏幕采样取最近的一点
          const fn = sh._fn || (sh._fn = safeCompile(sh.expr));
          if (!fn) return;
          const base = funcBase(sh, H);
          for (let X = 0; X <= rect().width; X += 3){
            const y = fn((X - base.ox) / base.u);
            if (!isFinite(y)) continue;
            const qx = X, qy = base.oy - y * base.u;
            const d = Math.hypot(qx - px, qy - py);
            if (d < bd){ bd = d; best = [qx / H, qy / H]; }
          }
        }
      });
      return best;
    }

    // 候选吸附点：所有边的中点 + 线 / 线交点（M3 轻约束的基础）
    function snapExtras(H){
      const list = [], segs = [];
      shapes().forEach(function(sh){
        if (sh.type === "segment" || sh.type === "line" || sh.type === "ray"){
          segs.push({ a: [sh.pts[0][0] * H, sh.pts[0][1] * H], b: [sh.pts[1][0] * H, sh.pts[1][1] * H], bound: sh.type });
        } else if (sh.type === "poly"){
          for (let k = 0; k < sh.pts.length; k++){
            const q1 = sh.pts[k], q2 = sh.pts[(k + 1) % sh.pts.length];
            segs.push({ a: [q1[0] * H, q1[1] * H], b: [q2[0] * H, q2[1] * H], bound: "segment" });
          }
        }
      });
      segs.forEach(function(s){ list.push([(s.a[0] + s.b[0]) / 2 / H, (s.a[1] + s.b[1]) / 2 / H]); });
      for (let i = 0; i < segs.length; i++){
        for (let j = i + 1; j < segs.length; j++){
          const q = crossPoint(segs[i], segs[j]);
          if (q) list.push([q[0] / H, q[1] / H]);
        }
      }
      return list;
    }
    function crossPoint(s1, s2){
      const x1 = s1.a[0], y1 = s1.a[1], x2 = s1.b[0], y2 = s1.b[1];
      const x3 = s2.a[0], y3 = s2.a[1], x4 = s2.b[0], y4 = s2.b[1];
      const den = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4);
      if (Math.abs(den) < 1e-9) return null;
      const t = ((x1 - x3) * (y3 - y4) - (y1 - y3) * (x3 - x4)) / den;
      const u = ((x1 - x3) * (y1 - y2) - (y1 - y3) * (x1 - x2)) / den;
      if (!inBound(s1.bound, t) || !inBound(s2.bound, u)) return null;
      return [x1 + t * (x2 - x1), y1 + t * (y2 - y1)];
    }
    function inBound(kind, t){
      if (kind === "line") return true;
      if (kind === "ray") return t >= -0.001;
      return t >= -0.001 && t <= 1.001;
    }
    // 拖拽成图：矩形 / 正方形 / 椭圆按外接框生成，其余按两点
    function buildDragShape(type, a, b){
      const x0 = Math.min(a[0], b[0]), x1 = Math.max(a[0], b[0]);
      const y0 = Math.min(a[1], b[1]), y1 = Math.max(a[1], b[1]);
      if (type === "rect")
        return { type: "poly", variant: "rect", pts: [[x0, y0], [x1, y0], [x1, y1], [x0, y1]] };
      if (type === "square"){
        const side = Math.max(Math.abs(b[0] - a[0]), Math.abs(b[1] - a[1]));
        const sx = b[0] >= a[0] ? 1 : -1, sy = b[1] >= a[1] ? 1 : -1;
        return { type: "poly", variant: "square",
                 pts: [[a[0], a[1]], [a[0] + sx * side, a[1]],
                       [a[0] + sx * side, a[1] + sy * side], [a[0], a[1] + sy * side]] };
      }
      if (type === "ellipse") return { type: "ellipse", pts: [[x0, y0], [x1, y1]] };
      return { type: type, pts: [a, b] };
    }

    // 点顶点成图：按工具类型补上约束（等腰 / 等边 / 直角 / 平行四边形 / 梯形）
    function constrainShape(type, pts){
      if ((type === "rect" || type === "square") && pts.length >= 2){
        // 矩形 / 正方形也支持「点两下」：第一个点一个角，第二个点定对角 / 边长方向
        const a = pts[0], b = pts[1];
        if (type === "rect"){
          const x0 = Math.min(a[0], b[0]), x1 = Math.max(a[0], b[0]);
          const y0 = Math.min(a[1], b[1]), y1 = Math.max(a[1], b[1]);
          return [[x0, y0], [x1, y0], [x1, y1], [x0, y1]];
        }
        const dx = b[0] - a[0], dy = b[1] - a[1];
        const side = Math.max(Math.abs(dx), Math.abs(dy));
        const sx = dx >= 0 ? 1 : -1, sy = dy >= 0 ? 1 : -1;
        return [[a[0], a[1]], [a[0] + sx * side, a[1]],
                [a[0] + sx * side, a[1] + sy * side], [a[0], a[1] + sy * side]];
      }
      if ((type === "isc") && pts.length >= 3){
        // 顶点必须落在底边的中垂线上，否则三边不等（底边斜着时尤其明显）
        const a = pts[0], b = pts[1], c = pts[2];
        const mx = (a[0] + b[0]) / 2, my = (a[1] + b[1]) / 2;
        const dx = b[0] - a[0], dy = b[1] - a[1];
        const len = Math.hypot(dx, dy) || 1;
        const ux = -dy / len, uy = dx / len;          // 底边的垂直方向
        const t = (c[0] - mx) * ux + (c[1] - my) * uy; // 手指点的高度投影
        return [a, b, [mx + ux * t, my + uy * t]];
      }
      if (type === "equ" && pts.length >= 3){
        const a = pts[0], b = pts[1], c = pts[2];
        const mx = (a[0] + b[0]) / 2, my = (a[1] + b[1]) / 2;
        const dx = b[0] - a[0], dy = b[1] - a[1];
        const len = Math.hypot(dx, dy) || 1;
        const k = Math.sqrt(3) / 2 * len;
        const p1 = [mx - dy / len * k, my + dx / len * k];
        const p2 = [mx + dy / len * k, my - dx / len * k];
        const d1 = Math.hypot(p1[0] - c[0], p1[1] - c[1]);
        const d2 = Math.hypot(p2[0] - c[0], p2[1] - c[1]);
        return [a, b, d1 <= d2 ? p1 : p2];
      }
      if (type === "right" && pts.length >= 3){
        const a = pts[0], b = pts[1], c = pts[2];
        const dx = b[0] - a[0], dy = b[1] - a[1];
        const len2 = dx * dx + dy * dy || 1;
        const t = ((c[0] - a[0]) * (-dy) + (c[1] - a[1]) * dx) / len2;
        return [a, b, [a[0] - dy * t, a[1] + dx * t]];
      }
      if (type === "parallelogram" && pts.length >= 3){
        const a = pts[0], b = pts[1], c = pts[2];
        return [a, b, c, [a[0] + c[0] - b[0], a[1] + c[1] - b[1]]];
      }
      if (type === "trapezoid" && pts.length >= 3){
        const a = pts[0], b = pts[1], c = pts[2];
        return [a, b, c, [c[0] + (a[0] - b[0]) * 0.6, c[1] + (a[1] - b[1]) * 0.6]];
      }
      return pts;
    }

    // 拖完顶点仍保持图形性质：等腰 / 等边 / 直角 / 平行四边形 / 梯形 / 矩形 / 正方形
    function keepConstraint(sh, vi){
      if (sh.type !== "poly") return;
      const v = sh.variant, p = sh.pts;
      if ((v === "rect" || v === "square") && p.length === 4){
        const o = p[(vi + 2) % 4];                 // 对角顶点不动，另两个角跟着重建
        let dx = p[vi][0] - o[0], dy = p[vi][1] - o[1];
        if (v === "square"){
          const side = Math.max(Math.abs(dx), Math.abs(dy));
          dx = (dx >= 0 ? 1 : -1) * side;
          dy = (dy >= 0 ? 1 : -1) * side;
        }
        const x0 = Math.min(o[0], o[0] + dx), x1 = Math.max(o[0], o[0] + dx);
        const y0 = Math.min(o[1], o[1] + dy), y1 = Math.max(o[1], o[1] + dy);
        sh.pts = [[x0, y0], [x1, y0], [x1, y1], [x0, y1]];
        return;
      }
      if (v === "parallelogram" && p.length === 4){
        if (vi === 3) sh.pts[2] = [p[1][0] + p[3][0] - p[0][0], p[1][1] + p[3][1] - p[0][1]];
        else sh.pts = constrainShape(v, p.slice());
        return;
      }
      if (v === "trapezoid" && p.length === 4){
        const ax = p[0][0] - p[1][0], ay = p[0][1] - p[1][1];
        const L2 = ax * ax + ay * ay || 1;
        // 拖 D 的时候保留用户选的比例；拖其它顶点就回到 0.6 倍
        const lam = vi === 3
          ? ((p[3][0] - p[2][0]) * ax + (p[3][1] - p[2][1]) * ay) / L2
          : 0.6;
        sh.pts[3] = [p[2][0] + lam * ax, p[2][1] + lam * ay];
        return;
      }
      if (v === "isc" || v === "equ" || v === "right") sh.pts = constrainShape(v, p.slice());
    }

    // 高度变了：整体等比缩放（宽度变化不触发，手写就钉在原处）
    function scalePts(list, s){
      list.forEach(function(st){
        st.pts = st.pts.map(function(p){ return [p[0] * s, p[1] * s]; });
      });
    }
    // 只有「宽度变了」（窗口缩放 / 版式切换）才等比缩放笔画。
    // 逐条登场只会让页面变高、宽度不变：这时缩放会让批注整体往下漂，必须跳过。
    function rebase(hNew, wNew){
      const hOld = refHeight || hNew;
      const wOld = refWidth || wNew;
      refHeight = hNew;
      refWidth = wNew;
      if (Math.abs(wNew - wOld) < 0.6) return;
      if (!hOld || Math.abs(hNew - hOld) < 0.6) return;
      const s = hNew / hOld;
      scalePts(doc().strokes, s);
      scalePts(doc().shapes, s);
      histOf().snaps.forEach(function(snap){
        scalePts(snap.strokes, s);
        scalePts(snap.shapes, s);
      });
    }

    function size(){
      if (!canvas || !ctx) return;
      const r = rect();
      if (!r.width || !r.height) return;
      const k = dpr();
      canvas.width = Math.round(r.width * k);
      canvas.height = Math.round(r.height * k);
      rebase(r.height, r.width);
      paint();
    }

    function norm(e){
      const r = rect();
      const h = r.height || 1;
      const sy = scrollPx(h);
      // 手写坐标按「高度」归一化；书写区上移后，可视范围整体落在 sy/h ～ sy/h + 1 之间
      return [clampN((e.clientX - r.left) / h, 0, 2),
              clampN((e.clientY - r.top + sy) / h, sy / h - 0.3, sy / h + 1.5)];
    }
    function boxOf(list){
      let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
      list.forEach(function(st){
        st.pts.forEach(function(p){
          if (p[0] < x0) x0 = p[0];
          if (p[0] > x1) x1 = p[0];
          if (p[1] < y0) y0 = p[1];
          if (p[1] > y1) y1 = p[1];
        });
      });
      return isFinite(x0) ? [x0, y0, x1, y1] : null;
    }
    function inPoly(p, poly){
      let inside = false;
      for (let a = 0, b = poly.length - 1; a < poly.length; b = a++){
        const pa = poly[a], pb = poly[b];
        if ((pa[1] > p[1]) !== (pb[1] > p[1]) &&
            p[0] < (pb[0] - pa[0]) * (p[1] - pa[1]) / (pb[1] - pa[1]) + pa[0]) inside = !inside;
      }
      return inside;
    }
    function inSel(p){
      if (!sel || !sel.box) return false;
      const b = sel.box;
      return p[0] >= b[0] - 0.02 && p[0] <= b[2] + 0.02 && p[1] >= b[1] - 0.02 && p[1] <= b[3] + 0.02;
    }
    function finishLasso(){
      const poly = lasso;
      lasso = null;
      if (!poly || poly.length < 3){ paint(); return; }
      const ids = [], chosen = [];
      strokes().forEach(function(st, idx){
        let inside = 0;
        st.pts.forEach(function(p){ if (inPoly(p, poly)) inside++; });
        if (st.pts.length && inside / st.pts.length >= 0.5){ ids.push(idx); chosen.push(st); }
      });
      sel = ids.length ? { ids: ids, strokes: chosen, box: boxOf(chosen) } : null;
      setHint(sel ? "拖动移动 · 两指缩放 · 点空白处取消" : "没圈住手写，再圈一次");
      paint();
    }
    function beginDrag(p){ drag = { base: snapStrokes(sel.strokes), start: p }; }
    function moveDrag(p){
      const dx = p[0] - drag.start[0], dy = p[1] - drag.start[1];
      sel.strokes.forEach(function(st, k){
        const b = drag.base[k];
        st.pts = b.pts.map(function(q){ return [q[0] + dx, q[1] + dy]; });
      });
      sel.box = boxOf(sel.strokes);
      paint();
    }
    function beginPinch(){
      const arr = Array.from(touches.values());
      if (arr.length < 2) return;
      const d = Math.hypot(arr[1].x - arr[0].x, arr[1].y - arr[0].y) || 1;
      const b = sel.box || [0, 0, 0, 0];
      pinch = { base: snapStrokes(sel.strokes), start: d, center: [(b[0] + b[2]) / 2, (b[1] + b[3]) / 2] };
    }
    function movePinch(){
      const arr = Array.from(touches.values());
      if (arr.length < 2) return;
      const d = Math.hypot(arr[1].x - arr[0].x, arr[1].y - arr[0].y) || 1;
      const f = clampN(d / pinch.start, 0.25, 4);
      const c = pinch.center;
      sel.strokes.forEach(function(st, k){
        const b = pinch.base[k];
        st.pts = b.pts.map(function(q){ return [c[0] + (q[0] - c[0]) * f, c[1] + (q[1] - c[1]) * f]; });
        st.h = b.h ? b.h / f : 0;
      });
      sel.box = boxOf(sel.strokes);
      paint();
    }

    // 橡皮：点一下或划一下，把附近的整笔擦掉；碰到几何图元也一起删（可撤销）
    // 擦头：竖长的圆角矩形（22×38 半宽半高 = 44×76），比原来的 28px 圆圈大得多，
    // 一体机上抹一下能擦掉一整行；改了这里要同步 CSS 的 .eraser-dot
    const ERASE_HW = 22, ERASE_HH = 38;
    function eraseAt(p){
      const r = rect();
      const x = p[0] * r.height, y = p[1] * r.height;
      const list = strokes();
      let hit = false;
      for (let k = list.length - 1; k >= 0; k--){
        const st = list[k];
        for (let n = 0; n < st.pts.length; n++){
          const dx = Math.abs(st.pts[n][0] * r.height - x);
          const dy = Math.abs(st.pts[n][1] * r.height - y);
          if (dx <= ERASE_HW && dy <= ERASE_HH){ list.splice(k, 1); hit = true; break; }
        }
      }
      const sl = shapes();
      const gone = [];
      for (let k = sl.length - 1; k >= 0; k--){
        if (shapeDist(sl[k], x, y, r.height) <= 26){
          if (sl[k] === selShape) selShape = null;
          gone.push(sl[k].id);
          sl.splice(k, 1);
          hit = true;
        }
      }
      if (gone.length) pruneHosted(gone);
      if (hit) paint();
      return hit;
    }

    // ── 画图：拖一下成图（线段 / 圆 / 矩形…），或一个个点顶点（三角形 / 四边形…） ──
    function geoDown(p){
      // 切到别的工具时，清掉没做完的平移 / 旋转
      if (geoTool !== "translate" && geoTool !== "rotate" && xform) xform = null;
      if (geoTool === "scaleUp" || geoTool === "scaleDown"){
        scaleSelection(geoTool === "scaleUp" ? 1.25 : 0.8);
        return;
      }
      if (geoTool === "symmetry"){
        const pick = pickLine(p);
        if (!pick){ toast("点一条对称轴（线段、直线或坐标轴）"); return; }
        const a = pick.a, b = pick.b;
        const dx = b[0] - a[0], dy = b[1] - a[1];
        const L2 = dx * dx + dy * dy || 1;
        applyTransform(function(q){
          const t = ((q[0] - a[0]) * dx + (q[1] - a[1]) * dy) / L2;
          const fx = a[0] + t * dx, fy = a[1] + t * dy;
          return [2 * fx - q[0], 2 * fy - q[1]];
        }, "轴对称");
        return;
      }
      if (geoTool === "central"){
        const c = snapPoint(p), H = rect().height || 1;
        const cx = c[0] * H, cy = c[1] * H;
        applyTransform(function(q){ return [2 * cx - q[0], 2 * cy - q[1]]; }, "中心对称");
        return;
      }
      if (geoTool === "translate" || geoTool === "rotate"){
        const H = rect().height || 1;
        if (!xform){
          xform = { kind: geoTool, start: p };
          paint();
          toast(geoTool === "translate" ? "再点一下：确定平移的方向和距离"
                                        : "再点一下：确定旋转角度（右边 0°，逆时针为正）");
          return;
        }
        const s = xform.start;
        xform = null;
        if (geoTool === "translate"){
          const dx = (p[0] - s[0]) * H, dy = (p[1] - s[1]) * H;
          applyTransform(function(q){ return [q[0] + dx, q[1] + dy]; }, "平移");
        } else {
          const cx = s[0] * H, cy = s[1] * H;
          const ang = Math.atan2(-(p[1] - s[1]) * H, (p[0] - s[0]) * H);
          const cos = Math.cos(ang), sin = Math.sin(ang);
          applyTransform(function(q){
            const X = q[0] - cx, Y = cy - q[1];          // 换成数学坐标（y 向上）
            return [cx + X * cos - Y * sin, cy - (X * sin + Y * cos)];
          }, "旋转 " + Math.round(ang * 180 / Math.PI) + "°");
        }
        return;
      }
      if (geoTool === "select"){
        // 坐标系 / 数轴选中时：拖 x 轴上的「1」手柄可以放大 / 缩小单位长度
        if (selShape && (selShape.type === "axes" || selShape.type === "numberline")){
          const H0 = rect().height || 1;
          const hp = unitHandlePos(selShape, H0);
          if (Math.hypot(p[0] * H0 - hp[0], p[1] * H0 - hp[1]) <= 24){
            geoDrag = { shape: selShape, unit: true, start: p };
            paint();
            return;
          }
        }
        // 先看是不是点在字母上：字母可以直接拖走，解决标签压线看不清
        const lh = hitLabel(p);
        if (lh){
          const H0 = rect().height || 1;
          const base = (lh.shape.lblOff && lh.shape.lblOff[lh.index])
            ? lh.shape.lblOff[lh.index].slice()
            : [lh.pos[0] / H0 - lh.shape.pts[lh.index][0], lh.pos[1] / H0 - lh.shape.pts[lh.index][1]];
          lblDrag = { shape: lh.shape, index: lh.index, start: p, base: base };
          selShape = lh.shape;
          selSet = [lh.shape];
          selEdge = null;
          paint();
          return;
        }
        const hit = hitShape(p);
        if (hit && selSet.length > 1 && selSet.indexOf(hit) >= 0){
          // 已框选一组：点在组内任意图形上 → 整组一起拖
          selShape = hit;
          selEdge = null;
          geoDrag = { shape: hit, vertex: -1, start: p, base: null,
                      group: selSet.map(function(sh){ return snapShapes([sh])[0]; }) };
        } else if (hit){
          selShape = hit;
          selSet = [hit];
          selEdge = edgeOf(hit, p);
          if (hit.type === "func") toast("已选中 " + hit.expr);
          const vi = hitHandle(hit, p);
          geoDrag = { shape: hit, vertex: vi, start: p, base: snapShapes([hit])[0] };
        } else {
          selShape = null;
          selEdge = null;
          selSet = [];
          boxSel = { start: p, cur: p };   // 空白处拖出矩形框 = 框选
        }
        paint();
        if (window.__inkSelect) window.__inkSelect();
        return;
      }
      if (geoTool === "perp" || geoTool === "para" || geoTool === "mid" ||
          geoTool === "foot" || geoTool === "mirror"){
        constructTool(p);
        return;
      }
      if (geoTool === "centroid" || geoTool === "incenter" ||
          geoTool === "circumcenter" || geoTool === "orthocenter"){
        const tri = triAt(p);
        if (!tri){ toast("先点一个三角形（三条边）"); return; }
        const c = centerOf(tri, geoTool);
        if (!c){ toast("这个三角形算不出这个心"); return; }
        newShape({ type: "point", variant: geoTool, c: tri.c, w: tri.w,
                   pts: [c], host: { id: tri.id, kind: geoTool } });
        commit(); paint();
        toast("已标出" + ({ centroid: "重心", incenter: "内心",
                             circumcenter: "外心", orthocenter: "垂心" })[geoTool] + "（跟着三角形走）");
        return;
      }
      if (geoTool === "median" || geoTool === "alt" || geoTool === "bis"){
        const tri = triAt(p);
        if (!tri){ toast("先点一个三角形（三条边），再点中线 / 高 / 角平分线"); return; }
        makeDerived(geoTool, tri);
        commit(); paint();
        toast(geoTool === "median" ? "已画出三条中线（跟着三角形走）" :
              geoTool === "alt" ? "已画出三条高（跟着三角形走）" : "已画出三条角平分线（跟着三角形走）");
        return;
      }
      if (geoTool === "cross"){ crossTool(p); return; }
      if (geoTool === "join"){ joinTap(p); return; }
      if (geoTool === "letter"){
        labelTap(p);
        return;
      }
      if (TWO_POINT[geoTool]){
        twoPointDown(p);
        return;
      }
      if (DRAG_TOOLS[geoTool]){
        geoNew = buildDragShape(geoTool, p, p);
        paint();
        return;
      }
      tapAdd(p);
    }
    // 两点图形：第一下点起点（等第二下），第二下点终点；中途拖动则直接成图
    function twoPointDown(p){
      const q = snapPoint(p);
      if (geoDraft && geoDraft.type === geoTool && geoDraft.pts.length === 1){
        geoDraft.pts.push(q);
        geoDraft.cursor = q;
        commitDraft();
        return;
      }
      geoDraft = { type: geoTool, pts: [q], cursor: q };
      paint();
    }
    function tapAdd(p){
      const q = snapPoint(p);
      if (!geoDraft || geoDraft.type !== geoTool) geoDraft = { type: geoTool, pts: [], cursor: q };
      // 自由多边形：点回起点就闭合
      if (geoTool === "free" && geoDraft.pts.length >= 3){
        const a = geoDraft.pts[0], H = rect().height || 1;
        if (Math.hypot((q[0] - a[0]) * H, (q[1] - a[1]) * H) <= 18){ commitDraft(); return; }
      }
      geoDraft.pts.push(q);
      geoDraft.cursor = q;
      // 点工具：记下吸附到的是什么，之后图形一动点就跟着走
      if (geoTool === "point") geoDraft.bind = snapBind(q);
      const need = TAP_COUNT[geoTool];
      if (geoTool === "point" || (need && geoDraft.pts.length >= need)) commitDraft();
      else paint();
    }
    function commitDraft(){
      const d = geoDraft;
      geoDraft = null;
      if (!d || !d.pts.length){ paint(); return; }
      const H = rect().height || 1;
      const variant = d.type;
      const pts = constrainShape(variant, d.pts.slice());
      if (variant !== "point" && variant !== "axes" && variant !== "numberline" && pts.length < 2){ paint(); return; }
      const simple = { segment: 1, line: 1, ray: 1, circle: 1, ellipse: 1, axes: 1, numberline: 1, join: 1 };
      const type = variant === "join" ? "segment"
                 : (simple[variant] ? variant : (variant === "point" ? "point" : "poly"));
      const sh = {
        id: "g" + Date.now().toString(36) + Math.random().toString(36).slice(2, 4),
        type: type,
        variant: variant,
        pts: pts,
        c: inkColor(),
        w: geoWidth(),
        h: H,
        letters: !!geoOpt.letters,
        dims: !!geoOpt.dims,
        angles: !!geoOpt.angles,
        coord: !!geoOpt.coord,
        dash: !!geoOpt.dash
      };
      if (type === "numberline"){ sh.u = 0.05; sh.w = 2; }
      // 吸附生成的点带上绑定（顶点 / 边的参数 / 曲线上的 x / 交点来源）
      if (d.bind){
        if (d.bind.host) sh.host = d.bind.host;
        if (d.bind.cross) sh.cross = d.bind.cross;
      }
      // 连接：线段两端锁在两个已有的点上
      if (d.links && d.links.length === 2) sh.link = d.links;
      if (type === "axes"){
        sh.u = 0.05; sh.grid = true; sh.w = 1.6;
        // 放了坐标系就默认显示顶点坐标，省得老师再去点一次「坐标」
        if (!geoOpt.coord){
          geoOpt.coord = true;
          if (window.__inkOptChanged) window.__inkOptChanged();
        }
        toast("坐标系已放好：之后画的点、线段会自动标出 (x, y)");
      }
      shapes().push(sh);
      if (sh.letters) assignLabels(sh);
      commit();
      paint();
    }
    function geoMove(p){
      if (geoNew){
        const a = geoNew.pts[0];
        geoNew = buildDragShape(geoTool, a, snapPoint(p));
        paint();
        return;
      }
      if (lblDrag){
        const sh = lblDrag.shape;
        sh.lblOff = sh.lblOff || {};
        sh.lblOff[lblDrag.index] = [lblDrag.base[0] + (p[0] - lblDrag.start[0]),
                                    lblDrag.base[1] + (p[1] - lblDrag.start[1])];
        paint();
        return;
      }
      if (boxSel){ boxSel.cur = p; paint(); return; }
      if (geoDraft && TWO_POINT[geoDraft.type] && pressing){
        const H = rect().height || 1;
        const a = geoDraft.pts[0];
        if (Math.hypot((p[0] - a[0]) * H, (p[1] - a[1]) * H) > 12){
          geoNew = buildDragShape(geoDraft.type, a, snapPoint(p));
          geoDraft = null;
          paint();
          return;
        }
        geoDraft.cursor = p;
        paint();
        return;
      }
      if (geoDraft){ geoDraft.cursor = p; paint(); return; }
      if (geoDrag && geoDrag.unit){
        const H = rect().height || 1;
        const ox = geoDrag.shape.pts[0][0] * H;
        const u = Math.max(12, Math.min(360, Math.abs(p[0] * H - ox))) / H;
        geoDrag.shape.u = u;
        refreshDerived();
        if (window.__inkRepaint) window.__inkRepaint();
        return;
      }
      if (geoDrag){
        if (geoDrag.group){
          const dx = p[0] - geoDrag.start[0], dy = p[1] - geoDrag.start[1];
          const ax = pageAxes();
          const hasFunc = selSet.some(function(s){ return s.type === "func"; });
          geoDrag.group.forEach(function(base, idx){
            const target = selSet[idx];
            if (!target || !base) return;
            // 整组里含函数曲线：函数跟着坐标系走，所以只平移坐标系
            if (hasFunc && ax && (target.type === "func" || target === ax)) return;
            target.pts = base.pts.map(function(q){ return [q[0] + dx, q[1] + dy]; });
          });
          if (hasFunc && ax){
            if (!geoDrag.axBase) geoDrag.axBase = { pts: ax.pts.map(function(q){ return [q[0], q[1]]; }) };
            ax.pts = geoDrag.axBase.pts.map(function(q){ return [q[0] + dx, q[1] + dy]; });
          }
          refreshDerived();
          if (hasFunc && window.__inkRepaint) window.__inkRepaint();
          else paint();
          return;
        }
        const sh = geoDrag.shape, b = geoDrag.base;
        if (geoDrag.vertex >= 0){
          // 手动拖中点 / 派生线端点 / 交点 = 放弃绑定，之后它就是个普通图元
          if (sh.host) sh.host = null;
          if (sh.cross) sh.cross = null;
          sh.pts[geoDrag.vertex] = snapPoint(p);
          keepConstraint(sh, geoDrag.vertex);
        } else {
          const dx = p[0] - geoDrag.start[0], dy = p[1] - geoDrag.start[1];
          if (sh.host) sh.host = null;   // 单独拖动派生点 / 派生线 = 放弃绑定
          if (sh.type === "func"){
            const ax = pageAxes();
            if (ax){
              // 函数图与坐标系是一体的：拖曲线就是拖整张图
              if (!geoDrag.axBase) geoDrag.axBase = { pts: ax.pts.map(function(q){ return [q[0], q[1]]; }) };
              ax.pts = geoDrag.axBase.pts.map(function(q){ return [q[0] + dx, q[1] + dy]; });
              refreshDerived();
              if (window.__inkRepaint) window.__inkRepaint();
              return;
            }
            if (b.o){
              sh.o = [b.o[0] + dx, b.o[1] + dy];
              sh.pts = [[sh.o[0], sh.o[1]]];
            }
          } else {
            sh.pts = b.pts.map(function(q){ return [q[0] + dx, q[1] + dy]; });
          }
        }
        refreshDerived();
        paint();
      }
    }
    function geoUp(){
      if (lblDrag){ lblDrag = null; commit(); return; }
      if (boxSel){
        const a = boxSel.start, b = boxSel.cur, H = rect().height || 1;
        const x0 = Math.min(a[0], b[0]), x1 = Math.max(a[0], b[0]);
        const y0 = Math.min(a[1], b[1]), y1 = Math.max(a[1], b[1]);
        boxSel = null;
        if ((x1 - x0) * H * (y1 - y0) * H > 400){
          selSet = shapes().filter(function(sh){
            return sh.pts.length && sh.pts.every(function(q){
              return q[0] >= x0 && q[0] <= x1 && q[1] >= y0 && q[1] <= y1;
            });
          });
          selShape = selSet.length === 1 ? selSet[0] : null;
          selEdge = null;
        }
        paint();
        if (window.__inkSelect) window.__inkSelect();
        return;
      }
      if (geoNew){
        const sh = geoNew;
        geoNew = null;
        const H = rect().height || 1;
        let span = 0;
        sh.pts.forEach(function(q){ span = Math.max(span, Math.hypot((q[0] - sh.pts[0][0]) * H, (q[1] - sh.pts[0][1]) * H)); });
        if (span >= 10){   // 太小的拖动当成误触
          sh.id = "g" + Date.now().toString(36) + Math.random().toString(36).slice(2, 4);
          sh.c = inkColor();
          sh.w = geoWidth();
          sh.h = H;
          sh.letters = !!geoOpt.letters;
          sh.dims = !!geoOpt.dims;
          sh.angles = !!geoOpt.angles;
          sh.coord = !!geoOpt.coord;
          sh.dash = !!geoOpt.dash;
          shapes().push(sh);
          if (sh.letters) assignLabels(sh);
          commit();
        }
        paint();
        return;
      }
      if (geoDrag){ geoDrag = null; commit(); if (window.__inkRepaint) window.__inkRepaint(); }
    }

    // 轻约束工具：垂线（作高）/ 平行线 / 中点 —— 先点一条边，再点位置
    function pickLine(p){
      const r = rect(), H = r.height, px = p[0] * H, py = p[1] * H;
      let best = null, bd = Math.max(12, H * 0.02);
      shapes().forEach(function(sh){
        if (sh.type === "segment" || sh.type === "line" || sh.type === "ray"){
          const a = [sh.pts[0][0] * H, sh.pts[0][1] * H], b = [sh.pts[1][0] * H, sh.pts[1][1] * H];
          const d = sh.type === "segment" ? segDist(px, py, a[0], a[1], b[0], b[1])
                                          : lineDist(px, py, a[0], a[1], b[0], b[1], sh.type === "ray");
          if (d < bd){ bd = d; best = { a: a, b: b, shape: sh, index: 0 }; }
        } else if (sh.type === "poly"){
          for (let k = 0; k < sh.pts.length; k++){
            const q1 = sh.pts[k], q2 = sh.pts[(k + 1) % sh.pts.length];
            const a = [q1[0] * H, q1[1] * H], b = [q2[0] * H, q2[1] * H];
            const d = segDist(px, py, a[0], a[1], b[0], b[1]);
            if (d < bd){ bd = d; best = { a: a, b: b, shape: sh, index: k }; }
          }
        }
      });
      // 坐标系的 x 轴 / y 轴也算「线」：对称点、垂足、垂线都能拿它当基准
      const ax = pageAxes();
      if (ax){
        const ox = ax.pts[0][0] * H, oy = ax.pts[0][1] * H;
        const d1 = Math.abs(py - oy);
        if (d1 < bd){ bd = d1; best = { a: [ox, oy], b: [ox + 120, oy], shape: ax, index: -1, axis: "x" }; }
        const d2 = Math.abs(px - ox);
        if (d2 < bd){ bd = d2; best = { a: [ox, oy], b: [ox, oy - 120], shape: ax, index: -1, axis: "y" }; }
      }
      return best;
    }
    function newShape(fields){
      const H = rect().height || 1;
      const sh = {
        id: "g" + Date.now().toString(36) + Math.random().toString(36).slice(2, 4),
        c: inkColor(), w: geoWidth(), h: H,
        letters: !!geoOpt.letters, dims: !!geoOpt.dims, angles: !!geoOpt.angles,
        coord: !!geoOpt.coord, dash: !!geoOpt.dash
      };
      Object.keys(fields).forEach(function(k){ sh[k] = fields[k]; });
      shapes().push(sh);
      if (sh.letters) assignLabels(sh);
      return sh;
    }
    function edgeOf(sh, p){
      const H = rect().height || 1, px = p[0] * H, py = p[1] * H;
      if (sh.type === "segment" || sh.type === "line" || sh.type === "ray"){
        return { a: [sh.pts[0][0] * H, sh.pts[0][1] * H], b: [sh.pts[1][0] * H, sh.pts[1][1] * H],
                 shape: sh, index: 0 };
      }
      if (sh.type === "poly"){
        let best = null, bd = Infinity;
        for (let k = 0; k < sh.pts.length; k++){
          const q1 = sh.pts[k], q2 = sh.pts[(k + 1) % sh.pts.length];
          const a = [q1[0] * H, q1[1] * H], b = [q2[0] * H, q2[1] * H];
          const d = segDist(px, py, a[0], a[1], b[0], b[1]);
          if (d < bd){ bd = d; best = { a: a, b: b, shape: sh, index: k }; }
        }
        return best;
      }
      return null;
    }
    // 高亮的边跟着图形走：每次重画按图形当前顶点重算（拖动 / 撤销后不会留在原地）
    function edgePts(e){
      if (!e || !e.shape) return e;
      const sh = e.shape, H = rect().height || 1;
      if (sh.type === "segment" || sh.type === "line" || sh.type === "ray"){
        return { a: [sh.pts[0][0] * H, sh.pts[0][1] * H], b: [sh.pts[1][0] * H, sh.pts[1][1] * H], shape: sh };
      }
      if (sh.type === "poly" && e.index >= 0){
        const q1 = sh.pts[e.index], q2 = sh.pts[(e.index + 1) % sh.pts.length];
        return { a: [q1[0] * H, q1[1] * H], b: [q2[0] * H, q2[1] * H], shape: sh };
      }
      return e;
    }
    function constructTool(p){
      const H = rect().height || 1;
      let justPicked = false;
      if (!geoPick){
        // 已经用「选择」点过一条边：直接拿它当基准，省一次点击
        if (selEdge) geoPick = { a: selEdge.a.slice(), b: selEdge.b.slice(), shape: selEdge.shape, index: selEdge.index || 0 };
        else if (selShape) geoPick = edgeOf(selShape, p);
        if (!geoPick){
          geoPick = pickLine(p);
          justPicked = true;
        }
        if (!geoPick){ toast("先点一条线（线段、直线、多边形边或坐标轴）"); return; }
        if (geoTool === "mid"){
          if (geoPick.axis){ toast("中点要作用在图形的边上，不能用在坐标轴上"); return; }
          // 中点绑定到这条边：图形动了，中点跟着动
          newShape({ type: "point", variant: "mid",
                     pts: [[(geoPick.a[0] + geoPick.b[0]) / 2 / H, (geoPick.a[1] + geoPick.b[1]) / 2 / H]],
                     host: { id: geoPick.shape.id, edge: geoPick.index || 0 } });
          geoPick = null;
          commit(); paint();
          toast("已在边的中点放了一个点");
          return;
        }
        if (justPicked){
          paint();
          toast("已选中这条边，再点一下位置");
          return;
        }
      }
      const dx = geoPick.b[0] - geoPick.a[0], dy = geoPick.b[1] - geoPick.a[1];
      const L = Math.hypot(dx, dy) || 1;
      const ux = dx / L, uy = dy / L;
      const q = snapPoint(p);
      if (geoTool === "perp"){
        const px = q[0] * H, py = q[1] * H;
        const t = (px - geoPick.a[0]) * ux + (py - geoPick.a[1]) * uy;
        const foot = [(geoPick.a[0] + ux * t) / H, (geoPick.a[1] + uy * t) / H];
        newShape({ type: "segment", variant: "perp", pts: [q, foot], dir: [ux, uy], dash: true, letters: false });
      } else if (geoTool === "foot" || geoTool === "mirror"){
        // 垂足 / 对称点：把点投影到这条边上
        const px = q[0] * H, py = q[1] * H;
        const t = (px - geoPick.a[0]) * ux + (py - geoPick.a[1]) * uy;
        const fx = geoPick.a[0] + ux * t, fy = geoPick.a[1] + uy * t;
        if (geoTool === "foot"){
          newShape({ type: "point", variant: "foot", pts: [[fx / H, fy / H]] });
          toast("已作出垂足");
        } else {
          newShape({ type: "point", variant: "mirror", pts: [[(2 * fx - px) / H, (2 * fy - py) / H]] });
          newShape({ type: "segment", variant: "mirror", pts: [q, [(2 * fx - px) / H, (2 * fy - py) / H]], dash: true, letters: false });
          toast("已作出对称点（虚线连着原来那个点）");
        }
      } else {
        // 平行线做成线段：长度和基准边一样，需要更长直接拖端点
        const len = L / H;
        newShape({ type: "segment", variant: "para", pts: [q, [q[0] + ux * len, q[1] + uy * len]], dash: true, letters: false });
      }
      geoPick = null;
      commit(); paint();
    }

    // ── 全等变换：轴对称 / 中心对称 / 平移 / 旋转（生成副本），放大缩小（原地改） ──
    function applyTransform(mapPx, name){
      const targets = selSet.length ? selSet : (selShape ? [selShape] : []);
      if (!targets.length){ toast("先用「选择」点一个图形，再做" + name); return; }
      const H = rect().height || 1;
      let n = 0;
      targets.forEach(function(sh){
        if (sh.type === "func" || sh.type === "axes" || sh.type === "numberline") return;
        const copy = snapShapes([sh])[0];
        copy.id = "g" + Date.now().toString(36) + Math.random().toString(36).slice(2, 4);
        copy.pts = copy.pts.map(function(q){
          const m = mapPx([q[0] * H, q[1] * H]);
          return [m[0] / H, m[1] / H];
        });
        copy.host = null;         // 副本不继承绑定，避免重复派生
        copy.cross = null;
        copy.lbl = null;
        delete copy.dir;
        shapes().push(copy);
        if (copy.letters) assignLabels(copy);
        n++;
      });
      if (!n){ toast("函数图像、坐标轴不能做这个变换"); return; }
      commit(); paint();
      toast("已生成" + name + "后的图形 · 可撤销");
    }
    function scaleSelection(k){
      const targets = selSet.length ? selSet : (selShape ? [selShape] : []);
      if (!targets.length){ toast("先用「选择」点一个图形，再放大 / 缩小"); return; }
      const H = rect().height || 1;
      let sx = 0, sy = 0, n = 0;
      targets.forEach(function(sh){
        if (sh.type === "func" || sh.type === "axes" || sh.type === "numberline") return;
        sh.pts.forEach(function(q){ sx += q[0] * H; sy += q[1] * H; n++; });
      });
      if (!n){ toast("函数图像、坐标轴不能缩放"); return; }
      const cx = sx / n, cy = sy / n;
      targets.forEach(function(sh){
        if (sh.type === "func" || sh.type === "axes" || sh.type === "numberline") return;
        sh.pts = sh.pts.map(function(q){
          return [(cx + (q[0] * H - cx) * k) / H, (cy + (q[1] * H - cy) * k) / H];
        });
      });
      refreshDerived();
      commit(); paint();
      toast(k > 1 ? "已放大 · 可撤销" : "已缩小 · 可撤销");
    }

    // ── 三角形的中线 / 高 / 角平分线：点一下三角形，三条一起生成并绑定 ──
    function triAt(p){
      const H = rect().height || 1, px = p[0] * H, py = p[1] * H;
      let best = null;
      shapes().forEach(function(sh){
        if (sh.type !== "poly" || sh.pts.length !== 3) return;
        if (best) return;
        const q = sh.pts.map(function(v){ return [v[0] * H, v[1] * H]; });
        const sign = function(x1, y1, x2, y2, x3, y3){ return (x1 - x3) * (y2 - y3) - (x2 - x3) * (y1 - y3); };
        const d1 = sign(px, py, q[0][0], q[0][1], q[1][0], q[1][1]);
        const d2 = sign(px, py, q[1][0], q[1][1], q[2][0], q[2][1]);
        const d3 = sign(px, py, q[2][0], q[2][1], q[0][0], q[0][1]);
        const inside = !((d1 < 0 || d2 < 0 || d3 < 0) && (d1 > 0 || d2 > 0 || d3 > 0));
        let dmin = Infinity;
        for (let k = 0; k < 3; k++){
          const a = q[k], b = q[(k + 1) % 3];
          dmin = Math.min(dmin, segDist(px, py, a[0], a[1], b[0], b[1]));
        }
        if (inside || dmin < 24) best = sh;
      });
      return best;
    }
    function makeDerived(kind, tri){
      for (let k = 0; k < 3; k++){
        newShape({
          type: "segment", variant: kind,
          pts: derivedPts(tri, kind, k),
          c: tri.c, w: tri.w,
          letters: false,                              // 派生线不自动标字母，免得满屏 A B C
          dash: kind === "alt",                       // 高按辅助线习惯画虚线
          host: { id: tri.id, kind: kind, vertex: k }
        });
      }
    }

    // ── 交点：点在两条线的交叉处附近，自动算出精确交点（直线、线段、多边形边、函数曲线都认） ──
    function crossObjects(){
      const out = [];
      shapes().forEach(function(sh){
        if (sh.type === "segment" || sh.type === "line" || sh.type === "ray"){
          out.push({ kind: sh.type, a: sh.pts[0], b: sh.pts[1], shape: sh,
                     ref: { id: sh.id, edge: -1, kind: "line" } });
        } else if (sh.type === "poly" || sh.type === "triangle"){
          for (let k = 0; k < sh.pts.length; k++){
            out.push({ kind: "segment", a: sh.pts[k], b: sh.pts[(k + 1) % sh.pts.length], shape: sh,
                       ref: { id: sh.id, edge: k, kind: "line" } });
          }
        } else if (sh.type === "func"){
          out.push({ kind: "func", shape: sh, ref: { id: sh.id, kind: "func" } });
        }
      });
      // 页面上有坐标系时，x 轴、y 轴也算两条线（函数与 x 轴的交点 = 零点）
      const ax = pageAxes();
      if (ax){
        const ox = ax.pts[0][0], oy = ax.pts[0][1];
        out.push({ kind: "line", a: [ox, oy], b: [ox + 4, oy], shape: { id: ax.id + ":x" },
                   ref: { axis: "x", id: ax.id, kind: "line" } });
        out.push({ kind: "line", a: [ox, oy], b: [ox, oy - 4], shape: { id: ax.id + ":y" },
                   ref: { axis: "y", id: ax.id, kind: "line" } });
      }
      return out;
    }
    // 按引用找回「这条线现在在哪」：图形被拖走后交点能跟着重算
    function resolveObj(ref){
      if (!ref) return null;
      if (ref.axis){
        const ax = pageAxes();
        if (!ax) return null;
        const ox = ax.pts[0][0], oy = ax.pts[0][1];
        return ref.axis === "x" ? { kind: "line", a: [ox, oy], b: [ox + 4, oy] }
                                : { kind: "line", a: [ox, oy], b: [ox, oy - 4] };
      }
      let sh = null;
      const list = shapes();
      for (let k = 0; k < list.length; k++) if (list[k].id === ref.id){ sh = list[k]; break; }
      if (!sh) return null;
      if (ref.kind === "func") return { kind: "func", shape: sh };
      if (sh.type === "poly" && ref.edge >= 0){
        const n = sh.pts.length;
        return { kind: "segment", a: sh.pts[ref.edge], b: sh.pts[(ref.edge + 1) % n], shape: sh };
      }
      if (!sh.pts || sh.pts.length < 2) return null;
      return { kind: sh.type, a: sh.pts[0], b: sh.pts[1], shape: sh };
    }
    // 交点重算：图形动了，按记录的两个对象重新求交
    function refreshCross(){
      const H = rect().height || 1;
      shapes().forEach(function(s){
        if (s.type !== "point" || !s.cross) return;
        const A = resolveObj(s.cross.a), B = resolveObj(s.cross.b);
        if (!A || !B) return;
        let ip = null;
        if (A.kind !== "func" && B.kind !== "func"){
          ip = crossOfLines(A, B, H);
        } else {
          let list = [];
          if (A.kind === "func" && B.kind === "func") list = funcFuncCross(A.shape, B.shape, H);
          else if (A.kind === "func") list = lineFuncCross(B, A.shape, H);
          else list = lineFuncCross(A, B.shape, H);
          const near = s.cross.near || s.pts[0];
          let bd = Infinity;
          list.forEach(function(q){
            const d = Math.hypot(q[0] - near[0], q[1] - near[1]);
            if (d < bd){ bd = d; ip = q; }
          });
        }
        if (ip){
          // 直线类交点唯一，直接跟随；涉及曲线的可能有多解，只接受「没跑远」的那个，
          // 避免缩放时两处交点之间来回跳（例如 y=x^2 与 y=2x+1 的两个交点）
          const near = s.cross.near || s.pts[0];
          const moved = Math.hypot((ip[0] - near[0]) * H, (ip[1] - near[1]) * H);
          if (A.kind !== "func" && B.kind !== "func" || moved <= Math.max(70, H * 0.1)){
            s.pts = [ip];
            s.cross.near = [ip[0], ip[1]];
          }
        }
      });
    }
    // 两遍：先更新派生线，再更新「依附在派生线上」的点
    function refreshDerived(){ refreshHosted(); refreshHosted(); refreshCross(); }
    // 两条直线求交（线段 / 射线按取值范围裁掉），返回归一化坐标
    function crossOfLines(l1, l2, H){
      const a1 = [l1.a[0] * H, l1.a[1] * H], b1 = [l1.b[0] * H, l1.b[1] * H];
      const a2 = [l2.a[0] * H, l2.a[1] * H], b2 = [l2.b[0] * H, l2.b[1] * H];
      const d1x = b1[0] - a1[0], d1y = b1[1] - a1[1];
      const d2x = b2[0] - a2[0], d2y = b2[1] - a2[1];
      const den = d1x * d2y - d1y * d2x;
      if (Math.abs(den) < 1e-6) return null;
      const qx = a2[0] - a1[0], qy = a2[1] - a1[1];
      const t = (qx * d2y - qy * d2x) / den;
      const s = (qx * d1y - qy * d1x) / den;
      if (l1.kind === "segment" && (t < 0 || t > 1)) return null;
      if (l1.kind === "ray" && t < 0) return null;
      if (l2.kind === "segment" && (s < 0 || s > 1)) return null;
      if (l2.kind === "ray" && s < 0) return null;
      return [(a1[0] + t * d1x) / H, (a1[1] + t * d1y) / H];
    }
    // 直线与函数曲线的交点：沿直线采样找变号，再二分逼近
    function lineFuncCross(line, fsh, H){
      const r = rect();
      const fn = fsh._fn || (fsh._fn = safeCompile(fsh.expr));
      if (!fn) return [];
      const base = funcBase(fsh, H);
      const a = [line.a[0] * H, line.a[1] * H], b = [line.b[0] * H, line.b[1] * H];
      const dx = b[0] - a[0], dy = b[1] - a[1];
      const L2 = dx * dx + dy * dy || 1;
      // 采样范围：把画布四角投影到直线上，只扫屏幕上看得见的那一段（缩放时不会漏掉交点）
      let t0 = 0, t1 = 1;
      if (line.kind !== "segment"){
        let tmin = Infinity, tmax = -Infinity;
        [[0, 0], [r.width, 0], [r.width, r.height], [0, r.height]].forEach(function(c){
          const t = ((c[0] - a[0]) * dx + (c[1] - a[1]) * dy) / L2;
          if (t < tmin) tmin = t;
          if (t > tmax) tmax = t;
        });
        if (line.kind === "line"){ t0 = tmin; t1 = tmax; }
        else { t0 = 0; t1 = Math.max(0, tmax); }
      }
      const g = function(t){
        const X = a[0] + dx * t, Y = a[1] + dy * t;
        const y = fn((X - base.ox) / base.u);
        return isFinite(y) ? Y - (base.oy - y * base.u) : NaN;
      };
      const out = [];
      let prevT = t0, prevD = g(t0);
      for (let n = 1; n <= 240; n++){
        const t = t0 + (t1 - t0) * n / 240;
        const d = g(t);
        if (isFinite(prevD) && isFinite(d) && (d === 0 || (d > 0) !== (prevD > 0))){
          let lo = prevT, hi = t, dlo = prevD;
          for (let it = 0; it < 40; it++){
            const mid = (lo + hi) / 2, dm = g(mid);
            if (!isFinite(dm)) break;
            if ((dm > 0) === (dlo > 0)){ lo = mid; dlo = dm; } else hi = mid;
          }
          const tt = (lo + hi) / 2;
          out.push([(a[0] + dx * tt) / H, (a[1] + dy * tt) / H]);
        }
        prevT = t; prevD = d;
      }
      return out;
    }
    // 两条函数曲线的交点：按屏幕像素纵坐标比较
    function funcFuncCross(s1, s2, H){
      const r = rect();
      const f1 = s1._fn || (s1._fn = safeCompile(s1.expr));
      const f2 = s2._fn || (s2._fn = safeCompile(s2.expr));
      if (!f1 || !f2) return [];
      const b1 = funcBase(s1, H), b2 = funcBase(s2, H);
      const y1 = function(X){ const y = f1((X - b1.ox) / b1.u); return isFinite(y) ? b1.oy - y * b1.u : NaN; };
      const y2 = function(X){ const y = f2((X - b2.ox) / b2.u); return isFinite(y) ? b2.oy - y * b2.u : NaN; };
      const d = function(X){ return y1(X) - y2(X); };
      const out = [];
      let prevX = 0, prevD = d(0);
      for (let X = 2; X <= r.width; X += 2){
        const dd = d(X);
        if (isFinite(prevD) && isFinite(dd) && (dd === 0 || (dd > 0) !== (prevD > 0))){
          let lo = prevX, hi = X, dlo = prevD;
          for (let it = 0; it < 40; it++){
            const mid = (lo + hi) / 2, dm = d(mid);
            if (!isFinite(dm)) break;
            if ((dm > 0) === (dlo > 0)){ lo = mid; dlo = dm; } else hi = mid;
          }
          const X2 = (lo + hi) / 2;
          out.push([X2 / H, y1(X2) / H]);
        }
        prevX = X; prevD = dd;
      }
      return out;
    }
    // 交叉处找交点：枚举所有线对，返回离手指最近的那个（含来源引用）
    function findCrossNear(px, py, H, tol){
      const objs = crossObjects();
      let best = null, bd = tol, pair = null;
      for (let i = 0; i < objs.length; i++){
        for (let j = i + 1; j < objs.length; j++){
          if (objs[i].shape === objs[j].shape) continue;     // 同一个图形的相邻边不算
          let list = [];
          if (objs[i].kind !== "func" && objs[j].kind !== "func"){
            const ip = crossOfLines(objs[i], objs[j], H);
            if (ip) list = [ip];
          } else if (objs[i].kind === "func" && objs[j].kind === "func"){
            list = funcFuncCross(objs[i].shape, objs[j].shape, H);
          } else if (objs[i].kind === "func"){
            list = lineFuncCross(objs[j], objs[i].shape, H);
          } else {
            list = lineFuncCross(objs[i], objs[j].shape, H);
          }
          list.forEach(function(ip){
            const d = Math.hypot(ip[0] * H - px, ip[1] * H - py);
            if (d <= bd){ bd = d; best = ip; pair = [objs[i].ref, objs[j].ref]; }
          });
        }
      }
      return best ? { pt: best, pair: pair, dist: bd } : null;
    }
    // 交叉处取点：点一下交叉处就放交点
    function crossTool(p){
      const H = rect().height || 1;
      const px = p[0] * H, py = p[1] * H;
      const hit = findCrossNear(px, py, H, 40);
      if (!hit){ toast("点在两条线的交叉处附近，才能取交点"); return; }
      const best = hit.pt, pair = hit.pair;
      const dup = shapes().some(function(s){
        return s.type === "point" && Math.hypot((s.pts[0][0] - best[0]) * H, (s.pts[0][1] - best[1]) * H) < 8;
      });
      if (dup){ toast("这里已经有交点了"); return; }
      newShape({ type: "point", variant: "cross", pts: [[best[0], best[1]]],
                 cross: { a: pair[0], b: pair[1], near: [best[0], best[1]] } });
      commit(); paint();
      toast("交点已放好（移动图形时会跟着走）");
    }

    // 连接：两次都点在已有的点上，成一条「跟着点走」的线段
    function joinTap(p){
      const v = nearestVertexDeep(p);
      if (!v){ toast("连接：两次都要点在已有的点上（顶点 / 交点 / 中点都行）"); return; }
      if (!geoDraft || geoDraft.type !== "join") geoDraft = { type: "join", pts: [], links: [], cursor: v.pt };
      geoDraft.pts.push(v.pt);
      geoDraft.links.push(v.ref);
      geoDraft.cursor = v.pt;
      if (geoDraft.pts.length >= 2){ commitDraft(); return; }
      paint();
      toast("再点第二个点");
    }
    function nearestVertexDeep(p){
      const H = rect().height || 1;
      const px = p[0] * H, py = p[1] * H;
      let best = null, bd = Math.max(14, H * 0.022);
      shapes().forEach(function(sh){
        sh.pts.forEach(function(q, i){
          const d = Math.hypot(q[0] * H - px, q[1] * H - py);
          if (d < bd){ bd = d; best = { pt: [q[0], q[1]], ref: { id: sh.id, vertex: i } }; }
        });
      });
      return best;
    }

    // 点工具落在什么上面：顶点 / 两条线的交点 / 边上的点 / 曲线上的点 → 绑定，图形一动就跟着
    function snapBind(q){
      const H = rect().height || 1;
      const px = q[0] * H, py = q[1] * H;
      const tol = Math.max(9, H * 0.015);
      let best = null, bd = tol;
      shapes().forEach(function(sh){
        sh.pts.forEach(function(v, i){
          const d = Math.hypot(v[0] * H - px, v[1] * H - py);
          if (d < bd){ bd = d; best = { id: sh.id, kind: "vertex", vertex: i }; }
        });
      });
      if (best) return { host: best };
      const hit = findCrossNear(px, py, H, tol);
      if (hit) return { cross: { a: hit.pair[0], b: hit.pair[1], near: [hit.pt[0], hit.pt[1]] } };
      const e = nearestEdge(q, H, tol);
      if (e) return { host: e };
      const f = nearestFuncBind(q, H, tol);
      if (f) return { host: f };
      return null;
    }
    // 最近的边：返回 {id, edge, t}，t 是边上参数（0~1 为线段内部）
    function nearestEdge(q, H, tol){
      const px = q[0] * H, py = q[1] * H;
      let best = null, bd = tol;
      const test = function(sh, a, b, idx){
        const dx = b[0] - a[0], dy = b[1] - a[1];
        const L2 = dx * dx + dy * dy || 1;
        let t = ((px - a[0]) * dx + (py - a[1]) * dy) / L2;
        if (sh.type === "poly" || sh.type === "segment" || sh.type === "triangle") t = Math.max(0, Math.min(1, t));
        if (sh.type === "ray") t = Math.max(0, t);
        const d = Math.hypot(a[0] + t * dx - px, a[1] + t * dy - py);
        if (d < bd){ bd = d; best = { id: sh.id, edge: idx, t: t }; }
      };
      shapes().forEach(function(sh){
        if (sh.type === "segment" || sh.type === "line" || sh.type === "ray"){
          test(sh, [sh.pts[0][0] * H, sh.pts[0][1] * H], [sh.pts[1][0] * H, sh.pts[1][1] * H], 0);
        } else if (sh.type === "poly" || sh.type === "triangle"){
          for (let k = 0; k < sh.pts.length; k++){
            const q1 = sh.pts[k], q2 = sh.pts[(k + 1) % sh.pts.length];
            test(sh, [q1[0] * H, q1[1] * H], [q2[0] * H, q2[1] * H], k);
          }
        }
      });
      return best;
    }
    // 最近的函数曲线点：记下数学 x，缩放 / 平移坐标系时跟着走
    function nearestFuncBind(q, H, tol){
      const r = rect();
      const px = q[0] * H, py = q[1] * H;
      let best = null, bd = tol;
      shapes().forEach(function(sh){
        if (sh.type !== "func") return;
        const fn = sh._fn || (sh._fn = safeCompile(sh.expr));
        if (!fn) return;
        const base = funcBase(sh, H);
        for (let X = 0; X <= r.width; X += 3){
          const y = fn((X - base.ox) / base.u);
          if (!isFinite(y)) continue;
          const d = Math.hypot(X - px, base.oy - y * base.u - py);
          if (d < bd){ bd = d; best = { id: sh.id, kind: "funcpt", x: (X - base.ox) / base.u }; }
        }
      });
      return best;
    }

    // ── 字母：点一个顶点给一个字母，再点已标的字母可改 ──
    function nearestVertex(p){
      const H = rect().height || 1, px = p[0] * H, py = p[1] * H;
      let best = null, bd = Math.max(18, H * 0.032);
      shapes().forEach(function(sh){
        sh.pts.forEach(function(q, idx){
          const d = Math.hypot(q[0] * H - px, q[1] * H - py);
          if (d < bd){ bd = d; best = { shape: sh, index: idx }; }
        });
      });
      return best;
    }
    // 同一页的图形：板书 + 批注两层一起看（字母唯一、坐标系基准都要跨层）
    function pageShapes(){
      let out = [];
      inkSurfaces.forEach(function(s){ out = out.concat(s.listShapes()); });
      return out;
    }
    // 已经用掉的字母（exclude 用于「给这个图形自动编号」时跳过它自己）
    function usedLetters(exclude){
      const used = {};
      pageShapes().forEach(function(s){
        if (s === exclude) return;
        if (s.lbl) Object.keys(s.lbl).forEach(function(k){ used[String(s.lbl[k]).charAt(0)] = 1; });
        if (s.letters) for (let k = 0; k < s.pts.length; k++){
          if (!s.lbl || s.lbl[k] === undefined) used[String.fromCharCode(65 + (k % 26))] = 1;
        }
      });
      return used;
    }
    // 同一页内的字母全局唯一，方便连续给点取名字
    function nextLetter(){
      const used = usedLetters(null);
      for (let n = 0; n < 26; n++){
        const c = String.fromCharCode(65 + n);
        if (!used[c]) return c;
      }
      return "A";
    }
    // 全标：给这个图形的所有顶点按页内顺序取还没用过的字母
    function assignLabels(sh){
      const used = usedLetters(sh);
      sh.lbl = sh.lbl || {};
      let n = 0;
      sh.pts.forEach(function(q, k){
        if (sh.lbl[k]){ used[String(sh.lbl[k]).charAt(0)] = 1; return; }
        while (n < 26 && used[String.fromCharCode(65 + n)]) n++;
        const c = n < 26 ? String.fromCharCode(65 + n) : "A";
        sh.lbl[k] = c;
        used[c] = 1;
      });
    }
    function labelTap(p){
      const hit = nearestVertex(p);
      if (!hit){ toast("点图形的顶点或一个点，来加字母"); return; }
      const sh = hit.shape;
      sh.lbl = sh.lbl || {};
      const cur = sh.lbl[hit.index];
      if (cur !== undefined){
        lblEdit = { shape: sh, index: hit.index };
        if (window.__inkLabelEdit) window.__inkLabelEdit(cur);
        return;
      }
      const t = nextLetter();
      sh.lbl[hit.index] = t;
      commit(); paint();
      toast("已标注 " + t + "，再点这个字母可以改");
    }
    // 命中字母（便于拖动）：返回最近的字母位置
    function hitLabel(p){
      const H = rect().height || 1, px = p[0] * H, py = p[1] * H;
      let best = null, bd = 34;
      shapes().forEach(function(sh){
        if (!sh.lbl) return;
        const c = centroid(sh, H);
        Object.keys(sh.lbl).forEach(function(k){
          const idx = parseInt(k, 10);
          const pos = labelAnchor(sh, idx, H, c[0], c[1]);
          if (!pos) return;
          const d = Math.hypot(pos[0] - px, pos[1] - py);
          if (d < bd){ bd = d; best = { shape: sh, index: idx, pos: pos }; }
        });
      });
      return best;
    }

    if (canvas && ctx){
      canvas.addEventListener("pointerdown", function(e){
        if (!on) return;
        e.preventDefault();
        pressing = true;
        touches.set(e.pointerId, { x: e.clientX, y: e.clientY });
        try { canvas.setPointerCapture(e.pointerId); } catch(err){}
        if (touches.size === 2 && sel){ beginPinch(); pen = null; lasso = null; drag = null; return; }
        if (mode === "erase"){
          erasing = true;
          moveDot(e.clientX, e.clientY);
          eraseHit = eraseAt(norm(e)) || eraseHit;
          return;
        }
        if (mode === "geo"){ geoDown(norm(e)); return; }
        if (mode === "pen"){
          // 手掌压屏 = 橡皮：几位同学可以各写各的、各自擦自己的
          if (isPalm(e)){
            palms.set(e.pointerId, true);
            moveDot(e.clientX, e.clientY);
            eraseHit = eraseAt(norm(e)) || eraseHit;
            return;
          }
          // 一根手指一支笔：多个人同时上来写，笔画各自独立，谁也不抢谁的笔
          const p = { pts: [norm(e)], h: rect().height, pw: prefs.penW, c: inkColor() };
          pens.set(e.pointerId, p);
          pen = p;
          strokes().push(p);
          sel = null; lasso = null; drag = null;
          paint();
          return;
        }
        const p = norm(e);
        if (sel && inSel(p)){ beginDrag(p); return; }
        sel = null;
        lasso = [p];
        paint();
      });
      canvas.addEventListener("pointermove", function(e){
        if (!on) return;
        if (touches.has(e.pointerId)) touches.set(e.pointerId, { x: e.clientX, y: e.clientY });
        if (pinch){ e.preventDefault(); movePinch(); return; }
        if (mode === "erase"){
          e.preventDefault();
          moveDot(e.clientX, e.clientY);   // 图章用 DOM 跟随，不重绘画布，避免卡顿
          if (erasing) eraseHit = eraseAt(norm(e)) || eraseHit;
          return;
        }
        if (mode === "geo"){ e.preventDefault(); geoMove(norm(e)); return; }
        // 多笔同时写：按 pointerId 找自己的那支笔（一次取全部合并采样点，再按帧重画）
        const myPen = pens.get(e.pointerId);
        if (myPen){ e.preventDefault(); pushSamples(myPen, e); schedulePaint(); return; }
        if (palms.has(e.pointerId)){
          e.preventDefault();
          moveDot(e.clientX, e.clientY);
          eraseHit = eraseAt(norm(e)) || eraseHit;
          return;
        }
        if (pen){ e.preventDefault(); pushSamples(pen, e); schedulePaint(); return; }
        if (drag){ e.preventDefault(); moveDrag(norm(e)); return; }
        if (lasso){ e.preventDefault(); lasso.push(norm(e)); paint(); }
      });
      canvas.addEventListener("pointerleave", function(){ hideDot(); });
      ["pointerup", "pointercancel"].forEach(function(t){
        canvas.addEventListener(t, function(e){
          touches.delete(e.pointerId);
          pressing = false;
          if (pinch){ if (touches.size < 2){ pinch = null; commit(); } return; }
          if (pens.has(e.pointerId)){
            pens.delete(e.pointerId);
            if (!pens.size) pen = null;
            paint();
            commit();
            return;
          }
          if (palms.has(e.pointerId)){
            palms.delete(e.pointerId);
            if (!palms.size && eraseHit){ eraseHit = false; commit(); }
            return;
          }
          if (erasing){ erasing = false; if (eraseHit){ eraseHit = false; commit(); } return; }
          if (mode === "geo"){ geoUp(); return; }
          if (pen){ pen = null; paint(); commit(); return; }
          if (drag){ drag = null; commit(); return; }
          if (lasso){ finishLasso(); }
        });
      });
    }

    return {
      size: size,
      paint: paint,
      // 供跨层查询用（字母唯一、坐标系基准要同时看板书和批注）
      listShapes: function(){ return shapes(); },
      // 打开 / 关闭这层的输入，并指定当前模式：pen 写字、erase 擦除、select 圈选、geo 画图
      input: function(v, m){
        on = v;
        if (m && m !== mode){
          mode = m;
          if (m !== "select") sel = null;
          if (m !== "geo"){ selShape = null; selEdge = null; selSet = []; geoNew = null; geoDrag = null; geoDraft = null; geoPick = null; boxSel = null; xform = null; }
          setHint(m === "select" ? "圈住要移动的手写 → 拖动移动 · 双指缩放" : "");
        }
        if (v) size();
        paint();
      },
      // 点顶点工具：「完成」时收尾（不够顶点就忽略）
      finishDraft: function(){
        if (!geoDraft) return false;
        const need = TAP_COUNT[geoDraft.type];
        if (need && geoDraft.pts.length < need) return false;
        if (geoDraft.pts.length < 2) return false;
        commitDraft();
        return true;
      },
      cancelDraft: function(){
        if (geoDraft || geoPick){ geoDraft = null; geoPick = null; paint(); return true; }
        return false;
      },
      // 按解析式画函数图（页面上没有坐标系就先放一个，之后共用同一套轴）
      addFunc: function(expr){
        if (!canvas) return false;
        size();                       // 确保画布有尺寸，否则画上去看不见
        const r = rect();
        if (!r.width || !r.height) return false;
        if (!pageAxes()){
          const H = r.height;
          shapes().push({
            id: "a" + Date.now().toString(36),
            type: "axes",
            pts: [[0.5 * r.width / H, 0.5]],
            u: 0.05, grid: true, h: H, w: 1.6,
            c: "#eef3ee"
          });
        }
        // 同一坐标系里多条曲线：自动换个没用过的颜色，方便区分
        const used = {};
        pageShapes().forEach(function(s){ if (s.type === "func") used[String(s.c || "").toLowerCase()] = 1; });
        const pal = ["#ffd279", "#6cb8ff", "#7ee0a2", "#ff7a6b", "#eef3ee"];
        let col = inkColor();
        if (used[col.toLowerCase()]){
          for (let k = 0; k < pal.length; k++) if (!used[pal[k]]){ col = pal[k]; break; }
        }
        shapes().push({
          id: "f" + Date.now().toString(36),
          type: "func",
          expr: expr,
          o: [0.5 * r.width / r.height, 0.5],
          u: 0.05,
          h: r.height,
          c: col,
          w: geoWidth(),
          pts: [[0.5 * r.width / r.height, 0.5]]
        });
        commit(); paint();
        return true;
      },
      // 不等式区域：手写 y>f(x) / y<f(x) / y>=f(x) / y<=f(x)
      addIneq: function(text){
        if (!canvas) return false;
        size();
        const r = rect();
        if (!r.width || !r.height) return false;
        const parts = String(text).replace(/\s+/g, "").split(/(<=|>=|<|>)/);
        if (parts.length < 3) return false;
        const left = parts[0];
        const op = parts[1], rhs = parts.slice(2).join("");
        if (!rhs) return false;
        let axis = "y";
        if (left.replace(/^y=?/i, "") !== ""){
          if (left.replace(/^x=?/i, "") !== "") return false;      // 只认 y 或 x 在左边
          axis = "x";
        }
        let val = 0;
        if (axis === "x"){
          let fn = null;
          try { fn = compileExpr(rhs); } catch(e){ return false; }
          const a0 = fn(0), a1 = fn(1);
          if (!isFinite(a0) || Math.abs(a0 - a1) > 1e-6) return false;   // 竖线只支持 x > 常数
          val = a0;
        } else {
          try { compileExpr(rhs)(1); } catch(e){ return false; }
        }
        if (!pageAxes()){
          const H0 = r.height;
          shapes().push({
            id: "a" + Date.now().toString(36),
            type: "axes",
            pts: [[0.5 * r.width / H0, 0.5]],
            u: 0.05, grid: true, h: H0, w: 1.6,
            c: "#eef3ee"
          });
        }
        shapes().push({
          id: "q" + Date.now().toString(36),
          type: "ineq",
          axis: axis,
          v: val,
          expr: axis === "y" ? rhs : "",
          op: op,
          o: [0.5 * r.width / r.height, 0.5],
          u: 0.05,
          h: r.height,
          c: inkColor(),
          w: geoWidth(),
          pts: [[0.5 * r.width / r.height, 0.5]]
        });
        commit(); paint();
        return true;
      },
      // 选中函数图时直接改解析式（同一张图换函数）
      setExpr: function(expr){
        const sh = selSet.length === 1 ? selSet[0] : selShape;
        if (!sh || sh.type !== "func") return false;
        sh.expr = expr;
        sh._fn = null;
        commit(); paint();
        return true;
      },
      // 复制选中的图形：整体偏移一点，复制品不继承「绑定」以免产生重复派生
      copyShape: function(){
        const targets = selSet.length ? selSet : (selShape ? [selShape] : []);
        if (!targets.length) return false;
        const H = rect().height || 1;
        targets.forEach(function(sh){
          const copy = snapShapes([sh])[0];
          copy.id = "g" + Date.now().toString(36) + Math.random().toString(36).slice(2, 4);
          copy.pts = copy.pts.map(function(q){ return [q[0] + 26 / H, q[1] + 26 / H]; });
          copy.host = null;
          copy.cross = null;
          copy.lbl = null;          // 复制品重新取字母，保证整页不重名
          shapes().push(copy);
          if (copy.letters) assignLabels(copy);
        });
        commit(); paint();
        return true;
      },
      undo: function(){ const h = histOf(); if (h.idx <= 0) return; h.idx--; reload(); sel = null; paint(); },
      redo: function(){ const h = histOf(); if (h.idx >= h.snaps.length - 1) return; h.idx++; reload(); sel = null; paint(); },
      canUndo: function(){ return histOf().idx > 0; },
      canRedo: function(){ return histOf().idx < histOf().snaps.length - 1; },
      clear: function(){ store[key()] = { strokes: [], shapes: [] }; sel = null; lasso = null; selShape = null; selEdge = null; selSet = []; boxSel = null; lblDrag = null; lblEdit = null; commit(); paint(); },
      dropSelection: function(){
        if (sel || lasso || selShape || selSet.length || selEdge){
          sel = null; lasso = null; selShape = null; selEdge = null; selSet = []; paint();
        }
      },
      deleteShape: function(){
        const list = shapes();
        const targets = selSet.length ? selSet : (selShape ? [selShape] : []);
        if (!targets.length) return false;
        let removed = false;
        targets.forEach(function(sh){
          const at = list.indexOf(sh);
          if (at >= 0){ list.splice(at, 1); removed = true; }
        });
        if (!removed) return false;
        pruneHosted(targets.map(function(s){ return s.id; }));
        selShape = null; selEdge = null; selSet = [];
        commit(); paint();
        return true;
      },
      hasShape: function(){ return selSet.length > 0 || !!selShape; },
      selectedShape: function(){ return selSet.length === 1 ? selSet[0] : (selSet.length ? null : selShape); },
      // 选中图形时切换某个标注（全标 / 长度 / 角度 / 虚线），多选时整组生效
      toggleOption: function(k){
        const targets = selSet.length ? selSet : (selShape ? [selShape] : []);
        if (!targets.length) return false;
        const on = !targets[0][k];
        targets.forEach(function(sh){
          sh[k] = on;
          // 全标打开时立刻按页内顺序落字母，保证整页不重名
          if (k === "letters"){ if (on) assignLabels(sh); else sh.lbl = null; }
        });
        commit(); paint();
        return true;
      },
      // 字母选择器改字：text 为空表示清除
      labelApply: function(text){
        if (!lblEdit) return false;
        const sh = lblEdit.shape;
        sh.lbl = sh.lbl || {};
        if (text) sh.lbl[lblEdit.index] = text;
        else delete sh.lbl[lblEdit.index];
        commit(); paint();
        return true;
      },
      hasLabelEdit: function(){ return !!lblEdit; },
      // 白板「画图」叠层：整页图形导出 / 导入（宿主把 JSON 存在白板页里）
      exportDoc: function(){ return snapshot(doc()); },
      importDoc: function(d){
        const k = key();
        if (!d || !d.strokes || !d.shapes){
          // 传 null = 清空这层（切到一张还没画过图的白板）
          store[k] = { strokes: [], shapes: [] };
          hist[k] = { snaps: [snapshot(store[k])], idx: 0 };
          selShape = null; selEdge = null; selSet = []; geoDraft = null; geoPick = null; boxSel = null;
          paint();
          return false;
        }
        store[k] = { strokes: snapStrokes(d.strokes), shapes: snapShapes(d.shapes) };
        hist[k] = { snaps: [snapshot(store[k])], idx: 0 };
        selShape = null; selEdge = null; selSet = []; geoDraft = null; geoPick = null; boxSel = null;
        paint();
        return true;
      }
    };
  }

  const boardInk = createInkSurface($("ink"));
  const stageInk = createInkSurface($("annot"));
  inkSurfaces.push(boardInk, stageInk);
  // 坐标系与函数图可能分处两层，改一个要两层一起重画
  window.__inkRepaint = function(){ boardInk.paint(); stageInk.paint(); };
  // 白板「画图」叠层用：整页图形导出 / 导入（返回 JSON 字符串，宿主保存到白板页里）
  window.__geoExport = function(){
    try { return JSON.stringify(boardInk.exportDoc()); } catch(e){ return ""; }
  };
  window.__geoImport = function(json){
    try { return boardInk.importDoc(json ? JSON.parse(json) : null); } catch(e){ return false; }
  };
  // 书写 / 绘图的开关互相独立、可以同时开
  // 播放器里默认全开：老师一进课件就能在左侧主区批注、在右侧板书手写（不想写可点「批注 / 手写」关掉）。
  // 编辑器预览里默认关：否则批注层会盖住正文，点选块时变成写字。
  let boardPen = !window.__novaEdMark, stagePen = !window.__novaEdMark, eraseOn = false, selectOn = false;
  let geoOn = false, geoTool = "segment";
  // 新建图形的标注默认值：全标 / 坐标默认打开（老师画图时自动带字母和坐标）
  const geoOpt = { letters: true, dims: false, angles: false, coord: true, dash: false };
  // 每个主分组里包含哪些工具：用来在竖排目录上标「这个分组里有东西在用」
  const GTAB_MAP = {
    basic: ["select", "point", "cross", "join", "segment", "ray", "line", "circle", "ellipse", "numberline", "axes"],
    aux: ["perp", "para", "mid", "foot", "mirror"],
    tri: ["triangle", "isc", "equ", "right", "median", "alt", "bis",
          "centroid", "incenter", "circumcenter", "orthocenter"],
    quad: ["rect", "square", "quad", "trapezoid", "parallelogram", "free"],
    xf: ["symmetry", "central", "translate", "rotate", "scaleUp", "scaleDown"],
    mark: ["letter"]
  };
  // 竖排目录上的两种状态：.on = 当前打开的那页，.act = 这页里有正在用的东西
  function refreshTabMarks(){
    document.querySelectorAll("#panGeo [data-gtab]").forEach(function(b){
      const key = b.getAttribute("data-gtab");
      let on = false;
      if (key === "mark"){
        on = !!(geoOpt.letters || geoOpt.coord || geoOpt.dims || geoOpt.angles || geoOpt.dash) ||
             (geoOn && geoTool === "letter");
      } else if (key === "func"){
        on = (geoOn && geoTool === "func") ||
             boardInk.listShapes().concat(stageInk.listShapes()).some(function(s){ return s.type === "func"; });
      } else {
        on = !!geoOn && (GTAB_MAP[key] || []).indexOf(geoTool) >= 0;
      }
      b.classList.toggle("act", on);
    });
  }
  let lastInkId = "ink";          // 最近动过的那一层
  const opStack = [];             // 操作发生顺序（跨层），撤销 / 重做按它回退
  let redoStack = [];
  window.__inkReady = true;
  // 课堂工具推过来的「本轮上台名单」：板书上 解1/解2/解3/解4 显示「学号 姓名」
  window.__novaSetStudents = function(list){
    const next = Array.isArray(list) ? list.map(function(x){
      if (typeof x === "string") return { no: "", name: x };
      return { no: String((x && (x.no || x.No)) || ""), name: String((x && (x.name || x.Name)) || "") };
    }) : [];
    const oldKeys = students.map(stuKeyOf);
    const newKeys = next.map(stuKeyOf);
    const added = newKeys.filter(function(k){ return k && oldKeys.indexOf(k) < 0; });
    students = next;
    // 换人：新同学顶替原来那位，所有登记过他的层一起换成新人（要在清人之前做，否则找不到原登记）
    if (pendingSwapFrom && newKeys.indexOf(pendingSwapFrom) < 0 && added.length === 1){
      Object.keys(layerStu).forEach(function(sc){
        if (layerStu[sc] === pendingSwapFrom) layerStu[sc] = added[0];
      });
    }
    // 请假 / 换人离开本轮的：撤掉他那几层的登记，下次自动从剩下的人里补
    Object.keys(layerStu).forEach(function(sc){
      if (newKeys.indexOf(layerStu[sc]) < 0) delete layerStu[sc];
    });
    pendingSwapFrom = "";
    try { renderQView(); } catch(e){}
    Array.prototype.forEach.call(document.querySelectorAll("#cmpGrid .cmp-panel"), function(p, idx){
      const lbl = p.querySelector(".cmp-lbl");
      if (!lbl) return;
      const key = layerStuAt(idx + 1, 0);
      const st = stuOfKey(key);
      lbl.textContent = "解" + (idx + 1) + (st ? " · " + stuText(st) : "");
      lbl.dataset.slot = String(slotOf(key));
      lbl.dataset.key = key || "";
    });
  };
  // ── 板书上的名字：点一下就地表扬 / 待改进 / 违纪 / 请假 / 换人 ──
  function openStuMenu(el, slot){
    const m = $("stuMenu");
    if (!m || !slot) return;
    m.dataset.slot = String(slot);
    m.dataset.key = el.dataset.key || "";
    m.classList.add("on");
    const r = el.getBoundingClientRect();
    const w = m.offsetWidth, h = m.offsetHeight;
    const x = Math.max(12, Math.min(r.left, window.innerWidth - w - 12));
    let y = r.bottom + 8;
    if (y + h > window.innerHeight - 12) y = Math.max(12, r.top - h - 8);
    m.style.left = x + "px";
    m.style.top = y + "px";
  }
  function closeStuMenu(){
    const m = $("stuMenu");
    if (m) m.classList.remove("on");
  }
  // 手写笔开着时墨迹画布盖在名字上，所以按坐标找名字（盖住了也点得到）
  function chipAt(x, y){
    const list = document.querySelectorAll(".qwho,.cmp-lbl");
    for (let k = 0; k < list.length; k++){
      const r = list[k].getBoundingClientRect();
      if (x >= r.left && x <= r.right && y >= r.top && y <= r.bottom) return list[k];
    }
    return null;
  }
  document.addEventListener("pointerdown", function(e){
    const m = $("stuMenu");
    if (m && m.contains(e.target)) return;          // 点在菜单自己身上
    const chip = chipAt(e.clientX, e.clientY);
    if (chip){
      e.stopPropagation();
      e.preventDefault();
      openStuMenu(chip, Number(chip.dataset.slot) || 0);
      return;
    }
    closeStuMenu();
  }, true);
  $("stuMenu").addEventListener("click", function(e){
    const b = e.target.closest("button[data-act]");
    if (!b) return;
    const slot = Number(this.dataset.slot) || 0;
    const act = b.dataset.act || "";
    // 换人：记住是哪位，等课堂工具把新同学推过来时顶替他的位置
    if (act === "swap") pendingSwapFrom = this.dataset.key || "";
    closeStuMenu();
    if (!slot) return;
    if (window.chrome && window.chrome.webview){
      window.chrome.webview.postMessage("stu:" + act + ":" + slot);
      toast((b.textContent || "").trim() + " · 已交给课堂工具");
    }
  });
  window.__inkTouch = function(id){
    lastInkId = id;
    opStack.push(id);
    if (opStack.length > 300) opStack.shift();
    redoStack = [];
  };

  function refreshInk(){ boardInk.size(); stageInk.size(); }
  function sizeInk(){ refreshInk(); }
  function activeInk(){ return lastInkId === "annot" ? stageInk : boardInk; }
  function surfaceOf(id){ return id === "annot" ? stageInk : boardInk; }

  // ── 同屏对比：学生各自写的解1～解4，并排摆出来看（只读镜像；点哪一格就回到那块继续写）──
  let cmpInks = [], cmpAspects = [];
  let cmpLayout = "2";     // "2" = 2×2 田字格；"4" = 1×4 四栏竖排
  let cmpPage = 1, cmpPages = 1;   // 板书可以写 8 页：同屏里按「页」一起翻，解1～解4 对齐看
  const CMP_MAX_PAGES = 8;         // 和板书书写区的 SCROLL_SCREENS 一致
  // 这一层写到第几页（手写坐标按页高归一化，y=1.2 就是写到第 2 页）
  function layerPageCount(key){
    const d = inkStore[key];
    if (!d) return 1;
    let maxY = 0;
    const scan = function(list){
      (list || []).forEach(function(it){
        (it.pts || []).forEach(function(p){ if (p[1] > maxY) maxY = p[1]; });
      });
    };
    scan(d.strokes);
    scan(d.shapes);
    return Math.max(1, Math.min(CMP_MAX_PAGES, Math.ceil(maxY - 0.001)));
  }
  function syncCmpPage(){
    const prev = $("cmpPrev"), next = $("cmpNext"), lab = $("cmpPage");
    if (!prev || !next || !lab) return;
    const show = cmpPages > 1;
    prev.style.display = show ? "" : "none";
    next.style.display = show ? "" : "none";
    lab.style.display = show ? "" : "none";
    lab.textContent = "第 " + cmpPage + " / " + cmpPages + " 页";
    prev.disabled = cmpPage <= 1;
    next.disabled = cmpPage >= cmpPages;
  }
  // 把四块镜像画布都切到第 cmpPage 页（各面板按自己的页高平移，不裁边）
  function applyCmpPage(){
    if (!cmpInks.length) return;
    Array.prototype.forEach.call($("cmpGrid").querySelectorAll(".cmp-panel canvas"), function(c){
      c.dataset.cmpPage = String(cmpPage);
    });
    cmpInks.forEach(function(s){ s.paint(); });
  }
  function stepCmpPage(d){
    const next = Math.max(1, Math.min(cmpPages, cmpPage + d));
    if (next === cmpPage) return;
    cmpPage = next;
    applyCmpPage();
    syncCmpPage();
  }
  function baseScopeNoSol(){
    if (boardQs.length > 1){
      if (qMulti) return "@m" + shownQs().join("-");
      if (qIdx > 0) return "@q" + qIdx;
    }
    return "";
  }
  // 按「学生书写时那块黑板的长宽比」把每份解答等比缩进格子里，不裁边、不变形
  function layoutCompare(){
    const grid = $("cmpGrid");
    grid.setAttribute("data-l", cmpLayout);
    Array.prototype.forEach.call(grid.querySelectorAll(".cmp-panel"), function(p, idx){
      const s = cmpInks[idx];
      if (!s) return;
      const W = p.clientWidth, H = p.clientHeight;
      if (!W || !H) return;
      const ar = cmpAspects[idx] || 1;
      let w = W, h = W / ar;
      if (h > H){ h = H; w = H * ar; }
      const c = p.querySelector("canvas");
      c.style.left = ((W - w) / 2) + "px";
      c.style.top = ((H - h) / 2) + "px";
      c.style.width = w + "px";
      c.style.height = h + "px";
      s.size();   // 尺寸变了重画一次
    });
  }
  function openCompare(){
    const list = shownQs();
    if (list.length !== 1){
      toast("先只显示一道题，再点「同屏」");
      return;
    }
    const k = list[0], q = boardQs[k];
    $("cmpTitle").textContent = "同屏对比 · 第 " + (k + 1) + " 题" + (q && q.badge ? "（" + q.badge + "）" : "");
    const grid = $("cmpGrid");
    grid.innerHTML = [1, 2, 3, 4].map(function(t){
      const key = layerStuAt(t, 0);
      const st = stuOfKey(key);
      const nm = st ? " · " + esc(stuText(st)) : "";
      return '<div class="cmp-panel" data-sol="' + t + '"><div class="cmp-lbl" data-slot="' +
        slotOf(key) + '" data-key="' + esc(key || '') +
        '">解' + t + nm + '</div><canvas></canvas></div>';
    }).join("");
    document.body.classList.add("cmp-on");
    const base = baseScopeNoSol();
    cmpInks = []; cmpAspects = [];
    const arNow = inkAspect[String(i) + base + "@board"] || 1;
    Array.prototype.forEach.call(grid.querySelectorAll(".cmp-panel"), function(p, idx){
      const sc = base + (idx === 0 ? "" : "@s" + (idx + 1));
      const key = String(i) + sc + "@board";
      const s = createInkSurface(p.querySelector("canvas"), function(){ return key; });
      cmpInks.push(s);
      cmpAspects.push(inkAspect[key] || arNow);
    });
    $("cmpMode").textContent = cmpLayout === "4" ? "1×4" : "2×2";
    // 板书现在可以写到 8 页：同屏里按「页」一起翻，默认停在老师当前写的那一页
    cmpPages = 1;
    [1, 2, 3, 4].forEach(function(t){
      const key = String(i) + base + (t === 1 ? "" : "@s" + t) + "@board";
      cmpPages = Math.max(cmpPages, layerPageCount(key));
    });
    cmpPage = Math.max(1, Math.min(cmpPages, window.__novaBoardPage || 1));
    Array.prototype.forEach.call(grid.querySelectorAll(".cmp-panel canvas"), function(c){
      c.dataset.cmpPage = String(cmpPage);
    });
    syncCmpPage();
    layoutCompare();
    setTimeout(layoutCompare, 60);   // 等这一帧布局稳定后再量一次
  }
  function closeCompare(){
    document.body.classList.remove("cmp-on");
    cmpInks = []; cmpAspects = [];
    $("cmpGrid").innerHTML = "";
  }
  $("cmpClose").onclick = function(e){ e.stopPropagation(); closeCompare(); };
  $("cmpPrev").onclick = function(e){ e.stopPropagation(); stepCmpPage(-1); };
  $("cmpNext").onclick = function(e){ e.stopPropagation(); stepCmpPage(1); };
  $("cmpMode").onclick = function(e){
    e.stopPropagation();
    cmpLayout = cmpLayout === "4" ? "2" : "4";
    this.textContent = cmpLayout === "4" ? "1×4" : "2×2";
    layoutCompare();
  };
  $("cmpGrid").onclick = function(e){
    if (e.target.closest(".cmp-lbl")) return;   // 点名字 = 评价菜单，不切换解法
    const p = e.target.closest(".cmp-panel");
    if (!p) return;
    qSol = Number(p.dataset.sol) || 1;   // 点哪一格 = 回到那种解法继续写
    // 同屏里看到第几页，回到板书就接着写那一页（不用再手动上移）
    if (window.__novaBoardGoPage) window.__novaBoardGoPage(cmpPage);
    closeCompare();
    renderQView();
    syncQScope();
    applyQShow();
    toast(qSol === 1 ? "解 1 · 本页默认板书" : "解 " + qSol + " · 独立板书");
  };

  // 撤销 / 重做：按操作发生顺序跨两层回退，所以「清空」「删图形」也能撤回
  function undoAny(){
    let guard = opStack.length + 2;
    while (opStack.length && guard-- > 0){
      const id = opStack.pop();
      const s = surfaceOf(id);
      if (s.canUndo()){ redoStack.push(id); s.undo(); return; }
    }
    if (boardInk.canUndo()) boardInk.undo();
    else if (stageInk.canUndo()) stageInk.undo();
  }
  function redoAny(){
    let guard = redoStack.length + 2;
    while (redoStack.length && guard-- > 0){
      const id = redoStack.pop();
      const s = surfaceOf(id);
      if (s.canRedo()){ opStack.push(id); s.redo(); return; }
    }
  }

  // 橡皮图章：用 DOM 跟随手指，不重绘画布，所以不卡
  function moveDot(x, y){
    const d = $("inkDot");
    if (!d) return;
    d.style.left = x + "px";
    d.style.top = y + "px";
    d.classList.add("show");
  }
  function hideDot(){ const d = $("inkDot"); if (d) d.classList.remove("show"); }

  let toastTimer = null;
  function toast(text){
    const el = $("inkToast");
    if (!el) return;
    el.textContent = text;
    el.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function(){ el.classList.remove("show"); }, 1800);
  }

  function applyInk(){
    const boardIn = boardPen || eraseOn || selectOn || geoOn;
    const stageIn = stagePen || eraseOn || geoOn;
    const boardMode = eraseOn ? "erase" : (geoOn ? "geo" : (selectOn ? "select" : "pen"));
    const stageMode = eraseOn ? "erase" : (geoOn ? "geo" : "pen");
    boardInk.input(boardIn, boardMode);
    stageInk.input(stageIn, stageMode);
    document.body.classList.toggle("ink-on", boardIn);
    document.body.classList.toggle("annot-on", stageIn);
    document.body.classList.toggle("ink-erase", eraseOn);
    document.body.classList.toggle("ink-select", selectOn && !eraseOn && !geoOn);
    $("inkBtn").classList.toggle("on", boardPen);
    $("annotBtn").classList.toggle("on", stagePen);
    $("eraseBtn").classList.toggle("on", eraseOn);
    $("inkSelect").classList.toggle("on", selectOn);
    $("grpGeo").classList.toggle("act", geoOn);
    document.querySelectorAll(".bpanel [data-geo]").forEach(function(b){
      b.classList.toggle("on", geoOn && b.getAttribute("data-geo") === geoTool);
    });
    if (!eraseOn) hideDot();
    refreshInk();
    refreshTabMarks();
  }
  // 四个工具分组：同一时间只开一个面板，点分组按钮再点一次收起
  const PANELS = [["grpWrite", "panWrite"], ["grpPen", "panPen"], ["grpGeo", "panGeo"],
                  ["grpEdit", "panEdit"], ["grpView", "panView"]];
  function closePanels(){
    PANELS.forEach(function(p){ $(p[1]).classList.remove("open"); $(p[0]).classList.remove("on"); });
  }
  function togglePanel(btnId){
    const target = PANELS.filter(function(p){ return p[0] === btnId; })[0];
    if (!target) return;
    const wasOpen = $(target[1]).classList.contains("open");
    closePanels();
    if (!wasOpen){ $(target[1]).classList.add("open"); $(target[0]).classList.add("on"); }
  }
  PANELS.forEach(function(p){
    $(p[0]).onclick = function(){ togglePanel(p[0]); };
  });
  applyInk();

  function refreshPenUI(){
    if ($("palmBtn")) $("palmBtn").classList.toggle("on", !!prefs.palm);
    document.querySelectorAll(".bpanel [data-pw]").forEach(function(b){
      b.classList.toggle("on", Math.abs(parseFloat(b.getAttribute("data-pw")) - prefs.penW) < 0.05);
    });
    let preset = false;
    document.querySelectorAll(".bpanel [data-pc]").forEach(function(b){
      const on = String(b.getAttribute("data-pc")).toLowerCase() === prefs.penC.toLowerCase();
      if (on) preset = true;
      b.classList.toggle("on", on);
    });
    const pick = $("penColor");
    if (pick){
      pick.value = prefs.penC;
      pick.classList.toggle("on", !preset);   // 用了自定义颜色就高亮取色器
    }
    $("gridBtn").classList.toggle("on", !!prefs.grid);
  }

  $("inkBtn").onclick = function(){
    boardPen = !boardPen;
    // 手写和画图 / 圈选 / 橡皮抢同一支笔：开手写就自动退出它们，避免「点了手写却写不上」
    if (boardPen){
      if (geoOn){ geoOn = false; }
      if (selectOn) selectOn = false;
      if (eraseOn) eraseOn = false;
    }
    applyInk();
    refreshTabMarks();
  };
  $("annotBtn").onclick = function(){
    stagePen = !stagePen;
    if (stagePen){
      if (geoOn) geoOn = false;
      if (selectOn) selectOn = false;
      if (eraseOn) eraseOn = false;
    }
    applyInk();
    refreshTabMarks();
  };
  $("eraseBtn").onclick = function(){
    eraseOn = !eraseOn;
    if (eraseOn){ geoOn = false; selectOn = false; }
    applyInk();
    refreshTabMarks();
  };
  // 掌擦：手掌大面积触屏 = 橡皮（几个学生可以各自擦自己的，不抢别人的笔）
  $("palmBtn").onclick = function(){
    prefs.palm = !prefs.palm;
    savePrefs(); refreshPenUI();
    toast(prefs.palm ? "掌擦已开：手掌压屏就擦" : "掌擦已关：手掌不会再擦掉笔画");
  };
  $("inkSelect").onclick = function(){
    selectOn = !selectOn;
    if (selectOn) geoOn = false;
    applyInk();
    refreshTabMarks();
  };
  document.querySelectorAll(".bpanel [data-pw]").forEach(function(b){
    b.onclick = function(){
      prefs.penW = parseFloat(b.getAttribute("data-pw"));
      savePrefs(); refreshPenUI();
    };
  });
  document.querySelectorAll(".bpanel [data-pc]").forEach(function(b){
    b.onclick = function(){
      prefs.penC = String(b.getAttribute("data-pc"));
      savePrefs(); refreshPenUI();
    };
  });
  $("penColor").oninput = function(){
    prefs.penC = this.value;
    savePrefs(); refreshPenUI();
  };
  $("gridBtn").onclick = function(){
    prefs.grid = !prefs.grid;
    savePrefs(); applyPrefs(); refreshPenUI();
  };
  refreshPenUI();

  $("inkUndo").onclick = function(){ undoAny(); };
  $("inkRedo").onclick = function(){ redoAny(); };
  // 清空：看「书写」组里谁开着 —— 只开批注就只清批注，两个都开就都清（有撤销兜底）
  $("inkClear").onclick = function(){
    if (stagePen && !boardPen){ stageInk.clear(); toast("已清空批注 · 可撤销"); }
    else if (boardPen && stagePen){ boardInk.clear(); stageInk.clear(); toast("已清空板书 + 批注 · 可撤销"); }
    else { boardInk.clear(); toast("已清空板书 · 可撤销"); }
  };
  // 两侧竖排「清屏」：一次擦掉本页全部手写 + 批注（误点也能撤销回来）
  ["clrL", "clrR"].forEach(function(id){
    const b = $(id);
    if (!b) return;
    b.onclick = function(){
      boardInk.clear(); stageInk.clear();
      toast("已清屏 · 可撤销");
    };
  });
  // 画图面板的子分类：基本 / 三角形 / 四边形 / 函数
  document.querySelectorAll("#panGeo [data-gtab]").forEach(function(b){
    b.onclick = function(){
      const key = b.getAttribute("data-gtab");
      document.querySelectorAll("#panGeo [data-gtab]").forEach(function(x){ x.classList.toggle("on", x === b); });
      document.querySelectorAll("#panGeo [data-gpage]").forEach(function(p){
        p.hidden = p.getAttribute("data-gpage") !== key;
      });
    };
  });
  // 标注开关：没选图形时改「新建默认」，选了图形就只改这一个
  const OPTS = [["optLetters", "letters"], ["optDims", "dims"], ["optAngles", "angles"],
                ["optCoord", "coord"], ["optDash", "dash"]];
  function refreshOptUI(){
    const sel = boardInk.selectedShape() || stageInk.selectedShape();
    OPTS.forEach(function(p){
      $(p[0]).classList.toggle("on", sel ? !!sel[p[1]] : !!geoOpt[p[1]]);
    });
    refreshTabMarks();
  }
  window.__inkOptChanged = refreshOptUI;
  refreshOptUI();
  const OPT_NAMES = { letters: "全标", dims: "长度", angles: "角度", coord: "坐标", dash: "虚线" };
  OPTS.forEach(function(p){
    $(p[0]).onclick = function(){
      const done = boardInk.toggleOption(p[1]) || stageInk.toggleOption(p[1]);
      if (!done) geoOpt[p[1]] = !geoOpt[p[1]];
      const sel = boardInk.selectedShape() || stageInk.selectedShape();
      const on = sel ? !!sel[p[1]] : !!geoOpt[p[1]];
      refreshOptUI();
      toast(done ? ("已" + (on ? "打开" : "关闭") + "这个图形的" + OPT_NAMES[p[1]])
                 : ("之后新画的图形" + (on ? "会带" : "不带") + OPT_NAMES[p[1]]));
    };
  });
  // 字母选择器：26 个字母 + 上标 / 下标，全部点选
  const LABELS = "ABCDEFGHIJKLMNOPQRSTUVWXYZ".split("");
  let lblBase = "", lblMark = "";
  (function lblInit(){
    const grid = $("lblGrid");
    LABELS.forEach(function(c){
      const b = document.createElement("button");
      b.textContent = c;
      b.onclick = function(){ lblBase = c; applyLabel(); };
      grid.appendChild(b);
    });
    document.querySelectorAll("#lblPick [data-mark]").forEach(function(b){
      b.onclick = function(){
        const m = b.getAttribute("data-mark");
        lblMark = (lblMark === m) ? "" : m;
        applyLabel();
      };
    });
    $("lblClear").onclick = function(){ applyLabel(true); };
    $("lblClose").onclick = function(){ $("lblPick").classList.remove("open"); };
  })();
  function markLabelUI(){
    document.querySelectorAll("#lblGrid button").forEach(function(b){
      b.classList.toggle("on", b.textContent === lblBase);
    });
    document.querySelectorAll("#lblPick [data-mark]").forEach(function(b){
      b.classList.toggle("on", b.getAttribute("data-mark") === lblMark);
    });
  }
  function applyLabel(clear){
    const txt = clear ? "" : (lblBase + lblMark);
    const done = boardInk.labelApply(txt) || stageInk.labelApply(txt);
    if (done) markLabelUI();
    if (clear) $("lblPick").classList.remove("open");
  }
  window.__inkLabelEdit = function(cur){
    lblBase = (cur || "A").charAt(0);
    lblMark = (cur || "").slice(1);
    $("lblPick").classList.add("open");
    markLabelUI();
  };
  window.__inkSelect = refreshOptUI;
  refreshOptUI();
  // 画图工具：点当前工具再点一次 = 退出画图
  document.querySelectorAll(".bpanel [data-geo]").forEach(function(b){
    b.onclick = function(){
      const t = b.getAttribute("data-geo");
      if (geoOn && geoTool === t){ geoOn = false; }
      else { geoOn = true; geoTool = t; }
      boardInk.cancelDraft(); stageInk.cancelDraft();
      applyInk();
      if (!geoOn) return;
      if (eraseOn){ toast("橡皮优先：要画图请先把橡皮关掉"); return; }
      if (boardPen || stagePen){ toast("画图期间手写 / 批注暂停；退出画图后自动恢复"); return; }
      {
        const need = TAP_COUNT[t];
        if (t === "free") toast("一个个点顶点，回到起点或点「完成」结束");
        else if (t === "perp") toast("先点一条线，再点要作垂线的位置（作高用）");
        else if (t === "para") toast("先点一条线，再点平行线要经过的位置");
        else if (t === "mid") toast("点一条边，直接在该边中点放一个点");
        else if (t === "join") toast("依次点两个已有的点，直接连成线段（点动了线跟着走）");
        else if (t === "letter") toast("点顶点给一个字母；再点已标的字母可改（有 26 个字母和上标下标）");
        else if (t === "symmetry") toast("先选中图形，再点一条对称轴（线段 / 直线 / 坐标轴）");
        else if (t === "central") toast("先选中图形，再点对称中心");
        else if (t === "translate") toast("先选中图形，点起点 → 再点终点，生成平移图形");
        else if (t === "rotate") toast("先选中图形，点旋转中心 → 再点方向，生成旋转图形");
        else if (t === "scaleUp" || t === "scaleDown") toast("先选中图形，再点放大 / 缩小");
        else if (need) toast("点 " + need + " 个顶点成形，点「完成」提前收尾");
      }
    };
  });
  $("geoDone").onclick = function(){
    const ok = boardInk.finishDraft() || stageInk.finishDraft();
    if (!ok) toast("先点够顶点，再点「完成」");
  };
  $("funcDraw").onclick = function(){ drawFuncExpr(($("funcExpr").value || "").trim()); };
  $("ineqDraw").onclick = function(){
    const raw = ($("ineqExpr").value || "").trim();
    if (!raw){ toast("先写一个不等式，例如 y>x^2"); return; }
    if (boardInk.addIneq(raw) || stageInk.addIneq(raw)){ toast("已画出 " + raw + " 表示的区域"); return; }
    toast("支持 y>f(x) / y<f(x) / x>常数 这几类");
  };
  document.querySelectorAll("#panGeo [data-func]").forEach(function(b){
    b.onclick = function(){
      const v = b.getAttribute("data-func");
      $("funcExpr").value = v;
      drawFuncExpr(v);
    };
  });
  function drawFuncExpr(raw){
    if (!raw){ toast("先写一个式子，例如 y=2x+1"); return; }
    try { compileExpr(raw)(1); }
    catch(e){ toast("式子有问题：" + e.message); return; }
    // 已经选中一条曲线：直接把它的解析式换掉（比删了重画顺手）
    if (boardInk.setExpr(raw) || stageInk.setExpr(raw)){ toast("已改成 " + raw); return; }
    // 优先画在正在用的那一层；某层画布没尺寸时自动换另一层
    const order = (stagePen && !boardPen) ? [stageInk, boardInk] : [boardInk, stageInk];
    for (let k = 0; k < order.length; k++){
      if (order[k].addFunc(raw)){ toast("已画出 " + raw); return; }
    }
    toast("当前没有可画的区域");
  }
  $("geoDel").onclick = function(){
    const done = boardInk.deleteShape() || stageInk.deleteShape();
    toast(done ? "已删除所选图形 · 可撤销" : "先用「选择」点一下要删的图形");
  };
  $("geoUndo").onclick = function(){ undoAny(); };
  $("geoRedo").onclick = function(){ redoAny(); };
  $("geoCopy").onclick = function(){
    const ok = boardInk.copyShape() || stageInk.copyShape();
    toast(ok ? "已复制所选图形 · 可撤销" : "先用「选择」点一个图形再复制");
  };
  // 板书区左右宽度：按当前实际宽度加减，记在本机，下次上课沿用
  function bumpBoard(step){
    const box = $("boardBox");
    const w = (box && box.getBoundingClientRect().width) || 380;
    const next = Math.round(Math.max(260, Math.min(1200, w + step)));
    document.documentElement.style.setProperty("--board-w", next + "px");
    prefs.bw = next; savePrefs();
    setTimeout(refreshInk, 80);
    setTimeout(fitStage, 60);
  }
  $("inkNarrow").onclick = function(){ bumpBoard(-80); };
  $("inkWide").onclick = function(){ bumpBoard(80); };
  // 板书全屏：整屏当黑板，写长题也够用；版面里的「展开」和工具条上的「全屏」是同一个开关
  function toggleBoardFull(){
    const full = document.body.classList.toggle("board-full");
    showQ = full;   // 全屏就露出题目条，退出全屏回到一块干净黑板
    applyQShow();
    ["inkFull", "fullBtn"].forEach(function(id){
      const b = $(id); if (!b) return;
      b.classList.toggle("on", full);
      if (id === "inkFull") b.textContent = full ? "收起" : "展开";
    });
    setTimeout(refreshInk, 60);
    setTimeout(fitStage, 80);
  }
  $("inkFull").onclick = toggleBoardFull;
  $("fullBtn").onclick = toggleBoardFull;
  window.addEventListener("resize", function(){
    setTimeout(refreshInk, 120);
    if (document.body.classList.contains("cmp-on")) setTimeout(layoutCompare, 150);
  });
  if (window.ResizeObserver){
    try { new ResizeObserver(function(){ stageInk.size(); }).observe($("pagewrap")); } catch(e){}
  }

  // 播放器会注入底部控制条：把本页控件并进同一条，整堂课只占一行
  function watchDock(){
    const dock = document.getElementById("nova-dock");
    const row = document.getElementById("nova-dock-row");
    if (!dock || !row){ setTimeout(watchDock, 400); return; }
    document.body.classList.add("has-dock");
    const bar = document.querySelector(".console");
    if (bar && bar.parentElement !== row) row.insertBefore(bar, row.firstChild);
    // 本页工具（版式 / 聚焦 / 跳读 / 等一等…）收进播放器的「工具」面板，底部只留翻页和环节
    if (bar){
      const grp = bar.querySelectorAll(".tools")[1];
      const panel = document.getElementById("nova-dock-tools");
      if (grp && panel && grp.parentElement !== panel) panel.insertBefore(grp, panel.firstChild);
    }
    function sync(){
      const h = dock.offsetHeight;
      if (h > 20) document.documentElement.style.setProperty("--dock", h + "px");
      setTimeout(fitStage, 30);
      setTimeout(sizeInk, 60);
    }
    sync();
    setTimeout(sync, 500);
    if (window.ResizeObserver){ try { new ResizeObserver(sync).observe(dock); } catch(e){} }
  }
  watchDock();

  // 图片全屏查看：点图片右上角「⛶」→ 铺满整屏看清细节；点任意处 / ✕ / Esc 关闭
  (function(){
    var full = document.createElement("div");
    full.id = "imgFull"; full.className = "imgfull";
    full.innerHTML = '<img alt=""><button class="imgfull-x" type="button" title="关闭（Esc）">✕</button>';
    document.body.appendChild(full);
    var pic = full.querySelector("img");
    function close(){ full.classList.remove("open"); document.body.classList.remove("imgfull-on"); }
    function open(src){
      if (!src) return;
      pic.src = src;
      full.classList.add("open");
      document.body.classList.add("imgfull-on");
    }
    window.__novaImgFullClose = close;
    // 捕获阶段：批注层 / 播放器控件不会把点击吞掉
    document.addEventListener("click", function(e){
      var t = e.target;
      if (!t || !t.closest) return;
      var btn = t.closest(".imgzoom");
      if (btn){
        e.preventDefault(); e.stopPropagation();
        var fig = btn.closest("figure"), im = fig && fig.querySelector("img");
        if (im) open(im.src);
        return;
      }
      if (full.classList.contains("open") &&
          (t === full || t === pic || t.closest(".imgfull-x"))) close();
    }, true);
    full.addEventListener("wheel", function(e){ e.preventDefault(); }, { passive: false });
  })();

  // MathJax 是 gzip 内嵌、异步解压加载的：首屏渲染时它可能还没到，
  // 到了之后调这里重排一次公式（typeset 成功后会自动重跑 fitStage）。
  // 注意：脚本刚注入时 window.MathJax 已存在但 typesetPromise 还没有，必须轮询等它可用，
  // 否则会「只标记已就绪、公式永远是源码状态」。
  window.__novaMathReady = function(){
    var n = 0;
    (function tick(){
      if (window.MathJax && MathJax.startup && MathJax.startup.promise){
        MathJax.startup.promise.then(function(){ try { typeset([$("body")]); } catch(e){} });
        return;
      }
      if (n++ < 200) setTimeout(tick, 50);
    })();
  };

  // 编辑器桥（课件编辑器窗口用）：直接读写课件数据并重渲染，不复制一套排版逻辑
  window.__novaEd = {
    D: D,
    flat: flat,
    prefs: prefs,
    render: render,
    go: go,
    savePrefs: savePrefs,
    pageIndex: function(){ return i; },
    rebuild: function(){
      flat.length = 0;
      (D.cycles || []).forEach(function(c, ci){
        (c.slides || []).forEach(function(s){ flat.push({ s: s, ci: ci, c: c }); });
      });
    },
    // 编辑态：揭示全部展开，改完再按 on=false 收回
    editShow: function(on){
      flat.forEach(function(it, idx){
        if (on) revealDone[idx] = gateCount(it.s);
        else delete revealDone[idx];
      });
      // 回到播放（预览）：游标回到每页第 1 步。编辑时整页展开到了最后一步，
      // 带着这个游标进预览的话，一点「下一步」就会直接翻页，看起来像所有内容同时出现
      if (!on) Object.keys(stepAt).forEach(function(k){ delete stepAt[k]; });
      render(true);
    },
    toast: function(t){ try { toastMsg(t); } catch(e){} }
  };

  function firstTypeset(){
    const item = flat[0];
    if (!item){ $("title").textContent = "暂无内容"; return; }
    render();
    startClock();
  }
  if (window.MathJax && MathJax.startup && MathJax.startup.promise){
    MathJax.startup.promise.then(firstTypeset).catch(firstTypeset);
  } else {
    firstTypeset();
  }
