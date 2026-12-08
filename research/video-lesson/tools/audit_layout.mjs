// 成片抽检：按时间轴采样，检查图形 / 旁批 / 字幕条 / 板书之间是否互相遮挡。
// 用法：
//   node research/video-lesson/tools/audit_layout.mjs                # 抽检 out/g5-*.html
//   node research/video-lesson/tools/audit_layout.mjs --shots         # 有问题时同时存截图
//   node research/video-lesson/tools/audit_layout.mjs --only d08,d13  # 只查指定题
// Research only.
import { createRequire } from "node:module";
import { readdirSync, mkdirSync } from "node:fs";
const require = createRequire("G:/hyperframe/package.json");
const puppeteer = require("puppeteer-core");

const CHROME =
  "C:/Users/fuxingliang/.cache/puppeteer/chrome/win64-131.0.6778.204/chrome-win64/chrome.exe";
const OUT = "G:/Nova/research/video-lesson/out";
const SHOT_DIR = "G:/Nova/research/video-lesson/out/audit";
const argv = process.argv.slice(2);
const wantShots = argv.includes("--shots");
const onlyArg = argv.find((a) => a.startsWith("--only"));
const only = onlyArg
  ? new Set((onlyArg.split("=")[1] || argv[argv.indexOf(onlyArg) + 1] || "").split(",").filter(Boolean))
  : null;

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const files = readdirSync(OUT)
  .filter((f) => /^g5-d\d\d-.*\.html$/.test(f))
  .filter((f) => !only || only.has(f.replace(/^g5-/, "").replace(/\.html$/, "")))
  .sort();
if (!files.length) {
  console.error("没有可抽检的成片（out/g5-*.html）");
  process.exit(2);
}
if (wantShots) mkdirSync(SHOT_DIR, { recursive: true });

const browser = await puppeteer.launch({
  executablePath: CHROME,
  headless: "new",
  args: ["--no-sandbox", "--autoplay-policy=no-user-gesture-required", "--mute-audio"],
});
const page = await browser.newPage();
await page.setViewport({ width: 1920, height: 1080, deviceScaleFactor: 1 });
const errors = [];
page.on("pageerror", (e) => errors.push(String(e)));

