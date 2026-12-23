  // ── 分配律展开动画（灵犀 B 版）：6 与每一项原地脉冲 5 次 → 结果正下方落位 → 原式变灰（保留）──
  // 行 1 是参照物，从头到尾只换颜色不动；行 3 的两个结果按顺序弹出来。
  let dstTimer = null, dstPending = null, dstSeq = 0;
  function stopDistribute(){
    dstSeq++;
    dstPending = null;
    if (dstTimer){ clearTimeout(dstTimer); dstTimer = null; }
  }
  function playDistribute(box){
    if (!box) return;
    const fac = box.querySelector(".dst-fac");
    const ts = Array.prototype.slice.call(box.querySelectorAll(".dst-term"));
    const rs = Array.prototype.slice.call(box.querySelectorAll(".dst-res"));
    const note = box.parentElement ? box.parentElement.querySelector(".dst-note") : null;
    if (!fac || !ts.length || !rs.length) return;
    const all = [fac].concat(ts);
    const reduce = !!(window.matchMedia && window.matchMedia("(prefers-reduced-motion: reduce)").matches);
    const finish = function(){
      all.forEach(function(x){ x.classList.remove("lit","pulse"); x.classList.add("ref"); });
      rs.forEach(function(x){ x.classList.remove("flash"); x.classList.add("on","hot"); });
      if (note) note.classList.add("on");
    };
    // 重播：先复位（原式回到正常色，结果收回）
    all.forEach(function(x){ x.classList.remove("lit","pulse","ref"); });
    rs.forEach(function(x){ x.classList.remove("on","hot","flash"); });
    if (note) note.classList.remove("on");
    stopDistribute();
    if (reduce){ finish(); return; }
    const my = ++dstSeq;
    const wait = function(ms){
      return new Promise(function(res){
        dstTimer = setTimeout(function(){ if (my === dstSeq) res(); }, ms);
      });
    };
    (async function(){
      await wait(360);
      for (let k = 0; k < ts.length; k++){
        if (my !== dstSeq) return;
        fac.classList.add("lit","pulse");
        ts[k].classList.add("lit","pulse");
        await wait(320 * 5 + 90);          // 脉冲 5 次 ≈ 1.6s
        if (my !== dstSeq) return;
        fac.classList.remove("pulse");
        ts[k].classList.remove("pulse");
        rs[k].classList.add("on","flash"); // 结果在正下方弹出 + 闪光
        await wait(760);
      }
      if (my === dstSeq) finish();
    })();
  }

  // ── 步骤时间线：单一游标 applyStep(n) ──
  // 页内所有元素都带 data-bstep（步号），这里只按「n ≥ 步号」决定显示，
  // 不再依赖 DOM 扫描顺序，也不再分「逐条 / 揭示」两套逻辑。n = 0 时只剩常驻元素。
  function applyStep(n){
    const body = $("body");
    const cur = Number(n) || 0;
    body.querySelectorAll("[data-bstep]").forEach(function(el){
      el.classList.toggle("in", cur >= (+el.getAttribute("data-bstep") || 0));
    });
    // 渲染器插件：页内本地拍（data-pbeat）按「当前步 - 起始步 + 1」显隐；元素始终占位，高度不跳
    body.querySelectorAll(".plug[data-pbase]").forEach(function(root){
      const local = cur - (+root.getAttribute("data-pbase") || 0) + 1;
      root.querySelectorAll("[data-pbeat]").forEach(function(el){
        el.classList.toggle("p-in", local >= (+el.getAttribute("data-pbeat") || 1));
      });
    });
    // 分配律展开：到了动画页那一步才开始播（静态页不走这里）
    if (dstPending && cur >= dstPending.step){
      const b = dstPending.box;
      dstPending = null;
      playDistribute(b);
    }
    // 列表里的条目全没到：连 ul 一起收起，免得留一段空白（与旧 applyReveal 一致）
    body.querySelectorAll("ul.bullets").forEach(function(ul){
      const lis = ul.querySelectorAll("li[data-bstep]");
      if (!lis.length) return;
      let any = false;
      lis.forEach(function(li){ if (li.classList.contains("in")) any = true; });
      ul.style.display = any ? "" : "none";
    });
    // 揭示框：一张都没到就整块收起（没有步号的空揭示视为常驻）
    body.querySelectorAll(".revbox").forEach(function(box){
      const items = Array.prototype.slice.call(box.querySelectorAll(".rev-item"));
      const any = items.some(function(it){
        return !it.hasAttribute("data-bstep") || it.classList.contains("in");
      });
      box.style.display = any ? "" : "none";
    });
    if ($("page")){
      const s = flat[i] && flat[i].s;
      const max = s ? (s.stepCount | 0) : 0;
      $("page").textContent = pageText() + (max > 1 ? " · " + cur + "/" + max : "");
    }
    updateNav();
    try { paintGeos(cur); } catch(e){}
    setTimeout(fitStage, 30);
  }

  function updateNav(){
    const prevOff = navIndex(-1) < 0;
    const last = navIndex(1) < 0;
    let done;
    if (tlMode){
      const s = flat[i] && flat[i].s;
      done = (stepAt[i] || 0) >= ((s && s.stepCount) | 0);
    } else {
      done = !prefs.steps || shown >= units.length;
    }
    ["prevL", "prevR", "btnPrev"].forEach(function(id){ if ($(id)) $(id).disabled = prevOff; });
    ["nextL", "nextR", "btnNext"].forEach(function(id){ if ($(id)) $(id).disabled = last && done; });
  }

  function typeset(elements){
    // 正在就地改字的区域不能进 MathJax：排版会把 \(…\) 换成 mjx-container，
    // 退出编辑时按 DOM 回写文字就会把公式整段丢掉（编辑器里加个颜色也会触发）。
    const els = Array.prototype.filter.call(elements || [], function(el){
      return !(el && el.querySelector && el.querySelector('[contenteditable="true"]'));
    });
    if (!els.length){ fitStage(); return; }
    // MathJax 是异步解压注入的：startup 还没完成时 typesetPromise 会直接 reject（公式停在源码状态），
    // 所以一律先等 startup.promise 再排版；同步可用的老路径行为不变。
    if (window.MathJax && MathJax.startup && MathJax.startup.promise){
      MathJax.startup.promise
        .then(function(){ return MathJax.typesetPromise(els); })
        .then(fitStage).catch(function(){});
    } else {
      fitStage();
    }
  }

  // 自动适配：内容少就适度放大（最多 120%），内容多就逐级缩小（最低 80%）；
  // 播放器「版式」放大时在此基础上再乘用户缩放，允许滚动看细节
  function fitStage(){
    const stage = $("stage"), wrap = $("pagewrap");
    if (!stage || !wrap) return;
    const uz = prefs.zoom || 1;
    // 只要比可视区多出 1px 就继续缩：多 1px 也会让 stage 冒出一条滚动条
    const over = function(){ return stage.scrollHeight > stage.clientHeight ||
                                    stage.scrollWidth > stage.clientWidth; };
    // 按「整页内容」定字号：逐条登场时如果只量当前已登场的部分，字会越出越多、字号越缩越小
    wrap.classList.add("measure-all");
    wrap.style.zoom = String(uz);
    flowEqAlign();
    // 先定教具高度再算居中 / 溢出：教具按终态版面吃剩余高度，它变了页面总高才准
    if (window.__novaEmbedFitAll) window.__novaEmbedFitAll();
    vCenter();
    let z = 1;
    while (z < 1.2){
      const next = Math.round((z + 0.04) * 100) / 100;
      wrap.style.zoom = String(next * uz);
      if (window.__novaEmbedFitAll) window.__novaEmbedFitAll();
      if (over()){ wrap.style.zoom = String(z * uz); break; }
      z = next;
    }
    while (over() && z > 0.76){
      z = Math.round((z - 0.04) * 100) / 100;
      wrap.style.zoom = String(z * uz);
      if (window.__novaEmbedFitAll) window.__novaEmbedFitAll();
    }
    wrap.classList.remove("measure-all");
    if (window.__novaEmbedFitAll) window.__novaEmbedFitAll();
    vCenter();
    // 摘掉 measure-all 后布局会变（揭示框收起、插件 SVG 定高）：再核一次，仍溢出就继续缩。
    // 少了这一步，编辑器里会稳定误报「本页超出 5 px，建议拆页」，而同一页在播放端明明放得下。
    while (over() && z > 0.76){
      z = Math.round((z - 0.02) * 100) / 100;
      wrap.style.zoom = String(z * uz);
      if (window.__novaEmbedFitAll) window.__novaEmbedFitAll();
      vCenter();
    }
    // 缩放定稿后再画搬家图箭头（坐标要除以 zoom，才和 SVG 本地像素对齐）
    drawMoveVisuals();
    // 外部教具：按当前定稿版面把 iframe 拉到「剩余可见高度」（除以 zoom 才是 CSS 像素）
    if (window.__novaEmbedFitAll) window.__novaEmbedFitAll();
    vCenter();
    // 课件缩放变了，批注层要跟着重算尺寸，否则写好的记号会错位
    if (window.__inkReady) refreshInk();
    // 逐步登场时会有一两帧「还没排完」的临时溢出，直接判会让「建议拆页」角标闪一下：延后 180ms 再判
    clearTimeout(overTimer);
    overTimer = setTimeout(checkOverflow, 180);
  }

  // 等号竖直对齐（灵犀《版式与视觉规范》§10.1）：先把第一列放开成 max-content 量出本页最宽的左项，
  // 再把第一列钉成同一个像素宽 —— 每行 .flw-eq 是独立的 grid，只有宽度一样，= 才会落在同一条竖线上。
  // 每次重排（含 MathJax 排版完成、缩放变化）都要重算，公式宽度变了就得重钉。
  function flowEqAlign(){
    const flw = document.querySelector("#body .flw");
    if (!flw) return;
    const rows = flw.querySelectorAll(".flw-eq");
    if (!rows.length){ flw.style.removeProperty("--flw-lw"); return; }
    flw.style.setProperty("--flw-lw", "max-content");
    let max = 0;
    rows.forEach(function(r){
      const c = r.querySelector(".flw-l");
      if (c) max = Math.max(max, c.offsetWidth);
    });
    flw.style.setProperty("--flw-lw", Math.max(0, Math.ceil(max)) + "px");
  }

  // 版式（灵犀《版式与视觉规范》§3.1 / §6）：内容块在「标题底 → 舞台底」的剩余空间里做光学居中，
  // 上留白 : 下留白 ≈ 1 : 1.3（人眼中心比几何中心偏上约 5%，几何居中看起来反而往下掉）。
  // 关键：按「全部揭示后的终态高度」定顶边，所以逐条登场时顶边固定、只往下长，画面不跳；
  // 终态高度越接近可用高，顶边越小，最后自然贴顶（不强行居中，也就不会一进页就滚动）。
  function vCenter(){
    const body = $("body"), wrap = $("pagewrap");
    if (!body || !wrap) return;
    body.style.paddingTop = "";
    // 封面整屏独立排版（cover-a / cover-b），不参与正文居中
    if (document.body.classList.contains("cover-on") || document.body.classList.contains("is-cover")) return;
    // 自由画布页：正文块已按百分比绝对定位，不再做流式垂直居中
    const curItemV = (typeof flat !== "undefined" && flat[i]) ? flat[i] : null;
    if (curItemV && String((curItemV.s && curItemV.s.layoutMode) || "").toLowerCase() === "canvas") return;
    // 可用高直接用 pagewrap 自己的坐标量（它带 zoom，clientHeight 与内容同一套像素）
    const kick = $("kick"), title = $("title");
    const used = (kick ? kick.offsetHeight : 0) + (title ? title.offsetHeight : 0);
    // 留 3px 余量：MathJax 二次排版 / 子像素取整会让内容比量到的高一两像素
    const avail = wrap.clientHeight - used - 3;
    // 终态高度：临时展开所有节拍（含还没到步的揭示卡）并放开 flex，量自然内容高。
    // 必须自己保证 measure-all（fitStage 末尾那次调用时它已经被摘掉了）。
    const had = wrap.classList.contains("measure-all");
    if (!had) wrap.classList.add("measure-all");
    const prevFlex = body.style.flex;
    body.style.flex = "0 0 auto";
    const hTerm = body.offsetHeight;
    body.style.flex = prevFlex;
    if (!had) wrap.classList.remove("measure-all");
    if (!(hTerm > 0) || !(avail > hTerm)) return;
    // 上留白 : 下留白 = 0.44 : 0.56（≈1:1.3）。不设 85% 硬阈值：内容越高顶边越小、越接近可用高
    // 自然收敛到贴顶，跨阈值时不会突然跳 30 多 px。
    const pad = Math.round((avail - hTerm) * 0.44);
    if (pad > 0) body.style.paddingTop = pad + "px";
  }

  // 移项搬家图（灵犀《Nova-移项搬家图规范》§2.3）：量出高亮项位置，再画交叉贝塞尔箭头。
  // 坐标要除以 zoom —— #pagewrap 整块带 CSS zoom，getBoundingClientRect 给的是缩放后的像素，
  // 而 SVG 的用户坐标是它自己的本地像素（= 未缩放布局像素）。静态、不飞、resize 重绘。
  function drawMoveVisuals(){
    const pw = $("pagewrap");
    const z = pw ? (parseFloat(pw.style.zoom) || 1) : 1;
    document.querySelectorAll("#body .mv-wrap").forEach(function(wrapEl){
      const svg = wrapEl.querySelector(".mv-arrows");
      if (!svg) return;
      const attempt = function(tryN){
        const W = wrapEl.clientWidth || Math.round(wrapEl.getBoundingClientRect().width / z);
        const H = wrapEl.clientHeight || Math.round(wrapEl.getBoundingClientRect().height / z);
        if (!(W > 0) || !(H > 0)){
          // 刚重绘 / 还没排完时尺寸可能是 0：下一帧再试（最多 8 次），避免箭头「消失」
          if (tryN < 8) requestAnimationFrame(function(){ attempt(tryN + 1); });
          return;
        }
        svg.setAttribute("viewBox", "0 0 " + W + " " + H);
        svg.style.width = W + "px";
        svg.style.height = H + "px";
        const box = wrapEl.getBoundingClientRect();
        const anchor = function(el, edge){
          const r = el.getBoundingClientRect();
          return {
            x: (r.left + r.width / 2 - box.left) / z,
            y: ((edge === "bottom" ? r.bottom + 6 : r.top - 6) - box.top) / z,
          };
        };
        svg.querySelectorAll("path[data-mv-from]").forEach(function(p){
          const id = p.getAttribute("data-mv-from");
          const b = wrapEl.querySelector('.mv-before [data-mv-id="' + id + '"]');
          const a = wrapEl.querySelector('.mv-after [data-mv-id="' + id + '"]');
          if (!b || !a) return;
          const p1 = anchor(b, "bottom"), p2 = anchor(a, "top");
          const my = (p1.y + p2.y) / 2;
          p.setAttribute("d", "M" + p1.x.toFixed(1) + "," + p1.y.toFixed(1) +
            " C" + p1.x.toFixed(1) + "," + my.toFixed(1) + " " + p2.x.toFixed(1) + "," + my.toFixed(1) +
            " " + p2.x.toFixed(1) + "," + p2.y.toFixed(1));
        });
      };
      attempt(0);
    });
  }

  // 溢出提示（R5）：缩到最小字号仍放不下时，老师这边亮一个小角标，提醒拆页；
  // 投影给学生时不显示（body.proj 隐藏），也不参与打印与逐条推进
  let overTimer = null;
  function checkOverflow(){
    const stage = $("stage");
    if (!stage) return;
    let el = document.getElementById("overChip");
    if (!el){
      el = document.createElement("div");
      el.id = "overChip";
      el.hidden = true;
      document.body.appendChild(el);
    }
    const over = stage.scrollHeight - stage.clientHeight;
    if (over > 4){
      el.textContent = "本页超出 " + Math.round(over) + " px，建议拆页";
      el.hidden = false;
    } else {
      el.hidden = true;
    }
  }
  let fitTimer = null;
  window.addEventListener("resize", function(){
    clearTimeout(fitTimer);
    fitTimer = setTimeout(fitStage, 180);
  });

  // ── 环节计时 ──
  function cycleLeft(ci){
    if (left[ci] == null){
      const c = D.cycles[ci];
      left[ci] = Math.max(0, (c && c.minutes ? c.minutes : 0) * 60);
    }
    return left[ci];
  }
  function tickClock(){
    const item = flat[i]; if (!item) return;
    const s = cycleLeft(item.ci);
    const m = Math.floor(s / 60), sec = s % 60;
    $("clock").textContent = (m < 10 ? "0" : "") + m + ":" + (sec < 10 ? "0" : "") + sec;
    $("clockBox").classList.toggle("warn", s <= 60);
    $("clockLabel").textContent = item.c.label || "本环节";
    thinPaint();   // 暗线薄带左边那行「本页还剩 N 分钟」跟着秒走
  }
  function startClock(){
    if (clockTimer) clearInterval(clockTimer);
    clockTimer = setInterval(function(){
      if (document.hidden) return;
      const item = flat[i]; if (!item) return;
      if (left[item.ci] > 0) left[item.ci]--;
      tickClock();
    }, 1000);
  }

  function go(n, all){
    if (n < 0 || n >= flat.length) return;
    stopWait();   // 换页就把「等一等」的计时收掉
    i = n;
    qIdx = 0; qMulti = false; qSel = []; qSol = 1;   // 换页 = 回到「只看第 1 题 · 解 1」
    thinAt = Date.now(); thinWho = [];                // 换页：本页预算重新计时
    thinClose();
    revealAllNext = !!all;
    try { history.replaceState(null, "", "#" + (i + 1)); } catch(e){}
    render(false);
  }

  // 跳读时的前一页 / 后一页；返回 -1 表示到头了
  function navIndex(dir){
    const seq = skipOn() ? focusSeq() : null;
    if (seq){
      if (dir > 0){
        for (let k = 0; k < seq.length; k++) if (seq[k] > i) return seq[k];
        return -1;
      }
      for (let k = seq.length - 1; k >= 0; k--) if (seq[k] < i) return seq[k];
      return -1;
    }
    if (dir > 0) return i + 1 < flat.length ? i + 1 : -1;
    return i > 0 ? i - 1 : -1;
  }

  // 跳过「这一步没有任何新元素出现」的空拍。
  // 原因：渲染做减法（题目块只剩题干，hint/steps/answer 都不渲染），但旧数据里 problem 还按 1 + steps + answer 占步，
  // 结果学生点「下一步」会碰到 1–N 步没反应——空拍。
  // 判断标准：这一步号上，页面里没有任何「第一次露面」的元素。
  function isStepEmpty(s, n){
    if (!s || n <= 0) return false;
    const blocks = s.blocks || [];
    // 先看块占的每一拍：题干 1 拍、列表每条 1 拍、几何图每档 1 拍。
    // 只认「块的第一步」会把多拍块的中间拍当空拍跳掉（几何动图直接从第 1 档跳到最后一档）。
    const beatsOf = function(b){
      const t = (b.type || "text").toLowerCase();
      if (t === "problem") return 1;
      if (t === "geo"){
        let g = 1;
        (b.shapes || []).forEach(function(x){ g = Math.max(g, x.step || 1); });
        (b.marks || []).forEach(function(x){ g = Math.max(g, x.step || 1); });
        return Math.max(1, Math.min(9, g));
      }
      if (t !== "text") return 1;
      const st = (b.style || "bullets").toLowerCase();
      if (st === "paragraph" || st === "lead") return 1;
      return Math.max(1, (b.items || []).length);
    };
    for (let i = 0; i < blocks.length; i++){
      const b = blocks[i];
      if (!b || !b.type) continue;
      const st = b.step | 0, bt = beatsOf(b);
      if (st > 0 && n >= st && n < st + bt) return false;   // 这一拍有新内容
    }
    // 揭示卡：每条占一步
    const revs = s.reveal || [];
    for (let i = 0; i < revs.length; i++){
      const r = revs[i];
      if (r && r.content && (r.step | 0) === n) return false;
    }
    // 交互件整件：占一步
    if (s.widget && (s.widgetStep | 0) === n) return false;
    // 自由画布元素（自由图形 / 文本框）：设了步号的那一拍有新内容，别当空拍跳过
    const frees = s.free || [];
    for (let i = 0; i < frees.length; i++){
      const fr = frees[i];
      if (fr && (fr.step | 0) === n) return false;
    }
    // 页级额外元素（并列条目 / 对比卡 / 结论条 / 流程条 / 分配律 / 易错卡 / 搬家图）：
    // 步号与占拍都由注册表（DeckExtras）编译进 s.extras，这里只按区间判「这一步有没有新元素」。
    // 以前每种元素在这里各写一段，漏一种就会被「空拍跳过」吞掉一步（对比卡 / 搬家图都踩过）。
    const ex = s.extras || [];
    const plugTypes = (D.plugins || []).map(function(p){ return p.type; });
    for (let i = 0; i < ex.length; i++){
      const e = ex[i], st = e.step | 0, bt = e.beats | 0;
      if (!(st > 0 && bt > 0 && n >= st && n < st + bt)) continue;
      // 插件：C# 按原始数据数拍，插件自己会丢掉非法记录，两边可能不一致。
      // 以实际渲染出来的 data-pbeat 为准，否则「下一步」会空点一到多次。
      if (plugTypes.indexOf(e.k) >= 0){
        const root = document.querySelector(".plug-" + e.k + "[data-pbase]");
        if (root){
          const local = n - (+root.getAttribute("data-pbase") || 0) + 1;
          if (!root.querySelector('[data-pbeat="' + local + '"]')) continue;
        }
      }
      return false;
    }
    return true;
  }
  function skipEmptyStep(s, n, max){
    if (!s) return n;
    let x = n;
    while (x < max && isStepEmpty(s, x)) x++;
    return x;
  }

  // 下一步：还有没登场的条目就先登场，全部登场后再翻页（和 PPT / 希沃一致）
  function next(){
    // 时间线页：先把本页游标推进一步，走完再翻页
    if (tlMode){
      const s = flat[i] && flat[i].s;
      const max = (s && s.stepCount) | 0;
      if ((stepAt[i] || 0) < max){
        stepAt[i] = (stepAt[i] || 0) + 1;
        stepAt[i] = skipEmptyStep(s, stepAt[i], max);   // 跳过「这一步没有新内容」的空拍
        const added = growReveal(stepAt[i]);
        applyStep(stepAt[i]);
        if (added.length) typeset(added);   // 只排新出现的揭示卡，不整页重排
        return;
      }
      const n = navIndex(1);
      if (n >= 0) go(n);
      return;
    }
    if (prefs.steps && shown < units.length){ shown++; applyReveal(); return; }
    // v3：本页还有没揭示的结论 / 答案时，先揭示再翻页（空格 / → 就能一路点下去）
    const s = flat[i] && flat[i].s;
    if (isV3(s) && gateShown(s, i) < gateCount(s)){ advanceReveal(); return; }
    const n = navIndex(1);
    if (n >= 0) go(n);
  }
  // 时间线：游标按步推进，揭示卡与内容一起出现（不再联动右侧板书）
  function prev(){
    const n = navIndex(-1);
    if (n >= 0) go(n, true);
  }

  $("btnPrev").onclick = $("prevL").onclick = $("prevR").onclick = prev;
  $("btnNext").onclick = $("nextL").onclick = $("nextR").onclick = next;
  // 揭示闸门（deck v3）：点一次揭示一条，全部揭示后不再回到隐藏（老师回看不能重新提问）；
  // 旧课件（v2）保持原来的「答案 / 收起答案」开关。
  function advanceReveal(){
    // 时间线页：揭示按钮 / 浮标就是「下一步」，推进同一游标
    if (tlMode){ next(); return true; }
    const s = flat[i] && flat[i].s;
    if (isV3(s)){
      const n = gateCount(s);
      if ((revealDone[i] || 0) < n){
        revealDone[i] = (revealDone[i] || 0) + 1;
        render(true);
      }
      return true;
    }
    return true;
  }
  $("reveal").onclick = advanceReveal;
  if ($("revealChip")) $("revealChip").onclick = advanceReveal;

  // ── 等你：给学生的思考时间（底栏按钮 + 两侧竖排按钮共用一套状态） ──
  const WAIT_STEPS = [30, 60, 90, 0];
  function paintWait(){
    const m = Math.floor(waitLeft / 60), sec = waitLeft % 60;
    $("waitTxt").textContent = (m < 10 ? "0" : "") + m + ":" + (sec < 10 ? "0" : "") + sec;
    $("waitRing").classList.toggle("warn", waitLeft > 0 && waitLeft <= 10);
  }
  function waitOn(on){
    ["waitBtn", "waitL", "waitR"].forEach(function(id){
      const b = $(id);
      if (b) b.classList.toggle("on", !!on);
    });
  }
  function stopWait(){
    if (waitTimer){ clearInterval(waitTimer); waitTimer = null; }
    waitLeft = 0;
    document.body.classList.remove("wait-on");
    waitOn(false);
  }
  function startWait(sec){
    stopWait();
    if (!sec) return;
    waitLeft = sec;
    document.body.classList.add("wait-on");
    waitOn(true);
    paintWait();
    waitTimer = setInterval(function(){
      waitLeft--;
      if (waitLeft <= 0){ stopWait(); ding(); return; }
      paintWait();
    }, 1000);
  }
  // 到点的提示音：很轻的一声，不吓人；浏览器不给放就静默
  function ding(){
    try {
      const AC = window.AudioContext || window.webkitAudioContext;
      if (!AC) return;
      const ctx = new AC();
      const o = ctx.createOscillator(), g = ctx.createGain();
      o.frequency.value = 880;
      g.gain.value = 0.05;
      o.connect(g); g.connect(ctx.destination);
      o.start();
      setTimeout(function(){ try { o.stop(); ctx.close(); } catch(e){} }, 200);
    } catch(e){}
  }
  function startWaitClick(){
    waitDur = WAIT_STEPS[(WAIT_STEPS.indexOf(waitDur) + 1) % WAIT_STEPS.length];
    startWait(waitDur);
    toast(waitDur === 0 ? "等你：关" : "等你：" + waitDur + " 秒");
  }
  $("waitBtn").onclick = startWaitClick;
  // 两侧竖排「等你」：和底栏按钮同一个入口，按下状态两边同步亮
  ["waitL", "waitR"].forEach(function(id){
    const b = $(id);
    if (b) b.onclick = startWaitClick;
  });

  // ── 答错兜底（P1）：错例 / 追问 / 同类变式；只给老师看，默认收起 ──
  let fbTab = "mistake", fbAt = 0;
  // 课件旁 sidecar 里存的兜底内容：{ "页|第几题": {mistakes,followups,variants} }，换台电脑也跟着课件走
  let fbSeed = null;
  function fbProblems(){
    const it = flat[i];
    const bs = (it && it.s && it.s.blocks) || [];
    return bs.filter(function(b){ return (b.type || "").toLowerCase() === "problem"; });
  }
  function fbHasData(q){
    return !!(q && ((q.mistakes && q.mistakes.length) ||
      (q.followups && q.followups.length) || (q.variants && q.variants.length)));
  }
  function fbCacheKey(k){ return "nova.fb2|" + (D.title || "") + "|" + i + "|" + k; }
  // 现场生成过的内容按「课件标题 + 页 + 第几题」留在本机，下次再上课不用重生成
  function fbLoadCache(){
    fbProblems().forEach(function(q, k){
      try {
        const raw = localStorage.getItem(fbCacheKey(k));
        if (!raw) return;
        const o = JSON.parse(raw);
        if (!o || fbHasData(q)) return;
        if (o.mistakes && o.mistakes.length) q.mistakes = o.mistakes;
        if (o.followups && o.followups.length) q.followups = o.followups;
        if (o.variants && o.variants.length) q.variants = o.variants;
      } catch(e){}
    });
  }
  function fbSaveCache(){
    fbProblems().forEach(function(q, k){
      if (!fbHasData(q)) return;
      try {
        localStorage.setItem(fbCacheKey(k), JSON.stringify({
          mistakes: q.mistakes || [], followups: q.followups || [], variants: q.variants || []
        }));
      } catch(e){}
    });
  }
  // 课件存档优先：这一页这道题在 sidecar 里有内容就以它为准（本机缓存只是没存档时的兜底）
  function fbApplySeed(){
    if (!fbSeed) return;
    fbProblems().forEach(function(q, k){
      const it = fbSeed[i + "|" + k];
      if (!it || !q) return;
      q.mistakes = it.mistakes || [];
      q.followups = it.followups || [];
      q.variants = it.variants || [];
    });
  }
  // 老师删掉一条 / 生成好一份之后，把这一题最新的三条写回课件旁边，换台电脑也能用
  function fbPostSave(atIdx){
    const at = typeof atIdx === "number" ? atIdx : fbAt;
    const q = fbProblems()[at];
    if (!q) return;
    const data = {
      mistakes: q.mistakes || [], followups: q.followups || [], variants: q.variants || []
    };
    if (!fbSeed) fbSeed = {};
    fbSeed[i + "|" + at] = data;
    try {
      if (window.chrome && window.chrome.webview)
        window.chrome.webview.postMessage("fallback-save|" + JSON.stringify({ at: i, idx: at, data: data }));
    } catch(e){}
  }
  function fbRender(){
    const box = $("fbBody");
    if (!box) return;
    const list = fbProblems();
    if (fbAt >= list.length) fbAt = 0;
    const q = list[fbAt];
    if (!q){
      box.innerHTML = '<div class="fb-empty">这一页没有题目。翻到有例题 / 练习的页再点「兜底」。</div>';
      return;
    }
    const head = '<div class="fb-q">' + (list.length > 1 ? "第 " + (fbAt + 1) + " / " + list.length + " 题 · " : "") +
      esc(q.badge || "本题") + "　" + esc(mdMath(String(q.text || "").slice(0, 60))) + '</div>';
    let body = "";
    if (fbTab === "mistake"){
      const arr = q.mistakes || [];
      body = arr.length ? arr.map(function(m, k){
        return '<div class="fb-card" data-fb-kind="mistakes"><button class="fbx" data-fb-del="' + k +
          '" title="删掉这一条">×</button><b>错例' + (k + 1) + '</b>' + esc(mdMath(m.why || "")) +
          (m.work ? '<div>学生常这样写：' + esc(mdMath(m.work)) + '</div>' : "") +
          (m.fix ? '<div>正确做法：' + esc(mdMath(m.fix)) + '</div>' : "") + '</div>';
      }).join("") : '<div class="fb-empty">本题还没有错例。点「现场生成」让模型补一份，或在编辑里补。</div>';
    } else if (fbTab === "follow"){
      const arr = q.followups || [];
      body = arr.length ? arr.map(function(t, k){
        return '<div class="fb-card" data-fb-kind="followups"><button class="fbx" data-fb-del="' + k +
          '" title="删掉这一条">×</button><b>追问' + (k + 1) + '</b>' + esc(mdMath(t)) + '</div>';
      }).join("") : '<div class="fb-empty">本题还没有追问。点「现场生成」补一份。</div>';
    } else {
      const arr = q.variants || [];
      body = arr.length ? arr.map(function(v, k){
        return '<div class="fb-card" data-fb-kind="variants"><button class="fbx" data-fb-del="' + k +
          '" title="删掉这一条">×</button><b>变式' + (k + 1) + '</b>' + esc(mdMath(v.text || "")) +
          (v.hint ? '<div>提示：' + esc(mdMath(v.hint)) + '</div>' : "") +
          (v.answer ? '<div>答案：' + esc(mdMath(v.answer)) + '</div>' : "") + '</div>';
      }).join("") : '<div class="fb-empty">本题还没有同型变式。点「现场生成」补一份。</div>';
    }
    box.innerHTML = head + body;
    box.scrollTop = 0;
    typeset([box]);
  }
  function fbClose(){
    document.body.classList.remove("fb-on");
    fbPaint(false);
  }
  // 三个入口（底栏按钮 + 两侧竖排按钮）按下状态一起亮
  function fbPaint(on){
    ["fbBtn", "fbL", "fbR"].forEach(function(id){
      const b = $(id);
      if (b) b.classList.toggle("on", !!on);
    });
  }
  function fbToggle(){
    const on = document.body.classList.toggle("fb-on");
    fbPaint(on);
    if (on){ fbAt = 0; fbLoadCache(); fbRender(); fbRefreshBoard(); }
  }
  ["fbBtn", "fbL", "fbR"].forEach(function(id){
    const b = $(id);
    if (b) b.onclick = fbToggle;
  });
  if ($("fbClose")) $("fbClose").onclick = fbClose;
  // 删掉某一条：本条同时从课件存档里撤掉，换了班再上也不会再翻出来
  if ($("fbBody")) $("fbBody").onclick = function(e){
    const b = e.target.closest("button[data-fb-del]");
    if (!b) return;
    const card = b.closest(".fb-card");
    const kind = card ? card.getAttribute("data-fb-kind") : "";
    const q = fbProblems()[fbAt];
    const k = Number(b.getAttribute("data-fb-del"));
    if (!q || !kind || !q[kind] || isNaN(k)) return;
    q[kind].splice(k, 1);
    fbSaveCache();
    fbPostSave();
    fbRender();
    fbRefreshBoard();
    toast("已删掉这一条，课件存档一起更新");
  };
  if ($("fbTabs")) $("fbTabs").onclick = function(e){
    const b = e.target.closest("button[data-fbt]");
    if (!b) return;
    fbTab = b.getAttribute("data-fbt");
    Array.prototype.forEach.call(this.querySelectorAll("button"), function(x){
      x.classList.toggle("on", x === b);
    });
    fbRender();
  };
  // 下一题：收起这一层，跳到下一道有题的页（到头就回到第一道题）
  if ($("fbNext")) $("fbNext").onclick = function(){
    fbClose();
    const seq = [];
    for (let k = 0; k < flat.length; k++){
      const bs = (flat[k].s && flat[k].s.blocks) || [];
      if (bs.some(function(b){ return (b.type || "").toLowerCase() === "problem"; })) seq.push(k);
    }
    if (!seq.length) return;
    const at = seq.indexOf(i);
    go(seq[at >= 0 ? (at + 1) % seq.length : 0]);
  };
  // 现场生成：交给播放器调模型；生成好回调 __novaFallback
  let fbGenStart = 0, fbGenTimer = null;
  function fbGenBusy(){
    const sec = Math.max(0, Math.round((Date.now() - fbGenStart) / 1000));
    return '<div class="fb-empty">正在生成错例 / 追问 / 变式…已用 <b>' + sec + '</b> 秒' +
      '<br>模型慢的时候会到几十秒，可以先讲解，好了会自动出现；这一层可以点「收起」。</div>';
  }
  function fbGenStop(){
    if (fbGenTimer){ clearInterval(fbGenTimer); fbGenTimer = null; }
  }
  if ($("fbGen")) $("fbGen").onclick = function(){
    const list = fbProblems(), q = list[fbAt];
    if (!q) return;
    if (!window.chrome || !window.chrome.webview){
      toast("离线版不能现场生成，请在编辑器里补兜底内容");
      return;
    }
    fbGenStart = Date.now();
    $("fbBody").innerHTML = fbGenBusy();
    fbGenStop();
    fbGenTimer = setInterval(function(){
      if ($("fbBody")) $("fbBody").innerHTML = fbGenBusy();
    }, 1000);
    window.chrome.webview.postMessage("fallback|" + JSON.stringify({
      at: i, idx: fbAt, badge: q.badge || "", text: q.text || "",
      hint: q.hint || "", answer: q.answer || "", steps: q.steps || []
    }));
  };
  // 生成好之后，把这页的兜底卡补进板书题目库（全屏后可像题目一样手写批注）
  function fbRefreshBoard(){
    try {
      boardQs = pageQuestions();
      if (qIdx >= boardQs.length) qIdx = 0;
      renderQView();
    } catch(e){}
  }
  // 播放器把模型结果送回页面：只填当前这一页这道题，别打断老师正在翻的页
  window.__novaFallback = function(pageAt, idx, data){
    fbGenStop();
    if (pageAt !== i) return;
    const q = fbProblems()[idx];
    if (!q) return;
    if (data && data.mistakes && data.mistakes.length) q.mistakes = data.mistakes;
    if (data && data.followups && data.followups.length) q.followups = data.followups;
    if (data && data.variants && data.variants.length) q.variants = data.variants;
    fbSaveCache();
    fbPostSave(idx);
    fbRender();
    fbRefreshBoard();
    const sec = fbGenStart ? Math.round((Date.now() - fbGenStart) / 1000) : 0;
    if (data && (data.mistakes || data.followups || data.variants))
      toast("兜底内容已生成（用了 " + sec + " 秒），已加进板书题目库");
  };
  // 播放器把课件旁边存过的兜底内容送进来：整节课的内容一次交过来，翻到哪页就补哪页
  window.__novaFallbackSeed = function(map){
    if (!map) return;
    fbSeed = map;
    try {
      fbApplySeed();
      fbRefreshBoard();
      if (document.body.classList.contains("fb-on")) fbRender();
    } catch(e){}
  };
  window.__novaFallbackFail = function(pageAt, why){
    fbGenStop();
    if (pageAt !== i) return;
    $("fbBody").innerHTML = '<div class="fb-empty">现场生成没成功：' + esc(why || "请检查模型设置") +
      '<br>可以先按「错例 / 追问 / 变式」讲课，或在编辑里补内容。</div>';
  };
  // ── P2 暗线薄带：老师的一条暗线（本页还剩几分钟 + 易错 / 该问谁 / 必做选做） ──
  let thinAt = Date.now();   // 进入本页的时间：按「环节分钟 ÷ 页数」算本页预算
  let thinWho = [];          // 这一页已经提示过的人，别连着问同一位
  let thinFade = null, thinHold = null;
  function thinBudgetSec(){
    const it = flat[i];
    if (!it || !it.c) return 0;
    const n = Math.max(1, (it.c.slides || []).length);
    return (it.c.minutes || 0) * 60 / n;
  }
  function thinLeftText(){
    const budget = thinBudgetSec();
    if (!budget) return "";
    const leftSec = budget - (Date.now() - thinAt) / 1000;
    if (leftSec > 60) return "本页还剩 " + Math.ceil(leftSec / 60) + " 分钟";
    if (leftSec > 0) return "本页还剩不到 1 分钟";
    return "本页超 " + Math.max(1, Math.ceil(-leftSec / 60)) + " 分钟";
  }
  function thinPaint(){
    const el = $("thinLeft");
    if (el) el.textContent = thinLeftText();
  }
  function thinOpen(keep){
    const el = $("thin");
    if (!el) return;
    el.classList.add("open");
    clearTimeout(thinFade);
    if (!keep) thinFade = setTimeout(thinClose, 3000);   // 松手 3 秒淡出
  }
  function thinClose(){
    const el = $("thin");
    if (!el) return;
    el.classList.remove("open");
    clearTimeout(thinFade);
    const out = $("thinOut");
    if (out) out.innerHTML = "";
    Array.prototype.forEach.call(el.querySelectorAll("button[data-thin]"), function(b){
      b.classList.remove("on");
    });
  }
  // 三项都只读现成数据，不改课堂工具状态：易错取本题错例，该问谁取本轮名单，必做选做取课件作业
  function thinAnswer(kind){
    if (kind === "mistake"){
      const list = fbProblems();
      const q = list[Math.min(fbAt, list.length - 1)];
      const ms = (q && q.mistakes) || [];
      if (!ms.length) return '<span class="thin-tip">本题还没错例：点「兜底」现场生成一份。</span>';
      const m = ms[0];
      return '<b>易错</b>' + esc(mdMath((m.why || "") + (m.fix ? " → " + m.fix : "")));
    }
    if (kind === "who"){
      const all = students.map(stuKeyOf).filter(Boolean);
      if (!all.length) return '<span class="thin-tip">还没有本轮名单：先在课堂工具里抽人。</span>';
      const used = {};
      Object.keys(layerStu).forEach(function(k){ if (layerStu[k]) used[layerStu[k]] = 1; });
      let pool = all.filter(function(k){ return !used[k] && thinWho.indexOf(k) < 0; });
      if (!pool.length){ thinWho = []; pool = all.filter(function(k){ return !used[k]; }); }
      if (!pool.length) pool = all;
      const key = pool[Math.floor(Math.random() * pool.length)];
      thinWho.push(key);
      const left = all.filter(function(k){ return !used[k]; }).length;
      return '<b>该问谁</b>' + esc(stuText(stuOfKey(key))) +
        '<span class="thin-tip">（本轮还有 ' + left + ' 人没上台）</span>';
    }
    const hw = D.homework || {};
    const must = (hw["必做"] || []).slice(0, 3);
    const may = (hw["选做"] || []).slice(0, 3);
    if (!must.length && !may.length) return '<span class="thin-tip">这份课件没留作业。</span>';
    return (must.length ? '<b>必做</b>' + esc(must.join("；")) + "　" : "") +
      (may.length ? '<b>选做</b>' + esc(may.join("；")) : "");
  }
  (function initThin(){
    const el = $("thin");
    if (!el) return;
    el.addEventListener("pointerdown", function(){
      clearTimeout(thinHold);
      thinHold = setTimeout(function(){ thinOpen(true); }, 220);   // 长按展开
    });
    el.addEventListener("pointerup", function(){
      clearTimeout(thinHold);
      thinOpen(false);   // 松手后 3 秒淡回 20%
    });
    el.addEventListener("pointercancel", function(){ clearTimeout(thinHold); });
    el.addEventListener("click", function(e){
      const b = e.target.closest("button[data-thin]");
      if (!b) return;
      const kind = b.getAttribute("data-thin");
      Array.prototype.forEach.call(this.querySelectorAll("button[data-thin]"), function(x){
        x.classList.toggle("on", x === b);
      });
      const out = $("thinOut");
      if (out) out.innerHTML = thinAnswer(kind);
      thinOpen(false);
    });
  })();
  // ── P3 课堂小结：整节课每题一卡（题干 + 学生真实手写 + 本页结论），可投屏、可存图带走 ──
  let sumInks = [], sumRows = [];
  function sumCollect(){
    const out = [];
    for (let k = 0; k < flat.length; k++){
      const item = flat[k], s = item.s, c = item.c;
      const ps = (s.blocks || []).filter(function(b){ return (b.type || "").toLowerCase() === "problem"; });
      if (!ps.length) continue;
      // 本页结论：板书最后写下的一行（没有就用页标题）
      const brow = s.board || [];
      const last = brow.length ? brow[brow.length - 1] : null;
      const keyLine = String((last && last.text) || s.title || "").replace(/\s+/g, " ").trim();
      ps.forEach(function(b, j){
        const scope = j > 0 ? "@q" + j : "";
        const inkKey = String(k) + scope + "@board";
        const who = stuOfKey(layerStu[String(k) + "|" + scope + "|1|0"]);
        const doc = inkStore[inkKey];
        out.push({
          page: k, no: j, ink: inkKey,
          pageLabel: ((c && c.label) || "") + " · 第 " + (k + 1) + " 页",
          badge: String(b.badge || (ps.length > 1 ? "第" + (j + 1) + "题" : "例题")).trim(),
          text: String(b.text || "").replace(/\s+/g, " ").trim().slice(0, 160),
          student: who ? stuText(who) : "",
          conclusion: keyLine.slice(0, 120),
          hasInk: !!(doc && ((doc.strokes || []).length || (doc.shapes || []).length))
        });
      });
    }
    return out;
  }
  // 页脚：课后带走的作业 + 本节错例（只取摘要，不堆长文本）
  function sumFootHtml(){
    const out = [];
    const hw = D.homework || {};
    const must = hw["必做"] || [], may = hw["选做"] || [];
    if (must.length) out.push('<b>必做</b>' + esc(must.slice(0, 3).join("；")));
    if (may.length) out.push('<b>选做</b>' + esc(may.slice(0, 3).join("；")));
    const mis = [];
    for (let k = 0; k < flat.length && mis.length < 4; k++){
      const bs = (flat[k].s && flat[k].s.blocks) || [];
      bs.forEach(function(b){
        if ((b.type || "").toLowerCase() !== "problem" || mis.length >= 4) return;
        (b.mistakes || []).forEach(function(m){
          const t = String((m && m.why) || "").replace(/\s+/g, " ").trim();
          if (t && mis.indexOf(t) < 0 && mis.length < 4) mis.push(t);
        });
      });
    }
    if (mis.length) out.push('<b>易错</b>' + esc(mis.join("；")));
    return out.length ? out.join("　") : '<em>这份课件没有留作业，也没有错例记录。</em>';
  }
  function openSummary(){
    const grid = $("sumGrid");
    if (!grid) return;
    sumRows = sumCollect();
    $("sumTitle").textContent = "课堂小结 · " + (D.title || "整课课件");
    if (!sumRows.length){
      grid.innerHTML = '<div class="sum-empty">这节课还没有可小结的题目。</div>';
    } else {
      grid.innerHTML = sumRows.slice(0, 12).map(function(c, idx){
        return '<div class="sum-card" data-k="' + idx + '">' +
          '<div class="sum-hd"><b>' + esc(c.badge) + '</b><span>' + esc(c.pageLabel) + '</span>' +
          (c.student ? '<em>' + esc(c.student) + '</em>' : "") + '</div>' +
          '<div class="sum-q">' + esc(mdMath(c.text)) + '</div>' +
          '<div class="sum-ink"><canvas></canvas>' +
          (c.hasInk ? "" : '<div class="none">这一题没有手写</div>') + '</div>' +
          (c.conclusion ? '<div class="sum-key"><b>结论</b>' + esc(mdMath(c.conclusion)) + '</div>' : "") +
          '</div>';
      }).join("");
    }
    $("sumFoot").innerHTML = sumFootHtml();
    document.body.classList.add("sum-on");
    // 卡里的手写：和同屏对比同一套镜像（按书写时的长宽比等比缩进，不裁边不变形）
    sumInks = [];
    Array.prototype.forEach.call(grid.querySelectorAll(".sum-card"), function(el, idx){
      const c = sumRows[idx];
      const cv = el.querySelector("canvas");
      if (!cv || !c) return;
      sumInks.push(createInkSurface(cv, function(){ return c.ink; }));
    });
    sumLayout();
    typeset([grid]);
  }
  // 手写区按「书写时的长宽比」居中等比缩进；换排版（存图铺开）后也重算一次
  function sumLayout(){
    const grid = $("sumGrid");
    if (!grid) return;
    Array.prototype.forEach.call(grid.querySelectorAll(".sum-card"), function(el, idx){
      const c = sumRows[idx];
      const cv = el.querySelector("canvas"), holder = el.querySelector(".sum-ink");
      if (!cv || !holder || !c) return;
      const ar = inkAspect[c.ink] || 1;
      const W = holder.clientWidth, H = holder.clientHeight;
      let w = W, h = W / ar;
      if (h > H){ h = H; w = H * ar; }
      cv.style.left = ((W - w) / 2) + "px";
      cv.style.top = ((H - h) / 2) + "px";
      cv.style.width = w + "px";
      cv.style.height = h + "px";
      if (sumInks[idx]) sumInks[idx].size();
    });
  }
  function closeSummary(){
    document.body.classList.remove("sum-on");
    sumInks = [];
    sumRows = [];
    if ($("sumGrid")) $("sumGrid").innerHTML = "";
    if ($("sumFoot")) $("sumFoot").innerHTML = "";
  }
  // 存图：把这张结构图拼成一张 PNG（文字 + 学生手写原样带上），交给播放器落到课件文件夹
  function sumDrawText(ctx, text, x, y, maxW, lineH, maxLines){
    const chars = Array.from(String(text || ""));
    let line = "", row = 0;
    for (let k = 0; k < chars.length; k++){
      const test = line + chars[k];
      if (ctx.measureText(test).width > maxW && line){
        if (row === maxLines - 1){
          let cut = line;
          while (cut.length && ctx.measureText(cut + "…").width > maxW) cut = cut.slice(0, -1);
          ctx.fillText(cut + "…", x, y + row * lineH);
          return y + maxLines * lineH;
        }
        ctx.fillText(line, x, y + row * lineH);
        row++; line = chars[k];
      } else line = test;
    }
    if (line) ctx.fillText(line, x, y + row * lineH);
    return y + Math.max(1, row + (line ? 1 : 0)) * lineH;
  }
  // 存图用：把常见的 LaTeX 写法变成能直接画在画布上的文字（屏幕上那层仍由 MathJax 排版）
  function sumPlain(s){
    return String(s || "")
      .replace(/\$+/g, "")
      .replace(/\\left|\\right/g, "")
      .replace(/\\times/g, "×").replace(/\\div/g, "÷").replace(/\\cdot/g, "·")
      .replace(/\\pi/g, "π").replace(/\\angle/g, "∠").replace(/\\triangle/g, "△")
      .replace(/\\sqrt\{([^{}]*)\}/g, "√($1)")
      .replace(/\\frac\{([^{}]*)\}\{([^{}]*)\}/g, "($1)/($2)")
      .replace(/\\\\/g, " ")
      .replace(/\s+/g, " ").trim();
  }
  function sumExportPng(){
    const cards = sumRows.slice(0, 12);
    const pad = 36, gap = 18, cols = cards.length > 4 ? 3 : 2;
    const W = 1400;
    const cardW = Math.floor((W - pad * 2 - gap * (cols - 1)) / cols);
    const cardH = 300, inkH = 150, footH = 96;
    const rows = Math.max(1, Math.ceil(cards.length / cols));
    const H = pad + 64 + rows * cardH + (rows - 1) * gap + footH + pad;
    const cv = document.createElement("canvas");
    cv.width = W; cv.height = H;
    const ctx = cv.getContext("2d");
    ctx.fillStyle = "#10161a"; ctx.fillRect(0, 0, W, H);
    ctx.textBaseline = "top";
    ctx.fillStyle = "#ffd279";
    ctx.font = "700 26px 'Microsoft YaHei UI', sans-serif";
    ctx.fillText("课堂小结 · " + (D.title || "整课课件"), pad, pad);
    ctx.fillStyle = "#9fb3a9";
    ctx.font = "14px 'Microsoft YaHei UI', sans-serif";
    ctx.fillText([D.grade, D.chapter, new Date().toLocaleString("zh-CN")].filter(Boolean).join(" · "),
      pad, pad + 34);
    const inkCanvases = Array.prototype.map.call($("sumGrid").querySelectorAll(".sum-card canvas"),
      function(c){ return c; });
    cards.forEach(function(c, idx){
      const cx = pad + (idx % cols) * (cardW + gap);
      const cy = pad + 64 + Math.floor(idx / cols) * (cardH + gap);
      ctx.fillStyle = "rgba(238,243,238,.05)";
      ctx.strokeStyle = "rgba(238,243,238,.22)";
      ctx.lineWidth = 1;
      ctx.beginPath(); ctx.roundRect(cx, cy, cardW, cardH, 10); ctx.fill(); ctx.stroke();
      // 头部：题号徽标 + 页码 + 学生
      ctx.font = "700 12px 'Microsoft YaHei UI', sans-serif";
      const bw = ctx.measureText(c.badge).width + 16;
      ctx.fillStyle = "#ffd279";
      ctx.beginPath(); ctx.roundRect(cx + 12, cy + 12, bw, 20, 999); ctx.fill();
      ctx.fillStyle = "#1b1b1b";
      ctx.fillText(c.badge, cx + 20, cy + 17);
      ctx.font = "12px 'Microsoft YaHei UI', sans-serif";
      ctx.fillStyle = "#9fb3a9";
      ctx.fillText(c.pageLabel, cx + 12 + bw + 10, cy + 17);
      if (c.student){
        const sw = ctx.measureText(c.student).width;
        ctx.fillStyle = "#ffd279";
        ctx.font = "700 13px 'Microsoft YaHei UI', sans-serif";
        ctx.fillText(c.student, cx + cardW - 12 - sw, cy + 17);
      }
      // 题干（最多 2 行）
      ctx.fillStyle = "#e6efea";
      ctx.font = "13px 'Microsoft YaHei UI', sans-serif";
      let y = cy + 44;
      y = sumDrawText(ctx, sumPlain(c.text), cx + 12, y, cardW - 24, 19, 2);
      // 手写区
      const ix = cx + 12, iy = cy + 88, iw = cardW - 24, ih = inkH;
      ctx.fillStyle = "rgba(0,0,0,.22)";
      ctx.beginPath(); ctx.roundRect(ix, iy, iw, ih, 8); ctx.fill();
      ctx.strokeStyle = "rgba(238,243,238,.2)"; ctx.setLineDash([5, 4]);
      ctx.beginPath(); ctx.roundRect(ix, iy, iw, ih, 8); ctx.stroke();
      ctx.setLineDash([]);
      const src = inkCanvases[idx];
      if (src && c.hasInk && src.width && src.height){
        const ar = src.width / src.height;
        let w = iw, h = iw / ar;
        if (h > ih){ h = ih; w = ih * ar; }
        ctx.drawImage(src, ix + (iw - w) / 2, iy + (ih - h) / 2, w, h);
      } else {
        ctx.fillStyle = "#6f8078";
        ctx.font = "12.5px 'Microsoft YaHei UI', sans-serif";
        ctx.fillText("这一题没有手写", ix + 12, iy + ih / 2 - 7);
      }
      // 结论（最多 2 行）
      if (c.conclusion){
        ctx.fillStyle = "#9fb3a9";
        ctx.font = "700 11.5px 'Microsoft YaHei UI', sans-serif";
        ctx.fillText("结论", cx + 12, iy + ih + 10);
        ctx.fillStyle = "#ffd279";
        ctx.font = "13.5px 'Microsoft YaHei UI', sans-serif";
        sumDrawText(ctx, sumPlain(c.conclusion), cx + 12 + 34, iy + ih + 9, cardW - 24 - 34, 19, 2);
      }
    });
    // 页脚：作业 + 错例（纯文本）
    const fy = pad + 64 + rows * cardH + (rows - 1) * gap + 6;
    ctx.fillStyle = "rgba(238,243,238,.24)";
    ctx.fillRect(pad, fy - 8, W - pad * 2, 1);
    ctx.font = "13.5px 'Microsoft YaHei UI', sans-serif";
    const parts = [];
    const hw = D.homework || {};
    if ((hw["必做"] || []).length) parts.push("必做：" + hw["必做"].slice(0, 3).join("；"));
    if ((hw["选做"] || []).length) parts.push("选做：" + hw["选做"].slice(0, 3).join("；"));
    const mis = [];
    for (let k = 0; k < flat.length && mis.length < 4; k++){
      const bs = (flat[k].s && flat[k].s.blocks) || [];
      bs.forEach(function(b){
        if ((b.type || "").toLowerCase() !== "problem" || mis.length >= 4) return;
        (b.mistakes || []).forEach(function(m){
          const t = String((m && m.why) || "").replace(/\s+/g, " ").trim();
          if (t && mis.indexOf(t) < 0 && mis.length < 4) mis.push(t);
        });
      });
    }
    if (mis.length) parts.push("易错：" + mis.join("；"));
    ctx.fillStyle = "#cfdbd4";
    sumDrawText(ctx, parts.length ? parts.join("　") : "这份课件没有留作业，也没有错例记录。",
      pad, fy + 6, W - pad * 2, 20, 3);
    return cv.toDataURL("image/png");
  }
    // 题目：显示 / 收起板书顶部的题目条（全屏时自动显示）；题号切换 = 换一套手写
  $("pinQ").onclick = function(){
    if (!boardQs.length) return;
    showQ = !showQ;
    applyQShow();
  };
  $("qtabs").onclick = function(e){
    const btn = e.target.closest("button");
    if (!btn) return;
    if (btn.dataset.state){
      stepState(Number(btn.dataset.state));
    } else if (btn.dataset.cmp){
      openCompare();
      return;
    } else if (btn.dataset.sol){
      // 一题多解：解1 → 解2 → 解3 → 解4 → 解1，每换一次就是另外一块黑板
      qSol = qSol >= 4 ? 1 : qSol + 1;
      renderQView();
      syncQScope();
      applyQShow();
      // 换了新的一块黑板：书写区回到第 1 页（否则会停在上一块翻到的页，看到一片空白）
      if (window.__novaBoardGoPage) window.__novaBoardGoPage(1);
      toast(qSol === 1 ? "解 1 · 本页默认板书" : "解 " + qSol + " · 独立板书");
      return;
    } else {
      if (btn.dataset.multi){
        // 「多个」：打开后题号可多选；关掉回到「点哪个看哪个」
        qMulti = !qMulti;
        if (qMulti) qSel = [qIdx];
        else { qIdx = qSel.length ? qSel[0] : qIdx; qSel = []; }
      } else {
        const k = Number(btn.dataset.q);
        if (isNaN(k)) return;
        if (qMulti){
          const at = qSel.indexOf(k);
          if (at >= 0){ if (qSel.length > 1) qSel.splice(at, 1); }   // 至少留一道
          else qSel.push(k);
          qSel.sort(function(a, b){ return a - b; });
        } else {
          qIdx = k;
        }
      }
      renderQView();
      syncQScope();
      applyQShow();
      // 换题 / 换多选组合 = 另一套手写：书写区回到第 1 页
      if (window.__novaBoardGoPage) window.__novaBoardGoPage(1);
    }
    const bc = document.querySelector(".board-card");
    if (bc) bc.scrollTop = 0;
  };
  $("stepsMode").onclick = function(){ prefs.steps = !prefs.steps; savePrefs(); applyPrefs(); render(false); };
  $("fsUp").onclick = function(){ bumpScale(1); };
  $("fsDown").onclick = function(){ bumpScale(-1); };
  $("layoutBtn").onclick = nextLayout;
  $("themeBtn").onclick = toggleTheme;
  applyPrefs();
  $("cycles").addEventListener("click", function(e){
    const b = e.target.closest(".chip"); if (!b) return;
    const ci = Number(b.dataset.ci);
    for (let k = 0; k < flat.length; k++){ if (flat[k].ci === ci){ go(k, true); return; } }
  });

  // 两侧的「点名」：交给宿主播放器叫出课堂工具（随机点名 / 表扬 / 待改进 / 违纪）；单独用浏览器打开时隐藏
  const pickOk = !!(window.chrome && window.chrome.webview);
  ["pickL", "pickR"].forEach(function(id){
    const b = $(id);
    if (!b) return;
    if (!pickOk){ b.style.display = "none"; return; }
    b.onclick = function(){ try { window.chrome.webview.postMessage("tools"); } catch(e){} };
  });

  // 两侧的「拍照」：宿主播放器在屏幕中央弹二维码，手机扫码拍学生解答
  ["camL", "camR"].forEach(function(id){
    const b = $(id);
    if (!b) return;
    if (!pickOk){ b.style.display = "none"; return; }
    b.onclick = function(){ try { window.chrome.webview.postMessage("photo"); } catch(e){} };
  });

  // 「等你」下面的「板书」：切到「教学 ▾ → 板书」那块黑板写批注；板书里点「回课件」回到这一页
  ["boardL", "boardR"].forEach(function(id){
    const b = $(id);
    if (!b) return;
    if (!pickOk){ b.style.display = "none"; return; }
    b.onclick = function(){ try { window.chrome.webview.postMessage("board"); } catch(e){} };
  });

  // 监听 window：手机遥控（RemoteControlHub）是把方向键派发到 window 上的
  window.addEventListener("keydown", function(e){
    if (e.target && (/INPUT|TEXTAREA/.test(e.target.tagName) || e.target.isContentEditable)) return;
    // 带 Ctrl / ⌘ / Alt 的组合键是编辑器快捷键（Ctrl+A 全选 / Ctrl+C 复制 / Ctrl+V 粘贴…），不要触发播放器快捷操作
    if (e.ctrlKey || e.metaKey || e.altKey) return;
    // 图片全屏层开着：Esc 先关它（优先于其它面板）
    if (e.key === "Escape" && window.__novaImgFullClose && $("imgFull") && $("imgFull").classList.contains("open")){
      e.preventDefault(); window.__novaImgFullClose(); return;
    }
    // 小结页开着：只响应 Esc 关闭，翻页键留给小结自己滚动
    if (document.body.classList.contains("sum-on")){
      if (e.key === "Escape"){ e.preventDefault(); closeSummary(); }
      return;
    }
    if (e.key === "Escape" && document.body.classList.contains("proj")){ toggleProj(); return; }
    if (e.key === "Escape" && document.body.classList.contains("cmp-on")){ closeCompare(); return; }
    if (e.key === "Escape" && document.body.classList.contains("board-full")){ $("inkFull").click(); return; }
    if (e.key === "ArrowLeft" || e.key === "PageUp") prev();
    else if (e.key === "ArrowRight" || e.key === " " || e.key === "PageDown"){ e.preventDefault(); next(); }
    else if (e.key === "Home") go(0, true);
    else if (e.key === "End") go(flat.length - 1, true);
    else if (e.key === "a" || e.key === "A"){ advanceReveal(); }
    else if (e.key === "+" || e.key === "="){ bumpScale(1); }
    else if (e.key === "-" || e.key === "_"){ bumpScale(-1); }
    else if (e.key === "v" || e.key === "V"){ nextLayout(); }
    else if (e.key === "t" || e.key === "T"){ toggleTheme(); }
    else if (e.key === "r" || e.key === "R"){ $("stepsMode").click(); }
    else if (e.key === "k" || e.key === "K"){ $("waitBtn").click(); }
    else if (e.key === "p" || e.key === "P"){ toggleProj(); }
    // F = 投屏开关：全屏 + 收起教师层一起进出（灵犀建议书 §8）；P 仍可单独切投屏
    else if (e.key === "f" || e.key === "F"){ toggleProj(); toggleFullscreen(); }
    else if (e.key === "b" || e.key === "B"){ toggleInk(); }
    else if (e.key === "Escape"){ try { window.chrome.webview.postMessage("exit"); } catch(err){} }
  });

  // 单指左右滑不再翻页：板书手写 / 拖动时容易误触（老师反馈）。
  // 翻页请用底部按钮、方向键或 PageUp / PageDown。

  // ── 离屏渲染 / 版面量测钩子（Agent 的 deck.render / aid.render_matrix 用） ──
  // ExecuteScriptAsync 不等 Promise：goto 只负责发起，完成后置 done() = true 由宿主轮询。
  window.__novaRender = (function(){
    let seq = 0, doneFlag = true;
    function raf2(fn){ requestAnimationFrame(function(){ requestAnimationFrame(fn); }); }
    function label(el){
      if (!el) return "";
      const tag = String(el.tagName || "").toLowerCase();
      const id = el.id ? "#" + el.id : "";
      let cls = "";
      if (el.className && typeof el.className === "string"){
        cls = el.className.split(/\s+/).filter(function(c){
          return c && !/^(in|rv|on|open|hot|ok|flash|lit|pulse|ref|now|done)$/.test(c);
        }).slice(0, 3).join(".");
      }
      const txt = String(el.textContent || "").replace(/\s+/g, " ").trim().slice(0, 24);
      return tag + id + (cls ? "." + cls : "") + (txt ? "「" + txt + "」" : "");
    }
    function isVisible(el){
      if (!el || !el.getBoundingClientRect) return false;
      const cs = getComputedStyle(el);
      if (cs.display === "none" || cs.visibility === "hidden" || Number(cs.opacity) === 0) return false;
      const r = el.getBoundingClientRect();
      return r.width > 0.5 && r.height > 0.5;
    }
    function gotoPage(idx){
      if (!(idx >= 0 && idx < flat.length)) return false;
      const my = ++seq;
      doneFlag = false;
      const s = flat[idx] && flat[idx].s;
      try {
        // 终态：揭示全部展开、时间线推到最后一拍
        if (s && isV3(s)) revealDone[idx] = gateCount(s);
        if (s && (s.stepCount | 0) > 0) stepAt[idx] = s.stepCount | 0;
        go(idx, true);
      } catch(e){}
      const markDone = function(){
        if (seq !== my) return;
        // fitStage 内部有 30ms 延时；再等一拍，保证滚动条判定稳定
        raf2(function(){ setTimeout(function(){ if (seq === my) doneFlag = true; }, 80); });
      };
      const finish = function(){
        if (seq !== my) return;
        // 等图片解码 / 包间 iframe 载入（最多约 1.3 秒），避免截到半张图
        try {
          const waits = [];
          const imgs = document.querySelectorAll("#body img, #title img");
          Array.prototype.forEach.call(imgs, function(im){
            if (!im.complete) waits.push(new Promise(function(res){
              im.addEventListener("load", res, { once: true });
              im.addEventListener("error", res, { once: true });
              setTimeout(res, 1200);
            }));
            if (im.decode) waits.push(im.decode().catch(function(){}));
          });
          const frames = document.querySelectorAll(".embedbox iframe");
          if (frames.length){
            waits.push(new Promise(function(res){ setTimeout(res, 300); }));
          }
          if (waits.length){
            Promise.race([Promise.all(waits), new Promise(function(res){ setTimeout(res, 1300); })]).then(markDone);
            return;
          }
        } catch(e){}
        markDone();
      };
      try {
        if (window.MathJax && MathJax.startup && MathJax.startup.promise && MathJax.typesetPromise){
          const guard = setTimeout(finish, 3000);
          MathJax.startup.promise
            .then(function(){ return MathJax.typesetPromise([document.getElementById("body")]); })
            .then(function(){ clearTimeout(guard); raf2(function(){ setTimeout(finish, 120); }); })
            .catch(function(){ clearTimeout(guard); finish(); });
        } else {
          setTimeout(finish, 160);
        }
      } catch(e){ finish(); }
      return true;
    }
    function measure(){
      const stage = document.getElementById("stage");
      const wrap = document.getElementById("pagewrap");
      const body = document.getElementById("body");
      const out = {
        ok: false, pageTitle: "", pageNo: 0,
        overflowX: 0, overflowY: 0,
        clipped: [], overlap: [], outOfView: [],
        fontMinPx: 0, zoom: 1
      };
      if (!stage || !wrap || !body) return out;
      out.ok = true;
      const z = parseFloat(wrap.style.zoom) || 1;
      out.zoom = Math.round(z * 100) / 100;
      out.pageNo = i + 1;
      const cur = (typeof i === "number" && flat[i]) ? flat[i] : null;
      out.pageTitle = cur && cur.s ? (cur.s.title || "") : "";
      out.overflowX = Math.max(0, Math.round(stage.scrollWidth - stage.clientWidth));
      out.overflowY = Math.max(0, Math.round(stage.scrollHeight - stage.clientHeight));
      const sr = stage.getBoundingClientRect();
      const tol = 2;
      const isCanvas = body.classList.contains("body-canvas") ||
        String((cur && cur.s && cur.s.layoutMode) || "").toLowerCase() === "canvas";

      // 内容候选：正文流的直接子项 + 标题区 + 分栏内子项
      const elSet = [];
      const push = function(el){
        if (!el || el.nodeType !== 1 || !el.classList) return;
        if (el.classList.contains("freelayer") || el.classList.contains("hint2") || el.classList.contains("task")) return;
        if (el.closest && el.closest(".freelayer")) return;
        if (!isVisible(el)) return;
        if (elSet.indexOf(el) < 0) elSet.push(el);
      };
      Array.prototype.forEach.call(body.children, push);
      ["kick", "title"].forEach(function(id){ push(document.getElementById(id)); });
      Array.prototype.forEach.call(document.querySelectorAll(".q-grid > *, .pgL > *, .pgR > *"), push);

      // 1) 超出 stage 可见区域
      elSet.forEach(function(el){
        if (out.outOfView.length >= 12) return;
        const r = el.getBoundingClientRect();
        const overPx = Math.max(
          Math.round(sr.left - r.left), Math.round(r.right - sr.right),
          Math.round(sr.top - r.top), Math.round(r.bottom - sr.bottom));
        if (overPx > tol){
          out.outOfView.push({ el: label(el), px: overPx });
        }
      });

      // 2) 裁切：overflow hidden/clip 且内容比盒子大
      const seenClip = [];
      const clipCands = [body].concat(Array.prototype.slice.call(body.querySelectorAll("*")));
      clipCands.forEach(function(el){
        if (out.clipped.length >= 12) return;
        if (!el || !el.getBoundingClientRect || !el.classList) return;
        if (el.classList.contains("freelayer") || el.classList.contains("hint2")) return;
        if (!isVisible(el)) return;
        const txt = String(el.textContent || "").trim();
        if (txt.length < 2) return;
        const cs = getComputedStyle(el);
        const hideX = (cs.overflowX === "hidden" || cs.overflowX === "clip");
        const hideY = (cs.overflowY === "hidden" || cs.overflowY === "clip");
        if (!hideX && !hideY) return;
        const dw = hideX ? (el.scrollWidth - el.clientWidth) : 0;
        const dh = hideY ? (el.scrollHeight - el.clientHeight) : 0;
        if (dw <= 3 && dh <= 3) return;
        const key = label(el);
        if (seenClip.indexOf(key) >= 0) return;
        seenClip.push(key);
        out.clipped.push({ el: key, overflowX: Math.max(0, Math.round(dw)), overflowY: Math.max(0, Math.round(dh)) });
      });

      // 3) 重叠（非自由画布页）：正文流同级项两两相交超过较小面积 25%
      if (!isCanvas){
        const rects = elSet.map(function(el){ return { el: el, r: el.getBoundingClientRect() }; });
        for (let a = 0; a < rects.length && out.overlap.length < 10; a++){
          for (let b = a + 1; b < rects.length && out.overlap.length < 10; b++){
            const A = rects[a], B = rects[b];
            if (A.el.contains(B.el) || B.el.contains(A.el)) continue;
            const ix = Math.min(A.r.right, B.r.right) - Math.max(A.r.left, B.r.left);
            const iy = Math.min(A.r.bottom, B.r.bottom) - Math.max(A.r.top, B.r.top);
            if (ix <= 2 || iy <= 2) continue;
            const inter = ix * iy;
            const small = Math.min(A.r.width * A.r.height, B.r.width * B.r.height);
            if (small <= 0) continue;
            const ratio = inter / small;
            if (ratio >= 0.25){
              out.overlap.push({
                a: label(A.el), b: label(B.el), ratio: Math.round(ratio * 100) / 100
              });
            }
          }
        }
      }

      // 4) 最小字号（按视觉像素 = 计算字号 × pagewrap zoom），只看正文内容承载文字的节点
      // （#kick 是枚举手/环节标签，属于教师层小字，不计入内容最小字号）
      let minFs = Infinity, minWho = "";
      const fsCands = [document.getElementById("title")]
        .concat(Array.prototype.slice.call(body.querySelectorAll("*")));
      fsCands.forEach(function(el){
        if (!el || !el.getBoundingClientRect) return;
        if (!isVisible(el)) return;
        let hasText = false;
        for (let n = el.firstChild; n; n = n.nextSibling){
          if (n.nodeType === 3 && String(n.nodeValue || "").trim().length > 0){ hasText = true; break; }
        }
        if (!hasText) return;
        const fs = parseFloat(getComputedStyle(el).fontSize) || 0;
        const eff = fs * z;
        if (eff > 0 && eff < minFs){ minFs = eff; minWho = label(el); }
      });
      out.fontMinPx = isFinite(minFs) ? Math.round(minFs * 10) / 10 : 0;
      if (minWho) out.fontMinEl = minWho;
      return out;
    }
    return {
      ready: function(){ return true; },
      count: function(){ return flat.length; },
      titles: function(){ return flat.map(function(x){ return (x.s && x.s.title) || ""; }); },
      goto: gotoPage,
      done: function(){ return !!doneFlag; },
      measure: measure,
      setProj: function(on){ try { prefs.proj = !!on; applyPrefs(); } catch(e){} }
    };
  })();

