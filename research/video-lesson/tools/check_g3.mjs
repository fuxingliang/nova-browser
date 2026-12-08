// Research-only smoke test for G3 lessons (layout / audio sync / offline / console).
// Usage: node research/video-lesson/tools/check_g3.mjs harmony
import { createRequire } from "node:module";
const require = createRequire("G:/hyperframe/package.json");
const puppeteer = require("puppeteer-core");

const CHROME =
  "C:/Users/fuxingliang/.cache/puppeteer/chrome/win64-131.0.6778.204/chrome-win64/chrome.exe";
const id = process.argv[2] || "harmony";
const URL = `file:///G:/Nova/research/video-lesson/out/g3-${id}.html`;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const browser = await puppeteer.launch({
  executablePath: CHROME,
  headless: "new",
  args: ["--no-sandbox", "--autoplay-policy=no-user-gesture-required", "--mute-audio"],
});
const page = await browser.newPage();
await page.setViewport({ width: 1920, height: 1080, deviceScaleFactor: 1 });

const errors = [];
page.on("console", (msg) => {
  if (msg.type() === "error") errors.push(msg.text());
});
page.on("pageerror", (err) => errors.push(String(err)));

await page.goto(URL + "?t=5&still=1", { waitUntil: "load" });
await sleep(1800);

const initial = await page.evaluate(() => {
  const d = window.__NOVA_DEBUG__();
  return {
    mjx: document.querySelectorAll("mjx-container").length,
    rows: document.querySelectorAll(".board .row").length,
    figures: document.querySelectorAll(".figure .fig-el").length,
    audio: d.audio.length,
    duration: d.duration,
    overlay: !document.getElementById("overlay").classList.contains("hidden"),
  };
});

const duration = initial.duration;
const samples = [
  ...Array.from({ length: 20 }, (_, i) => Math.round((duration * (i + 0.5)) / 20)),
  Math.max(1, Math.round(duration - 2)),
];
const states = [];
for (const t of samples) {
  await page.evaluate((x) => window.__NOVA_DEBUG__.seek(x), t);
  await sleep(240);
  states.push(
    await page.evaluate(() => {
      const rows = [...document.querySelectorAll(".board .row.on")];
      const capEl = document.getElementById("caption");
      const cap = capEl.getBoundingClientRect();
      const rawCaption = [...capEl.childNodes]
        .filter((n) => n.nodeType === 3)
        .map((n) => n.textContent)
        .join("");
      const boardBottom = rows.length
        ? Math.max(...rows.map((r) => r.getBoundingClientRect().bottom))
        : 0;
      return {
        t: window.__NOVA_DEBUG__().t,
        rows: rows.length,
        overlap: boardBottom > cap.top + 2,
        rawLatex: /\\\(|\\\[/.test(rawCaption),
        fig: document.querySelectorAll(".figure .fig-el.on").length,
        think: document.getElementById("think").classList.contains("on"),
        caption: document.getElementById("caption").textContent.slice(0, 24),
      };
    })
  );
}

await page.screenshot({ path: `G:/Nova/research/video-lesson/out/g3-${id}-t${samples[10]}.png` });

// Audio sync: every track must be playing in its own time window.
const lesson = await page.evaluate(() => window.__NOVA_DEBUG__.lesson());
await page.goto(URL, { waitUntil: "load" });
await sleep(900);
await page.click("#startBtn");
await sleep(700);
const audioChecks = [];
for (const track of lesson.audioTracks) {
  const t = track.start + track.duration / 2;
  await page.evaluate((x) => window.__NOVA_DEBUG__.seek(x), t);
  await sleep(700);
  audioChecks.push(
    await page.evaluate((trackId, expected) => {
      const d = window.__NOVA_DEBUG__();
      const active = d.audio.filter((a) => !a.paused);
      const mine = d.audio.find((a) => a.id === trackId);
      return {
        id: trackId,
        active: active.map((a) => a.id),
        playing: mine ? !mine.paused : false,
        drift: mine ? Math.abs(mine.currentTime - expected) : null,
      };
    }, track.id, track.duration / 2)
  );
}

// Offline reload at a middle frame.
await page.setOfflineMode(true);
await page.goto(URL + `?t=${Math.round(duration / 2)}&still=1`, { waitUntil: "load" });
await sleep(900);
const offline = await page.evaluate(() => ({
  mjx: document.querySelectorAll("mjx-container").length,
  rows: document.querySelectorAll(".board .row.on").length,
  caption: document.getElementById("caption").textContent.length,
}));

await page.screenshot({ path: `G:/Nova/research/video-lesson/out/g3-${id}-mid.png` });

const overlapCount = states.filter((s) => s.overlap).length;
const rawLatexCount = states.filter((s) => s.rawLatex).length;
const syncBad = audioChecks.filter(
  (a) => !a.playing || a.active.length !== 1 || a.active[0] !== a.id || a.drift > 0.9
);

const summary = {
  id,
  initial,
  layout: { samples: states.length, overlaps: overlapCount, rawLatex: rawLatexCount, bad: states.filter((s) => s.overlap || s.rawLatex) },
  audio: { tracks: audioChecks.length, failed: syncBad },
  offline,
  errors,
  pass:
    errors.length === 0 &&
    overlapCount === 0 &&
    rawLatexCount === 0 &&
    syncBad.length === 0 &&
    offline.mjx > 0 &&
    initial.mjx > 0 &&
    initial.audio === lesson.audioTracks.length,
};
console.log(JSON.stringify(summary, null, 2));
await browser.close();
process.exit(summary.pass ? 0 : 1);
