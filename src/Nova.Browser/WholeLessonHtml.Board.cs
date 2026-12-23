using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nova.Browser;

public static partial class WholeLessonHtml
{
    public static string BuildBoardPage()
    {
        var lesson = new WholeLesson
        {
            Title = "白板画图",
            Cycles =
            {
                new WholeCycle
                {
                    Id = "c1", Label = "画图", Minutes = 45,
                    Slides = { new WholeSlide { Title = "画图" } },
                },
            },
        };
        var html = Build(lesson);
        var idx = html.LastIndexOf("</body>", StringComparison.Ordinal);
        return idx > 0 ? html.Insert(idx, BoardOnlyStyle + BoardOnlyScript) : html;
    }

    /// <summary>白板叠层专用样式：整页只剩黑板和工具条。</summary>
    private const string BoardOnlyStyle = """
<style>
  body.wb-geo header, body.wb-geo .console, body.wb-geo .edge,
  body.wb-geo .stage, body.wb-geo .inkhint{display:none !important}
  body.wb-geo main{padding:0 !important;gap:0}
  body.wb-geo aside.board{flex:1 1 auto !important;width:auto !important;min-width:0}
  body.wb-geo .board-card{border-radius:0;padding:10px 12px 12px}
  body.wb-geo .board-card h3{display:none}
  body.wb-geo #grpWrite, body.wb-geo #panWrite,
  body.wb-geo #grpView, body.wb-geo #panView{display:none}
  body.wb-geo .btools{justify-content:flex-start;margin:0 0 4px}
  #novaExitGeo{position:fixed;right:16px;bottom:16px;z-index:99;min-height:42px;padding:0 18px;border-radius:10px;
               border:1px solid rgba(238,243,238,.3);background:rgba(10,16,20,.88);color:#dfe9e2;
               font-family:"Microsoft YaHei UI",sans-serif;font-size:14.5px;cursor:pointer;touch-action:manipulation}
  #novaExitGeo:hover{background:rgba(238,243,238,.2)}
</style>
""";

    /// <summary>白板叠层专用脚本：进来就把「画图」面板摊开，右下角留一个退出按钮。</summary>
    private const string BoardOnlyScript = """
<script>
(function(){
  "use strict";
  document.body.classList.add("wb-geo");
  // 退出按钮画在网页里：WebView2 是独立子窗口，WPF 的按钮盖不到它上面
  var b = document.createElement("button");
  b.id = "novaExitGeo";
  b.type = "button";
  b.textContent = "← 退出画图";
  b.onclick = function(){
    if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage("nova-exit-geo");
  };
  document.body.appendChild(b);
  setTimeout(function(){
    var g = document.getElementById("grpGeo");
    var p = document.getElementById("panGeo");
    if (g && p && !p.classList.contains("open")) g.click();
  }, 80);
})();
</script>
""";

    /// <summary>
    /// 独立板书页：整屏只有黑板（手写 / 笔型 / 画图 / 掌擦 / 解1～4 全在），
    /// 供在浏览器标签里和教材左右并排使用。题目直接在页面里粘贴，存在本机。
    /// </summary>
    public static string BuildBlackboardPage()
    {
        var lesson = new WholeLesson
        {
            Title = "板书",
            Cycles =
            {
                new WholeCycle
                {
                    Id = "c1", Label = "板书", Minutes = 45,
                    Slides = { new WholeSlide { Title = "板书" } },
                },
            },
        };
        var html = Build(lesson);
        var idx = html.LastIndexOf("</body>", StringComparison.Ordinal);
        return idx > 0 ? html.Insert(idx, BlackboardStyle + BlackboardScript) : html;
    }

