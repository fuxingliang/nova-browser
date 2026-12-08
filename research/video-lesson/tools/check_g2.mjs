// Research-only smoke test for the G2 full lesson.
import { createRequire } from "node:module";
const require = createRequire("G:/hyperframe/package.json");
const puppeteer = require("puppeteer-core");

const CHROME =
  "C:/Users/fuxingliang/.cache/puppeteer/chrome/win64-131.0.6778.204/chrome-win64/chrome.exe";
const URL = "file:///G:/Nova/research/video-lesson/out/zh25-g2.html";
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

const initial = await page.evaluate(() => ({
  mjx: document.querySelectorAll("mjx-container").length,
  rows: document.querySelectorAll(".board .row").length,
  audio: window.__NOVA_DEBUG__().audio.length,
  duration: window.__NOVA_DEBUG__().audio.reduce((m, a) => Math.max(m, a.duration || 0), 0),
  overlay: !document.getElementById("overlay").classList.contains("hidden"),
}));

const samples = [5, 20, 30, 50, 70, 100, 120, 140, 180, 200, 215, 240, 275, 300, 320, 330, 350, 352];
const states = [];
for (const t of samples) {
  await page.evaluate((x) => window.__NOVA_DEBUG__.seek(x), t);
  await sleep(260);
  const state = await page.evaluate(() => {
    const rows = [...document.querySelectorAll(".board .row.on")];
    const cap = document.getElementById("caption").getBoundingClientRect();
    const boardBottom = rows.length
      ? Math.max(...rows.map((r) => r.getBoundingClientRect().bottom))
      : 0;
    return {
      t: window.__NOVA_DEBUG__().t,
      rows: rows.length,
      boardBottom: Math.round(boardBottom),
      captionTop: Math.round(cap.top),
      overlap: boardBottom > cap.top + 2,
      fig: document.querySelectorAll(".figure .fig-el.on").length,
      callout: document.querySelectorAll(".callout.on").length,
      think: document.getElementById("think").classList.contains("on"),
      caption: document.getElementById("caption").textContent,
    };
  });
  states.push(state);
}

// Audio sync across the lesson while playing.
await page.goto(URL, { waitUntil: "load" });
await sleep(900);
await page.click("#startBtn");
await sleep(800);
const audioChecks = [];
for (const t of [30, 70, 140, 215, 275, 330, 350]) {
  await page.evaluate((x) => window.__NOVA_DEBUG__.seek(x), t);
  await sleep(800);
  audioChecks.push(await page.evaluate(() => {
    const d = window.__NOVA_DEBUG__();
    return { t: d.t, tracks: d.audio.filter((a) => !a.paused) };
  }));
}

// Offline check.
await page.setOfflineMode(true);
await page.goto(URL + "?t=350&still=1", { waitUntil: "load" });
await sleep(900);
const offline = await page.evaluate(() => ({
  mjx: document.querySelectorAll("mjx-container").length,
  rows: document.querySelectorAll(".board .row.on").length,
  caption: document.getElementById("caption").textContent,
}));

console.log(JSON.stringify({ initial, states, audioChecks, offline, errors }, null, 2));
await browser.close();
