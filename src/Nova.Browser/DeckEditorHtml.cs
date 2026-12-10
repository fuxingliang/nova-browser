using System.Text;

namespace Nova.Browser;

/// <summary>
/// 课件编辑器的页面层：把编辑面板 / 页面列表 / 属性栏 / 就地改字注入到播放页里，
/// 复用同一套渲染器（所见即所得），编辑改的是课件数据，保存时由外壳重写 .json 与 .html。
/// </summary>
public static class DeckEditorHtml
{
    public static string Build(string playerHtml)
    {
        // 让渲染器在块的顶层元素前打「数据下标」注释、并把交互件摆成「可编辑」状态
        // （只影响这一份编辑页，播放页没有这两个标记）
        // 同时把元素注册表（DeckExtras）注入编辑器：字段名 / 名称 / 占拍规则 / 就地改字字段表 /
        // 右栏表单 / 插入初始值 / 删除方式 / 工具条按钮全部以 C# 为准。
        // 新增一种页级元素只改注册表 + 播放器渲染函数，编辑器这里不用再改（回归有「能力矩阵」守着）。
        var extrasJson = System.Text.Json.JsonSerializer.Serialize(
            DeckExtras.Ordered.Select(e =>
            {
                var data = e.DataField.Length > 0 ? e.DataField : e.EditorList;
                return new
                {
                    key = e.Key,
                    name = e.Name,
                    order = e.Order,
                    beforeReveal = e.BeforeReveal,
                    editable = e.EditorList.Length > 0,
                    data,
                    step = data.Length > 0 ? data + "Step" : "",
                    scale = e.EditorScale,
                    font = e.EditorFont,
                    content = e.EditorContent,
                    beats = e.EditorBeats,
                    nodes = e.CssClasses,
                    main = e.EditorMain,
                    fields = e.EditorFields,
                    beatFields = e.EditorBeatFields,
                    form = e.EditorForm,
                    hint = e.EditorHint,
                    insert = e.EditorInsert,
                    insertMode = e.EditorInsertMode,
                    del = e.EditorDelete,
                    bar = e.EditorBar,
                    row = e.EditorRow,
                    rowMin = e.EditorRowMin,
                    rowMax = e.EditorRowMax,
                };
            }),
            new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            });
        var headAt = playerHtml.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
        if (headAt >= 0)
            playerHtml = playerHtml.Insert(headAt + "<head>".Length,
                "<script>window.__novaEdMark=1;window.__novaWidgetEdit=1;window.__novaExtras=" + extrasJson + ";</script>");