const rows = [];
for (const file of files) {
  const id = file.replace(/^g5-/, "").replace(/\.html$/, "");
  errors.length = 0;
  await page.goto(`file:///${OUT}/${file}`, { waitUntil: "load" });
  await sleep(900);
  await page.click("#startBtn");
  await sleep(300);
  // 定帧采样：播放中采样会溜走半秒，公式也可能还在排版队列里
  await page.evaluate(() => window.__NOVA_DEBUG__.pause());
  const duration = await page.evaluate(() => window.__NOVA_DEBUG__().duration);
  const stamps = [0.18, 0.32, 0.46, 0.58, 0.7, 0.82, 0.94].map((f) => Math.round(duration * f));
  const issues = [];
  let worst = null;

  for (const t of stamps) {
    await page.evaluate((x) => window.__NOVA_DEBUG__.seek(x), t);
    await sleep(400);
    const state = await page.evaluate(() => {
      const box = (n) => {
        const r = n.getBoundingClientRect();
        return { l: r.left, t: r.top, r: r.right, b: r.bottom, w: r.width, h: r.height };
      };
      const fig = document.querySelector(".figure svg");
      const figBox = fig ? box(fig) : null;
      const els = [...document.querySelectorAll(".figure .fig-el.on")].map(box);
      const draw = els.length
        ? {
            l: Math.min(...els.map((b) => b.l)),
            t: Math.min(...els.map((b) => b.t)),
            r: Math.max(...els.map((b) => b.r)),
            b: Math.max(...els.map((b) => b.b)),
          }
        : null;
      const notes = [...document.querySelectorAll(".fig-note.on")].map((n) => ({
        text: n.textContent.trim(),
        ...box(n),
      }));
      const noteBand = document.querySelector(".fig-notes");
      const capEl = document.getElementById("caption");
      const capText = capEl.textContent.trim();
      const cap = capEl.classList.contains("on") && capText ? box(capEl) : null;
      const titles = [...document.querySelectorAll(".board .region-title")].map((n) => ({
        text: n.textContent.trim(),
        ...box(n),
      }));
      const rows = [...document.querySelectorAll(".board .row.on")].map((n) => {
        const clip = n.closest(".region-body");
        const boardEl = n.closest(".board");
        const clipBox = clip ? clip.getBoundingClientRect() : null;
        const boardBox = boardEl ? boardEl.getBoundingClientRect() : null;
        const raw = box(n);
        return {
          text: n.textContent.trim().slice(0, 18),
          // 被裁剪层挡住的部分不算可见
          t: clipBox ? Math.max(raw.t, clipBox.top) : raw.t,
          b: boardBox ? Math.min(raw.b, boardBox.bottom) : raw.b,
          l: raw.l,
          r: raw.r,
          w: raw.w,
          h: raw.h,
        };
      });
      const problem = document.getElementById("problemText");
      const think = document.getElementById("think");
      const topEl = document.querySelector(".top");
      const boardEl = document.getElementById("board");
      // 页眉（题干 + 条件）真实下边界：MathJax 分数会把行盒撑高，按渲染后的盒子量
      let headBottom = 0;
      for (const n of [topEl, ...topEl.querySelectorAll("*")]) {
        const r = n.getBoundingClientRect();
        if (r.height > 0) headBottom = Math.max(headBottom, r.bottom);
      }
      const latex = (() => {
        const texts = [
          problem.textContent,
          capEl.textContent,
          ...notes.map((n) => n.text),
          ...rows.map((r) => r.text),
          // 设问卡同样会直接上屏，公式没排出来也是裸 LaTeX
          ...(think && think.classList.contains("on")
            ? [...think.querySelectorAll(".think-label, .think-hint, .think-answer")].map((n) => n.textContent)
            : []),
        ];
        return texts.filter((x) => /\\\(|\\\[/.test(x)).length;
      })();
      return {
        t: window.__NOVA_DEBUG__().t,
        figBox,
        draw,
        notes,
        noteBand: noteBand ? box(noteBand) : null,
        cap,
        capText,
        titles,
        rows,
        problem: problem ? box(problem) : null,
        latex,
        headBottom,
        boardTop: boardEl ? box(boardEl).t : null,
        boardDim: boardEl ? boardEl.classList.contains("ask-dim") || boardEl.classList.contains("quiz-dim") : false,
        think: think && think.classList.contains("on") ? box(think) : null,
      };
    });

    const hit = [];
    const ov = (a, b, tol = 2) => a && b && a.t < b.b - tol && b.t < a.b - tol && a.l < b.r - tol && b.l < a.r - tol;

    // 1. 图形超出 svg 视口（会压到题干或旁批）
    if (state.figBox && state.draw) {
      const overTop = state.figBox.t - state.draw.t;
      const overBottom = state.draw.b - state.figBox.b;
      if (overTop > 4) hit.push(`图形上溢 ${Math.round(overTop)}px`);
      if (overBottom > 4) hit.push(`图形下溢 ${Math.round(overBottom)}px`);
    }
    // 2. 旁批：数量 / 与图形 / 与字幕重叠
    if (state.notes.length > 5) hit.push(`旁批 ${state.notes.length} 条`);
    if (state.draw) {
      state.notes.forEach((n) => {
        if (ov(n, state.draw, 4)) hit.push(`旁批压图「${n.text.slice(0, 8)}」`);
      });
    }
    const bandW = state.noteBand ? state.noteBand.w : 0;
    const chipsW = state.notes.reduce((s, n) => s + n.w, 0) + Math.max(0, state.notes.length - 1) * 8;
    if (bandW && chipsW > bandW + 2) hit.push(`旁批横向溢出 ${Math.round(chipsW - bandW)}px`);
    if (state.cap) {
      state.notes.forEach((n) => {
        if (ov(n, state.cap, 2)) hit.push("旁批压字幕");
      });
    }
    // 3. 板书：行压分区标题 / 行压字幕
    state.rows.forEach((r) => {
      state.titles.forEach((tt) => {
        if (ov(r, tt, 1)) hit.push(`板书压标题「${tt.text.slice(0, 6)}」`);
      });
      if (state.cap && r.b > state.cap.t + 2) hit.push("板书压字幕");
    });
    // 4. 题干压图形
    if (state.problem && state.draw && state.problem.b > state.draw.t + 2) hit.push("题干压图形");
    // 5. 原始 LaTeX 漏出
    if (state.latex) hit.push(`原始 LaTeX ×${state.latex}`);
    // 6. 页眉压板书 / 压图形（题干长、MathJax 分数撑高行盒时最容易发生）
    if (state.boardTop != null && state.boardTop < state.headBottom - 2) {
      hit.push(`页眉压板书 ${Math.round(state.headBottom - state.boardTop)}px`);
    }
    if (state.figBox && state.figBox.w > 0 && state.figBox.t < state.headBottom - 2) {
      hit.push(`页眉压图形 ${Math.round(state.headBottom - state.figBox.t)}px`);
    }
    // 7. 设问卡压在板书上（板书已经退成背景时不算）
    if (state.think && !state.boardDim) {
      state.rows.forEach((r) => { if (ov(state.think, r, 2)) hit.push("设问卡压板书"); });
    }

    if (hit.length) {
      const uniq = [...new Set(hit)];
      issues.push({ t: state.t, hit: uniq });
      if (!worst || uniq.length > worst.hit.length) worst = { t: state.t, hit: uniq };
      if (wantShots) {
        await page.screenshot({ path: `${SHOT_DIR}/${id}-t${state.t}.png` });
      }
    }
  }

  rows.push({ id, duration, samples: stamps.length, issues, errors: [...errors] });
  const bad = issues.length || errors.length;
  console.log(
    `${bad ? "✗" : "✓"} ${id.padEnd(26)} ${String(Math.round(duration)).padStart(4)}s  ` +
      (bad
        ? `${issues.length} 帧有问题：${worst ? worst.hit.join("；") : errors[0]}`
        : "布局正常")
  );
}

const badLessons = rows.filter((r) => r.issues.length || r.errors.length);
console.log(`\n抽检 ${rows.length} 道，问题 ${badLessons.length} 道`);
console.log(JSON.stringify(badLessons, null, 1));
await browser.close();
process.exit(badLessons.length ? 1 : 0);
