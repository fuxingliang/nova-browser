/* journey 插件验收测试（Trae 交版契约 §六 18-23 条） */

const fs = require("fs");

const path = require("path");



let pass = 0, fail = 0;

const ok = (c, m) => { c ? (pass++, console.log("  ✅ " + m)) : (fail++, console.log("  ❌ " + m)); };



const src = fs.readFileSync(path.join(__dirname, "journey.js"), "utf8");

global.window = { console };

eval(src);

const J = global.window.NovaRenderers && global.window.NovaRenderers.journey;



console.log("【0】注册与导出");

ok(!!J, "window.NovaRenderers.journey 已注册");

["name","version","protocol","css","render","beats","text","estimateHeight","animate","defaults"].forEach(k =>

  ok(k in J, "导出成员 " + k));

ok(J.protocol === "renderers/v2", "协议 = renderers/v2");

ok(J.version === "2.1.1", "版本 = 2.1.1");



console.log("\n【1】纯函数 / 禁用 API");

// 先剥掉注释，避免「注释里提到 API 名」误报

const code = src.replace(/\/\*[\s\S]*?\*\//g, "").replace(/^\s*\/\/.*$/gm, "");

["Math.random", "Date.now", "fetch(", "XMLHttpRequest", "WebSocket", "import(", "onclick="].forEach(api =>

  ok(code.indexOf(api) < 0, "代码（剥注释后）不含 " + api));



console.log("\n【2】render 基本");

const d = J.defaults();

const h1 = J.render(d, { uid: "t1" });

const h2 = J.render(d, { uid: "t1" });

ok(typeof h1 === "string" && h1.length > 500, "render 返回字符串 (" + h1.length + " 字符)");

ok(h1 === h2, "同一输入两次渲染完全一致");

ok(h1.includes('data-pi="'), "含 data-pi（点名）");

ok(h1.includes('data-si="'), "含 data-si（跨段）");

ok(h1.includes('data-bi="'), "含 data-bi（色带）");

ok(h1.includes('data-ei="'), "含 data-ei（式子行号）");

ok(h1.includes('data-bi="1"') && h1.includes('data-bi="2"'), "含 data-bi（原始 bands 下标，1 基）");

ok(/data-ei="\d+"[^>]*data-bi="\d+"/.test(h1), "data-ei 与 data-bi 同时在同一元素上");

ok(h1.includes('data-pbeat="1"'), "含 data-pbeat（逐拍）");

ok(h1.includes("t1-ar-unk"), "marker id 带 uid 前缀");

ok(!h1.includes("nan") && !h1.includes("NaN"), "无 NaN");



console.log("\n【3】beats 与 data-pbeat 一致");

const bt = J.beats(d);

const pbeats = [...h1.matchAll(/data-pbeat="(\d+)"/g)].map(m => +m[1]);

ok(bt === Math.max(...pbeats), `beats()=${bt} === max(data-pbeat)=${Math.max(...pbeats)}`);

ok(bt >= 1, "拍数 ≥ 1（空拍不生产）");



console.log("\n【4】estimateHeight");

const eh = J.estimateHeight(d, 1400);

ok(typeof eh === "number" && eh > 0, "estimateHeight(1400) = " + eh + "px");



console.log("\n【5】text");

const tx = J.text(d);

ok(tx.includes("王家庄") && tx.includes("x km"), "text() 含点名与标注");



console.log("\n【5.5】band level 错层（v2.0.3）");

const lv = J.render({

  points: ["A", "B", "C"],

  bands: [

    { from: 1, to: 3, eq: "e1" },

    { from: 1, to: 2, eq: "e2", level: 1 }

  ]

}, { uid: "lv" });

ok(lv.includes('y="100"') && lv.includes('y="113"'),

   "band level 0 → y=100，level 1 → y=113（嵌套段错开 13）");

ok(lv.indexOf('y="100"') < lv.indexOf('y="113"'), "长段（1→3）在上、短段（1→2）在下");



console.log("\n【6】脏数据分级（结构 → 兜底块 / 字段 → 逐条降级）");
// v2.1.1 契约变更：Nova 不做白名单校验，老师手滑改错一个字段，不该让整张图变错误块。
// 所以只有「结构不可用」（点数不足 / points 非数组）才 fallback，其余全部降级照画。
const dirty = [
  ["points 1 个",     { points: ["单点"] },                                             "fallback"],
  ["points 空数组",   { points: [] },                                                    "fallback"],
  ["points 非数组",   { points: "ABCD" },                                                "fallback"],
  ["from 越界",       { points: ["A","B"], spans: [{from: 99, to: 2, label: "x"}] },     "degrade"],
  ["from===to",       { points: ["A","B"], spans: [{from:2,to:2,label:"x"}] },           "degrade"],
  ["tone 非法",       { points: ["A","B"], spans: [{from:1,to:2,label:"x",tone:"red"}] }, "degrade"],
  ["band level 非法", { points: ["A","B"], bands: [{from:1,to:2,eq:"e",level:2}] },      "degrade"],
  ["times 非数组",    { points: ["A","B"], times: "10:00" },                             "degrade"],
  ["times 长度不符",  { points: ["A","B","C"], times: ["10:00"] },                       "degrade"],
  ["beat 是字符串",   { points: ["A","B"], spans: [{from:1,to:2,label:"x",beat:"abc"}] }, "degrade"],
  ["lengths 字符串",  { points: ["A","B","C"], lengths: ["180","50"] },                  "degrade"],
  ["lengths 个数错",  { points: ["A","B","C"], lengths: [180] },                         "degrade"],
];
let fbOk = true, dgOk = true;
dirty.forEach(([name, data, expect]) => {
  let out;
  try { out = J.render(data, { uid: "d" }); }
  catch (e) { fbOk = dgOk = false; console.log("    ✗ 抛异常：" + name + " → " + e.message); return; }
  const isFb = out.includes('data-renderer-error="journey"');
  if (expect === "fallback" && !isFb) { fbOk = false; console.log("    ✗ 该兜底没兜：" + name); }
  if (expect === "degrade") {
    if (isFb) { dgOk = false; console.log("    ✗ 该降级却兜底了：" + name); }
    else if (!out.includes("jv-svg")) { dgOk = false; console.log("    ✗ 降级后没画出图：" + name); }
  }
});
ok(fbOk, "结构不可用（点数不足 / 非数组）→ 兜底块");
ok(dgOk, "字段非法（tone / level / from / times / beat / lengths）→ 逐条降级，照常出图");

// tone 拼错必须回落默认色，不能 fill="undefined"（SVG 里 undefined 是无效值，元素会消失）
const toneBad = J.render({ points: ["A","B"], spans: [{from:1,to:2,label:"x",tone:"pruple"}] }, { uid: "tb" });
ok(toneBad.includes("var(--hot)") && toneBad.indexOf("undefined") < 0,
   "tone 不认识 → 回落 hot，不产生 fill=undefined");



console.log("\n【6.5】beats 契约（拍号编辑入口）");
const ED = require("./journey.editor.json");
ok(Array.isArray(ED.beats) && ED.beats.length === 3,
   "beats 声明了 3 段（跨段标注 / 高亮色带 / 时间整组）");
const beatFields = ED.beats.map(b => b.field);
ok(beatFields.includes("spans.@si.beat"), "单条拍号：spans.@si.beat");
ok(beatFields.includes("bands.@bi.beat"), "单条拍号：bands.@bi.beat");
const timeBeat = ED.beats.find(b => b.field === "timesBeat");
ok(timeBeat && timeBeat.sel === "[data-ti]",
   "整组拍号 timesBeat 必须显式声明并绑 [data-ti]（Nova 推断不出对应关系）");
ok(ED.beats.filter(b => b.field !== "timesBeat").every(b => b.indexBase === 1),
   "单条拍号 indexBase 都是 1（与 data-si / data-bi 对齐）");
ok(typeof ED.beatsNote === "string" && ED.beatsNote.indexOf("包含式") >= 0,
   "beatsNote 写清包含式语义（第 k 拍显示 beat ≤ k）");

console.log("\n【7】ctx.uid 必填");

const noUid = J.render(d, {});

ok(noUid.includes('data-renderer-error="journey"'), "缺 ctx.uid → 兜底（不崩）");



console.log("\n【8】一页两图 id 不串");

const a = J.render(d, { uid: "figA" });

const b = J.render(d, { uid: "figB" });

ok(a.includes("figA-ar-") && !a.includes("figB-ar-"), "图A 只用自己的 id");

ok(b.includes("figB-ar-") && !b.includes("figA-ar-"), "图B 只用自己的 id");



console.log("\n【9】CSS 走变量（禁硬编码浅色）");

["#fdecf3","#e7f1fc","#ffffff","#1a1a1a"].forEach(c =>

  ok(!src.includes(c), "源码不含硬编码色 " + c));

ok(src.includes("var(--ink)") && src.includes("var(--hot)") && src.includes("var(--ok)"),

   "颜色走 var(--ink/--hot/--ok)");



console.log("\n【10】editor 契约（Trae 2026-11-28 第 2 轮）");

const ed = JSON.parse(fs.readFileSync(path.join(__dirname, "journey.editor.json"), "utf8"));

ok(ed.version === J.version, "editor 版本 === 插件版本（" + ed.version + "）");

ok(ed.indexBase === 1, "顶层 indexBase = 1（data-pi/si/bi/ai 都是 1 基）");

ok(!ed.fields.some(f => f.sel === "[data-bi]"), "没有 [data-bi] 条目（防双击式子误命中色带）");

const ei = ed.fields.find(f => f.sel === "[data-ei]");

ok(!!ei && ei.field === "bands.@bi.eq" && ei.index === "bi", "[data-ei] → bands.@bi.eq，index 取 bi");

ok(typeof ed.main === "string" && ed.main.includes(".jv-eq") && !ed.main.includes(".js"),

   "main 是 CSS 选择器（不是文件名）");

ok(ed.fields.every(f => f.indexBase === 1), "每条 field 都带 indexBase: 1");

ok(ed.fields.every(f => f.wrap === "plain"), "每条 field 的 wrap 都是字符串 \"plain\"");

ok(ed.delete && ed.delete.ignored === true, "delete.ignored = true（v2 不做单条删除）");



console.log(`\n═══════════  ${pass} 通过 / ${fail} 失败  ═══════════`);

process.exit(fail ? 1 : 0);

