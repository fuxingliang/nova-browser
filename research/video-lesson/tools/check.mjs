// Research-only smoke test for the G1 lesson player.
import { createRequire } from "node:module";
const require = createRequire("G:/hyperframe/package.json");
const puppeteer = require("puppeteer-core");

const CHROME =
  "C:/Users/fuxingliang/.cache/puppeteer/chrome/win64-131.0.6778.204/chrome-win64/chrome.exe";
const URL =
  "file:///G:/Nova/research/video-lesson/out/zh25-g1.html";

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

await page.goto(URL, { waitUntil: "load" });
await sleep(1500);

const initial = await page.evaluate(() => ({
  mjx: document.querySelectorAll("mjx-container").length,
  rows: document.querySelectorAll(".board .row").length,
  audio: window.__NOVA_DEBUG__().audio.length,
  overlay: !document.getElementById("overlay").classList.contains("hidden"),
  scrollW: document.documentElement.scrollWidth,
  innerW: window.innerWidth,
}));

await page.click("#startBtn");
await sleep(3200);

const afterPlay = await page.evaluate(() => {
  const dbg = window.__NOVA_DEBUG__();
  return {
    playing: document.getElementById("btnPlay").textContent,
    caption: document.getElementById("caption").textContent,
    onCount: document.querySelectorAll("[data-at].on").length,
    t: dbg.t,
    audios: dbg.audio,
  };
});

// Seek into the second audio track and verify sync.
await page.evaluate(() => window.__NOVA_DEBUG__.seek(30));
await sleep(900);
const at30 = await page.evaluate(() => window.__NOVA_DEBUG__());

// Seek into the corrected clip and verify the third track.
await page.evaluate(() => window.__NOVA_DEBUG__.seek(50.5));
await sleep(900);
const at50 = await page.evaluate(() => window.__NOVA_DEBUG__());

// Keyboard: next step several times, then check state at the end.
for (let i = 0; i < 8; i++) {
  await page.keyboard.press("ArrowRight");
  await sleep(150);
}
const afterSteps = await page.evaluate(() => ({
  time: document.getElementById("time").textContent,
  rowsOn: document.querySelectorAll(".board .row.on").length,
  figOn: document.querySelectorAll(".figure .fig-el.on").length,
  caption: document.getElementById("caption").textContent,
}));

// Layout overlap check at t=52.
await page.goto(URL + "?t=52&still=1", { waitUntil: "load" });
await sleep(1200);
const layout = await page.evaluate(() => {
  const cap = document.getElementById("caption").getBoundingClientRect();
  const foot = document.querySelector(".footer").getBoundingClientRect();
  const board = document.getElementById("board").getBoundingClientRect();
  const figure = document.querySelector(".figure").getBoundingClientRect();
  return {
    caption: { top: Math.round(cap.top), bottom: Math.round(cap.bottom), h: Math.round(cap.height) },
    footer: { top: Math.round(foot.top), bottom: Math.round(foot.bottom), h: Math.round(foot.height) },
    overlap: cap.bottom > foot.top,
    board: { left: Math.round(board.left), right: Math.round(board.right) },
    figure: { left: Math.round(figure.left), right: Math.round(figure.right) },
    rowsOn: document.querySelectorAll(".board .row.on").length,
  };
});

// Offline check: everything must be embedded (no CDN / no network).
await page.setOfflineMode(true);
await page.goto(URL + "?t=52&still=1", { waitUntil: "load" });
await sleep(900);
const offline = await page.evaluate(() => ({
  mjx: document.querySelectorAll("mjx-container").length,
  rowsOn: document.querySelectorAll(".board .row.on").length,
  audio: window.__NOVA_DEBUG__().audio.length,
  caption: document.getElementById("caption").textContent,
}));

console.log(JSON.stringify({ initial, afterPlay, at30, at50, afterSteps, layout, offline, errors }, null, 2));
await browser.close();
