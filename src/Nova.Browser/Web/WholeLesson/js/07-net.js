  // ── 立体展开图（geo.anim = net）：长方体 / 正方体的展开与折叠 ──
  // 通用模型：展开图 = 面的铰链树。折叠 = 每个子面绕它与父面的公共边（3D 直线）转 90°，
  // 变换沿树复合；展开 = 同一过程倒放。
  // 净图不手抄：枚举面邻接图的生成树 → 由树「滚」出盒体放置 → T² 摊平成净图 → 去重叠 → 去重。
  // 正方体得 11 种、长方体（三边互异）得 54 种；换尺寸自动重算。
  // 铰链树引擎与 reflect 的单铰链折叠同源，可推广到棱柱 / 棱锥 / 任意多面体净图。

  const cross2 = (a, b, c) => (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]);
  function apply2(r, t, p){ return [r[0][0] * p[0] + r[0][1] * p[1] + t[0], r[1][0] * p[0] + r[1][1] * p[1] + t[1]]; }
  function mat3mul(A, B){
    const C = [[0, 0, 0], [0, 0, 0], [0, 0, 0]];
    for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++)
      C[i][j] = A[i][0] * B[0][j] + A[i][1] * B[1][j] + A[i][2] * B[2][j];
    return C;
  }
  function rotAxis(ax, ang){
    const [x, y, z] = ax, c = Math.cos(ang), s = Math.sin(ang), t = 1 - c;
    return [
      [t * x * x + c, t * x * y - s * z, t * x * z + s * y],
      [t * x * y + s * z, t * y * y + c, t * y * z - s * x],
      [t * x * z - s * y, t * y * z + s * x, t * z * z + c],
    ];
  }
  function rigidInv(m){
    const r = m.r, t = m.t;
    const ri = [[r[0][0], r[1][0], r[2][0]], [r[0][1], r[1][1], r[2][1]], [r[0][2], r[1][2], r[2][2]]];
    const ti = [0, 1, 2].map(i => -(ri[i][0] * t[0] + ri[i][1] * t[1] + ri[i][2] * t[2]));
    return { r: ri, t: ti };
  }
  function rigidMul(A, B){
    const r = mat3mul(A.r, B.r);
    const t = [0, 1, 2].map(i => A.r[i][0] * B.t[0] + A.r[i][1] * B.t[1] + A.r[i][2] * B.t[2] + A.t[i]);
    return { r, t };
  }
  function flat2(g){ return { r: [[g.r[0][0], g.r[0][1]], [g.r[1][0], g.r[1][1]]], t: [g.t[0], g.t[1]] }; }
  // 2D 关于直线(a,b) 的镜像：展开 = 把子面摊到父面平面另一侧 = 关于公共边镜像
  function reflect2(a, b){
    let dx = b[0] - a[0], dy = b[1] - a[1];
    const L = Math.hypot(dx, dy) || 1; dx /= L; dy /= L;
    const nx = -dy, ny = dx;
    const k = 2 * (a[0] * nx + a[1] * ny);
    return {
      r: [[1 - 2 * nx * nx, -2 * nx * ny], [-2 * nx * ny, 1 - 2 * ny * ny]],
      t: [k * nx, k * ny],
    };
  }
  function compose2(A, B){
    return {
      r: [[A.r[0][0] * B.r[0][0] + A.r[0][1] * B.r[1][0], A.r[0][0] * B.r[0][1] + A.r[0][1] * B.r[1][1]],
          [A.r[1][0] * B.r[0][0] + A.r[1][1] * B.r[1][0], A.r[1][0] * B.r[0][1] + A.r[1][1] * B.r[1][1]]],
      t: [A.r[0][0] * B.t[0] + A.r[0][1] * B.t[1] + A.t[0], A.r[1][0] * B.t[0] + A.r[1][1] * B.t[1] + A.t[1]],
    };
  }
  // 凸多边形重叠（SAT）
  function polyOverlap(A, B){
    const polys = [A, B];
    for (let pi = 0; pi < 2; pi++){
      const P = polys[pi];
      for (let i = 0; i < P.length; i++){
        const a = P[i], b = P[(i + 1) % P.length];
        const ax = -(b[1] - a[1]), ay = b[0] - a[0];
        let minA = Infinity, maxA = -Infinity, minB = Infinity, maxB = -Infinity;
        for (const p of A){ const d = p[0] * ax + p[1] * ay; minA = Math.min(minA, d); maxA = Math.max(maxA, d); }
        for (const p of B){ const d = p[0] * ax + p[1] * ay; minB = Math.min(minB, d); maxB = Math.max(maxB, d); }
        if (maxA < minB + 1e-7 || maxB < minA + 1e-7) return false;
      }
    }
    return true;
  }

  // 面 id 0=+x 1=-x 2=+y 3=-y 4=+z 5=-z；局部 (u,v) 尺寸
  function netFaceDims(dims){
    const a = dims[0], b = dims[1], c = dims[2];
    return [[b, c], [c, b], [c, a], [a, c], [a, b], [b, a]];
  }
  function netSideSeg(w, h, s){
    if (s === 0) return [[0, 0], [0, h]];
    if (s === 1) return [[w, 0], [w, h]];
    if (s === 2) return [[0, 0], [w, 0]];
    return [[0, h], [w, h]];
  }
  // 盒 = [0,a]×[0,b]×[-c,0]（根 +z 面留在 z=0）
  function netFacePlane(i, dims){
    const a = dims[0], b = dims[1], c = dims[2];
    return [
      { ax: 0, val: a, n: [1, 0, 0] }, { ax: 0, val: 0, n: [-1, 0, 0] },
      { ax: 1, val: b, n: [0, 1, 0] }, { ax: 1, val: 0, n: [0, -1, 0] },
      { ax: 2, val: 0, n: [0, 0, 1] }, { ax: 2, val: -c, n: [0, 0, -1] },
    ][i];
  }
  function netFaceCorners(i, dims){
    const range = [[0, dims[0]], [0, dims[1]], [-dims[2], 0]];
    const P = netFacePlane(i, dims);
    const others = [0, 1, 2].filter(x => x !== P.ax);
    const out = [];
    for (const u of range[others[0]]) for (const v of range[others[1]]){
      const p = [0, 0, 0]; p[P.ax] = P.val; p[others[0]] = u; p[others[1]] = v;
      out.push(p);
    }
    return out;
  }

  // 由生成树滚出盒体放置 B，再 T² 摊平成净图 U。B 天然 development-consistent，
  // 故 T = inv(Bp)∘Bc 恰为绕铰链 90°，T² = 180° = 摊平 → 净图必为真展开。
  function unfoldTree(tree, dims){
    const fd = netFaceDims(dims);
    const B = new Array(6).fill(null), U = new Array(6).fill(null);
    const hinges = [];
    const root = 4;
    B[root] = { r: [[1, 0, 0], [0, 1, 0], [0, 0, 1]], t: [0, 0, 0] };
    U[root] = { r: [[1, 0], [0, 1]], t: [0, 0] };
    const applyB = (m, p) => [
      m.r[0][0] * p[0] + m.r[0][1] * p[1] + m.t[0],
      m.r[1][0] * p[0] + m.r[1][1] * p[1] + m.t[1],
      m.r[2][0] * p[0] + m.r[2][1] * p[1] + m.t[2],
    ];
    const order = [], adj = {};
    tree.forEach(e => { (adj[e[0]] = adj[e[0]] || []).push(e[1]); (adj[e[1]] = adj[e[1]] || []).push(e[0]); });
    const seen = { [root]: true }, queue = [root];
    while (queue.length){
      const u = queue.shift();
      (adj[u] || []).forEach(v => { if (!seen[v]){ seen[v] = true; order.push([u, v]); queue.push(v); } });
    }
    if (order.length !== 5) return null;
    for (const [u, v] of order){
      const pl = netFacePlane(v, dims);
      let hingeLocal = null;
      for (let s = 0; s < 4; s++){
        const seg = netSideSeg(fd[u][0], fd[u][1], s);
        const mid = applyB(B[u], [(seg[0][0] + seg[1][0]) / 2, (seg[0][1] + seg[1][1]) / 2]);
        if (Math.abs(mid[pl.ax] - pl.val) < 1e-7){ hingeLocal = seg; break; }
      }
      if (!hingeLocal) return null;
      const hA = applyB(B[u], hingeLocal[0]), hB = applyB(B[u], hingeLocal[1]);
      let ax = [hB[0] - hA[0], hB[1] - hA[1], hB[2] - hA[2]];
      const al = Math.hypot(ax[0], ax[1], ax[2]) || 1;
      ax = [ax[0] / al, ax[1] / al, ax[2] / al];
      let pick = null;
      for (const s of [1, -1]){
        const R = rotAxis(ax, s * Math.PI / 2);
        const col = j => [0, 1, 2].map(i => R[i][0] * B[u].r[0][j] + R[i][1] * B[u].r[1][j] + R[i][2] * B[u].r[2][j]);
        const Uc = col(0), Vc = col(1);
        const Nc = [Uc[1] * Vc[2] - Uc[2] * Vc[1], Uc[2] * Vc[0] - Uc[0] * Vc[2], Uc[0] * Vc[1] - Uc[1] * Vc[0]];
        if (Math.hypot(Nc[0] - pl.n[0], Nc[1] - pl.n[1], Nc[2] - pl.n[2]) < 1e-7){ pick = { Uc, Vc, Nc }; break; }
      }
      if (!pick) return null;
      const corners = netFaceCorners(v, dims);
      // 局部 w/h 由滚出的框架实测（滚转可能把两轴对调，硬编码尺寸表会对不上）
      const ext = ax => {
        const vs = corners.map(p => p[0] * ax[0] + p[1] * ax[1] + p[2] * ax[2]);
        return Math.max(...vs) - Math.min(...vs);
      };
      fd[v] = [ext(pick.Uc), ext(pick.Vc)];
      let origin = null;
      for (const c0 of corners){
        const ok = corners.every(p => {
          const d = [p[0] - c0[0], p[1] - c0[1], p[2] - c0[2]];
          const uu = d[0] * pick.Uc[0] + d[1] * pick.Uc[1] + d[2] * pick.Uc[2];
          const vv = d[0] * pick.Vc[0] + d[1] * pick.Vc[1] + d[2] * pick.Vc[2];
          return uu > -1e-7 && vv > -1e-7 && uu < fd[v][0] + 1e-7 && vv < fd[v][1] + 1e-7;
        });
        if (ok){ origin = c0; break; }
      }
      if (!origin) return null;
      B[v] = {
        r: [[pick.Uc[0], pick.Vc[0], pick.Nc[0]], [pick.Uc[1], pick.Vc[1], pick.Nc[1]], [pick.Uc[2], pick.Vc[2], pick.Nc[2]]],
        t: origin.slice(),
      };
      const T = rigidMul(rigidInv(B[u]), B[v]);
      // 子面朝向父面的那条边（从盒体反推，不硬编码）
      const plU = netFacePlane(u, dims);
      let sv = -1;
      for (let s = 0; s < 4; s++){
        const seg = netSideSeg(fd[v][0], fd[v][1], s);
        const mid = applyB(B[v], [(seg[0][0] + seg[1][0]) / 2, (seg[0][1] + seg[1][1]) / 2]);
        if (Math.abs(mid[plU.ax] - plU.val) < 1e-7){ sv = s; break; }
      }
      if (sv < 0) return null;
      const segV = netSideSeg(fd[v][0], fd[v][1], sv);
      const A = apply2(U[u].r, U[u].t, hingeLocal[0]), Bn = apply2(U[u].r, U[u].t, hingeLocal[1]);
      const cenU = apply2(U[u].r, U[u].t, [fd[u][0] / 2, fd[u][1] / 2]);
      const cenV = [fd[v][0] / 2, fd[v][1] / 2];
      const parentSide = Math.sign(cross2(A, Bn, cenU)) || 1;
      let best = null;
      for (let flip = 0; flip < 2; flip++){
        // 两个保向（det+1）刚体映射：e0→A,e1→B 或 e0→B,e1→A（相差 180°），child 落在边两侧各一次
        const e0 = segV[0], e1 = segV[1];
        const to = flip ? Bn : A, to2 = flip ? A : Bn;
        const ang = Math.atan2(to2[1] - to[1], to2[0] - to[0]) - Math.atan2(e1[1] - e0[1], e1[0] - e0[0]);
        const c = Math.cos(ang), s = Math.sin(ang);
        const r = [[c, -s], [s, c]];
        const t = [to[0] - (r[0][0] * e0[0] + r[0][1] * e0[1]), to[1] - (r[1][0] * e0[0] + r[1][1] * e0[1])];
        const cen = apply2(r, t, cenV);
        if (Math.sign(cross2(A, Bn, cen)) === -parentSide){ best = { r, t }; break; }
      }
      if (!best) return null;
      U[v] = best;
      hinges.push({ p: u, c: v, a: apply2(U[u].r, U[u].t, hingeLocal[0]), b: apply2(U[u].r, U[u].t, hingeLocal[1]) });
    }
    const polys = [];
    for (let i = 0; i < 6; i++){
      const w = fd[i][0], h = fd[i][1];
      polys.push([[0, 0], [w, 0], [w, h], [0, h]].map(p => apply2(U[i].r, U[i].t, p)));
    }
    for (let i = 0; i < 6; i++) for (let j = i + 1; j < 6; j++)
      if (polyOverlap(polys[i], polys[j])) return null;
    const centers = B.map((m, i) => applyB(m, [fd[i][0] / 2, fd[i][1] / 2]));
    return { faces: polys.map((poly, i) => ({ poly, w: fd[i][0], h: fd[i][1] })), hinges, centers };
  }

  // 净图去重 key：平移归零后取 8 个二面体变换里字典序最小者。
  // 矩形要变换四个角再取包围盒（只变换最小角点在反射后会错）。
  function netKey(faces){
    const rects = faces.map(f => {
      const xs = f.poly.map(p => p[0]), ys = f.poly.map(p => p[1]);
      const x0 = Math.min(...xs), y0 = Math.min(...ys);
      return [x0, y0, x0 + f.w, y0 + f.h];
    });
    const variants = [];
    for (let refl = 0; refl < 2; refl++) for (let rot = 0; rot < 4; rot++){
      const ang = rot * Math.PI / 2, c = Math.cos(ang), s = Math.sin(ang);
      const rs = rects.map(q => {
        const pts = [[q[0], q[1]], [q[2], q[1]], [q[2], q[3]], [q[0], q[3]]].map(p => {
          const px = c * p[0] - s * p[1], py = s * p[0] + c * p[1];
          return [refl ? -px : px, py];
        });
        const xs = pts.map(p => p[0]), ys = pts.map(p => p[1]);
        return [Math.min(...xs), Math.min(...ys), Math.max(...xs), Math.max(...ys)];
      });
      const mx = Math.min(...rs.map(r => r[0])), my = Math.min(...rs.map(r => r[1]));
      variants.push(rs.map(r => [r[0] - mx, r[1] - my, r[2] - mx, r[3] - my]
        .map(v => Math.round(v * 1000) / 1000).join(",")).sort().join("|"));
    }
    variants.sort();
    return variants[0];
  }

  const NET_CACHE = {};
  // 灵犀《正方体展开图研究》的 11 个标准展开图（格坐标），用于族分类与编号
  const CANON_NETS = [
    { f: "141", n: "141-1", cells: [[0,0],[0,1],[0,2],[1,1],[2,1],[3,1]] },
    { f: "141", n: "141-2", cells: [[0,0],[0,1],[1,1],[1,2],[2,1],[3,1]] },
    { f: "141", n: "141-3", cells: [[0,0],[0,1],[1,1],[2,1],[2,2],[3,1]] },
    { f: "141", n: "141-4", cells: [[0,0],[0,1],[1,1],[2,1],[3,1],[3,2]] },
    { f: "141", n: "141-5", cells: [[0,1],[1,0],[1,1],[1,2],[1,3],[2,1]] },
    { f: "141", n: "141-6", cells: [[0,1],[1,0],[1,1],[1,2],[1,3],[2,2]] },
    { f: "231", n: "231-1", cells: [[0,0],[0,1],[1,1],[1,2],[1,3],[2,1]] },
    { f: "231", n: "231-2", cells: [[0,0],[0,1],[1,1],[1,2],[1,3],[2,2]] },
    { f: "231", n: "231-3", cells: [[0,0],[0,1],[1,1],[1,2],[1,3],[2,3]] },
    { f: "222", n: "222-1", cells: [[0,0],[0,1],[1,1],[1,2],[2,2],[2,3]] },
    { f: "33",  n: "33-1",  cells: [[0,0],[0,1],[0,2],[1,2],[1,3],[1,4]] },
  ];
  function netsFor(dims){
    const key = dims.join(",");
    if (NET_CACHE[key]) return NET_CACHE[key];
    const opp = { 0: 1, 1: 0, 2: 3, 3: 2, 4: 5, 5: 4 };
    const edges = [];
    for (let i = 0; i < 6; i++) for (let j = i + 1; j < 6; j++) if (opp[i] !== j) edges.push([i, j]);
    const out = [], seen = {};
    const n = edges.length;
    for (let mask = 0; mask < (1 << n); mask++){
      let bits = 0; for (let m = mask; m; m &= m - 1) bits++;
      if (bits !== 5) continue;
      const tree = [];
      for (let i = 0; i < n; i++) if (mask & (1 << i)) tree.push(edges[i]);
      const par = [0, 1, 2, 3, 4, 5];
      const find = x => par[x] === x ? x : (par[x] = find(par[x]));
      let ok = true;
      for (const [a, b] of tree){
        const ra = find(a), rb = find(b);
        if (ra === rb){ ok = false; break; }
        par[ra] = rb;
      }
      if (!ok) continue;
      const net = unfoldTree(tree, dims);
      if (!net) continue;
      const k = netKey(net.faces);
      if (seen[k]) continue;
      seen[k] = true;
      out.push(net);
    }
    NET_CACHE[key] = out;
    return out;
  }

  const iso = p => [(p[0] - p[1]) * 0.866, (p[0] + p[1]) * 0.5 - p[2]];

  function geoAnimNet(A){
    const ctx = A.ctx, data = A.data, pr = A.pr, LW = A.LW;
    const dims = (data.dims && data.dims.length === 3) ? data.dims.map(Number) : [1, 1, 1];
    const nets = netsFor(dims);
    if (!nets.length) return;
    let which = Math.round(Number(data.which) || 0);
    if (!(which >= 0 && which < nets.length)) which = 0;
    const net = nets[which];
    const unfold = String(data.mode || "fold").toLowerCase() === "unfold";
    const t = unfold ? 1 - pr : pr;
    const ang = (Math.PI / 2) * t;
    const M = new Array(6).fill(null);
    M[4] = { r: [[1, 0, 0], [0, 1, 0], [0, 0, 1]], t: [0, 0, 0] };
    const applyM = (m, p) => [
      m.r[0][0] * p[0] + m.r[0][1] * p[1] + m.t[0],
      m.r[1][0] * p[0] + m.r[1][1] * p[1] + m.t[1],
      m.r[2][0] * p[0] + m.r[2][1] * p[1] + m.t[2],
    ];
    const fd = netFaceDims(dims);
    for (const h of net.hinges){
      const mp = M[h.p];
      if (!mp) continue;
      const A3 = applyM(mp, h.a), B3 = applyM(mp, h.b);
      let ax = [B3[0] - A3[0], B3[1] - A3[1], B3[2] - A3[2]];
      const al = Math.hypot(ax[0], ax[1], ax[2]) || 1;
      ax = [ax[0] / al, ax[1] / al, ax[2] / al];
      const fpoly = net.faces[h.c].poly;
      const cen = [0, 1].map(ax => fpoly.reduce((s, p) => s + p[ax], 0) / fpoly.length);
      const target = net.centers[h.c];
      let bestS = 1, bestD = Infinity;
      for (const s of [1, -1]){
        const R = rotAxis(ax, s * (Math.PI / 2));
        const rt = [mp.t[0] - A3[0], mp.t[1] - A3[1], mp.t[2] - A3[2]];
        const Rt = [0, 1, 2].map(i => R[i][0] * rt[0] + R[i][1] * rt[1] + R[i][2] * rt[2] + A3[i]);
        const mr = mat3mul(R, mp.r);
        const c3 = [0, 1, 2].map(i => mr[i][0] * cen[0] + mr[i][1] * cen[1] + Rt[i]);
        const d = Math.hypot(c3[0] - target[0], c3[1] - target[1], c3[2] - target[2]);
        if (d < bestD){ bestD = d; bestS = s; }
      }
      const R = rotAxis(ax, bestS * ang);
      const rt = [mp.t[0] - A3[0], mp.t[1] - A3[1], mp.t[2] - A3[2]];
      const Rt = [0, 1, 2].map(i => R[i][0] * rt[0] + R[i][1] * rt[1] + R[i][2] * rt[2] + A3[i]);
      M[h.c] = { r: mat3mul(R, mp.r), t: Rt };
    }
    const faces3 = net.faces.map((f, i) => (M[i] ? f.poly.map(p => applyM(M[i], p)) : null)).filter(Boolean);
    A.netFaces = faces3;
    const pts2 = [];
    // 视角随进度从「正上方俯视」（t=0，方格纸，和展开图图表一致）渐变到等距（t=1，立体）
    const k = t;
    const view = p => {
      const a = [p[0], p[1]];
      const b = iso(p);
      return [a[0] + (b[0] - a[0]) * k, a[1] + (b[1] - a[1]) * k];
    };
    faces3.forEach(f => f.forEach(p => pts2.push(view(p))));
    if (!pts2.length) return;
    let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity;
    pts2.forEach(p => { minX = Math.min(minX, p[0]); maxX = Math.max(maxX, p[0]); minY = Math.min(minY, p[1]); maxY = Math.max(maxY, p[1]); });
    const pad = 46;
    const sc = Math.min((A.W - pad * 2) / Math.max(1e-6, maxX - minX), (A.H - pad * 2) / Math.max(1e-6, maxY - minY));
    const ox = (A.W - (maxX - minX) * sc) / 2 - minX * sc;
    const oy = (A.H - (maxY - minY) * sc) / 2 - minY * sc;
    const proj = p => { const q = view(p); return [q[0] * sc + ox, q[1] * sc + oy]; };
    const order = faces3.map((f, i) => {
      const c = f.reduce((s, p) => [s[0] + p[0], s[1] + p[1], s[2] + p[2]], [0, 0, 0]).map(v => v / f.length);
      return { i, d: c[0] + c[1] + c[2], f };
    }).sort((a, b) => a.d - b.d);
    const p = A.pal;
    // 隐藏线画法：视向 (1,1,1)（等距投影的观察者方向），面朝向 = 法向·视向 > 0；
    // 一条棱可见 = 相邻两面至少一面朝前；两面都朝后 = 看不见的棱 → 虚线。
    const V0 = [0, 0, 1], V1 = [1 / Math.sqrt(3), 1 / Math.sqrt(3), 1 / Math.sqrt(3)];
    const V = [0, 1, 2].map(i => V0[i] + (V1[i] - V0[i]) * k);
    const vl = Math.hypot(V[0], V[1], V[2]) || 1;
    V[0] /= vl; V[1] /= vl; V[2] /= vl;
    const vis = faces3.map((f, i) => {
      const m = M[i];
      if (!m) return true;
      const n = [m.r[0][2], m.r[1][2], m.r[2][2]];
      return n[0] * V[0] + n[1] * V[1] + n[2] * V[2] > 1e-6;
    });
    const ekey = (a, b) => {
      const ka = a.map(v => Math.round(v * 1000)).join(",");
      const kb = b.map(v => Math.round(v * 1000)).join(",");
      return ka < kb ? ka + "|" + kb : kb + "|" + ka;
    };
    const edgeFaces = {};
    faces3.forEach((f, i) => {
      for (let e = 0; e < f.length; e++){
        const k = ekey(f[e], f[(e + 1) % f.length]);
        (edgeFaces[k] = edgeFaces[k] || []).push(i);
      }
    });
    // 1) 只填朝前的面（背面的面不填，看起来才是实心而不是透明盒）。
    //    同色同数字 = 折后对面（灵犀《正方体展开图研究》）：对面组 (0,1)/(2,3)/(4,5) 记 1/2/3。
    const PAIR = [1, 1, 2, 2, 3, 3];
    const pairCol = [p.accent, p.aux, p.hot];
    order.forEach(o => {
      if (!vis[o.i]) return;
      const poly = o.f.map(proj);
      ctx.beginPath();
      poly.forEach((q, i) => i ? ctx.lineTo(q[0], q[1]) : ctx.moveTo(q[0], q[1]));
      ctx.closePath();
      ctx.save(); ctx.globalAlpha = 0.9; ctx.fillStyle = pairCol[PAIR[o.i] - 1]; ctx.fill(); ctx.restore();
    });
    // 2) 棱：可见实线、不可见虚线（虚线画在实心面之上 = 工程图隐藏线）
    const drawn = {};
    order.forEach(o => {
      const f = o.f;
      for (let e = 0; e < f.length; e++){
        const a = f[e], b = f[(e + 1) % f.length];
        const k = ekey(a, b);
        if (drawn[k]) continue;
        drawn[k] = true;
        const fs = edgeFaces[k] || [o.i];
        const visible = fs.some(i => vis[i]);
        const pa = proj(a), pb = proj(b);
        ctx.save();
        if (visible){
          ctx.setLineDash([]);
          ctx.strokeStyle = p.ink; ctx.lineWidth = Math.max(1.6, LW * 0.5);
        } else {
          ctx.setLineDash([Math.max(5, LW * 1.6), Math.max(4, LW * 1.2)]);
          ctx.strokeStyle = p.ink; ctx.globalAlpha = 0.55; ctx.lineWidth = Math.max(1.2, LW * 0.38);
        }
        ctx.beginPath(); ctx.moveTo(pa[0], pa[1]); ctx.lineTo(pb[0], pb[1]); ctx.stroke();
        ctx.restore();
      }
    });
    // 3) 朝前的面写对面组数字（同色同数字 = 折后对面）
    ctx.save();
    ctx.textAlign = "center"; ctx.textBaseline = "middle";
    ctx.font = "700 " + Math.round(Math.max(12, Math.min(30, sc * 0.4))) + "px 'Microsoft YaHei UI',sans-serif";
    ctx.fillStyle = p.dark ? "#101418" : "#ffffff";
    order.forEach(o => {
      if (!vis[o.i]) return;
      const poly = o.f.map(proj);
      const cx = poly.reduce((s, q) => s + q[0], 0) / poly.length;
      const cy = poly.reduce((s, q) => s + q[1], 0) / poly.length;
      ctx.fillText(String(PAIR[o.i]), cx, cy);
    });
    ctx.restore();
    // 四族分类 + 编号：与灵犀《正方体展开图研究》的 11 个标准格集做二面体匹配
    //（行格数模式分不清旋转后的族，故用标准形匹配）
    A.netFamily = ""; A.netName = "";
    if (net.faces.every(f => Math.abs(f.w - 1) < 1e-6 && Math.abs(f.h - 1) < 1e-6)){
      const cells = net.faces.map(f => [
        Math.round(Math.min(...f.poly.map(p => p[0]))),
        Math.round(Math.min(...f.poly.map(p => p[1]))),
      ]);
      const keyOf = cs => {
        const mx = Math.min(...cs.map(c => c[0])), my = Math.min(...cs.map(c => c[1]));
        return cs.map(c => (c[0] - mx) + "," + (c[1] - my)).sort().join(";");
      };
      const variants = cs => {
        const out = [];
        for (let refl = 0; refl < 2; refl++) for (let rot = 0; rot < 4; rot++){
          const ang = rot * Math.PI / 2, c = Math.cos(ang), s = Math.sin(ang);
          out.push(cs.map(p => {
            const x = Math.round(c * p[0] - s * p[1]), y = Math.round(s * p[0] + c * p[1]);
            return [refl ? -x : x, y];
          }));
        }
        return out;
      };
      const mine = new Set(variants(cells).map(keyOf));
      for (const cn of CANON_NETS){
        if (mine.has(keyOf(cn.cells))){ A.netFamily = cn.f; A.netName = cn.n; break; }
      }
    }
    if (t > 0.001 && t < 0.999){
      ctx.save();
      ctx.strokeStyle = p.hot; ctx.lineWidth = Math.max(2, LW * 0.6);
      net.hinges.forEach(h => {
        if (!M[h.p]) return;
        const a = proj(applyM(M[h.p], h.a)), b = proj(applyM(M[h.p], h.b));
        ctx.beginPath(); ctx.moveTo(a[0], a[1]); ctx.lineTo(b[0], b[1]); ctx.stroke();
      });
      ctx.restore();
    }
  }