        var inject = Style + Script;
        var at = playerHtml.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return at < 0 ? playerHtml + inject : playerHtml[..at] + inject + playerHtml[at..];
    }

    private const string Style = """
<style id="nova-ed-style">
body.ed-on{box-sizing:border-box;padding:46px 0 0 198px}
body.ed-on.ins-on{padding-right:288px}
/* 编辑器只编辑课件正文：右侧「板书」面板在播放里是教师层（投影模式还会收起），
   在编辑器里留着会占掉 489px，导致同一窗口下正文舞台比播放器窄一半、自动缩放对不上。
   想看板书请用播放器 / 板书页。 */
body.ed-on aside.board{display:none}
#edBar{position:fixed;left:0;top:0;right:0;height:46px;display:flex;align-items:center;gap:6px;
  padding:0 10px;background:#11161d;color:#e8eef7;z-index:99999;font:13px/1.2 "Microsoft YaHei",system-ui,sans-serif}
#edBar b{font-size:14px;margin-right:10px;color:#ffd279;font-weight:800}
/* 当前是编辑还是预览：顶部徽标 + 整条工具栏配色 + 舞台内描边 */
#edMode{margin-right:10px;padding:4px 10px;border-radius:999px;font-size:12px;font-weight:800;
  background:#6b531c;color:#ffe3a6;border:1px solid #8a6d24;white-space:nowrap}
#edBar{border-bottom:2px solid #6b531c}
body.previewing #edBar{background:#0e1a13;border-bottom-color:#2e7a4e}
body.previewing #edMode{background:#1f5c3a;color:#bff3d3;border-color:#2e7a4e}
body.previewing #stage{box-shadow:inset 0 0 0 3px rgba(74,222,128,.55)}
#edBar button{border:0;border-radius:8px;padding:8px 12px;background:#22303f;color:#e8eef7;cursor:pointer;font:inherit}
#edBar button:hover{background:#2d4053}
#edBar button.pri{background:#3d7d55;color:#fff}
#edBar button.pri:hover{background:#478f62}
#edBar .sp{flex:1}
#edBar .st{color:#8fa3b8;font-size:12px}
#edRail{position:fixed;left:0;top:46px;bottom:0;width:198px;overflow:auto;background:#11161d;color:#cfd8e6;
  z-index:99998;padding:8px;font:13px/1.35 "Microsoft YaHei",system-ui,sans-serif}
#edRail .cyc{position:sticky;top:0;z-index:2;display:flex;align-items:center;gap:6px;
  margin:8px 0 5px;padding:6px 8px;border-radius:8px;background:#1a2330;border-left:3px solid #3d7d55;
  color:#cfd8e6;cursor:pointer;font-size:12px}
#edRail .cyc b{color:#8fd8a8;font-size:12px;white-space:nowrap}
#edRail .cyc span{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
#edRail .cyc i{font-style:normal;color:#6d8398;font-size:11px;white-space:nowrap}
#edRail .cyc:hover{background:#22303f}
#edRail .cyc.now{background:#24384a;border-left-color:#ffd279;box-shadow:inset 0 0 0 1px rgba(255,210,121,.4)}
#edRail .cyc.now b{color:#ffd279}
.edP{margin-left:4px}
.edP{display:flex;gap:6px;align-items:flex-start;padding:7px 8px;margin-bottom:5px;border-radius:8px;
  background:#18202b;cursor:pointer}
.edP:hover{background:#1f2b38}
.edP.now{background:#2b3a4d;box-shadow:inset 0 0 0 1px #ffd279}
.edP em{font-style:normal;color:#7e93a8;font-size:12px;min-width:16px}
.edP span{flex:1;overflow:hidden;text-overflow:ellipsis;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical}
.edP i{font-style:normal;color:#6d8398;font-size:11px}
#edIns{position:fixed;right:0;top:46px;bottom:0;width:288px;overflow:auto;background:#0f141b;color:#cfd8e6;
  z-index:99998;padding:10px;font:13px/1.4 "Microsoft YaHei",system-ui,sans-serif;display:none}
body.ed-on.ins-on #edIns{display:block}
#edIns h4{margin:4px 0 8px;font-size:13px;color:#ffd279}
#edIns label{display:block;margin:8px 0 3px;color:#8fa3b8;font-size:12px}
#edIns input[type=text],#edIns input[type=number],#edIns textarea,#edIns select{
  width:100%;box-sizing:border-box;border:1px solid #263447;border-radius:7px;background:#131b24;color:#e8eef7;
  padding:7px 8px;font:13px/1.4 inherit}
#edIns textarea{min-height:64px;resize:vertical}
#edIns .row{display:flex;gap:8px}
#edIns .row>*{flex:1}
#edIns .ck{display:flex;align-items:center;gap:6px;margin-top:8px;color:#cfd8e6}
#edIns .mini{display:flex;gap:6px;margin-top:8px}
#edIns .mini button{flex:1;border:0;border-radius:7px;padding:7px;background:#22303f;color:#e8eef7;cursor:pointer;font:inherit}
#edIns .mini button:hover{background:#2d4053}
#edIns .adv{margin-top:14px;border-top:1px solid #1e2a38;padding-top:10px;color:#6d8398;font-size:12px}
#edText{position:fixed;z-index:100001;width:440px;background:#141b24;color:#e8eef7;border-radius:12px;
  box-shadow:0 18px 60px rgba(0,0,0,.45);padding:12px;font:13px/1.4 "Microsoft YaHei",system-ui,sans-serif}
#edText .tt{display:flex;align-items:center;gap:8px;margin-bottom:8px}
#edText .tt b{flex:1;color:#ffd279}
#edText textarea{width:100%;box-sizing:border-box;min-height:96px;resize:vertical;border:1px solid #263447;
  border-radius:8px;background:#131b24;color:#e8eef7;padding:8px;font:13px/1.5 inherit}
#edText .ft{display:flex;gap:8px;justify-content:flex-end;margin-top:8px}
#edText .ft button{border:0;border-radius:8px;padding:8px 14px;background:#22303f;color:#e8eef7;cursor:pointer;font:inherit}
#edText .ft button.pri{background:#3d7d55;color:#fff}
#edText .hint{color:#6d8398;font-size:12px;margin-top:6px}
body.ed-on #body > [data-edb],body.ed-on #body .pgL > [data-edb],body.ed-on #body .pgR > [data-edb]{
  outline:1px dashed transparent;outline-offset:3px;border-radius:6px}
body.ed-on #body > [data-edb]:hover,body.ed-on #body .pgL > [data-edb]:hover,body.ed-on #body .pgR > [data-edb]:hover{
  outline-color:#ffd279;background:rgba(255,210,121,.06);cursor:text}
body.ed-on #body .widget,body.ed-on #body .task{outline:1px dashed #4d6a86;outline-offset:3px}
/* 参考层在编辑时放出来，否则改不到；标出来，便于把它改回主流程 */
body.ed-on #body .refblk{display:block;position:relative;
  outline:1px dashed rgba(167,139,250,.65);outline-offset:4px;border-radius:6px}
body.ed-on #body .refblk::before{content:"参考层（播放时默认收起）";position:absolute;right:0;top:-15px;
  font:11px "Microsoft YaHei",system-ui,sans-serif;color:#c4b5fd;pointer-events:none}
/* 就地编辑：直接点正文改字，元素本身变成可编辑 */
body.ed-on [contenteditable="true"],body.ed-on [contenteditable="plaintext-only"]{
  outline:2px solid #ffd279;outline-offset:3px;border-radius:4px;
  background:rgba(255,210,121,.10);cursor:text;min-width:20px}
body.ed-on #title{min-height:1.2em}
body.ed-on #title:empty::before{content:"点这里改页标题";color:#7e93a8;font-size:.55em;font-weight:400}
/* 预览时收起左侧页列表，把整屏还给课件 */
body:not(.ed-on) #edRail{display:none}
/* 块排序：块左边的拖动手柄 + 落点横线 */
#edGrips{position:fixed;inset:0;pointer-events:none;z-index:99997}
.edGrip{position:fixed;width:18px;height:26px;border-radius:6px;background:#22303f;color:#cfd8e6;
  font:13px/26px "Microsoft YaHei",system-ui,sans-serif;text-align:center;cursor:grab;
  pointer-events:auto;opacity:.5;user-select:none;border:1px solid #2d4053}
.edGrip:hover,.edGrip.on{opacity:1;background:#3d7d55;color:#fff;border-color:#478f62}
/* 步骤序号角标：每个显示元素左上角标出它是第几步（像 PPT 动画窗格的序号） */
#edSteps{position:fixed;inset:0;pointer-events:none;z-index:99996}
.edStep{position:fixed;min-width:18px;height:18px;padding:0 5px;border-radius:9px;
  background:#1d6b4a;color:#eafff3;border:1px solid #2f9a6b;
  font:11px/17px "Microsoft YaHei",system-ui,sans-serif;text-align:center;
  pointer-events:auto;cursor:pointer;box-shadow:0 2px 6px rgba(0,0,0,.45);user-select:none}
.edStep:hover{background:#2f9a6b}
.edStep.rev{background:#5a4a97;border-color:#8a6bd0}
.edStep.anim{background:#7a4b12;border-color:#d99a3c}
.edStep.beat{background:#7a4b12;border-color:#d99a3c}
.edStep.ed{box-shadow:0 0 0 2px #ffd279}
.edStepInput{position:fixed;z-index:100001;width:60px;height:22px;border-radius:6px;
  border:1px solid #ffd279;background:#11161d;color:#ffe9b0;text-align:center;
  font:12px/20px "Microsoft YaHei",system-ui,sans-serif;pointer-events:auto}
#edText label{display:block;margin:8px 0 3px;color:#8fa3b8;font-size:12px}
#edText input{width:100%;box-sizing:border-box;border:1px solid #263447;border-radius:7px;
  background:#131b24;color:#e8eef7;padding:7px;font:13px/1.4 inherit}
#edText .row2{display:flex;gap:8px}
#edText .row2 > div{flex:1}
/* 插入元素 / 粘贴位置 / 转换 / 文字颜色菜单 */
#edInsertMenu,#edPasteMenu,#edConvertMenu,#edColorMenu{position:fixed;display:none;z-index:100002;min-width:150px;padding:6px;border-radius:10px;
  background:#11161d;border:1px solid #2d4053;box-shadow:0 8px 24px rgba(0,0,0,.5);
  font:13px/1.2 "Microsoft YaHei",system-ui,sans-serif}
#edInsertMenu button,#edPasteMenu button,#edConvertMenu button,#edColorMenu button{display:block;width:100%;text-align:left;border:0;border-radius:7px;padding:8px 10px;
  background:transparent;color:#e8eef7;cursor:pointer;font:inherit}
#edInsertMenu button:hover,#edPasteMenu button:hover,#edConvertMenu button:hover,#edColorMenu button:hover{background:#3d7d55;color:#fff}
#edColorMenu button.on{background:#26384a}
#edColorMenu i{display:inline-block;width:11px;height:11px;border-radius:50%;margin-right:7px;vertical-align:-1px;
  border:1px solid rgba(255,255,255,.35)}
/* 选中几个字后浮出的强调色条（双击改字时用） */
#edMarkBar{position:fixed;display:none;z-index:100002;gap:2px;padding:4px 6px;border-radius:9px;align-items:center;
  background:#11161d;border:1px solid #2d4053;box-shadow:0 8px 24px rgba(0,0,0,.5);user-select:none}
#edMarkBar button{border:0;border-radius:6px;padding:4px 8px;background:transparent;color:#e8eef7;cursor:pointer;
  font:12px/1.2 "Microsoft YaHei",system-ui,sans-serif}
#edMarkBar button:hover{background:#2d4053}
#edMarkBar i{display:inline-block;width:9px;height:9px;border-radius:50%;margin-right:4px;vertical-align:-1px;
  border:1px solid rgba(255,255,255,.35)}
body.ed-moveblock,body.ed-moveblock *{cursor:grabbing !important}
#edLine{position:fixed;height:3px;background:#ffd279;border-radius:2px;display:none;
  z-index:99997;pointer-events:none;box-shadow:0 0 10px rgba(255,210,121,.9)}
/* 单击选中一块：选中框 + 浮动工具条（双击才改字） */
body.ed-on #body [data-edb]{cursor:pointer}
body.ed-on #body [data-edb].ed-sel{outline:2px solid #6aa9ff !important;outline-offset:4px;
  background:rgba(106,169,255,.09);border-radius:6px}
/* 揭示卡 / 「学生做」条 / 讲解提示：同款选中框（对页面文本一视同仁） */
body.ed-on #body .rev-item{cursor:pointer}
body.ed-on #body .rev-item.ed-sel,body.ed-on #body [data-edt].ed-sel{
  outline:2px solid #6aa9ff !important;outline-offset:4px;background:rgba(106,169,255,.09)}
/* 整件元素 / 页级插图：同款选中框。整件元素统一认 [data-edx]（新增元素自动有选中框） */
body.ed-on #body [data-edx],body.ed-on #body figure.fig{cursor:pointer}
body.ed-on #body [data-edx].ed-sel,body.ed-on #body figure.fig.ed-sel{
  outline:2px solid #6aa9ff !important;outline-offset:4px;background:rgba(106,169,255,.07);border-radius:6px}
/* 搬家图：原方程 / 移项后 / 定义 / 依据可双击就地改字 */
body.ed-on #body .mv-row,body.ed-on #body .mv-def-t,body.ed-on #body .mv-basis{cursor:text}
body.ed-on #body .mv-row:hover,body.ed-on #body .mv-def-t:hover,body.ed-on #body .mv-basis:hover{
  outline:1px dashed #ffd279;border-radius:5px}
/* 流程条 v4 流水线：式子行 / 动作行都能双击改字 */
body.ed-on #body .flw-eq,body.ed-on #body .flw-act,body.ed-on #body .flw-note{cursor:text}
body.ed-on #body .flw-eq:hover,body.ed-on #body .flw-act:hover,body.ed-on #body .flw-note:hover{
  outline:1px dashed #ffd279;border-radius:5px}
/* 封面：每一行都能双击改字（品牌走右栏表单） */
body.ed-on #body .cover [data-cf]{cursor:text}
body.ed-on #body .cover [data-cf]:hover{outline:1px dashed #ffd279;border-radius:5px}
body.ed-on #body .cover [data-cf].ed-sel{outline:2px solid #6aa9ff !important;outline-offset:3px;border-radius:5px;
  background:rgba(106,169,255,.09)}
#edBlockBar{position:fixed;display:none;z-index:100000;gap:4px;padding:4px;border-radius:10px;
  background:#11161d;box-shadow:0 8px 24px rgba(0,0,0,.45);
  font:12px/1.2 "Microsoft YaHei",system-ui,sans-serif}
#edBlockBar button{border:0;border-radius:7px;padding:6px 9px;background:#22303f;color:#e8eef7;cursor:pointer;font:inherit}
#edBlockBar button:hover{background:#2d4053}
#edBlockBar button.danger{color:#ffb4ad}
#edBlockBar .fs{color:#8fa3b8;padding:0 2px}
#edBlockBar select{border:1px solid #2d4053;border-radius:7px;background:#22303f;color:#e8eef7;
  padding:5px 4px;font:inherit;cursor:pointer}
#edBlockBar button.on{background:#4c3f7a;color:#e9e2ff}
#edBlockBar button[disabled]{opacity:.35;cursor:default}
#edBlockBar button[disabled]:hover{background:#22303f}
/* 揭示卡（答案 / 结论）也能双击改字 */
body.ed-on #body .revbox .rev-body{cursor:text;border-radius:6px}
body.ed-on #body .revbox .rev-body:hover{outline:1px dashed #ffd279}
/* 交互件编辑：卡片按数据落位、翻牌两面摊开、文本可直接点改 */
body.ed-on .widget{cursor:text}
body.ed-on .wdrag .witem{user-select:text;-webkit-user-select:text;cursor:text}
body.ed-on .witem-drag{opacity:.5;outline:2px dashed #ffd279}
body.ed-on .wbin.wover{outline:2px solid #ffd279;outline-offset:2px;background:rgba(255,210,121,.08)}
body.ed-on .wflip{display:block}
body.ed-on .wcard{height:auto;perspective:none;cursor:text}
body.ed-on .wcard .winner{position:static;transform:none !important;transition:none}
body.ed-on .wcard .wcf,body.ed-on .wcard .wcb{position:static;transform:none !important;
  backface-visibility:visible;min-height:52px;border-radius:12px;justify-content:flex-start;text-align:left}
body.ed-on .wcard .wcb{margin-top:6px}
body.ed-on .wsl-range{pointer-events:none;opacity:.75}
</style>
""";

    private const string Script = """
<script id="nova-ed-js">
(function(){
  "use strict";
  var E = window.__novaEd;
  if (!E) return;
  var D = E.D;
  var editOn = true, undo = [], redo = [], saved = true;
  var editing = null;      // 正在就地编辑的字段：{ el, apply, snap }
  var lastBlock = null;    // 最近点过的内容块：粘贴图片时插在它后面 / 替换它的图
  var lastBlockPage = -1;  // 它属于哪一页（翻页后不沿用）
  var clip = null;         // 跨页剪贴板：{type:"blocks|page|extra|reveal|figure", …}，在任意页复制、任意页粘贴
  var selIdx = [];         // 选中的块下标（Ctrl 点选 / Shift 连选）
  var selPrimary = null;   // 最后点的块：工具条定位与读数
  var selAnchor = null;    // Shift 连选的锚点
  var selRevs = [];        // 选中的揭示卡下标（Ctrl 点选 / Shift 连选），和块选择互斥
  var selRevPrimary = null; // 最后点的揭示卡下标（工具条定位与读数）
  var selPseudo = null;    // 选中的伪元素：{ kind:"task"|"notes", el }（「学生做」条 / 讲解提示）
  var selExtra = null;     // 选中的整件元素：{ kind:"items"|"compare"|"footer", el }（并列条目 / 对比卡 / 结论条）
  var selFig = null;       // 选中的页级插图：{ i, el }（figures[i]）
  var selCover = null;     // 选中的封面行：{ field, el }（data-cf：lesson/period/brand/…）
  var geoSel = null;       // 选中的几何文字标签：{ cv, hit, b, bi }（画布上直接拖）
  var geoDrag = null;      // 正在拖动的几何文字：{ cv, hit, off, base, … }
  var geoSup = false;      // 刚拖完：吞掉紧随其后的 click，别顺手把整块选中
  var reflowTimer = null;
  var savedSteps = E.prefs.steps;

  function id(x){ return document.getElementById(x); }
  function pages(){
    var out = [];
    (D.cycles || []).forEach(function(c, ci){
      (c.slides || []).forEach(function(s, si){ out.push({ s: s, ci: ci, si: si, c: c }); });
    });
    return out;
  }
  function cur(){ return pages()[E.pageIndex()] || null; }
  // 撤销栈连封面 / 根字段一起存：只存 cycles 的话，改完封面按 Ctrl+Z 会撤掉上一次正文编辑
  var ROOT_KEYS = ["title","brand","edition","lessonNo","lessonName","period","org","coverVariant","coverWatermark","coverScales"];
  function snapshot(){
    var root = {};
    ROOT_KEYS.forEach(function(k){ if (D[k] !== undefined) root[k] = D[k]; });
    return JSON.stringify({ cycles: D.cycles || [], root: root });
  }
  function status(t){ var el = id("edStatus"); if (el) el.textContent = t || ""; }
  function markDirty(){ saved = false; status("未保存"); }
  function pushUndo(){
    undo.push(snapshot()); if (undo.length > 60) undo.shift();
    redo.length = 0;
    markDirty();
  }
  function restore(json){
    var o = JSON.parse(json);
    var arr = Array.isArray(o) ? o : (o.cycles || []);   // 兼容旧栈条目（只存了 cycles 数组）
    D.cycles.length = 0;
    arr.forEach(function(c){ D.cycles.push(c); });
    if (o && !Array.isArray(o) && o.root){
      ROOT_KEYS.forEach(function(k){
        if (o.root[k] === undefined) delete D[k]; else D[k] = o.root[k];
      });
    }
  }
  function esc(s){
    return String(s == null ? "" : s).replace(/[&<>"']/g, function(c){
      return {"&":"&amp;","<":"&lt;",">":"&gt;","\"":"&quot;","'":"&#39;"}[c];
    });
  }
  function attr(s){ return esc(s); }
  // 修复历史数据里「两层颜色标记错位」的写法：==hot:A==kw:B==== → ==hot:A====kw:B==
  // （旧版编辑器在带色文字里再叠色时会这么拼，回渲染会把 kw: 这类字面色名裸出来）。
  // 反复替换到稳定，覆盖多层嵌套；只在 ==...== 完全配对的结构上动手，不动普通文本。
  function repairMarks(s){
    var re = /==((?:hot|ok|accent|kw|box|ink):)?([^\n=]+?)==((?:hot|ok|accent|kw|box|ink):)([^\n=]+?)====/g;
    var prev;
    for (var guard = 0; guard < 8; guard++){
      prev = s;
      s = s.replace(re, function(m, c1, t1, c2, t2){
        return "==" + (c1 || "") + t1 + "====" + c2 + t2 + "==";
      });
      if (s === prev) break;
    }
    return s;
  }
  // 与播放器同一套行内强调规则：**关键词** → 紫加粗，==重点== → 红下划线，==ok:文字== 等指定语义色；
  // 字面 \n 与真换行都换行
  function rich(s){
    return esc(repairMarks(String(s == null ? "" : s).replace(/\\n(?![A-Za-z])/g, "\n")))
      .replace(/\*\*([^*\n]+)\*\*/g, '<b class="kw">$1</b>')
      .replace(/==(?:(hot|ok|accent|kw|box|ink):)?([^\n]+?)==/g, function(m, c, t){
        return '<u class="hot' + (c ? " c-" + c : "") + '">' + t + '</u>';
      })
      .replace(/\r?\n/g, '<br>');
  }
  // 播放器把「因为 / 所以」换 ∵ / ∴：编辑器里就地改字时也按同一套显示，改完不会突然变样
  function mathWords(s){
    return String(s == null ? "" : s).replace(/因为/g, "∵").replace(/所以/g, "∴");
  }

  // ── 编辑态：整页展开（不按节拍藏字），点「预览」恢复上课时的逐条效果 ──
  function showAll(on){
    if (E.editShow) E.editShow(on);
    else E.render(true);
  }
  function relayout(keepIndex){
    clearSel();
    clearGeo();
    E.prefs.steps = false;
    E.rebuild();
    var n = pages().length;
    var p = keepIndex == null ? E.pageIndex() : keepIndex;
    if (n === 0) return;
    if (p >= n) p = n - 1;
    E.go(Math.max(0, p));
    showAll(editOn);
    markBlocks();
    paintRail();
    paintIns();
    layoutGrips();
    setTimeout(scheduleGrips, 600);
  }
  function goTo(n){
    finishEdit();
    clearSel();
    clearGeo();
    E.rebuild();
    var all = pages();
    if (!all.length) return;
    E.go(Math.max(0, Math.min(n, all.length - 1)));
    showAll(editOn);
    markBlocks();
    paintRail();
    paintIns();
    layoutGrips();
    setTimeout(scheduleGrips, 600);
  }

  // ── 把 DOM 上的内容块对回 slide.blocks[i] ──
  // 渲染器在每个块前写了 <!--b:i--> 注释：注释之间的元素都属于第 i 块（表格的标题、参考层都算同一块）
  function markBlocks(){
    var body = id("body");
    if (!body) return;
    Array.prototype.forEach.call(body.querySelectorAll("[data-edb]"), function(el){
      el.removeAttribute("data-edb");
    });
    Array.prototype.forEach.call(body.querySelectorAll("[data-edt]"), function(el){
      el.removeAttribute("data-edt");
    });
    var walk = function(container){
      var idx = -1;
      Array.prototype.forEach.call(container.childNodes, function(n){
        if (n.nodeType === 8){
          var m = /^b:(\d+)$/.exec((n.nodeValue || "").trim());
          if (m) idx = +m[1];
          return;
        }
        if (n.nodeType !== 1) return;
        var el = n;
        if (el.classList.contains("pgL") || el.classList.contains("pgR")){ walk(el); return; }
        if (el.classList.contains("revbox")) return;
        // 「学生做」条 / 讲解提示：不是正文块，但也给老师「选中 + 改字 + 删除」的权利
        if (el.classList.contains("task")){ el.setAttribute("data-edt", "task"); return; }
        if (el.classList.contains("widget")) return;
        // 页级额外元素（并列条目 / 对比卡 / 结论条 / 流程条 / 分配律 / 易错卡 / 搬家图）：
        // 不是块（渲染在块之后），单独选中，别被算进最后一块；class 名单来自注册表
        if ((window.__novaExtras || []).some(function(e){
              return (e.nodes || []).some(function(c){ return el.classList.contains(c); });
            })) return;
        // 页级插图：单独选中（改大小 / 位置 / 图注 / 图源），不能当成正文块
        if (el.classList.contains("fig")) return;
        // 封面：整屏独立排版，字段在右栏「封面信息」/ 双击就地改
        if (el.classList.contains("cover")) return;
        if (idx >= 0) el.setAttribute("data-edb", String(idx));
      });
    };
    walk(body);
    scheduleGrips();
    scheduleSteps();
  }

  // ── 内容块拖动排序：块左边的小手柄，按住拖动换位置 ──
  var gripTimer = null, gdrag = null;
  function scheduleGrips(){
    if (gripTimer) return;
    gripTimer = setTimeout(function(){ gripTimer = null; layoutGrips(); }, 40);
  }
  function containerBlockIds(container){
    var seen = {}, out = [];
    if (!container) return out;
    Array.prototype.forEach.call(container.children, function(el){
      if (!el.getAttribute) return;
      var v = el.getAttribute("data-edb");
      if (v == null || seen[v]) return;
      seen[v] = 1; out.push(+v);
    });
    return out;
  }
  function blockFirstEl(bi){
    var body = id("body");
    return body ? body.querySelector('[data-edb="' + bi + '"]') : null;
  }
  function layoutGrips(){
    var layer = id("edGrips");
    if (!layer) return;
    layer.innerHTML = "";
    if (!editOn) return;
    var body = id("body");
    if (!body) return;
    var seen = {};
    Array.prototype.forEach.call(body.querySelectorAll("[data-edb]"), function(el){
      var bi = +el.getAttribute("data-edb");
      if (seen[bi]) return;
      seen[bi] = 1;
      var r = el.getBoundingClientRect();
      if (r.width < 6 && r.height < 6) return;
      if (r.bottom < 46 || r.top > window.innerHeight) return;
      var g = document.createElement("div");
      g.className = "edGrip";
      g.textContent = "⠿";
      g.title = "拖动调整这一块的位置";
      g.setAttribute("data-gb", String(bi));
      g.style.top = Math.round(r.top + 2) + "px";
      g.style.left = Math.round(Math.max(206, r.left - 22)) + "px";
      layer.appendChild(g);
    });
    layoutBlockBar();
  }
  // 流程条 v4 流水线占几拍（与 DeckPlan.FlowBeats / 播放器一致）：
  // 每行式子 / 每行动作各 1 拍；最后一步有 result 再 +1；显式横向卡片仍整块 1 拍
  function flowBeatsJS(s){
    var st = (s && s.steps) || [];
    if (!st.length) return 0;
    if (String((s && s.stepsLayout) || "").toLowerCase() === "horizontal") return 1;
    var tail = String((st[st.length - 1] || {}).result || "");
    return st.length * 2 + (tail.trim() ? 1 : 0);
  }
  // 搬家图占几拍：图 + 定义 + 依据（与 DeckPlan.MoveVisualBeats 同规则）
  function mvBeatsJS(s){
    if (!s || !s.moveVisual) return 0;
    var d = String(s.moveVisual.definition || "").trim();
    var b = String(s.moveVisual.basis || "").trim();
    return 1 + (d ? 1 : 0) + (b ? 1 : 0);
  }
  // ── 步骤序号角标（像 PPT 动画窗格）：每个带 data-bstep 的元素左上角标出第几步 ──
  // 与 DeckPlan.CompileSteps 同一套规则：块在 blocks 数组里的顺序 = 步号顺序。
  function blockBeatsJS(b){
    var t = (b.type || "text").toLowerCase();
    // 题目块做减法：只渲染题干，规范解答都在揭示卡里
    if (t === "problem") return 1;
    // 几何图：按作图档数拆步（1 档 = 静图，多档 = 动图）
    if (t === "geo"){
      var g = 1;
      // until：到了终点自动隐藏，要多给一拍才看得到「干净终态」
      var untilStage = function(x){ return (x && x.until > 0) ? x.until + 1 : 0; };
      (b.shapes || []).forEach(function(s){ g = Math.max(g, s.step || 1, untilStage(s)); });
      (b.marks || []).forEach(function(m){ g = Math.max(g, m.step || 1, untilStage(m)); });
      // 动画块：图从第 1 拍就在场，b.step 是「动画那一拍」；shapes 里的 step 2 是动画终帧，
      // 不是又占一步——所以只算 b.step 之后的档（P12 曾经被算成 2 拍，后面的步号全被推后）。
      if (b.anim){
        var start = Math.max(1, Math.min(9, b.step | 0 || 1));
        return Math.max(1, Math.min(9, Math.max(g, start)) - start + 1);
      }
      return Math.max(1, Math.min(9, g));
    }
    if (t !== "text") return 1;
    var style = (b.style || "bullets").toLowerCase();
    if (style === "paragraph" || style === "lead") return 1;
    return Math.max(1, (b.items || []).length);
  }
  // 步号是独立属性：位置（blocks 数组顺序）不动；只给「还没编过（0）」的补默认步号（补在最大步之后），
  // 已有的（手动设过）一律保留，允许重复（同号 = 同时出现）。与 DeckPlan.CompileSteps 同一规则。
  function renumberSlide(s){
    var blocks = s.blocks || [];
    // 封面不参与逐步（与 DeckPlan.CompileSlideSteps 同规则）：进页全显，下一步直接翻页
    if (String(s.type || "").toLowerCase() === "cover"){
      blocks.forEach(function(b){ if (b) b.step = 0; });
      (s.reveal || []).forEach(function(r){ if (r) r.step = 0; });
      s.widgetStep = 0;
      EXTRA_META.forEach(function(e){ s[e.step] = 0; });
      s.stepCount = 1;
      return;
    }
    var leadN = 0;
    // 滑块页：几何画布进页全画（step 忽略、不占拍），滑块常驻（与 DeckPlan.CompileSlideSteps 同规则）
    var isSlider = s.widget && String(s.widget.kind || "").toLowerCase() === "slider";
    if (isSlider){
      blocks.forEach(function(b){ if (b && String(b.type || "").toLowerCase() === "geo") b.step = 0; });
      s.widgetStep = 0;
    }
    if (s.widget){
      while (leadN < blocks.length && blocks[leadN] &&
             (blocks[leadN].type || "").toLowerCase() !== "problem") leadN++;
      // 与 DeckPlan.CompileSteps / 播放器同规则：题干在前，交互件排在题干后面
      if (leadN < blocks.length) leadN++;
    }
    var maxEnd = 0;
    blocks.forEach(function(b){ if (b && (b.step | 0) > 0 && !(b.anim && String(b.type || "").toLowerCase() === "geo")) maxEnd = Math.max(maxEnd, (b.step | 0) + blockBeatsJS(b) - 1); });
    if (s.widget && (s.widgetStep | 0) > 0) maxEnd = Math.max(maxEnd, s.widgetStep | 0);
    // 额外元素（步号 + 占拍）来自注册表：与 DeckPlan.CompileSlideSteps 同一套数据
    EXTRA_META.forEach(function(e){
      var st = s[e.step] | 0, bt = extraBeats(s, e);
      if (st > 0 && bt > 0) maxEnd = Math.max(maxEnd, st + bt - 1);
    });
    (s.reveal || []).forEach(function(r){ if (!s.moveVisual && r && r.content && (r.step | 0) > 0) maxEnd = Math.max(maxEnd, r.step | 0); });

    var next = maxEnd + 1;
    var placed = !s.widget || (s.widgetStep | 0) > 0 || isSlider;
    // 与 DeckPlan.CompileSlideSteps 同规则：几何图紧跟说明 / 题干时与它同一步出现
    var prevStep = 0, prevType = "";
    for (var i = 0; i < blocks.length; i++){
      if (!placed && i === leadN){ s.widgetStep = next; next += 1; placed = true; }
      var b = blocks[i];
      if (!b) continue;
      var bType = String(b.type || "").toLowerCase();
      if (isSlider && bType === "geo"){ prevType = bType; continue; }
      // 动画块：step 是「动画那一拍」，不是登场拍；不把未设步的题干推到动画后面
      if (bType === "geo" && b.anim){
        var st = ((b.step | 0) > 0) ? (b.step | 0) : Math.max(2, next);
        b.step = st;
        next = Math.max(next, st + blockBeatsJS(b));
        prevStep = st; prevType = bType;
        continue;
      }
      if ((b.step | 0) > 0){ prevStep = b.step | 0; prevType = bType; continue; }
      if (bType === "geo" && !b.anim && prevStep > 0 && prevType !== "geo"){
        b.step = prevStep;
        next = Math.max(next, prevStep + blockBeatsJS(b));
      } else {
        b.step = next; next += blockBeatsJS(b);
      }
      prevStep = b.step | 0; prevType = bType;
    }
    if (!placed){ s.widgetStep = next; next += 1; }
    // 额外元素按注册表顺序排在正文之后（moveVisual → distribute → steps → items → compare → footer），
    // 与 DeckPlan.CompileSlideSteps 同规则
    EXTRA_ORDER.forEach(function(e){
      if (extraHasContent(s, e)){
        if (!((s[e.step] | 0) > 0)){ s[e.step] = next; next += extraBeats(s, e); }
      } else s[e.step] = 0;
    });
    // 有流程条的页：揭示一律按数组顺序排在流程之后（旧数据里的 3/4 会与流程行重叠，改顺序用 ↑/↓）
    var hasFlowE = (s.steps || []).length > 0;
    var revN = next;
    if (hasFlowE){
      var floorE = 0;
      blocks.forEach(function(b){ if (b && (b.step | 0) > 0) floorE = Math.max(floorE, (b.step | 0) + blockBeatsJS(b) - 1); });
      if ((s.widgetStep | 0) > 0) floorE = Math.max(floorE, s.widgetStep | 0);
      EXTRA_ORDER.forEach(function(e){
        var st = s[e.step] | 0, bt = extraBeats(s, e);
        if (st > 0 && bt > 0) floorE = Math.max(floorE, st + bt - 1);
      });
      revN = floorE + 1;
    }
    (s.reveal || []).forEach(function(r){
      if (!r) return;
      if (!String(r.content || "").trim()){ r.step = 0; return; }
      // 有搬家图：reveals 只作 fallback，不逐步揭示
      if (s.moveVisual){ r.step = 0; return; }
      if (!hasFlowE && (r.step | 0) > 0) return;
      r.step = revN; revN += 1;
    });
    // 易错对比卡：讲完解答才出现 —— 与 DeckPlan.CompileSteps 同规则，排在所有揭示之后
    if (s.errorPair && s.errorPair.right && s.errorPair.wrong){
      if (!((s.errorPairStep | 0) > 0)){
        var revMax = revN - 1;
        (s.reveal || []).forEach(function(r){ if (r && r.content && (r.step | 0) > 0) revMax = Math.max(revMax, r.step | 0); });
        s.errorPairStep = revMax + 1;
      }
    } else s.errorPairStep = 0;

    var end = 0;
    blocks.forEach(function(b){ if (b && (b.step | 0) > 0) end = Math.max(end, (b.step | 0) + blockBeatsJS(b) - 1); });
    if (s.widget && (s.widgetStep | 0) > 0) end = Math.max(end, s.widgetStep | 0);
    EXTRA_META.forEach(function(e){
      var st = s[e.step] | 0, bt = extraBeats(s, e);
      if (st > 0 && bt > 0) end = Math.max(end, st + bt - 1);
    });
    (s.reveal || []).forEach(function(r){ if (r && r.content && (r.step | 0) > 0) end = Math.max(end, r.step | 0); });
    s.stepCount = end;
    syncExtras(s);
  }
  // 把「步号 + 占拍」回写进数据（播放器 isStepEmpty 读 s.extras 判断空拍）。
  // 编辑器里切逐卡 / 增删记录后占拍会变；不同步的话预览仍然按旧 beats 判空，
  // 会把中间几步当空拍跳掉——表现成「第一张单独出现，其余一起出来」。
  function syncExtras(s){
    s.extras = EXTRA_META.map(function(e){
      var st = e.step ? (s[e.step] | 0) : 0;
      var bt = extraHasContent(s, e) ? extraBeats(s, e) : 0;
      return { k: e.key, step: st, beats: bt };
    });
  }
  // 直接设置某一块的步号：只改「何时出现」，不改它在页面上的位置；允许与其他元素同号（同时出现）
  function moveBlockToStep(bi, desired){
    var p = cur(); if (!p) return;
    var blocks = p.s.blocks || [];
    if (!blocks[bi]) return;
    finishEdit(); pushUndo();
    blocks[bi].step = desired | 0;
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    selIdx = [bi]; selPrimary = bi;
    paintSel(); layoutBlockBar();
    status("已设为第 " + (blocks[bi].step | 0) + " 步（位置不变，可与其他元素同号同时出现）");
  }
  function openStepEditor(badge, bi, curStep){
    if (!cur()) return;
    badge.style.display = "none";
    var inp = document.createElement("input");
    inp.type = "number"; inp.min = "1"; inp.className = "edStepInput"; inp.value = String(curStep);
    inp.style.left = badge.style.left; inp.style.top = badge.style.top;
    (id("edSteps") || document.body).appendChild(inp);
    inp.focus(); try { inp.select(); } catch(e){}
    var done = function(apply){
      if (!inp.parentNode) return;
      var v = parseInt(inp.value, 10);
      inp.parentNode.removeChild(inp);
      if (badge) badge.style.display = "";
      if (apply && v > 0 && v !== curStep) moveBlockToStep(bi, v);
      else scheduleSteps();
    };
    inp.addEventListener("keydown", function(e){
      e.stopPropagation();
      if (e.key === "Enter"){ e.preventDefault(); done(true); }
      else if (e.key === "Escape"){ e.preventDefault(); done(false); }
    });
    inp.addEventListener("blur", function(){ done(true); });
    inp.addEventListener("click", function(e){ e.stopPropagation(); });
  }
  // 揭示卡改步号：直接设置 reveal[k].step，允许与其他元素同号（同时出现）
  // 有流程条的页例外：揭示按数组顺序排在流程之后，避免插进流水线中间（顺序用 ↑/↓ 调）
  function moveRevealToStep(ridx, desired){
    var p = cur(); if (!p) return;
    var list = p.s.reveal || [];
    if (!list[ridx]) return;
    if ((p.s.steps || []).length){
      status("本页有流程条：揭示卡按顺序排在流程之后；调整顺序请用工具条「↑ 上移 / ↓ 下移」");
      return;
    }
    finishEdit(); pushUndo();
    list[ridx].step = desired | 0;
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    selRevs = [ridx]; selRevPrimary = ridx;
    paintSel(); layoutBlockBar();
    status("揭示卡第 " + (ridx + 1) + " 条已设为第 " + (list[ridx].step | 0) + " 步（可与其他元素同号同时出现）");
  }
  // 揭示卡换序：交换数组里的两条（显示顺序 = 数组顺序），并把出现顺序（步号）一起换到新位置。
  // 只把两根卡片在 DOM 里对调、不整页重绘 —— 重绘会清掉选中框，连点第二次就失效了。
  function moveReveal(ridx, dir){
    var p = cur(); if (!p) return;
    var list = p.s.reveal || [];
    var to = ridx + dir;
    if (to < 0 || to >= list.length){
      status(dir < 0 ? "已经是第一条揭示卡" : "已经是最后一条揭示卡");
      return;
    }
    finishEdit(); pushUndo();
    var a = list[ridx], b = list[to];
    var sa = a.step | 0, sb = b.step | 0;
    list[ridx] = b; list[to] = a;
    // 内容换了位置，出现顺序也跟着换：原来的两个步号按「位置」保留（前一条仍先出现）
    if (sa > 0 && sb > 0){ list[ridx].step = sa; list[to].step = sb; }
    renumberSlide(p.s);
    var ea = document.querySelector('.rev-item[data-ridx="' + ridx + '"]');
    var eb = document.querySelector('.rev-item[data-ridx="' + to + '"]');
    if (ea && eb && ea.parentNode === eb.parentNode){
      var ph = document.createElement("span");
      ea.parentNode.insertBefore(ph, ea);
      eb.parentNode.insertBefore(ea, eb);
      ph.parentNode.replaceChild(eb, ph);
      ea.setAttribute("data-ridx", String(to));
      eb.setAttribute("data-ridx", String(ridx));
      // 步号 / 字号 / 字体跟着「位置上的数据」更新
      var applyOne = function(el, r){
        if (!el || !r) return;
        if ((r.step | 0) > 0) el.setAttribute("data-rstep", String(r.step | 0));
        else el.removeAttribute("data-rstep");
        var css = [];
        var z = Number(r.scale);
        if (z && Math.abs(z - 1) > 0.005) css.push("zoom:" + z);
        var f = String(r.font || "").replace(/[^A-Za-z0-9 ]/g, "");
        if (f) css.push("font-family:'" + f + "',serif");
        if (css.length) el.setAttribute("style", css.join(";")); else el.removeAttribute("style");
      };
      applyOne(ea, list[to]);
      applyOne(eb, list[ridx]);
    }
    selRevs = [to]; selRevPrimary = to; selIdx = []; selPrimary = null;
    paintSel(); layoutBlockBar(); scheduleSteps();
    status("揭示卡已" + (dir < 0 ? "上移" : "下移") + "到第 " + (to + 1) + " 条");
  }
  function openRevealStepEditor(badge, ridx, curStep){
    if (!cur()) return;
    badge.style.display = "none";
    var inp = document.createElement("input");
    inp.type = "number"; inp.min = "1"; inp.className = "edStepInput"; inp.value = String(curStep);
    inp.style.left = badge.style.left; inp.style.top = badge.style.top;
    (id("edSteps") || document.body).appendChild(inp);
    inp.focus(); try { inp.select(); } catch(e){}
    var done = function(apply){
      if (!inp.parentNode) return;
      var v = parseInt(inp.value, 10);
      inp.parentNode.removeChild(inp);
      if (badge) badge.style.display = "";
      if (apply && v > 0 && v !== curStep) moveRevealToStep(ridx, v);
      else scheduleSteps();
    };
    inp.addEventListener("keydown", function(e){
      e.stopPropagation();
      if (e.key === "Enter"){ e.preventDefault(); done(true); }
      else if (e.key === "Escape"){ e.preventDefault(); done(false); }
    });
    inp.addEventListener("blur", function(){ done(true); });
    inp.addEventListener("click", function(e){ e.stopPropagation(); });
  }
  // 整件元素（并列条目 / 对比卡 / 结论条）改步号：整件作为一个步骤，改 itemsStep / compareStep / footerStep
  function moveExtraToStep(kind, desired){
    var p = cur(); if (!p) return;
    var k = EXTRA_KEYS[kind]; if (!k) return;
    finishEdit(); pushUndo();
    p.s[k.step] = desired | 0;
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    var el = document.querySelector('[data-edx="' + kind + '"]');
    if (el) selectExtra(kind, el, {});
    status((EXTRA_NAME[kind] || "") + "已设为第 " + (p.s[k.step] | 0) + " 步（可与其他元素同号同时出现）");
  }
  function openExtraStepEditor(badge, kind, curStep){
    if (!cur()) return;
    badge.style.display = "none";
    var inp = document.createElement("input");
    inp.type = "number"; inp.min = "1"; inp.className = "edStepInput"; inp.value = String(curStep);
    inp.style.left = badge.style.left; inp.style.top = badge.style.top;
    (id("edSteps") || document.body).appendChild(inp);
    inp.focus(); try { inp.select(); } catch(e){}
    var done = function(apply){
      if (!inp.parentNode) return;
      var v = parseInt(inp.value, 10);
      inp.parentNode.removeChild(inp);
      if (badge) badge.style.display = "";
      if (apply && v > 0 && v !== curStep) moveExtraToStep(kind, v);
      else scheduleSteps();
    };
    inp.addEventListener("keydown", function(e){
      e.stopPropagation();
      if (e.key === "Enter"){ e.preventDefault(); done(true); }
      else if (e.key === "Escape"){ e.preventDefault(); done(false); }
    });
    inp.addEventListener("blur", function(){ done(true); });
    inp.addEventListener("click", function(e){ e.stopPropagation(); });
  }
  // 工具条「# 步号」：不必去点角标，直接给选中的整件元素改步号
  function openExtraStepFromBar(){
    if (!selExtra || !selExtra.el) return;
    var p = cur(), k = EXTRA_KEYS[selExtra.kind];
    if (!p || !k) return;
    var n = p.s[k.step] | 0;
    var r = selExtra.el.getBoundingClientRect();
    var fake = { style: {
      display: "",
      left: Math.round(r.left + 2) + "px",
      top: Math.round(Math.max(48, r.top - 8)) + "px"
    } };
    openExtraStepEditor(fake, selExtra.kind, n > 0 ? n : 1);
  }
  var stepTimer = null;
  function scheduleSteps(){
    if (stepTimer) return;
    stepTimer = setTimeout(function(){ stepTimer = null; layoutSteps(); }, 40);
  }
  function layoutSteps(){
    var layer = id("edSteps");
    if (!layer) return;
    layer.innerHTML = "";
    if (!editOn) return;
    var body = id("body");
    var page = cur();
    if (!body) return;
    var blocks = (page && page.s && page.s.blocks) || [];
    var items = [];
    Array.prototype.forEach.call(body.querySelectorAll("[data-bstep]"), function(el){
      // 卡片网格逐卡揭示时每张卡都带 data-bstep：角标只画整组一个（点角标改的是整组的起始步）
      if (el.classList && el.classList.contains("cmp-card")) return;
      var n = +el.getAttribute("data-bstep");
      if (n > 0) items.push({ el: el, n: n, rev: false, ex: el.getAttribute("data-edx") || "" });
    });
    Array.prototype.forEach.call(body.querySelectorAll(".rev-item[data-rstep]"), function(el){
      var n = +el.getAttribute("data-rstep");
      if (n > 0) items.push({ el: el, n: n, rev: true });
    });
    // 动画块（geo.anim）：图本身从第 1 拍就在场（没有 data-bstep），单独给「动画那一拍」补一个角标
    blocks.forEach(function(bb, bi){
      if (!bb || String(bb.type || "").toLowerCase() !== "geo" || !bb.anim) return;
      var host = blockFirstEl(bi);
      var fig = host ? (host.classList && host.classList.contains("figbox") ? host
        : (host.querySelector ? host.querySelector(".figbox[data-gstages]") : null)) : null;
      var n = bb.step | 0;
      if (fig && n > 0) items.push({ el: fig, n: n, rev: false, anim: bi });
    });
    drawBeatBadges(body, page && page.s);
    if (!items.length) return;
    items.sort(function(a, b){ return a.n - b.n; });
    items.forEach(function(it){
      var r = it.el.getBoundingClientRect();
      if (r.width < 6 && r.height < 6) return;
      if (r.bottom < 46 || r.top > window.innerHeight) return;
      var host = it.el.closest ? it.el.closest("[data-edb]") : null;
      var bi = host ? +host.getAttribute("data-edb") : -1;
      var hb = (bi >= 0 && blocks[bi]) ? blocks[bi] : null;
      // 块的第一步可改号；揭示卡每一条都是独立一步；并列条目 / 对比卡 / 结论条整件一步，也可改号
      var revRidx = it.rev ? +it.el.getAttribute("data-ridx") : -1;
      var exKind = it.ex || "";
      var animBi = (it.anim == null) ? -1 : it.anim;
      // 有流程条的页：揭示固定排在流程之后，步号不可手改（顺序用 ↑/↓），避免插进流水线中间
      var flowPage = !!((page && page.s && (page.s.steps || []).length));
      var editable = animBi >= 0 ? true : (exKind ? true : (it.rev ? (revRidx >= 0 && !flowPage) : (!!hb && it.n === (hb.step | 0))));
      var b = document.createElement("div");
      b.className = "edStep" + (it.rev ? " rev" : "") + (animBi >= 0 ? " anim" : "") + (editable ? " ed" : "");
      b.textContent = animBi >= 0 ? "▶" + it.n : String(it.n);
      b.title = animBi >= 0
        ? "动画 · 第 " + it.n + " 步播放（点一下改动画步）"
        : (editable
            ? "第 " + it.n + " 步（点一下改步号，调整显示顺序）"
            : (it.rev
                ? (flowPage ? "揭示 · 第 " + it.n + " 步（排在流程之后；用工具条 ↑/↓ 调顺序）" : "揭示 · 第 " + it.n + " 步")
                : "内容 · 第 " + it.n + " 步"));
      b.style.left = Math.round(Math.max(200, r.left + 2)) + "px";
      b.style.top = Math.round(Math.max(48, r.top - 8)) + "px";
      b.onclick = function(ev){
        ev.preventDefault(); ev.stopPropagation();
        if (animBi >= 0){ openStepEditor(b, animBi, it.n); return; }
        if (editable){
          if (exKind) openExtraStepEditor(b, exKind, it.n);
          else if (it.rev) openRevealStepEditor(b, revRidx, it.n);
          else openStepEditor(b, bi, it.n);
        } else if (host) selectBlock(bi, host, ev);
      };
      layer.appendChild(b);
    });
  }

  // ── 插件内部节拍（节拍归老师）：每条 data-pbeat 元素一个琥珀角标，点一下改「这一条是第几拍」 ──
  // 字段表来自注册表 beatFields（C# 从 editor.json 的 beats 读，没写时按 fields 推断）。
  function beatFieldsOf(kind){
    var m = EX_META[kind] || {};
    return m.beatFields || [];
  }
  function drawBeatBadges(body, s){
    if (!s || !body) return;
    var layer = id("edSteps");
    if (!layer) return;
    // 先按「字段 + 下标」把同一条记录的多处可点元素收拢：
    // 色带既有矩形（无文字）又有式子行（有文字），角标要画在式子行上，
    // 老师看到「拍 4」就在「王家庄到绿水 = x + 70」旁边，不用猜是哪条。
    var groups = {};
    Array.prototype.forEach.call(body.querySelectorAll(".plug [data-pbeat]"), function(el){
      var host = el.closest("[data-edx]");
      if (!host) return;
      var kind = host.getAttribute("data-edx") || "";
      var found = null;
      beatFieldsOf(kind).forEach(function(sp){
        if (found) return;
        var hit = el.closest(sp.sel);
        if (hit) found = { sp: sp, hit: hit };
      });
      if (!found) return;
      var idxVal = found.sp.index ? (found.hit.getAttribute("data-" + found.sp.index) || "") : "";
      var key = found.sp.field + "#" + idxVal;
      if (!groups[key]) groups[key] = { kind: kind, sp: found.sp, hits: [] };
      if (groups[key].hits.indexOf(found.hit) < 0) groups[key].hits.push(found.hit);
    });
    Object.keys(groups).forEach(function(key){
      var g = groups[key];
      var pick = g.hits[0];
      g.hits.forEach(function(h){
        // 有文字的优先（式子行 / 点名 / 时间），没文字的（色带矩形）让位
        var ht = (h.textContent || "").trim().length > 0 ? 2 : 1;
        var pt = (pick.textContent || "").trim().length > 0 ? 2 : 1;
        if (ht > pt) pick = h;
      });
      var r = pick.getBoundingClientRect();
      if (r.width < 6 && r.height < 6) return;
      if (r.bottom < 46 || r.top > window.innerHeight) return;
      var n = +pick.getAttribute("data-pbeat") || 1;
      var b = document.createElement("div");
      b.className = "edStep beat ed";
      b.textContent = "拍" + n;
      b.title = (g.sp.label ? g.sp.label + " · " : "") + "第 " + n + " 拍（点一下改这一条的节拍）";
      // 放在元素右侧（不压字）；贴边时退回元素内侧
      var left = r.right + 6;
      if (left + 44 > window.innerWidth - 8) left = Math.max(206, r.right - 46);
      b.style.left = Math.round(left) + "px";
      b.style.top = Math.round(Math.max(48, r.top - 8)) + "px";
      b.onclick = function(ev){
        ev.preventDefault(); ev.stopPropagation();
        openBeatEditor(b, g.kind, pick, g.sp, n);
      };
      layer.appendChild(b);
    });
  }
  function openBeatEditor(badge, kind, el, sp, curBeat){
    if (!cur()) return;
    badge.style.display = "none";
    var inp = document.createElement("input");
    inp.type = "number"; inp.min = "1"; inp.max = "12"; inp.className = "edStepInput"; inp.value = String(curBeat);
    inp.style.left = badge.style.left; inp.style.top = badge.style.top;
    (id("edSteps") || document.body).appendChild(inp);
    inp.focus(); try { inp.select(); } catch(e){}
    var done = function(apply){
      if (!inp.parentNode) return;
      var v = parseInt(inp.value, 10);
      inp.parentNode.removeChild(inp);
      if (badge) badge.style.display = "";
      if (!(apply && v > 0 && v !== curBeat)){ scheduleSteps(); return; }
      pushUndo();
      var p = cur(); if (!p) return;
      var acc = exAccess(p.s, EX_META[kind], sp, el);
      if (!acc){ scheduleSteps(); return; }
      acc.set(v);
      renumberSlide(p.s);
      clearSel();
      relayout(E.pageIndex());
      status((EX_META[kind].name || "") + "：第 " + v + " 拍（本页共 " + (p.s.stepCount | 0) + " 步）");
    };
    inp.addEventListener("keydown", function(e){
      e.stopPropagation();
      if (e.key === "Enter"){ e.preventDefault(); done(true); }
      else if (e.key === "Escape"){ e.preventDefault(); done(false); }
    });
    inp.addEventListener("blur", function(){ done(true); });
    inp.addEventListener("click", function(e){ e.stopPropagation(); });
  }


  // ── 单击选中一块（Excel 式）；Ctrl 点选多块，Shift 连选一段 ──
  function pageBlockIds(){
    var out = [], seen = {};
    Array.prototype.forEach.call(document.querySelectorAll("#body [data-edb]"), function(el){
      var v = +el.getAttribute("data-edb");
      if (seen[v]) return;
      seen[v] = 1; out.push(v);
    });
    out.sort(function(a, b){ return a - b; });
    return out;
  }
  function paintSel(){
    Array.prototype.forEach.call(document.querySelectorAll("#body .ed-sel"), function(el){
      el.classList.remove("ed-sel");
    });
    selIdx.forEach(function(bi){
      Array.prototype.forEach.call(document.querySelectorAll('[data-edb="' + bi + '"]'), function(el){
        el.classList.add("ed-sel");
      });
    });
    if (selRevs.length){
      selRevs.forEach(function(ridx){
        var revEl = document.querySelector('.rev-item[data-ridx="' + ridx + '"]');
        if (revEl) revEl.classList.add("ed-sel");
      });
    }
    if (selPseudo && selPseudo.el && selPseudo.el.classList){
      selPseudo.el.classList.add("ed-sel");
    }
    if (selExtra && selExtra.el && selExtra.el.classList){
      selExtra.el.classList.add("ed-sel");
    }
    if (selFig && selFig.el && selFig.el.classList){
      selFig.el.classList.add("ed-sel");
    }
    if (selCover && selCover.el && selCover.el.classList){
      selCover.el.classList.add("ed-sel");
    }
  }
  function clearSel(){
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selPseudo = null; selExtra = null; selFig = null; selCover = null;
    paintSel();
    var bar = id("edBlockBar"); if (bar) bar.style.display = "none";
  }
  // 选中「学生做」条 / 讲解提示（不是正文块的文字，但同样可改、可删）
  function selectPseudo(kind, el, ev){
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selExtra = null; selFig = null; selCover = null;
    selPseudo = { kind: kind, el: el };
    paintSel();
    layoutBlockBar();
    status(kind === "task" ? "已选中「学生做」条：双击改字 · Delete 删除" : "已选中讲解提示：双击改字 · Delete 删除");
  }
  // 选中整件元素（并列条目 / 对比卡 / 结论条）：可改字号 / 字体 / 删除，点角标改第几步
  var EXTRA_NAME = { items: "并列条目", compare: "对比卡", footer: "结论条", steps: "流程条", distribute: "分配律展开", movevisual: "移项搬家图" };
  function selectExtra(kind, el, ev){
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selPseudo = null; selFig = null; selCover = null;
    selExtra = { kind: kind, el: el };
    paintSel();
    layoutBlockBar();
    if (kind === "movevisual")
      status("已选中移项搬家图：双击「原方程 / 移项后 / 定义 / 依据」改字 · 点角标改步号 · Delete 删除");
    else
      status("已选中" + (EXTRA_NAME[kind] || "") + "：双击改字 · A−A＋ 调字号 · Delete 删除 · 点角标改步号");
  }
  // 选中页级插图：改图注 / 大小（占正文宽度）/ 位置（左右上下）/ 换图 / 删除
  function selectFig(i, el, ev){
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selPseudo = null; selExtra = null; selCover = null;
    selFig = { i: i, el: el };
    paintSel();
    layoutBlockBar();
    status("已选中插图：✎ 改图注 · A−A＋ 调大小 · 位置 / 换图 · Delete 删除");
  }
  // 选中封面某一行：A−A＋ 调这一行字号（存进 D.coverScales），双击改字
  // 与播放器同一套设计默认（A 版式的小字行放大一档；老师改过的值优先）
  var COVER_SCALE_DEF = { brand: 2, edition: 2, chapter: 2.3, no: 1.7, period: 2.5, org: 2.5 };
  function coverVariantNow(){
    var v = String(D.coverVariant || "").toUpperCase();
    if (v === "A" || v === "B") return v;
    var name = String(D.lessonName || D.title || "");
    return name.length > 6 ? "B" : "A";
  }
  function coverScaleOf(field){
    var n = Number(((D.coverScales || {})[field]));
    if (n && n > 0) return n;
    return coverVariantNow() === "A" ? (COVER_SCALE_DEF[field] || 1) : 1;
  }
  function selectCover(field, el){
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selPseudo = null; selExtra = null; selFig = null;
    selCover = { field: field, el: el };
    paintSel();
    layoutBlockBar();
    var cn = { brand: "品牌", edition: "教材版本", chapter: "章节", no: "节号", lesson: "课题",
               period: "课时", org: "单位", wm: "水印" };
    status("已选中封面「" + (cn[field] || field) + "」：A−A＋ 调字号 · 双击改字" +
           (field === "brand" ? "（品牌文字在右栏「封面信息」里改）" : ""));
  }
  // 当前页 DOM 里出现的揭示卡下标（按 reveal 数组顺序）；Shift 连选 / 多选批改都用它
  function pageRevealIds(){
    var out = [];
    Array.prototype.forEach.call(document.querySelectorAll('#body .revbox .rev-item[data-ridx]'), function(el){
      var v = +el.getAttribute('data-ridx');
      if (out.indexOf(v) < 0) out.push(v);
    });
    out.sort(function(a, b){ return a - b; });
    return out;
  }
  // 选中揭示卡：支持 Ctrl 多选 / Shift 连选，和块选择互斥
  function selectReveal(ridx, el, ev){
    ev = ev || {};
    selIdx = []; selPrimary = null; selAnchor = null; selPseudo = null; selExtra = null; selFig = null; selCover = null;
    var all = pageRevealIds();
    if (ev.shiftKey && selRevPrimary != null &&
        all.indexOf(selRevPrimary) >= 0 && all.indexOf(ridx) >= 0){
      var a = all.indexOf(selRevPrimary), b = all.indexOf(ridx);
      var lo = Math.min(a, b), hi = Math.max(a, b);
      selRevs = all.slice(lo, hi + 1);
      selRevPrimary = ridx;
    } else if (ev.ctrlKey || ev.metaKey){
      var at = selRevs.indexOf(ridx);
      if (at >= 0) selRevs.splice(at, 1); else selRevs.push(ridx);
      selRevs.sort(function(x, y){ return x - y; });
      selRevPrimary = at >= 0 ? (selRevs.length ? selRevs[selRevs.length - 1] : null) : ridx;
    } else {
      selRevs = [ridx]; selRevPrimary = ridx;
    }
    if (!selRevs.length){ clearSel(); return; }
    paintSel();
    layoutBlockBar();
    status(selRevs.length > 1
      ? "已选中 " + selRevs.length + " 条揭示：可统一改字号 / 字体 / 删除"
      : "已选中揭示卡第 " + (ridx + 1) + " 条：双击改字 · A−A＋ 调字号 · Delete 删除 · 点角标改步号");
  }
  function selectBlock(bi, el, ev){
    ev = ev || {};
    selRevs = []; selRevPrimary = null; selPseudo = null; selExtra = null; selFig = null; selCover = null;  // 选块时取消揭示卡 / 伪元素 / 整件元素 / 插图选择
    var all = pageBlockIds();
    if (ev.shiftKey && selAnchor != null &&
        all.indexOf(selAnchor) >= 0 && all.indexOf(bi) >= 0){
      var a = all.indexOf(selAnchor), b = all.indexOf(bi);
      var lo = Math.min(a, b), hi = Math.max(a, b);
      selIdx = all.slice(lo, hi + 1);
      selPrimary = bi;
    } else if (ev.ctrlKey || ev.metaKey){
      var at = selIdx.indexOf(bi);
      if (at >= 0) selIdx.splice(at, 1); else selIdx.push(bi);
      selIdx.sort(function(x, y){ return x - y; });
      selPrimary = at >= 0 ? (selIdx.length ? selIdx[selIdx.length - 1] : null) : bi;
      selAnchor = bi;
    } else {
      selIdx = [bi]; selPrimary = bi; selAnchor = bi;
    }
    if (!selIdx.length){ clearSel(); return; }
    paintSel();
    layoutBlockBar();
    status(selIdx.length > 1
      ? "已选中 " + selIdx.length + " 块：可统一改字号 / 字体 / 参考层 / 删除"
      : "已选中第 " + (bi + 1) + " 块：双击改字 · ↑↓ 调序 · Delete 删除");
  }
  // 整件元素（并列条目 / 对比卡 / 结论条 / 流程条 / 分配律 / 搬家图）的数据字段名与占拍规则：
  // 由 C# 的 DeckExtras 注册表注入（window.__novaExtras），新增元素只改注册表，这里不再抄一份
  var EXTRA_META = (window.__novaExtras || []);
  var EXTRA_KEYS = {}, EXTRA_NAME = {}, EX_META = {};
  EXTRA_META.forEach(function(e){
    EX_META[e.key] = e;               // 整项（含 fields / form / insert / del / bar）
    if (!e.editable) return;
    EXTRA_KEYS[e.key] = { list: e.data, step: e.step, scale: e.scale, font: e.font };
    EXTRA_NAME[e.key] = e.name;
  });
  // 编步顺序（正文块之后依次登场的那一串；errorPair 在揭示之后单独排）
  var EXTRA_ORDER = EXTRA_META.filter(function(e){ return e.beforeReveal; })
    .sort(function(a, b){ return a.order - b.order; });
  // 额外元素「有没有内容」与「占几拍」：与 C# 的 Beats 同一判据
  // 渲染器插件：占拍 = 数据里所有 beat 的最大值（与 C# RendererPlugins.Beats 同一算法）
  function pluginBeats(data){
    var m = 1;
    function walk(v){
      if (!v || typeof v !== "object") return;
      if (Array.isArray(v)){ v.forEach(walk); return; }
      if (v.beat != null){ var b = parseInt(v.beat, 10); if (!isNaN(b)) m = Math.max(m, b); }
      Object.keys(v).forEach(function(k){ walk(v[k]); });
    }
    walk(data);
    return Math.max(1, Math.min(12, m));
  }
  function extraHasContent(s, e){
    if (e.beats === "flow") return flowBeatsJS(s) > 0;
    if (e.beats === "move") return mvBeatsJS(s) > 0;
    var v = s[e.data];
    if (e.content === "str") return !!(v && String(v).trim());
    if (e.content === "list") return !!(v && v.length);
    return !!v;
  }
  function extraBeats(s, e){
    if (e.beats === "flow") return flowBeatsJS(s);
    if (e.beats === "move") return mvBeatsJS(s);
    // 渲染器插件：按数据里的最大 beat 算（一次渲染 + data-pbeat，逐拍显隐由播放器统一处理）
    if (e.beats === "plugin") return pluginBeats(s[e.data]);
    // 卡片网格逐卡揭示：每张卡各占一拍（与 C# 的 Beats 同一判据）
    if (e.beats === "cards"){
      var cards = s.cardGrid || [];
      return s.cardGridEach && cards.length > 1 ? Math.min(cards.length, 8) : 1;
    }
    return 1;
  }
  // 对比卡配色（与渲染器 toneCls 同一套）与插图位置（与 YAML figures.layout 同一套）
  var TONE_ORDER = ["blue", "green", "red", "amber"];
  var TONE_CN = { blue: "蓝", green: "绿", red: "红", amber: "黄" };
  // 文字颜色：只开放语义色（暗色主题自动跟随、投影对比度有保证，与 C# NormColor 同一套）
  var COLOR_ORDER = ["hot", "ok", "accent", "kw", "box", "ink"];
  var COLOR_CN = { hot: "红", ok: "绿", accent: "蓝", kw: "紫", box: "琥珀", ink: "墨" };
  var COLOR_VAR = { hot: "--hot", ok: "--ok", accent: "--accent", kw: "--kw", box: "--box-ink", ink: "--ink" };
  var FIG_LAYOUTS = ["right", "left", "top", "bottom"];
  var FIG_LAYOUT_CN = { right: "右", left: "左", top: "上", bottom: "下" };
  // 工具条按钮分组：先全部藏起来，再按选中类型放出需要的几个
  var BAR_BTNS = ["edSelEdit","edSelMinus","edSelPlus","edSelFont","edSelColor","edSelRef","edSelUp","edSelDown",
                  "edSelCopy","edSelConvert","edSelDup","edSelDel","edSelStep","edSelItemAdd","edSelItemDel",
                  "edSelToneA","edSelToneB","edSelFigLay","edSelFigSrc","edSelStpLay"];
  function showBarBtns(list){
    BAR_BTNS.forEach(function(x){
      var btn = id(x);
      if (btn) btn.style.display = list.indexOf(x) >= 0 ? "" : "none";
    });
  }
  // 工具条跟随选中元素：优先在元素上方，空间不够放到下方；右侧超出时向左顶回来
  function placeBar(rect){
    var bar = id("edBlockBar");
    if (!bar || !rect) return;
    bar.style.display = "flex";
    var w = bar.offsetWidth || 420;
    var top = rect.top - 44;
    if (top < 50) top = rect.bottom + 8;
    bar.style.left = Math.round(Math.max(206, Math.min(rect.left, window.innerWidth - w - 12))) + "px";
    bar.style.top = Math.round(top) + "px";
  }
  function layoutBlockBar(){
    var bar = id("edBlockBar");
    if (!bar) return;
    if (!editOn){ bar.style.display = "none"; return; }
    // 封面某一行：编辑 / 字号（封面文字大小以前改不了，现在每行可单独 A−A＋）
    if (selCover && selCover.el){
      showBarBtns(["edSelEdit","edSelMinus","edSelPlus"]);
      var fsC = id("edSelFs");
      if (fsC) fsC.textContent = Math.round(coverScaleOf(selCover.field) * 100) + "%";
      var edC = id("edSelEdit");
      if (edC){ edC.disabled = selCover.field === "brand"; edC.textContent = "✎ 编辑"; }
      ["edSelMinus","edSelPlus"].forEach(function(x){ var b = id(x); if (b) b.disabled = false; });
      placeBar(selCover.el.getBoundingClientRect());
      return;
    }
    // 整件元素：编辑 / 字号 / 字体 / 步号 / 删除，外加注册表声明的专属按钮。
    // 全部由 __novaExtras 派生：新增元素时这里不用改（没有 scale / font 就不显示对应按钮）。
    if (selExtra && selExtra.el){
      var mE = EX_META[selExtra.kind] || {};
      var pE = cur(), sE = pE && pE.s, kE = EXTRA_KEYS[selExtra.kind] || {};
      var listE = ["edSelEdit", "edSelCopy"];
      if (convertTargets().length) listE.push("edSelConvert");
      if (kE.scale) listE = listE.concat(["edSelMinus", "edSelPlus"]);
      if (kE.font) listE.push("edSelFont");
      listE.push("edSelStep", "edSelDel");
      var BAR_OF = { itemAdd: "edSelItemAdd", itemDel: "edSelItemDel", layout: "edSelStpLay",
                     toneA: "edSelToneA", toneB: "edSelToneB" };
      (mE.bar || []).forEach(function(b){ if (BAR_OF[b]) listE.push(BAR_OF[b]); });
      showBarBtns(listE);
      var fsE = id("edSelFs");
      if (fsE && kE.scale) fsE.textContent = Math.round((Number(sE && sE[kE.scale]) || 1) * 100) + "%";
      var fselE = id("edSelFont");
      if (fselE && document.activeElement !== fselE) fselE.value = (sE && sE[kE.font]) || "";
      var edBtnE = id("edSelEdit"); if (edBtnE){ edBtnE.disabled = false; edBtnE.textContent = "✎ 编辑"; }
      var cpBtnE = id("edSelCopy"); if (cpBtnE) cpBtnE.disabled = false;
      var cvBtnE = id("edSelConvert"); if (cvBtnE){ cvBtnE.disabled = false; cvBtnE.textContent = "转换 ▾"; }
      // 记录型元素的增删按钮文案：流程条 = 一步，其余 = 条目
      var addBtnE = id("edSelItemAdd"), delBtnE = id("edSelItemDel");
      if (addBtnE) addBtnE.textContent = selExtra.kind === "steps" ? "＋ 一步" : selExtra.kind === "cardgrid" ? "＋ 卡片" : "＋ 条目";
      if (delBtnE) delBtnE.textContent = selExtra.kind === "steps" ? "− 末步" : selExtra.kind === "cardgrid" ? "− 末卡" : "− 末条";
      // 流程条：显示当前实际生效的布局（没写 steps_layout 时 = 纵向流水线，v4 起不再按步数自动横向）
      if (selExtra.kind === "steps"){
        var layBtnE = id("edSelStpLay");
        if (layBtnE){
          var cfg = String((sE && sE.stepsLayout) || "").toLowerCase();
          var eff = cfg === "horizontal" ? "horizontal" : "vertical";
          layBtnE.textContent = "布局：" + (cfg ? "" : "自动·") + (eff === "horizontal" ? "横" : "纵");
        }
      }
      // 卡片网格：布局按钮显示揭示方式（整组 / 逐卡）
      if (selExtra.kind === "cardgrid"){
        var layCg = id("edSelStpLay");
        if (layCg) layCg.textContent = (sE && sE.cardGridEach) ? "揭示：逐卡" : "揭示：整组";
      }
      // 卡片（对比卡 / 卡片网格）：两颗色扣显示当前配色，点一下换下一个颜色
      if (selExtra.kind === "compare" || selExtra.kind === "cardgrid"){
        var cmpsE = (sE && sE[mE.data]) || [];
        var isCmpE = selExtra.kind === "compare";
        [["edSelToneA", 0, isCmpE ? "甲" : "卡1"], ["edSelToneB", 1, isCmpE ? "乙" : "卡2"]].forEach(function(t){
          var btn = id(t[0]); if (!btn) return;
          var c = cmpsE[t[1]];
          btn.disabled = !c;
          btn.textContent = t[2] + "·" + (c ? (TONE_CN[c.tone] || "蓝") : "—");
        });
      }
      placeBar(selExtra.el.getBoundingClientRect());
      return;
    }
    // 页级插图：图注 / 大小 / 位置 / 换图 / 删除
    if (selFig && selFig.el){
      var pgF = cur(), fgF = pgF && (pgF.s.figures || [])[selFig.i];
      var fsF = id("edSelFs");
      if (fsF) fsF.textContent = Math.round((Number(fgF && fgF.width) || 0.3) * 100) + "%";
      showBarBtns(["edSelEdit","edSelCopy","edSelMinus","edSelPlus","edSelFigLay","edSelFigSrc","edSelDel"]);
      var edBtnF = id("edSelEdit"); if (edBtnF){ edBtnF.disabled = false; edBtnF.textContent = "✎ 图注"; }
      var cpBtnF = id("edSelCopy"); if (cpBtnF) cpBtnF.disabled = false;
      var layBtn = id("edSelFigLay");
      if (layBtn){
        var layF = String((fgF && fgF.layout) || "right").toLowerCase();
        layBtn.textContent = "位置：" + (FIG_LAYOUT_CN[layF] || "右");
      }
      placeBar(selFig.el.getBoundingClientRect());
      return;
    }
    // 「学生做」条 / 讲解提示：只给 编辑 + 删除
    if (selPseudo && selPseudo.el){
      showBarBtns(["edSelEdit","edSelDel"]);
      ["edSelEdit","edSelDel"].forEach(function(x){
        var btn = id(x); if (btn) btn.disabled = false;
      });
      var edBtnP = id("edSelEdit"); if (edBtnP) edBtnP.textContent = "✎ 编辑";
      placeBar(selPseudo.el.getBoundingClientRect());
      return;
    }
    // 揭示卡选中：显示 编辑 / 字号 / 字体 / 删除；隐藏 参考层 / 上下移 / 复制
    if (selRevs.length){
      var revEl = document.querySelector('.rev-item[data-ridx="' + selRevPrimary + '"]');
      if (!revEl){ bar.style.display = "none"; return; }
      var p0 = cur();
      var r0 = p0 && (p0.s.reveal || [])[selRevPrimary];
      var fs = id("edSelFs");
      if (fs) fs.textContent = selRevs.length > 1 ? (selRevs.length + " 条") :
        (Math.round((Number(r0 && r0.scale) || 1) * 100) + "%");
      var fsel = id("edSelFont");
      if (fsel && document.activeElement !== fsel) fsel.value = (r0 && r0.font) || "";
      showBarBtns(["edSelUp","edSelDown","edSelEdit","edSelCopy","edSelConvert","edSelMinus","edSelPlus","edSelFont","edSelColor","edSelDel"]);
      // 多选时「编辑」「换序」禁用（只能单条就地改字 / 单条换序）
      var edBtn = id("edSelEdit"); if (edBtn){ edBtn.disabled = selRevs.length > 1; edBtn.textContent = "✎ 编辑"; }
      var colBtnR = id("edSelColor");
      if (colBtnR){ var ccR = currentColor(); colBtnR.textContent = "A 色" + (ccR ? "·" + COLOR_CN[ccR] : "") + " ▾"; }
      var cpBtn = id("edSelCopy"); if (cpBtn) cpBtn.disabled = false;
      var cvBtn = id("edSelConvert"); if (cvBtn){ cvBtn.disabled = false; cvBtn.textContent = "转换 ▾"; }
      var rvCount = p0 ? (p0.s.reveal || []).length : 0;
      var upB = id("edSelUp"), dnB = id("edSelDown");
      if (upB) upB.disabled = selRevs.length > 1 || selRevPrimary <= 0;
      if (dnB) dnB.disabled = selRevs.length > 1 || selRevPrimary >= rvCount - 1;
      placeBar(revEl.getBoundingClientRect());
      return;
    }
    // 块选中
    if (!selIdx.length || selPrimary == null){ bar.style.display = "none"; return; }
    var el = blockFirstEl(selPrimary);
    if (!el){ bar.style.display = "none"; return; }
    var p = cur(), multi = selIdx.length > 1;
    var b = selectedBlockData();
    var fs = id("edSelFs");
    if (fs) fs.textContent = multi ? (selIdx.length + " 块") :
      Math.round((Number(b && b.scale) || 1) * 100) + "%";
    var fsel = id("edSelFont");
    if (fsel && document.activeElement !== fsel) fsel.value = (b && b.font) || "";
    var cvList = convertTargets();
    var barList = ["edSelUp","edSelDown","edSelCopy","edSelDup","edSelEdit","edSelMinus","edSelPlus","edSelFont","edSelColor","edSelDel"];
    if (cvList.length) barList.splice(2, 0, "edSelConvert");
    showBarBtns(barList);
    var edBtnB = id("edSelEdit"); if (edBtnB) edBtnB.textContent = "✎ 编辑";
    var colBtnB = id("edSelColor");
    if (colBtnB){ var ccB = currentColor(); colBtnB.textContent = "A 色" + (ccB ? "·" + COLOR_CN[ccB] : "") + " ▾"; }
    ["edSelEdit", "edSelUp", "edSelDown", "edSelDup"].forEach(function(x){
      var btn = id(x); if (btn) btn.disabled = multi;
    });
    var cvB = id("edSelConvert"); if (cvB){ cvB.disabled = multi || !cvList.length; cvB.textContent = "转换 ▾"; }
    placeBar(el.getBoundingClientRect());
  }
  function selectedBlockData(){
    var p = cur();
    if (!p || selPrimary == null) return null;
    return (p.s.blocks || [])[selPrimary] || null;
  }
  function blkStyleCss(b){
    var css = [];
    var z = Number(b && b.scale);
    if (z && Math.abs(z - 1) > 0.005) css.push("zoom:" + z);
    var f = String((b && b.font) || "").replace(/[^A-Za-z0-9 ]/g, "");
    if (f) css.push("font-family:'" + f + "',serif");
    var col = String((b && b.color) || "").toLowerCase();
    if (COLOR_VAR[col]){
      css.push("color:var(" + COLOR_VAR[col] + ")");
      // 揭示卡正文自带 color:var(--ok-ink)：在卡片上换掉这个变量，卡内文字才跟着变
      css.push("--ok-ink:var(" + COLOR_VAR[col] + ")");
    }
    return css.join(";");
  }
  function applyBlockVisual(bi, b){
    var el = blockFirstEl(bi);
    if (!el) return;
    var css = blkStyleCss(b);
    if (css) el.setAttribute("style", css); else el.removeAttribute("style");
  }
  // 播放器的滚动发生在 #stage 里（body 是 overflow:hidden），重绘前记住、重绘后还原
  function scrollSnapshot(){
    var st = id("stage");
    return { x: st ? st.scrollLeft : 0, y: st ? st.scrollTop : 0 };
  }
  function scrollRestore(sc){
    var st = id("stage");
    if (st){ st.scrollLeft = sc.x; st.scrollTop = sc.y; }
  }
  // 对每一块选中块做同一件事；改字号/字体直接在 DOM 上生效（不重绘，不滚回顶部，工具条不丢）
  function updateSelected(fn, reflow){
    var p = cur(); if (!p || !selIdx.length) return;
    var ids = selIdx.slice(), primary = selPrimary;
    finishEdit();
    pushUndo();
    ids.forEach(function(bi){
      var b = (p.s.blocks || [])[bi];
      if (b) fn(b, bi);
    });
    if (reflow){
      var sc = scrollSnapshot();
      E.render(true);
      markBlocks();
      scrollRestore(sc);
      setTimeout(function(){ scrollRestore(sc); layoutGrips(); layoutBlockBar(); }, 160);
    } else {
      ids.forEach(function(bi){ applyBlockVisual(bi, (p.s.blocks || [])[bi]); });
      layoutGrips();
    }
    selIdx = ids.slice();
    selPrimary = primary;
    paintSel();
    layoutBlockBar();
  }
  function moveSelected(dir){
    // 揭示卡：数组顺序 = 显示顺序，↑/↓ 直接交换两条（步号排在流程之后会自动重排）
    if (selRevs.length){
      if (selRevs.length !== 1){ status("多选时不支持换序：选中一条再上移 / 下移"); return; }
      moveReveal(selRevs[0], dir);
      return;
    }
    if (selIdx.length !== 1){ status("多选时不支持上下移动"); return; }
    var p = cur(); if (!p || selPrimary == null) return;
    var el = blockFirstEl(selPrimary); if (!el) return;
    var ids = containerBlockIds(el.parentElement);
    var pos = ids.indexOf(selPrimary);
    var to = pos + dir;
    if (pos < 0 || to < 0 || to >= ids.length){
      status(dir < 0 ? "已经是本栏第一块" : "已经是本栏最后一块"); return;
    }
    finishEdit();
    pushUndo();
    var blocks = p.s.blocks || [];
    var aBlk = blocks[selPrimary], bBlk = blocks[ids[to]];
    var aStep = aBlk ? (aBlk.step | 0) : 0, bStep = bBlk ? (bBlk.step | 0) : 0;
    var picks = ids.map(function(k){ return blocks[k]; });
    var moved = picks.splice(pos, 1)[0];
    picks.splice(to, 0, moved);
    ids.forEach(function(k, n){ blocks[k] = picks[n]; });
    // 步号跟着「位置」走：上下移后讲课顺序与排版顺序保持一致（不然会出现「第 2 行标着①」）
    if (aBlk && bBlk && aStep > 0 && bStep > 0){ aBlk.step = bStep; bBlk.step = aStep; }
    clearSel();
    relayout(E.pageIndex());
    status("已调整顺序（步号已跟着位置互换）");
  }
  function duplicateSelected(){
    if (selIdx.length !== 1){ status("多选时不支持复制"); return; }
    var p = cur(); if (!p || selPrimary == null) return;
    var blocks = p.s.blocks || [];
    if (!blocks[selPrimary]) return;
    finishEdit();
    pushUndo();
    blocks.splice(selPrimary + 1, 0, JSON.parse(JSON.stringify(blocks[selPrimary])));
    clearSel();
    relayout(E.pageIndex());
    status("已复制这一块");
  }
  // ── 跨页复制 / 粘贴：块 / 整件元素 / 揭示卡 / 插图 / 整页都能进剪贴板，翻到任意页粘贴 ──
  function setClip(c){ clip = c; updatePasteBtn(); }
  function copySelected(){
    if (selExtra && selExtra.kind){ copyExtraToClip(selExtra.kind); return; }
    if (selFig){ copyFigureToClip(); return; }
    if (selRevs.length){ copyRevealToClip(); return; }
    if (selIdx.length){ copyBlocksToClip(); return; }
    status("先选中要复制的内容（块 / 整件元素 / 揭示卡 / 插图）");
  }
  function copyBlocksToClip(){
    var p = cur(); if (!p) return;
    var blocks = p.s.blocks || [];
    var items = selIdx.slice().sort(function(a, b){ return a - b; })
      .map(function(bi){ return blocks[bi]; }).filter(Boolean)
      .map(function(b){ return JSON.parse(JSON.stringify(b)); });
    if (!items.length){ status("先选中要复制的块"); return; }
    setClip({ type: "blocks", items: items });
    status("已复制 " + items.length + " 块，翻到别的页点「粘贴」");
  }
  function copyExtraToClip(kind){
    var p = cur(), k = EXTRA_KEYS[kind];
    if (!p || !k) return;
    var v = p.s[k.list];
    if (v == null){ status("这一页没有「" + (EXTRA_NAME[kind] || kind) + "」可复制"); return; }
    setClip({ type: "extra", key: kind, data: JSON.parse(JSON.stringify(v)) });
    status("已复制「" + (EXTRA_NAME[kind] || kind) + "」，翻到别的页点「粘贴」");
  }
  function copyRevealToClip(){
    var p = cur(); if (!p) return;
    var list = p.s.reveal || [];
    var picks = selRevs.slice().sort(function(a, b){ return a - b; })
      .map(function(i){ return list[i]; }).filter(Boolean)
      .map(function(r){ return JSON.parse(JSON.stringify(r)); });
    if (!picks.length){ status("先选中要复制的揭示卡"); return; }
    setClip({ type: "reveal", items: picks });
    status("已复制 " + picks.length + " 张揭示卡，翻到别的页点「粘贴」");
  }
  function copyFigureToClip(){
    var p = cur(); if (!p || !selFig) return;
    var f = (p.s.figures || [])[selFig.i];
    if (!f){ status("先选中要复制的插图"); return; }
    setClip({ type: "figure", data: JSON.parse(JSON.stringify(f)) });
    status("已复制插图，翻到别的页点「粘贴」");
  }
  function pasteClip(where){
    if (!clip){ status("剪贴板里还没有复制的内容"); return; }
    var p = cur(); if (!p) return;
    finishEdit(); pushUndo();
    if (clip.type === "page") pastePage();
    else if (clip.type === "extra") pasteExtra(p);
    else if (clip.type === "reveal") pasteReveal(p, where || "end");
    else if (clip.type === "figure") pasteFigure(p);
    else pasteBlocks(p, where || "after");
  }
  // where：after = 选中块之后（默认）/ start = 页首 / end = 页末
  function pasteBlocks(p, where){
    var blocks = p.s.blocks || (p.s.blocks = []);
    var at = blocks.length;
    if (where === "start") at = 0;
    else if (where !== "end"){
      if (lastBlockPage === E.pageIndex() && lastBlock != null && lastBlock >= 0 && lastBlock < blocks.length)
        at = lastBlock + 1;
      else if (selPrimary != null && selPrimary >= 0 && selPrimary < blocks.length)
        at = selPrimary + 1;
    }
    // 粘贴进来的块步号先置 0，交给 renumberSlide 统一补到末尾（之后可用角标改号）
    var clones = clip.items.map(function(b){ var c = JSON.parse(JSON.stringify(b)); c.step = 0; return c; });
    Array.prototype.splice.apply(blocks, [at, 0].concat(clones));
    lastBlock = at + clones.length - 1;
    lastBlockPage = E.pageIndex();
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    // 粘贴后选中并滚到新块，老师能立刻看到「粘到哪了」
    var idxs = [];
    for (var q = 0; q < clones.length; q++) idxs.push(at + q);
    selIdx = idxs.slice(); selPrimary = idxs[0];
    paintSel(); layoutBlockBar();
    var el = blockFirstEl(at);
    if (el) try { el.scrollIntoView({ block: "center" }); } catch(e){}
    status("已粘贴 " + clones.length + " 块" +
      (at > 0 && at < blocks.length
        ? "（插在第 " + at + " 块之后；步号与排版不一致时点顶栏「重排步号」）"
        : "（已选中：可拖动 / ↑↓ / 改步号调位置）"));
  }
  function pasteExtra(p){
    var kind = clip.key, k = EXTRA_KEYS[kind];
    if (!k){ status("这个元素不支持粘贴"); return; }
    var old = p.s[k.list];
    var occupied = old != null && !(Array.isArray(old) && old.length === 0);
    p.s[k.list] = JSON.parse(JSON.stringify(clip.data));
    if (k.step) p.s[k.step] = 0;
    renumberSlide(p.s);
    relayout(E.pageIndex());
    var el = document.querySelector('[data-edx="' + kind + '"]');
    if (el) selectExtra(kind, el, {});
    status("已粘贴「" + (EXTRA_NAME[kind] || kind) + "」" + (occupied ? "（替换了本页原有的）" : "") +
           "：点工具条「# 步号」可调动位置");
  }
  function pasteReveal(p, where){
    var list = p.s.reveal || (p.s.reveal = []);
    var at = list.length;
    if (where === "start") at = 0;
    else if (where !== "end" && selRevs.length) at = Math.max.apply(null, selRevs) + 1;
    var items = clip.items.map(function(r){ var c = JSON.parse(JSON.stringify(r)); c.step = 0; return c; });
    Array.prototype.splice.apply(list, [at, 0].concat(items));
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    selRevs = [];
    for (var i = 0; i < items.length; i++) selRevs.push(at + i);
    selRevPrimary = selRevs[0];
    paintSel(); layoutBlockBar();
    status("已粘贴 " + items.length + " 张揭示卡（可用 ↑↓ 调顺序）");
  }
  function pasteFigure(p){
    var figs = p.s.figures || (p.s.figures = []);
    figs.push(JSON.parse(JSON.stringify(clip.data)));
    renumberSlide(p.s);
    relayout(E.pageIndex());
    var i = figs.length - 1;
    var el = document.querySelector('figure.fig[data-fig="' + i + '"]');
    if (el) selectFig(i, el, {});
    status("已粘贴插图（工具条可改大小 / 左右上下位置）");
  }
  function pastePage(){
    var p = cur(); if (!p) return;
    var fresh = JSON.parse(JSON.stringify(clip.slide));
    fresh.title = (fresh.title || "页面") + "（副本）";
    p.c.slides.splice(p.si + 1, 0, fresh);
    relayout(E.pageIndex() + 1);
    status("已粘贴整页（在当前页之后）");
  }
  // 按**排版顺序**重编本页步号：把步号全部清零交给 renumberSlide 重新分配。
  // 粘贴 / 拖动改变视觉顺序后，步号若仍按旧顺序就会「第 2 行标着①」——点这个按钮一键对齐。
  function resequencePage(){
    var p = cur(); if (!p) return;
    finishEdit(); pushUndo();
    var s = p.s;
    (s.blocks || []).forEach(function(b){ if (b) b.step = 0; });
    if (s.widgetStep) s.widgetStep = 0;
    EXTRA_ORDER.forEach(function(e){ if (e.step) s[e.step] = 0; });
    if (s.errorPairStep) s.errorPairStep = 0;
    (s.reveal || []).forEach(function(r){ if (r) r.step = 0; });
    renumberSlide(s);
    clearSel();
    relayout(E.pageIndex());
    status("已按排版顺序重编本页步号（共 " + (s.stepCount | 0) + " 步）");
  }
  // ── 转换元素性质（复用课件素材）：只做「内容能对上」的转换 ──
  // 文本类互通：段落 / 重点框 / 例题 / 揭示卡 / 要点列表↔并列条目 / 结论条；
  // 卡片类：卡片网格↔对比卡（正好 2 张）。表格不参与（跨列 / 高亮 / 对齐无法映射，转了会画坏）。
  function convertTargets(){
    var p = cur(); if (!p) return [];
    var s = p.s;
    if (selExtra && selExtra.kind){
      var kind = selExtra.kind;
      if (kind === "items") return [{ id: "items>text", label: "→ 要点列表（正文块）" }];
      if (kind === "footer") return [{ id: "footer>text", label: "→ 段落（正文块）" }];
      if (kind === "cardgrid" && (s.cardGrid || []).length === 2) return [{ id: "cardgrid>compare", label: "→ 对比卡（2 张）" }];
      if (kind === "compare") return [{ id: "compare>cardgrid", label: "→ 卡片网格" }];
      return [];
    }
    if (selRevs.length) return [{ id: "reveal>text", label: "→ 正文块（" + selRevs.length + " 条）" }];
    if (selIdx.length !== 1) return [];
    var b = (s.blocks || [])[selPrimary]; if (!b) return [];
    var t = String(b.type || "text").toLowerCase();
    var bullets = t === "text" && String(b.style || "bullets").toLowerCase() === "bullets" && (b.items || []).length > 0;
    if (t === "text"){
      var out = [];
      if (bullets) out.push({ id: "text>items", label: "→ 并列条目" });
      out.push({ id: "text>box", label: "→ 重点框" });
      out.push({ id: "text>problem", label: "→ 例题" });
      out.push({ id: "text>reveal", label: "→ 揭示卡" });
      if (!bullets) out.push({ id: "text>footer", label: "→ 结论条" });
      return out;
    }
    if (t === "box") return [{ id: "box>text", label: "→ 段落" }, { id: "box>problem", label: "→ 例题" }, { id: "box>reveal", label: "→ 揭示卡" }];
    if (t === "problem") return [{ id: "problem>text", label: "→ 段落" }, { id: "problem>box", label: "→ 重点框" }, { id: "problem>reveal", label: "→ 揭示卡" }];
    return [];
  }
  function blockPlain(b){
    if (!b) return "";
    if (b.text && String(b.text).trim()) return String(b.text);
    var arr = b.items || [];
    return arr.length ? arr.join("\n") : "";
  }
  function runConvert(id){
    var p = cur(); if (!p) return;
    var s = p.s;
    var parts = String(id).split(">"), from = parts[0], to = parts[1];
    finishEdit(); pushUndo();
    var blocks = s.blocks || (s.blocks = []);
    if (from === "reveal"){
      var picked = selRevs.slice().sort(function(a, b){ return a - b; });
      var texts = [];
      picked.forEach(function(ri){ var r = (s.reveal || [])[ri]; if (r && String(r.content || "").trim()) texts.push(String(r.content)); });
      if (!texts.length){ status("选中的揭示卡是空的，没有可转换的内容"); return; }
      blocks.push(texts.length > 1
        ? { type: "text", style: "bullets", items: texts, step: 0 }
        : { type: "text", style: "paragraph", text: texts[0], step: 0 });
      for (var i2 = picked.length - 1; i2 >= 0; i2--) (s.reveal || []).splice(picked[i2], 1);
      renumberSlide(s); clearSel(); relayout(E.pageIndex());
      status("已把 " + texts.length + " 条揭示卡转成正文块（现在可拖到任意位置）");
      return;
    }
    if (from === "items"){
      var rows = (s.items || []).map(function(x){ var q = splitItem(x); return q.tag ? q.tag + "：" + q.text : q.text; });
      if (!rows.length){ status("并列条目是空的"); return; }
      blocks.push({ type: "text", style: "bullets", items: rows, step: 0 });
      s.items = null; s.itemsStep = 0;
      renumberSlide(s); clearSel(); relayout(E.pageIndex());
      status("已把并列条目转成要点列表");
      return;
    }
    if (from === "footer"){
      var ft = String(s.footer || "").trim();
      if (!ft){ status("结论条是空的"); return; }
      blocks.push({ type: "text", style: "paragraph", text: ft, step: 0 });
      s.footer = null; s.footerStep = 0;
      renumberSlide(s); clearSel(); relayout(E.pageIndex());
      status("已把结论条转成段落");
      return;
    }
    if (from === "cardgrid"){
      if ((s.cardGrid || []).length !== 2){ status("只有正好 2 张卡片才能转成对比卡"); return; }
      s.compare = s.cardGrid.slice(0, 2);
      s.compareStep = s.cardGridStep | 0;
      s.compareScale = s.cardGridScale; s.compareFont = s.cardGridFont;
      s.cardGrid = null; s.cardGridStep = 0; s.cardGridVs = false; s.cardGridEach = false;
      renumberSlide(s); clearSel(); relayout(E.pageIndex());
      status("已转成对比卡");
      return;
    }
    if (from === "compare"){
      if ((s.compare || []).length !== 2) return;
      s.cardGrid = s.compare.slice(0, 2);
      s.cardGridVs = true;
      s.cardGridStep = s.compareStep | 0;
      s.cardGridScale = s.compareScale; s.cardGridFont = s.compareFont;
      s.compare = null; s.compareStep = 0;
      renumberSlide(s); clearSel(); relayout(E.pageIndex());
      status("已转成卡片网格（可再加卡片）");
      return;
    }
    if (selIdx.length !== 1) return;
    var bi = selPrimary, b = blocks[bi]; if (!b) return;
    if (to === "reveal"){
      var content = blockPlain(b);
      if (!content){ status("这一块没有文字，不能转成揭示卡"); return; }
      (s.reveal || (s.reveal = [])).push({ content: content, step: 0 });
      blocks.splice(bi, 1);
      renumberSlide(s); clearSel(); relayout(E.pageIndex());
      status("已转成揭示卡（排在正文之后，按拍揭示）");
      return;
    }
    if (to === "items"){
      var its = (b.items || []).slice();
      if (!its.length && b.text) its = String(b.text).split(/\r?\n/).filter(function(x){ return x.trim(); });
      if (!its.length){ status("这一块没有条目内容"); return; }
      s.items = (s.items || []).concat(its);
      blocks.splice(bi, 1);
      renumberSlide(s); clearSel(); relayout(E.pageIndex());
      status("已转成并列条目（可逐条编辑）");
      return;
    }
    if (to === "footer"){
      var txt = blockPlain(b);
      if (!txt){ status("这一块没有文字"); return; }
      s.footer = txt; s.footerStep = 0;
      blocks.splice(bi, 1);
      renumberSlide(s); clearSel(); relayout(E.pageIndex());
      status("已转成结论条");
      return;
    }
    if (to === "text"){
      b.type = "text";
      b.style = "paragraph";
      if ((b.items || []).length && !b.text) b.text = b.items.join("\n");
      b.items = [];
    } else if (to === "box"){
      b.type = "box";
      if (!String(b.caption || "").trim()) b.caption = "重点";
      // box 只投影 items：正文留在 text 里的话，保存重开后框是空的
      if (!(b.items || []).length && String(b.text || "").trim()){
        b.items = String(b.text).split(/\n+/).map(function(x){ return x.trim(); }).filter(Boolean);
        b.text = "";
      }
    } else if (to === "problem"){
      if (!String(b.text || "").trim()) b.text = blockPlain(b);
      b.type = "problem";
      b.style = "paragraph";
      b.items = [];
      if (!String(b.badge || "").trim()) b.badge = "例";
    }
    renumberSlide(s); clearSel(); relayout(E.pageIndex());
    status("已转换为「" + ({ text: "段落", box: "重点框", problem: "例题" })[to] + "」");
  }
  function openConvertMenu(){
    var menu = id("edConvertMenu"); if (!menu) return;
    var list = convertTargets();
    if (!list.length){ status("当前选中的元素没有可转换的类型"); return; }
    menu.innerHTML = list.map(function(t){
      return '<button data-cv="' + attr(t.id) + '">' + esc(t.label) + '</button>';
    }).join("");
    var btn = id("edSelConvert");
    var r = btn ? btn.getBoundingClientRect() : { left: 240, bottom: 80 };
    menu.style.left = Math.round(Math.min(r.left, window.innerWidth - 230)) + "px";
    menu.style.top = Math.round(r.bottom + 6) + "px";
    menu.style.display = "block";
  }
  function updatePasteBtn(){
    var pb = id("edPaste"); if (!pb) return;
    var label = "粘贴";
    if (clip){
      if (clip.type === "blocks") label = "粘贴 " + clip.items.length + " 块";
      else if (clip.type === "page") label = "粘贴整页";
      else if (clip.type === "extra") label = "粘贴「" + (EXTRA_NAME[clip.key] || clip.key) + "」";
      else if (clip.type === "reveal") label = "粘贴 " + clip.items.length + " 张揭示";
      else label = "粘贴插图";
    }
    pb.disabled = !clip;
    pb.textContent = label;
  }
  // ── 插入元素：正文块 / 揭示卡 + 注册表里声明了 insert 的整件元素 ──
  var INSERT_KINDS = [
    ["文字段落", "text"], ["要点框", "box"], ["例题", "problem"],
    ["图片", "image"], ["视频", "video"], ["音频", "audio"], ["几何图", "geo"], ["外部教具", "embed"], ["揭示卡", "reveal"]
  ];
  EXTRA_META.forEach(function(e){
    if (String(e.insert || "").length) INSERT_KINDS.push([e.name + "（" + e.key + "）", e.key]);
  });
  function insertBlock(kind){
    var p = cur(); if (!p) return;
    // 外部教具（包间）：选一份自包含 HTML，由 C# 拷进 assets/教具/ 并把正文回传给编辑页
    if (kind === "embed"){ pickEmbedHtml(); return; }
    // 整件元素：初始数据 / 能否插入 / 是否追加，全部来自注册表
    var mIns = EX_META[kind];
    if (mIns && String(mIns.insert || "").length){
      if (mIns.insertMode !== "append" && extraHasContent(p.s, mIns)){
        status("这一页已经有" + mIns.name + "了：双击画面改字即可");
        return;
      }
      var val;
      try { val = JSON.parse(mIns.insert); } catch(e){ status("插入数据有误，已取消"); return; }
      finishEdit(); pushUndo();
      if (mIns.insertMode === "append") p.s[mIns.data] = (p.s[mIns.data] || []).concat(val);
      else p.s[mIns.data] = val;
      renumberSlide(p.s);
      relayout(E.pageIndex());
      var exEl = document.querySelector('[data-edx="' + kind + '"]');
      if (exEl) selectExtra(kind, exEl, {});
      status("已插入" + mIns.name + "：双击改字 · 点角标设第几步");
      return;
    }
    if (kind === "reveal"){
      finishEdit(); pushUndo();
      p.s.reveal = p.s.reveal || [];
      p.s.reveal.push({ content: "在这里写揭示内容", step: 0, scale: 1, font: "" });
      renumberSlide(p.s);
      relayout(E.pageIndex());
      var nr = (p.s.reveal || []).length - 1;
      selRevs = [nr]; selRevPrimary = nr;
      paintSel(); layoutBlockBar();
      status("已插入一条揭示卡：双击改内容 · 点角标设第几步");
      return;
    }
    var blocks = p.s.blocks || (p.s.blocks = []);
    finishEdit(); pushUndo();
    var b;
    if (kind === "text") b = { type: "text", style: "bullets", items: ["在这里输入要点"], step: 0 };
    else if (kind === "box") b = { type: "box", caption: "要点", items: ["第一条"], step: 0 };
    else if (kind === "problem") b = { type: "problem", text: "（在这里写题干）", step: 0 };
    else if (kind === "image" || kind === "video" || kind === "audio")
      b = { type: kind, src: "", caption: "", step: 0 };
    else if (kind === "geo")
      b = { type: "geo", caption: "", step: 0,
            shapes: [{ type: "segment", pts: [[22, 72], [78, 72]], labels: ["A", "B"], step: 1 }], marks: [] };
    else return;
    blocks.push(b);
    renumberSlide(p.s);
    var idx = blocks.length - 1;
    relayout(E.pageIndex());
    selIdx = [idx]; selPrimary = idx;
    paintSel(); layoutBlockBar();
    var el = blockFirstEl(idx);
    if (el) try { el.scrollIntoView({ block: "center" }); } catch(e){}
    status("已插入「" + kind + "」：双击改内容 · 用角标设第几步");
  }
  function deleteSelected(){
    if (selCover){ status("封面文字不能删除；不需要就在右栏「封面信息」里清空"); return; }
    var p = cur(); if (!p) return;
    // 删页级插图
    if (selFig){ deleteFig(); return; }
    // 删整件元素：置空方式来自注册表（null / emptyList / emptyText）
    if (selExtra && selExtra.kind){
      var kindD = selExtra.kind, mD = EX_META[kindD] || {};
      finishEdit(); pushUndo();
      if (mD.del === "null") p.s[mD.data] = null;
      else if (mD.del === "emptyText") p.s[mD.data] = "";
      else p.s[mD.data] = [];
      p.s[mD.step] = 0;
      renumberSlide(p.s);
      clearSel();
      relayout(E.pageIndex());
      status("已删除" + (mD.name || "元素") + "（可用「＋插入」再加回来）");
      return;
    }
    // 删「学生做」条
    if (selPseudo && selPseudo.el && selPseudo.kind === "task"){
      finishEdit(); pushUndo();
      p.s.do = "";
      clearSel();
      relayout(E.pageIndex());
      status("已删除「学生做」条");
      return;
    }
    // 删揭示卡（支持多选一起删）
    if (selRevs.length){
      var list = p.s.reveal || [];
      var ids = selRevs.slice().sort(function(a, b){ return b - a; });
      finishEdit(); pushUndo();
      ids.forEach(function(ridx){ if (ridx >= 0 && ridx < list.length) list.splice(ridx, 1); });
      renumberSlide(p.s);
      clearSel();
      relayout(E.pageIndex());
      status("已删除 " + ids.length + " 条揭示");
      return;
    }
    if (!selIdx.length) return;
    var blocks = p.s.blocks || [];
    var ids = selIdx.slice().sort(function(a, b){ return b - a; });
    if (blocks.length - ids.length <= 0){ status("至少保留一块"); return; }
    finishEdit();
    pushUndo();
    ids.forEach(function(bi){ if (bi >= 0 && bi < blocks.length) blocks.splice(bi, 1); });
    clearSel();
    relayout(E.pageIndex());
    status("已删除 " + ids.length + " 块");
  }
  function editSelected(){
    // 封面某一行：就地改字（品牌走右栏）
    if (selCover && selCover.el){ startCoverField(selCover.el); return; }
    // 页级插图：编辑图注
    if (selFig){ startFigCaption(); return; }
    // 整件元素：编辑它的主字段（目标是注册表里的 EditorMain，逗号分隔按顺序取第一个存在的）
    if (selExtra && selExtra.kind){
      var exEl = selExtra.el, mEdit = EX_META[selExtra.kind] || {}, tgt = null;
      var parts = String(mEdit.main || "").split(",");
      for (var pi = 0; pi < parts.length && !tgt; pi++){
        var q = parts[pi].trim();
        if (!q) continue;
        // 元素本身就是那个节点时（如结论条的 .cmp-foot）closest/自身也算
        tgt = (exEl.matches && exEl.matches(q)) ? exEl : exEl.querySelector(q);
      }
      if (!tgt) tgt = exEl;
      startExtraField(tgt, null);
      return;
    }
    // 「学生做」条：就地改字
    if (selPseudo && selPseudo.el && selPseudo.kind === "task"){
      var p6 = cur(); if (!p6) return;
      var el6 = selPseudo.el;
      var span = el6.querySelector("span") || el6;
      span.innerHTML = rich(p6.s.do || "");
      beginEdit(span, function(v){ p6.s.do = v; }, null, false);
      return;
    }
    // 揭示卡：双击内容即可改字，这里也走同一条路（仅单条）
    if (selRevs.length === 1){
      var ridx2 = selRevs[0];
      var revEl = document.querySelector('.rev-item[data-ridx="' + ridx2 + '"]');
      if (revEl){
        var rbody = revEl.querySelector(".rev-body");
        if (rbody){
          var p2 = cur();
          var list2 = (p2 && p2.s.reveal) || [];
          if (list2[ridx2]){
            rbody.innerHTML = rich(list2[ridx2].content || "");
            beginEdit(rbody, function(v){ list2[ridx2].content = v; }, null, false);
          }
        }
      }
      return;
    }
    if (selRevs.length > 1){ status("多选时不能逐条改字：双击想改的那一条即可"); return; }
    if (selIdx.length !== 1){ status("双击要改的那一块即可编辑文字"); return; }
    var el = blockFirstEl(selPrimary);
    if (!el) return;
    var atom = el.querySelector(ATOMS) || el;
    var r = atom.getBoundingClientRect();
    var fake = { target: atom, preventDefault: function(){}, stopPropagation: function(){},
                 clientX: r.left + r.width / 2, clientY: r.top + r.height / 2 };
    startBlock(el, atom, fake);
  }
  // 整件元素的块级字号 / 字体：写进 itemsScale / compareScale / footerScale（渲染器用 zoom 应用）
  // 直接在 DOM 上改样式，不整页重绘——重绘会换掉元素，选中框和工具条就丢了
  function applyExtraVisual(kind){
    var p = cur(); if (!p) return;
    var k = EXTRA_KEYS[kind]; if (!k) return;
    var el = document.querySelector('[data-edx="' + kind + '"]');
    if (!el) return;
    if (selExtra && selExtra.kind === kind) selExtra.el = el;
    var css = blkStyleCss({ scale: p.s[k.scale], font: p.s[k.font] });
    if (css) el.setAttribute("style", css); else el.removeAttribute("style");
  }
  function reselectExtra(kind){
    var el = document.querySelector('[data-edx="' + kind + '"]');
    if (el){ selExtra = { kind: kind, el: el }; selFig = null; paintSel(); }
    else clearSel();
    layoutBlockBar();
  }
  function bumpExtraScale(kind, d){
    var p = cur(); if (!p) return;
    var k = EXTRA_KEYS[kind]; if (!k) return;
    finishEdit(); pushUndo();
    var z = Number(p.s[k.scale] || 1);
    p.s[k.scale] = Math.max(0.6, Math.min(2, Math.round((z + d) * 100) / 100));
    applyExtraVisual(kind);
    layoutBlockBar();
    status((EXTRA_NAME[kind] || "") + "字号 " + Math.round(p.s[k.scale] * 100) + "%");
  }
  function setExtraFont(kind, f){
    var p = cur(); if (!p) return;
    var k = EXTRA_KEYS[kind]; if (!k) return;
    finishEdit(); pushUndo();
    p.s[k.font] = f || "";
    applyExtraVisual(kind);
    layoutBlockBar();
    status((f ? "字体：" + f : "字体：默认") + "（" + (EXTRA_NAME[kind] || "") + "）");
  }
  // 整件元素改结构（配色 / 条目增删）必须重绘，重绘后把选中还原回来
  function rerenderExtra(kind, msg){
    var sc = scrollSnapshot();
    E.render(true); markBlocks(); scrollRestore(sc);
    setTimeout(function(){
      scrollRestore(sc); layoutGrips(); layoutSteps(); reselectExtra(kind);
    }, 120);
    if (msg) status(msg);
  }
  // 卡片配色：点一下按 蓝 → 绿 → 红 → 黄 → 蓝 循环（对比卡 / 卡片网格共用，按注册表数据字段取列表）
  function cycleTone(ci){
    var p = cur(); if (!p) return;
    var kind = selExtra && selExtra.kind, m = EX_META[kind] || {};
    var list = (m.data && p.s[m.data]) || [];
    var c = list[ci]; if (!c) return;
    finishEdit(); pushUndo();
    var at = TONE_ORDER.indexOf(String(c.tone || "blue"));
    c.tone = TONE_ORDER[(at + 1) % TONE_ORDER.length];
    var label = kind === "compare" ? "对比卡第 " + (ci === 0 ? "一" : "二") + "张" : "第 " + (ci + 1) + " 张卡";
    rerenderExtra(kind, label + "配色：" + (TONE_CN[c.tone] || "蓝"));
  }
  // 「＋ 一条 / − 末条」：新记录与上下限都来自注册表（row / rowMin / rowMax）
  function addListItem(){
    var p = cur(); if (!p) return;
    var kind = selExtra && selExtra.kind, m = EX_META[kind];
    if (!m || !String(m.row || "").length) return;
    var list = p.s[m.data] || (p.s[m.data] = []);
    if (m.rowMax && list.length >= m.rowMax){
      status((m.name || "元素") + "最多 " + m.rowMax + " 条（再多请拆页）");
      return;
    }
    finishEdit(); pushUndo();
    var txt = String(m.row).replace("%n%", String(list.length + 1));
    var v;
    try { v = JSON.parse(txt); } catch(e){ v = txt; }
    list.push(v);
    renumberSlide(p.s);   // 新记录可能改变占拍（流程条 / 逐卡卡片网格），总步数要重算
    rerenderExtra(kind, "已加" + (kind === "steps" ? "一步" : "一条") + "（双击改字）");
  }
  function removeLastItem(){
    var p = cur(); if (!p) return;
    var kind = selExtra && selExtra.kind, m = EX_META[kind];
    if (!m || !String(m.row || "").length) return;
    var list = p.s[m.data] || [];
    var min = m.rowMin || 1;
    if (list.length <= min){
      status((m.name || "元素") + "至少保留 " + min + " 条；想整块删掉请用 🗑 删除");
      return;
    }
    finishEdit(); pushUndo();
    list.pop();
    renumberSlide(p.s);
    rerenderExtra(kind, "已删掉最后" + (kind === "steps" ? "一步" : "一条"));
  }
  // 流程条布局：自动 → 横向 → 纵向 → 自动（自动 / 纵向 = v4 纵向流水线；横向只用于 2 步特殊场景）
  // 卡片网格：整组 ⇄ 逐卡揭示（每张卡各占一拍，逐卡时步号从元素步号起依次往后排）
  function cycleStepsLayout(){
    var p = cur(); if (!p) return;
    var s0 = p.s;
    if (selExtra && selExtra.kind === "cardgrid"){
      if (!(s0.cardGrid || []).length) return;
      finishEdit(); pushUndo();
      s0.cardGridEach = !s0.cardGridEach;
      renumberSlide(s0);   // 占拍从 1 变 N（或反过来），总步数要跟着重算
      rerenderExtra("cardgrid", "卡片揭示：" + (s0.cardGridEach ? "逐卡（每张一拍）" : "整组一次出现"));
      return;
    }
    var s = p.s;
    if (!(s.steps || []).length) return;
    finishEdit(); pushUndo();
    var cfg = String(s.stepsLayout || "").toLowerCase();
    s.stepsLayout = cfg === "" ? "horizontal" : cfg === "horizontal" ? "vertical" : "";
    var eff = s.stepsLayout === "horizontal" ? "horizontal" : "vertical";
    renumberSlide(s);   // 横向整块 1 拍、纵向 2n+1 拍：布局换了必须重编步号，否则预览里空点或式子行永不出现
    rerenderExtra("steps", "流程条布局：" + (s.stepsLayout ? "" : "自动·") + (eff === "horizontal" ? "横向" : "纵向"));
  }
  // ── 页级插图：图注 / 大小 / 位置 / 换图 / 删除 ──
  function figureData(){
    var p = cur();
    if (!p || !selFig) return null;
    return (p.s.figures || [])[selFig.i] || null;
  }
  function reselectFig(i){
    if (!(i >= 0)){ clearSel(); return; }
    var el = document.querySelector('figure.fig[data-fig="' + i + '"]');
    if (el){ selFig = { i: i, el: el }; selExtra = null; paintSel(); }
    else clearSel();
    layoutBlockBar();
  }
  function rerenderFig(msg){
    var i = selFig ? selFig.i : -1;
    var sc = scrollSnapshot();
    E.render(true); markBlocks(); scrollRestore(sc);
    setTimeout(function(){
      scrollRestore(sc); layoutGrips(); layoutSteps(); reselectFig(i);
    }, 120);
    if (msg) status(msg);
  }
  function bumpFigWidth(d){
    var f = figureData(); if (!f) return;
    finishEdit(); pushUndo();
    var layF = String(f.layout || "right").toLowerCase();
    var maxW = (layF === "top" || layF === "bottom") ? 1 : 0.45;   // 上下整行可以放满
    var w = Number(f.width) || 0.3;
    f.width = Math.max(0.15, Math.min(maxW, Math.round((w + d) * 100) / 100));
    rerenderFig("插图大小 " + Math.round(f.width * 100) + "%（占正文宽度）");
  }
  function cycleFigLayout(){
    var f = figureData(); if (!f) return;
    finishEdit(); pushUndo();
    var at = FIG_LAYOUTS.indexOf(String(f.layout || "right").toLowerCase());
    f.layout = FIG_LAYOUTS[(at + 1) % FIG_LAYOUTS.length];
    rerenderFig("插图位置：" + (FIG_LAYOUT_CN[f.layout] || "右"));
  }
  function startFigCaption(){
    var f = figureData(); if (!f || !selFig) return;
    var el = selFig.el;
    var cap = el.querySelector("figcaption");
    var created = false;
    if (!cap){ cap = document.createElement("figcaption"); el.appendChild(cap); created = true; }
    cap.innerHTML = rich(f.caption || "");
    beginEdit(cap, function(v){
      f.caption = v.trim();
      if (!f.caption && cap && cap.parentNode) cap.parentNode.removeChild(cap);
    }, null, true);
    if (created) setTimeout(function(){ try { cap.focus(); } catch(e){} }, 0);
  }
  function replaceFigImage(src){
    var p = cur(); if (!p || !selFig) return;
    var f = (p.s.figures || [])[selFig.i]; if (!f) return;
    finishEdit(); pushUndo();
    f.data = src;
    rerenderFig("已更换插图（原图注保留）");
  }
  function pickFigImage(){
    if (!selFig) return;
    try {
      window.chrome.webview.postMessage("nova-deck-pick-image|" + selFig.i);
      status("选择图片…（也可以直接 Ctrl+V 粘贴）");
    } catch(e){ status("请直接 Ctrl+V 粘贴图片"); }
  }
  function deleteFig(){
    var p = cur(); if (!p || !selFig) return;
    var arr = p.s.figures || [];
    if (!arr[selFig.i]) return;
    finishEdit(); pushUndo();
    arr.splice(selFig.i, 1);
    clearSel();
    rerenderFig("已删除这张插图");
  }
  // 换图（C# 文件对话框选完图片后回调）：写入 data URI 并重绘
  window.__novaEdApplyFig = function(i, data, name){
    var p = cur(); if (!p) return;
    var f = (p.s.figures || [])[i]; if (!f || !data) return;
    finishEdit(); pushUndo();
    f.data = data;
    if (name) f.src = name;
    selFig = { i: i, el: selFig ? selFig.el : null };
    rerenderFig("已更换插图：" + (name || ""));
  };
  // ── 外部教具（包间）：选本地自包含 HTML → C# 拷贝进 assets/教具/ 并回传正文 → 写进本页 embed ──
  function pickEmbedHtml(){
    var p = cur(); if (!p) return;
    if (p.s.embed){ status("这一页已经有外部教具了：先点工具条上的「删除」再加"); return; }
    try {
      window.chrome.webview.postMessage("nova-deck-pick-embed");
      status("选择外部教具 HTML（单文件、零外链，断网也能用）…");
    } catch(e){ status("当前环境不能选文件"); }
  }
  window.__novaEdApplyEmbed = function(src, html, name){
    var p = cur(); if (!p) return;
    finishEdit(); pushUndo();
    p.s.embed = {
      src: String(src || ""),
      html: String(html || ""),
      caption: String(name || "").replace(/\.html?$/i, "").slice(0, 40),
      layout: "bottom",
      height: 0,
      alt: "",
    };
    renumberSlide(p.s);
    relayout(E.pageIndex());
    status("已插入外部教具（" + p.s.embed.caption + "）：保存后随课件单文件带走");
  };
  window.__novaEdDeleteEmbed = function(){
    var p = cur(); if (!p || !p.s.embed) return;
    finishEdit(); pushUndo();
    delete p.s.embed;
    clearSel();
    relayout(E.pageIndex());
    status("已删除外部教具（可用「＋插入 → 外部教具」再加回来）");
  };
  window.__novaEdEmbedCaption = function(text){
    var p = cur(); if (!p || !p.s.embed) return;
    var t = String(text || "").replace(/\s+/g, " ").trim().slice(0, 40);
    if (t === p.s.embed.caption) return;
    pushUndo();
    p.s.embed.caption = t;
    status("包间图注已更新");
  };
  if (window.chrome && window.chrome.webview){
    window.chrome.webview.addEventListener("message", function(ev){
      var m = ev && ev.data;
      if (m && m.kind === "nova-embed-ready") window.__novaEdApplyEmbed(m.src, m.html, m.caption);
    });
  }
  // 选中块的块级字号 / 字体（多选一起改；渲染器用 zoom + font-family 应用）
  function bumpFont(d){
    // 封面某一行字号（存进 D.coverScales，渲染时按行 zoom）
    if (selCover && selCover.field){
      finishEdit();
      var f5 = selCover.field;
      var v5 = coverScaleOf(f5);
      var nv5 = Math.max(0.5, Math.min(2.5, Math.round((v5 + d) * 100) / 100));
      pushUndo();
      D.coverScales = D.coverScales || {};
      D.coverScales[f5] = nv5;
      var el5 = document.querySelector('#body .cover [data-cf="' + f5 + '"]');
      if (el5){
        if (Math.abs(nv5 - 1) > 0.005) el5.style.zoom = String(nv5); else el5.style.zoom = "";
        selCover = { field: f5, el: el5 };
        paintSel();
      }
      layoutBlockBar();
      status("封面字号 " + Math.round(nv5 * 100) + "%");
      return;
    }
    // 整件元素字号（并列条目 / 对比卡 / 结论条）
    if (selExtra && selExtra.kind){ bumpExtraScale(selExtra.kind, d); return; }
    // 页级插图：A−A＋ 调的是占正文宽度的比例
    if (selFig){ bumpFigWidth(d); return; }
    // 揭示卡字号（多选一起改）
    if (selRevs.length){
      var p3 = cur(); if (!p3) return;
      var list3 = p3.s.reveal || [];
      var any3 = selRevs.some(function(r){ return !!list3[r]; });
      if (!any3) return;
      finishEdit(); pushUndo();
      selRevs.forEach(function(ridx){
        var r3 = list3[ridx]; if (!r3) return;
        var z3 = Number(r3.scale || 1);
        r3.scale = Math.max(0.6, Math.min(2, Math.round((z3 + d) * 100) / 100));
      });
      var sc3 = scrollSnapshot();
      E.render(true); markBlocks(); scrollRestore(sc3);
      setTimeout(function(){ scrollRestore(sc3); layoutGrips(); layoutSteps(); layoutBlockBar(); }, 160);
      status(selRevs.length > 1 ? ("已调整 " + selRevs.length + " 条揭示的字号") : "揭示卡字号");
      return;
    }
    if (!selIdx.length) return;
    var n = selIdx.length;
    updateSelected(function(b){
      var z = Number(b.scale || 1);
      b.scale = Math.max(0.6, Math.min(2, Math.round((z + d) * 100) / 100));
    });
    status(n > 1 ? ("已调整 " + n + " 块的字号") : "块字号");
  }
  function setBlockFont(f){
    // 整件元素字体（并列条目 / 对比卡 / 结论条）
    if (selExtra && selExtra.kind){ setExtraFont(selExtra.kind, f); return; }
    if (selFig) return;   // 插图没有字体
    // 揭示卡字体（多选一起改）
    if (selRevs.length){
      var p4 = cur(); if (!p4) return;
      var list4 = p4.s.reveal || [];
      var any4 = selRevs.some(function(r){ return !!list4[r]; });
      if (!any4) return;
      finishEdit(); pushUndo();
      selRevs.forEach(function(ridx){ var r4 = list4[ridx]; if (r4) r4.font = f || ""; });
      var sc4 = scrollSnapshot();
      E.render(true); markBlocks(); scrollRestore(sc4);
      setTimeout(function(){ scrollRestore(sc4); layoutGrips(); layoutSteps(); layoutBlockBar(); }, 160);
      status((f ? "字体：" + f : "字体：默认") + (selRevs.length > 1 ? "（" + selRevs.length + " 条）" : ""));
      return;
    }
    if (!selIdx.length) return;
    var n = selIdx.length;
    updateSelected(function(b){ b.font = f || ""; });
    status((f ? "字体：" + f : "字体：默认") + (n > 1 ? "（" + n + " 块）" : ""));
  }
  // 当前选中对象的整色（块 / 揭示卡；没有就返回空）
  function currentColor(){
    var p = cur(); if (!p) return "";
    if (selRevs.length){
      var r = (p.s.reveal || [])[selRevPrimary];
      return (r && r.color) || "";
    }
    var b = selectedBlockData();
    return (b && b.color) || "";
  }
  // 整块 / 整条揭示换文字颜色（语义色；空 = 默认墨色）
  function setBlockColor(c){
    if (selRevs.length){
      var p5 = cur(); if (!p5) return;
      var list5 = p5.s.reveal || [];
      if (!selRevs.some(function(r){ return !!list5[r]; })) return;
      finishEdit(); pushUndo();
      selRevs.forEach(function(ridx){ var r5 = list5[ridx]; if (r5) r5.color = c || ""; });
      var sc5 = scrollSnapshot();
      E.render(true); markBlocks(); scrollRestore(sc5);
      setTimeout(function(){ scrollRestore(sc5); layoutGrips(); layoutSteps(); layoutBlockBar(); }, 160);
      status("揭示卡颜色：" + (c ? COLOR_CN[c] : "默认") + (selRevs.length > 1 ? "（" + selRevs.length + " 条）" : ""));
      return;
    }
    if (!selIdx.length) return;
    var n5 = selIdx.length;
    updateSelected(function(b){ b.color = c || ""; });
    status("块颜色：" + (c ? COLOR_CN[c] : "默认") + (n5 > 1 ? "（" + n5 + " 块）" : ""));
  }
  function openColorMenu(){
    var menu = id("edColorMenu"), btn = id("edSelColor");
    if (!menu || !btn) return;
    if (menu.style.display === "block"){ menu.style.display = "none"; return; }
    var now = currentColor();
    var h = '<button data-cl=""' + (now ? "" : ' class="on"') + '>默认</button>';
    COLOR_ORDER.forEach(function(c){
      h += '<button data-cl="' + c + '"' + (now === c ? ' class="on"' : "") + '>' +
           '<i style="background:var(' + COLOR_VAR[c] + ')"></i>' + COLOR_CN[c] + '</button>';
    });
    menu.innerHTML = h;
    menu.style.display = "block";
    var r = btn.getBoundingClientRect();
    menu.style.left = Math.round(Math.max(206, Math.min(r.left, window.innerWidth - 190))) + "px";
    menu.style.top = Math.round(r.bottom + 6) + "px";
  }
  function toggleRefSelected(){
  }
  // 把选中的几个字包成行内强调（==ok:文字== 等）；再点同一色扣 = 去掉颜色
  function unwrapMark(u){
    var parent = u.parentNode; if (!parent) return;
    while (u.firstChild) parent.insertBefore(u.firstChild, u);
    parent.removeChild(u);
    if (parent.normalize) try { parent.normalize(); } catch(e){}
  }
  // 把一段已有颜色的文字按选区拆成 前 / 中 / 后 三段，只改中段颜色（c 为空 = 中段恢复默认墨色）。
  // 直接在外层 <u> 里再包一层 <u> 会写成 ==hot:前==kw:中==== 这种 == 错位的数据，屏上会裸出 kw:。
  // 只在段落是纯文字（没有加粗 / 公式等格式）时拆分；返回 false 表示结构太复杂，调用方给提示。
  function splitColorU(u, range, c){
    var kids = u.childNodes, plain = true;
    for (var i = 0; i < kids.length; i++)
      if (kids[i].nodeType !== 3){ plain = false; break; }
    if (!plain) return false;
    var doc = u.ownerDocument;
    var walker = doc.createTreeWalker(u, NodeFilter.SHOW_TEXT);
    var acc = 0, s0 = -1, s1 = -1;
    while (walker.nextNode()){
      var t = walker.currentNode;
      if (t === range.startContainer) s0 = acc + range.startOffset;
      if (t === range.endContainer) s1 = acc + range.endOffset;
      acc += t.nodeValue.length;
    }
    var text = u.textContent;
    if (s0 < 0 || s1 < 0 || s1 <= s0 || s1 > text.length) return false;
    var cls0 = u.className || "hot";
    var frag = doc.createDocumentFragment();
    var mk = function(t){
      var x = doc.createElement("u");
      x.className = cls0;
      x.textContent = t;
      return x;
    };
    if (s0 > 0) frag.appendChild(mk(text.slice(0, s0)));
    var mid;
    if (c){ mid = doc.createElement("u"); mid.className = "hot c-" + c; mid.textContent = text.slice(s0, s1); }
    else mid = doc.createTextNode(text.slice(s0, s1));
    frag.appendChild(mid);
    if (s1 < text.length) frag.appendChild(mk(text.slice(s1)));
    u.parentNode.replaceChild(frag, u);
    var r2 = doc.createRange(); r2.selectNodeContents(mid);
    var sel = window.getSelection(); sel.removeAllRanges(); sel.addRange(r2);
    return true;
  }
  function applyMark(c){
    var ed = editing; if (!ed || !ed.el) return;
    if (ed.el.classList && ed.el.classList.contains("fx")){ status("公式块不支持局部颜色"); return; }
    var sel = window.getSelection();
    if (!sel || sel.rangeCount === 0 || sel.isCollapsed) return;
    var range = sel.getRangeAt(0);
    if (!ed.el.contains(range.commonAncestorContainer)) return;
    var node = range.commonAncestorContainer;
    var host = node.nodeType === 1 ? node : node.parentElement;
    var u = host && host.closest ? host.closest("u.hot") : null;
    // 选区落在同一个带色段里但不是整段：拆段只改中段，避免嵌套（整段照旧走下面的换色 / 去色）
    if (u && ed.el.contains(u) && u.contains(range.startContainer) && u.contains(range.endContainer)
        && range.toString() !== u.textContent){
      if (splitColorU(u, range, c)){
        var savedS = inlineText(ed.el);
        try { ed.apply(savedS); } catch(e){}
        status(c ? ("已标记为「" + COLOR_CN[c] + "」") : "已清除颜色");
      } else {
        status("这段文字里有格式，请先分段设置；或整段选中后换色");
      }
      return;
    }
    if (u && ed.el.contains(u) && range.toString() === u.textContent){
      // 已经整段带色：同色 / 清除 → 去掉；换色 → 改 class
      if (!c) unwrapMark(u);
      else u.className = "hot c-" + c;
    } else if (!c){
      status("这段文字没有加色");
      return;
    } else {
      var probe = range.cloneContents();
      if (probe.querySelector && probe.querySelector("u.hot")){
        status("选区里已有带颜色的文字，请分段设置或先点「清除」");
        return;
      }
      var frag = range.extractContents();
      if (frag.querySelector && frag.querySelector("div,p,li,br")){
        status("请选中同一行里连续的文字");
        return;
      }
      var span = document.createElement("u");
      // 明确写出色名（==hot:文字==）：带色名的不加下划线；旧写法 ==文字== 仍保留红下划线
      span.className = "hot c-" + c;
      span.appendChild(frag);
      range.insertNode(span);
      var r2 = document.createRange(); r2.selectNodeContents(span);
      sel.removeAllRanges(); sel.addRange(r2);
    }
    var saved = "";
    try { saved = inlineText(ed.el); ed.apply(saved); }
    catch(e){ status("标记没能写回数据：" + (e && e.message ? e.message : e)); }
    status(c ? ("已标记为「" + COLOR_CN[c] + "」") : "已清除颜色");
    // 这里不能调 MathJax：排版会把 \(…\) 变成 mjx-container，退出编辑回写时公式就丢了；
    // 退出改字后 finishEdit 会重新排版这一块。
  }

  function showLine(rect, y){
    var line = id("edLine");
    if (!line) return;
    if (!rect || y == null){ line.style.display = "none"; return; }
    line.style.display = "block";
    line.style.left = Math.round(rect.left) + "px";
    line.style.width = Math.round(rect.width) + "px";
    line.style.top = Math.round(y - 1) + "px";
  }
  // 指针落在哪个块的上/下半区 → 插到它前面 / 后面
  function gripPointerDown(ev){
    var g = ev.target && ev.target.closest ? ev.target.closest(".edGrip") : null;
    if (!g || !editOn) return;
    ev.preventDefault(); ev.stopPropagation();
    var bi = +g.getAttribute("data-gb");
    var el = blockFirstEl(bi);
    if (!el) return;
    gdrag = { bi: bi, container: el.parentElement, y: ev.clientY };
    g.classList.add("on");
    document.body.classList.add("ed-moveblock");
  }
  function gripPointerMove(ev){
    if (!gdrag) return;
    var ids = containerBlockIds(gdrag.container), els = [];
    ids.forEach(function(k){ var el = blockFirstEl(k); if (el) els.push(el); });
    var pos = els.length, y = null;
    for (var n = 0; n < els.length; n++){
      var r = els[n].getBoundingClientRect();
      if (ev.clientY < r.top + r.height / 2){ pos = n; y = r.top; break; }
    }
    if (pos === els.length && els.length){
      var last = els[els.length - 1].getBoundingClientRect();
      y = last.bottom;
    }
    showLine(gdrag.container ? gdrag.container.getBoundingClientRect() : null, y);
    ev.preventDefault();
  }
  function gripPointerUp(ev){
    if (!gdrag) return;
    var g = gdrag;
    gdrag = null;
    showLine(null);
    document.body.classList.remove("ed-moveblock");
    var layer = id("edGrips");
    if (layer) Array.prototype.forEach.call(layer.children, function(x){ x.classList.remove("on"); });
    var p = cur(); if (!p) return;
    var blocks = p.s.blocks || [];
    var ids = containerBlockIds(g.container);
    var fromPos = ids.indexOf(g.bi);
    if (fromPos < 0) return;
    var els = [];
    ids.forEach(function(k){ var el = blockFirstEl(k); if (el) els.push(el); });
    var pos = els.length;
    for (var n = 0; n < els.length; n++){
      var r = els[n].getBoundingClientRect();
      if (ev.clientY < r.top + r.height / 2){ pos = n; break; }
    }
    var ins = pos > fromPos ? pos - 1 : pos;
    if (ins === fromPos) return;
    finishEdit();
    pushUndo();
    var stepsInOrder = ids.map(function(k){ return blocks[k] ? (blocks[k].step | 0) : 0; });
    var picks = ids.map(function(k){ return blocks[k]; });
    var moved = picks.splice(fromPos, 1)[0];
    picks.splice(ins, 0, moved);
    ids.forEach(function(k, n){ blocks[k] = picks[n]; });
    // 拖完让步号跟着位置走（干净的页才会换；有重复 / 空步号的页保持原样，点「重排步号」整理）
    if (stepsInOrder.every(function(x){ return x > 0; }))
      ids.forEach(function(k, n){ if (blocks[k]) blocks[k].step = stepsInOrder[n]; });
    relayout(E.pageIndex());
    status("已调整顺序" + (stepsInOrder.every(function(x){ return x > 0; }) ? "（步号已跟着位置）" : "·点「重排步号」可让步号对齐"));
  }

  // ── 左栏页列表 ──
  function paintRail(){
    var rail = id("edRail");
    if (!rail) return;
    var all = pages(), html = "", ci = -1;
    var nowCi = all.length ? all[Math.min(E.pageIndex(), all.length - 1)].ci : -1;
    for (var k = 0; k < all.length; k++){
      if (all[k].ci !== ci){
        ci = all[k].ci;
        var cnt = 0;
        for (var q = 0; q < all.length; q++) if (all[q].ci === ci) cnt++;
        html += '<div class="cyc' + (ci === nowCi ? " now" : "") + '" data-cyc="' + k + '">' +
                '<b>环节 ' + (ci + 1) + '</b><span>' + esc(all[k].c.label || "") + '</span>' +
                '<i>' + cnt + ' 页 · ' + (all[k].c.minutes || 0) + '′</i></div>';
      }
      var t = all[k].s.title || "（无标题）";
      var type = all[k].s.type || "";
      html += '<div class="edP' + (k === E.pageIndex() ? " now" : "") + '" data-pk="' + k + '">' +
              '<em>' + (k + 1) + '</em><span>' + esc(t) + '</span>' +
              '<i>' + (type ? esc(typeLabel(type)) : "") + '</i></div>';
    }
    rail.innerHTML = html;
    Array.prototype.forEach.call(rail.querySelectorAll(".edP"), function(el){
      el.onclick = function(){ goTo(+el.getAttribute("data-pk")); };
    });
    Array.prototype.forEach.call(rail.querySelectorAll(".cyc"), function(el){
      el.onclick = function(){ goTo(+el.getAttribute("data-cyc")); };
    });
    var now = rail.querySelector(".edP.now");
    if (now && now.scrollIntoView) now.scrollIntoView({ block: "nearest" });
  }

  // ── 右栏属性 ──
  var TYPES = ["cover","demo","compare","predict","drag-sort",
               "define","practice","layered","summary","homework","generic"];
  var TYPE_LABELS = { cover:"封面", demo:"讲解", compare:"对比", predict:"预测",
    "drag-sort":"拖拽分类", define:"定义", practice:"练习", layered:"分层",
    summary:"小结", homework:"作业", generic:"通用" };
  function typeLabel(t){ return TYPE_LABELS[t] || t || ""; }
  var WKINDS = [["", "（无交互件）"], ["drag-sort", "拖拽分类"]];
  function num(el, dflt){ var v = el ? Number(el.value) : NaN; return isFinite(v) ? v : dflt; }
  function defaultWidget(k){
    if (k === "drag-sort") return { kind: "drag-sort", bins: ["筐 A", "筐 B"],
      items: [{ text: "卡片 1", bin: 0 }, { text: "卡片 2", bin: 1 }] };
    return null;
  }
  // 右栏「交互件」表单：筐 / 卡片 / 答案筐在表单里改，画面上的文字也能直接点着改
  function widgetToolsHtml(w){
    var opts = WKINDS.map(function(k){
      return '<option value="' + k[0] + '"' + ((w && w.kind) === k[0] ? " selected" : "") + '>' + k[1] + '</option>';
    }).join("");
    var h = '<div class="adv"><h4>交互件</h4><label>类型</label><select id="edWKind">' + opts + '</select>';
    if (!w) return h + '<div style="color:#6d8398;font-size:12px">这一页没有交互件。选一个类型即可新建。</div></div>';
    if (w.kind === "drag-sort"){
      var bins = w.bins || [], items = w.items || [];
      h += '<label>筐（每行一个）</label><textarea id="edWBins">' + esc(bins.join("\n")) + '</textarea>' +
           '<label>卡片（每行：内容 =&gt; 筐名）</label><textarea id="edWItems" style="min-height:92px">' +
           esc(items.map(function(it){
             var b = it.bin >= 0 && bins[it.bin] ? bins[it.bin] : "";
             return (it.text || "") + " => " + b;
           }).join("\n")) + '</textarea>';
    }
    return h + '<div class="mini"><button id="edWApply">应用交互件</button></div></div>';
  }
  // 右栏「整件元素」：并列条目 / 结论条可以直接改文本，对比卡在画面上双击改（结构用本页 JSON）
  // 右栏「整件元素」表单：由注册表的 form 描述生成（新增元素不用再写一段 HTML）
  function exFormValue(s, f, val){
    if (f.kind === "rows"){
      var rows = Array.isArray(val) ? val : [];
      var fields = f.fields || [];
      var lines = rows.map(function(r){
        if (!fields.length) return String(r == null ? "" : r);
        return fields.map(function(name){
          var v = r == null ? "" : r[name];
          if (name === "changed") return v ? "变号" : "";
          return v == null ? "" : String(v);
        }).join("\uFF5C");
      }).join("\n");
      return '<textarea id="' + f.id + '" style="min-height:92px">' + esc(lines) + '</textarea>';
    }
    if (f.kind === "table"){
      var trows = Array.isArray(val) ? val : [];
      var lines = trows.map(function(r){
        return (r || []).map(function(c){
          var t = c && typeof c === "object" ? (c.t || "") : String(c == null ? "" : c);
          var sp = c && typeof c === "object" ? (c.span | 0) : 1;
          return sp > 1 ? t + "(" + sp + ")" : t;
        }).join("\uFF5C");
      }).join("\n");
      return '<textarea id="' + f.id + '" style="min-height:92px">' + esc(lines) + '</textarea>';
    }
    if (f.kind === "csv"){
      var arr = Array.isArray(val) ? val : [];
      return '<input id="' + f.id + '" type="text" value="' + attr(arr.join("，")) + '">';
    }
    // 数字列表 / 单个数字（渲染器插件按 number 类型硬校验，表单必须写回真数字）
    if (f.kind === "numbers"){
      var narr = Array.isArray(val) ? val : [];
      return '<input id="' + f.id + '" type="text" value="' + attr(narr.join("，")) + '">';
    }
    if (f.kind === "number"){
      return '<input id="' + f.id + '" type="text" value="' + attr(val == null ? "" : val) + '">';
    }
    if (f.kind === "select" || f.kind === "flag"){
      var opts = String(f.options || "").split(";").filter(function(x){ return x; });
      return '<select id="' + f.id + '">' + opts.map(function(pair){
        var at = pair.indexOf("=");
        var v = at >= 0 ? pair.slice(0, at) : pair;
        var label = at >= 0 ? pair.slice(at + 1) : pair;
        return '<option value="' + attr(v) + '"' + (String(val == null ? "" : val) === v ? " selected" : "") + '>' + esc(label) + '</option>';
      }).join("") + '</select>';
    }
    if (f.kind === "textarea")
      return '<textarea id="' + f.id + '" style="min-height:84px">' + esc(val == null ? "" : val) + '</textarea>';
    return '<input id="' + f.id + '" type="text" value="' + attr(val == null ? "" : val) + '">';
  }
  function extraToolsHtml(s){
    var out = [];
    EXTRA_META.forEach(function(e){
      if (!e.editable) return;
      var form = e.form || [];
      if (!form.length || !extraHasContent(s, e)) return;
      out.push('<div data-ex="' + attr(e.key) + '"><h5 style="margin:10px 0 6px;font-size:12px;color:#ffd279">' +
               esc(e.name) + '</h5>');
      form.forEach(function(f){
        out.push('<label>' + esc(f.label) + '</label>');
        out.push(exFormValue(s, f, exGet(s, f.path)));
        // 行式表格：把列名贴出来，老师不用猜每列填什么（插件 list+object 的列名带可选值）
        if (f.kind === "rows" && (f.cols || []).length)
          out.push('<div style="color:#6d8398;font-size:11.5px;line-height:1.5">列：' +
                   esc((f.cols || []).join("｜")) + '</div>');
      });
      if (e.hint) out.push('<div style="color:#6d8398;font-size:12px;line-height:1.5">' + esc(e.hint) + '</div>');
      out.push('</div>');
    });
    if (!out.length)
      return '<div class="adv"><h4>整件元素</h4><div style="color:#6d8398;font-size:12px">' +
             '这一页没有可编辑的整件元素。用顶栏「＋插入」添加。</div></div>';
    return '<div class="adv"><h4>整件元素</h4>' + out.join("") +
           '<div class="mini"><button id="edXApply">应用整件元素</button></div></div>';
  }
  // 列分隔只认全角｜；半角 | 仅在两侧都有空格时才当分隔符，
  // 否则 |x|=3、|m|−2=1 这类绝对值会被切碎（式子列变空、后面整行错位）
  function exSplitCols(line){
    if (line.indexOf("\uFF5C") >= 0) return line.split("\uFF5C");
    return line.split(/\s\|\s/);
  }
  // 表单写回：rows 每行用全角竖线分列；changed 列认「变号 / true / 是」；
  // types 为 n 的列转成真数字（插件对 number 有硬校验，字符串会直接进兜底）
  function exParseRows(raw, f){
    var fields = f.fields || [];
    var types = String(f.types || "").split(/\s+/);
    return String(raw || "").split("\n").map(function(line){
      var parts = exSplitCols(line).map(function(x){ return x.trim(); });
      if (!fields.length) return parts.join("\uFF5C");
      var rec = {};
      fields.forEach(function(name, i){
        if (!name) return;
        var v = parts[i] || "";
        if (name === "changed") rec[name] = /变号|true|是/.test(v);
        else if (types[i] === "n"){
          var num = parseFloat(v);
          rec[name] = isFinite(num) ? num : null;   // 留空 / 写错 → 不写这个键，插件按默认值处理
        }
        else rec[name] = v;
      });
      return rec;
    }).filter(function(x){
      if (typeof x === "string") return x.length > 0;
      return Object.keys(x).some(function(k){
        return k === "changed" ? !!x[k] : String(x[k] == null ? "" : x[k]).length > 0;
      });
    });
  }
  // 表格表单：每行用全角竖线分格；跨列写「文字(2)」；空格子保留成空串（留空待填）
  function exParseTable(raw){
    return String(raw || "").split(/\r?\n/).map(function(line){
      if (!line.trim()) return null;
      return exSplitCols(line).map(function(txt){
        var t = txt.trim();
        var m = t.match(/^(.*)\((\d{1,2})\)$/);
        if (m) return { t: m[1].trim(), span: Math.max(1, Math.min(7, parseInt(m[2], 10) || 1)) };
        return { t: t, span: 1 };
      });
    }).filter(Boolean);
  }
  function exApplyForm(s){
    var written = false;
    EXTRA_META.forEach(function(e){
      if (!e.editable) return;
      (e.form || []).forEach(function(f){
        var el = id(f.id); if (!el) return;
        var seg = String(f.path || "").split(".");
        // 元素还没在这一页出现（例如没有搬家图）就跳过，别凭空建一个空对象
        if (seg.length > 1 && (s[seg[0]] == null || typeof s[seg[0]] !== "object")) return;
        if (f.kind === "rows"){
          var rowList = exParseRows(el.value, f);
          var pluginRows = f.itemKind === "object";
          // 表单只列出部分列（对比卡没有 mark/tone/rows/verdict）：按行合并回原记录，
          // 否则点一次「应用整件元素」就把徽章 / 配色 / 逐行 / 判定全抹掉
          var prevRows = exGet(s, f.path) || [];
          rowList = rowList.map(function(r, i){
            if (!r || typeof r !== "object") return r;
            var base = (prevRows[i] && typeof prevRows[i] === "object") ? prevRows[i] : {};
            var merged = Object.assign({}, base, r);
            Object.keys(merged).forEach(function(k){
              // 数字列写错 / 留空 → 不写这个键（插件按默认值处理）；
              // 插件记录的空单元格同理（tone 写空串会直接让插件进兜底）
              if (merged[k] === null || (pluginRows && String(merged[k]).trim() === "")) delete merged[k];
            });
            return merged;
          });
          exSet(s, f.path, rowList);
        }
        else if (f.kind === "table") exSet(s, f.path, exParseTable(el.value));
        else if (f.kind === "csv"){
          // 留空要保位：journey 的 times 用空位表示「该点不标时间」，过滤掉会与点数错位
          var rawCsv = String(el.value || "").trim();
          exSet(s, f.path, rawCsv.length === 0 ? [] : rawCsv.split(/[，,]/).map(function(x){ return x.trim(); }));
        }
        // numbers：数字列表（空 → null，插件按「未提供」处理）；number：单个数字（空 → null）
        else if (f.kind === "numbers"){
          var nv = String(el.value || "").split(/[，,]/).map(function(x){ return parseFloat(x.trim()); })
            .filter(function(x){ return isFinite(x); });
          exSet(s, f.path, nv.length ? nv : null);
        }
        else if (f.kind === "number"){
          var one = parseFloat(String(el.value || "").trim());
          exSet(s, f.path, isFinite(one) ? one : null);
        }
        else if (f.kind === "select") exSet(s, f.path, el.value || "");
        // flag：布尔开关（卡片网格的 vs），写回真正的 true / false，别把字符串 "false" 当 true
        else if (f.kind === "flag") exSet(s, f.path, el.value === "true");
        else exSet(s, f.path, String(el.value || "").trim());
        written = true;
      });
    });
    return written;
  }
  // 封面页：整屏独立排版，内容在课件根数据上（brand / edition / lesson_no / lesson_name / period / org / 水印）
  function isCoverPage(s){ return String((s && s.type) || "").toLowerCase() === "cover"; }
  function coverToolsHtml(){
    var D = E.D || {};
    var pick = function(v, label){
      var curV = String(D.coverVariant || "").toUpperCase();
      return '<option value="' + v + '"' + (curV === v ? " selected" : "") + '>' + label + '</option>';
    };
    return '<div class="adv"><h4>封面信息</h4>' +
      '<label>品牌（左上）</label><input id="edCvBrand" type="text" value="' + attr(D.brand || "") + '">' +
      '<label>版本 / 学段（右上）</label><input id="edCvEdition" type="text" value="' + attr(D.edition || "") + '">' +
      '<label>章</label><input id="edCvChapter" type="text" value="' + attr(D.chapter || "") + '">' +
      '<label>节号</label><input id="edCvNo" type="text" value="' + attr(D.lessonNo || "") + '">' +
      '<label>课题</label><input id="edCvName" type="text" value="' + attr(D.lessonName || D.title || "") + '">' +
      '<label>课时（红胶囊）</label><input id="edCvPeriod" type="text" value="' + attr(D.period || "") + '">' +
      '<label>单位 / 署名</label><input id="edCvOrg" type="text" value="' + attr(D.org || "") + '">' +
      '<label>右下水印</label><input id="edCvWm" type="text" value="' + attr(D.coverWatermark || "") + '">' +
      '<label>版式</label><select id="edCvVariant">' + pick("", "自动（课题 >6 字用 B）") +
      pick("A", "A · 左侧竖条") + pick("B", "B · 居中") + '</select>' +
      '<div class="mini"><button id="edCvApply">应用封面</button></div>' +
      '<div style="color:#6d8398;font-size:12px;line-height:1.5">也可以直接在封面上双击某一行改字（品牌在顶栏，请用这里改）；留空即不显示该行。' +
      '字号：在封面上单击某一行，用工具条 A−A＋ 单独调（每行独立，50%–250%）。</div></div>';
  }
  function bindCoverForm(){
    var btn = id("edCvApply");
    if (!btn) return;
    btn.onclick = function(){
      finishEdit(); pushUndo();
      var D = E.D;
      var val = function(elId){
        var el = id(elId);
        return el ? String(el.value || "").trim() : "";
      };
      D.brand = val("edCvBrand");
      D.edition = val("edCvEdition");
      D.chapter = val("edCvChapter");
      D.lessonNo = val("edCvNo");
      D.lessonName = val("edCvName");
      D.period = val("edCvPeriod");
      D.org = val("edCvOrg");
      D.coverWatermark = val("edCvWm");
      var vv = id("edCvVariant");
      D.coverVariant = vv ? String(vv.value || "").toUpperCase() : "";
      E.render(true); markBlocks(); paintIns();
      status("封面已更新");
    };
  }
  // 封面某一行就地改字（品牌带高亮标记，走右栏表单）
  function startCoverField(el){
    var key = el.getAttribute("data-cf");
    var map = {
      edition: "edition", chapter: "chapter", no: "lessonNo", lesson: "lessonName",
      period: "period", org: "org", wm: "coverWatermark"
    };
    var k = map[key];
    if (!k){ status("品牌请在右栏「封面信息」里改"); return; }
    pushUndo();
    el.innerHTML = rich(String(E.D[k] || ""));   // 改字时也按行内标记显示（颜色不丢）
    beginEdit(el, function(v){
      E.D[k] = v;
      E.render(true); markBlocks(); paintIns();
      status("封面已更新");
    }, null, true);
  }
  function paintIns(){
    var ins = id("edIns"); if (!ins) return;
    var p = cur(); if (!p){ ins.innerHTML = ""; return; }
    var s = p.s;
    var opts = TYPES.map(function(t){
      return '<option value="' + t + '"' + ((s.type || "") === t ? " selected" : "") + '>' +
             typeLabel(t) + '</option>';
    }).join("");
    ins.innerHTML =
      '<h4>本页属性</h4>' +
      '<label>标题</label><input id="edTitle" type="text" value="' + attr(s.title || "") + '">' +
      '<label>页型（课堂动作）</label><select id="edType">' + opts + '</select>' +
      '<label>学生做</label><textarea id="edDo">' + esc(s.do || "") + '</textarea>' +
      '<div class="row"><div><label>分钟</label><input id="edMin" type="number" step="0.5" min="0" max="60" value="' + (s.minutes || 0) + '"></div>' +
      '<div><label>删减顺序</label><input id="edCut" type="number" min="0" max="99" value="' + (s.cut || 0) + '"></div></div>' +
      '<div class="ck"><input id="edCore" type="checkbox"' + (s.core ? " checked" : "") + '><span>核心页（不可删）</span></div>' +
      '<div class="mini"><button id="edPrev">‹ 上一页</button><button id="edNext">下一页 ›</button></div>' +
      '<div id="edCvBox">' + (isCoverPage(s) ? coverToolsHtml() : "") + '</div>' +
      '<div id="edWBox">' + widgetToolsHtml(s.widget) + '</div>' +
      '<div id="edXBox">' + extraToolsHtml(s) + '</div>' +
      '<div class="adv">高级：本页 JSON（改完点应用）' +
      '<label>页数据</label><textarea id="edJson" style="min-height:150px">' + esc(JSON.stringify(s, null, 2)) + '</textarea>' +
      '<div class="mini"><button id="edApply">应用 JSON</button></div></div>';

    var bind = function(elId, key, isNum){
      var el = id(elId); if (!el) return;
      el.onchange = function(){
        finishEdit();
        pushUndo();
        s[key] = isNum ? (Number(el.value) || 0) : el.value;
        E.render(true); markBlocks(); paintRail();
        syncIns();
      };
    };
    bind("edTitle", "title"); bind("edType", "type");
    bind("edDo", "do"); bind("edMin", "minutes", true); bind("edCut", "cut", true);
    var core = id("edCore");
    if (core) core.onchange = function(){ pushUndo(); s.core = !!core.checked; paintRail(); };
    id("edPrev").onclick = function(){ goTo(E.pageIndex() - 1); };
    id("edNext").onclick = function(){ goTo(E.pageIndex() + 1); };
    id("edApply").onclick = function(){
      try {
        var obj = JSON.parse(id("edJson").value);
        finishEdit();
        pushUndo();
        var pp = cur();
        pp.c.slides[pp.si] = obj;
        relayout(E.pageIndex());
        status("已应用本页 JSON");
      } catch(e){ status("JSON 有错：" + e.message); }
    };

    // 交互件：类型切换 / 结构表单
    bindWidgetForm(s);
    // 封面页：品牌 / 版本 / 章 / 节号 / 课题 / 课时 / 单位 / 水印 / A-B 版式
    bindCoverForm();
    // 整件元素：按注册表的 form 描述通用写回（新增元素不用再补分支）
    var xa = id("edXApply");
    if (xa) xa.onclick = function(){
      finishEdit(); pushUndo();
      if (!exApplyForm(s)) return;
      renumberSlide(s);
      E.render(true); markBlocks(); paintIns();
      status("已更新整件元素");
    };
  }
  function bindWidgetForm(s){
    var wk = id("edWKind");
    if (wk) wk.onchange = function(){
      finishEdit();
      pushUndo();
      s.widget = wk.value ? defaultWidget(wk.value) : null;
      E.render(true); markBlocks(); paintIns();
      status(wk.value ? "已设为交互件：" + wk.value : "已移除交互件");
    };
    var wa = id("edWApply");
    if (wa) wa.onclick = function(){
      var w = s.widget; if (!w) return;
      finishEdit();
      var lines = function(el){
        return el ? el.value.split("\n").map(function(x){ return x.trim(); })
          .filter(function(x){ return x.length; }) : [];
      };
      if (w.kind === "drag-sort"){
        var bins = lines(id("edWBins"));
        if (!bins.length) bins = ["筐 A"];
        var items = lines(id("edWItems")).map(function(line){
          var parts = line.split(/\s*(?:=>|→|｜|\|)\s*/);
          var text = (parts[0] || "").trim();
          var binName = (parts[1] || "").trim();
          return { text: text, bin: bins.indexOf(binName) };
        });
        if (!items.length) items = [{ text: "卡片 1", bin: 0 }];
        pushUndo();
        w.bins = bins; w.items = items;
      }
      E.render(true); markBlocks(); paintIns();
      status("已更新交互件");
    };
  }
  // 就地改完交互件文字后只刷新「交互件」这一块表单，避免把刚点下的输入框换掉
  function refreshWidgetBox(){
    var p = cur(), box = id("edWBox");
    if (!p || !box) return;
    box.innerHTML = widgetToolsHtml(p.s.widget);
    bindWidgetForm(p.s);
  }
  // 改完正文只刷新右栏的值，不重建右栏 DOM（否则刚点下去的输入框会被换掉）
  function syncIns(){
    var p = cur(); if (!p) return;
    var s = p.s;
    var setv = function(elId, v){
      var el = id(elId);
      if (el && document.activeElement !== el) el.value = v;
    };
    setv("edTitle", s.title || "");
    setv("edJson", JSON.stringify(s, null, 2));
  }

  // ── 就地改字：点哪块改哪块，不再弹小窗 ──
  var ATOMS = ".q,.bullets li,.boxu li,.boxt,.para,.lead,.badge,.cap,figcaption,.bullets,.boxu";

  function onBlur(ev){
    if (!editing) return;
    var to = ev.relatedTarget;
    if (to && editing.el && editing.el.contains(to)) return;
    editing.blurTarget = to || null;
    finishEdit();
  }
  function onEditKey(ev){
    if (!editing) return;
    if (ev.key === "Escape"){ ev.preventDefault(); ev.stopPropagation(); finishEdit(); return; }
    if (ev.key === "Enter" && !ev.shiftKey && editing.oneLine){
      ev.preventDefault(); ev.stopPropagation(); finishEdit();
    }
  }
  function placeCaret(el, ev){
    if (!el) return;
    try {
      if (ev && document.caretRangeFromPoint){
        var r = document.caretRangeFromPoint(ev.clientX, ev.clientY);
        if (r && el.contains(r.startContainer)){
          var s1 = getSelection(); s1.removeAllRanges(); s1.addRange(r); return;
        }
      }
    } catch(e){}
    try {
      var range = document.createRange();
      range.selectNodeContents(el); range.collapse(false);
      var s2 = getSelection(); s2.removeAllRanges(); s2.addRange(range);
    } catch(e){}
  }
  function beginEdit(el, apply, ev, oneLine){
    finishEdit();
    clearSel();
    var snap = snapshot();
    var plain = oneLine === "plain" || oneLine === "plain-lines";
    el.setAttribute("contenteditable", plain ? "plaintext-only" : "true");
    editing = { el: el, apply: apply, snap: snap,
                oneLine: oneLine !== false && oneLine !== "plain-lines" };
    el.addEventListener("focusout", onBlur);
    el.addEventListener("keydown", onEditKey);
    try { el.focus({ preventScroll: true }); } catch(e){ try { el.focus(); } catch(e2){} }
    placeCaret(el, ev);
    status(editing.oneLine ? "输入完按 Enter 或点别处" : "Enter 换行 · Esc 或点别处完成");
  }
  // 行内标记成对写回：内容里已有同类标记（编辑时在带色 / 加粗文字里又套了一层）时，
  // 不能直接两头一包——==hot:前==kw:后==== 这种 == 错位会让「kw:」裸出来；
  // 按内层标记切段，逐段用外层标记包，保证每次写回都合法。
  function markWrap(open, close, inner){
    if (inner.indexOf(close) < 0) return open + inner + close;
    var segRe = close === "=="
      ? /(==(?:(?:hot|ok|accent|kw|box|ink):)?[^\n]*?==)/g
      : /(\*\*[^*\n]*?\*\*)/g;
    var sameRe = close === "=="
      ? /^==(?:(?:hot|ok|accent|kw|box|ink):)?[^\n]*?==$/
      : /^\*\*[^*\n]*?\*\*$/;
    var parts = inner.split(segRe), res = "";
    parts.forEach(function(seg){
      if (!seg) return;
      res += sameRe.test(seg) ? seg : open + seg + close;
    });
    return res;
  }
  // contenteditable 里的内容还原成课件的行内写法（**加粗** / ==重点==）
  function inlineText(el){
    var out = "";
    Array.prototype.forEach.call(el.childNodes, function(n){
      if (n.nodeType === 3){ out += n.nodeValue.replace(/\u00a0/g, " "); return; }
      if (n.nodeType !== 1) return;
      var tag = (n.tagName || "").toLowerCase();
      if (tag === "br"){ out += "\n"; return; }
      if (tag === "script" || tag === "style" || tag === "mjx-container") return;
      var inner = inlineText(n);
      var cls = String(n.className || "");
      var mc = cls.match(/\bc-(hot|ok|accent|kw|box|ink)\b/);
      if (tag === "u" || (!mc && /\bhot\b/.test(cls))){
        // 先判颜色：class 里的 c-kw / c-box 不能被下面的「加粗」分支误吃
        out += markWrap("==" + (mc ? mc[1] + ":" : ""), "==", inner);
      }
      else if (tag === "b" || tag === "strong" || /\bkw\b/.test(cls)) out += markWrap("**", "**", inner);
      else if (tag === "div" || tag === "p" || tag === "li"){
        out += (out && out.slice(-1) !== "\n" ? "\n" : "") + inner;
      }
      else out += inner;
    });
    return out.replace(/\u00a0/g, " ").replace(/[\r\n]+$/, "");
  }
  function finishEdit(){
    var ed = editing;
    if (!ed) return false;
    editing = null;
    var mb0 = id("edMarkBar"); if (mb0) mb0.style.display = "none";
    var text = "";
    try { text = inlineText(ed.el); } catch(e){}
    var inWidget = !!(ed.el && ed.el.closest && ed.el.closest(".widget"));
    var toForm = !!(ed.blurTarget && ed.blurTarget.closest && ed.blurTarget.closest("#edIns"));
    try { ed.el.removeEventListener("focusout", onBlur); } catch(e){}
    try { ed.el.removeEventListener("keydown", onEditKey); } catch(e){}
    // 把元素里改后的文字交给字段的写入函数（列表 / 表格的写入函数自己从 DOM 读，忽略这个参数）
    try { ed.apply(text); } catch(e){}
    try { ed.el.removeAttribute("contenteditable"); } catch(e){}
    // 公式块编辑时显示的是裸 LaTeX，退出后补回展示公式的定界符（多行包 aligned，MathJax 才断行）
    if (ed.el && ed.el.classList && ed.el.classList.contains("fx")){
      try {
        var dt = text.replace(/\r?\n/g, "\\\\");
        if (/\\\\/.test(dt) && !/\\begin\{/.test(dt)) dt = "\\begin{aligned}" + dt + "\\end{aligned}";
        ed.el.innerHTML = "\\[" + dt + "\\]";
      } catch(e){}
    }
    syncIns();
    if (inWidget && !toForm) refreshWidgetBox();
    scheduleGrips();
    // 立刻把这一个元素里的公式重新排版（行内 \( \) 不能停在源码状态）
    try {
      if (window.MathJax && MathJax.typesetPromise) MathJax.typesetPromise([ed.el]).catch(function(){});
    } catch(e){}
    // 再延迟整页重绘收尾：分栏、字号、公式块样式全部回到播放时的样子
    scheduleReflow();
    // 改完并列条目 / 对比卡 / 结论条 / 插图的字：把选中与工具条还原，老师可以接着调字号 / 步号
    // （点别处结束改字的就不还原，免得抢走刚点上的新选中）
    try {
      var exK = ed.el && ed.el.closest ? ed.el.closest("[data-edx]") : null;
      var fEl = ed.el && ed.el.closest ? ed.el.closest("figure.fig[data-fig]") : null;
      var away = !!(ed.blurTarget && ed.el && !ed.el.contains(ed.blurTarget));
      if (!away && exK) setTimeout(function(){ reselectExtra(exK.getAttribute("data-edx")); }, 300);
      else if (!away && fEl) setTimeout(function(){ reselectFig(+fEl.getAttribute("data-fig")); }, 300);
    } catch(e){}
    if (snapshot() !== ed.snap){
      undo.push(ed.snap);
      if (undo.length > 60) undo.shift();
      redo.length = 0;
      markDirty();
      return true;
    }
    return false;
  }
  // 播放器换了页（底部翻页 / 环节 / 方向键）后，把编辑器的页列表、属性栏对齐
  function syncPageFromPlayer(){
    if (!editOn || editing) return;
    clearSel();
    E.rebuild();
    markBlocks();
    paintRail();
    paintIns();
    layoutGrips();
  }
  // 改完字后把整页重新渲染一遍（不等用户翻页）
  function scheduleReflow(){
    if (reflowTimer) clearTimeout(reflowTimer);
    reflowTimer = setTimeout(function(){
      reflowTimer = null;
      if (!editOn || editing || gdrag || wdrag) return;
      var pop = id("edText");
      if (pop && pop.style.display === "block") return;
      clearSel();
      var sc = scrollSnapshot();
      E.render(true);
      markBlocks();
      paintRail();
      layoutGrips();
      scrollRestore(sc);
      setTimeout(function(){ scrollRestore(sc); layoutGrips(); }, 160);
    }, 220);
  }

  // 列表（条目）：整张列表可编辑，回车新增一条，删空即去掉
  function startList(lst, b, ev){
    var arr = b.items || [];
    var hit = ev && ev.target && ev.target.closest ? ev.target.closest("li") : null;
    var at = hit && hit.parentNode === lst
      ? Array.prototype.indexOf.call(lst.children, hit) : -1;
    lst.innerHTML = arr.map(function(x){ return "<li>" + rich(x) + "</li>"; }).join("");
    if (!lst.children.length) lst.innerHTML = "<li><br></li>";
    beginEdit(lst, function(){
      var out = [];
      Array.prototype.forEach.call(lst.children, function(li){
        if (li.tagName !== "LI") return;
        var v = inlineText(li).trim();
        if (v.length) out.push(v);
      });
      b.items = out;
    }, null, false);
    var li = at >= 0 && lst.children[at] ? lst.children[at] : lst.children[lst.children.length - 1];
    placeCaret(li || lst, ev);
    status("回车新增一条 · 删空即删掉这条");
  }
  // 表格：整张表可编辑，改完按单元格读回
  function startTable(tbl, b, ev){
    var hit = ev && ev.target && ev.target.closest ? ev.target.closest("th,td") : null;
    var at = -1;
    if (hit){
      var tr = hit.closest("tr");
      var trs = tbl.querySelectorAll("tr");
      at = Array.prototype.indexOf.call(trs, tr);
    }
    var head = b.head || [], rows = b.rows || [];
    var html = "";
    if (head.length)
      html += "<thead><tr>" + head.map(function(x){ return "<th>" + rich(x) + "</th>"; }).join("") + "</tr></thead>";
    html += "<tbody>" + rows.map(function(r){
      return "<tr>" + (r || []).map(function(x){ return "<td>" + rich(x) + "</td>"; }).join("") + "</tr>";
    }).join("") + "</tbody>";
    tbl.innerHTML = html;
    beginEdit(tbl, function(){
      var hs = [];
      Array.prototype.forEach.call(tbl.querySelectorAll("thead th"), function(th){ hs.push(inlineText(th).trim()); });
      var rs = [];
      Array.prototype.forEach.call(tbl.querySelectorAll("tbody tr"), function(tr){
        var r = [];
        Array.prototype.forEach.call(tr.children, function(td){ r.push(inlineText(td).trim()); });
        rs.push(r);
      });
      if (hs.length) b.head = hs;
      b.rows = rs;
    }, null, false);
    var trs2 = tbl.querySelectorAll("tr");
    placeCaret(at >= 0 && trs2[at] ? (trs2[at].children[0] || trs2[at]) : tbl, ev);
    status("直接改单元格");
  }

  function startBlock(root, atom, ev){
    var p = cur(); if (!p) return;
    var bi = +root.getAttribute("data-edb");
    var b = (p.s.blocks || [])[bi];
    if (!b) return;
    lastBlock = bi;
    lastBlockPage = E.pageIndex();
    var t = (b.type || "text").toLowerCase();

    if (atom && (atom.tagName === "TD" || atom.tagName === "TH")) atom = atom.closest("table");
    if (atom && atom.tagName === "TABLE"){ startTable(atom, b, ev); return; }
    if (atom && atom.tagName === "LI"){
      var lst = atom.closest("ul,ol");
      if (lst){ startList(lst, b, ev); return; }
    }
    if (atom && (atom.classList.contains("bullets") || atom.classList.contains("boxu"))){
      startList(atom, b, ev); return;
    }
    if (!atom || !atom.classList) atom = null;

    if (atom && atom.classList.contains("q")){
      atom.innerHTML = rich(b.text || "");
      beginEdit(atom, function(v){ b.text = v; }, ev, false); return;
    }
    if (atom && atom.classList.contains("boxt")){
      atom.innerHTML = rich(b.caption || "");
      beginEdit(atom, function(v){ b.caption = v; }, ev, true); return;
    }
    if (atom && (atom.classList.contains("para") || atom.classList.contains("lead"))){
      atom.innerHTML = rich(b.text || (b.items && b.items[0]) || "");
      beginEdit(atom, function(v){ b.text = v; }, ev, false); return;
    }
    if (atom && atom.classList.contains("badge")){
      atom.textContent = b.badge || "";
      beginEdit(atom, function(v){ b.badge = v; }, ev, "plain"); return;
    }
    if (atom && atom.classList.contains("cap")){
      atom.innerHTML = rich(b.caption || "");
      beginEdit(atom, function(v){ b.caption = v; }, ev, false); return;
    }
    if (atom && atom.tagName === "FIGCAPTION"){
      atom.innerHTML = rich(b.caption || "");
      beginEdit(atom, function(v){ b.caption = v; }, ev, false); return;
    }

    // 点到块的空白处：按块型挑主字段
    var main = null, apply = null, oneLine = true;
    if (t === "problem"){ main = root.querySelector(".q"); if (main) apply = function(v){ b.text = v; }; }
    else if (t === "box"){
      main = root.querySelector(".boxu") || root.querySelector(".boxt");
      if (main && main.classList.contains("boxu")){ startList(main, b, ev); return; }
      if (main){ main.innerHTML = rich(b.caption || ""); apply = function(v){ b.caption = v; }; }
    }
    else {
      main = root.querySelector(".para") || root.querySelector(".lead") ||
             root.querySelector(".bullets") || root.querySelector(".boxu");
      if (main && (main.classList.contains("bullets") || main.classList.contains("boxu"))){
        startList(main, b, ev); return;
      }
      if (main){ main.innerHTML = rich(b.text || (b.items && b.items[0]) || ""); apply = function(v){ b.text = v; }; }
    }
    if (main && apply){ beginEdit(main, apply, ev, oneLine); return; }
    openBlock(bi, root);
  }

  function startTitle(el, ev){
    var p = cur(); if (!p) return;
    beginEdit(el, function(v){ p.s.title = v.replace(/\s+/g, " ").trim(); paintRail(); }, ev, true);
  }

  // 单击：选中一块（Excel 式）；双击才进入改字
  function onClick(ev){
    if (!editOn) return;
    if (wsuppress){ wsuppress = false; return; }   // 刚从筐里拖过卡片：不再触发改字
    var t = ev.target;
    if (!t || !t.closest) return;
    // 刚拖完几何文字：这一次 click 不算数（否则松开鼠标顺手把整块选中）
    if (geoSup){ geoSup = false; ev.preventDefault(); ev.stopPropagation(); return; }
    // 几何文字标签：点中标签的那一下不再触发块选中；点画布空白处照常选块
    var cvHit = t.closest("canvas.geocv");
    if (cvHit && geoSel && geoSel.cv === cvHit && geoHit(cvHit, ev)){
      ev.preventDefault(); ev.stopPropagation(); return;
    }
    if (!cvHit || !geoHit(cvHit, ev)) clearGeo();
    // 顶栏 / 右栏 / 浮动工具条 / 弹出菜单 / 强调色条：不算「点空白」，别把选中清掉
    if (t.closest("#edBar,#edRail,#edIns,#edText,#edBlockBar,#edInsertMenu,#edPasteMenu,#edConvertMenu,#edColorMenu,#edMarkBar")) return;
    if (editing && editing.el && editing.el.contains(t)) return;   // 正在改这块：交给浏览器原生编辑
    // 页级插图：单击选中（改大小 / 位置 / 图注 / 换图）
    var fg = t.closest("figure.fig[data-fig]");
    if (fg){
      ev.preventDefault(); ev.stopPropagation();
      selectFig(+fg.getAttribute("data-fig"), fg, ev);
      return;
    }
    // 封面某一行：单击选中（调字号 / 双击改字）
    var cvd = t.closest("[data-cf]");
    if (cvd && cvd.closest(".cover")){
      ev.preventDefault(); ev.stopPropagation();
      selectCover(cvd.getAttribute("data-cf"), cvd);
      return;
    }
    // 并列条目 / 对比卡 / 结论条 / 流程条：单击选中整件（和块一样有浮动工具条）
    var ex = t.closest("[data-edx]");
    if (ex && ex.getAttribute && ex.getAttribute("data-edx")){
      ev.preventDefault(); ev.stopPropagation();
      selectExtra(ex.getAttribute("data-edx"), ex, ev);
      return;
    }
    var root = t.closest("[data-edb]");
    if (root){
      ev.preventDefault(); ev.stopPropagation();
      selectBlock(+root.getAttribute("data-edb"), root, ev);
      return;
    }
    // 揭示卡：单击选中（和块一样有浮动工具条）
    var rev = t.closest(".rev-item");
    if (rev && rev.closest(".revbox") && rev.hasAttribute("data-ridx")){
      ev.preventDefault(); ev.stopPropagation();
      selectReveal(+rev.getAttribute("data-ridx"), rev, ev);
      return;
    }
    // 「学生做」条 / 讲解提示：单击选中（可改字、可删除）
    var pe = t.closest("[data-edt]");
    if (pe){
      ev.preventDefault(); ev.stopPropagation();
      selectPseudo(pe.getAttribute("data-edt"), pe, ev);
      return;
    }
    if (!t.closest(".widget") && t.id !== "title") clearSel();   // 点空白处取消选中
  }
  // 双击：进入就地改字（块正文 / 交互件文字 / 页标题）
  function onDblClick(ev){
    if (!editOn) return;
    var t = ev.target;
    if (!t || !t.closest) return;
    if (t.closest("#edBar,#edRail,#edIns,#edText,#edBlockBar,#edInsertMenu,#edPasteMenu,#edConvertMenu,#edColorMenu,#edMarkBar")) return;
    if (editing && editing.el && editing.el.contains(t)) return;
    // 页级插图：双击直接改图注
    var fgD = t.closest("figure.fig[data-fig]");
    if (fgD){
      ev.preventDefault(); ev.stopPropagation();
      selectFig(+fgD.getAttribute("data-fig"), fgD, ev);
      startFigCaption();
      return;
    }
    // 封面：双击某一行就地改（品牌走右栏「封面信息」）
    var cvD = t.closest ? t.closest("[data-cf]") : null;
    if (cvD){ ev.preventDefault(); ev.stopPropagation(); startCoverField(cvD); return; }
    // 并列条目 / 对比卡 / 结论条 / 流程条：双击进入就地改字
    var exD = t.closest("[data-edx]");
    if (exD && exD.getAttribute && exD.getAttribute("data-edx")){
      ev.preventDefault(); ev.stopPropagation();
      startExtraField(t, ev);
      return;
    }
    // 揭示卡（答案 / 结论）：双击改内容
    var rev = t.closest(".rev-item");
    if (rev && rev.closest(".revbox")){
      var p0 = cur();
      var list0 = (p0 && p0.s.reveal) || [];
      // 优先用 data-ridx 精确对回 reveal[k]（时间线模式下前面的卡可能还没出现）
      var ki = rev.hasAttribute("data-ridx")
        ? +rev.getAttribute("data-ridx")
        : Array.prototype.indexOf.call(rev.parentNode.children, rev);
      var rbody = rev.querySelector(".rev-body");
      if (rbody && list0[ki]){
        ev.preventDefault(); ev.stopPropagation();
        selRevs = [ki]; selRevPrimary = ki; selIdx = []; selPrimary = null;
        rbody.innerHTML = rich(list0[ki].content || "");
        beginEdit(rbody, function(v){ list0[ki].content = v; }, ev, false);
        return;
      }
    }
    // 「学生做」条：双击改字
    var pe = t.closest("[data-edt]");
    if (pe && pe.classList.contains("task")){
      var p5 = cur(); if (!p5) return;
      ev.preventDefault(); ev.stopPropagation();
      selPseudo = { kind: "task", el: pe };
      selIdx = []; selPrimary = null; selRevs = []; selRevPrimary = null;
      var span = pe.querySelector("span") || pe;
      span.innerHTML = rich(p5.s.do || "");
      beginEdit(span, function(v){ p5.s.do = v; }, ev, false);
      return;
    }
    var wAtom = t.closest(".wbint,.witem,.wcf,.wcb,.wsl-var");
    if (wAtom && wAtom.closest(".widget")){
      ev.preventDefault(); ev.stopPropagation();
      clearSel(); startWidgetField(wAtom, ev); return;
    }
    if (t.id === "title"){ ev.preventDefault(); ev.stopPropagation(); startTitle(t, ev); return; }
    var root = t.closest("[data-edb]");
    if (!root) return;
    ev.preventDefault(); ev.stopPropagation();
    var atom = t.closest(ATOMS);
    clearSel();
    startBlock(root, atom || t, ev);
  }

  // ── 并列条目 / 对比卡 / 结论条就地改字 ──
  function splitItem(raw){
    var bar = String(raw || "").indexOf("\uFF5C");   // 全角竖线：左边是徽章，右边是正文
    return bar >= 0
      ? { tag: String(raw).slice(0, bar).trim(), text: String(raw).slice(bar + 1).trim() }
      : { tag: "", text: String(raw || "").trim() };
  }
  function joinItem(tag, text){
    return (tag && tag.trim() ? tag.trim() + "\uFF5C" : "") + (text || "").trim();
  }
  // ── 整件元素就地改字：通用引擎（字段表来自注册表 __novaExtras[].fields） ──
  // 新增元素不用再写分支：只要注册表里有 fields，这里就能双击改字。
  function exGet(obj, path){
    var parts = String(path || "").split(".").filter(Boolean);
    var o = obj;
    for (var i = 0; i < parts.length; i++){ if (o == null) return ""; o = o[parts[i]]; }
    return o == null ? "" : o;
  }
  function exSet(obj, path, val){
    var parts = String(path || "").split(".").filter(Boolean);
    if (!parts.length || obj == null) return;
    var o = obj;
    for (var i = 0; i < parts.length - 1; i++){
      if (o[parts[i]] == null) o[parts[i]] = {};
      o = o[parts[i]];
    }
    o[parts[parts.length - 1]] = val;
  }
  // 把一条字段描述解析成「读 / 写」两个动作（索引层级：i / ci / ri / si / di，逗号分隔）
  function exAccess(s, meta, sp, hit){
    var root = s[meta.data];
    var field = String(sp.field || "");
    var idxName = function(k){ return "data-" + k; };
    // 索引值可能写在卡片 / 行 / 条目的祖先上（data-ci 在 .cmp-card、data-ri 在 .cmp-row 自己）：
    // 从点到的节点往上找最近的带该 data-* 的元素，找不到才算无索引（否则会读到 root[-1]，编辑框空白且写不回去）
    var idxOf = function(k, base){
      var owner = hit.closest ? hit.closest("[" + idxName(k) + "]") : null;
      if (!owner) return -1;
      var v = parseInt(owner.getAttribute(idxName(k)), 10);
      return isNaN(v) ? -1 : v - (base || 0);
    };
    // @attr：字段名取自元素的 data-xxx（如 data-f / data-mvf）；@cell 不是字段名，别当 data-cell 取
    if (field.charAt(0) === "@" && field !== "@self" && field !== "@itemTag" && field !== "@itemText" &&
        field !== "@cell")
      field = hit.getAttribute("data-" + field.slice(1)) || "";

    if (field === "@self")
      return { field: field, wrap: sp.wrap,
               get: function(){ return s[meta.data] || ""; },
               set: function(v){ s[meta.data] = v; } };

    // 路径里带 @索引：`points.@pi` / `bands.@bi.eq`——逐段走，@xxx 表示取该 data-xxx 的下标
    // （渲染器插件的数据是任意嵌套 JSON，通用索引不够用时走这条）
    if (field.indexOf(".@") > 0){
      var segs = field.split(".");
      function pathGet(obj, arr){
        if (!arr.length) return obj;
        var seg = arr[0], next;
        if (seg.charAt(0) === "@"){
          var ii = idxOf(seg.slice(1), sp.indexBase);
          next = ii < 0 ? null : (obj || [])[ii];
        } else next = obj == null ? null : obj[seg];
        return pathGet(next, arr.slice(1));
      }
      function pathSet(obj, arr, val){
        var seg = arr[0];
        if (arr.length === 1){
          if (seg.charAt(0) === "@"){
            var ii = idxOf(seg.slice(1), sp.indexBase);
            if (ii >= 0) obj[ii] = val;
          } else if (obj != null) obj[seg] = val;
          return;
        }
        var next;
        if (seg.charAt(0) === "@"){
          var j = idxOf(seg.slice(1), sp.indexBase);
          if (j < 0) return;
          next = (obj || [])[j];
        } else next = obj == null ? null : obj[seg];
        if (next != null) pathSet(next, arr.slice(1), val);
      }
      return { field: field, wrap: sp.wrap,
               get: function(){
                 var v = pathGet(s[meta.data], segs);
                 return v == null ? "" : String(v);
               },
               set: function(v){ pathSet(s[meta.data], segs, v); } };
    }

    // 并列条目：一条数据是 `标签｜正文`，两半分别改
    if (field === "@itemTag" || field === "@itemText"){
      var arr0 = s[meta.data] || (s[meta.data] = []);
      var ii = idxOf("i");
      var part = splitItem(arr0[ii] || "");
      var isTag = field === "@itemTag";
      return { field: field, wrap: sp.wrap,
               get: function(){ return isTag ? part.tag : part.text; },
               set: function(v){ arr0[ii] = isTag ? joinItem(v, part.text) : joinItem(part.tag, v); } };
    }

    // 表格单元格：矩阵访问 root[scope][r][c].t（scope = head / rows，来自行的 data-ts）
    if (field === "@cell"){
      var host2 = hit.closest ? hit.closest("[data-ts]") : null;
      var scope = host2 ? (host2.getAttribute("data-ts") || "rows") : "rows";
      var tbl = s[meta.data] || {};
      var mtx = tbl[scope] || [];
      var r2 = idxOf("r"), c2 = idxOf("c");
      var row2 = mtx[r2] || [];
      return { field: field, wrap: sp.wrap,
               get: function(){
                 var cell = row2[c2];
                 return cell == null ? "" : (typeof cell === "object" ? (cell.t || "") : String(cell));
               },
               set: function(v){
                 if (r2 < 0 || c2 < 0) return;
                 var cell = row2[c2];
                 if (cell && typeof cell === "object") cell.t = v;
                 else row2[c2] = { t: v, span: 1 };
               } };
    }

    var idxs = String(sp.index || "").split(",").map(function(x){ return x.trim(); }).filter(Boolean);
    if (!idxs.length)
      return { field: field, wrap: sp.wrap, sync: sp.sync,
               get: function(){ return exGet(root, field); },
               set: function(v){ exSet(root, field, v); } };

    if (idxs.length === 1){
      var item = (root || [])[idxOf(idxs[0], sp.indexBase)];
      return { field: field, wrap: sp.wrap, sync: sp.sync, index: idxOf(idxs[0], sp.indexBase),
               get: function(){ return exGet(item, field); },
               set: function(v){ if (item != null) exSet(item, field, v); } };
    }

    // 两级：记录里的数组（对比卡 rows）
    var rec = (root || [])[idxOf(idxs[0])];
    var sub = rec ? rec[field] : null;
    var ri = idxOf(idxs[1]);
    return { field: field, wrap: sp.wrap,
             get: function(){ return (sub || [])[ri] || ""; },
             set: function(v){
               if (!rec) return;
               sub = rec[field] = rec[field] || [];
               sub[ri] = v;
             } };
  }
  // 插件字段常常落在 SVG 分组上（<g data-pi> 包住 <line> + <foreignObject>）：
  // 索引取分组上的 data-*，真正能编辑的是分组里的文字节点，别把分组 innerHTML 整个换掉。
  function textHost(hit){
    if (!hit || !hit.querySelector) return hit;
    if (!(hit.namespaceURI === "http://www.w3.org/2000/svg" || hit.ownerSVGElement)) return hit;
    return hit.querySelector("foreignObject > *") || hit.querySelector("text") || hit;
  }
  function startExtraField(t, ev){
    var p = cur(); if (!p) return;
    var s = p.s;
    var host = t.closest ? t.closest("[data-edx]") : null;
    var kind = host ? (host.getAttribute("data-edx") || "") : "";
    var meta = EX_META[kind];
    if (!host || !meta || !(meta.fields || []).length) return;
    var specs = meta.fields;
    for (var i = 0; i < specs.length; i++){
      var sp = specs[i];
      var hit = t.closest(sp.sel);
      if (!hit || !host.contains(hit)) continue;
      var acc = exAccess(s, meta, sp, hit);
      if (!acc) continue;
      var wrap = acc.wrap || "rich";
      var edEl = textHost(hit);
      if (wrap === "plain"){
        edEl.innerHTML = esc(String(acc.get()));
        beginEdit(edEl, function(v){ acc.set(v); }, ev, "plain");
        return;
      }
      if (wrap === "head"){
        // 对比卡 / 易错卡标题：保留左边的圆形徽章，只把标题文字放进 span 里改
        var markEl = hit.querySelector("i");
        var markTxt = markEl ? markEl.textContent : "";
        hit.innerHTML = (markTxt ? '<i>' + esc(markTxt) + '</i>' : "") +
                        '<span class="ed-h">' + rich(acc.get() || "") + '</span>';
        beginEdit(hit.querySelector(".ed-h"), function(v){ acc.set(v); }, ev, true);
        return;
      }
      edEl.innerHTML = wrap === "math" ? rich(mathWords(acc.get() || "")) : rich(acc.get() || "");
      // 空格子（留空待填）在编辑时也要占位，否则一点就塌、看不到光标
      if (!edEl.innerHTML) edEl.innerHTML = "&nbsp;";
      beginEdit(edEl, function(v){
        acc.set(v);
        // 流程条：上一步的 result 就是下一步的 formula，改结果时把下一步的起点一起改掉
        if (sp.sync === "nextStep" && acc.field === "result"){
          var list = s[meta.data] || [];
          var nxt = list[(acc.index | 0) + 1];
          if (nxt && String(nxt.formula || "").trim()) nxt.formula = v;
        }
      }, ev, true);
      return;
    }
    if (meta.hint) status(meta.hint);
  }

  // ── 交互件就地改字 ──
  function startWidgetField(atom, ev){
    var p = cur(); if (!p || !p.s.widget) return;
    var w = p.s.widget;
    if (atom.classList.contains("wbint")){
      var binEl = atom.closest(".wbin");
      if (!binEl || !w.bins) return;
      var bi = +binEl.getAttribute("data-bin");
      if (w.bins[bi] == null) return;
      atom.innerHTML = rich(w.bins[bi] || "");
      beginEdit(atom, function(v){ w.bins[bi] = v; }, ev, true);
      return;
    }
    if (atom.classList.contains("witem")){
      var ii = +atom.getAttribute("data-wi");
      if (!w.items || !w.items[ii]) return;
      atom.textContent = w.items[ii].text || "";
      beginEdit(atom, function(v){ w.items[ii].text = v; }, ev, true);
      return;
    }
    if (atom.classList.contains("wcf") || atom.classList.contains("wcb")){
      var cardEl = atom.closest(".wcard");
      if (!cardEl || !w.cards) return;
      var k = +cardEl.getAttribute("data-wc");
      if (!w.cards[k]) return;
      var key = atom.classList.contains("wcf") ? "front" : "back";
      atom.innerHTML = rich(w.cards[k][key] || "");
      beginEdit(atom, function(v){ w.cards[k][key] = v; }, ev, true);
      return;
    }
    if (atom.classList.contains("wsl-var")){
      atom.textContent = w.var || "";
      beginEdit(atom, function(v){ w.var = v; }, ev, "plain");
    }
  }

  // ── 交互件拖卡改筐：把卡片从托盘 / 另一个筐拖到目标筐，直接改数据里的正确筐 ──
  var wdrag = null, wsuppress = false;
  function widgetDown(ev){
    if (!editOn) return;
    var it = ev.target && ev.target.closest ? ev.target.closest(".witem") : null;
    if (!it || !it.closest(".widget.wdrag")) return;
    if (editing && editing.el && editing.el.contains(ev.target)) return;
    wdrag = { ii: +it.getAttribute("data-wi"), x: ev.clientX, y: ev.clientY, moved: false, el: it };
  }
  function widgetMove(ev){
    if (!wdrag) return;
    if (!wdrag.moved && Math.abs(ev.clientX - wdrag.x) + Math.abs(ev.clientY - wdrag.y) > 8){
      wdrag.moved = true;
      wdrag.el.classList.add("witem-drag");
    }
    if (!wdrag.moved) return;
    ev.preventDefault();
    var over = document.elementFromPoint(ev.clientX, ev.clientY);
    var bin = over && over.closest ? over.closest(".wbin") : null;
    Array.prototype.forEach.call(document.querySelectorAll(".wbin.wover"), function(x){ x.classList.remove("wover"); });
    if (bin) bin.classList.add("wover");
  }
  function widgetUp(ev){
    if (!wdrag) return;
    var d = wdrag;
    wdrag = null;
    Array.prototype.forEach.call(document.querySelectorAll(".wbin.wover"), function(x){ x.classList.remove("wover"); });
    d.el.classList.remove("witem-drag");
    if (!d.moved) return;                 // 单击 = 改字，交给 onClick
    wsuppress = true;
    setTimeout(function(){ wsuppress = false; }, 350);
    var over = document.elementFromPoint(ev.clientX, ev.clientY);
    var bin = over && over.closest ? over.closest(".wbin") : null;
    var p = cur(); if (!p || !p.s.widget) return;
    var w = p.s.widget;
    if (!bin || !w.items || !w.items[d.ii]) return;
    var bi = +bin.getAttribute("data-bin");
    if (w.items[d.ii].bin === bi) return;
    pushUndo();
    w.items[d.ii].bin = bi;
    relayout(E.pageIndex());
    status("已放进「" + (w.bins[bi] || "筐") + "」");
  }

  // ── 粘贴图片：压一下后内嵌成 data URL，课件仍是单文件 ──
  function fileToDataUrl(file, cb){
    if (!file) return;
    var reader = new FileReader();
    reader.onload = function(){
      var img = new Image();
      img.onload = function(){
        var maxW = 1400;
        var scale = Math.min(1, maxW / (img.width || maxW));
        var cv = document.createElement("canvas");
        cv.width = Math.max(1, Math.round((img.width || maxW) * scale));
        cv.height = Math.max(1, Math.round((img.height || maxW) * scale));
        var src;
        try {
          cv.getContext("2d").drawImage(img, 0, 0, cv.width, cv.height);
          src = cv.toDataURL("image/jpeg", 0.86);
        } catch(e){ src = reader.result; }
        cb(src);
      };
      img.onerror = function(){ cb(reader.result); };
      img.src = reader.result;
    };
    reader.readAsDataURL(file);
  }
  function addImageFromFile(file){
    fileToDataUrl(file, insertImage);
  }
  function insertImage(src){
    var p = cur(); if (!p) return;
    finishEdit();
    pushUndo();
    var blocks = p.s.blocks || (p.s.blocks = []);
    var lb = (lastBlockPage === E.pageIndex() && lastBlock != null) ? lastBlock : null;
    var last = lb != null ? blocks[lb] : null;
    if (last && (last.type || "").toLowerCase() === "image"){
      last.src = src;
      relayout(E.pageIndex());
      status("已替换这张图片");
      return;
    }
    var at = lb != null && lb >= 0 && lb < blocks.length ? lb + 1 : blocks.length;
    blocks.splice(at, 0, { type: "image", src: src, caption: "" });
    lastBlock = at;
    lastBlockPage = E.pageIndex();
    relayout(E.pageIndex());
    status("已插入图片（点图上的说明可改图注）");
  }
  function onPaste(ev){
    if (!editOn || !ev.clipboardData) return;
    // 正在改字（就地编辑 / 输入框 / 文本域）时完全交给浏览器原生粘贴，避免抢文本
    var t = ev.target;
    var typing = !!editing || (t && (t.isContentEditable || /input|textarea|select/i.test(t.tagName || "")));
    if (typing) return;
    // 图片优先
    var items = ev.clipboardData.items;
    if (items){
      for (var k = 0; k < items.length; k++){
        if (items[k].type && items[k].type.indexOf("image/") === 0){
          var f = items[k].getAsFile();
          if (f){
            ev.preventDefault(); ev.stopPropagation();
            // 选中了页级插图：粘贴 = 换这一张的图源；否则按普通图片块插入 / 替换
            if (selFig) fileToDataUrl(f, replaceFigImage);
            else addImageFromFile(f);
            return;
          }
        }
      }
    }
    // 没有图片：编辑器剪贴板里有内容（块 / 整件 / 揭示 / 插图 / 整页），就按类型粘贴
    if (clip){
      ev.preventDefault(); ev.stopPropagation();
      pasteClip();
    }
  }

  // ── 几何图的文字标签：画布上直接拖动 / 方向键微调（所见即所得） ──
  // 只动文字（顶点字母 / 角度数 / 长度文字）；图形本身（点、线）暂不支持拖动。
  function geoCanvasOf(t){ return t && t.closest ? t.closest("canvas.geocv") : null; }
  function geoBlockOf(cv){
    var host = cv && cv.closest ? cv.closest("[data-edb]") : null;
    if (!host) return null;
    var p = cur(); if (!p) return null;
    var bi = +host.getAttribute("data-edb");
    var b = (p.s.blocks || [])[bi];
    return b && (b.type || "").toLowerCase() === "geo" ? { b: b, bi: bi } : null;
  }
  function geoHit(cv, ev){
    var list = cv.__geoLbls || [];
    if (!list.length) return null;
    var r = cv.getBoundingClientRect();
    var kx = r.width / (cv.offsetWidth || 1), ky = r.height / (cv.offsetHeight || 1);
    var x = (ev.clientX - r.left) / (kx || 1), y = (ev.clientY - r.top) / (ky || 1);
    for (var i = list.length - 1; i >= 0; i--){
      var it = list[i];
      if (x >= it.x0 && x <= it.x1 && y >= it.y0 && y <= it.y1) return it;
    }
    return null;
  }
  // 命中文字在块数据里的读写口：形状字母 = labelDx[k]，标注文字 = labelDx
  function geoOffsets(b, hit){
    if (hit.kind === "mark"){
      var m = (b.marks || [])[hit.mi];
      if (!m) return null;
      return {
        get: function(){ return [+(m.labelDx || 0), +(m.labelDy || 0)]; },
        set: function(dx, dy){
          if (dx || dy){ m.labelDx = dx; m.labelDy = dy; }
          else { delete m.labelDx; delete m.labelDy; }
        },
      };
    }
    var sh = (b.shapes || [])[hit.si];
    if (!sh) return null;
    var n = Math.max((sh.labels || []).length, (sh.pts || []).length,
                     (sh.names || []).length, sh.label ? 1 : 0);
    var dxs = sh.labelDx && sh.labelDx.slice ? sh.labelDx.slice() : [];
    var dys = sh.labelDy && sh.labelDy.slice ? sh.labelDy.slice() : [];
    while (dxs.length < n) dxs.push(0);
    while (dys.length < n) dys.push(0);
    var k = Math.max(0, Math.min(n - 1, hit.k | 0));
    return {
      get: function(){ return [+(dxs[k] || 0), +(dys[k] || 0)]; },
      set: function(dx, dy){ dxs[k] = dx; dys[k] = dy; sh.labelDx = dxs; sh.labelDy = dys; },
    };
  }
  // 把偏移写进画布自己的数据副本并重画：拖动时只重画这一块，不整页重排
  function geoLive(cv, hit, dx, dy){
    var data = cv.__geoData;
    if (data){
      if (hit.kind === "mark" && data.marks && data.marks[hit.mi]){
        if (dx || dy){ data.marks[hit.mi].labelDx = dx; data.marks[hit.mi].labelDy = dy; }
        else { delete data.marks[hit.mi].labelDx; delete data.marks[hit.mi].labelDy; }
      } else if (hit.kind === "shape" && data.shapes && data.shapes[hit.si]){
        var s = data.shapes[hit.si];
        var n = Math.max((s.labels || []).length, (s.pts || []).length,
                         (s.names || []).length, s.label ? 1 : 0);
        var a = s.labelDx && s.labelDx.slice ? s.labelDx.slice() : [];
        var b2 = s.labelDy && s.labelDy.slice ? s.labelDy.slice() : [];
        while (a.length < n) a.push(0);
        while (b2.length < n) b2.push(0);
        a[hit.k] = dx; b2[hit.k] = dy;
        s.labelDx = a; s.labelDy = b2;
      }
      // 同步回画布属性：之后窗口缩放 / 重绘仍按拖动后的位置画（不丢手动偏移）
      try { cv.setAttribute("data-geo", JSON.stringify(data)); } catch(e){}
    }
    cv.__geoSel = { kind: hit.kind, si: hit.si, k: hit.k, mi: hit.mi };
    if (window.__novaGeoDraw) window.__novaGeoDraw(cv);
  }
  function geoName(hit){ return hit.kind === "mark" ? ("「" + (hit.text || "标注") + "」") : ("字母 " + hit.text); }
  function clearGeo(){
    if (geoSel && geoSel.cv){
      try { geoSel.cv.__geoSel = null; if (window.__novaGeoDraw) window.__novaGeoDraw(geoSel.cv); } catch(e){}
    }
    geoSel = null;
    geoDrag = null;
  }
  function geoDown(ev){
    var cv = geoCanvasOf(ev.target);
    if (!cv) return false;
    var hit = geoHit(cv, ev);
    if (!hit){ clearGeo(); return false; }
    var gb = geoBlockOf(cv);
    if (!gb) return false;
    var off = geoOffsets(gb.b, hit);
    if (!off) return false;
    ev.preventDefault(); ev.stopPropagation();
    geoSel = { cv: cv, hit: hit, b: gb.b, bi: gb.bi };
    geoDrag = {
      cv: cv, hit: hit, b: gb.b, off: off,
      r: cv.getBoundingClientRect(),
      scale: cv.__geoScale || { x: 1, y: 1 },
      startX: ev.clientX, startY: ev.clientY,
      base: off.get(), moved: false,
    };
    try { cv.setPointerCapture(ev.pointerId); } catch(e){}
    cv.__geoSel = { kind: hit.kind, si: hit.si, k: hit.k, mi: hit.mi };
    if (window.__novaGeoDraw) window.__novaGeoDraw(cv);
    status("点住" + geoName(hit) + "拖动；方向键微调，按 0 复位");
    return true;
  }
  function geoMove(ev){
    if (!geoDrag) return;
    var d = geoDrag;
    var dpx = ev.clientX - d.startX, dpy = ev.clientY - d.startY;
    if (!d.moved && Math.abs(dpx) + Math.abs(dpy) < 2) return;
    if (!d.moved){ d.moved = true; pushUndo(); }
    var kx = d.r.width / (d.cv.offsetWidth || 1), ky = d.r.height / (d.cv.offsetHeight || 1);
    var dx = Math.round((d.base[0] + (dpx / (kx || 1)) / (d.scale.x || 1)) * 10) / 10;
    var dy = Math.round((d.base[1] + (dpy / (ky || 1)) / (d.scale.y || 1)) * 10) / 10;
    dx = Math.max(-40, Math.min(40, dx));
    dy = Math.max(-40, Math.min(40, dy));
    d.off.set(dx, dy);
    geoLive(d.cv, d.hit, dx, dy);
    markDirty();
    ev.preventDefault();
  }
  function geoUp(ev){
    if (!geoDrag) return;
    var d = geoDrag;
    geoDrag = null;
    try { d.cv.releasePointerCapture(ev.pointerId); } catch(e){}
    if (d.moved){
      geoSup = true;
      setTimeout(function(){ geoSup = false; }, 0);
      status("已移动" + geoName(d.hit) + "（方向键继续微调，Ctrl+Z 撤销）");
    }
  }
  function geoNudge(dx, dy){
    if (!geoSel) return false;
    var g = geoSel, off = geoOffsets(g.b, g.hit);
    if (!off) return false;
    var v = off.get();
    var nx = Math.max(-40, Math.min(40, Math.round((v[0] + dx) * 10) / 10));
    var ny = Math.max(-40, Math.min(40, Math.round((v[1] + dy) * 10) / 10));
    pushUndo();
    off.set(nx, ny);
    geoLive(g.cv, g.hit, nx, ny);
    markDirty();
    status(geoName(g.hit) + " 偏移 " + nx + ", " + ny + "（版面 %）");
    return true;
  }
  function geoReset(){
    if (!geoSel) return false;
    var g = geoSel, off = geoOffsets(g.b, g.hit);
    if (!off) return false;
    pushUndo();
    off.set(0, 0);
    geoLive(g.cv, g.hit, 0, 0);
    markDirty();
    status(geoName(g.hit) + " 已回到自动位置");
    return true;
  }

  // ── 图片 / 视频 / 音频：用表单改地址或说明 ──
  function openBlock(bi, anchorEl){
    var p = cur(); if (!p) return;
    var b = (p.s.blocks || [])[bi]; if (!b) return;
    var panel = id("edText"); if (!panel) return;
    var type = (b.type || "text").toLowerCase();
    var title = type === "video" ? "视频地址" : (type === "audio" ? "音频地址" : "图片地址");
    var val = b.src || "";
    var extra = '<div class="hint">说明（留空则不显示）</div><textarea id="edCap" style="min-height:44px">' +
        esc(b.caption || "") + '</textarea>';
    var geo = type === "geo";
    if (geo){
      title = "几何图";
      val = "";
      extra = '<div class="hint">在图上点住字母 / 度数文字直接拖动，方向键微调（Shift 加速，按 0 复位）；' +
        '图形本身（点、线）暂不支持拖动。</div>' +
        '<div class="hint">图注（留空则不显示）</div><textarea id="edCap" style="min-height:40px">' +
        esc(b.caption || "") + '</textarea>';
      // 动画块：把动画参数单独列出来（以前只能改 JSON，动画步在编辑器里看不到）
      if (b.anim){
        var an = (b.anim || "").toLowerCase();
        var anName = an === "rotate" ? "射线旋转" : an === "point" ? "点动成线" :
                     an === "line" ? "线动成面" : an === "reflect" ? "折纸轴对称" : "面动成体";
        var animFields =
          '<div class="hint">动画：' + anName + ' · 图从第 1 拍就在场，step 是「动画那一拍」</div>' +
          '<div class="row2">' +
            '<div><label>动画步（第几拍播放）</label><input id="edAnimStep" type="number" min="1" max="9" step="1" value="' +
              (b.step | 0 || 2) + '"></div>' +
            '<div><label>时长（毫秒）</label><input id="edDuration" type="number" min="500" max="10000" step="500" value="' +
              (b.duration | 0 || 3000) + '"></div>' +
          '</div>' +
          (an === "rotate"
            ? '<div class="row2">' +
                '<div><label>扫过角度（正=逆时针 / 负=顺时针）</label><input id="edSweep" type="number" min="-360" max="360" step="1" value="' +
                  (b.sweep || b.angle || 180) + '"></div>' +
                '<div><label>终止标签</label><input id="edEndLabel" type="text" maxlength="8" value="' +
                  esc(b.endLabel || "") + '"></div>' +
              '</div>'
            : an === "reflect"
            ? '<div class="row2">' +
                '<div><label>对称轴 / 折痕（两个点名，逗号分隔）</label><input id="edAxis" type="text" maxlength="24" value="' +
                  esc((b.axis || []).join(",")) + '"></div>' +
                '<div><label>镜像端点标签</label><input id="edEndLabel" type="text" maxlength="8" value="' +
                  esc(b.endLabel || "") + '"></div>' +
              '</div>' +
              '<div class="row2">' +
                '<div><label>折哪侧（点名 / both / 留空自动）</label><input id="edSide" type="text" maxlength="16" value="' +
                  esc(b.side || "") + '"></div>' +
                '<div><label>折多少度（180 平贴 / 90 立起）</label><input id="edAngle" type="number" min="1" max="180" step="1" value="' +
                  (b.foldAngle || 180) + '"></div>' +
              '</div>' +
              '<div class="row2"><div><label><input id="edOverlap" type="checkbox"' + (b.overlap ? " checked" : "") +
                '> 高亮重叠部分（求重叠面积）</label></div></div>'
            : an === "net"
            ? '<div class="row2">' +
                '<div><label>第几种展开图（cube 0–10 / cuboid 0–53）</label><input id="edWhich" type="number" min="0" max="53" step="1" value="' +
                  (b.which || 0) + '"></div>' +
                '<div><label>方向</label><select id="edNetMode"><option value="fold"' + (b.mode !== "unfold" ? " selected" : "") +
                  '>展开图 → 立体</option><option value="unfold"' + (b.mode === "unfold" ? " selected" : "") + '>立体 → 展开图</option></select></div>' +
              '</div>' +
              '<div class="row2"><div><label>长方体三边（cube 留空）</label><input id="edDims" type="text" maxlength="20" value="' +
                esc((b.dims || []).join(",")) + '"></div></div>'
            : '');
        extra = animFields + extra;
      }
    }
    panel.innerHTML =
      '<div class="tt"><b>' + title + '</b><button id="edClose">×</button></div>' +
      (geo ? "" : '<textarea id="edVal" style="min-height:90px">' + esc(val) + '</textarea>') + extra +
      '<div class="hint">改完点「应用」。</div>' +
      '<div class="ft"><button id="edCancel">取消</button><button class="pri" id="edOk">应用</button></div>';
    panel.style.display = "block";
    if (anchorEl){
      var r = anchorEl.getBoundingClientRect();
      var left = Math.min(Math.max(12, r.left), window.innerWidth - 460);
      var top = Math.min(Math.max(56, r.top), window.innerHeight - 320);
      panel.style.left = left + "px";
      panel.style.top = top + "px";
    } else { panel.style.left = "240px"; panel.style.top = "90px"; }
    var valEl = id("edVal");
    if (valEl) valEl.focus();
    id("edClose").onclick = closeBlock;
    id("edCancel").onclick = closeBlock;
    id("edOk").onclick = function(){
      var vEl = id("edVal");
      var v = vEl ? vEl.value : "";
      finishEdit();
      if (geo){
        pushUndo();
        // 文字标签的位置改为在画布上直接拖动（labelDx / labelDy），这里只收图注与动画参数
        // 动画参数（step / duration / sweep / endLabel）：与播放端同一套约束
        if (b.anim){
          var stEl = id("edAnimStep");
          var st = stEl ? parseInt(stEl.value, 10) : 0;
          if (isFinite(st) && st > 0) b.step = Math.max(1, Math.min(9, st));
          var duEl = id("edDuration");
          var du = duEl ? parseInt(duEl.value, 10) : 0;
          if (isFinite(du) && du > 0) b.duration = Math.max(500, Math.min(10000, du));
          var anNow = (b.anim || "").toLowerCase();
          if (anNow === "rotate"){
            var swEl = id("edSweep");
            var sw = swEl ? parseInt(swEl.value, 10) : 180;
            b.sweep = (!isFinite(sw) || sw === 0) ? 180 : Math.max(-360, Math.min(360, sw));
            var elEl = id("edEndLabel");
            b.endLabel = elEl ? elEl.value.trim() : "";
          } else if (anNow === "reflect"){
            var axEl = id("edAxis");
            if (axEl) b.axis = axEl.value.split(/[,，\s]+/).map(function(x){ return x.trim(); })
              .filter(Boolean).slice(0, 2);
            var elEl2 = id("edEndLabel");
            b.endLabel = elEl2 ? elEl2.value.trim() : "";
            var sdEl = id("edSide");
            if (sdEl) b.side = sdEl.value.trim();
            var agEl = id("edAngle");
            if (agEl){ var ag = parseInt(agEl.value, 10); b.foldAngle = isFinite(ag) ? Math.max(1, Math.min(180, ag)) : 180; }
            var ovEl = id("edOverlap");
            if (ovEl) b.overlap = !!ovEl.checked;
          } else if (anNow === "net"){
            var whEl = id("edWhich");
            if (whEl){ var wh = parseInt(whEl.value, 10); b.which = isFinite(wh) ? Math.max(0, wh) : 0; }
            var mdEl = id("edNetMode");
            if (mdEl) b.mode = mdEl.value === "unfold" ? "unfold" : "fold";
            var dmEl = id("edDims");
            if (dmEl){
              var ds = dmEl.value.split(/[,，\s]+/).map(function(x){ return parseFloat(x); }).filter(function(x){ return isFinite(x) && x > 0; });
              b.dims = ds.slice(0, 3);
            }
          }
        }
      } else {
        pushUndo();
        b.src = v;
      }
      var cap = id("edCap");
      if (cap) b.caption = cap.value.trim();
      closeBlock();
      relayout(E.pageIndex());
      status("已修改第 " + (bi + 1) + " 块");
    };
  }
  function closeBlock(){ var p = id("edText"); if (p) p.style.display = "none"; }

  // ── 页级操作 ──
  // 注意：relayout / E.pageIndex() 用的是**全局页号**（跨环节拉平），p.si 只是本环节内的序号，
  // 所以插完页要 relayout(E.pageIndex() + 1)，传 p.si + 1 会跳到别的环节（复制页看起来「没反应」）。
  function addPage(copy){
    var p = cur(); if (!p) return;
    finishEdit();
    pushUndo();
    if (copy){
      var fresh = JSON.parse(JSON.stringify(p.s));
      fresh.title = (fresh.title || "页面") + "（副本）";
      p.c.slides.splice(p.si + 1, 0, fresh);
      // 同时放进剪贴板：之后还能在别的环节再粘一份整页
      setClip({ type: "page", slide: JSON.parse(JSON.stringify(p.s)) });
      relayout(E.pageIndex() + 1);
      status("已复制本页（之后还能点「粘贴整页」再放一份）");
    } else {
      var blank = { title: "新页面", blocks: [], type: "generic", do: "", minutes: 5, core: false, cut: 0 };
      p.c.slides.splice(p.si + 1, 0, blank);
      relayout(E.pageIndex() + 1);
      status("已新增一页");
    }
  }
  function delPage(){
    var all = pages();
    if (all.length <= 1) { status("至少保留一页"); return; }
    var p = cur(); if (!p) return;
    finishEdit();
    pushUndo();
    p.c.slides.splice(p.si, 1);
    relayout(Math.max(0, E.pageIndex() - 1));
    status("已删除一页");
  }
  function movePage(dir){
    var p = cur(); if (!p) return;
    finishEdit();
    pushUndo();
    var si = p.si;
    if (dir < 0 && si > 0){
      var t = p.c.slides[si - 1]; p.c.slides[si - 1] = p.c.slides[si]; p.c.slides[si] = t;
    } else if (dir > 0 && si < p.c.slides.length - 1){
      var t2 = p.c.slides[si + 1]; p.c.slides[si + 1] = p.c.slides[si]; p.c.slides[si] = t2;
    } else {
      status(dir < 0 ? "已经是本环节第一页" : "已经是本环节最后一页");
      return;
    }
    relayout(E.pageIndex() + dir);
  }

  // ── 保存 / 撤销 / 预览 ──
  function save(){
    finishEdit();
    var payload = JSON.stringify(D);
    if (window.chrome && window.chrome.webview){
      window.chrome.webview.postMessage("nova-deck-save|" + payload);
      status("保存中…");
    } else {
      status("保存要在 Nova 编辑器里用");
    }
  }
  // 宿主写盘成功后才回执：保存失败时脏标记要留着，关窗才会提醒老师
  window.__novaEdSaved = function(){ saved = true; status("已保存"); };
  function doUndo(){
    if (!undo.length) { status("没有可撤销的操作"); return; }
    finishEdit();
    redo.push(snapshot());
    restore(undo.pop());
    relayout(E.pageIndex());
    markDirty();
    status("已撤销");
  }
  function doRedo(){
    if (!redo.length) { status("没有可重做的操作"); return; }
    finishEdit();
    undo.push(snapshot());
    restore(redo.pop());
    relayout(E.pageIndex());
    markDirty();
    status("已重做");
  }
  // 右侧属性栏展开 / 折叠（折叠后正文可用宽度变大）
  function setIns(open){
    document.body.classList.toggle("ins-on", !!open);
    try { localStorage.setItem("nova.deck.ins", open ? "1" : "0"); } catch(e){}
    var b = id("edInsBtn"); if (b) b.textContent = open ? "收起属性" : "属性";
    try { E.render(true); markBlocks(); } catch(e){}
    // 正文可用宽度变了，重新跑一次播放器的自动适配（fitStage 只监听 resize）
    try { window.dispatchEvent(new Event("resize")); } catch(e){}
    layoutGrips();
  }
  function togglePreview(){
    finishEdit();
    clearSel();
    editOn = !editOn;
    // 预览态按真实播放处理交互件（翻牌 / 拖拽可点）；回到编辑再切回编辑态布局
    window.__novaWidgetEdit = editOn;
    document.body.classList.toggle("ed-on", editOn);
    document.body.classList.toggle("previewing", !editOn);
    var modeEl = id("edMode");
    if (modeEl) modeEl.textContent = editOn ? "✎ 编辑模式" : "▶ 预览模式";
    if (editOn){
      E.prefs.steps = false;
      showAll(true);
      markBlocks();
      // 预览里可能已经翻到别的页：回来时页列表 / 属性栏 / 手柄都要对齐当前页
      paintRail();
      paintIns();
      layoutGrips();
      status("编辑中 · 单击选中，双击改字");
    } else {
      E.prefs.steps = savedSteps;
      showAll(false); status("预览（逐条按播放设置）");
    }
    layoutGrips();
    scheduleSteps();
    // 编辑 / 预览换布局后可用宽度变了：让播放器重新自动适配一次，预览才是「播放时的样子」
    try { window.dispatchEvent(new Event("resize")); } catch(e){}
    id("edPreview").textContent = editOn ? "预览" : "回到编辑";
  }

  // ── 装配 ──
  function build(){
    var bar = document.createElement("div");
    bar.id = "edBar";
    bar.innerHTML =
      '<b>课件编辑</b><span id="edMode">✎ 编辑模式</span>' +
      '<button id="edUndo">撤销</button><button id="edRedo">重做</button>' +
      '<button id="edAdd">＋新页</button><button id="edDup">复制页</button><button id="edPaste" disabled>粘贴</button><button id="edPasteMore" title="粘贴位置">▾</button><button id="edInsert">＋插入</button>' +
      '<button id="edDel">删除页</button><button id="edUp">↑</button><button id="edDown">↓</button><button id="edRenumber" title="按排版顺序重编本页步号（粘贴 / 拖动后用）">重排步号</button>' +
      '<span class="sp"></span><span class="st" id="edStatus">编辑中 · 单击选中，双击改字</span>' +
      '<button id="edInsBtn">属性</button>' +
      '<button id="edPreview">预览</button><button class="pri" id="edSave">保存</button>' +
      '<button id="edExit">关闭</button>';
    var rail = document.createElement("div"); rail.id = "edRail";
    var ins = document.createElement("div"); ins.id = "edIns";
    var text = document.createElement("div"); text.id = "edText"; text.style.display = "none";
    document.body.appendChild(bar); document.body.appendChild(rail);
    document.body.appendChild(ins); document.body.appendChild(text);
    document.body.classList.add("ed-on");

    id("edUndo").onclick = doUndo;
    id("edRedo").onclick = doRedo;
    id("edAdd").onclick = function(){ addPage(false); };
    id("edDup").onclick = function(){ addPage(true); };
    id("edPaste").onclick = function(){ pasteClip("after"); };
    id("edRenumber").onclick = resequencePage;
    // 粘贴位置菜单：选中之后 / 页首 / 页末（块与揭示卡都适用）
    var pasteMenu = document.createElement("div");
    pasteMenu.id = "edPasteMenu";
    pasteMenu.innerHTML =
      '<button data-pw="after">粘贴到选中之后</button>' +
      '<button data-pw="start">粘贴到页首</button>' +
      '<button data-pw="end">粘贴到页末</button>';
    document.body.appendChild(pasteMenu);
    id("edPasteMore").onclick = function(ev){
      ev.preventDefault(); ev.stopPropagation();
      if (!clip){ status("剪贴板里还没有复制的内容"); return; }
      if (pasteMenu.style.display === "block"){ pasteMenu.style.display = "none"; return; }
      var r = id("edPasteMore").getBoundingClientRect();
      pasteMenu.style.left = Math.round(r.left) + "px";
      pasteMenu.style.top = Math.round(r.bottom + 6) + "px";
      pasteMenu.style.display = "block";
    };
    pasteMenu.addEventListener("click", function(ev){
      var t = ev.target && ev.target.closest ? ev.target.closest("[data-pw]") : null;
      if (!t) return;
      pasteMenu.style.display = "none";
      pasteClip(t.getAttribute("data-pw"));
    });
    document.addEventListener("pointerdown", function(ev){
      if (ev.target && ev.target.closest && ev.target.closest("#edPasteMenu,#edPasteMore")) return;
      pasteMenu.style.display = "none";
    }, true);
    updatePasteBtn();
    // 插入元素菜单
    var insertMenu = document.createElement("div");
    insertMenu.id = "edInsertMenu";
    insertMenu.innerHTML = INSERT_KINDS.map(function(k){
      return '<button data-ik="' + k[1] + '">' + k[0] + '</button>';
    }).join("");
    document.body.appendChild(insertMenu);
    id("edInsert").onclick = function(ev){
      ev.preventDefault(); ev.stopPropagation();
      if (insertMenu.style.display === "block"){ insertMenu.style.display = "none"; return; }
      var r = id("edInsert").getBoundingClientRect();
      insertMenu.style.left = Math.round(r.left) + "px";
      insertMenu.style.top = Math.round(r.bottom + 6) + "px";
      insertMenu.style.display = "block";
    };
    insertMenu.addEventListener("click", function(ev){
      var t = ev.target && ev.target.closest ? ev.target.closest("[data-ik]") : null;
      if (!t) return;
      insertMenu.style.display = "none";
      insertBlock(t.getAttribute("data-ik"));
    });
    document.addEventListener("pointerdown", function(ev){
      if (ev.target && ev.target.closest && ev.target.closest("#edInsertMenu,#edInsert")) return;
      insertMenu.style.display = "none";
    }, true);
    id("edDel").onclick = delPage;
    id("edUp").onclick = function(){ movePage(-1); };
    id("edDown").onclick = function(){ movePage(1); };
    id("edSave").onclick = save;
    id("edPreview").onclick = togglePreview;
    // 右侧属性栏默认折叠，把宽度让给正文；状态记在本机
    var insSaved = false;
    try { insSaved = localStorage.getItem("nova.deck.ins") === "1"; } catch(e){}
    document.body.classList.toggle("ins-on", insSaved);
    id("edInsBtn").textContent = insSaved ? "收起属性" : "属性";
    id("edInsBtn").onclick = function(){ setIns(!document.body.classList.contains("ins-on")); };
    id("edExit").onclick = function(){
      finishEdit();
      if (!saved && !confirm("还有没保存的修改，确定关闭？")) return;
      if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage("nova-deck-close");
    };

    document.addEventListener("keydown", function(ev){
      var t = ev.target || {};
      var typing = /input|textarea|select/i.test(t.tagName || "") || !!t.isContentEditable;
      if ((ev.ctrlKey || ev.metaKey) && String(ev.key).toLowerCase() === "s"){ ev.preventDefault(); save(); return; }
      if (typing) return;                     // 正在改字：撤销交给浏览器原生
      // 选中了几何文字标签：方向键微调（Shift 加速），0 / Backspace 复位，Esc 取消选中
      if (geoSel && !ev.ctrlKey && !ev.metaKey && !ev.altKey){
        var unit = ev.shiftKey ? 2 : 0.6;
        if (ev.key === "ArrowLeft" && geoNudge(-unit, 0)){ ev.preventDefault(); ev.stopPropagation(); return; }
        if (ev.key === "ArrowRight" && geoNudge(unit, 0)){ ev.preventDefault(); ev.stopPropagation(); return; }
        if (ev.key === "ArrowUp" && geoNudge(0, -unit)){ ev.preventDefault(); ev.stopPropagation(); return; }
        if (ev.key === "ArrowDown" && geoNudge(0, unit)){ ev.preventDefault(); ev.stopPropagation(); return; }
        if ((ev.key === "0" || ev.key === "Backspace") && geoReset()){ ev.preventDefault(); ev.stopPropagation(); return; }
        if (ev.key === "Escape"){ clearGeo(); return; }
      }
      if ((ev.ctrlKey || ev.metaKey) && String(ev.key).toLowerCase() === "c" &&
          (selIdx.length || selRevs.length || selExtra || selFig)){
        ev.preventDefault(); copySelected(); return;
      }
      if ((ev.ctrlKey || ev.metaKey) && String(ev.key).toLowerCase() === "z"){ ev.preventDefault(); doUndo(); return; }
      if ((ev.ctrlKey || ev.metaKey) && String(ev.key).toLowerCase() === "y"){ ev.preventDefault(); doRedo(); return; }
      if (ev.key === "Delete" && (selIdx.length || selRevs.length || selPseudo || selExtra)){ ev.preventDefault(); deleteSelected(); return; }
      if (ev.key === "Escape"){ closeBlock(); clearSel(); }
    });

    // 块排序手柄 / 落点线 / 步骤序号角标 / 交互件拖动 / 粘贴图片
    var grips = document.createElement("div"); grips.id = "edGrips";
    var line = document.createElement("div"); line.id = "edLine";
    var stepsLayer = document.createElement("div"); stepsLayer.id = "edSteps";
    document.body.appendChild(grips); document.body.appendChild(line); document.body.appendChild(stepsLayer);
    // 选中块后的浮动工具条
    var blockBar = document.createElement("div");
    blockBar.id = "edBlockBar";
    blockBar.innerHTML =
      '<button id="edSelEdit">✎ 编辑</button>' +
      '<span class="fs" id="edSelFs">100%</span>' +
      '<button id="edSelMinus">A−</button><button id="edSelPlus">A＋</button>' +
      '<select id="edSelFont"><option value="">默认字体</option>' +
      '<option value="Microsoft YaHei">微软雅黑</option><option value="SimSun">宋体</option>' +
      '<option value="KaiTi">楷体</option><option value="FangSong">仿宋</option></select>' +
      '<button id="edSelColor">A 色 ▾</button>' +
      '<button id="edSelUp">↑ 上移</button><button id="edSelDown">↓ 下移</button>' +
      '<button id="edSelCopy">复制</button><button id="edSelConvert">转换 ▾</button><button id="edSelDup">就地复制</button>' +
      '<button id="edSelStep"># 步号</button>' +
      '<button id="edSelItemAdd">＋ 条目</button><button id="edSelItemDel">− 末条</button>' +
      '<button id="edSelToneA">甲·蓝</button><button id="edSelToneB">乙·绿</button>' +
      '<button id="edSelStpLay">布局：横</button>' +
      '<button id="edSelFigLay">位置：右</button><button id="edSelFigSrc">换图</button>' +
      '<button id="edSelDel" class="danger">🗑 删除</button>';
    document.body.appendChild(blockBar);
    id("edSelEdit").onclick = editSelected;
    id("edSelMinus").onclick = function(){ bumpFont(-0.1); };
    id("edSelPlus").onclick = function(){ bumpFont(0.1); };
    id("edSelFont").onchange = function(){ setBlockFont(this.value); };
    id("edSelUp").onclick = function(){ moveSelected(-1); };
    id("edSelDown").onclick = function(){ moveSelected(1); };
    id("edSelCopy").onclick = copySelected;
    id("edSelDup").onclick = duplicateSelected;
    // 转换菜单：把选中的元素换成另一种性质（文本类互通 / 卡片 2 张 ↔ 对比卡）
    var convertMenu = document.createElement("div");
    convertMenu.id = "edConvertMenu";
    document.body.appendChild(convertMenu);
    id("edSelConvert").onclick = function(ev){
      ev.preventDefault(); ev.stopPropagation();
      openConvertMenu();
    };
    convertMenu.addEventListener("click", function(ev){
      var t = ev.target && ev.target.closest ? ev.target.closest("[data-cv]") : null;
      if (!t) return;
      convertMenu.style.display = "none";
      runConvert(t.getAttribute("data-cv"));
    });
    document.addEventListener("pointerdown", function(ev){
      if (ev.target && ev.target.closest && ev.target.closest("#edConvertMenu,#edSelConvert")) return;
      convertMenu.style.display = "none";
    }, true);
    // 文字颜色菜单（整块 / 整条揭示的语义色）
    var colorMenu = document.createElement("div");
    colorMenu.id = "edColorMenu";
    document.body.appendChild(colorMenu);
    id("edSelColor").onclick = function(ev){
      ev.preventDefault(); ev.stopPropagation();
      openColorMenu();
    };
    colorMenu.addEventListener("click", function(ev){
      var t = ev.target && ev.target.closest ? ev.target.closest("[data-cl]") : null;
      if (!t) return;
      colorMenu.style.display = "none";
      setBlockColor(t.getAttribute("data-cl") || "");
    });
    document.addEventListener("pointerdown", function(ev){
      if (ev.target && ev.target.closest && ev.target.closest("#edColorMenu,#edSelColor")) return;
      colorMenu.style.display = "none";
    }, true);
    // 选中几个字 → 浮出强调色条（双击改字时用；落盘成 ==ok:文字== 这类标记）
    var markBar = document.createElement("div");
    markBar.id = "edMarkBar";
    document.body.appendChild(markBar);
    (function(){
      var h = '<button data-mk="">清除</button>';
      COLOR_ORDER.forEach(function(c){
        h += '<button data-mk="' + c + '"><i style="background:var(' + COLOR_VAR[c] + ')"></i>' + COLOR_CN[c] + '</button>';
      });
      markBar.innerHTML = h;
    })();
    markBar.addEventListener("pointerdown", function(ev){
      var b = ev.target && ev.target.closest ? ev.target.closest("[data-mk]") : null;
      if (!b) return;
      ev.preventDefault(); ev.stopPropagation();
      applyMark(b.getAttribute("data-mk") || "");
    });
    document.addEventListener("selectionchange", function(){
      if (!editOn || !editing){ markBar.style.display = "none"; return; }
      var sel = window.getSelection();
      if (!sel || sel.rangeCount === 0 || sel.isCollapsed){ markBar.style.display = "none"; return; }
      var r = sel.getRangeAt(0);
      if (!editing.el || !editing.el.contains(r.commonAncestorContainer)){ markBar.style.display = "none"; return; }
      var rc = r.getBoundingClientRect();
      if (!rc || (!rc.width && !rc.height)){ markBar.style.display = "none"; return; }
      markBar.style.display = "flex";
      markBar.style.left = Math.round(Math.max(206, Math.min(rc.left, window.innerWidth - markBar.offsetWidth - 16))) + "px";
      markBar.style.top = Math.round(Math.max(56, rc.top - 42)) + "px";
    });
    id("edSelStep").onclick = openExtraStepFromBar;
    id("edSelItemAdd").onclick = addListItem;
    id("edSelItemDel").onclick = removeLastItem;
    id("edSelToneA").onclick = function(){ cycleTone(0); };
    id("edSelToneB").onclick = function(){ cycleTone(1); };
    id("edSelStpLay").onclick = cycleStepsLayout;
    id("edSelFigLay").onclick = cycleFigLayout;
    id("edSelFigSrc").onclick = pickFigImage;
    id("edSelDel").onclick = deleteSelected;
    document.addEventListener("pointerdown", function(ev){
      if (ev.target && ev.target.closest && ev.target.closest("#edBar,#edRail,#edIns,#edText,#edBlockBar")) return;
      if (editOn && geoDown(ev)) return;
      gripPointerDown(ev);
      widgetDown(ev);
    }, true);
    document.addEventListener("pointermove", function(ev){
      if (geoDrag){ geoMove(ev); return; }
      gripPointerMove(ev); widgetMove(ev);
    }, true);
    document.addEventListener("pointerup", function(ev){
      if (geoDrag){ geoUp(ev); return; }
      gripPointerUp(ev); widgetUp(ev);
    }, true);
    document.addEventListener("paste", onPaste, true);
    var onScrollResize = function(){ scheduleGrips(); scheduleSteps(); };
    window.addEventListener("scroll", onScrollResize, true);
    window.addEventListener("resize", onScrollResize);
    var stageEl = id("stage");
    if (stageEl) stageEl.addEventListener("scroll", onScrollResize);

    // 单击选中、双击改字（捕获阶段拦下播放器的点击）
    document.addEventListener("click", onClick, true);
    document.addEventListener("dblclick", onDblClick, true);
    // 播放器自己的翻页 / 环节按钮：左侧页列表与右侧属性跟着刷新，保持联动
    ["btnPrev","btnNext","prevL","prevR","nextL","nextR"].forEach(function(x){
      var el = id(x);
      if (el) el.addEventListener("click", function(){ setTimeout(syncPageFromPlayer, 120); });
    });
    var cycNav = id("cycles");
    if (cycNav) cycNav.addEventListener("click", function(){ setTimeout(syncPageFromPlayer, 120); });
    window.addEventListener("keydown", function(ev){
      var tg = ev.target || {};
      if (/input|textarea|select/i.test(tg.tagName || "") || tg.isContentEditable) return;
      if (["ArrowLeft","ArrowRight"," ","PageUp","PageDown","Home","End"].indexOf(ev.key) >= 0)
        setTimeout(syncPageFromPlayer, 180);
    });

    E.prefs.steps = false;
    E.rebuild();
    showAll(true);
    markBlocks();
    paintRail();
    paintIns();
    layoutGrips();
    setTimeout(scheduleGrips, 600);

    // 播放器自己也会重绘（MathJax 就绪后首屏重排等）：正文一换就重新做块标记
    var markTimer = null;
    if (window.MutationObserver){
      new MutationObserver(function(){
        if (!editOn || markTimer) return;
        markTimer = setTimeout(function(){ markTimer = null; markBlocks(); }, 60);
      }).observe(id("body"), { childList: true });
    }
  }

  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", build);
  else build();
})();
</script>
""";
}
