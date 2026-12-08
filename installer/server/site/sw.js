/* Nova 手机端 Service Worker
 *
 * 目标只有两个：
 * 1. 让安卓/鸿蒙浏览器认定“可安装”，并给出桌面图标；
 * 2. 网络不稳时打开 App 仍能看到壳（接口永远走网络，绝不缓存账号数据）。
 *
 * 更新页面后把 CACHE 版本号 +1 即可让旧壳失效。
 */
"use strict";
var CACHE = "nova-app-v16";
var SHELL = [
  "/manifest.webmanifest",
  "/img/app/icon-192.png",
  "/img/app/icon-512.png",
  "/img/app/apple-touch-icon.png"
];

self.addEventListener("install", function (e) {
  e.waitUntil(
    caches.open(CACHE).then(function (c) { return c.addAll(SHELL); })
      .then(function () { return self.skipWaiting(); })
  );
});

self.addEventListener("activate", function (e) {
  e.waitUntil(
    caches.keys().then(function (keys) {
      return Promise.all(keys.filter(function (k) { return k !== CACHE; })
        .map(function (k) { return caches.delete(k); }));
    }).then(function () { return self.clients.claim(); })
  );
});

self.addEventListener("fetch", function (e) {
  var req = e.request;
  if (req.method !== "GET") return;
  var u = new URL(req.url);
  if (u.origin !== self.location.origin) return;
  if (u.pathname.indexOf("/api/") === 0) return;   // 接口永远走网络

  if (req.mode === "navigate") {
    // 只接管老师端 /m/。家长端 /p/、官网 /、老师自助 /t/ 一律不拦，
    // 否则同一域名下会互相“打架”：家长页可能被老师的壳接管、离线兜底也串页。
    if (u.pathname.indexOf("/m/") !== 0) return;
    e.respondWith(fetch(req).catch(function () {
      return new Response(
        "<!doctype html><meta charset=\"utf-8\">" +
        "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
        "<div style=\"padding:40px 22px;font:16px/1.8 -apple-system,BlinkMacSystemFont,'PingFang SC',sans-serif;color:#18202f;background:#f2f4f8\">" +
        "网络好像断了，请检查网络后刷新重试。</div>",
        { status: 200, headers: { "Content-Type": "text/html; charset=utf-8" } });
    }));
    return;
  }

  e.respondWith(caches.match(req).then(function (hit) {
    if (hit) return hit;
    return fetch(req).then(function (res) {
      if (res && res.ok && (u.pathname.indexOf("/img/app/") === 0 || u.pathname === "/manifest.webmanifest")) {
        var copy = res.clone();
        caches.open(CACHE).then(function (c) { c.put(req, copy); });
      }
      return res;
    });
  }));
});