    /// <summary>把独立板书页写到数据目录并返回路径：每次打开重写一份，题目和手写由页面自己记在本机。</summary>
    public static string SaveBlackboardPage()
    {
        var dir = Path.Combine(App.DataRoot, "board");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "blackboard.html");
        File.WriteAllText(path, BuildBlackboardPage(), new UTF8Encoding(false));
        return path;
    }

    /// <summary>独立板书专用样式：藏掉整课的外壳，黑板占满整个标签页。</summary>
    private const string BlackboardStyle = """
<style>
  body.nova-board header, body.nova-board .console, body.nova-board .edge,
  body.nova-board .stage, body.nova-board .inkhint, body.nova-board #thin{display:none !important}
  body.nova-board main{padding:0 !important;gap:0}
  /* 独立板书：不管上次存的是几栏布局（layout-2 会把黑板整个藏掉），黑板必须一直显示 */
  body.nova-board aside.board{display:flex !important;flex:1 1 auto !important;width:auto !important;min-width:0}
  /* 亮色=白板写深字，暗色=黑板写浅字：和整课播放器的亮暗按钮同一套开关 */
  body.nova-board{--board:#fff;--chalk:#1f2937}
  body.nova-board.theme-dark{--board:#000;--chalk:#e9f1ea}
  body.nova-board .board-card{border-radius:0;padding:14px 18px}
  body.nova-board .board-card h3{display:none}
  /* 一级按钮和二级面板都靠右：和课件里一样，手不用横穿整块黑板。
     第一排右边留出一列给「亮色 / 收起工具」；第二排不留白，照样贴最右边 */
  body.nova-board .bhead{justify-content:flex-end;padding-right:170px}
  body.nova-board .btools{justify-content:flex-end;margin:0 0 6px}
  body.nova-board #grpView, body.nova-board #panView{display:none}
  /* 顶栏按钮：亮色 / 暗色各一套「实底 + 高对比字」，不管黑板是白是黑都看得清。
     之前统一刷深底，浅色主题下深底 + 禁用半透明，几乎看不见。 */
  body.nova-board{--chip-bg:#f1f3f5;--chip-ink:#1f2937;--chip-line:#c8ced6;--chip-hover:#e3e7ec}
  body.nova-board.theme-dark{--chip-bg:#232b33;--chip-ink:#e9eef3;--chip-line:#3b4650;--chip-hover:#2f3a45}
  body.nova-board .bsbtn, body.nova-board .btool{background:var(--chip-bg);color:var(--chip-ink);
             border-color:var(--chip-line);box-shadow:0 1px 2px rgba(0,0,0,.12)}
  body.nova-board .bsbtn:hover, body.nova-board .btool:hover{background:var(--chip-hover)}
  body.nova-board .bsbtn:disabled{background:transparent;color:var(--chip-ink);opacity:.48;box-shadow:none}
  body.nova-board .bsbtn.on, body.nova-board .btool.on{background:#ffd279;border-color:#ffd279;color:#1b1b1b}
  body.nova-board .btool.act{border-color:#d39200;color:#8a5a00;font-weight:700}
  body.nova-board.theme-dark .btool.act{border-color:#ffd279;color:#ffd279}
  body.nova-board .btool.on.act{color:#1b1b1b}
  /* 独立板书没有「课件里逐行写出的板书稿」：下一行 / 全部 / 清空永远用不上，藏掉省地方 */
  body.nova-board #bsNext, body.nova-board #bsAll, body.nova-board #bsClear{display:none}
  /* 题目条与题号也换成和顶栏一致的高对比配色（白板上原来的浅字看不见） */
  body.nova-board .qtabs button{background:var(--chip-bg);color:var(--chip-ink);border-color:var(--chip-line)}
  body.nova-board .qtabs button:hover{background:var(--chip-hover)}
  body.nova-board .qtabs button.on{background:#ffd279;border-color:#ffd279;color:#1b1b1b}
  body.nova-board:not(.theme-dark) .qtabs .qlbl,
  body.nova-board:not(.theme-dark) .qtabs .qcnt{color:#5b6673}
  body.nova-board:not(.theme-dark) .qbar{border-bottom-color:rgba(31,41,55,.28)}
  body.nova-board:not(.theme-dark) .qblk{border-color:rgba(31,41,55,.3)}
  body.nova-board:not(.theme-dark) .qhd span,
  body.nova-board:not(.theme-dark) .qhd .qwho{color:#a2472c}
  /* 题干原本是白粉笔色：白板上必须换成深墨，不然整道题看不见 */
  body.nova-board:not(.theme-dark) .qtext{color:#1f2937}
  /* 白板（亮色）上板书正文的边线 / 强调色也要深色化，否则浅黄浅灰写在白底上看不见 */
  body.nova-board:not(.theme-dark) .brow{border-left-color:rgba(31,41,55,.28)}
  body.nova-board:not(.theme-dark) .brow b,
  body.nova-board:not(.theme-dark) .brow.l1{border-left-color:#a2472c}
  body.nova-board:not(.theme-dark) .brow b{color:#a2472c}
  body.nova-board:not(.theme-dark) .brow.l3{color:#5b6673}
  body.nova-board:not(.theme-dark) .brow.role-warn{border-left-color:#b45309}
  body.nova-board:not(.theme-dark) .brow.role-tip{border-left-color:#1f4e79}
  body.nova-board:not(.theme-dark) .bsec{border-top-color:rgba(31,41,55,.18);color:#5b6673}
  body.nova-board:not(.theme-dark) .bsec.now{color:#a2472c}
  body.nova-board:not(.theme-dark) .bsec.now::before{background:#a2472c}
  .bsbtn.hide{display:none}
  /* 上方两排工具可折叠：收起后整块黑板都留给书写，右上角留一个小胶囊能展开 */
  body.tools-folded .bhead, body.tools-folded .btools{display:none !important}
  /* 按钮永远压在墨迹 / 批注层上面：任何书写状态下都点得到 */
  body.nova-board .bhead, body.nova-board .btools{z-index:25}
  #novaTopUtils{position:absolute;right:14px;top:9px;z-index:26;display:flex;gap:6px;
                pointer-events:auto !important}   /* 手写开着时墨迹层会吃掉点击，这里单独放行 */
  #novaTopUtils button{min-height:34px;padding:0 12px;border-radius:9px;font-size:13px;
             background:var(--chip-bg);color:var(--chip-ink);border:1px solid var(--chip-line);
             box-shadow:0 1px 2px rgba(0,0,0,.12);
             font-family:"Microsoft YaHei UI","Microsoft YaHei",sans-serif;cursor:pointer;white-space:nowrap}
  #novaTopUtils button:hover{background:var(--chip-hover)}
  /* 板书背景图：拖进来的课本截图 / 题图铺在黑板上，手写层在上面，可以直接写 */
  #novaBoardBg{position:absolute;inset:0;z-index:0;pointer-events:none;display:none;border-radius:12px;overflow:hidden}
  #novaBoardBg.on{display:block}
  #novaBgImg{position:absolute;left:50%;top:50%;max-width:none;max-height:none;
             transform:translate(-50%,-50%);transform-origin:50% 50%;will-change:transform;
             user-select:none;-webkit-user-drag:none}
  body.nova-board .board-card.drop{box-shadow:inset 0 0 0 3px #ffd279}
  /* 挪图模式：一根手指拖图，写字暂时让路 */
  body.imgmove #ink{pointer-events:none !important}
  body.imgmove #novaBoardBg{pointer-events:auto;cursor:grab}
  /* 一体机上手指拖图时不能让浏览器接管滑动手势，否则手指刚动一点就收到 pointercancel */
  body.imgmove #novaBoardBg, body.imgmove .board-card{touch-action:none}
  /* 一体机专用的大按钮条：拍照 / 粘贴 / 切换 / 缩放都靠它，不依赖键盘。
     z-index 压在批注层(20)之上，任何书写 / 批注状态下都点得到。 */
  #novaImgBar{position:absolute;right:14px;bottom:12px;z-index:25;pointer-events:auto !important;
             display:flex;align-items:center;gap:5px;flex-wrap:wrap;justify-content:flex-end;
             max-width:calc(100% - 28px);
             background:rgba(12,18,20,.88);border:1px solid rgba(238,243,238,.18);border-radius:12px;
             padding:6px 8px;font-family:"Microsoft YaHei UI","Microsoft YaHei",sans-serif}
  #novaImgBar .seg{display:flex;align-items:center;gap:3px}
  #novaImgBar button{min-width:42px;min-height:42px;padding:0 10px;border-radius:9px;
             border:1px solid rgba(238,243,238,.2);background:#26323a;color:#eef3ee;font-size:13.5px;
             cursor:pointer;font-family:inherit}
  #novaImgBar button.main{background:#2f7d5c;border-color:#2f7d5c}
  #novaImgBar button.on{background:#b45309;border-color:#b45309}
  #novaImgBar button:disabled{opacity:.45;cursor:default}
  /* 左下角页码水印：提醒老师现在是第几页（一屏 = 一页）；不吃点击，写字照常 */
  #novaPageMark{position:absolute;left:14px;bottom:12px;z-index:28;pointer-events:none !important;
             padding:4px 11px;border-radius:999px;background:rgba(12,18,20,.55);
             border:1px solid rgba(238,243,238,.14);color:#cbd6cf;font-size:12.5px;font-weight:600;
             letter-spacing:.6px;opacity:.8;
             font-family:"Microsoft YaHei UI","Microsoft YaHei",sans-serif}
  #novaImgBar b{min-width:44px;text-align:center;color:#dfe7ef;font-size:13px;font-weight:600}
  #novaImgBar.noimg .onlyimg{display:none}
  /* 手机拍照二维码：右下角、底部按钮条上方的一张小卡片——大屏上不挡内容，也不遮按钮 */
  #novaPhotoQr{position:fixed;right:14px;bottom:96px;z-index:80;display:none;width:214px;padding:10px 10px 8px;
    border-radius:14px;background:rgba(17,24,32,.95);border:1px solid rgba(255,255,255,.16);
    box-shadow:0 10px 30px rgba(0,0,0,.45);color:#e8eef6;text-align:center;
    font-family:"Microsoft YaHei UI","Microsoft YaHei",sans-serif}
  #novaPhotoQr.on{display:block}
  #novaPhotoQr .pq-t{font-size:12.5px;font-weight:700;margin:0 18px 8px 2px;letter-spacing:.4px}
  #novaPhotoQr .pq-img{display:block;width:168px;height:168px;margin:0 auto;border-radius:8px;background:#fff}
  #novaPhotoQr .pq-s{font-size:11.5px;color:#9fb0c6;line-height:1.5;margin-top:7px}
  #novaPhotoQr .pq-x{position:absolute;right:6px;top:4px;width:28px;height:28px;border:0;border-radius:50%;
    background:transparent;color:#aab6c6;font-size:20px;line-height:1;cursor:pointer}
  #novaPhotoQr .pq-x:active{background:rgba(255,255,255,.12)}
  /* 底部按钮条也能折叠：收起后只剩一个「图片」小胶囊 */
  #novaImgBar.folded > *{display:none !important}
  #novaImgBar.folded > #novaBarFold{display:inline-flex !important;align-items:center}
  /* 「轻点挪几行」设置面板：一体机上直接点数字，1–20 行 */
  #novaStepPop{position:absolute;right:10px;bottom:calc(100% + 10px);z-index:30;display:none;
             background:rgba(12,18,20,.97);border:1px solid rgba(238,243,238,.24);border-radius:12px;
             padding:10px 12px 12px;box-shadow:0 10px 24px rgba(0,0,0,.45);pointer-events:auto !important}
  #novaStepPop.on{display:block}
  #novaStepPop .sph{font-size:12.5px;color:#a9b7ae;margin:0 0 8px 2px}
  #novaStepPop .spg{display:grid;grid-template-columns:repeat(5,58px);gap:6px}
  #novaStepPop button{min-width:58px;min-height:46px;padding:0;border-radius:9px;
             border:1px solid rgba(238,243,238,.22);background:#26323a;color:#eef3ee;
             font-size:15px;font-weight:600;cursor:pointer;touch-action:manipulation}
  #novaStepPop button.on{background:#b45309;border-color:#b45309}
  #novaQEdit{position:fixed;inset:0;z-index:200;display:none;align-items:center;justify-content:center;
             background:rgba(6,10,12,.62);font-family:"Microsoft YaHei UI","Microsoft YaHei",sans-serif}
  #novaQEdit.on{display:flex}
  #novaQEdit .nqbox{width:min(680px,92vw);max-height:86vh;display:flex;flex-direction:column;gap:10px;
             background:#1b2329;border:1px solid rgba(238,243,238,.22);border-radius:12px;padding:16px 18px;color:#e8f0ea}
  #novaQEdit h4{margin:0;font-size:15px}
  #novaQEdit p{margin:0;font-size:12px;color:#9fb0a6;line-height:1.6}
  #novaQText{flex:1;min-height:230px;resize:vertical;border-radius:8px;border:1px solid rgba(238,243,238,.22);
             background:#0f1519;color:#eef3ee;padding:10px 12px;font-size:14.5px;line-height:1.65;
             font-family:"Microsoft YaHei UI","Microsoft YaHei",sans-serif}
  #novaQEdit .nqbtns{display:flex;justify-content:flex-end;gap:8px}
  #novaQEdit .nqbtns .nqsp{flex:1}
  #novaQEdit button{min-height:36px;padding:0 18px;border-radius:8px;border:1px solid rgba(238,243,238,.25);
             background:#263038;color:#eef3ee;font-size:14px;cursor:pointer}
  #novaQEdit button.main{background:#2f7d5c;border-color:#2f7d5c}
  #novaQEdit button:hover{filter:brightness(1.12)}
  #novaQStatus{margin:0;min-height:16px;font-size:12px;color:#8fd0af}
</style>
""";

    /// <summary>独立板书脚本：题目条默认展开；「＋题目」就地粘贴，题目存在本机，下次打开还在。</summary>
    private const string BlackboardScript = """
<script>
(function(){
  "use strict";
  document.body.classList.add("nova-board");
  var KEY = "nova.board.questions.v1";

  function load(){
    try {
      var a = JSON.parse(localStorage.getItem(KEY) || "[]");
      return Array.isArray(a) ? a.filter(function(x){ return typeof x === "string" && x.trim(); }) : [];
    } catch(e){ return []; }
  }
  function save(list){ try { localStorage.setItem(KEY, JSON.stringify(list)); } catch(e){} }

  // 题目交给页面内的板书内核去收（它和播放器里的板书是同一套题号 / 手写分块逻辑）
  function refresh(list){
    try {
      if (typeof window.__novaBoardSetQuestions === "function")
        window.__novaBoardSetQuestions(list);
    } catch(e){}
  }

  var wrap = document.createElement("div");
  wrap.id = "novaQEdit";
  wrap.innerHTML =
    '<div class="nqbox">' +
      '<h4>板书题目</h4>' +
      '<p>一道题一段，空行分隔；开写后每道题各有独立手写区。公式直接用 \\( \\) 写，$ 也会自动转。<br>' +
      '最快的方式：截图 / 复制题目图片后点「识别图片」，或在下面的框里按 Ctrl+V——大模型会把题目抄成带公式的文字。</p>' +
      '<textarea id="novaQText" placeholder="例如：\n如图，∠AOB = 90°，OC 平分 ∠AOB，求 ∠AOC 的度数。\n\n计算：(-3)^2 + |−2| − √9"></textarea>' +
      '<p id="novaQStatus"></p>' +
      '<div class="nqbtns">' +
      '<button type="button" id="novaQImg" title="识别剪贴板里的题目截图，自动填成带 LaTeX 公式的文字">识别图片</button>' +
      '<button type="button" id="novaQCloud" title="云端习题：取回最近 30 道保存过的题，可多选加到板书">云端习题</button>' +
      '<span class="nqsp"></span>' +
      '<button type="button" id="novaQClear">清空题目</button>' +
      '<button type="button" id="novaQCancel">取消</button>' +
      '<button type="button" class="main" id="novaQSave">保存</button></div>' +
    '</div>';
  document.body.appendChild(wrap);
  var box = document.getElementById("novaQText");

  function setQStatus(text){
    var el = document.getElementById("novaQStatus");
    if (el) el.textContent = text || "";
  }
  // 外壳识图完成后回填：追加在已有题目后面（不覆盖老师手工写的内容）
  function appendRecognized(text){
    var t = String(text || "").trim();
    if (!t) return;
    var cur = box.value.trim();
    box.value = cur ? (cur + "\n\n" + t) : t;
    box.focus();
    box.selectionStart = box.selectionEnd = box.value.length;
    setQStatus("识别完成，已追加到题目里：核对一下公式和题号，再点「保存」");
  }
  window.__novaBoardQStatus = function(text){ setQStatus(text); };
  window.__novaBoardQRecognized = function(text){
    if (wrap.classList.contains("on")) appendRecognized(text);
  };
  function postQImage(data){
    if (window.chrome && window.chrome.webview){
      try { window.chrome.webview.postMessage("nova-board-q-image:" + data); return; } catch(e){}
    }
    setQStatus("识图要在 Nova 里用：网页版没有接入大模型");
  }

  function openEditor(){
    box.value = load().join("\n\n");
    setQStatus("");
    wrap.classList.add("on");
    setTimeout(function(){ box.focus(); }, 30);
  }
  function closeEditor(){ wrap.classList.remove("on"); setQStatus(""); }
  function commit(list){
    save(list);
    refresh(list);
    closeEditor();
  }
  document.getElementById("novaQSave").onclick = function(){
    var prev = load();
    var list = box.value.split(/\n\s*\n/).map(function(s){ return s.trim(); }).filter(Boolean);
    if (!list.length){
      // 读不到题目就别关窗：多半是粘到了别处 / 没粘上，直接提示怎么填
      toastMsg("没有读到题目：一道题一段，中间空一行；写成内容后再点保存");
      setTimeout(function(){ box.focus(); }, 30);
      return;
    }
    commit(list);
    // 新加的题顺手存一份到云端习题（已有的不重复传），换电脑也能取回来
    var added = list.filter(function(x){ return prev.indexOf(x) < 0; });
    if (added.length){
      try {
        if (window.chrome && window.chrome.webview)
          window.chrome.webview.postMessage("nova-board-qs:" + JSON.stringify(added));
      } catch(e){}
    }
    toastMsg(list.length > 1
      ? "已加入 " + list.length + " 道题：题号条在工具行最左边（解1 / 同屏 / ‹ › / 多个 / 1 2）"
      : "已加入 1 道题：点「题目」可收起或展开上面的题干");
  };
  document.getElementById("novaQClear").onclick = function(){ commit([]); };
  document.getElementById("novaQCancel").onclick = closeEditor;
  wrap.addEventListener("click", function(e){ if (e.target === wrap) closeEditor(); });
  // 编辑器里 Ctrl+V：剪贴板是图片就交给大模型识别，不再当成「贴到黑板」的背景图
  wrap.addEventListener("paste", function(e){
    if (!wrap.classList.contains("on")) return;
    var items = e.clipboardData && e.clipboardData.items;
    if (!items) return;
    for (var k = 0; k < items.length; k++){
      if (items[k].type && items[k].type.indexOf("image/") === 0){
        var file = items[k].getAsFile();
        if (!file) return;
        e.preventDefault();
        e.stopPropagation();
        setQStatus("正在压缩截图并识别…（约 10–40 秒）");
        shrink(file, function(data){
          if (!data){ setQStatus("这张图读不出来，换一张试试"); return; }
          postQImage(data);
        });
        return;
      }
    }
  }, true);
  document.getElementById("novaQImg").onclick = function(){
    setQStatus("正在读取剪贴板…");
    if (window.chrome && window.chrome.webview){
      try { window.chrome.webview.postMessage("nova-board-q-image-paste"); return; } catch(e){}
    }
    if (navigator.clipboard && navigator.clipboard.read){
      navigator.clipboard.read().then(function(items){
        for (var i = 0; i < items.length; i++){
          var types = items[i].types || [];
          for (var k = 0; k < types.length; k++){
            if (types[k].indexOf("image/") === 0){
              (function(it, t){
                it.getType(t).then(function(blob){
                  shrink(new File([blob], "q.png", { type: t }), function(data){
                    if (data) postQImage(data); else setQStatus("这张图读不出来，换一张试试");
                  });
                });
              })(items[i], types[k]);
              return;
            }
          }
        }
        setQStatus("剪贴板里没有图片：先截图或复制题目图片");
      }).catch(function(){ setQStatus("剪贴板里没有图片：先截图或复制题目图片"); });
      return;
    }
    setQStatus("识图要在 Nova 里用：网页版没有接入大模型");
  };
  document.getElementById("novaQCloud").onclick = function(){
    shellCmd("nova-board-questions", "云端习题要在 Nova 里用");
  };
  box.addEventListener("keydown", function(e){
    if (e.key === "Escape"){ e.stopPropagation(); closeEditor(); }
    if (e.key === "Enter" && (e.ctrlKey || e.metaKey)){
      e.preventDefault();
      document.getElementById("novaQSave").click();
    }
  });
  // 云端习题窗口「加到板书」：追加到本机题目组，编辑器开着就同步更新文本框
  window.__novaBoardAddQuestions = function(list){
    try {
      var add = (list || []).map(function(x){ return String(x == null ? "" : x).trim(); })
        .filter(function(x){ return x.length > 0; });
      if (!add.length) return 0;
      var merged = load().concat(add);
      save(merged);
      refresh(merged);
      if (wrap.classList.contains("on")) box.value = merged.join("\n\n");
      toastMsg("已加上 " + add.length + " 道云端习题：点题号条切换");
      return add.length;
    } catch(e){ return -1; }
  };

  var add = document.createElement("button");
  add.className = "bsbtn";
  add.id = "novaAddQ";
  add.type = "button";
  add.textContent = "＋题目";
  add.title = "粘贴 / 修改板书题目（Ctrl+Enter 保存）";
  add.onclick = openEditor;
  var bar = document.querySelector(".bscript") || document.querySelector(".bhead") || document.body;
  bar.appendChild(add);

  // ── 背景图：教材截图 / 题图拖进来、Ctrl+V、点「粘贴图片」都能铺到黑板上 ──
  // 不做识别：图就是图，人看得懂，手写直接写在它上面（墨迹层在图片上面）。
  // 支持多张：‹ › 切换；＋ − 适屏 缩放；「挪图」时一根手指拖图，点回去继续写字。
  var IMG_KEY = "nova.board.images.v2";
  var OLD_KEY = "nova.board.bg.v1";
  var card = document.querySelector(".board-card");
  var bg = document.createElement("div");
  bg.id = "novaBoardBg";
  var bgImg = document.createElement("img");
  bgImg.id = "novaBgImg";
  bgImg.alt = "";
  bg.appendChild(bgImg);
  if (card) card.insertBefore(bg, card.firstChild);

  var imgs = [], views = [], idx = 0, fitScale = 1, zoom = 1, panFX = 0, panFY = 0;
  // 书写区上下滚动量（像素）：写长解答时把整页往上挪，手写跟着一起挪（见 paint / norm 里的 __novaBoardScrollY）
  var scrollY = 0, SCROLL_SCREENS = 8;
  // 轻点「上移 / 下移」一次挪几行：1–20，可在两个按钮中间那个「N 行」里点选，记在本机
  var stepLines = 6;
  var STEP_KEY = "nova.board.steplines.v1";
  var nav = null, clearBtn = null;

  function toastMsg(text){
    var el = document.getElementById("inkToast");
    if (!el) return;
    el.textContent = text;
    el.classList.add("show");
    clearTimeout(toastMsg.t);
    toastMsg.t = setTimeout(function(){ el.classList.remove("show"); }, 2200);
  }
  function penFit(light){
    try { if (window.__novaBoardFitPen) window.__novaBoardFitPen(!!light); } catch(e){}
  }
  function loadImgs(){
    try {
      var raw = localStorage.getItem(IMG_KEY);
      if (raw){
        var o = JSON.parse(raw);
        if (o && Array.isArray(o.list)){
          imgs = o.list.filter(function(x){ return typeof x === "string" && x; });
          views = Array.isArray(o.views) ? o.views : [];
          idx = Math.max(0, Math.min(imgs.length - 1, o.index || 0));
          scrollY = (typeof o.sy === "number" && isFinite(o.sy)) ? Math.max(0, o.sy) : 0;
          return;
        }
      }
      var old = localStorage.getItem(OLD_KEY);   // 上一版只存了一张，顺手迁过来
      if (old){ imgs = [old]; views = []; idx = 0; }
    } catch(e){}
  }
  function saveImgs(){
    try { localStorage.setItem(IMG_KEY, JSON.stringify({ list: imgs, index: idx, views: views, sy: scrollY })); }
    catch(e){ toastMsg("图太多本机存不下，本次仍可正常用"); }
  }
  // 每张图各记「缩放 + 挪到哪」：关掉再打开、分屏宽度变了都不跑位。
  // 手写是照着这张图写的，图一挪，题和笔迹就对不上了。
  function saveView(){
    if (!imgs.length) return;
    views[idx] = { z: zoom, x: panFX, y: panFY };
    saveImgs();
  }
  function restoreView(){
    var v = views[idx] || {};
    zoom = (typeof v.z === "number" && isFinite(v.z)) ? Math.max(0.5, Math.min(5, v.z)) : 1;
    panFX = (typeof v.x === "number" && isFinite(v.x)) ? v.x : 0;
    panFY = (typeof v.y === "number" && isFinite(v.y)) ? v.y : 0;
    computeFit();
    layout();
  }
  // 每张图一套独立手写：切 ‹ › 时手写跟着换，和这张题配套
  // （模板里的 syncQScope 会把这个后缀拼进手写作用域）
  window.__novaBoardImgScope = function(){
    return imgs.length ? ("@img" + idx) : "";
  };
  function syncImgScope(){
    try { if (window.__novaBoardSyncScope) window.__novaBoardSyncScope(); } catch(e){}
  }
  function boardSize(){
    return { w: Math.max(1, bg.clientWidth || 1), h: Math.max(1, bg.clientHeight || 1) };
  }
  function computeFit(){
    var s = boardSize();
    var iw = bgImg.naturalWidth || 0, ih = bgImg.naturalHeight || 0;
    if (!iw || !ih) return;
    fitScale = Math.min(s.w / iw, s.h / ih);
    /* 布局尺寸只在这里定一次（适屏大小）；缩放走 transform:scale——一体机上不重排、不重绘大图 */
    bgImg.style.width = (iw * fitScale) + "px";
    bgImg.style.height = (ih * fitScale) + "px";
  }
  function layout(){
    if (!bgImg.naturalWidth) return;
    var s = boardSize();
    /* 挪图按「黑板宽高的比例」记，换窗口大小 / 分屏宽度不会跑位；
       书写区往上滚动时题图跟着一起挪，像翻卷子一样。
       缩放用 transform:scale 合成，不改变布局宽度，双指缩放更跟手（一体机也不掉帧） */
    bgImg.style.transform =
      "translate(calc(-50% + " + (panFX * s.w) + "px), calc(-50% + " +
      (panFY * s.h - scrollY) + "px)) scale(" + zoom + ")";
  }
  /* 指针移动很密（手指每秒上百个事件）：缩放/拖动合并到每帧只改一次 transform */
  var layoutRaf = 0;
  function scheduleLayout(){
    if (layoutRaf) return;
    layoutRaf = requestAnimationFrame(function(){ layoutRaf = 0; layout(); });
  }
  function fitImage(){
    computeFit();
    zoom = 1;
    panFX = 0;
    /* 顶部居中：题图的顶端对齐黑板顶端，讲课时从题头看起，往下写也顺手 */
    var s = boardSize(), ih = (bgImg.naturalHeight || 0) * fitScale;
    panFY = (ih > 0 && s.h > 0) ? Math.max(-0.5, Math.min(0.5, (ih - s.h) / (2 * s.h))) : 0;
    saveView();
    scrollY = 0;          // 适屏 = 整张图都看得到，书写区同时回到顶部
    applyScroll();
    toastMsg("已整张铺满，靠上显示");
  }
  // ── 书写区上下滚动：写超长解答时把整页往上挪（手写跟着挪，可以一直往下写） ──
  function boardH(){ return Math.max(1, (card ? card.clientHeight : 0) || bg.clientHeight || 1); }
  function maxScroll(){ return boardH() * (SCROLL_SCREENS - 1); }
  function applyScroll(){
    scrollY = Math.max(0, Math.min(maxScroll(), Math.round(scrollY)));
    window.__novaBoardScrollY = scrollY;
    try { if (window.__inkRepaint) window.__inkRepaint(); } catch(e){}
    layout();
    saveImgs();
    syncScrollUI();
    syncPageMark();
  }
  // 左下角页码水印：一屏 = 一页，共 SCROLL_SCREENS 页
  function syncPageMark(){
    var el = document.getElementById("novaPageMark");
    if (!el) return;
    var h = boardH();
    var page = Math.max(1, Math.min(SCROLL_SCREENS, Math.round(scrollY / h) + 1));
    el.textContent = page + " / " + SCROLL_SCREENS;
    window.__novaBoardPage = page;   // 「同屏对比」打开时停在老师当前这一页
  }
  function syncScrollUI(){
    var up = document.getElementById("novaPageUp"), dn = document.getElementById("novaPageDown");
    if (!up || !dn) return;
    up.disabled = scrollY <= 0;
    dn.disabled = scrollY >= maxScroll() - 1;
    up.classList.toggle("on", scrollY > 0);
    dn.classList.toggle("on", scrollY > 0);
  }
  // 按像素滚动；返回是否真的动了（到顶 / 到底后返回 false，长按连滚据此停下）
  function scrollByPixels(px){
    var before = scrollY;
    scrollY = Math.max(0, Math.min(maxScroll(), scrollY + px));
    if (scrollY === before){ syncScrollUI(); return false; }
    applyScroll();
    return true;
  }
  // 轻点：挪 N 行（N 可在「N 行」里设，默认 6 行）；按住 0.4 秒：先挪一整屏，然后连续挪，松手即停。
  function linePx(){ return Math.max(42, Math.round(boardH() * 0.075)); }   // 一行 ≈ 黑板高 7.5%
  function scrollStepPx(){ return Math.max(42, stepLines * linePx()); }
  function scrollRepeatPx(){ return Math.max(3, stepLines) * linePx(); }
  function bindScrollBtn(id, dir){
    var btn = document.getElementById(id);
    if (!btn) return;
    var pressTimer = null, repeatTimer = null, longFired = false;
    function stopAll(){
      if (pressTimer){ clearTimeout(pressTimer); pressTimer = null; }
      if (repeatTimer){ clearInterval(repeatTimer); repeatTimer = null; }
    }
    btn.addEventListener("pointerdown", function(e){
      if (btn.disabled) return;
      e.preventDefault();
      longFired = false;
      try { btn.setPointerCapture(e.pointerId); } catch(err){}
      pressTimer = setTimeout(function(){
        pressTimer = null;
        longFired = true;
        scrollByPixels(dir * boardH());          // 长按先挪一整屏
        repeatTimer = setInterval(function(){
          if (!scrollByPixels(dir * scrollRepeatPx())) stopAll();
        }, 110);
      }, 420);
    });
    btn.addEventListener("pointerup", function(){
      var wasLong = longFired;
      stopAll();
      longFired = false;
      if (wasLong) return;
      scrollByPixels(dir * scrollStepPx());
      if (!hintShown()){
        try { localStorage.setItem("nova.board.scrollhint.v1", "1"); } catch(err){}
        toastMsg("轻点挪 " + stepLines + " 行（点「" + stepLines + " 行」可改）；按住不放连续挪，松手即停");
      }
    });
    btn.addEventListener("pointercancel", function(){
      stopAll();
      longFired = false;
    });
  }
  function hintShown(){
    try { return localStorage.getItem("nova.board.scrollhint.v1") === "1"; } catch(e){ return true; }
  }
  // ── 「N 行」设置：点开浮层直接点 1–20，一体机上手指也点得到 ──
  function loadStepLines(){
    try {
      var n = parseInt(localStorage.getItem(STEP_KEY) || "", 10);
      if (n >= 1 && n <= 20) stepLines = n;
    } catch(e){}
  }
  function syncStepUI(){
    var b = document.getElementById("novaStep");
    if (b){
      b.textContent = stepLines + " 行";
      b.title = "设置「上移 / 下移」轻点一次挪几行（现在是 " + stepLines + " 行，可选 1–20 行）";
    }
    var pop = document.getElementById("novaStepPop");
    if (pop) Array.prototype.forEach.call(pop.querySelectorAll("button"), function(x){
      x.classList.toggle("on", x.getAttribute("data-lines") === String(stepLines));
    });
  }
  function toggleStepPop(force){
    var pop = document.getElementById("novaStepPop");
    if (!pop) return;
    var on = (typeof force === "boolean") ? force : !pop.classList.contains("on");
    pop.classList.toggle("on", on);
    if (on) syncStepUI();
  }
  function buildStepPop(){
    var pop = document.getElementById("novaStepPop");
    if (!pop || pop.getAttribute("data-built")) return;
    pop.setAttribute("data-built", "1");
    var grid = pop.querySelector(".spg");
    for (var n = 1; n <= 20; n++){
      (function(num){
        var b = document.createElement("button");
        b.type = "button";
        b.textContent = String(num);
        b.setAttribute("data-lines", String(num));
        b.onclick = function(){
          stepLines = num;
          try { localStorage.setItem(STEP_KEY, String(num)); } catch(e){}
          syncStepUI();
          toggleStepPop(false);
          toastMsg("「上移 / 下移」轻点一次挪 " + num + " 行");
        };
        grid.appendChild(b);
      })(n);
    }
    syncStepUI();
  }
  function updateIdx(){
    var b = document.getElementById("novaIdx");
    if (b) b.textContent = imgs.length ? ((idx + 1) + "/" + imgs.length) : "0/0";
  }
  function showImg(){
    var data = imgs[idx] || "";
    updateIdx();
    if (!data){
      bg.classList.remove("on");
      bgImg.removeAttribute("src");
      if (clearBtn) clearBtn.classList.add("hide");
      if (nav) nav.classList.add("noimg");
      penFit(false);
      syncImgScope();
      return;
    }
    bgImg.onload = function(){ restoreView(); syncImgScope(); };
    bgImg.src = data;
    bg.classList.add("on");
    if (clearBtn) clearBtn.classList.remove("hide");
    if (nav) nav.classList.remove("noimg");
    penFit(true);
  }
  function addData(url, fromShell){
    if (!url) return -1;
    imgs.push(url);
    views.push({ z: 1, x: 0, y: 0 });
    idx = imgs.length - 1;
    saveImgs();
    showImg();
    // 手机拍照 / 云图 / 粘贴进来的讲评图：默认切红笔——白底图片上红笔最像老师批改，
    // 一眼能和印刷的黑色题目区分开。老师随时可以点色板改成别的颜色。
    if (fromShell){
      try { if (window.__novaBoardUsePen) window.__novaBoardUsePen("#c0392b"); } catch(e){}
    }
    // 本机新加的图（＋图片 / 拖进来 / 页内 Ctrl+V）顺手存一份到云端，换电脑也能取回来；
    // 外壳贴进来的图（拍照 / 粘贴 / 云图）由外壳自己负责，这里不重复传。
    if (!fromShell && /^data:image\//i.test(url)) cloudSave(url);
    toastMsg(imgs.length > 1 ? ("已加入第 " + imgs.length + " 张图，点 ‹ › 切换")
                             : "图片已铺到黑板，可直接在上面写");
    return idx;
  }
  function cloudSave(url){
    try {
      if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage("nova-board-img:" + url);
    } catch(e){}
  }
  function delImg(){
    if (!imgs.length) return;
    imgs.splice(idx, 1);
    views.splice(idx, 1);
    if (idx >= imgs.length) idx = Math.max(0, imgs.length - 1);
    saveImgs();
    showImg();
    toastMsg(imgs.length ? "已删掉这张图" : "已移除图片背景");
  }
  // 一次清空全部图片（手写不擦）：课堂上用得最多的是「这节课讲完了，换下一批」
  function clearImgs(){
    if (!imgs.length) return;
    var n = imgs.length;
    imgs = []; views = []; idx = 0;
    saveImgs();
    showImg();
    toastMsg("已清空 " + n + " 张图（云端还留着，可以在「云图」里取回）");
  }
  function stepImg(d){
    if (imgs.length < 2) return;
    idx = (idx + d + imgs.length) % imgs.length;
    saveImgs();
    showImg();
  }
  function zoomBy(k){
    if (!imgs.length) return;
    // 上限 5 倍：再大就只见几个像素，板书上反而不好挪
    zoom = Math.max(0.5, Math.min(5, zoom * k));
    layout();
    saveView();   // 调整完就记住，下次打开还是这个大小
  }
  // 图片先压到 1800px 宽再存：课本截图多是白底，压完通常几百 KB，本机放得下
  function shrink(file, cb){
    var url = URL.createObjectURL(file);
    var img = new Image();
    img.onload = function(){
      try {
        var maxW = 1800, w = img.naturalWidth || img.width, h = img.naturalHeight || img.height;
        if (w > maxW){ h = Math.round(h * maxW / w); w = maxW; }
        var cv = document.createElement("canvas");
        cv.width = w; cv.height = h;
        var g = cv.getContext("2d");
        g.fillStyle = "#ffffff"; g.fillRect(0, 0, w, h);
        g.drawImage(img, 0, 0, w, h);
        cb(cv.toDataURL("image/jpeg", 0.85));
      } catch(e){ cb(""); }
      URL.revokeObjectURL(url);
    };
    img.onerror = function(){ URL.revokeObjectURL(url); cb(""); };
    img.src = url;
  }
  function takeFile(file){
    if (!file || !/^image\//i.test(file.type || "")) return false;
    shrink(file, function(data){
      if (!data){ toastMsg("这张图读不出来，换一张试试"); return; }
      addData(data);
    });
    return true;
  }
  // 拖进来：整块黑板都是投放区，支持一次拖多张
  if (card){
    card.addEventListener("dragover", function(e){
      e.preventDefault();
      if (e.dataTransfer) e.dataTransfer.dropEffect = "copy";
      card.classList.add("drop");
    });
    card.addEventListener("dragleave", function(){ card.classList.remove("drop"); });
    card.addEventListener("drop", function(e){
      e.preventDefault();
      card.classList.remove("drop");
      var files = e.dataTransfer && e.dataTransfer.files;
      if (files && files.length){
        var n = 0;
        Array.prototype.forEach.call(files, function(f){ if (takeFile(f)) n++; });
        if (n) return;
      }
      var url = e.dataTransfer && e.dataTransfer.getData("text/uri-list");
      if (url && /^(https?:|data:image)/i.test(url)) addData(url);
    });
  }
  // Ctrl+V：剪贴板里有图片就直接加进来（一体机没键盘时用下面的「粘贴图片」）
  document.addEventListener("paste", function(e){
    var items = e.clipboardData && e.clipboardData.items;
    if (!items) return;
    for (var k = 0; k < items.length; k++){
      if (items[k].type && items[k].type.indexOf("image/") === 0){
        if (takeFile(items[k].getAsFile())) e.preventDefault();
        return;
      }
    }
  });
  // 一体机没有键盘：让外壳（WebView2）读剪贴板，读不到再退回浏览器剪贴板 API
  function pasteImage(){
    if (window.chrome && window.chrome.webview){
      try {
        window.chrome.webview.postMessage("nova-board-paste");
        toastMsg("正在从剪贴板取图…");
        return;
      } catch(e){}
    }
    if (navigator.clipboard && navigator.clipboard.read){
      navigator.clipboard.read().then(function(items){
        for (var i = 0; i < items.length; i++){
          var types = items[i].types || [];
          for (var k = 0; k < types.length; k++){
            if (types[k].indexOf("image/") === 0){
              (function(it, t){
                it.getType(t).then(function(blob){
                  takeFile(new File([blob], "paste.png", { type: t }));
                });
              })(items[i], types[k]);
              return;
            }
          }
        }
        toastMsg("剪贴板里没有图片，用＋图片选一张");
      }).catch(function(){ toastMsg("读不到剪贴板，用＋图片选一张"); });
      return;
    }
    toastMsg("读不到剪贴板，用＋图片选一张");
  }

  var pick = document.createElement("input");
  pick.type = "file"; pick.accept = "image/*"; pick.multiple = true; pick.style.display = "none";
  document.body.appendChild(pick);
  pick.addEventListener("change", function(){
    if (pick.files) Array.prototype.forEach.call(pick.files, function(f){ takeFile(f); });
    pick.value = "";
  });
  var imgBtn = document.createElement("button");
  imgBtn.className = "bsbtn"; imgBtn.type = "button"; imgBtn.textContent = "＋图片";
  imgBtn.title = "把题图 / 课本截图铺到黑板上（也可直接拖进来或点「粘贴图片」）";
  imgBtn.onclick = function(){ pick.click(); };
  bar.appendChild(imgBtn);
  clearBtn = null;   // 删图统一放到底部「删除」并二次确认，顶栏不再重复

  // 右上角常驻：亮暗切换 + 收起/展开上面两排工具（折叠后也能随时点回来）
  var topUtils = document.createElement("div");
  topUtils.id = "novaTopUtils";
  topUtils.innerHTML =
    '<button type="button" id="novaTheme" title="切换亮色 / 暗色（亮色=白板，暗色=黑板）">暗色</button>' +
    '<button type="button" id="novaTopFold" title="收起或展开上面的工具按钮">收起工具</button>';
  (card || document.body).appendChild(topUtils);
  var themeBtn = document.getElementById("novaTheme");
  function syncTheme(){
    themeBtn.textContent = document.body.classList.contains("theme-dark") ? "亮色" : "暗色";
  }
  themeBtn.onclick = function(){
    try { if (window.__novaBoardToggleTheme) window.__novaBoardToggleTheme(); } catch(e){}
    syncTheme();
    penFit(imgs.length > 0);   // 白板默认深笔、黑板默认白粉笔（有图时按图底深浅定）
  };
  syncTheme();
  var topFold = document.getElementById("novaTopFold");
  topFold.onclick = function(){
    var folded = document.body.classList.toggle("tools-folded");
    topFold.textContent = folded ? "工具" : "收起工具";
  };

  // 底部大按钮条：拍照 / 粘贴 / 分栏 / 截图 / 切换 / 缩放 / 挪图 / 删除，全部适合手指点
  nav = document.createElement("div");
  nav.id = "novaImgBar";
  nav.className = "noimg";
  nav.innerHTML =
    '<button type="button" id="novaPhone" title="用手机扫码拍照，拍完自动贴到黑板（不识别，直接当背景）">拍照</button>' +
    '<button type="button" id="novaPaste" class="main" title="把剪贴板里的图片贴到黑板（截图后直接点这里）">粘贴</button>' +
    '<button type="button" id="novaCloud" title="云端题图：取最近的拍照 / 截图（换电脑也在），可多选铺到黑板">云图</button>' +
    '<button type="button" id="novaLesson" title="回到正在播放的整堂课件（刚才那一页）">回课件</button>' +
    '<button type="button" id="novaPick" title="随机点名：打开课堂工具抽人，抽到的同学按顺序显示在解1～解4上；点名字可就地表扬 / 请假 / 换人">点名</button>' +
    '<button type="button" id="novaSplit" title="左右分栏：左边教材、右边板书（和 F10 一样）">分栏</button>' +
    '<button type="button" id="novaShot" title="框选截图（和 F1 一样），截完点「粘贴」就铺到黑板">截图</button>' +
    '<button type="button" id="novaPageUp" title="书写区上移：轻点挪几行（可设置），按住不放连续挪（松手即停）">↑ 上移</button>' +
    '<button type="button" id="novaStep" title="设置「上移 / 下移」轻点一次挪几行（1–20 行）">6 行</button>' +
    '<button type="button" id="novaPageDown" title="书写区下移：轻点挪几行（可设置），按住不放连续挪（松手即停）">↓ 下移</button>' +
    '<span class="seg onlyimg">' +
      '<button type="button" id="novaPrev" title="上一张">‹</button>' +
      '<b id="novaIdx">0/0</b>' +
      '<button type="button" id="novaNext" title="下一张">›</button>' +
    '</span>' +
    '<span class="seg onlyimg">' +
      '<button type="button" id="novaZoomOut" title="缩小">−</button>' +
      '<button type="button" id="novaFit" title="整张图铺满可见区域">适屏</button>' +
      '<button type="button" id="novaZoomIn" title="放大（最大 5 倍）">＋</button>' +
    '</span>' +
    '<button type="button" id="novaMove" class="onlyimg" title="打开后用一根手指拖动图片">挪图</button>' +
    '<button type="button" id="novaDel" class="onlyimg" title="删掉当前这张图（手写保留，需要点两次）">删除</button>' +
    '<button type="button" id="novaClear" class="onlyimg" title="清空全部图片（手写保留，需要点两次）">清空</button>' +
    '<button type="button" id="novaBarFold" title="收起 / 展开这条按钮">收起</button>';
  (card || document.body).appendChild(nav);
  // 左下角页码水印：提醒老师现在是第几页（一屏 = 一页）
  var pageMark = document.createElement("div");
  pageMark.id = "novaPageMark";
  pageMark.textContent = "1 / " + SCROLL_SCREENS;
  (card || document.body).appendChild(pageMark);
  // 「N 行」设置浮层：挂在按钮条里，弹出时贴在按钮条上方
  var stepPop = document.createElement("div");
  stepPop.id = "novaStepPop";
  stepPop.innerHTML = '<div class="sph">轻点一次挪几行？</div><div class="spg"></div>';
  nav.appendChild(stepPop);
  loadStepLines();
  buildStepPop();
  document.getElementById("novaStep").onclick = function(e){
    e.stopPropagation();
    toggleStepPop();
  };
  // 点浮层以外（包括黑板）就收起
  document.addEventListener("pointerdown", function(e){
    var pop = document.getElementById("novaStepPop");
    if (!pop || !pop.classList.contains("on")) return;
    if (pop.contains(e.target) || e.target === document.getElementById("novaStep")) return;
    toggleStepPop(false);
  }, true);
  document.getElementById("novaPaste").onclick = pasteImage;
  // 分栏 / 截图 / 点名是外壳能力（F10 分屏、F1 框选截图、课堂工具抽人），交给 BrowserTab 里的外壳处理
  function shellCmd(name, tip){
    if (window.chrome && window.chrome.webview){
      try { window.chrome.webview.postMessage(name); return; } catch(e){}
    }
    toastMsg(tip || "这个按钮要在 Nova 里用：网页本身没有分栏 / 系统截图 / 课堂工具");
  }
  document.getElementById("novaPick").onclick = function(){ shellCmd("nova-board-pick", "点名要在 Nova 里用：用浏览器打开时没有课堂工具"); };
  document.getElementById("novaCloud").onclick = function(){ shellCmd("nova-board-cloud", "云端题图要在 Nova 里用"); };
  document.getElementById("novaLesson").onclick = function(){ shellCmd("nova-board-lesson", "回课件要在 Nova 里用"); };
  document.getElementById("novaSplit").onclick = function(){ shellCmd("nova-board-split"); };
  document.getElementById("novaShot").onclick = function(){ shellCmd("nova-board-shot"); };
  bindScrollBtn("novaPageUp", -1);
  bindScrollBtn("novaPageDown", 1);
  // 「全屏」按用户预期走 Nova 自己的全屏（F11），不再只是把黑板单独放大
  var boardFullBtn = document.getElementById("fullBtn");
  if (boardFullBtn){
    boardFullBtn.title = "全屏 / 退出全屏（和 F11 一样）";
    boardFullBtn.onclick = function(){ shellCmd("nova-board-fullscreen", "全屏要在 Nova 里用（同 F11）"); };
  }
  // 点名：外壳把本轮名单推过来时，按钮上显示人数（人名会按 解1～解4 排到黑板上）
  (function(){
    var orig = window.__novaSetStudents;
    if (typeof orig !== "function") return;
    window.__novaSetStudents = function(list){
      var r = orig.apply(this, arguments);
      var b = document.getElementById("novaPick");
      if (b){
        var n = (list && list.length) || 0;
        b.textContent = n ? ("点名 " + n) : "点名";
      }
      return r;
    };
  })();
  document.getElementById("novaPrev").onclick = function(){ stepImg(-1); };
  document.getElementById("novaNext").onclick = function(){ stepImg(1); };
  document.getElementById("novaZoomOut").onclick = function(){ zoomBy(0.8); };
  document.getElementById("novaZoomIn").onclick = function(){ zoomBy(1.25); };
  document.getElementById("novaFit").onclick = fitImage;
  // 删除要点两次：一体机上误触代价太大
  var delBtn = document.getElementById("novaDel"), delArmed = 0;
  delBtn.onclick = function(){
    if (Date.now() > delArmed){
      delArmed = Date.now() + 3000;
      delBtn.textContent = "再点删除";
      delBtn.classList.add("on");
      toastMsg("再点一次就删掉这张图；手写不会被擦掉");
      return;
    }
    delArmed = 0;
    delBtn.textContent = "删除";
    delBtn.classList.remove("on");
    delImg();
  };
  var barFold = document.getElementById("novaBarFold");
  barFold.onclick = function(){
    var folded = nav.classList.toggle("folded");
    barFold.textContent = folded ? "图片" : "收起";
  };
  // 清空也要点两次：一体机上误触一次就把一节课的图全删了，代价太大
  var clrBtn = document.getElementById("novaClear"), clrArmed = 0;
  clrBtn.onclick = function(){
    if (!imgs.length){ toastMsg("现在没有图片"); return; }
    if (Date.now() > clrArmed){
      clrArmed = Date.now() + 3000;
      clrBtn.textContent = "再点清空";
      clrBtn.classList.add("on");
      toastMsg("再点一次就清空全部 " + imgs.length + " 张图；手写不会被擦掉");
      return;
    }
    clrArmed = 0;
    clrBtn.textContent = "清空";
    clrBtn.classList.remove("on");
    clearImgs();
  };
  document.getElementById("novaDel").onclick = delBtn.onclick;
  document.getElementById("novaPhone").onclick = function(){
    if (window.chrome && window.chrome.webview){
      try { window.chrome.webview.postMessage("nova-board-photo"); return; } catch(e){}
    }
    toastMsg("手机拍照要在 Nova 里用：这个按钮需要外壳配合");
  };
  var moveBtn = document.getElementById("novaMove");
  moveBtn.onclick = function(){
    if (!imgs.length){ toastMsg("先贴一张图再挪"); return; }
    var on = document.body.classList.toggle("imgmove");
    moveBtn.classList.toggle("on", on);
    if (!on && (drag || pinch)){
      // 拖到一半退出挪图：结束本次手势并记下位置，别把触点留到下次
      drag = null;
      pinch = null;
      saveView();
    }
    if (!on) touchPts = {};
    toastMsg(on ? "一根手指拖动挪图，两根手指缩放；点「挪图」回来写字" : "已回到写字");
  };

  // 挪图：图片层接指针，写字层临时让路。
  // 一根手指拖动 = 挪图；两根手指 = 手机式双指缩放（并跟着两指中点平移）。
  // 只有两根手指「几乎同时按下」才进入缩放；单指拖动过程中多出来的手指（掌缘/误触）
  // 一律忽略——否则单指挪图会被当成捏合，图片一边挪一边缩放。
  var drag = null;
  var pinch = null;
  var touchPts = {};          // pointerId → {x, y}
  var dragStart = 0;          // 当次单指按下的时间戳（毫秒）
  function ptList(){
    var list = [];
    for (var k in touchPts) list.push(touchPts[k]);
    return list;
  }
  /* 黑板几何量在手指按下时量一次并存起来：pointermove 里不再反复读 clientWidth / getBoundingClientRect，
     避免拖拽/缩放过程中触发强制同步布局（一体机上这是掉帧的大头） */
  function pinchInfo(a, b, geo){
    var mx = (a.x + b.x) / 2, my = (a.y + b.y) / 2;
    return {
      d: Math.max(1, Math.hypot(a.x - b.x, a.y - b.y)),
      mx: (mx - (geo.left + geo.width / 2)) / geo.sw,   // 两指中点相对黑板中心的比例
      my: (my - (geo.top + geo.height / 2)) / geo.sh
    };
  }
  function boardGeo(){
    var s = boardSize();
    var o = bg.getBoundingClientRect();
    return { left: o.left, top: o.top, width: o.width, height: o.height, sw: s.w, sh: s.h };
  }
  bg.addEventListener("pointerdown", function(e){
    if (!document.body.classList.contains("imgmove") || !imgs.length) return;
    // 双指缩放进行中：第三根手指（掌缘 / 误触）直接忽略
    if (pinch){ e.preventDefault(); return; }
    var list = ptList();
    // 有残留触点但既没在拖动也没在缩放（上一次抬起丢了）→ 清空，别让单指被当成双指
    if (!drag && list.length){ touchPts = {}; list = []; }
    var x = e.clientX, y = e.clientY;
    if (!list.length){
      touchPts[e.pointerId] = { x: x, y: y };
      try { bg.setPointerCapture(e.pointerId); } catch(err){}
      e.preventDefault();
      var geo = boardGeo();
      drag = { id: e.pointerId, x: x, y: y, fx: panFX, fy: panFY, w: geo.sw, h: geo.sh, moved: 0 };
      dragStart = Date.now();
      return;
    }
    // 已经有手指在屏上：只有刚开始（260ms 内、还没怎么移动）时按下的第二根手指才算双指缩放；
    // 单指拖动起来之后多出来的触点一律忽略，避免「单指挪图也在缩放」
    if (drag && drag.id !== e.pointerId && Date.now() - dragStart <= 260 && drag.moved < 10 && list.length === 1){
      touchPts[e.pointerId] = { x: x, y: y };
      try { bg.setPointerCapture(e.pointerId); } catch(err){}
      e.preventDefault();
      var ids = Object.keys(touchPts);
      var geo2 = boardGeo();
      var i = pinchInfo(touchPts[ids[0]], touchPts[ids[1]], geo2);
      pinch = {
        idA: Number(ids[0]), idB: Number(ids[1]),
        d0: i.d, z0: zoom, fx: panFX, fy: panFY, mx0: i.mx, my0: i.my,
        geo: geo2, engaged: false, smoothD: i.d, smoothMx: i.mx, smoothMy: i.my
      };
      drag = null;
      return;
    }
    e.preventDefault();   // 其余多出来的触点只吞掉事件，不参与拖动 / 缩放
  });
  bg.addEventListener("pointermove", function(e){
    var pt = touchPts[e.pointerId];
    if (!pt) return;
    pt.x = e.clientX; pt.y = e.clientY;
    if (pinch){
      if (e.pointerId !== pinch.idA && e.pointerId !== pinch.idB){ e.preventDefault(); return; }
      var a = touchPts[pinch.idA], b = touchPts[pinch.idB];
      if (!a || !b){ e.preventDefault(); return; }
      var i = pinchInfo(a, b, pinch.geo);
      // 起始死区：两指距离变化不足 10px 不缩放，过滤落指 / 轻动抖动
      if (!pinch.engaged){
        if (Math.abs(i.d - pinch.d0) < 10){ e.preventDefault(); return; }
        pinch.engaged = true;
        pinch.d0 = i.d; pinch.z0 = zoom;
        pinch.fx = panFX; pinch.fy = panFY;
        pinch.mx0 = i.mx; pinch.my0 = i.my;
        pinch.smoothD = i.d; pinch.smoothMx = i.mx; pinch.smoothMy = i.my;
        e.preventDefault();
        return;
      }
      // 低通平滑 + 参考底数曲线：手指动一点不会猛放 / 猛缩
      pinch.smoothD += (i.d - pinch.smoothD) * 0.25;
      pinch.smoothMx += (i.mx - pinch.smoothMx) * 0.25;
      pinch.smoothMy += (i.my - pinch.smoothMy) * 0.25;
      var floor = 120;
      var ratio = (pinch.smoothD + floor) / (pinch.d0 + floor);
      var z1 = Math.max(0.5, Math.min(5, pinch.z0 * Math.pow(ratio, 0.85)));
      z1 = Math.max(zoom * 0.94, Math.min(zoom * 1.06, z1));   // 单帧最多 ±6%，避免跳变
      var r = z1 / pinch.z0;
      zoom = z1;
      panFX = pinch.smoothMx - (pinch.mx0 - pinch.fx) * r;
      panFY = pinch.smoothMy - (pinch.my0 - pinch.fy) * r;
      scheduleLayout();
      e.preventDefault();
      return;
    }
    if (!drag || drag.id !== e.pointerId) return;
    var dx = e.clientX - drag.x, dy = e.clientY - drag.y;
    drag.moved = Math.max(drag.moved, Math.abs(dx) + Math.abs(dy));
    panFX = drag.fx + dx / drag.w;
    panFY = drag.fy + dy / drag.h;
    scheduleLayout();
    e.preventDefault();
  });
  function endDrag(e){
    if (!touchPts[e.pointerId]) return;
    delete touchPts[e.pointerId];
    try { bg.releasePointerCapture(e.pointerId); } catch(err){}
    if (pinch){
      if (e.pointerId === pinch.idA || e.pointerId === pinch.idB){
        pinch = null;
        saveView();   // 缩放 / 挪完立刻记住位置：下次打开、换分屏宽度都不跑位
        var restId = -1, rest = null;
        for (var k in touchPts){ restId = Number(k); rest = touchPts[k]; break; }
        if (rest){
          // 双指抬起一根后：剩下一根接着拖动，从当前位置起算，不跳一下
          var geo = boardGeo();
          drag = { id: restId, x: rest.x, y: rest.y, fx: panFX, fy: panFY, w: geo.sw, h: geo.sh, moved: 0 };
          dragStart = Date.now();
        }
      }
      return;
    }
    if (!drag || drag.id !== e.pointerId) return;
    drag = null;
    saveView();
  }
  // 挂在 window 捕获阶段：手指在按钮 / 别处抬起也能清掉触点，避免残留触点让下次单指变双指
  window.addEventListener("pointerup", endDrag, true);
  window.addEventListener("pointercancel", endDrag, true);
  // 窗口失焦 / 切走时清空手势状态，回来不会带着上一轮的触点
  window.addEventListener("blur", function(){ touchPts = {}; drag = null; pinch = null; });

  window.addEventListener("resize", function(){
    if (imgs.length) computeFit();
    applyScroll();
  });

  // 外壳贴进来的图（拍照 / 粘贴 / 云图）已经在云端有一份了：加进来时不再回传
  // 返回新图的下标：云图多选插入后要回到第一张，靠它定位
  window.__novaBoardAddImage = function(url){ return addData(url, true); };
  window.__novaBoardGotoImage = function(i){
    if (!imgs.length) return -1;
    idx = Math.max(0, Math.min(imgs.length - 1, i | 0));
    saveImgs();
    showImg();
    return idx;
  };
  window.__novaBoardToast = toastMsg;

  // ── 手机拍照二维码：右下角、底部按钮条上方的小卡片 ──
  // 收起只隐藏卡片，不停止接收：老师把码收起来后，手机照样能把照片传上来贴到黑板。
  var photoQr = null, photoQrImg = null, photoQrState = null;
  function photoQrPlace(){
    if (!photoQr) return;
    var barEl = document.getElementById("novaImgBar");
    var r = barEl ? barEl.getBoundingClientRect() : null;
    var bottom = r ? (window.innerHeight - r.top + 8) : 96;
    photoQr.style.bottom = Math.max(72, bottom) + "px";
    photoQr.style.right = r ? Math.max(12, window.innerWidth - r.right) + "px" : "14px";
  }
  window.__novaBoardPhotoOpen = function(dataUri, url, hint){
    if (!photoQr){
      photoQr = document.createElement("div");
      photoQr.id = "novaPhotoQr";
      photoQr.innerHTML =
        '<button type="button" class="pq-x" title="收起（不影响接收）">×</button>' +
        '<div class="pq-t">手机扫码 · 拍照到板书</div>' +
        '<img class="pq-img" alt="拍照二维码">' +
        '<div class="pq-s">等待拍照…</div>';
      document.body.appendChild(photoQr);
      photoQrImg = photoQr.querySelector(".pq-img");
      photoQrState = photoQr.querySelector(".pq-s");
      photoQr.querySelector(".pq-x").onclick = function(){ photoQr.classList.remove("on"); };
    }
    if (dataUri) photoQrImg.src = dataUri;
    if (hint) photoQr.title = hint;
    photoQr.classList.add("on");
    photoQrPlace();
  };
  window.__novaBoardPhotoStatus = function(n){
    if (!photoQrState) return;
    photoQrState.textContent = n > 0 ? ("已收到 " + n + " 张，已贴到黑板") : "等待拍照…";
  };
  window.__novaBoardPhotoClose = function(){ if (photoQr) photoQr.classList.remove("on"); };
  window.addEventListener("resize", photoQrPlace);

  // 同屏对比翻页后回到板书：直接定位到第 N 页（1～8）
  window.__novaBoardGoPage = function(page){
    var p = Math.max(1, Math.min(SCROLL_SCREENS, (page | 0) || 1));
    scrollY = (p - 1) * boardH();
    applyScroll();
    return p;
  };

  loadImgs();
  showImg();
  window.__novaBoardScrollY = scrollY;
  setTimeout(function(){ applyScroll(); }, 180);

  var list = load();
  if (list.length) refresh(list);
  setTimeout(function(){ refresh(load()); }, 160);

  // 板书默认开手写、粗笔（亮色黑笔 / 暗色白笔）
  try { if (window.__novaBoardDefaults) window.__novaBoardDefaults(); } catch(e){}
})();
</script>
""";


}
