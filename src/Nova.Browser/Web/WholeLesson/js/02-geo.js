  // ── 几何图（geo 块）：坐标是 0–100 的版面百分比（y 向下） ──
  // 一档（step 全为 1）= 几何静图；多档 = 按步骤时间线逐档画出来（几何动图）。
  function geoHtml(b){
    const shapes = b.shapes || [], marks = b.marks || [];
    // 几何动画（anim = point / line / plane）：动画块可能一个图元都没有（plane 预设只给 r / h）
    const anim = (b.anim || "").toLowerCase();
    if (!shapes.length && !marks.length && !anim) return "";
    let gs = 1;
    // until（显隐窗口终点）：设了 until 的图元要多给一拍，才看得到「擦掉之后」的干净终态
    const untilStage = function(x){ return (x && x.until > 0) ? x.until + 1 : 0; };
    shapes.forEach(function(s){ gs = Math.max(gs, s.step || 1, untilStage(s)); });
    marks.forEach(function(m){ gs = Math.max(gs, m.step || 1, untilStage(m)); });
    if (anim) gs = Math.max(gs, b.step || 1);
    gs = Math.max(1, Math.min(9, gs));
    // 动画块从第 1 拍就在场（显示静态首帧），到动画那一拍才开始播：
    // data-gbase=1 让档位跟着页步走（第 1 拍档位 1）；所有动画类型（point / line / plane / rotate）一致，
    // 否则 point / line / plane 会在刚进页就播，老师还没点「下一步」就错过动画。
    const bbStep = anim ? 0 : (b.step | 0);
    const data = JSON.stringify({
      shapes: shapes, marks: marks, objects: b.objects || [],
      anim: anim, duration: b.duration || 0, preset: b.preset || "",
      r: b.r || 0, h: b.h || 0, r1: b.r1 || 0, r2: b.r2 || 0,
      // rotate：sweep 为主，angle 是原型别名；endLabel 为主，imageLabels[0] 是家族化别名
      sweep: b.sweep || b.angle || 0,
      endLabel: b.endLabel || (b.imageLabels && b.imageLabels[0]) || "",
      // reflect：对称轴（折痕）= 两个构造点名
      axis: b.axis || [],
      // reflect：折哪侧 / 折多少度 / 重叠高亮 / 折痕推导
      side: b.side || "", foldAngle: b.foldAngle || 0, overlap: !!b.overlap, crease: b.crease || null,
      // net：立体展开图（cube / cuboid + dims + which + fold/unfold）
      net: b.net || "", dims: b.dims || [], which: b.which || 0, mode: b.mode || "fold",
      // customNet：任意 6 格布局（cells = 每格 4 点 [[x,y],...]）；布局只给位置，折法与判定在 07-net.js
      cells: b.cells || [],
      // 图形变换（translate / spin / dilate）：向量 / 中心 / 比；像的点与图元由投影期生成
      center: b.center || "", dx: b.dx || 0, dy: b.dy || 0,
      from: b.from || "", to: b.to || "", k: b.k || 0,
      step: anim ? (b.step | 0) : 0
    });
    return '<div class="' + tlCls(bbStep, "figbox") + '"' + tlAttr(bbStep) + ' data-gstages="' + gs + '"' +
           (anim ? ' data-gbase="1"' : '') + '>' +
           '<canvas class="geocv" data-geo="' + esc(data) + '"></canvas>' +
           '<div class="fstep"></div>' +
           (b.caption ? '<div class="cap">' + rich(b.caption) + '</div>' : '') + '</div>';
  }
  function geoTheme(){
    const dark = document.body.classList.contains("theme-dark");
    return {
      dark: dark,
      ink: dark ? "#dfe7ef" : "#1f2937",
      aux: dark ? "#e8b44c" : "#b45309",
      hot: dark ? "#ff8f6b" : "#d9480f",
      accent: dark ? "#7db4ff" : "#2563eb",
      grid: dark ? "rgba(223,231,239,.18)" : "rgba(31,41,55,.13)"
    };
  }
  // 函数表达式（模型写 x^2-2*x+1）：只放行数字 / x / 四则运算 / 括号 / 幂
  function geoEval(expr, x){
    var s = String(expr || "").replace(/\^/g, "**");
    if (!/^[0-9x+\-*/().,* ]+$/.test(s)) return null;
    try {
      var f = new Function("x", "return (" + s + ");");
      var y = f(x);
      return (typeof y === "number" && isFinite(y)) ? y : null;
    } catch(e){ return null; }
  }
  // 每页重画所有几何图；cur 为空 = 全部档都画（静图 / 不在时间线上的页）
  // 探针 / 验收钩子：按当前游标重绘一次几何（不改步号、不重播动画）
  window.__novaGeoRepaint = function(){ try { paintGeos(stepAt[i] || 1); } catch(e){} };
  // 编辑器钩子：只重画这一块画布（拖动文字时实时反馈，不整页重排）
  window.__novaGeoDraw = function(cv){ try { if (cv) drawGeo(cv, null); } catch(e){} };
  function paintGeos(cur){
    // 滑块+几何联动页：geo 进页全画（学生拖滑块时必须看到完整图，step 闸门忽略）
    const ps = flat[i] && flat[i].s;
    if (ps && ps.widget && ps.widget.kind === "slider") cur = null;
    document.querySelectorAll(".figbox[data-gstages]").forEach(function(el){
      // rotate 动画从第 1 拍就在场（bstep=0），但内部档位从第 1 拍起算（data-gbase=1）：
      // 第 1 拍是起始射线静态图，到第 2 拍（cur=2）才播；point / line / plane 沿用原节奏。
      const bsAttr = el.getAttribute("data-gbase") || el.getAttribute("data-bstep");
      const bs = +bsAttr || 0;
      const total = +el.getAttribute("data-gstages") || 1;
      const stage = cur == null ? total : Math.max(1, Math.min(total, cur - bs + 1));
      el.classList.toggle("in", cur == null || (cur >= bs && bs > 0) || bs === 0);
      const cv = el.querySelector("canvas.geocv");
      if (cv){ try { drawGeo(cv, stage); } catch(e){} }
      const tip = el.querySelector(".fstep");
      if (tip) tip.textContent = total > 1 ? "作图 " + stage + " / " + total : "";
    });
    // 卡片小图（cards[].geo）：不在页级时间线上，恒为静态全画。
    // 逐卡揭示时卡片还没登场 = display:none，host 高度是 0，这里跳过；
    // 该卡登场那一步 applyStep 会再调 paintGeos，到时按真实尺寸画。
    document.querySelectorAll("#body .cmp-fig canvas.geocv").forEach(function(cv){
      try { drawGeo(cv, null); } catch(e){}
    });
  }
  // ── 几何动画的渲染（geo.anim）：#rrggbgaa 把主题色转成带透明度的 rgba ──
  function geoHexA(hex, a){
    const m = /^#([0-9a-f]{6})$/i.exec(hex || "");
    if (!m) return hex;
    const n = parseInt(m[1], 16);
    return "rgba(" + ((n >> 16) & 255) + "," + ((n >> 8) & 255) + "," + (n & 255) + "," + a + ")";
  }
  // 点动成线：红点从起点匀速走到终点，留下连续轨迹；播完显示完整线段（含字母）
  // 坐标算式求值：只允许数字四则 + 括号 + 唯一标识符 v（递归下降，不做任意 eval，防注入）
  function evalArith(expr, v){
    const s = String(expr == null ? "" : expr).replace(/\s/g, "");
    let p = 0;
    function atom(){
      const m = /^(\d+(?:\.\d+)?)/.exec(s.slice(p));
      if (m){ p += m[1].length; return parseFloat(m[1]); }
      if (s[p] === "v"){ p++; return v; }
      if (s[p] === "("){ p++; const x = sum(); if (s[p] === ")") p++; return x; }
      if (s[p] === "-"){ p++; return -atom(); }
      if (s[p] === "+"){ p++; return atom(); }
      return NaN;
    }
    function term(){
      let x = atom();
      while (s[p] === "*" || s[p] === "/"){ const op = s[p++]; const y = atom(); x = op === "*" ? x * y : x / y; }
      return x;
    }
    function sum(){
      let x = term();
      while (s[p] === "+" || s[p] === "-"){ const op = s[p++]; const y = term(); x = op === "+" ? x + y : x - y; }
      return x;
    }
    const r = sum();
    return p === s.length ? r : NaN;
  }
  function sliderV(){
    const s = flat[i] && flat[i].s;
    if (!s || !s.widget || s.widget.kind !== "slider") return 0;
    const st = widgetState[i];
    return st && isFinite(st.value) ? st.value : Number(s.widget.initial);
  }
  function coordVal(o, axis){
    const e = axis === "x" ? o.xExpr : o.yExpr;
    if (e){ const r = evalArith(e, sliderV()); return isFinite(r) ? Math.max(0, Math.min(100, r)) : 0; }
    return Number(o[axis]) || 0;
  }
  function geoAnimPoint(A){
    const ctx = A.ctx, P = A.P, data = A.data, pr = A.pr;
    const objs = data.objects || [];
    const st = objs.filter(function(o){ return o && o.type === "point"; })[0];
    const en = objs.filter(function(o){ return o && o.type === "point"; })[objs.filter(function(o){ return o && o.type === "point"; }).length - 1];
    if (!st || !en) return;
    const a = P([st.x, st.y]), b = P([en.x, en.y]);
    const cx = a[0] + (b[0] - a[0]) * pr, cy = a[1] + (b[1] - a[1]) * pr;
    // 轨迹（已走过的路径）：60fps 下相邻帧间距远小于 2px，无断点
    ctx.beginPath(); ctx.moveTo(a[0], a[1]); ctx.lineTo(cx, cy);
    ctx.strokeStyle = A.pal.hot; ctx.lineWidth = Math.max(3, A.LW); ctx.stroke();
    // 起点灰点 + 当前红点
    ctx.beginPath(); ctx.arc(a[0], a[1], Math.max(3.4, A.LW * 0.9), 0, Math.PI * 2);
    ctx.fillStyle = A.pal.ink; ctx.globalAlpha = 0.45; ctx.fill(); ctx.globalAlpha = 1;
    ctx.beginPath(); ctx.arc(cx, cy, Math.max(4.5, A.LW * 1.3), 0, Math.PI * 2);
    ctx.fillStyle = A.pal.hot; ctx.fill();
    // 播完不再自画：静态底图在 up >= animStep 时已画结果线段 + 端点 + 字母，
    // 动画层再画一遍会出现重影线和两个 A / 两个 B。动画层只负责 pr<1 的过程。
    if (pr >= 1) return;
  }
  // 线动成面：红色线段沿指定方向平移，扫过的区域半透明逐渐填充；播完显示完整矩形
  function geoAnimLine(A){
    const ctx = A.ctx, P = A.P, data = A.data, pr = A.pr;
    const shapes = data.shapes || [];
    const CN = {};
    // 优先用 drawGeo 已解算的构造点（midpoint / foot / intersection / divide / 圆交点…）：
    // 只认 type:point 的原始 x/y，会让「折痕端点是中点」这类写法静默取不到坐标、动画不播
    if (A.CN) Object.keys(A.CN).forEach(function(k){ CN[k] = A.CN[k]; });
    (data.objects || []).forEach(function(o){
      if (o && o.id && (o.type || "").toLowerCase() === "point" && !CN[o.id]) CN[o.id] = [Number(o.x) || 0, Number(o.y) || 0];
    });
    const ptsOf = function(sh){
      const nm = sh.names || [];
      const out = [];
      nm.forEach(function(n){ if (CN[n]) out.push(P(CN[n])); });
      return out.length ? out : (sh.pts || []).map(P);
    };
    const lineSh = shapes.filter(function(s){ return (s.type || "").toLowerCase() === "segment"; })[0];
    const rectSh = shapes.filter(function(s){ return (s.type || "").toLowerCase() === "rect"; })[0];
    if (!lineSh || !rectSh) return;
    const lp = ptsOf(lineSh), rp = ptsOf(rectSh);
    if (lp.length < 2 || rp.length < 2) return;
    // 平移向量 = 初始线段 → 矩形对边：线段 [A,B] 要扫向矩形的对边（第 3 点 C 那一侧）。
    // 不能用 rp[1]-lp[1]——线段和矩形的第 2 点都是 B，差恒为 (0,0)，线就不动了。
    const far = rp.length >= 3 ? rp[2] : rp[rp.length - 1];
    const dx = far[0] - lp[1][0], dy = far[1] - lp[1][1];
    const cur = lp.map(function(p){ return [p[0] + dx * pr, p[1] + dy * pr]; });
    // 扫过的区域（逐渐填充）
    ctx.beginPath();
    ctx.moveTo(lp[0][0], lp[0][1]); ctx.lineTo(lp[1][0], lp[1][1]);
    ctx.lineTo(cur[1][0], cur[1][1]); ctx.lineTo(cur[0][0], cur[0][1]);
    ctx.closePath();
    ctx.fillStyle = geoHexA(A.pal.hot, 0.18); ctx.fill();
    // 当前线段 + 端点
    ctx.beginPath(); ctx.moveTo(cur[0][0], cur[0][1]); ctx.lineTo(cur[1][0], cur[1][1]);
    ctx.strokeStyle = A.pal.hot; ctx.lineWidth = Math.max(3, A.LW); ctx.stroke();
    [cur[0], cur[1]].forEach(function(p){
      ctx.beginPath(); ctx.arc(p[0], p[1], Math.max(3.4, A.LW * 1.15), 0, Math.PI * 2);
      ctx.fillStyle = A.pal.hot; ctx.fill();
    });
    // 播完：完整矩形（边 + 半透明面 + 顶点字母）
    if (pr >= 1){
      ctx.beginPath();
      ctx.moveTo(rp[0][0], rp[0][1]); ctx.lineTo(rp[1][0], rp[1][1]);
      ctx.lineTo(rp[2] ? rp[2][0] : rp[1][0], rp[2] ? rp[2][1] : rp[1][1]);
      ctx.lineTo(rp[3] ? rp[3][0] : rp[0][0], rp[3] ? rp[3][1] : rp[0][1]);
      ctx.closePath();
      ctx.fillStyle = geoHexA(A.pal.hot, 0.18); ctx.fill();
      ctx.strokeStyle = A.pal.hot; ctx.lineWidth = Math.max(2.5, A.LW * 0.9); ctx.stroke();
    }
  }
  // 射线绕端点旋转：起始射线 OA 逆时针扫过 sweep 度（180=平角、360=周角），
  // 动画中扫过弧随射线张开、端点带箭头；播完停在终止位置并给终止射线打标签（endLabel）。
  // 弧与射线都在像素空间按半径 R 画，画布非等比也不会把圆压成椭圆。
  function geoAnimRotate(A){
    const ctx = A.ctx, P = A.P, data = A.data, pr = A.pr;
    const shapes = data.shapes || [];
    const CN = {};
    // 优先用 drawGeo 已解算的构造点（midpoint / foot / intersection / divide / 圆交点…）：
    // 只认 type:point 的原始 x/y，会让「折痕端点是中点」这类写法静默取不到坐标、动画不播
    if (A.CN) Object.keys(A.CN).forEach(function(k){ CN[k] = A.CN[k]; });
    (data.objects || []).forEach(function(o){
      if (o && o.id && (o.type || "").toLowerCase() === "point" && !CN[o.id]) CN[o.id] = [Number(o.x) || 0, Number(o.y) || 0];
    });
    const ptsOf = function(sh){
      const nm = sh.names || [];
      const out = [];
      nm.forEach(function(n){ if (CN[n]) out.push(P(CN[n])); });
      if (out.length < 2) (sh.pts || []).forEach(function(p){ out.push(P(p)); });
      return out;
    };
    const rays = shapes.filter(function(s){ return (s.type || "").toLowerCase() === "ray"; });
    const ray = rays[0];
    if (!ray) return;
    const rp = ptsOf(ray);
    if (rp.length < 2) return;
    const O = rp[0], A0 = rp[1];
    const R = Math.hypot(A0[0] - O[0], A0[1] - O[1]);
    if (R < 2) return;
    const LW = A.LW;
    const sweep = Math.max(-360, Math.min(360, +data.sweep || 180));
    const th0 = Math.atan2(-(A0[1] - O[1]), A0[0] - O[0]);   // 数学方向（y 向上为正）
    // sweep 正 = 逆时针，负 = 顺时针（方位角「北偏东 40°」就是 -40）
    const th = th0 + sweep * Math.PI / 180 * pr;
    // 目标射线：方位角页里除起始射线外、方向与终止射线一致的那条（目标线 OA / OB 的 step 2 图元）。
    // 起始射线与目标射线不一定等长（P12 的 OS 比 OA 长），动画端点若沿用起始半径会冲过目标点、
    // 冒出第二个 A 字母；这里把半径从起始长度线性过渡到目标长度，终帧正好落在目标点。
    let targetEnd = null, targetStep = 0;
    const thEnd = th0 + sweep * Math.PI / 180;
    for (let k = 1; k < rays.length && !targetEnd; k++){
      const tp = ptsOf(rays[k]);
      if (tp.length < 2) continue;
      if (Math.hypot(tp[0][0] - O[0], tp[0][1] - O[1]) > Math.max(6, LW * 2)) continue;   // 必须同顶点
      const ta = Math.atan2(-(tp[1][1] - O[1]), tp[1][0] - O[0]);
      const dd = Math.atan2(Math.sin(ta - thEnd), Math.cos(ta - thEnd));
      if (Math.abs(dd) < 0.07){ targetEnd = tp[1]; targetStep = rays[k].step || 1; }   // < 4° 视为同一条终止射线
    }
    const R1 = targetEnd ? Math.hypot(targetEnd[0] - O[0], targetEnd[1] - O[1]) : R;
    const Rnow = R + (R1 - R) * pr;
    const E = [O[0] + Rnow * Math.cos(th), O[1] - Rnow * Math.sin(th)];
    const arrow = function(p0, p1, color, w){
      ctx.beginPath(); ctx.moveTo(p0[0], p0[1]); ctx.lineTo(p1[0], p1[1]);
      ctx.strokeStyle = color; ctx.lineWidth = w; ctx.stroke();
      const ang = Math.atan2(p1[1] - p0[1], p1[0] - p0[0]);
      const ah = Math.max(7, LW * 2.0);
      ctx.beginPath();
      ctx.moveTo(p1[0], p1[1]);
      ctx.lineTo(p1[0] - ah * Math.cos(ang - 0.42), p1[1] - ah * Math.sin(ang - 0.42));
      ctx.lineTo(p1[0] - ah * Math.cos(ang + 0.42), p1[1] - ah * Math.sin(ang + 0.42));
      ctx.closePath();
      ctx.fillStyle = color; ctx.fill();
    };
    // 起始射线（墨色，第一拍就在场）
    arrow(O, A0, A.pal.ink, Math.max(2.5, LW * 0.85));
    // 扫过弧（canvas 的 y 向下：数学逆时针 = anticlockwise=true）
    if (pr > 0.002){
      ctx.beginPath();
      ctx.arc(O[0], O[1], R, -th0, -th, sweep > 0);
      ctx.strokeStyle = A.pal.accent; ctx.lineWidth = Math.max(2.4, LW * 0.72); ctx.stroke();
    }
    // 运动射线（红，带箭头与端点圆点）
    if (pr > 0.002){
      arrow(O, E, A.pal.hot, Math.max(3, LW));
      ctx.beginPath(); ctx.arc(E[0], E[1], Math.max(4.2, LW * 1.2), 0, Math.PI * 2);
      ctx.fillStyle = A.pal.hot; ctx.fill();
    }
    // 字母：起始射线两端由静态底图负责，这里只补终止射线标签
    const fs = Math.round(Math.max(15, LW * 4.8));
    ctx.font = "700 " + fs + "px 'Microsoft YaHei UI',sans-serif";
    ctx.textAlign = "center"; ctx.textBaseline = "middle";
    // E 在扫过弧的圆上、A 也在圆上，标签再向外移就可能顶到画布边被裁（平角端点的 B 只剩半笔）；
    // 按字形宽高把标签中心夹回画布内，endLabel 多字（如 Bee）也不会缺笔画。
    const put = function(p, s, color, dx, dy){
      if (!s) return;
      ctx.fillStyle = color;
      const hw = ctx.measureText(s).width / 2 + 3;
      const hh = fs / 2 + 3;
      const x = Math.min(A.W - hw, Math.max(hw, p[0] + dx));
      const y = Math.min(A.H - hh, Math.max(hh, p[1] + dy));
      ctx.fillText(s, x, y);
    };
    // 起始射线两端（shapes.labels 优先，其次 names）由静态底图负责；终止标签只在静态底图没标时补
    // （目标射线已经出现在静态图上时，真实端点已有字母，再画一份会变成两个 A / 两个 B）
    const labeledByBase = targetEnd && targetStep <= A.up;
    if (pr >= 1 && data.endLabel && !labeledByBase){
      const ex = (E[0] - O[0]) / Rnow, ey = (E[1] - O[1]) / Rnow;
      put(E, data.endLabel, A.pal.hot, ex * 20, ey * 20);
    }
  }
  // 轴对称 / 折纸（reflect）：折痕把图形切成两侧，选中的那侧绕折痕翻到「空中」再落下。
  // 轨迹是真实折纸：以垂足 F 为圆心、r = |PF| 为半径，在垂直于纸面的平面内转 θ；
  // 画布外方向 z 按短缩系数 K 投影到画布方向 d：
  //   E(t) = F + r·cosθ·n + K·r·sinθ·d ，θ = angle·t
  // angle=180（默认）→ 平贴到另一侧，t=1 时 sinπ=0，落点与镜像零误差；
  // angle=90 → 立起（帐篷 / 二面角）；side:both 时两侧各转自己的角度，同时向观察者抬起。
  // θ 线性于 t = 角速度匀速。d 取「垂直于 n 且朝屏幕上方」的单位向量（= ±轴方向），
  // 保证任何折痕朝向下抬起量都肉眼可辨（固定取画布 −y 会在水平折痕时与 n 平行，抬起量退化为 0）。
  // 折痕三种给法：axis:[E,F] 两点；crease.perpBisector:[A,C]（把 A 折到 C）；
  // crease:{vertex,onto,through}（把 vertex 折到 onto 边上、折痕过 through）——坐标全由 Nova 解算。
  // 图形变换动画：translate 平移 / spin 旋转 / dilate 位似（灵犀《图形变换》契约）。
  // 过程画「移动中的像」（红）+ 辅助线（位似/旋转的中心连线、平移向量箭头）；
  // 终帧让位给静态层自动生成的像图元（step = 动画那一拍），与 point/line 同一条防泄底约定。
  const XF_TYPES = ["point", "segment", "line", "ray", "polygon", "polyline", "rect", "circle", "arc"];
  function geoAnimXform(A){
    const ctx = A.ctx, P = A.P, data = A.data, pr = A.pr, LW = A.LW, pal = A.pal;
    const kind = (data.anim || "").toLowerCase();
    if (pr >= 1) return;   // 终帧归静态层（自动生成的像图元），避免红像与结果重叠
    const CN = {};
    if (A.CN) Object.keys(A.CN).forEach(function(k){ CN[k] = A.CN[k]; });
    (data.objects || []).forEach(function(o){
      if (o && o.id && (o.type || "").toLowerCase() === "point" && !CN[o.id]) CN[o.id] = [Number(o.x) || 0, Number(o.y) || 0];
    });
    const angle = (Number(data.angle) || Number(data.sweep) || 0);
    const kk = Number(data.k) || 0;
    let vx = Number(data.dx) || 0, vy = Number(data.dy) || 0;
    if (data.from && data.to && CN[data.from] && CN[data.to]){
      vx = CN[data.to][0] - CN[data.from][0]; vy = CN[data.to][1] - CN[data.from][1];
    }
    const c = CN[data.center] || null;
    // 版面坐标下的插值变换：t=0 原图，t=1 像
    const T = function(p, t){
      if (kind === "translate") return [p[0] + vx * t, p[1] + vy * t];
      if (kind === "spin" && c){
        const th = angle * t * Math.PI / 180;
        const X = p[0] - c[0], Y = c[1] - p[1];
        return [c[0] + X * Math.cos(th) - Y * Math.sin(th), c[1] - (X * Math.sin(th) + Y * Math.cos(th))];
      }
      if (kind === "dilate" && c){
        const q = 1 + (kk - 1) * t;
        return [c[0] + q * (p[0] - c[0]), c[1] + q * (p[1] - c[1])];
      }
      return p;
    };
    const ptsOf = function(sh){
      const nm = sh.names || [];
      const out = [];
      nm.forEach(function(n){ if (CN[n]) out.push(CN[n]); });
      if (!out.length) (sh.pts || []).forEach(function(p){ out.push([Number(p[0]) || 0, Number(p[1]) || 0]); });
      return out;
    };
    const shapes = (data.shapes || []).filter(function(sh){
      return !sh.gen && !sh.fixed && XF_TYPES.indexOf((sh.type || "").toLowerCase()) >= 0;
    });
    const dbg = { kind: kind, pr: pr, img: {} };
    const rScreen = function(center, r){
      const a = P(center), b = P([center[0] + r, center[1]]);
      return Math.hypot(b[0] - a[0], b[1] - a[1]);
    };
    const q = 1 + (kk - 1) * pr;
    ctx.save();
    // 辅助线：旋转 / 位似画中心到原顶点与像顶点的连线；平移画向量箭头
    ctx.strokeStyle = pal.muted; ctx.lineWidth = Math.max(1.4, LW * 0.5);
    ctx.setLineDash([LW * 2, LW * 1.6]);
    if ((kind === "spin" || kind === "dilate") && c){
      const cp = P(c);
      shapes.forEach(function(sh){
        ptsOf(sh).forEach(function(p){
          const a = P(p), b = P(T(p, pr));
          ctx.beginPath(); ctx.moveTo(cp[0], cp[1]); ctx.lineTo(a[0], a[1]); ctx.stroke();
          ctx.beginPath(); ctx.moveTo(cp[0], cp[1]); ctx.lineTo(b[0], b[1]); ctx.stroke();
        });
      });
      ctx.setLineDash([]);
      ctx.fillStyle = pal.muted;
      ctx.beginPath(); ctx.arc(cp[0], cp[1], Math.max(3, LW * 1.1), 0, Math.PI * 2); ctx.fill();
    } else if (kind === "translate" && shapes.length){
      const all = ptsOf(shapes[0]);
      if (all.length){
        const mx = all.reduce(function(s, p){ return s + p[0]; }, 0) / all.length;
        const my = all.reduce(function(s, p){ return s + p[1]; }, 0) / all.length;
        const a = P([mx, my]), b = P(T([mx, my], pr));
        ctx.beginPath(); ctx.moveTo(a[0], a[1]); ctx.lineTo(b[0], b[1]); ctx.stroke();
        ctx.setLineDash([]);
        const th = Math.atan2(b[1] - a[1], b[0] - a[0]), hl = LW * 3;
        ctx.beginPath();
        ctx.moveTo(b[0], b[1]);
        ctx.lineTo(b[0] - hl * Math.cos(th - 0.42), b[1] - hl * Math.sin(th - 0.42));
        ctx.lineTo(b[0] - hl * Math.cos(th + 0.42), b[1] - hl * Math.sin(th + 0.42));
        ctx.closePath(); ctx.fillStyle = pal.muted; ctx.fill();
      }
    }
    ctx.setLineDash([]);
    // 移动中的像
    ctx.strokeStyle = pal.hot; ctx.fillStyle = pal.hot;
    ctx.lineWidth = LW * 1.1; ctx.lineCap = "round"; ctx.lineJoin = "round";
    shapes.forEach(function(sh){
      const t = (sh.type || "").toLowerCase();
      const src = ptsOf(sh);
      const img = src.map(function(p){ return T(p, pr); });
      img.forEach(function(p, i){
        const nm = (sh.names || [])[i] || (sh.labels || [])[i];
        if (nm) dbg.img[nm] = [Math.round(p[0] * 100) / 100, Math.round(p[1] * 100) / 100];
      });
      const pp = img.map(P);
      if (!pp.length && t !== "circle" && t !== "arc") return;
      if (t === "point"){
        ctx.beginPath(); ctx.arc(pp[0][0], pp[0][1], Math.max(4, LW * 1.4), 0, Math.PI * 2); ctx.fill();
      } else if (t === "circle" || t === "arc"){
        const cen = sh.center && CN[sh.center] ? CN[sh.center] : src[0];
        if (!cen) return;
        const r0 = Number(sh.r) > 0 ? Number(sh.r) : (src[1] ? Math.hypot(src[1][0] - cen[0], src[1][1] - cen[1]) : 0);
        const cc = P(T(cen, pr));
        const rr = rScreen(cen, r0) * (kind === "dilate" ? Math.abs(q) : 1);
        if (!(rr > 0)) return;
        let a0 = (Number(sh.from) || 0) * Math.PI / 180, a1 = (Number(sh.to) || 360) * Math.PI / 180;
        if (kind === "spin") { const th = angle * pr * Math.PI / 180; a0 -= th; a1 -= th; }
        if (kind === "dilate" && q < 0) { a0 += Math.PI; a1 += Math.PI; }
        ctx.beginPath();
        if (t === "circle") ctx.arc(cc[0], cc[1], rr, 0, Math.PI * 2);
        else ctx.arc(cc[0], cc[1], rr, -a1, -a0);   // 屏幕 y 向下：数学角取负
        ctx.stroke();
      } else {
        ctx.beginPath();
        pp.forEach(function(p, i){ if (i) ctx.lineTo(p[0], p[1]); else ctx.moveTo(p[0], p[1]); });
        if (t === "polygon" || t === "rect") ctx.closePath();
        ctx.stroke();
      }
      // 像的字母（A′）跟着移动
      const lbs = (sh.labels && sh.labels.length ? sh.labels : (sh.label ? [sh.label] : []));
      ctx.font = "700 " + Math.round(LW * 3.6) + "px system-ui, sans-serif";
      lbs.forEach(function(l, i){
        if (!l || !pp[i]) return;
        ctx.fillText(l + "′", pp[i][0] + LW * 2.2, pp[i][1] - LW * 2.2);
      });
    });
    ctx.restore();
    window.__novaXformDbg = dbg;
  }

  function geoAnimReflect(A){
    const ctx = A.ctx, P = A.P, data = A.data, pr = A.pr, LW = A.LW;
    const K = 0.35;                       // 画布外短缩系数（灵犀建议 0.3–0.4）
    const EPS = 0.01;
    const shapes = data.shapes || [];
    const CN = {};
    // 优先用 drawGeo 已解算的构造点（midpoint / divide / foot / intersection / 圆交点…）
    if (A.CN) Object.keys(A.CN).forEach(function(k){ CN[k] = A.CN[k]; });
    (data.objects || []).forEach(function(o){
      if (o && o.id && (o.type || "").toLowerCase() === "point" && !CN[o.id]) CN[o.id] = [Number(o.x) || 0, Number(o.y) || 0];
    });
    shapes.forEach(function(sh){
      const pp = sh.pts || [];
      (sh.names || []).forEach(function(n, i){ if (n && pp[i] && !CN[n]) CN[n] = pp[i]; });
      (sh.labels || []).forEach(function(n, i){ if (n && pp[i] && !CN[n]) CN[n] = pp[i]; });
    });
    const at = function(n){ return n && CN[n] ? P(CN[n]) : null; };
    const dist = function(a, b){ return Math.hypot(a[0] - b[0], a[1] - b[1]); };
    // 垂直平分线：过中点、方向垂直于 pq，取足够长的两点当折痕
    const perpBis = function(p, q){
      const mx = (p[0] + q[0]) / 2, my = (p[1] + q[1]) / 2;
      let vx = -(q[1] - p[1]), vy = q[0] - p[0];
      const vl = Math.hypot(vx, vy);
      if (vl < 1e-6) return null;
      vx /= vl; vy /= vl;
      const L = Math.max(vl, 80);
      return [[mx - vx * L, my - vy * L], [mx + vx * L, my + vy * L]];
    };
    // 线 ∩ 圆：返回 [沿直线正方向的解, 反方向的解]（与构造点 side 同约定）
    const lineCircle = function(lA, lB, c, r){
      const dx = lB[0] - lA[0], dy = lB[1] - lA[1], len2 = dx * dx + dy * dy;
      if (!(r > 0) || len2 < 1e-9) return null;
      const t = ((c[0] - lA[0]) * dx + (c[1] - lA[1]) * dy) / len2;
      const fx = lA[0] + t * dx, fy = lA[1] + t * dy;
      const h2 = r * r - ((fx - c[0]) * (fx - c[0]) + (fy - c[1]) * (fy - c[1]));
      if (h2 < 0) return null;
      const len = Math.sqrt(len2), ux = dx / len, uy = dy / len, h = Math.sqrt(h2);
      return [[fx + h * ux, fy + h * uy], [fx - h * ux, fy - h * uy]];
    };
    // ── 1. 折痕 ──
    let O = null, C = null;
    const ax = data.axis || [];
    if (ax.length >= 2){ O = at(ax[0]); C = at(ax[1]); }
    const cr = data.crease || null;
    if ((!O || !C) && cr){
      if ((cr.perpBisector || []).length >= 2){
        const p = at(cr.perpBisector[0]), q = at(cr.perpBisector[1]);
        if (p && q){ const pb = perpBis(p, q); if (pb){ O = pb[0]; C = pb[1]; } }
      } else if (cr.vertex && (cr.onto || []).length >= 2 && cr.through){
        const V = at(cr.vertex), L1 = at(cr.onto[0]), L2 = at(cr.onto[1]), Q = at(cr.through);
        if (V && L1 && L2 && Q){
          const sols = lineCircle(L1, L2, Q, dist(V, Q));
          if (sols){
            let T = sols[0];
            const nr = cr.near ? at(cr.near) : null;
            if (nr) T = dist(sols[0], nr) <= dist(sols[1], nr) ? sols[0] : sols[1];
            else if (Number(cr.side) === -1) T = sols[1];
            // 折痕就是 V→T 的垂直平分线（Q 因 |QV|=|QT| 必在其上）
            const pb = perpBis(V, T);
            if (pb){ O = pb[0]; C = pb[1]; }
          }
        }
      }
    }
    if (!O || !C) return;
    let ux = C[0] - O[0], uy = C[1] - O[1];
    const ul = Math.hypot(ux, uy);
    if (ul < 2) return;
    ux /= ul; uy /= ul;
    const nx = -uy, ny = ux;
    // 投影方向 d：与折痕 u、与垂向 n 都成 45°（±(u+n)、±(u-n) 四个候选里挑朝屏幕上方那个）。
    // 只沿折痕（±u）：both+90° 时两片会塌缩到折痕线上，看不出帐篷；
    // 只沿垂向（±n）：又退化成纸面内滑动（教师指出的「贴纸翻面」）。45° 两者都不退化。
    let dx = 0, dy = -1;
    const cands = [[ux + nx, uy + ny], [ux - nx, uy - ny], [-ux - nx, -uy - ny], [-ux + nx, -uy + ny]];
    for (let i = 0; i < cands.length; i++){
      const cx = cands[i][0], cy = cands[i][1];
      if (cy < -1e-9 || (Math.abs(cy) <= 1e-9 && cx > 0)){ dx = cx; dy = cy; break; }
    }
    const dl = Math.hypot(dx, dy) || 1;
    dx /= dl; dy /= dl;
    const sgn = function(p){ return (p[0] - O[0]) * uy - (p[1] - O[1]) * ux; };
    // ── 2. 被折图形：第一条过轴原点、不与折痕同向的 ray，或第一个 polygon ──
    let mode = "", anchor = null, src = [];
    for (let k = 0; k < shapes.length && !src.length; k++){
      const sh = shapes[k], ty = (sh.type || "").toLowerCase();
      const nm = sh.names || [], pp = sh.pts || [];
      const pt = function(i){ return at(nm[i]) || (pp[i] ? P(pp[i]) : null); };
      if (ty === "ray"){
        const p0 = pt(0), p1 = pt(1);
        if (!p0 || !p1) continue;
        if (dist(p0, O) > Math.max(6, LW * 2) && Math.abs(sgn(p0)) > Math.max(6, LW * 2)) continue;
        const ddx = p1[0] - p0[0], ddy = p1[1] - p0[1], dl = Math.hypot(ddx, ddy);
        if (dl < 2) continue;
        if (Math.abs(ddx * uy - ddy * ux) / dl < 0.02) continue;   // 与折痕同向 = 轴本身
        mode = "ray"; anchor = p0; src = [p1];
      } else if (ty === "polygon"){
        const vs = [];
        const cnt = Math.max(nm.length, pp.length);
        for (let i = 0; i < cnt; i++){ const q = pt(i); if (q) vs.push(q); }
        if (vs.length < 3) continue;
        mode = "polygon"; src = vs;
      }
    }
    if (!src.length) return;
    // ── 3. 半平面裁剪：折痕把多边形切成两侧（凸多边形精确；凹多边形见 Check 提示）──
    const clipHalf = function(poly, keep){
      const out = [];
      for (let i = 0; i < poly.length; i++){
        const a = poly[i], b = poly[(i + 1) % poly.length];
        const sa = sgn(a) * keep, sb = sgn(b) * keep;
        if (sa >= -EPS) out.push(a);
        if ((sa > EPS && sb < -EPS) || (sa < -EPS && sb > EPS)){
          const t = sa / (sa - sb);
          out.push([a[0] + t * (b[0] - a[0]), a[1] + t * (b[1] - a[1])]);
        }
      }
      return out;
    };
    const plus = mode === "polygon" ? clipHalf(src, 1) : [];
    const minus = mode === "polygon" ? clipHalf(src, -1) : [];
    // ── 4. 折哪侧 ──
    const groups = [];
    if (mode === "ray"){
      // 角也是一张纸：用「顶点 - 动点 - 折痕上同半径点」围出三角形 flap，
      // 这样折角平分线时也有和多边形折叠一样的三角形阴影，而不只有一条线
      const rl = dist(anchor, src[0]);
      const cpt = [anchor[0] + ux * rl, anchor[1] + uy * rl];
      groups.push({ pts: [anchor, src[0], cpt], kind: "ray" });
    } else {
      const spec = String(data.side || "").trim().toLowerCase();
      let fp = false, fm = false;
      if (spec === "both"){ fp = plus.length >= 3; fm = minus.length >= 3; }
      else if (spec === "+1") fp = true;
      else if (spec === "-1") fm = true;
      else if (spec && at(spec)){ const s = sgn(at(spec)); fp = s > EPS; fm = s < -EPS; }
      else {
        // 自动：crease.vertex 那侧优先；否则取第一个离轴顶点所在侧（对称轴对折时两侧等价）
        let ref = cr && cr.vertex ? at(cr.vertex) : null;
        if (!ref){ for (let i = 0; i < src.length; i++){ if (Math.abs(sgn(src[i])) > EPS){ ref = src[i]; break; } } }
        if (ref){ if (sgn(ref) > 0) fp = true; else fm = true; }
      }
      if (fp && plus.length >= 3) groups.push({ pts: plus, kind: "poly", other: minus });
      if (fm && minus.length >= 3) groups.push({ pts: minus, kind: "poly", other: plus });
      if (!groups.length) return;
    }
    // ── 5. 折叠运动 ──
    const thMax = (Number(data.foldAngle) || 180) * Math.PI / 180;
    const th = thMax * pr, cs = Math.cos(th), sn = Math.sin(th);
    const foldPt = function(p){
      const par = (p[0] - O[0]) * ux + (p[1] - O[1]) * uy;
      const per = (p[0] - O[0]) * nx + (p[1] - O[1]) * ny;
      const F = [O[0] + par * ux, O[1] + par * uy];
      const r = Math.abs(per);
      return {
        p: p, F: F, r: r, per: per,
        E: [F[0] + per * cs * nx + K * r * sn * dx, F[1] + per * cs * ny + K * r * sn * dy],
        M: [F[0] - per * nx, F[1] - per * ny]
      };
    };
    const folded = groups.map(function(g){ return { kind: g.kind, other: g.other, fs: g.pts.map(foldPt) }; });
    const arrow = function(p0, p1, color, w){
      ctx.beginPath(); ctx.moveTo(p0[0], p0[1]); ctx.lineTo(p1[0], p1[1]);
      ctx.strokeStyle = color; ctx.lineWidth = w; ctx.stroke();
      const ang = Math.atan2(p1[1] - p0[1], p1[0] - p0[0]);
      const ah = Math.max(7, LW * 2.0);
      ctx.beginPath();
      ctx.moveTo(p1[0], p1[1]);
      ctx.lineTo(p1[0] - ah * Math.cos(ang - 0.42), p1[1] - ah * Math.sin(ang - 0.42));
      ctx.lineTo(p1[0] - ah * Math.cos(ang + 0.42), p1[1] - ah * Math.sin(ang + 0.42));
      ctx.closePath(); ctx.fillStyle = color; ctx.fill();
    };
    const pathOf = function(pts, close){
      ctx.beginPath();
      pts.forEach(function(p, i){ if (i === 0) ctx.moveTo(p[0], p[1]); else ctx.lineTo(p[0], p[1]); });
      if (close) ctx.closePath();
    };
    // ── 6. 折痕：多边形模式画「线与图形的交线段」，ray 模式画轴两端出头 ──
    let tMin = -ul * 0.16, tMax = ul * 1.22;
    if (mode === "polygon"){
      let lo = Infinity, hi = -Infinity;
      for (let i = 0; i < src.length; i++){
        const a = src[i], b = src[(i + 1) % src.length];
        const sa = sgn(a), sb = sgn(b);
        if ((sa > EPS && sb < -EPS) || (sa < -EPS && sb > EPS) || Math.abs(sa) <= EPS){
          const t = Math.abs(sa - sb) < 1e-9 ? 0 : sa / (sa - sb);
          const q = [a[0] + t * (b[0] - a[0]), a[1] + t * (b[1] - a[1])];
          const tt = (q[0] - O[0]) * ux + (q[1] - O[1]) * uy;
          lo = Math.min(lo, tt); hi = Math.max(hi, tt);
        }
      }
      if (isFinite(lo) && isFinite(hi) && hi - lo > 1){
        const pad = (hi - lo) * 0.08;
        tMin = lo - pad; tMax = hi + pad;
      }
    }
    ctx.save();
    ctx.setLineDash([Math.max(9, LW * 3), Math.max(4, LW * 1.4), Math.max(2, LW * 0.7), Math.max(4, LW * 1.4)]);
    ctx.beginPath();
    ctx.moveTo(O[0] + ux * tMin, O[1] + uy * tMin);
    ctx.lineTo(O[0] + ux * tMax, O[1] + uy * tMax);
    ctx.strokeStyle = A.pal.accent; ctx.lineWidth = Math.max(2, LW * 0.6); ctx.stroke();
    ctx.restore();
    // ── 7. 空中半圆残影 + 对应点连线（轴垂直平分对应点连线）+ 垂足直角记号 ──
    let firstMark = true;
    folded.forEach(function(g){
      g.fs.forEach(function(f){
        if (f.r <= 3) return;                 // 落在折痕上的点不动
        if (pr > 0.02 && pr < 1){
          ctx.save();
          ctx.globalAlpha = 0.5;
          ctx.setLineDash([Math.max(3, LW * 1.1), Math.max(3, LW * 1.1)]);
          ctx.beginPath();
          for (let s = 0; s <= 24; s++){
            const a = thMax * s / 24;
            const qx = f.F[0] + f.per * Math.cos(a) * nx + K * f.r * Math.sin(a) * dx;
            const qy = f.F[1] + f.per * Math.cos(a) * ny + K * f.r * Math.sin(a) * dy;
            if (s === 0) ctx.moveTo(qx, qy); else ctx.lineTo(qx, qy);
          }
          ctx.strokeStyle = A.pal.accent; ctx.lineWidth = Math.max(1.3, LW * 0.38); ctx.stroke();
          ctx.restore();
        }
        if (pr > 0.02 && thMax > Math.PI * 0.99){
          ctx.save();
          ctx.setLineDash([Math.max(4, LW * 1.3), Math.max(4, LW * 1.3)]);
          ctx.beginPath(); ctx.moveTo(f.p[0], f.p[1]); ctx.lineTo(f.M[0], f.M[1]);
          ctx.strokeStyle = A.pal.aux; ctx.lineWidth = Math.max(1.4, LW * 0.4); ctx.stroke();
          ctx.restore();
          if (firstMark){
            firstMark = false;
            const s = Math.max(6, LW * 1.9);
            const sx = f.per > 0 ? nx : -nx, sy = f.per > 0 ? ny : -ny;
            ctx.beginPath();
            ctx.moveTo(f.F[0] + sx * s, f.F[1] + sy * s);
            ctx.lineTo(f.F[0] + sx * s + ux * s, f.F[1] + sy * s + uy * s);
            ctx.lineTo(f.F[0] + ux * s, f.F[1] + uy * s);
            ctx.strokeStyle = A.pal.aux; ctx.lineWidth = Math.max(1.4, LW * 0.42); ctx.stroke();
          }
        }
      });
    });
    // ── 8. 原位残影（ray 模式；多边形由静态底图保留原轮廓，不重复画）──
    if (pr > 0.02 && mode === "ray"){
      ctx.save();
      ctx.globalAlpha = 0.34;
      ctx.setLineDash([Math.max(5, LW * 1.6), Math.max(4, LW * 1.3)]);
      ctx.beginPath(); ctx.moveTo(anchor[0], anchor[1]); ctx.lineTo(src[0][0], src[0][1]);
      ctx.strokeStyle = A.pal.ink; ctx.lineWidth = Math.max(2, LW * 0.7); ctx.stroke();
      ctx.restore();
    }
    // ── 9. 正在折的部分（红）──
    folded.forEach(function(g){
      if (g.kind === "ray"){
        pathOf(g.fs.map(function(f){ return f.E; }), true);
        ctx.save(); ctx.globalAlpha = 0.13; ctx.fillStyle = A.pal.hot; ctx.fill(); ctx.restore();
        ctx.strokeStyle = A.pal.hot; ctx.lineWidth = Math.max(2, LW * 0.7); ctx.stroke();
        const E = g.fs[1].E;
        arrow(anchor, E, A.pal.hot, Math.max(3, LW));
        ctx.beginPath(); ctx.arc(E[0], E[1], Math.max(4.2, LW * 1.2), 0, Math.PI * 2);
        ctx.fillStyle = A.pal.hot; ctx.fill();
      } else {
        pathOf(g.fs.map(function(f){ return f.E; }), true);
        ctx.save(); ctx.globalAlpha = 0.13; ctx.fillStyle = A.pal.hot; ctx.fill(); ctx.restore();
        ctx.strokeStyle = A.pal.hot; ctx.lineWidth = Math.max(3, LW); ctx.stroke();
        g.fs.forEach(function(f){
          if (f.r <= 3) return;
          ctx.beginPath(); ctx.arc(f.E[0], f.E[1], Math.max(3.4, LW * 0.95), 0, Math.PI * 2);
          ctx.fillStyle = A.pal.hot; ctx.fill();
        });
      }
    });
    // ── 10. 重叠部分高亮（求重叠面积题）：折过去的部分 ∩ 不动的部分 ──
    if (data.overlap && pr > 0.98 && folded.length === 1 && folded[0].kind === "poly" &&
        thMax > Math.PI * 0.99 && (folded[0].other || []).length >= 3){
      const flap = folded[0].fs.map(function(f){ return f.M; });
      const clipPoly = function(subject, clip){
        // 画布 y 向下、多边形绕向不定：按有向面积定内外判据的符号。
        // 这里用的是 cross(p−a, e)（右手侧），所以正面积（逆时针）要取 −1，否则整个裁剪翻空。
        let area2 = 0;
        for (let i = 0; i < clip.length; i++){
          const p = clip[i], q = clip[(i + 1) % clip.length];
          area2 += p[0] * q[1] - q[0] * p[1];
        }
        const orient = area2 >= 0 ? -1 : 1;
        let out = subject.slice();
        for (let i = 0; i < clip.length && out.length; i++){
          const a = clip[i], b = clip[(i + 1) % clip.length];
          const ex = b[0] - a[0], ey = b[1] - a[1];
          const inside = function(p){ return ((p[0] - a[0]) * ey - (p[1] - a[1]) * ex) * orient >= -EPS; };
          const input = out; out = [];
          for (let j = 0; j < input.length; j++){
            const p = input[j], q = input[(j + 1) % input.length];
            const pin = inside(p), qin = inside(q);
            if (pin) out.push(p);
            if (pin !== qin){
              const sp = (p[0] - a[0]) * ey - (p[1] - a[1]) * ex;
              const sq = (q[0] - a[0]) * ey - (q[1] - a[1]) * ex;
              const t = sp / (sp - sq);
              out.push([p[0] + t * (q[0] - p[0]), p[1] + t * (q[1] - p[1])]);
            }
          }
        }
        return out;
      };
      const ov = clipPoly(flap, folded[0].other);
      if (ov.length >= 3){
        pathOf(ov, true);
        ctx.save(); ctx.globalAlpha = 0.3; ctx.fillStyle = A.pal.aux; ctx.fill(); ctx.restore();
        ctx.strokeStyle = A.pal.aux; ctx.lineWidth = Math.max(2, LW * 0.6); ctx.stroke();
      }
    }
    // ── 11. 终帧标签（ray 模式；静态底图已标过就不重复画）──
    if (pr >= 1 && mode === "ray" && data.endLabel){
      const E = folded[0].fs[1].E;
      const fs = Math.round(Math.max(15, LW * 4.8));
      ctx.font = "700 " + fs + "px 'Microsoft YaHei UI',sans-serif";
      ctx.textAlign = "center"; ctx.textBaseline = "middle";
      ctx.fillStyle = A.pal.hot;
      const el = dist(E, anchor) || 1;
      const ex = (E[0] - anchor[0]) / el, ey = (E[1] - anchor[1]) / el;
      const hw = ctx.measureText(data.endLabel).width / 2 + 3, hh = fs / 2 + 3;
      ctx.fillText(data.endLabel,
        Math.min(A.W - hw, Math.max(hw, E[0] + ex * 20)),
        Math.min(A.H - hh, Math.max(hh, E[1] + ey * 20)));
    }
  }
  // 面动成体：平面图形绕轴旋转 360°，线框随旋转逐渐形成（斜二测投影，y × 0.5）。
  // 核心：外侧点沿椭圆运动（x = R·cosθ，深度 = R·sinθ·压缩），只做水平缩放不真实。
  function geoAnimPlane(A){
    const ctx = A.ctx, data = A.data, pr = A.pr;
    const preset = (data.preset || "").toLowerCase();
    const W = A.W, H = A.H;
    const compressY = 0.5;
    const ang = pr * 2 * Math.PI;
    // 相对单位 → 像素：按预设的外接尺寸把图形放进画布（留 10% 边距）
    // 高度要把斜二测下底面椭圆的深度算进去（否则下底椭圆和母线会伸出画布被裁）
    const r = +data.r || 0, h = +data.h || 0, r1 = +data.r1 || 0, r2 = +data.r2 || 0;
    let uw = 2 * r, uh = h;
    if (preset === "rect-rotate-cylinder"){ uw = 2 * r; uh = h + r; }
    else if (preset === "right-triangle-rotate-cone"){ uw = 2 * r; uh = h + 0.5 * r; }
    else if (preset === "trapezoid-rotate-frustum"){ uw = 2 * Math.max(r1, r2); uh = h + 0.5 * (r1 + r2); }
    else if (preset === "semicircle-rotate-sphere"){ uw = 2 * r; uh = 2 * r; }
    const u = Math.max(4, Math.min((W * 0.8) / Math.max(0.1, uw), (H * 0.8) / Math.max(0.1, uh)));
    // 画部分椭圆（度 → 斜二测压扁的圆）
    const ell = function(cx, cy, rr, endDeg){
      if (rr <= 0 || endDeg <= 0) return;
      ctx.beginPath();
      for (let d = 0; d <= endDeg; d += 3){
        const a = d * Math.PI / 180;
        const x = cx + rr * Math.cos(a), y = cy + rr * Math.sin(a) * compressY;
        if (d === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
      }
      ctx.strokeStyle = A.pal.accent; ctx.lineWidth = 2; ctx.stroke();
    };
    // 旋转轴（竖直虚线）
    const axis = function(x, y0, y1){
      ctx.save();
      ctx.beginPath(); ctx.moveTo(x, y0); ctx.lineTo(x, y1);
      ctx.strokeStyle = A.pal.ink; ctx.globalAlpha = 0.4; ctx.lineWidth = 1;
      ctx.setLineDash([5, 5]); ctx.stroke();
      ctx.restore();
    };
    if (preset === "rect-rotate-cylinder"){
      const cx = W / 2, cy = H / 2;
      const R = r * u, Hh = h * u;
      const topY = cy - Hh / 2, botY = cy + Hh / 2;
      axis(cx, topY - R * compressY - 8, botY + R * compressY + 8);
      // ① 上下底椭圆（随旋转逐渐形成）
      const ep = Math.min(1, pr * 1.2) * 360;
      ell(cx, topY, R, ep); ell(cx, botY, R, ep);
      // ② 两条母线（逐渐显现）
      [0, 180].forEach(function(deg){
        const rad = deg * Math.PI / 180;
        const x = cx + R * Math.cos(rad);
        const y1 = topY + R * Math.sin(rad) * compressY;
        const y2 = botY + R * Math.sin(rad) * compressY;
        ctx.beginPath(); ctx.moveTo(x, y1);
        ctx.lineTo(x, y1 + (y2 - y1) * Math.min(1, pr * 2));
        ctx.strokeStyle = A.pal.hot; ctx.lineWidth = 2.5; ctx.stroke();
      });
      // ③ 旋转中的矩形（主角）：外侧点在圆上
      const rr = R * Math.cos(ang), dp = R * Math.sin(ang) * compressY;
      ctx.beginPath();
      ctx.moveTo(cx, topY); ctx.lineTo(cx + rr, topY + dp);
      ctx.lineTo(cx + rr, botY + dp); ctx.lineTo(cx, botY);
      ctx.closePath();
      ctx.fillStyle = geoHexA(A.pal.hot, 0.3); ctx.fill();
      ctx.strokeStyle = A.pal.hot; ctx.lineWidth = 2; ctx.stroke();
      ctx.beginPath(); ctx.moveTo(cx + rr, topY + dp); ctx.lineTo(cx + rr, botY + dp);
      ctx.strokeStyle = A.pal.hot; ctx.lineWidth = 2.5; ctx.stroke();
    } else if (preset === "right-triangle-rotate-cone"){
      const cx = W / 2, cy = H * 0.68;
      const R = r * u, Hh = h * u;
      const apexY = cy - Hh;
      axis(cx, apexY - 8, cy + R * compressY + 8);
      // ① 底面圆（略快于三角形，视觉更同步）
      ell(cx, cy, R, Math.min(1, pr * 1.15) * 360);
      // ② 母线（8 条，随旋转逐渐显现）
      const n = Math.min(8, Math.floor(pr * 8));
      for (let i = 0; i <= n; i++){
        const a = i * 45 * Math.PI / 180;
        ctx.beginPath(); ctx.moveTo(cx, apexY);
        ctx.lineTo(cx + R * Math.cos(a), cy + R * Math.sin(a) * compressY);
        ctx.strokeStyle = geoHexA(A.pal.hot, 0.4); ctx.lineWidth = 1; ctx.stroke();
      }
      // ③ 旋转中的直角三角形（主角）
      const tr = R * Math.cos(ang), td = R * Math.sin(ang) * compressY;
      ctx.beginPath();
      ctx.moveTo(cx, cy); ctx.lineTo(cx + tr, cy + td); ctx.lineTo(cx, apexY);
      ctx.closePath();
      ctx.fillStyle = geoHexA(A.pal.hot, 0.3); ctx.fill();
      ctx.strokeStyle = A.pal.hot; ctx.lineWidth = 2; ctx.stroke();
    } else if (preset === "trapezoid-rotate-frustum"){
      const cx = W / 2, cy = H / 2;
      const rT = r1 * u, rB = r2 * u, Hh = h * u;
      const topY = cy - Hh / 2, botY = cy + Hh / 2;
      axis(cx, topY - rT * compressY - 8, botY + rB * compressY + 8);
      // ① 下底圆先形成，② 上底圆后形成
      ell(cx, botY, rB, Math.min(1, pr * 1.3) * 360);
      ell(cx, topY, rT, Math.min(1, Math.max(0, (pr - 0.2) / 0.8)) * 360);
      // ③ 母线（8 条，连接上下底）
      const n = Math.min(8, Math.floor(pr * 8));
      for (let i = 0; i <= n; i++){
        const a = i * 45 * Math.PI / 180;
        ctx.beginPath();
        ctx.moveTo(cx + rT * Math.cos(a), topY + rT * Math.sin(a) * compressY);
        ctx.lineTo(cx + rB * Math.cos(a), botY + rB * Math.sin(a) * compressY);
        ctx.strokeStyle = geoHexA(A.pal.hot, 0.4); ctx.lineWidth = 1; ctx.stroke();
      }
      // ④ 旋转中的直角梯形（主角）
      const tR = rT * Math.cos(ang), bR = rB * Math.cos(ang);
      const tD = rT * Math.sin(ang) * compressY, bD = rB * Math.sin(ang) * compressY;
      ctx.beginPath();
      ctx.moveTo(cx, topY); ctx.lineTo(cx + tR, topY + tD);
      ctx.lineTo(cx + bR, botY + bD); ctx.lineTo(cx, botY);
      ctx.closePath();
      ctx.fillStyle = geoHexA(A.pal.hot, 0.3); ctx.fill();
      ctx.strokeStyle = A.pal.hot; ctx.lineWidth = 2; ctx.stroke();
    } else if (preset === "semicircle-rotate-sphere"){
      const cx = W / 2, cy = H / 2;
      const R = r * u;
      // ① 球外轮廓（随旋转逐渐形成）
      const op = Math.min(1, pr * 1.2);
      ctx.beginPath();
      ctx.arc(cx, cy, R, -Math.PI / 2, -Math.PI / 2 + Math.PI * 2 * op);
      ctx.strokeStyle = A.pal.accent; ctx.lineWidth = 2; ctx.stroke();
      // ② 赤道椭圆
      const eq = Math.min(1, Math.max(0, (pr - 0.1) / 0.9));
      if (eq > 0){
        ctx.beginPath();
        ctx.ellipse(cx, cy, R, R * compressY, 0, 0, Math.PI * 2 * eq);
        ctx.strokeStyle = A.pal.accent; ctx.lineWidth = 1.5; ctx.stroke();
      }
      // ③ 经线（6 条）
      const n = Math.min(6, Math.floor(pr * 6));
      for (let i = 0; i <= n; i++){
        const a = i * 30 * Math.PI / 180;
        const rx = Math.max(2, R * Math.abs(Math.cos(a)));
        ctx.beginPath();
        ctx.ellipse(cx, cy, rx, R, 0, 0, Math.PI * 2);
        ctx.strokeStyle = geoHexA(A.pal.accent, 0.3); ctx.lineWidth = 1; ctx.stroke();
      }
      // ④ 旋转中的半圆（主角，半径 = 球半径）+ 追踪点沿赤道椭圆运动
      const hs = Math.cos(ang);
      ctx.save();
      ctx.translate(cx, cy);
      ctx.beginPath(); ctx.moveTo(0, -R); ctx.lineTo(0, R);
      ctx.strokeStyle = A.pal.hot; ctx.lineWidth = 2; ctx.stroke();
      ctx.beginPath();
      if (hs >= 0) ctx.ellipse(0, 0, Math.max(3, R * hs), R, 0, -Math.PI / 2, Math.PI / 2);
      else ctx.ellipse(0, 0, Math.max(3, R * Math.abs(hs)), R, 0, Math.PI / 2, Math.PI * 3 / 2);
      ctx.strokeStyle = A.pal.hot; ctx.lineWidth = 2.5; ctx.stroke();
      const px = R * Math.cos(ang), py = R * Math.sin(ang) * compressY;
      ctx.beginPath(); ctx.arc(px, py, 5, 0, Math.PI * 2);
      ctx.fillStyle = A.pal.hot; ctx.fill();
      ctx.restore();
    }
  }
  function drawGeo(cv, upTo){
    let data;
    try { data = JSON.parse(cv.getAttribute("data-geo") || "{}"); } catch(e){ return; }
    // 编辑器拖动文字用：保留解析后的数据（改完直接重画，不用整页重排），
    // __geoLbls 记下这一帧所有可拖文字的命中框（画布 CSS 像素）
    cv.__geoData = data;
    cv.__geoLbls = [];
    const shapes = (data.shapes || []), marks = (data.marks || []);
    const host = cv.parentElement || cv;
    // 卡片小图（data-mini）：尺寸由卡片图区预算决定，不使用页级画布的 44vh / 260px 下限
    const mini = cv.getAttribute("data-mini") === "1";
    const hostW = mini ? Math.round(host.clientWidth) : Math.max(260, Math.round(host.clientWidth - 16));
    const hostH = mini ? Math.round(host.clientHeight) : 0;
    if (mini && (hostW < 40 || hostH < 40)) return;
    // 滑块+几何同屏页：画布高度预算收一档（下面还有滑块+读数），否则整页溢出
    const ps0 = mini ? null : (flat[i] && flat[i].s);
    const sliderPage = !!(ps0 && ps0.widget && ps0.widget.kind === "slider");
    const maxH = Math.round((window.innerHeight || 800) * (sliderPage ? 0.28 : 0.44));
    const dpr = Math.min(2, window.devicePixelRatio || 1);
    const pal = geoTheme();
    const up = upTo == null ? 99 : upTo;
    // 动画拍之前隐藏「动画结果图元」，否则进页就泄底（点动成线的整条线提前显示）。
    // 只针对 point / line：它们的结果是「被生成」的线/面；reflect / net 的图元是已知信息，不隐藏。
    const animKind = (data.anim || "").toLowerCase();
    const animStep = Math.max(1, (data.step | 0) || 1);
    const preAnim = (animKind === "point" || animKind === "line") && up < animStep;
    const pointObjs = (data.objects || []).filter(function(o){ return o && o.type === "point"; });
    const isTraceSegment = function(sh){
      if (pointObjs.length < 2) return false;
      const nm = sh.names || [];
      return nm.indexOf(pointObjs[0].id) >= 0 && nm.indexOf(pointObjs[pointObjs.length - 1].id) >= 0;
    };
    // ── 构造点：中点 / 垂足 / 交点由关系求解（与讲题课件同一套规格），图元用 names 引用 ──
    // 坐标与 pts 一样是 0–100 版面百分比；点改位置，引用它的线 / 角标 / 刻线跟着走。
    const CN = {};
    // 半径来源：一个点 = 到圆心距离；两个点 = 这两点之间的距离（|AB|）
    const radiusOf = function(ids, center){
      if (!ids || !ids.length) return 0;
      if (ids.length >= 2 && CN[ids[0]] && CN[ids[1]])
        return Math.hypot(CN[ids[0]][0] - CN[ids[1]][0], CN[ids[0]][1] - CN[ids[1]][1]);
      if (CN[ids[0]] && center)
        return Math.hypot(CN[ids[0]][0] - center[0], CN[ids[0]][1] - center[1]);
      return 0;
    };
    (data.objects || []).forEach(function(o){
      if (o && o.id && (o.type || "").toLowerCase() === "point" && !o.orbit) CN[o.id] = [coordVal(o, "x"), coordVal(o, "y")];
    });
    for (let pass = 0; pass < 6; pass++){
      (data.objects || []).forEach(function(o){
        if (!o || !o.id) return;
        const t = (o.type || "").toLowerCase();
        if (t === "midpoint" && CN[o.a] && CN[o.b]){
          CN[o.id] = [(CN[o.a][0] + CN[o.b][0]) / 2, (CN[o.a][1] + CN[o.b][1]) / 2];
        } else if (t === "divide" && CN[o.a] && CN[o.b]){
          // 定比分点：ratio "m:n" 即 AE:EB = m:n，E = A + m/(m+n)·(B−A)
          const rp = String(o.ratio || "1:1").split(/[:：]/);
          const dm = parseFloat(rp[0]), dn = parseFloat(rp.length > 1 ? rp[1] : rp[0]);
          if (isFinite(dm) && isFinite(dn) && dm >= 0 && dn > 0){
            const dk = dm / (dm + dn);
            CN[o.id] = [CN[o.a][0] + dk * (CN[o.b][0] - CN[o.a][0]),
                        CN[o.a][1] + dk * (CN[o.b][1] - CN[o.a][1])];
          }
        } else if (t === "foot" && CN[o.p] && (o.line || []).length >= 2 && CN[o.line[0]] && CN[o.line[1]]){
          const fA = CN[o.line[0]], fB = CN[o.line[1]], fC = CN[o.p];
          const fx = fB[0] - fA[0], fy = fB[1] - fA[1];
          const fk = ((fC[0] - fA[0]) * fx + (fC[1] - fA[1]) * fy) / ((fx * fx + fy * fy) || 1);
          CN[o.id] = [fA[0] + fk * fx, fA[1] + fk * fy];
        } else if (t === "intersection" && (o.l1 || []).length >= 2 && (o.l2 || []).length >= 2){
          const iA = CN[o.l1[0]], iB = CN[o.l1[1]], iC = CN[o.l2[0]], iD = CN[o.l2[1]];
          if (iA && iB && iC && iD){
            const den = (iB[0] - iA[0]) * (iD[1] - iC[1]) - (iB[1] - iA[1]) * (iD[0] - iC[0]);
            if (Math.abs(den) > 1e-9){
              const iu = ((iC[0] - iA[0]) * (iD[1] - iC[1]) - (iC[1] - iA[1]) * (iD[0] - iC[0])) / den;
              CN[o.id] = [iA[0] + iu * (iB[0] - iA[0]), iA[1] + iu * (iB[1] - iA[1])];
            }
          }
        } else if (t === "circleintersect"){
          // 两圆交点（尺规：以 A、B 为圆心、AB 为半径的两条弧的交点），side=1 取上方
          const c1 = CN[o.c1], c2 = CN[o.c2];
          if (c1 && c2){
            let r1 = Number(o.r1) || 0, r2 = Number(o.r2) || 0;
            if (!r1) r1 = radiusOf(o.through1, c1);
            if (!r2) r2 = radiusOf(o.through2, c2);
            const dx2 = c2[0] - c1[0], dy2 = c2[1] - c1[1], dc = Math.hypot(dx2, dy2);
            if (r1 > 0 && r2 > 0 && dc > 1e-9 && dc <= r1 + r2 && dc >= Math.abs(r1 - r2)){
              const aa = (r1 * r1 - r2 * r2 + dc * dc) / (2 * dc);
              const hh = Math.sqrt(Math.max(0, r1 * r1 - aa * aa));
              const mx = c1[0] + aa * dx2 / dc, my = c1[1] + aa * dy2 / dc;
              const ux2 = -dy2 / dc, uy2 = dx2 / dc;
              const q1 = [mx + hh * ux2, my + hh * uy2], q2 = [mx - hh * ux2, my - hh * uy2];
              CN[o.id] = Number(o.side) === -1
                ? (q1[1] > q2[1] ? q1 : q2)     // 下方（y 大）
                : (q1[1] < q2[1] ? q1 : q2);    // 上方（y 小）
            }
          }
        } else if (t === "linecircleintersect"){
          // 线 ∩ 圆（尺规：圆规的弧与射线相交）；side=1 取沿直线正方向的那个交点
          const lA = CN[(o.line || [])[0]], lB = CN[(o.line || [])[1]], oc = CN[o.center];
          if (lA && lB && oc){
            let rr = Number(o.r1) || 0;
            if (!rr) rr = radiusOf(o.through1, oc);
            const dx3 = lB[0] - lA[0], dy3 = lB[1] - lA[1], len2 = dx3 * dx3 + dy3 * dy3;
            if (rr > 0 && len2 > 1e-9){
              const tp = ((oc[0] - lA[0]) * dx3 + (oc[1] - lA[1]) * dy3) / len2;
              const fx = lA[0] + tp * dx3, fy = lA[1] + tp * dy3;
              const h2 = rr * rr - ((fx - oc[0]) * (fx - oc[0]) + (fy - oc[1]) * (fy - oc[1]));
              if (h2 >= 0){
                const len = Math.sqrt(len2), ux3 = dx3 / len, uy3 = dy3 / len, hh = Math.sqrt(h2);
                const p1 = [fx + hh * ux3, fy + hh * uy3], p2 = [fx - hh * ux3, fy - hh * uy3];
                const t1 = (p1[0] - lA[0]) * dx3 + (p1[1] - lA[1]) * dy3;
                const t2 = (p2[0] - lA[0]) * dx3 + (p2[1] - lA[1]) * dy3;
                CN[o.id] = Number(o.side) === -1
                  ? (t1 < t2 ? p1 : p2)
                  : (t1 > t2 ? p1 : p2);
              }
            }
          }
        } else if (o.orbit && CN[o.orbit.center]){
          // orbit 轨道点：B = O + r·(cos deg°, −sin deg°)，deg 正=逆时针、0°=正东（与 rotate 同约定）。
          // 不 clamp：夹到 0–100 会让点贴边、|OB|≠r，纯旋转变成旋转+伸缩（画读不符）。
          const oc = CN[o.orbit.center];
          const dg = evalArith(String(o.orbit.deg == null ? "0" : o.orbit.deg), sliderV());
          const rr = Number(o.orbit.r) || 0;
          if (isFinite(dg) && rr > 0){
            const th = dg * Math.PI / 180;
            CN[o.id] = [oc[0] + rr * Math.cos(th), oc[1] - rr * Math.sin(th)];
          }
        } else if (t === "translate" && CN[o.src]){
          // 平移生成点：向量 = from→to 两点差（优先），否则 dx/dy
          let dx = Number(o.dx) || 0, dy = Number(o.dy) || 0;
          if (o.a && o.b && CN[o.a] && CN[o.b]){ dx = CN[o.b][0] - CN[o.a][0]; dy = CN[o.b][1] - CN[o.a][1]; }
          CN[o.id] = [CN[o.src][0] + dx, CN[o.src][1] + dy];
        } else if (t === "spin" && CN[o.src] && CN[o.center]){
          // 旋转生成点：绕 center 转 ang 度（数学方向，逆时针为正；屏幕 y 向下要翻一次）
          const c = CN[o.center], p = CN[o.src];
          const th = (Number(o.ang) || 0) * Math.PI / 180;
          const X = p[0] - c[0], Y = c[1] - p[1];
          CN[o.id] = [c[0] + X * Math.cos(th) - Y * Math.sin(th),
                      c[1] - (X * Math.sin(th) + Y * Math.cos(th))];
        } else if (t === "dilate" && CN[o.src] && CN[o.center]){
          // 位似生成点：center + k·(src − center)，k 负 = 反向位似
          const c = CN[o.center], p = CN[o.src], kk = Number(o.k) || 0;
          CN[o.id] = [c[0] + kk * (p[0] - c[0]), c[1] + kk * (p[1] - c[1])];
        }
      });
    }
    // 解算好的点表挂到画布上，供动画层取用（动画层自己只认 type:point，构造点会取不到）
    cv.__novaGeoCN = CN;
    // 图元取点：有 names 就按名字解析（顺序保留），否则用 pts
    const shapePts = function(sh){
      const nm = sh.names || [];
      if (!nm.length) return sh.pts || [];
      const out = [];
      nm.forEach(function(n){ if (CN[n]) out.push(CN[n]); });
      return out;
    };
    const shapeLabels = function(sh, pts){
      const nm = sh.names || [];
      const lb = (sh.labels || []).slice();
      // labels 没写到这一位才自动补字母；显式写 "" 表示这一位不显示（不想要 E 这类辅助点字母时用）
      for (let i = 0; i < pts.length; i++) if (lb[i] === undefined && nm[i]) lb[i] = nm[i];
      return lb;
    };
    // ── 尺寸 ──
    // 有 objects 的构造图：x / y 用同一个像素比例（等比坐标），垂足、直角、等角弧在视觉上才成立；
    // 没有 objects 的老图继续按 0–100 版面百分比铺满，样子不变。
    // 卡片小图恒用 0–100 全幅等比：四张卡同一比例尺，学生横向对比才公平（不按各自包围盒放大）。
    const iso = !mini && (data.objects || []).length > 0;
    let W, H, P, kIso = 0, kMini = 0;
    if (mini){
      W = hostW;
      H = hostH;
      const pad = 0.08;
      const s = Math.min(W / (100 * (1 + 2 * pad)), H / (100 * (1 + 2 * pad)));
      kMini = s;
      const ox = (W - 100 * s) / 2, oy = (H - 100 * s) / 2;
      P = function(p){
        const x = Math.max(0, Math.min(100, Number(p[0]) || 0));
        const y = Math.max(0, Math.min(100, Number(p[1]) || 0));
        return [ox + x * s, oy + y * s];
      };
    } else if (iso){
      const bb = { x0: Infinity, y0: Infinity, x1: -Infinity, y1: -Infinity };
      shapes.forEach(function(sh){
        shapePts(sh).forEach(function(p){
          const x = Number(p[0]) || 0, y = Number(p[1]) || 0;
          if (x < bb.x0) bb.x0 = x;
          if (y < bb.y0) bb.y0 = y;
          if (x > bb.x1) bb.x1 = x;
          if (y > bb.y1) bb.y1 = y;
        });
        // 圆心 + 半径的圆弧：把弧的两个端点、跨度内的方向极值点、圆心都算进外框，弧才不会被裁
        if ((sh.type || "").toLowerCase() === "arc" && sh.center && CN[sh.center]){
          const c = CN[sh.center];
          let rr = Number(sh.r) || 0;
          if (!rr) rr = radiusOf(sh.through, c);
          if (rr > 0){
            let f = Number(sh.from) || 0, e = Number(sh.to) || 0;
            if (sh.near && CN[sh.near] && Number(sh.span) > 0){
              const dir = Math.atan2(CN[sh.near][1] - c[1], CN[sh.near][0] - c[0]) * 180 / Math.PI;
              f = -dir - Number(sh.span) / 2;
              e = -dir + Number(sh.span) / 2;
            }
            const span = ((e - f) % 360 + 360) % 360;
            [f, e, 0, 90, 180, 270].forEach(function(dd, i){
              if (i >= 2 && ((((dd - f) % 360) + 360) % 360) > span) return;
              const a = dd * Math.PI / 180;
              const x = c[0] + rr * Math.cos(a), y = c[1] - rr * Math.sin(a);
              bb.x0 = Math.min(bb.x0, x); bb.x1 = Math.max(bb.x1, x);
              bb.y0 = Math.min(bb.y0, y); bb.y1 = Math.max(bb.y1, y);
            });
            bb.x0 = Math.min(bb.x0, c[0]); bb.x1 = Math.max(bb.x1, c[0]);
            bb.y0 = Math.min(bb.y0, c[1]); bb.y1 = Math.max(bb.y1, c[1]);
          }
        }
      });
      // rotate 动画：扫过弧半径 = O 到端点，弧会甩出射线本身的外框。按整圆占位，
      // 否则水平射线 + 180° 时，弧的上下半圆会被自动外框裁到画布外，看起来像没画。
      if ((data.anim || "").toLowerCase() === "rotate"){
        const rayShapes = shapes.filter(function(sh){ return (sh.type || "").toLowerCase() === "ray"; });
        if (rayShapes.length){
          const rp = shapePts(rayShapes[0]);
          if (rp.length >= 2){
            const ox = Number(rp[0][0]) || 0, oy = Number(rp[0][1]) || 0;
            const rr = Math.hypot((Number(rp[1][0]) || 0) - ox, (Number(rp[1][1]) || 0) - oy);
            if (rr > 0 && isFinite(rr)){
              bb.x0 = Math.min(bb.x0, ox - rr); bb.x1 = Math.max(bb.x1, ox + rr);
              bb.y0 = Math.min(bb.y0, oy - rr); bb.y1 = Math.max(bb.y1, oy + rr);
            }
          }
        }
      }
      if (!isFinite(bb.x0)){ bb.x0 = 0; bb.y0 = 0; bb.x1 = 100; bb.y1 = 100; }
      const pad = (data.anim || "").toLowerCase() === "rotate" ? 6 : 4;   // rotate 外侧要放端点标签，多留一圈
      bb.x0 -= pad; bb.y0 -= pad; bb.x1 += pad; bb.y1 += pad;
      const bw = Math.max(1, bb.x1 - bb.x0), bh = Math.max(1, bb.y1 - bb.y0);
      const k = Math.min((hostW * 0.98) / bw, (maxH * 0.98) / bh);
      kIso = k;
      W = Math.max(160, Math.round(bw * k));
      H = Math.max(140, Math.round(bh * k));
      // 构造图不夹 0–100：交点在延长线上、垂足在边外都是正常的
      P = function(p){
        return [((Number(p[0]) || 0) - bb.x0) * k + (W - bw * k) / 2,
                ((Number(p[1]) || 0) - bb.y0) * k + (H - bh * k) / 2];
      };
    } else {
      W = hostW;
      H = Math.max(200, Math.round(Math.min(W * 0.62, maxH)));
      // 版面百分比 → 画布像素（留 7% 边距，避免字母贴边被裁）
      P = function(p){
        const x = Math.max(0, Math.min(100, Number(p[0]) || 0));
        const y = Math.max(0, Math.min(100, Number(p[1]) || 0));
        return [W * (0.07 + 0.86 * x / 100), H * (0.07 + 0.86 * y / 100)];
      };
    }
    cv.width = Math.round(W * dpr); cv.height = Math.round(H * dpr);
    if (!mini){ cv.style.width = W + "px"; cv.style.height = H + "px"; }
    const ctx = cv.getContext("2d");
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, W, H);
    ctx.lineCap = "round"; ctx.lineJoin = "round";
    // 线宽：投影 / 一体机上看，初中几何的线条要比以前粗一档（3.0 起，随画布宽度微调），
    // 但不能粗到把短线段画成一条黑杠。卡片小图按高度缩档（132px 图区 ≈ 2.2px）。
    const LW = mini ? Math.max(1.6, H / 60) : Math.max(3, Math.min(5, W / 300));
    // ── 几何动画（geo.anim）：point = 点动成线 / line = 线动成面 / plane = 面动成体 ──
    // 只有动画那一拍（up === step）播放；没到拍显示静态首帧，过了拍停在最终帧（动画留下的结果）。
    // 重播判定：data-geostage 记「这一档已经播过」——同档重绘（窗口缩放）不重播；
    // 回退到前面的拍会清标记，再回到这一拍才从头播。
    const anim = cv.__novaStaticLayer ? "" : (data.anim || "").toLowerCase();
    // 任意展开图（cells）由 net/stack 引擎自己画六格：静态层不再重复画一遍原图，否则折完还会留一条平铺的直条
    const hideShapes = cv.__novaHideShapes === true;
    if (anim){
      const animStep = Math.max(1, data.step | 0 || 1);
      const hasGeo = shapes.length > 0 || marks.length > 0;
      // 动画之后还有图元（后续 step 的辅助线 / 目标射线 / 度数标注）：过了拍要静态补画，动画的红结果让位
      const later = shapes.some(function(sh){ return (sh.step | 0) > animStep; }) ||
                    marks.some(function(mk){ return (mk.step | 0) > animStep; });
      // 动画下面先铺静态底图：过程只显示到动画前一拍（罗盘 / 已知线），终帧显示到当前拍（目标线 + 度数）。
      // 递归调 drawGeo 时用 __novaStaticLayer 跳过动画分支，复用整段静态渲染，避免动画层漏画图元 / 标注。
      const drawStaticBase = function(baseUp){
        cv.__novaStaticLayer = true;
        cv.__novaHideShapes = !!(data.cells && data.cells.length && (anim === "net" || anim === "stack"));
        try { drawGeo(cv, baseUp); }
        finally { cv.__novaStaticLayer = false; cv.__novaHideShapes = false; }
      };
      const drawFrame = function(pr){
        ctx.clearRect(0, 0, W, H);
        drawStaticBase(pr >= 1 ? up : Math.max(1, animStep - 1));
        const A = { ctx: ctx, pal: pal, W: W, H: H, LW: LW, P: P, data: data, pr: pr, up: up, CN: cv.__novaGeoCN || null };
        if (anim === "point") geoAnimPoint(A);
        else if (anim === "line") geoAnimLine(A);
        else if (anim === "rotate") geoAnimRotate(A);
        else if (anim === "reflect") geoAnimReflect(A);
        else if (anim === "net") geoAnimNet(A);
        else if (anim === "stack") geoAnimNet(A);
        else if (anim === "translate" || anim === "spin" || anim === "dilate") geoAnimXform(A);
        else geoAnimPlane(A);
      };
      const played = +cv.getAttribute("data-geostage") === animStep;
      // 同一拍内重绘（翻页刷新 / 缩放 / 主题切换 / 时间线重排）：动画正在播就别打断。
      // 少了这条，第二次重绘会取消 raf 并直接画最终帧 —— 看起来就是「没有动画，只有静态图」。
      if (cv.__novaGeoStop && up >= animStep) return;
      if (up === animStep && !played){
        cv.setAttribute("data-geostage", animStep);
        if (cv.__novaGeoStop){ try { cv.__novaGeoStop(); } catch(e){} cv.__novaGeoStop = null; }
        const dur = Math.max(500, Math.min(10000, +data.duration || 3000));
        const t0 = performance.now();
        let raf = 0;
        const frame = function(now){
          const pr = Math.min(1, (now - t0) / dur);
          drawFrame(pr);
          if (pr < 1){ raf = requestAnimationFrame(frame); }
          else { cv.__novaGeoStop = null; }
        };
        raf = requestAnimationFrame(frame);
        cv.__novaGeoStop = function(){ if (raf) cancelAnimationFrame(raf); };
        return;
      }
      if (cv.__novaGeoStop){ try { cv.__novaGeoStop(); } catch(e){} cv.__novaGeoStop = null; }
      if (up < animStep){
        // 没到拍：清重播标记；有图元按 step 显示静态首帧（落到下面的静态渲染），没图元画起始帧
        cv.removeAttribute("data-geostage");
        if (!hasGeo){ drawFrame(0); return; }
      } else {
        // 过了拍 / 已经播过：有后续图元就静态补画，否则停在最终帧（完整线段 / 扫过的面 / 立体线框）
        // 注意：动画这一拍的终帧也要「静态底图 + 动画结果」，不能直接 return，否则整块空白。
        if (later && up > animStep){
          drawStaticBase(up);   // 后续拍：让位给完整静态图（罗盘、目标射线、度数标注都在这里）
          return;
        }
        drawFrame(1);
        return;
      }
    }
    // 每个图元解析一次：坐标 / 标注后面（画线、刻线）都要用
    const SH = shapes.map(function(sh){
      const raw = shapePts(sh);
      return { sh: sh, pts: raw.map(P), labels: shapeLabels(sh, raw) };
    });
    // 字母 → 坐标（标注要用）
    const LM = {};
    SH.forEach(function(it){
      const pts = it.pts;
      if (it.sh.label && pts.length === 1) LM[it.sh.label] = pts[0];
      it.labels.forEach(function(l, k){
        if (l && pts[k]) LM[l] = pts[k];
      });
    });
    // 显隐窗口：step ≤ 当前拍 ≤ until 才可见；until 不写（0）= 永久可见（旧行为）
    const on = function(s){
      if (s.until > 0 && up > s.until) return false;   // 过了 until 就藏（瞬间消失，贴合「擦去」）
      return (s.step || 1) <= up;
    };
    const ink = function(s){ return s.color || pal.ink; };

    // ── 字母标注：统一排队，最后一次性摆放 ──
    // 要求「不打架」：字母之间、字母与线段 / 多边形边之间都不重叠。
    // 以前固定写在顶点右上方，三角形的顶点 A 就会掉进图形内部。
    const labelJobs = [];
    // dxs / dys：该图元顶点字母的手动偏移（与 labels 一一对应，0 = 自动）
    const queueLabels = function(labels, pts, shapeType, allPts, dxs, dys, si){
      if (!labels || !labels.length) return;
      labels.forEach(function(text, k){
        if (!text || !pts[k]) return;
        labelJobs.push({
          text: String(text), p: pts[k], type: shapeType, pts: allPts || pts,
          dx: (dxs && Number(dxs[k])) || 0, dy: (dys && Number(dys[k])) || 0,
          si: si == null ? -1 : si, k: k,
        });
      });
    };
    const segDist = function(px, py, a, b){
      const dx = b[0] - a[0], dy = b[1] - a[1];
      const L2 = dx * dx + dy * dy || 1;
      let tt = ((px - a[0]) * dx + (py - a[1]) * dy) / L2;
      tt = Math.max(0, Math.min(1, tt));
      return Math.hypot(px - (a[0] + tt * dx), py - (a[1] + tt * dy));
    };
    const placeLabels = function(){
      if (!labelJobs.length) return;
      // 所有可见的线段 / 边：字母的包围盒不能压上去
      const segs = [];
      const circs = [];   // 圆 / 圆弧：字母压上去也看不清（尺规作图的 D 正好落在弧上）
      SH.forEach(function(it){
        const t = (it.sh.type || "segment").toLowerCase();
        if (!on(it.sh)) return;
        const p = it.pts;
        if (t === "circle" && p.length >= 2){
          circs.push({ c: p[0], r: Math.hypot(p[1][0] - p[0][0], p[1][1] - p[0][1]) });
        } else if (t === "arc"){
          let cc = null, rr = 0;
          if (it.sh.center && CN[it.sh.center]){
            cc = P(CN[it.sh.center]);
            rr = radiusOf(it.sh.through, CN[it.sh.center]) || Number(it.sh.r) || 0;
            rr = rr * (mini ? kMini : (iso ? kIso : (W * 0.86 / 100)));
          } else if (p.length >= 3){
            cc = p[0];
            rr = Math.hypot(p[1][0] - cc[0], p[1][1] - cc[1]);
          }
          if (cc && rr > 2) circs.push({ c: cc, r: rr });
        } else if ((t === "segment" || t === "polyline" || t === "polygon") && p.length >= 2){
          for (let k = 0; k + 1 < p.length; k++) segs.push([p[k], p[k + 1]]);
          if (t === "polygon" && p.length > 2) segs.push([p[p.length - 1], p[0]]);
        } else if (t === "rect" && p.length === 4){
          // 四点写的矩形（线动成面的扫过面）：按顺序连成四边形
          for (let k = 0; k + 1 < p.length; k++) segs.push([p[k], p[k + 1]]);
          segs.push([p[3], p[0]]);
        } else if (t === "rect" && p.length >= 2){
          const x0 = Math.min(p[0][0], p[1][0]), x1 = Math.max(p[0][0], p[1][0]);
          const y0 = Math.min(p[0][1], p[1][1]), y1 = Math.max(p[0][1], p[1][1]);
          segs.push([[x0, y0], [x1, y0]], [[x1, y0], [x1, y1]], [[x1, y1], [x0, y1]], [[x0, y1], [x0, y0]]);
        } else if ((t === "line" || t === "ray") && p.length >= 2){
          const dx = p[1][0] - p[0][0], dy = p[1][1] - p[0][1];
          const L = Math.hypot(dx, dy) || 1, ux = dx / L, uy = dy / L, far = W + H;
          segs.push([t === "line" ? [p[0][0] - ux * far, p[0][1] - uy * far] : p[0],
                     [p[1][0] + ux * far, p[1][1] + uy * far]]);
        }
      });
      // 小图字号按图区高度缩档（132px ≈ 13px），否则 15px 的字母会把迷你图塞满
      const fs = mini ? Math.max(11, Math.round(H / 10)) : Math.round(Math.max(15, LW * 4.8));
      ctx.save();
      ctx.font = "700 " + fs + "px 'Microsoft YaHei UI',sans-serif";
      ctx.textAlign = "center"; ctx.textBaseline = "middle";
      const boxes = [];
      const DIRS = [[1, -1], [1, 1], [-1, -1], [-1, 1], [0, -1], [0, 1], [1, 0], [-1, 0]];
      labelJobs.forEach(function(j){
        const tw = ctx.measureText(j.text).width;
        const p = j.p;
        // 期望方向：多边形 / 折线 / 矩形顶点朝外；线段端点背离线段中点；其它点默认右上
        let out = [1, -1];
        if ((j.type === "polygon" || j.type === "polyline" || j.type === "rect") && j.pts.length >= 2){
          let cx = 0, cy = 0;
          j.pts.forEach(function(q){ cx += q[0]; cy += q[1]; });
          cx /= j.pts.length; cy /= j.pts.length;
          out = [p[0] - cx, p[1] - cy];
        } else if (j.type === "segment" && j.pts.length >= 2){
          const a = j.pts[0], b = j.pts[1];
          out = [p[0] - (a[0] + b[0]) / 2, p[1] - (a[1] + b[1]) / 2];
        }
        const oL = Math.hypot(out[0], out[1]) || 1;
        out = [out[0] / oL, out[1] / oL];
        const dirs = DIRS.slice().sort(function(a, b){
          const da = (a[0] * out[0] + a[1] * out[1]) / Math.hypot(a[0], a[1]);
          const db = (b[0] * out[0] + b[1] * out[1]) / Math.hypot(b[0], b[1]);
          return db - da;
        });
        let best = null, bestCost = 1e9;
        // 近圈先试（贴着顶点最自然）；近圈全被线 / 弧 / 别的字母占住时，退到远圈
        // （尺规作图的 D 正好落在弧与射线的交点上，贴着放怎么摆都压线，必须往外挪）
        const RINGS = mini
          ? [Math.max(7, LW * 2.6), Math.max(16, LW * 5.5)]
          : [Math.max(9, LW * 2.4), Math.max(30, LW * 7.5)];
        RINGS.forEach(function(gap, ri){
          dirs.forEach(function(d, di){
            const dl = Math.hypot(d[0], d[1]);
            const ux = d[0] / dl, uy = d[1] / dl;
            const hw = tw / 2 + 2, hh = fs / 2 + 2;
            const cx = p[0] + ux * (gap + Math.abs(ux) * tw / 2);
            const cy = p[1] + uy * (gap + fs / 2);
            let cost = di * 1.5 + ri * 12;                     // 同分时近圈 / 靠前的方向优先
            if (cx - hw < 2 || cx + hw > W - 2) cost += 60;     // 出画布
            if (cy - hh < 2 || cy + hh > H + 14) cost += 60;
            segs.forEach(function(sg){
              const dd = segDist(cx, cy, sg[0], sg[1]);
              if (dd < hh + 3) cost += 40 + (hh + 3 - dd);      // 压线
            });
            circs.forEach(function(ci){
              const dd = Math.abs(Math.hypot(cx - ci.c[0], cy - ci.c[1]) - ci.r);
              if (dd < hh + 3) cost += 40 + (hh + 3 - dd);      // 压在圆 / 弧上
            });
            boxes.forEach(function(bx){
              if (Math.abs(cx - bx[0]) < hw + bx[2] && Math.abs(cy - bx[1]) < hh + bx[3]) cost += 80;
            });
            if (cost < bestCost){ bestCost = cost; best = [cx, cy, hw, hh]; }
          });
        });
        if (!best) best = [p[0] + LW * 2.6, p[1] - LW * 2.2, tw / 2, fs / 2];
        let lx = best[0], ly = best[1];
        // 手动拖动过的字母：在自动位置基础上叠加偏移（版面 % → 画布 px），再夹回画布内
        if (j.dx || j.dy){
          lx += labelOffX(j.dx); ly += labelOffY(j.dy);
          lx = Math.min(W - tw / 2 - 2, Math.max(tw / 2 + 2, lx));
          ly = Math.min(H - fs / 2 - 2, Math.max(fs / 2 + 2, ly));
        }
        boxes.push([lx, ly, best[2], best[3]]);
        ctx.fillStyle = pal.ink;
        ctx.fillText(j.text, lx, ly);
        // 记命中框：编辑器里点住字母就能拖
        if (cv.__geoLbls && j.si >= 0){
          cv.__geoLbls.push({
            kind: "shape", si: j.si, k: j.k, text: j.text,
            x0: lx - tw / 2 - 3, y0: ly - fs / 2 - 3, x1: lx + tw / 2 + 3, y1: ly + fs / 2 + 3,
          });
        }
      });
      ctx.restore();
    };

    // 1) 坐标系 / 数轴（先画，压在下面）
    shapes.forEach(function(sh){
      if (hideShapes) return;
      if (!on(sh)) return;
      const t = (sh.type || "").toLowerCase();
      if (t !== "axes" && t !== "numberline") return;
      const o = P(sh.pts[0] || [50, 50]);
      const R = sh.range > 0 ? sh.range : (t === "axes" ? 5 : 10);
      const px = (t === "axes" ? W * 0.4 : W * 0.42) / R;
      ctx.save();
      ctx.strokeStyle = pal.ink; ctx.lineWidth = LW * 0.85; ctx.globalAlpha = 0.9;
      if (t === "axes"){
        // 网格
        ctx.strokeStyle = pal.grid; ctx.lineWidth = 1;
        for (var g = -R; g <= R; g++){
          const gx = o[0] + g * px, gy = o[1] - g * px;
          if (gx > 4 && gx < W - 4){ ctx.beginPath(); ctx.moveTo(gx, 6); ctx.lineTo(gx, H - 6); ctx.stroke(); }
          if (gy > 4 && gy < H - 4){ ctx.beginPath(); ctx.moveTo(6, gy); ctx.lineTo(W - 6, gy); ctx.stroke(); }
        }
        ctx.strokeStyle = pal.ink; ctx.lineWidth = LW;
        ctx.beginPath(); ctx.moveTo(6, o[1]); ctx.lineTo(W - 6, o[1]); ctx.stroke();
        ctx.beginPath(); ctx.moveTo(o[0], H - 6); ctx.lineTo(o[0], 6); ctx.stroke();
        ctx.fillStyle = pal.ink;
        ctx.beginPath(); ctx.moveTo(W - 6, o[1]); ctx.lineTo(W - 16, o[1] - 5); ctx.lineTo(W - 16, o[1] + 5); ctx.fill();
        ctx.beginPath(); ctx.moveTo(o[0], 6); ctx.lineTo(o[0] - 5, 16); ctx.lineTo(o[0] + 5, 16); ctx.fill();
        ctx.font = "600 " + Math.round(Math.max(12, LW * 4.4)) + "px 'Microsoft YaHei UI',sans-serif";
        ctx.fillText("x", W - 22, o[1] - 10);
        ctx.fillText("y", o[0] + 10, 20);
        // 原点
        ctx.fillText("O", o[0] - 16, o[1] + 18);
      } else {
        ctx.strokeStyle = pal.ink; ctx.lineWidth = LW;
        ctx.beginPath(); ctx.moveTo(8, o[1]); ctx.lineTo(W - 8, o[1]); ctx.stroke();
        ctx.beginPath(); ctx.moveTo(W - 8, o[1]); ctx.lineTo(W - 18, o[1] - 5); ctx.lineTo(W - 18, o[1] + 5); ctx.fill();
        // 刻度：整数 ±R
        ctx.font = Math.round(Math.max(11, LW * 4)) + "px 'Microsoft YaHei UI',sans-serif";
        for (var k = -R; k <= R; k++){
          const x = o[0] + k * px;
          if (x < 10 || x > W - 10) continue;
          ctx.beginPath(); ctx.moveTo(x, o[1] - 6); ctx.lineTo(x, o[1] + 6); ctx.stroke();
          if (k !== 0) ctx.fillText(String(k), x - 6, o[1] + 24);
        }
        ctx.fillText("0", o[0] - 5, o[1] + 24);
      }
      ctx.restore();
    });

    // 2) 函数曲线：用坐标系（没有就按版面中心）换算
    shapes.forEach(function(sh){
      if (hideShapes) return;
      if (!on(sh)) return;
      if ((sh.type || "").toLowerCase() !== "func") return;
      const ax = shapes.filter(function(x){ return (x.type || "").toLowerCase() === "axes"; })[0];
      const o = ax && ax.pts && ax.pts[0] ? P(ax.pts[0]) : [W / 2, H / 2];
      const R = (ax && ax.range > 0 ? ax.range : (sh.range > 0 ? sh.range : 5));
      const unit = (W * 0.4) / R;
      ctx.save();
      ctx.strokeStyle = sh.color || pal.hot; ctx.lineWidth = LW * 1.1;
      if (sh.dash){ ctx.setLineDash([LW * 3, LW * 2.4]); }
      ctx.beginPath();
      let started = false;
      const N = 240;
      for (let i = 0; i <= N; i++){
        const xv = -R + (2 * R) * i / N;
        const yv = geoEval(sh.expr, xv);
        if (yv == null || Math.abs(yv) > R * 4){ started = false; continue; }
        const px = o[0] + xv * unit, py = o[1] - yv * unit;
        if (py < -H || py > H * 2){ started = false; continue; }
        if (!started){ ctx.moveTo(px, py); started = true; }
        else ctx.lineTo(px, py);
      }
      ctx.stroke();
      ctx.restore();
    });

    // 3) 其余图元
    shapes.forEach(function(sh, si){
      if (hideShapes) return;
      if (!on(sh)) return;
      const t = (sh.type || "segment").toLowerCase();
      if (t === "axes" || t === "numberline" || t === "func") return;
      // 动画结果图元在动画拍之前不画（点动成线的整条线 / 线动成面的扫过面），避免进页泄底
      if (preAnim){
        if (animKind === "point" && t === "segment" && isTraceSegment(sh)) return;
        if (animKind === "line" && (t === "rect" || t === "polygon")) return;
      }
      const it = SH[si], pts = it.pts;
      const arcC = t === "arc" && it.sh.center && (Number(it.sh.r) > 0 || (it.sh.through || []).length > 0);
      const cirC = t === "circle" && it.sh.center && (Number(it.sh.r) > 0 || (it.sh.through || []).length > 0);
      if (!pts.length && !arcC && !cirC) return;
      ctx.save();
      ctx.strokeStyle = ink(sh); ctx.fillStyle = ink(sh);
      // 线宽可选字段 width（CSS px，clamp 2–12）；不填沿用全局 LW。虚线保持 8 折比例。
      const lw = Number(sh.width) > 0 ? Math.max(2, Math.min(12, Number(sh.width))) : LW;
      ctx.lineWidth = sh.dash ? lw * 0.8 : lw;
      if (sh.dash) ctx.setLineDash([lw * 3, lw * 2.2]);
      if (t === "point"){
        // 点径可选字段 dot（半径 px，clamp 4–16）；不填沿用 LW 比例。小图点径 ≈ H/38。
        const dr = Number(sh.dot) > 0 ? Math.max(4, Math.min(16, Number(sh.dot)))
                                      : (mini ? Math.max(2.6, H / 38) : Math.max(3.4, LW * 1.4));
        ctx.beginPath(); ctx.arc(pts[0][0], pts[0][1], dr, 0, Math.PI * 2); ctx.fill();
        if (sh.label) queueLabels([sh.label], pts, "point", pts, sh.labelDx, sh.labelDy, si);
      } else if (t === "segment" || t === "line" || t === "ray"){
        let a = pts[0], b = pts[1] || pts[0];
        if (t !== "segment"){
          const dx = b[0] - a[0], dy = b[1] - a[1];
          const len = Math.hypot(dx, dy) || 1;
          const ux = dx / len, uy = dy / len;
          const far = W + H;
          b = [b[0] + ux * far, b[1] + uy * far];
          if (t === "line") a = [a[0] - ux * far, a[1] - uy * far];
        }
        ctx.beginPath(); ctx.moveTo(a[0], a[1]); ctx.lineTo(b[0], b[1]); ctx.stroke();
        // 学段规范：线段两端各画一个明显的端点，射线只画起点，直线不画（无限延伸没有端点）
        if (t !== "line"){
          // 端点自动点跟随本图元线宽（保持 LW*1.15 的比例关系），线粗点也粗，不串珠
          const dot = mini ? Math.max(2.6, H / 38) : Math.max(4, lw * 1.15);
          const ends = t === "segment" ? [pts[0], pts[1] || pts[0]] : [pts[0]];
          ends.forEach(function(p2){
            ctx.beginPath(); ctx.arc(p2[0], p2[1], dot, 0, Math.PI * 2); ctx.fill();
          });
        }
        queueLabels(it.labels, pts, t, pts, sh.labelDx, sh.labelDy, si);
      } else if (t === "polygon" || t === "polyline"){
        ctx.beginPath();
        pts.forEach(function(p, i){ if (i === 0) ctx.moveTo(p[0], p[1]); else ctx.lineTo(p[0], p[1]); });
        if (t === "polygon") ctx.closePath();
        ctx.stroke();
        queueLabels(it.labels, pts, t, pts, sh.labelDx, sh.labelDy, si);
      } else if (t === "rect"){
        // 两点 = 对角；四点（线动成面的扫过面）= 按顺序连成四边形
        ctx.beginPath();
        if (pts.length >= 4){
          pts.forEach(function(p, i){ if (i === 0) ctx.moveTo(p[0], p[1]); else ctx.lineTo(p[0], p[1]); });
          ctx.closePath();
        } else {
          const x0 = Math.min(pts[0][0], pts[1][0]), x1 = Math.max(pts[0][0], pts[1][0]);
          const y0 = Math.min(pts[0][1], pts[1][1]), y1 = Math.max(pts[0][1], pts[1][1]);
          ctx.rect(x0, y0, x1 - x0, y1 - y0);
        }
        ctx.stroke();
        queueLabels(it.labels, pts, t, pts, sh.labelDx, sh.labelDy, si);
      } else if (t === "arc"){
        // 圆弧（尺规作图）两种写法：
        // ① 三点：pts[0] = 圆心，pts[1] / pts[2] = 弧两端的方向点（半径取 |圆心→pts[1]|）
        // ② 圆心 + 半径 + 起止角（度，数学方向 0=右、90=上）：{center, r, from, to}
        if (sh.center && CN[sh.center]){
          const cc = CN[sh.center];
          let rr = Number(sh.r) || 0;
          if (!rr) rr = radiusOf(sh.through, cc);
          if (rr > 0){
            const oc = P(cc);
            const rp = rr * (mini ? kMini : (iso ? kIso : (W * 0.86 / 100)));
            if (sh.near && CN[sh.near] && Number(sh.span) > 0){
              // 只画交点附近这一段：以「圆心 → near」为中线，span 度张开（尺规只保留交点附近的弧）
              const dir = Math.atan2(CN[sh.near][1] - cc[1], CN[sh.near][0] - cc[0]);   // 屏幕角（y 向下）
              const half = (Number(sh.span) / 2) * Math.PI / 180;
              ctx.beginPath();
              ctx.arc(oc[0], oc[1], rp, dir - half, dir + half, false);
              ctx.stroke();
            } else {
              const st = -(Number(sh.from) || 0) * Math.PI / 180;
              const en = -(Number(sh.to) || 0) * Math.PI / 180;
              ctx.beginPath();
              ctx.arc(oc[0], oc[1], rp, st, en, true);
              ctx.stroke();
            }
          }
        } else if (pts.length >= 3){
          const oc = pts[0], pa = pts[1], pb = pts[2];
          const r = Math.hypot(pa[0] - oc[0], pa[1] - oc[1]);
          if (r > 1){
            const a1 = Math.atan2(pa[1] - oc[1], pa[0] - oc[0]);
            const a2 = Math.atan2(pb[1] - oc[1], pb[0] - oc[0]);
            let dd = a2 - a1;
            while (dd <= 0) dd += Math.PI * 2;
            // 默认画劣弧；major = true 画优弧
            if (sh.major ? dd < Math.PI : dd > Math.PI) dd -= Math.PI * 2;
            ctx.beginPath();
            ctx.arc(oc[0], oc[1], r, a1, a1 + dd, dd < 0);
            ctx.stroke();
          }
        }
        queueLabels(it.labels, pts, t, pts, sh.labelDx, sh.labelDy, si);
      } else if (t === "circle"){
        // 两种写法：pts 两点（圆心+圆上一点），或 center 点名 + r / through（位似生成的像走这条）
        let c0 = null, rr = 0;
        if (pts.length >= 2){
          c0 = pts[0]; rr = Math.hypot(pts[1][0] - pts[0][0], pts[1][1] - pts[0][1]);
        } else if (cirC && CN[it.sh.center]){
          const cc = CN[it.sh.center];
          c0 = P(cc);
          if (Number(it.sh.r) > 0){
            const e = P([cc[0] + Number(it.sh.r), cc[1]]);
            rr = Math.hypot(e[0] - c0[0], e[1] - c0[1]);
          } else {
            const th = (it.sh.through || []).map(function(n){ return CN[n]; }).filter(Boolean);
            if (th.length >= 2) rr = Math.hypot(P(th[0])[0] - P(th[1])[0], P(th[0])[1] - P(th[1])[1]);
            else if (th.length === 1) rr = Math.hypot(P(th[0])[0] - c0[0], P(th[0])[1] - c0[1]);
          }
        }
        if (!c0 || !(rr > 0)) { ctx.restore(); return; }
        ctx.beginPath(); ctx.arc(c0[0], c0[1], rr, 0, Math.PI * 2); ctx.stroke();
        ctx.beginPath(); ctx.arc(c0[0], c0[1], Math.max(2.6, LW), 0, Math.PI * 2); ctx.fill();
        queueLabels(it.labels, [c0], t, [c0], sh.labelDx, sh.labelDy, si);
      }
      ctx.restore();
    });

    // 点动成线：动画拍之前进页只画两端点（结果线已隐藏），保留「先见点、再动成线」的因果
    if (preAnim && animKind === "point" && pointObjs.length){
      [pointObjs[0], pointObjs[pointObjs.length - 1]].forEach(function(o){
        if (!o) return;
        const q = P([o.x, o.y]);
        ctx.beginPath(); ctx.arc(q[0], q[1], Math.max(3.4, LW * 1.15), 0, Math.PI * 2);
        ctx.fillStyle = pal.ink; ctx.fill();
        queueLabels([o.id], [q], "point", [q], null, null, -1);
      });
    }

    // 4) 标注：直角 / 角 / 等长刻线
    // 颜色：显式 m.color 优先；否则继承所属图元的 color（三色语义不断在标注层）：
    // tick/len 继承 from–to 那条段；角/直角继承 at–from 与 at–to 两条边（同色取同色，异色取 from 边）。
    const markColor = function(m){
      if (m.color) return m.color;
      const t = (m.type || "angle").toLowerCase();
      const has = (sh, a, b) => {
        const nm = sh.names || [];
        return a && b && nm.indexOf(a) >= 0 && nm.indexOf(b) >= 0;
      };
      if (t === "tick" || t === "len"){
        const s0 = SH.filter(function(x){ return has(x.sh, m.from, m.to); })[0];
        if (s0 && s0.sh.color) return s0.sh.color;
      } else {
        const s1 = SH.filter(function(x){ return has(x.sh, m.at, m.from); })[0];
        const s2 = SH.filter(function(x){ return has(x.sh, m.at, m.to); })[0];
        const c1 = s1 && s1.sh.color, c2 = s2 && s2.sh.color;
        if (c1) return c1;
        if (c2) return c2;
      }
      return pal.aux;
    };
    // 标注文字的手动微调（labelDx / labelDy）：版面百分比 → 画布像素，叠加在自动位置上
    const labelOffX = function(v){ return (Number(v) || 0) * (mini ? kMini : (iso ? kIso : W * 0.86 / 100)); };
    const labelOffY = function(v){ return (Number(v) || 0) * (mini ? kMini : (iso ? kIso : H * 0.86 / 100)); };
    // 编辑器拖动换算：1 版面 % = 多少画布 CSS px
    cv.__geoScale = { x: labelOffX(1) || 1, y: labelOffY(1) || 1 };
    // 角度文字互相避让：先记下已放的文字框，撞上了就沿角平分线继续往外推
    // 度数 / 长度文字：居中 + 同底描边（halo），压在线上也看得清；labelDx/Dy 再手动挪
    const drawLabel = function(text, x, y, color, fs, mi){
      ctx.save();
      ctx.font = "600 " + fs + "px 'Microsoft YaHei UI',sans-serif";
      ctx.textAlign = "center"; ctx.textBaseline = "middle";
      const hw = ctx.measureText(text).width / 2 + 3, hh = fs / 2 + 3;
      x = Math.min(W - hw, Math.max(hw, x));
      y = Math.min(H - hh, Math.max(hh, y));
      // 记命中框：编辑器里点住度数文字就能拖
      if (cv.__geoLbls && mi != null && mi >= 0){
        cv.__geoLbls.push({
          kind: "mark", mi: mi, text: text,
          x0: x - hw, y0: y - hh, x1: x + hw, y1: y + hh,
        });
      }
      ctx.strokeStyle = pal.dark ? "#0f172a" : "#ffffff";
      ctx.lineWidth = Math.max(3, fs * 0.32);
      ctx.strokeText(text, x, y);
      ctx.fillStyle = color;
      ctx.fillText(text, x, y);
      ctx.restore();
    };
    const mkBoxes = [];
    marks.forEach(function(m, mi){
      if (!on(m)) return;
      const at = LM[m.at], from = LM[m.from], to = LM[m.to];
      const t = (m.type || "angle").toLowerCase();
      const mc = markColor(m);
      ctx.save();
      ctx.strokeStyle = mc; ctx.fillStyle = mc; ctx.lineWidth = mini ? Math.max(2, LW) : LW * 0.85;
      if (t === "tick" && (at || (from && to))){
        const idx = Math.max(1, Math.min(3, parseInt(m.label || "1", 10) || 1));
        // 两种写法：at = 顶点（画在该顶点到下一点的边上）；from/to = 直接给线段两端（AM = MB）
        let p = null, q = null;
        if (from && to){ p = from; q = to; }
        else if (at){
          const sh0 = SH.filter(function(x){ return (x.labels || []).indexOf(m.at) >= 0; })[0];
          if (sh0){
            const k = (sh0.labels || []).indexOf(m.at);
            p = sh0.pts[k];
            q = sh0.pts[Math.min(k + 1, sh0.pts.length - 1)] || p;
          }
        }
        if (p && q){
          const dx = q[0] - p[0], dy = q[1] - p[1], len = Math.hypot(dx, dy) || 1;
          const ux = dx / len, uy = dy / len;
          for (let i = 0; i < idx; i++){
            const cx = p[0] + dx * 0.5 + ux * (i - (idx - 1) / 2) * LW * 2.6;
            const cy = p[1] + dy * 0.5 + uy * (i - (idx - 1) / 2) * LW * 2.6;
            ctx.beginPath();
            ctx.moveTo(cx - uy * LW * 2.4, cy + ux * LW * 2.4);
            ctx.lineTo(cx + uy * LW * 2.4, cy - ux * LW * 2.4);
            ctx.stroke();
          }
        }
      } else if (t === "len" && from && to && m.label){
        // 长度标注（教材「线段和差」的画法）：文字压在这段的中点上方；
        // 竖线段时改放右侧，避免和线叠在一起
        const mx = (from[0] + to[0]) / 2 + labelOffX(m.labelDx);
        const my = (from[1] + to[1]) / 2 + labelOffY(m.labelDy);
        const fsL = Math.round(Math.max(14, LW * 4.6));
        ctx.font = "700 " + fsL + "px 'Microsoft YaHei UI',sans-serif";
        ctx.fillStyle = pal.ink;
        if (Math.abs(to[0] - from[0]) < Math.abs(to[1] - from[1])){
          ctx.textAlign = "left"; ctx.textBaseline = "middle";
          ctx.fillText(m.label, mx + Math.max(9, LW * 2.6), my);
        } else {
          // side: -1 = 放到线下方（同一条线上既有「整段」又有「分点」时，上下错开才不打架）
          const below = (m.side | 0) < 0;
          ctx.textAlign = "center"; ctx.textBaseline = below ? "top" : "bottom";
          ctx.fillText(m.label, mx, my + (below ? 1 : -1) * Math.max(7, LW * 2));
        }
        // 记命中框：编辑器里点住长度文字就能拖
        if (cv.__geoLbls){
          const twL = ctx.measureText(m.label).width;
          cv.__geoLbls.push({
            kind: "mark", mi: mi, text: m.label,
            x0: mx - twL / 2 - 5, y0: my - fsL / 2 - 8,
            x1: mx + twL / 2 + 5, y1: my + fsL / 2 + 8,
          });
        }
      } else if (at && from && to){
        const a1 = Math.atan2(from[1] - at[1], from[0] - at[0]);
        const a2 = Math.atan2(to[1] - at[1], to[0] - at[0]);
        if (t === "right"){
          const r = Math.max(9, LW * 5);
          const p1 = [at[0] + Math.cos(a1) * r, at[1] + Math.sin(a1) * r];
          const p2 = [at[0] + Math.cos(a2) * r, at[1] + Math.sin(a2) * r];
          ctx.beginPath();
          ctx.moveTo(p1[0], p1[1]);
          ctx.lineTo(p1[0] + (p2[0] - at[0]), p1[1] + (p2[1] - at[1]));
          ctx.lineTo(p2[0], p2[1]);
          ctx.stroke();
        } else {
          let d = a2 - a1;
          while (d > Math.PI) d -= Math.PI * 2;
          while (d < -Math.PI) d += Math.PI * 2;
          // 相邻角弧半径可各自指定（灵犀第6课时反馈）：同半径会让两条弧衔接成一条大弧，分不清两个角
          // 小图里弧半径按图区高度收（≈16px），否则 16px 的弧会顶到图形外面
          const r = (+m.radius > 0) ? Math.max(6, +m.radius)
                                    : (mini ? Math.max(10, H * 0.13) : Math.max(16, LW * 7));
          ctx.beginPath();
          ctx.arc(at[0], at[1], r, a1, a1 + d, d < 0);
          ctx.stroke();
          if (m.label){
            const mid = a1 + d / 2;
            const mfs = mini ? Math.max(11, Math.round(H / 10)) : Math.round(Math.max(13, LW * 4.4));
            // 默认放在角平分线外侧（半径 + 半个字高 + 字宽余量），并居中；压线时老师可用 labelDx/Dy 挪
            ctx.save();
            ctx.font = "600 " + mfs + "px 'Microsoft YaHei UI',sans-serif";
            const tw = ctx.measureText(m.label).width;
            ctx.restore();
            // 文字要装进角内：半角越小，文字中心就得离顶点越远（否则字会压到顶点 / 两条边上）
            const half = Math.abs(d) / 2;
            const sinH = Math.max(0.25, Math.sin(half));
            const fitR = Math.min(r + 90, tw / (2 * sinH) + mfs * 0.5);
            const dist = Math.max(r + mfs * 0.9 + tw * 0.15, fitR);
            let lx = at[0] + Math.cos(mid) * dist + labelOffX(m.labelDx);
            let ly = at[1] + Math.sin(mid) * dist + labelOffY(m.labelDy);
            // 同一张图里两个角的度数文字撞在一起时，沿各自的平分线继续往外退，直到不重叠
            for (let attempt = 0; attempt < 4; attempt++){
              const box = { x0: lx - tw / 2 - 3, x1: lx + tw / 2 + 3, y0: ly - mfs / 2 - 3, y1: ly + mfs / 2 + 3 };
              const hit = mkBoxes.some(function(b){
                return !(box.x1 < b.x0 || box.x0 > b.x1 || box.y1 < b.y0 || box.y0 > b.y1);
              });
              if (!hit){ mkBoxes.push(box); break; }
              lx += Math.cos(mid) * mfs * 1.15;
              ly += Math.sin(mid) * mfs * 1.15;
            }
            drawLabel(m.label, lx, ly, mc, mfs, mi);
          }
        }
      }
      ctx.restore();
    });

    // 5) 字母最后画：此时线段 / 多边形都已知，才能挑一个不压线、不压别的字母的位置
    placeLabels();

    // 编辑器选中框：选中的字母 / 度数文字画一圈虚线（只有编辑器会设置 cv.__geoSel）
    const sel = cv.__geoSel;
    if (sel && cv.__geoLbls && cv.__geoLbls.length){
      const box = cv.__geoLbls.filter(function(b){
        return sel.kind === "mark"
          ? (b.kind === "mark" && b.mi === sel.mi)
          : (b.kind === "shape" && b.si === sel.si && b.k === sel.k);
      })[0];
      if (box){
        ctx.save();
        ctx.setLineDash([5, 4]);
        ctx.strokeStyle = pal.accent; ctx.lineWidth = 1.6;
        ctx.strokeRect(box.x0 - 2, box.y0 - 2, box.x1 - box.x0 + 4, box.y1 - box.y0 + 4);
        ctx.restore();
      }
    }
  }

