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
#edRail .cyc .edCycEdit{border:0;background:transparent;color:#8fa8c4;cursor:pointer;padding:0 2px;font:inherit;line-height:1}
#edRail .cyc .edCycEdit:hover{color:#ffd279}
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
/* 框选矩形（从页面空白处拖出，选中范围内的任意元素） */
#edMarquee{position:fixed;display:none;z-index:99995;border:1.5px dashed #6aa9ff;
  background:rgba(106,169,255,.14);border-radius:4px;pointer-events:none}
body.ed-marqueeing,body.ed-marqueeing *{user-select:none !important}
/* 统一多选工具条（框选 / Ctrl 跨类型多选后出现） */
#edMultiBar{position:fixed;display:none;z-index:100000;align-items:center;gap:4px;padding:4px 6px;border-radius:10px;
  background:#11161d;box-shadow:0 8px 24px rgba(0,0,0,.45);border:1px solid #3d6ea8;
  font:12px/1.2 "Microsoft YaHei",system-ui,sans-serif}
#edMultiBar .mi{color:#9fc3ff;padding:0 4px;white-space:nowrap}
#edMultiBar button{border:0;border-radius:7px;padding:6px 9px;background:#22303f;color:#e8eef7;cursor:pointer;font:inherit}
#edMultiBar button:hover{background:#2d4053}
#edMultiBar button.danger{color:#ffb4ad}
#edCvMultiBar{position:fixed;display:none;z-index:100002;align-items:center;gap:4px;padding:4px 6px;border-radius:10px;
  background:#11161d;box-shadow:0 8px 24px rgba(0,0,0,.45);border:1px solid #3d6ea8;flex-wrap:wrap;max-width:88vw;
  font:12px/1.2 "Microsoft YaHei",system-ui,sans-serif}
#edCvMultiBar .mi{color:#9fc3ff;padding:0 4px;white-space:nowrap}
#edCvMultiBar button{border:0;border-radius:7px;padding:6px 8px;background:#22303f;color:#e8eef7;cursor:pointer;font:inherit}
#edCvMultiBar button:hover{background:#2d4053}
#edCvMultiBar button.danger{color:#ffb4ad}
#edCvProps{position:fixed;display:none;z-index:100002;right:12px;bottom:12px;width:204px;padding:8px 10px;border-radius:12px;
  background:#11161d;border:1px solid #3d6ea8;box-shadow:0 8px 24px rgba(0,0,0,.45);
  font:12px/1.3 "Microsoft YaHei",system-ui,sans-serif;color:#cfe0f3}
#edCvProps .cvt{font-weight:700;color:#9fc3ff;margin-bottom:5px;display:flex;justify-content:space-between;align-items:center}
#edCvProps .cvg{display:grid;grid-template-columns:auto 1fr auto 1fr;gap:4px 6px;align-items:center}
#edCvProps label{color:#8fa3b8}
#edCvProps input{width:100%;box-sizing:border-box;border:1px solid #2d4053;border-radius:6px;background:#0c1117;
  color:#e8eef7;padding:3px 5px;font:inherit}
#edCvProps .cvh{margin-top:5px;color:#7f93a8;font-size:11px}
#edCvProps button{border:0;border-radius:7px;padding:5px 8px;background:#22303f;color:#e8eef7;cursor:pointer;font:inherit}
#edCvProps button:hover{background:#2d4053}
body.ed-on #body.body-canvas [data-ckey].ed-sel{outline:2px solid #6aa9ff !important;outline-offset:3px}
/* 自由画布元素：选中态 + 缩放手柄 + 旋转手柄 + 对齐参考线 + 工具条 */
body.ed-on #body .free-item{pointer-events:auto;cursor:move;outline:1px dashed transparent;outline-offset:2px}
body.ed-on #body .free-item:hover{outline-color:#ffd279}
body.ed-on #body .free-item.ed-sel{outline:2px solid #6aa9ff !important;outline-offset:3px}
body.ed-on #body .free-item .free-txt[contenteditable="true"]{outline:1px dashed #ffd279}
body.ed-free-drag,body.ed-free-drag *{user-select:none !important}
#edFreeUI,#edCvUI{position:fixed;inset:0;pointer-events:none;z-index:100001;display:none}
body.ed-on #body.body-canvas [data-ckey]{cursor:move}
body.ed-on #body.body-canvas [data-ckey].canvas-locked{cursor:not-allowed}
body.ed-on #body.body-canvas [data-ckey] [contenteditable="true"]{cursor:text}
body.ed-on #body.body-canvas [data-ckey]:hover{outline:1px dashed #ffd279;outline-offset:2px}
.edFHandle{position:fixed;width:12px;height:12px;box-sizing:border-box;border-radius:3px;background:#fff;
  border:2px solid #2c7be5;pointer-events:auto;touch-action:none;box-shadow:0 1px 4px rgba(0,0,0,.35)}
.edFHandle[data-fh="nw"],.edFHandle[data-fh="se"]{cursor:nwse-resize}
.edFHandle[data-fh="ne"],.edFHandle[data-fh="sw"]{cursor:nesw-resize}
.edFHandle[data-fh="n"],.edFHandle[data-fh="s"]{cursor:ns-resize}
.edFHandle[data-fh="e"],.edFHandle[data-fh="w"]{cursor:ew-resize}
.edFHandle.rot{width:22px;height:22px;border-radius:50%;background:#ffd279;border-color:#8a6d24;cursor:grab;
  color:#3a2d0c;display:flex;align-items:center;justify-content:center;
  font:14px/1 "Microsoft YaHei",system-ui,sans-serif;box-shadow:0 2px 6px rgba(0,0,0,.45)}
.edFStem{position:fixed;width:2px;height:28px;background:#ffd279;opacity:.85;pointer-events:none;
  transform-origin:center center;box-shadow:0 0 4px rgba(255,210,121,.7)}
body.ed-on #body .free-item.free-locked{cursor:not-allowed}
body.ed-on #body .free-item.free-locked::after{content:"🔒";position:absolute;right:2px;top:2px;font-size:12px;line-height:1;
  pointer-events:none;filter:drop-shadow(0 1px 2px rgba(0,0,0,.65))}
#edGuides{position:fixed;inset:0;pointer-events:none;z-index:99996}
.edGuide{position:fixed;background:#ff5c8a;box-shadow:0 0 4px rgba(255,92,138,.85)}
.edGuide.v{width:1.5px}
.edGuide.h{height:1.5px}
#edFreeBar{position:fixed;display:none;align-items:center;gap:4px;padding:4px 6px;border-radius:10px;
  background:#11161d;box-shadow:0 8px 24px rgba(0,0,0,.45);border:1px solid #3d6ea8;z-index:100002;
  font:12px/1.2 "Microsoft YaHei",system-ui,sans-serif}
#edFreeBar .finfo{color:#9fc3ff;padding:0 4px;white-space:nowrap}
#edFreeBar button{border:0;border-radius:7px;padding:6px 9px;background:#22303f;color:#e8eef7;cursor:pointer;font:inherit}
#edFreeBar button:hover{background:#2d4053}
#edFreeBar button.danger{color:#ffb4ad}
/* 自由图片裁剪弹层 */
#edCropUI{position:fixed;inset:0;z-index:100050;display:none;align-items:center;justify-content:center;
  background:rgba(4,8,14,.72);font:13px/1.3 "Microsoft YaHei",system-ui,sans-serif}
#edCropUI .edCropCard{background:#11161d;border:1px solid #3d6ea8;border-radius:14px;padding:12px 14px 14px;
  box-shadow:0 18px 48px rgba(0,0,0,.6);max-width:94vw;max-height:94vh;display:flex;flex-direction:column;gap:10px}
#edCropUI .edCropHead{display:flex;align-items:center;gap:8px}
#edCropUI .edCropTitle{color:#e8eef7;font-weight:600;margin-right:4px;white-space:nowrap}
#edCropUI .edCropTip{color:#8fa8c4;font-size:12px;margin-right:auto;white-space:nowrap}
#edCropUI button{border:0;border-radius:7px;padding:6px 11px;background:#22303f;color:#e8eef7;cursor:pointer;font:inherit;white-space:nowrap}
#edCropUI button:hover{background:#2d4053}
#edCropUI button.primary{background:#2c7be5;color:#fff}
#edCropUI button.primary:hover{background:#3a88ec}
#edCropUI .edCropStage{position:relative;overflow:hidden;border-radius:8px;background:#0a0e14;align-self:center;
  user-select:none;touch-action:none;min-width:120px;min-height:80px}
#edCropUI .edCropStage img{position:absolute;inset:0;width:100%;height:100%;display:block;pointer-events:none;user-select:none}
#edCropUI .edCropRect{position:absolute;box-sizing:border-box;border:2px solid #6aa9ff;cursor:move;
  box-shadow:0 0 0 9999px rgba(0,0,0,.55);touch-action:none}
#edCropUI .edCH{position:absolute;width:14px;height:14px;box-sizing:border-box;border-radius:3px;background:#fff;
  border:2px solid #2c7be5;transform:translate(-50%,-50%);touch-action:none;box-shadow:0 1px 4px rgba(0,0,0,.4)}
#edCropUI .edCH[data-ch="nw"],#edCropUI .edCH[data-ch="se"]{cursor:nwse-resize}
#edCropUI .edCH[data-ch="ne"],#edCropUI .edCH[data-ch="sw"]{cursor:nesw-resize}
#edCropUI .edCH[data-ch="n"],#edCropUI .edCH[data-ch="s"]{cursor:ns-resize}
#edCropUI .edCH[data-ch="e"],#edCropUI .edCH[data-ch="w"]{cursor:ew-resize}
/* 教学环节管理弹层 */
#edCycleUI{position:fixed;inset:0;z-index:100049;display:none;align-items:center;justify-content:center;
  background:rgba(4,8,14,.66);font:13px/1.35 "Microsoft YaHei",system-ui,sans-serif}
#edCycleUI .edCycCard{width:min(760px,94vw);max-height:88vh;overflow:auto;background:#11161d;border:1px solid #3d6ea8;
  border-radius:14px;padding:14px 16px;box-shadow:0 18px 48px rgba(0,0,0,.6);display:flex;flex-direction:column;gap:10px}
#edCycleUI .edCycHead{display:flex;align-items:center;gap:8px}
#edCycleUI .edCycTitle{color:#e8eef7;font-weight:600;font-size:14px;white-space:nowrap}
#edCycleUI .edCycTip{color:#8fa8c4;font-size:12px;margin-right:auto}
#edCycleUI button{border:0;border-radius:7px;padding:7px 11px;background:#22303f;color:#e8eef7;cursor:pointer;font:inherit;white-space:nowrap}
#edCycleUI button:hover{background:#2d4053}
#edCycleUI button:disabled{opacity:.38;cursor:not-allowed}
#edCycleUI button.primary{background:#2c7be5;color:#fff}
#edCycleUI button.primary:hover{background:#3a88ec}
#edCycleUI button.danger{color:#ffb4ad}
#edCycleUI .edCycList{display:flex;flex-direction:column;gap:8px}
#edCycleUI .edCycRow{display:flex;align-items:center;gap:7px;padding:8px 10px;border-radius:10px;background:#18212c;
  border:1px solid #263649}
#edCycleUI .edCycRow b{color:#8fd8a8;font-size:12px;white-space:nowrap;min-width:44px}
#edCycleUI .edCycName{flex:1;min-width:120px;background:#0f141b;color:#e8eef7;border:1px solid #2c3d52;border-radius:7px;padding:6px 8px;font:inherit}
#edCycleUI .edCycMin{width:64px;background:#0f141b;color:#e8eef7;border:1px solid #2c3d52;border-radius:7px;padding:6px 8px;font:inherit}
#edCycleUI .edCycCnt{color:#8fa8c4;font-size:12px;white-space:nowrap;min-width:44px;text-align:right}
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
body.ed-on #body .cover.cover-canvas [data-cf],body.ed-on #body .cover.cover-canvas .cover-rule{cursor:move}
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
  var selKeys = [];        // 统一多选（框选 / Ctrl 跨类型点选）：元素 key 列表（b:0 / r:1 / f:0 / embed / x:table / p:task）
  var selPrimaryKey = null; // 多选时的主元素 key（工具条定位）
  var marquee = null;      // 正在框选：{ x0, y0, active }
  var marqueeSup = false;  // 刚框选完：吞掉紧随其后的 click
  var selFree = null;      // 选中的自由画布元素主下标（slide.free[i]）
  var selFreeSet = [];     // 多选自由图形时的下标集合（单选时就是 [selFree]）
  var freeDrag = null;     // 正在拖动 / 缩放 / 旋转自由元素：{ mode, idx, snap, orig, … }
  var freeSup = false;     // 刚拖完自由图形：吞掉紧随其后的 click
  var coverDrag = null;    // 封面自由排版：正在拖动封面某一行（brand / lesson / … / rule）
  var coverSup = false;    // 刚拖完封面行：吞掉紧随其后的 click
  var cvDrag = null;       // 自由画布：正在拖动 / 缩放 / 旋转任意 canvasPos 元素（正文块 / 图 / 整件 / 封面行）
  var cvSup = false;       // 刚拖完自由画布元素：吞掉紧随其后的 click
  var cvMulti = [];        // 自由画布多选：选中的 canvasPos 元素 key 列表
  var cvMultiPrimary = null; // 多选时的主元素 key（吸附 / 属性面板定位）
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
    if (fillMissingCanvasPositions()){ E.render(true); showAll(editOn); }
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
    if (fillMissingCanvasPositions()){ E.render(true); showAll(editOn); }
    markBlocks();
    paintRail();
    paintIns();
    layoutGrips();
    setTimeout(scheduleGrips, 600);
  }
  // 自由画布页新增内容（插入块 / 切换为自由画布后续加的元素）没有 canvasPos 时自动排一个位置，
  // 否则它既不会被绝对定位也选不中。返回 true 表示补了位置、需要重新渲染一次。
  function fillMissingCanvasPositions(){
    var p = cur(); if (!p || !isCanvasPage(p.s)) return false;
    var body = id("body"), pr = freePageRect(); if (!body || !pr) return false;
    var s = p.s, map = s.canvasPos || (s.canvasPos = {});
    var nodes = [];
    if (isCoverPage(s)){
      var cv = body.querySelector(".cover[data-cover]");
      if (cv) nodes = Array.prototype.slice.call(cv.querySelectorAll("[data-cf], .cover-rule"));
      else {
        var tEl = id("title");
        if (tEl) nodes.push(tEl);
        nodes = nodes.concat(Array.prototype.slice.call(body.children));
      }
    } else {
      nodes = Array.prototype.slice.call(body.children);
    }
    var added = false;
    nodes.forEach(function(el){
      if (!el || !el.classList) return;
      if (el.classList.contains("freelayer")) return;
      var key = canvasKeyEl(el); if (!key || map[key]) return;
      var r = el.getBoundingClientRect();
      var w = Math.max(2, Math.min(100, Math.round((r.width || 200) / pr.width * 10000) / 100 || 20));
      var h = Math.max(2, Math.min(100, Math.round((r.height || 80) / pr.height * 10000) / 100 || 10));
      var maxB = 0;
      Object.keys(map).forEach(function(k){
        var b = map[k]; if (!b || k === key) return;
        maxB = Math.max(maxB, (Number(b.y) || 0) + (Number(b.h) || 0));
      });
      var x = 8, y = Math.min(100 - h, maxB + 3);
      if (y >= 100 - h - 0.01){ x = Math.min(100 - w, 8 + (Object.keys(map).length % 3) * 4); y = Math.max(0, 100 - h - 8); }
      map[key] = { x: Math.round(x * 100) / 100, y: Math.round(y * 100) / 100, w: w, h: h, rot: 0, z: 0, locked: false };
      added = true;
    });
    return added;
  }
  // 画布页的 canvasPos 用下标键（b:N / r:N / f:N / 并排组 b:0+f:0）：
  // 插入 / 删除 / 就地复制正文块、揭示卡、插图时同步平移下标，否则后面的元素会错位到别的元素上。
  function cvRemapPart(part, prefix, startIdx, delta){
    if (part.indexOf(prefix) !== 0) return part;
    var n = parseInt(part.slice(prefix.length), 10);
    if (isNaN(n) || n < startIdx) return part;
    return prefix + (n + delta);
  }
  function cvRemapIdx(s, prefix, startIdx, delta){
    if (!s || String(s.layoutMode || "").toLowerCase() !== "canvas") return;
    var m = s.canvasPos; if (!m) return;
    var out = {};
    Object.keys(m).forEach(function(k){
      var nk = k.indexOf("+") >= 0
        ? k.split("+").map(function(p){ return cvRemapPart(p, prefix, startIdx, delta); }).join("+")
        : cvRemapPart(k, prefix, startIdx, delta);
      out[nk] = m[k];
    });
    s.canvasPos = out;
  }
  function cvDropKey(s, key){
    if (!s || !s.canvasPos || !key) return;
    delete s.canvasPos[key];
  }
  // 删除下标 idx 上的元素后：该元素自己的位置去掉，后面元素下标整体前移一位
  function cvRemapAfterDrop(s, prefix, idx){
    if (!s || String(s.layoutMode || "").toLowerCase() !== "canvas") return;
    if (s.canvasPos) delete s.canvasPos[prefix + idx];
    cvRemapIdx(s, prefix, idx + 1, -1);
  }
  // 在下标 idx 处新插入一个元素（原位复制 / 粘贴正文块等）前：idx 及之后的下标后移一位
  function cvRemapBeforeInsert(s, prefix, idx){
    if (!s || String(s.layoutMode || "").toLowerCase() !== "canvas") return;
    cvRemapIdx(s, prefix, idx, +1);
  }
  // 原位复制 / 粘贴：新元素沿用原元素的位置并略向右下错开，避免完全盖住
  function cvClonePos(s, fromKey, toKey, dx, dy){
    if (!s || !s.canvasPos || !fromKey || !toKey) return;
    var o = s.canvasPos[fromKey]; if (!o) return;
    var ox = dx == null ? 4 : dx, oy = dy == null ? 4 : dy;
    var w = Number(o.w) || 10, h = Number(o.h) || 10;
    s.canvasPos[toKey] = {
      x: Math.round(Math.max(0, Math.min(100 - w, (Number(o.x) || 0) + ox)) * 100) / 100,
      y: Math.round(Math.max(0, Math.min(100 - h, (Number(o.y) || 0) + oy)) * 100) / 100,
      w: w, h: h, rot: Number(o.rot) || 0, z: Number(o.z) || 0, locked: false
    };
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
        if (el.classList.contains("freelayer")) return;   // 自由画布叠层不算正文块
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
    var flow = window.__novaFlow;
    var items = (flow && flow.items) || [];
    items.forEach(function(it, idx){
      var el = it && it.el;
      if (!el || !el.getBoundingClientRect) return;
      var r = el.getBoundingClientRect();
      if (r.width < 6 && r.height < 6) return;
      if (r.bottom < 46 || r.top > window.innerHeight) return;
      var g = document.createElement("div");
      g.className = "edGrip";
      g.textContent = "⠿";
      g.title = "拖动调整显示顺序（任意元素可上下调换）";
      g.setAttribute("data-lkey", it.keys[0] || "");
      g.setAttribute("data-lidx", String(idx));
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
      (s.figures || []).forEach(function(f){ if (f) f.step = 0; });
      (s.free || []).forEach(function(fr){ if (fr) fr.step = 0; });
      if (s.embed) s.embed.step = 0;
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
    // 教材插图 / 外部教具也可单独设显示步号：手动设过（>0）的保留并计入总步数
    (s.figures || []).forEach(function(f){ if (f && (f.step | 0) > 0) maxEnd = Math.max(maxEnd, f.step | 0); });
    if (s.embed && (s.embed.step | 0) > 0) maxEnd = Math.max(maxEnd, s.embed.step | 0);
    (s.free || []).forEach(function(fr){ if (fr && (fr.step | 0) > 0) maxEnd = Math.max(maxEnd, fr.step | 0); });

    var next = maxEnd + 1;
    // 没设过步号的插图 / 外部教具默认第 1 步进页即显示（不额外占拍）
    (s.figures || []).forEach(function(f){ if (f && !((f.step | 0) > 0)) f.step = 1; });
    if (s.embed && !((s.embed.step | 0) > 0)) s.embed.step = 1;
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
      (s.figures || []).forEach(function(f){ if (f && (f.step | 0) > 0) floorE = Math.max(floorE, f.step | 0); });
      if (s.embed && (s.embed.step | 0) > 0) floorE = Math.max(floorE, s.embed.step | 0);
      (s.free || []).forEach(function(fr){ if (fr && (fr.step | 0) > 0) floorE = Math.max(floorE, fr.step | 0); });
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
    (s.figures || []).forEach(function(f){ if (f && (f.step | 0) > 0) end = Math.max(end, f.step | 0); });
    if (s.embed && (s.embed.step | 0) > 0) end = Math.max(end, s.embed.step | 0);
    (s.free || []).forEach(function(fr){ if (fr && (fr.step | 0) > 0) end = Math.max(end, fr.step | 0); });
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
        setVisualStyle(el, css.join(";"));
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
  // 工具条「# 步号」：不必去点角标，直接给选中的内容块 / 插图 / 外部教具 / 整件元素改步号
  function fakeStepBadge(rect){
    return { style: {
      display: "",
      left: Math.round(rect.left + 2) + "px",
      top: Math.round(Math.max(48, rect.top - 8) + 8) + "px"
    } };
  }
  function openObjStepEditor(badge, curStep, moveFn){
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
      if (apply && v > 0 && v !== curStep) moveFn(v);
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
  function openFigStepEditor(badge, i, curStep){
    openObjStepEditor(badge, curStep, function(v){ moveFigToStep(i, v); });
  }
  function openEmbedStepEditor(badge, curStep){
    openObjStepEditor(badge, curStep, function(v){ moveEmbedToStep(v); });
  }
  function openExtraStepFromBar(){
    var p = cur(); if (!p) return;
    if (selFig && selFig.el){
      var f = figureData(); if (!f) return;
      var nf = f.step | 0;
      openFigStepEditor(fakeStepBadge(selFig.el.getBoundingClientRect()), selFig.i, nf > 0 ? nf : 1);
      return;
    }
    if (selExtra && selExtra.el && selExtra.kind === "embed"){
      if (!p.s.embed) return;
      var ne = p.s.embed.step | 0;
      openEmbedStepEditor(fakeStepBadge(selExtra.el.getBoundingClientRect()), ne > 0 ? ne : 1);
      return;
    }
    if (selExtra && selExtra.el){
      var k = EXTRA_KEYS[selExtra.kind];
      if (!k) return;
      var n = p.s[k.step] | 0;
      openExtraStepEditor(fakeStepBadge(selExtra.el.getBoundingClientRect()), selExtra.kind, n > 0 ? n : 1);
      return;
    }
    if (selIdx.length === 1 && selPrimary != null){
      var b = (p.s.blocks || [])[selPrimary]; if (!b) return;
      var el = blockFirstEl(selPrimary); if (!el) return;
      var nb = b.step | 0;
      openStepEditor(fakeStepBadge(el.getBoundingClientRect()), selPrimary, nb > 0 ? nb : 1);
    }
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
      var isFig = !!(el.classList && el.classList.contains("fig"));
      var isEmb = !isFig && el.getAttribute && el.getAttribute("data-edx") === "embed";
      var isFree = !!(el.classList && el.classList.contains("free-item") && el.hasAttribute("data-free"));
      if (n > 0) items.push({
        el: el, n: n, rev: false, ex: isEmb ? "embed" : (el.getAttribute("data-edx") || ""),
        fig: isFig ? +el.getAttribute("data-fig") : -1, emb: isEmb,
        free: isFree ? +el.getAttribute("data-free") : -1
      });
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
      var figIdx = (it.fig == null) ? -1 : it.fig;
      var embSel = !!it.emb;
      var freeIdx = (it.free == null) ? -1 : it.free;
      // 有流程条的页：揭示固定排在流程之后，步号不可手改（顺序用 ↑/↓），避免插进流水线中间
      var flowPage = !!((page && page.s && (page.s.steps || []).length));
      var editable = freeIdx >= 0 ? true : (figIdx >= 0 ? true : (embSel ? true : (animBi >= 0 ? true : (exKind ? true : (it.rev ? (revRidx >= 0 && !flowPage) : (!!hb && it.n === (hb.step | 0)))))));
      var b = document.createElement("div");
      b.className = "edStep" + (it.rev ? " rev" : "") + (animBi >= 0 ? " anim" : "") + (editable ? " ed" : "");
      b.textContent = animBi >= 0 ? "▶" + it.n : String(it.n);
      b.title = animBi >= 0
        ? "动画 · 第 " + it.n + " 步播放（点一下改动画步）"
        : (freeIdx >= 0
            ? "自由图形 · 第 " + it.n + " 步（点一下改显示步号）"
            : (figIdx >= 0
                ? "插图 · 第 " + it.n + " 步（点一下改显示步号）"
                : (embSel
                    ? "外部教具 · 第 " + it.n + " 步（点一下改显示步号）"
                    : (editable
                        ? "第 " + it.n + " 步（点一下改步号，调整显示顺序）"
                        : (it.rev
                            ? (flowPage ? "揭示 · 第 " + it.n + " 步（排在流程之后；用工具条 ↑/↓ 调顺序）" : "揭示 · 第 " + it.n + " 步")
                            : "内容 · 第 " + it.n + " 步")))));
      b.style.left = Math.round(Math.max(200, r.left + 2)) + "px";
      b.style.top = Math.round(Math.max(48, r.top - 8)) + "px";
      b.onclick = function(ev){
        ev.preventDefault(); ev.stopPropagation();
        if (freeIdx >= 0){ openFreeStepEditor(freeIdx); return; }
        if (figIdx >= 0){ openFigStepEditor(b, figIdx, it.n); return; }
        if (embSel){ openEmbedStepEditor(b, it.n); return; }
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
  // ── 统一多选：元素 key（与 s.layout / __novaFlow 同一套）与 DOM 互查 ──
  function flowItemOfKey(key){
    var its = (window.__novaFlow && window.__novaFlow.items) || [];
    for (var i = 0; i < its.length; i++){
      if ((its[i].keys || []).indexOf(key) >= 0) return its[i];
    }
    return null;
  }
  function elOfFlowKey(key){
    if (!key) return null;
    if (key.indexOf("b:") === 0) return blockFirstEl(+key.slice(2));
    if (key.indexOf("r:") === 0) return document.querySelector('#body .rev-item[data-ridx="' + key.slice(2) + '"]');
    if (key.indexOf("f:") === 0) return document.querySelector('#body figure.fig[data-fig="' + key.slice(2) + '"]');
    if (key === "embed") return document.querySelector('#body [data-edx="embed"]');
    if (key.indexOf("x:") === 0) return document.querySelector('#body [data-edx="' + key.slice(2) + '"]');
    if (key.indexOf("p:") === 0) return document.querySelector('#body [data-edt="' + key.slice(2) + '"]');
    return null;
  }
  function keyOfFlowTarget(t){
    if (!t || !t.closest) return "";
    var fg = t.closest("figure.fig[data-fig]");
    if (fg) return "f:" + fg.getAttribute("data-fig");
    var ex = t.closest("[data-edx]");
    if (ex && ex.getAttribute("data-edx")){
      var k = ex.getAttribute("data-edx");
      return k === "embed" ? "embed" : ("x:" + k);
    }
    var b = t.closest("[data-edb]");
    if (b) return "b:" + b.getAttribute("data-edb");
    var rev = t.closest(".rev-item[data-ridx]");
    if (rev && rev.closest(".revbox")) return "r:" + rev.getAttribute("data-ridx");
    var pe = t.closest("[data-edt]");
    if (pe) return "p:" + pe.getAttribute("data-edt");
    return "";
  }
  function canonFlowKey(key){
    var it = flowItemOfKey(key);
    if (it && it.keys && it.keys.length) return it.keys[0];
    return key;
  }
  // 当前页所有可框选的元素（按渲染排版顺序：正文块 / 插图 / 教具 / 整件 / 揭示卡，再加伪元素）
  function selectableFlowItems(){
    var out = [], seen = {};
    var its = (window.__novaFlow && window.__novaFlow.items) || [];
    its.forEach(function(it){
      var ks = it.keys || [];
      if (!ks.length || !it.el) return;
      if (seen[ks[0]]) return;
      seen[ks[0]] = 1;
      out.push({ key: ks[0], keys: ks.slice(), el: it.el });
    });
    Array.prototype.forEach.call(document.querySelectorAll('#body [data-edt]'), function(el){
      var k = "p:" + el.getAttribute("data-edt");
      if (seen[k]) return;
      seen[k] = 1;
      out.push({ key: k, keys: [k], el: el });
    });
    return out;
  }
  function selectByKeyAlone(key){
    var el = elOfFlowKey(key);
    if (!el) return;
    if (key.indexOf("b:") === 0) selectBlock(+key.slice(2), el, {});
    else if (key.indexOf("r:") === 0) selectReveal(+key.slice(2), el, {});
    else if (key.indexOf("f:") === 0) selectFig(+key.slice(2), el, {});
    else if (key === "embed") selectExtra("embed", el, {});
    else if (key.indexOf("x:") === 0) selectExtra(key.slice(2), el, {});
    else if (key.indexOf("p:") === 0) selectPseudo(key.slice(2), el, {});
  }
  // 当前选择（旧的单类型多选 / 单选）统一换成 key 列表
  function selectionKeysNow(){
    if (selKeys.length) return selKeys.slice();
    var out = [];
    selIdx.forEach(function(bi){ out.push("b:" + bi); });
    selRevs.forEach(function(ri){ out.push("r:" + ri); });
    if (selFig) out.push("f:" + selFig.i);
    if (selExtra && selExtra.kind) out.push(selExtra.kind === "embed" ? "embed" : ("x:" + selExtra.kind));
    if (selPseudo && selPseudo.kind) out.push("p:" + selPseudo.kind);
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
    if (selKeys.length){
      selKeys.forEach(function(k){
        if (k.indexOf("b:") === 0){
          Array.prototype.forEach.call(document.querySelectorAll('[data-edb="' + k.slice(2) + '"]'), function(el){
            el.classList.add("ed-sel");
          });
        }
        var el = elOfFlowKey(k);
        if (el) el.classList.add("ed-sel");
        var it = flowItemOfKey(k);
        if (it && it.el) it.el.classList.add("ed-sel");
      });
    }
    cvMulti.forEach(function(k){
      var cve = cvElOfKey(k);
      if (cve) cve.classList.add("ed-sel");
    });
    freeSelIndices().forEach(function(fi){
      var fElSel = document.querySelector('#body .free-item[data-free="' + fi + '"]');
      if (fElSel) fElSel.classList.add('ed-sel');
    });
    try { layoutCanvasUI(); } catch(e){}
  }
  function clearSel(){
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selPseudo = null; selExtra = null; selFig = null; selCover = null;
    selKeys = []; selPrimaryKey = null;
    selFree = null; selFreeSet = [];
    cvMulti = []; cvMultiPrimary = null;
    paintSel();
    var bar = id("edBlockBar"); if (bar) bar.style.display = "none";
    var mb = id("edMultiBar"); if (mb) mb.style.display = "none";
    var cmb = id("edCvMultiBar"); if (cmb) cmb.style.display = "none";
    var cpp = id("edCvProps"); if (cpp) cpp.style.display = "none";
    var fb = id("edFreeBar"); if (fb) fb.style.display = "none";
    var fu = id("edFreeUI"); if (fu) fu.style.display = "none";
    var cu = id("edCvUI"); if (cu) cu.style.display = "none";
    clearGuides();
  }
  // 统一设置多选：只剩 1 个时回到它自己的单元素选中（工具条按钮最全）
  function setKeySelection(keys, primaryKey, opts){
    opts = opts || {};
    var uniq = [];
    keys.forEach(function(k){ if (k && uniq.indexOf(k) < 0) uniq.push(k); });
    if (uniq.length === 1 && !opts.force){
      selKeys = []; selPrimaryKey = null;
      selectByKeyAlone(uniq[0]);
      return;
    }
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selPseudo = null; selExtra = null; selFig = null; selCover = null;
    selFree = null;
    selKeys = uniq;
    selPrimaryKey = primaryKey || uniq[0] || null;
    paintSel();
    if (!opts.silent) layoutBlockBar();
    if (uniq.length) status("已选中 " + uniq.length + " 个元素：可整组 ↑↓ 调序 / 复制 / 删除（Esc 取消）");
  }
  // 选中「学生做」条 / 讲解提示（不是正文块的文字，但同样可改、可删）
  function selectPseudo(kind, el, ev){
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selExtra = null; selFig = null; selCover = null;
    selKeys = []; selPrimaryKey = null; selFree = null;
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
    selKeys = []; selPrimaryKey = null; selFree = null;
    selExtra = { kind: kind, el: el };
    paintSel();
    layoutBlockBar();
    if (kind === "embed")
      status("已选中外部教具：↑↓ 上下移动位置 · 点角标或工具条「# 步号」设第几步显示 · Delete 删除");
    else if (kind === "movevisual")
      status("已选中移项搬家图：双击「原方程 / 移项后 / 定义 / 依据」改字 · 点角标改步号 · Delete 删除");
    else
      status("已选中" + (EXTRA_NAME[kind] || "") + "：双击改字 · A−A＋ 调字号 · Delete 删除 · 点角标改步号");
  }
  // 选中页级插图：改图注 / 大小（占正文宽度）/ 位置（左右上下）/ 换图 / 删除
  function selectFig(i, el, ev){
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selPseudo = null; selExtra = null; selCover = null;
    selKeys = []; selPrimaryKey = null; selFree = null;
    selFig = { i: i, el: el };
    paintSel();
    layoutBlockBar();
    status("已选中插图：✎ 改图注 · ↑↓ 上下移动位置 · A−A＋ 调大小 · 位置 / 换图 · 点角标或「# 步号」设何时显示 · Delete 删除");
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
    selKeys = []; selPrimaryKey = null; selFree = null;
    selCover = { field: field, el: el };
    paintSel();
    layoutBlockBar();
    var cn = { brand: "品牌", edition: "教材版本", chapter: "章节", no: "节号", lesson: "课题",
               period: "课时", org: "单位", wm: "水印", rule: "分割线" };
    var cvP = cur();
    var cvCanvas = cvP && isCoverPage(cvP.s) && String(cvP.s.layoutMode || "").toLowerCase() === "canvas";
    if (field === "rule"){
      status("已选中封面分割线：自由排版下直接拖动移动位置");
      return;
    }
    status("已选中封面「" + (cn[field] || field) + "」：A−A＋ 调字号 · 双击改字" +
           (cvCanvas ? " · 直接拖动移动位置" : " · 点顶栏「封面自由排版」可自由拖动各行") +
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
    selKeys = []; selPrimaryKey = null; selFree = null;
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
    selKeys = []; selPrimaryKey = null; selFree = null;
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
    var pSel = cur();
    var bSel = pSel && (pSel.s.blocks || [])[bi];
    status(selIdx.length > 1
      ? "已选中 " + selIdx.length + " 块：可统一改字号 / 字体 / 参考层 / 删除"
      : (String((bSel && bSel.type) || "").toLowerCase() === "cols"
          ? "已选中分栏容器：双击栏内文字修改 · 右上角 🖼 加图 / 🎨 换色 / ✕ 删栏 · 工具条 ＋ 栏可加栏"
          : "已选中第 " + (bi + 1) + " 块：双击改字 · ↑↓ 调序 · Delete 删除"));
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
                  "edSelToneA","edSelToneB","edSelFigLay","edSelFigSrc","edSelStpLay","edSelColAdd",
                  "edCvRotL","edCvRotR","edCvRot0","edCvZUp","edCvZDown","edCvCenterH","edCvCenterV","edCvLock"];
  function showBarBtns(list){
    BAR_BTNS.forEach(function(x){
      var btn = id(x);
      if (btn) btn.style.display = list.indexOf(x) >= 0 ? "" : "none";
    });
    try { updateCvBarBtns(); } catch(e){}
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
  // 多选工具条：跟随选中元素的整体包围框
  function layoutMultiBar(){
    var mb = id("edMultiBar");
    if (!mb) return;
    if (!editOn || !selKeys.length){ mb.style.display = "none"; return; }
    var info = id("edMultiInfo");
    if (info) info.textContent = "已选 " + selKeys.length + " 项";
    var minL = 1e9, minT = 1e9, maxR = -1e9, maxB = -1e9;
    selKeys.forEach(function(k){
      var el = elOfFlowKey(k);
      if (!el || !el.getBoundingClientRect) return;
      var r = el.getBoundingClientRect();
      if (r.width < 1 && r.height < 1) return;
      if (r.left < minL) minL = r.left; if (r.top < minT) minT = r.top;
      if (r.right > maxR) maxR = r.right; if (r.bottom > maxB) maxB = r.bottom;
    });
    if (minL > maxR){ mb.style.display = "none"; return; }
    mb.style.display = "flex";
    var w = mb.offsetWidth || 420;
    var top = minT - 46;
    if (top < 50) top = maxB + 8;
    mb.style.left = Math.round(Math.max(206, Math.min(minL, window.innerWidth - w - 12))) + "px";
    mb.style.top = Math.round(top) + "px";
  }
  function layoutBlockBar(){
    var bar = id("edBlockBar");
    if (!bar) return;
    if (selFree != null){
      bar.style.display = "none";
      var mbF = id("edMultiBar"); if (mbF) mbF.style.display = "none";
      layoutFreeBar();
      return;
    }
    if (!editOn){ bar.style.display = "none"; return; }
    var fb0 = id("edFreeBar"); if (fb0) fb0.style.display = "none";
    var fu0 = id("edFreeUI"); if (fu0) fu0.style.display = "none";
    clearGuides();
    // 统一多选：优先显示多选工具条
    if (selKeys.length){
      bar.style.display = "none";
      layoutMultiBar();
      return;
    }
    var mb0 = id("edMultiBar"); if (mb0) mb0.style.display = "none";
    // 封面某一行：编辑 / 字号（封面文字大小以前改不了，现在每行可单独 A−A＋）
    if (selCover && selCover.el){
      if (selCover.field === "rule"){
        if (isCanvasPage(cur().s)){ showBarBtns([]); placeBar(selCover.el.getBoundingClientRect()); }
        else bar.style.display = "none";
        return;
      }
      showBarBtns(["edSelEdit","edSelMinus","edSelPlus"]);
      var fsC = id("edSelFs");
      if (fsC) fsC.textContent = Math.round(coverScaleOf(selCover.field) * 100) + "%";
      var edC = id("edSelEdit");
      if (edC){ edC.disabled = selCover.field === "brand"; edC.textContent = "✎ 编辑"; }
      ["edSelMinus","edSelPlus"].forEach(function(x){ var b = id(x); if (b) b.disabled = false; });
      placeBar(selCover.el.getBoundingClientRect());
      return;
    }
    // 外部教具（包间）：同样可单独设显示步号 / 上下移动 / 删除
    if (selExtra && selExtra.el && selExtra.kind === "embed"){
      var pEm = cur(), emD = pEm && pEm.s.embed;
      showBarBtns(["edSelUp","edSelDown","edSelStep","edSelDel"]);
      var stBtnE = id("edSelStep");
      if (stBtnE) stBtnE.textContent = "# 步号 " + Math.max(1, (emD && emD.step | 0) || 1);
      placeBar(selExtra.el.getBoundingClientRect());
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
      listE.push("edSelUp", "edSelDown", "edSelStep", "edSelDel");
      var BAR_OF = { itemAdd: "edSelItemAdd", itemDel: "edSelItemDel", layout: "edSelStpLay",
                     toneA: "edSelToneA", toneB: "edSelToneB" };
      (mE.bar || []).forEach(function(b){ if (BAR_OF[b]) listE.push(BAR_OF[b]); });
      showBarBtns(listE);
      var stBtnX = id("edSelStep");
      if (stBtnX) stBtnX.textContent = "# 步号 " + Math.max(1, (sE && kE.step && (sE[kE.step] | 0)) || 1);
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
    // 页级插图：图注 / 大小 / 位置 / 换图 / 显示步号 / 删除
    if (selFig && selFig.el){
      var pgF = cur(), fgF = pgF && (pgF.s.figures || [])[selFig.i];
      var fsF = id("edSelFs");
      if (fsF) fsF.textContent = Math.round((Number(fgF && fgF.width) || 0.3) * 100) + "%";
      showBarBtns(["edSelEdit","edSelCopy","edSelMinus","edSelPlus","edSelStep","edSelFigLay","edSelFigSrc","edSelUp","edSelDown","edSelDel"]);
      var edBtnF = id("edSelEdit"); if (edBtnF){ edBtnF.disabled = false; edBtnF.textContent = "✎ 图注"; }
      var cpBtnF = id("edSelCopy"); if (cpBtnF) cpBtnF.disabled = false;
      var stBtnF = id("edSelStep");
      if (stBtnF) stBtnF.textContent = "# 步号 " + Math.max(1, (fgF && fgF.step | 0) || 1);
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
      var isCvPseu = String(selPseudo.kind || "").indexOf("cv:") === 0;
      showBarBtns(isCvPseu ? (selPseudo.kind === "cv:title" ? ["edSelEdit"] : []) : ["edSelEdit","edSelDel"]);
      ["edSelEdit","edSelDel"].forEach(function(x){
        var btn = id(x); if (btn) btn.disabled = false;
      });
      var edBtnP = id("edSelEdit"); if (edBtnP) edBtnP.textContent = isCvPseu ? "✎ 编辑标题" : "✎ 编辑";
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
      if (upB) upB.disabled = selRevs.length > 1;
      if (dnB) dnB.disabled = selRevs.length > 1;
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
    var isColsB = !multi && String((b && b.type) || "").toLowerCase() === "cols";
    var barList;
    if (isColsB){
      // 分栏容器：上下调序 / 复制 / 整容器缩放 / 加一栏 / 步号 / 删除（文字用双击就地改）
      barList = ["edSelUp","edSelDown","edSelCopy","edSelDup","edSelMinus","edSelPlus","edSelColAdd","edSelStep","edSelDel"];
    } else {
      barList = ["edSelUp","edSelDown","edSelCopy","edSelDup","edSelEdit","edSelMinus","edSelPlus","edSelFont","edSelColor"];
      if (cvList.length) barList.splice(2, 0, "edSelConvert");
      if (!multi) barList.push("edSelStep");
      barList.push("edSelDel");
    }
    showBarBtns(barList);
    if (!multi){
      var stBtnB = id("edSelStep");
      if (stBtnB) stBtnB.textContent = "# 步号 " + Math.max(1, (b && b.step | 0) || 1);
    }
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
  // 自由画布元素的定位 / 尺寸 / 旋转 / 层级写在内联 style 上：改字号 / 字体 / 颜色时不能整串覆盖 style，
  // 否则元素会掉回默认流式排版（位置跑到页顶 / 变成默认长条）。这里只替换视觉属性，保留画布样式。
  var CV_KEEP_PROPS = ["position","left","top","width","height","margin","boxSizing","transform","zIndex"];
  function setVisualStyle(el, css){
    if (!el || !el.style) return;
    var keep = {};
    CV_KEEP_PROPS.forEach(function(p){ keep[p] = el.style[p]; });
    if (css) el.setAttribute("style", css); else el.removeAttribute("style");
    CV_KEEP_PROPS.forEach(function(p){ if (keep[p]) el.style[p] = keep[p]; });
  }
  function applyBlockVisual(bi, b){
    var el = blockFirstEl(bi);
    if (!el) return;
    setVisualStyle(el, blkStyleCss(b));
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
  // ── 任意元素上下调换顺序（统一走 s.layout 键表，步号保持不变） ──
  function selectedFlowKey(){
    if (selFig) return "f:" + selFig.i;
    if (selExtra && selExtra.kind) return selExtra.kind === "embed" ? "embed" : ("x:" + selExtra.kind);
    if (selRevs.length === 1) return "r:" + selRevs[0];
    if (selIdx.length === 1 && selPrimary != null) return "b:" + selPrimary;
    return "";
  }
  function selectedFlowKind(){
    if (selFig) return "fig";
    if (selExtra && selExtra.kind) return "extra:" + selExtra.kind;
    if (selRevs.length === 1) return "rev";
    if (selIdx.length === 1) return "block";
    return "";
  }
  function reselectAfterFlow(kind, id){
    if (kind === "fig"){ reselectFig(id); return; }
    if (kind === "rev"){
      selRevs = [id]; selRevPrimary = id;
      paintSel(); layoutBlockBar(); return;
    }
    if (kind === "block"){
      selIdx = [id]; selPrimary = id;
      paintSel(); layoutBlockBar(); return;
    }
    if (kind && kind.indexOf("extra:") === 0){
      var k = kind.slice(6);
      var el = document.querySelector('#body [data-edx="' + k + '"]');
      if (el) selectExtra(k, el, {});
    }
  }
  function moveFlowByKey(dir){
    var p = cur(); if (!p) return;
    var kind = selectedFlowKind();
    var key = selectedFlowKey();
    if (!key) return;
    var flow = window.__novaFlow;
    if (!flow || !flow.groups || !flow.groups.length){ status("当前页没有可移动的元素"); return; }
    var groups = flow.groups.map(function(g){ return g.slice(); });
    var gi = -1;
    for (var a = 0; a < groups.length && gi < 0; a++){
      if (groups[a].indexOf(key) >= 0) gi = a;
    }
    if (gi < 0){ status("没有找到这个元素的位置，请重新点选后再试"); return; }
    var to = gi + dir;
    if (to < 0 || to >= groups.length){
      status(dir < 0 ? "已经在最上面" : "已经在最下面");
      return;
    }
    finishEdit(); pushUndo();
    var tmp = groups[gi]; groups[gi] = groups[to]; groups[to] = tmp;
    var flat = [];
    groups.forEach(function(g){ g.forEach(function(k){ flat.push(k); }); });
    p.s.layout = flat;
    var selId = selFig ? selFig.i : (selRevs.length === 1 ? selRevs[0] : (selIdx.length === 1 ? selPrimary : null));
    clearSel();
    relayout(E.pageIndex());
    reselectAfterFlow(kind, selId);
    status("已" + (dir < 0 ? "上移" : "下移") + "（现在排第 " + (to + 1) + " 位，步号不变）");
  }
  function moveSelected(dir){
    var p = cur(); if (!p) return;
    if (selKeys.length){ moveKeysBy(dir); return; }
    if (selFig){
      var f0 = (p.s.figures || [])[selFig.i];
      if (f0){
        var lf = String(f0.layout || "right").toLowerCase();
        if (lf === "right" || lf === "left"){
          var fi = selFig.i;
          finishEdit(); pushUndo();
          f0.layout = "bottom";
          clearSel();
          relayout(E.pageIndex());
          reselectFig(fi);
        }
      }
      moveFlowByKey(dir);
      return;
    }
    if (selRevs.length > 1 || selIdx.length > 1){
      status("多选时不支持上下移动：选中一个元素再移动");
      return;
    }
    if (!selRevs.length && !selExtra && !selIdx.length){
      status("先选中要移动的元素");
      return;
    }
    moveFlowByKey(dir);
  }
  // ── 统一多选：整组上移 / 下移（选中的连续段各移一格，保持段内顺序与步号） ──
  function moveKeysBy(dir){
    var p = cur(); if (!p) return;
    if (!selKeys.length) return;
    var flow = window.__novaFlow;
    if (!flow || !flow.groups || !flow.groups.length){ status("当前页没有可移动的元素"); return; }
    var kset = {};
    selKeys.forEach(function(k){ kset[k] = 1; });
    var groups = flow.groups.map(function(g){ return g.slice(); });
    var sel = groups.map(function(g){ return g.some(function(k){ return !!kset[k]; }); });
    var changed = false;
    if (dir < 0){
      var i = 0;
      while (i < groups.length){
        if (!sel[i]){ i++; continue; }
        var s = i;
        while (i < groups.length && sel[i]) i++;
        var e = i - 1;
        if (s > 0){
          var saved = groups[s - 1];
          for (var j = s - 1; j < e; j++) groups[j] = groups[j + 1];
          groups[e] = saved;
          sel[s - 1] = true; sel[e] = false;
          changed = true;
        }
      }
    } else {
      var i2 = groups.length - 1;
      while (i2 >= 0){
        if (!sel[i2]){ i2--; continue; }
        var e2 = i2;
        while (i2 >= 0 && sel[i2]) i2--;
        var s2 = i2 + 1;
        if (e2 < groups.length - 1){
          var saved2 = groups[e2 + 1];
          for (var j2 = e2 + 1; j2 > s2; j2--) groups[j2] = groups[j2 - 1];
          groups[s2] = saved2;
          sel[s2] = false; sel[e2 + 1] = true;
          changed = true;
        }
      }
    }
    if (!changed){ status(dir < 0 ? "选中的元素已经到最上面了" : "选中的元素已经到最下面了"); return; }
    finishEdit(); pushUndo();
    var flat = [];
    groups.forEach(function(g){ g.forEach(function(k){ flat.push(k); }); });
    p.s.layout = flat;
    var keepKeys = selKeys.slice(), pk = selPrimaryKey;
    relayout(E.pageIndex());
    setKeySelection(keepKeys, pk, { silent: true });
    layoutBlockBar();
    status("已整组" + (dir < 0 ? "上移" : "下移") + "（共 " + keepKeys.length + " 个元素，步号不变）");
  }
  function duplicateSelected(){
    if (cvMulti.length > 1){
      var fks = cvFlowKeys(cvMulti);
      if (!fks.length){ status("选中的元素不支持就地复制"); return; }
      duplicateKeySelection(fks);
      return;
    }
    if (selFree != null){ freeDuplicate(); return; }
    if (selKeys.length){ duplicateKeySelection(selKeys.slice()); return; }
    if (selIdx.length !== 1){ status("多选时不支持复制"); return; }
    var p = cur(); if (!p || selPrimary == null) return;
    var blocks = p.s.blocks || [];
    if (!blocks[selPrimary]) return;
    finishEdit();
    pushUndo();
    cvRemapBeforeInsert(p.s, "b:", selPrimary + 1);
    blocks.splice(selPrimary + 1, 0, JSON.parse(JSON.stringify(blocks[selPrimary])));
    cvClonePos(p.s, "b:" + selPrimary, "b:" + (selPrimary + 1));
    clearSel();
    relayout(E.pageIndex());
    status("已复制这一块");
  }
  // 多选「就地复制」：正文块 / 揭示卡 / 插图各自在原位后面克隆一份（步号归零后顺延）
  function duplicateKeySelection(keys){
    var p = cur(); if (!p) return;
    var bs = [], rs = [], fs = [], ok = true;
    keys.forEach(function(k){
      if (k.indexOf("b:") === 0) bs.push(+k.slice(2));
      else if (k.indexOf("r:") === 0) rs.push(+k.slice(2));
      else if (k.indexOf("f:") === 0) fs.push(+k.slice(2));
      else ok = false;
    });
    if (!ok){ status("就地复制只支持正文块 / 揭示卡 / 插图（其它元素请用「复制」再粘贴）"); return; }
    finishEdit(); pushUndo();
    var newKeys = [];
    var blocks = p.s.blocks || [];
    bs.slice().sort(function(a, b){ return b - a; }).forEach(function(bi){
      if (!blocks[bi]) return;
      var c = JSON.parse(JSON.stringify(blocks[bi]));
      c.step = 0;
      cvRemapBeforeInsert(p.s, "b:", bi + 1);
      blocks.splice(bi + 1, 0, c);
      cvClonePos(p.s, "b:" + bi, "b:" + (bi + 1));
      newKeys = newKeys.map(function(k){
        return (k.indexOf("b:") === 0 && +k.slice(2) >= bi + 1) ? ("b:" + (+k.slice(2) + 1)) : k;
      });
      newKeys.push("b:" + (bi + 1));
    });
    var revs = p.s.reveal || [];
    rs.slice().sort(function(a, b){ return b - a; }).forEach(function(ri){
      if (!revs[ri]) return;
      var c2 = JSON.parse(JSON.stringify(revs[ri]));
      c2.step = 0;
      cvRemapBeforeInsert(p.s, "r:", ri + 1);
      revs.splice(ri + 1, 0, c2);
      cvClonePos(p.s, "r:" + ri, "r:" + (ri + 1));
      newKeys = newKeys.map(function(k){
        return (k.indexOf("r:") === 0 && +k.slice(2) >= ri + 1) ? ("r:" + (+k.slice(2) + 1)) : k;
      });
      newKeys.push("r:" + (ri + 1));
    });
    var figs = p.s.figures || [];
    fs.slice().sort(function(a, b){ return b - a; }).forEach(function(fi){
      if (!figs[fi]) return;
      var c3 = JSON.parse(JSON.stringify(figs[fi]));
      c3.step = 0;
      cvRemapBeforeInsert(p.s, "f:", fi + 1);
      figs.splice(fi + 1, 0, c3);
      cvClonePos(p.s, "f:" + fi, "f:" + (fi + 1));
      newKeys = newKeys.map(function(k){
        return (k.indexOf("f:") === 0 && +k.slice(2) >= fi + 1) ? ("f:" + (+k.slice(2) + 1)) : k;
      });
      newKeys.push("f:" + (fi + 1));
    });
    if (!newKeys.length){ status("选中的元素没有可复制的数据"); return; }
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    if (isCanvasPage(p.s)) setCvMulti(newKeys, newKeys[0]);
    else setKeySelection(newKeys, newKeys[0]);
    status("已就地复制 " + newKeys.length + " 个元素（步号已顺延）");
  }
  // ── 跨页复制 / 粘贴：块 / 整件元素 / 揭示卡 / 插图 / 整页都能进剪贴板，翻到任意页粘贴 ──
  function setClip(c){ clip = c; updatePasteBtn(); }
  function copySelected(){
    if (cvMulti.length > 1){ cvMultiCopy(); return; }
    if (selFree != null){ copyFreeToClip(); return; }
    if (selKeys.length){ copyKeysToClip(); return; }
    if (selExtra && selExtra.kind){ copyExtraToClip(selExtra.kind); return; }
    if (selFig){ copyFigureToClip(); return; }
    if (selRevs.length){ copyRevealToClip(); return; }
    if (selIdx.length){ copyBlocksToClip(); return; }
    status("先选中要复制的内容（块 / 整件元素 / 揭示卡 / 插图）");
  }
  // 多选复制：把不同种类的选中元素一起装进剪贴板（组合剪贴板），任意页可粘贴
  function copyKeysToClip(keys0){
    var p = cur(); if (!p) return;
    var keys = (keys0 && keys0.length) ? keys0 : selKeys;
    var combo = { type: "combo", blocks: [], reveals: [], figures: [], extras: [], pseudos: [] };
    keys.forEach(function(k){
      if (k.indexOf("b:") === 0){
        var b = (p.s.blocks || [])[+k.slice(2)];
        if (b) combo.blocks.push(JSON.parse(JSON.stringify(b)));
      } else if (k.indexOf("r:") === 0){
        var r = (p.s.reveal || [])[+k.slice(2)];
        if (r) combo.reveals.push(JSON.parse(JSON.stringify(r)));
      } else if (k.indexOf("f:") === 0){
        var f = (p.s.figures || [])[+k.slice(2)];
        if (f) combo.figures.push(JSON.parse(JSON.stringify(f)));
      } else if (k.indexOf("p:") === 0){
        combo.pseudos.push({ kind: k.slice(2), text: p.s.do || "" });
      } else {
        var exk = k === "embed" ? "embed" : k.slice(2);
        if (exk === "embed"){
          if (p.s.embed) combo.extras.push({ kind: "embed", data: JSON.parse(JSON.stringify(p.s.embed)) });
        } else {
          var m = EX_META[exk];
          if (m && p.s[m.data] != null) combo.extras.push({ kind: exk, data: JSON.parse(JSON.stringify(p.s[m.data])) });
        }
      }
    });
    var n = combo.blocks.length + combo.reveals.length + combo.figures.length + combo.extras.length + combo.pseudos.length;
    if (!n){ status("选中的元素没有可复制的内容"); return; }
    setClip(combo);
    status("已复制 " + n + " 个元素，翻到任意页点「粘贴」");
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
    else if (clip.type === "free" || clip.type === "freeMulti") pasteFree(p);
    else if (clip.type === "combo") pasteCombo(p);
    else if (clip.type === "extra") pasteExtra(p);
    else if (clip.type === "reveal") pasteReveal(p, where || "end");
    else if (clip.type === "figure") pasteFigure(p);
    else pasteBlocks(p, where || "after");
  }
  // 组合剪贴板粘贴：块 / 揭示卡 / 插图追加到本页末尾，整件元素与原逻辑一样替换本页的
  function pasteCombo(p){
    var keys = [];
    var blocks = p.s.blocks || (p.s.blocks = []);
    var baseB = blocks.length;
    (clip.blocks || []).forEach(function(b, i){
      var c = JSON.parse(JSON.stringify(b));
      c.step = 0;
      blocks.push(c);
      keys.push("b:" + (baseB + i));
    });
    var revs = p.s.reveal || (p.s.reveal = []);
    var baseR = revs.length;
    (clip.reveals || []).forEach(function(r, i){
      var c2 = JSON.parse(JSON.stringify(r));
      c2.step = 0;
      revs.push(c2);
      keys.push("r:" + (baseR + i));
    });
    var figs = p.s.figures || (p.s.figures = []);
    var baseF = figs.length;
    (clip.figures || []).forEach(function(f, i){
      var c3 = JSON.parse(JSON.stringify(f));
      c3.step = 0;
      figs.push(c3);
      keys.push("f:" + (baseF + i));
    });
    (clip.extras || []).forEach(function(ex){
      if (ex.kind === "embed"){
        p.s.embed = JSON.parse(JSON.stringify(ex.data));
        if (p.s.embed) p.s.embed.step = 0;
        keys.push("embed");
        return;
      }
      var k = EXTRA_KEYS[ex.kind];
      if (!k) return;
      p.s[k.list] = JSON.parse(JSON.stringify(ex.data));
      if (k.step) p.s[k.step] = 0;
      keys.push("x:" + ex.kind);
    });
    (clip.pseudos || []).forEach(function(ps){
      if (ps.kind === "task"){
        p.s.do = ps.text || "";
        keys.push("p:task");
      }
    });
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    if (keys.length){
      setKeySelection(keys, keys[0]);
      status("已粘贴 " + keys.length + " 个元素（可整组 ↑↓ / 拖动调整）");
      var el = elOfFlowKey(keys[0]);
      if (el) try { el.scrollIntoView({ block: "center" }); } catch(e){}
    } else {
      status("剪贴板里没有可粘贴到这个页面的内容");
    }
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
    cvRemapBeforeInsert(p.s, "b:", at);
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
    cvRemapBeforeInsert(p.s, "r:", at);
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
    var figClone = JSON.parse(JSON.stringify(clip.data));
    figClone.step = 0;
    figs.push(figClone);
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
    (s.figures || []).forEach(function(f){ if (f) f.step = 0; });
    if (s.embed) s.embed.step = 0;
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
      for (var i2 = picked.length - 1; i2 >= 0; i2--){
        cvRemapAfterDrop(s, "r:", picked[i2]);
        (s.reveal || []).splice(picked[i2], 1);
      }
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
      var oldBp = s.canvasPos && s.canvasPos["b:" + bi] ? JSON.parse(JSON.stringify(s.canvasPos["b:" + bi])) : null;
      (s.reveal || (s.reveal = [])).push({ content: content, step: 0 });
      cvRemapAfterDrop(s, "b:", bi);
      blocks.splice(bi, 1);
      if (oldBp && String(s.layoutMode || "").toLowerCase() === "canvas")
        s.canvasPos["r:" + ((s.reveal || []).length - 1)] = oldBp;
      renumberSlide(s); clearSel(); relayout(E.pageIndex());
      status("已转成揭示卡（排在正文之后，按拍揭示）");
      return;
    }
    if (to === "items"){
      var its = (b.items || []).slice();
      if (!its.length && b.text) its = String(b.text).split(/\r?\n/).filter(function(x){ return x.trim(); });
      if (!its.length){ status("这一块没有条目内容"); return; }
      s.items = (s.items || []).concat(its);
      var oldIp = s.canvasPos && s.canvasPos["b:" + bi] ? JSON.parse(JSON.stringify(s.canvasPos["b:" + bi])) : null;
      cvRemapAfterDrop(s, "b:", bi);
      blocks.splice(bi, 1);
      if (oldIp && String(s.layoutMode || "").toLowerCase() === "canvas") s.canvasPos["x:items"] = oldIp;
      renumberSlide(s); clearSel(); relayout(E.pageIndex());
      status("已转成并列条目（可逐条编辑）");
      return;
    }
    if (to === "footer"){
      var txt = blockPlain(b);
      if (!txt){ status("这一块没有文字"); return; }
      s.footer = txt; s.footerStep = 0;
      var oldFp = s.canvasPos && s.canvasPos["b:" + bi] ? JSON.parse(JSON.stringify(s.canvasPos["b:" + bi])) : null;
      cvRemapAfterDrop(s, "b:", bi);
      blocks.splice(bi, 1);
      if (oldFp && String(s.layoutMode || "").toLowerCase() === "canvas") s.canvasPos["x:footer"] = oldFp;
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
      else if (clip.type === "free") label = "粘贴自由图形";
      else if (clip.type === "freeMulti") label = "粘贴 " + ((clip.items || []).length) + " 个图形";
      else if (clip.type === "combo"){
        var cn = (clip.blocks || []).length + (clip.reveals || []).length + (clip.figures || []).length + (clip.extras || []).length + (clip.pseudos || []).length;
        label = "粘贴 " + cn + " 个元素";
      }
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
    ["文字段落", "text"], ["要点框", "box"], ["例题", "problem"], ["分栏容器", "cols"],
    ["矩形", "free:rect"], ["圆角矩形", "free:round"], ["椭圆", "free:ellipse"],
    ["直线", "free:line"], ["箭头", "free:arrow"], ["文本框", "free:text"], ["自由图片", "free:image"],
    ["图片", "image"], ["视频", "video"], ["音频", "audio"], ["几何图", "geo"], ["外部教具", "embed"], ["揭示卡", "reveal"]
  ];
  EXTRA_META.forEach(function(e){
    if (String(e.insert || "").length) INSERT_KINDS.push([e.name + "（" + e.key + "）", e.key]);
  });
  function insertBlock(kind){
    var p = cur(); if (!p) return;
    // 自由图形 / 文本框（自由画布元素）
    if (String(kind).indexOf("free:") === 0){ freeInsertKind(String(kind).slice(5)); return; }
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
    // 分栏容器：默认两栏（一蓝一绿），双击栏内文字修改，右上角 🖼 加图 / 🎨 换色 / ✕ 删栏
    if (kind === "cols"){
      blocks.push({ type: "cols", step: 0, columns: [
        { title: "左栏标题", text: "在这里输入左栏内容", tone: "blue", img: "", caption: "" },
        { title: "右栏标题", text: "在这里输入右栏内容", tone: "green", img: "", caption: "" }
      ] });
      renumberSlide(p.s);
      var idxC = blocks.length - 1;
      relayout(E.pageIndex());
      selectBlock(idxC, blockFirstEl(idxC), {});
      var elC = blockFirstEl(idxC);
      if (elC) try { elC.scrollIntoView({ block: "center" }); } catch(e){}
      status("已插入分栏容器：双击栏内文字修改 · 右上角 🖼 加图 / 🎨 换色 / ＋ 栏加一栏");
      return;
    }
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
  // ── 分栏容器（type=cols）：每栏 = 标题 + 正文（多行富文本）+ 配色 + 可选图片 ──
  function addColToSelected(){
    var p = cur(); if (!p || selIdx.length !== 1 || selPrimary == null) return;
    var bi = selPrimary;
    var b = (p.s.blocks || [])[bi];
    if (!b || String(b.type || "").toLowerCase() !== "cols") return;
    var cols = b.columns || (b.columns = []);
    if (cols.length >= 4){ status("分栏容器最多 4 栏"); return; }
    finishEdit(); pushUndo();
    var tones = ["", "blue", "green", "red", "amber"];
    cols.push({ title: "新的一栏", text: "在这里输入内容", tone: tones[cols.length % tones.length], img: "", caption: "" });
    relayout(E.pageIndex());
    selectBlock(bi, blockFirstEl(bi), {});
    var el = blockFirstEl(bi);
    if (el) try { el.scrollIntoView({ block: "center" }); } catch(e){}
    status("已增加一栏（共 " + cols.length + " 栏）：双击栏内文字修改 · 右上角 🖼 加图 / 🎨 换色");
  }
  function colAct(act, bi, ci){
    var p = cur(); if (!p) return;
    var b = (p.s.blocks || [])[bi];
    if (!b || String(b.type || "").toLowerCase() !== "cols") return;
    var cols = b.columns || [];
    var col = cols[ci]; if (!col) return;
    if (act === "img"){
      try {
        window.chrome.webview.postMessage("nova-deck-pick-image|col|" + bi + "|" + ci);
        status("选择栏内图片…");
      } catch(e){ status("当前环境不能选文件"); }
      return;
    }
    if (act === "noimg"){
      finishEdit(); pushUndo();
      col.img = ""; col.caption = "";
      relayout(E.pageIndex());
      selectBlock(bi, blockFirstEl(bi), {});
      status("已移除第 " + (ci + 1) + " 栏图片");
      return;
    }
    if (act === "tone"){
      finishEdit(); pushUndo();
      var tones = ["", "blue", "green", "red", "amber"];
      var at = tones.indexOf(String(col.tone || "").toLowerCase());
      col.tone = tones[(at + 1) % tones.length];
      relayout(E.pageIndex());
      selectBlock(bi, blockFirstEl(bi), {});
      status("已换第 " + (ci + 1) + " 栏配色：" + (TONE_CN[col.tone] || "默认"));
      return;
    }
    if (act === "del"){
      if (cols.length <= 1){ status("至少保留一栏"); return; }
      finishEdit(); pushUndo();
      cols.splice(ci, 1);
      relayout(E.pageIndex());
      selectBlock(bi, blockFirstEl(bi), {});
      status("已删除这一栏（还剩 " + cols.length + " 栏）");
      return;
    }
  }
  // ── 自由画布元素（矩形 / 圆角 / 椭圆 / 直线 / 箭头 / 文本框）：插入 / 选中 / 拖动 / 缩放 / 旋转 / 对齐吸附 ──
  var FREE_FILLS = ["", "blue", "green", "red", "amber", "ink", "white", "soft"];
  var FREE_FILL_CN = { "": "无", blue: "蓝", green: "绿", red: "红", amber: "黄", ink: "墨", white: "白", soft: "淡蓝" };
  var FREE_LINE_COLORS = ["blue", "green", "red", "amber", "ink", "white"];
  var FREE_LINE_CN = { blue: "蓝", green: "绿", red: "红", amber: "黄", ink: "墨", white: "白" };
  var FREE_SNAP_PCT = 1.2;
  function freeList(){
    var p = cur();
    return (p && p.s && p.s.free) || [];
  }
  function freeSelIndices(){
    if (selFree == null) return [];
    return selFreeSet.length ? selFreeSet.slice() : [selFree];
  }
  function freeSelected(){
    if (selFree == null) return null;
    return freeList()[selFree] || null;
  }
  // 组合 / 锁定：同一 group 的自由元素整组选中、整组拖动
  function freeGroupPeers(i){
    var list = freeList();
    var f = list[i];
    if (!f) return [];
    var g = String(f.group || "").trim();
    if (!g) return [i];
    var out = [];
    list.forEach(function(it, k){
      if (it && String(it.group || "").trim() === g) out.push(k);
    });
    return out.length ? out : [i];
  }
  function expandFreeGroups(indices){
    var out = [];
    (indices || []).forEach(function(x){
      freeGroupPeers(x).forEach(function(y){ if (out.indexOf(y) < 0) out.push(y); });
    });
    return out;
  }
  function isFreeLocked(i){
    var f = freeList()[i];
    return !!(f && f.locked);
  }
  function freeGuardLocked(){
    var idxs = freeSelIndices();
    if (idxs.length && idxs.every(function(i){ return isFreeLocked(i); })){
      status("选中的自由图形已锁定：点工具条「🔒 解锁」后再修改");
      return false;
    }
    return true;
  }
  function isSameFreeGroup(idxs){
    var list = freeList();
    if (!idxs || idxs.length < 2) return false;
    var g = "";
    for (var k = 0; k < idxs.length; k++){
      var f = list[idxs[k]];
      if (!f) return false;
      var gg = String(f.group || "").trim();
      if (!gg) return false;
      if (!g) g = gg; else if (gg !== g) return false;
    }
    return true;
  }
  var freeGroupSeq = 0;
  function freeNewGroupId(){
    freeGroupSeq++;
    return "g" + Date.now().toString(36) + freeGroupSeq;
  }
  function freePageRect(){
    var pw = id("pagewrap");
    return pw ? pw.getBoundingClientRect() : null;
  }
  function freeRound(v, n){
    var k = Math.pow(10, n == null ? 2 : n);
    return Math.round(v * k) / k;
  }
  function paintFreeElStyle(el, f){
    if (!el || !f) return;
    el.style.left = f.x + "%";
    el.style.top = f.y + "%";
    el.style.width = f.w + "%";
    el.style.height = f.h + "%";
    el.style.transform = (Math.abs(Number(f.rot) || 0) > 0.01) ? ("rotate(" + (Number(f.rot) || 0) + "deg)") : "";
  }
  function clearGuides(){
    var g = id("edGuides");
    if (g) g.innerHTML = "";
  }
  function showGuide(dir, posPct){
    var g = id("edGuides"), pr = freePageRect();
    if (!g || !pr) return;
    var el = document.createElement("div");
    el.className = "edGuide " + (dir === "v" ? "v" : "h");
    if (dir === "v"){
      el.style.left = Math.round(pr.left + posPct / 100 * pr.width) + "px";
      el.style.top = Math.round(pr.top) + "px";
      el.style.height = Math.round(pr.height) + "px";
    } else {
      el.style.top = Math.round(pr.top + posPct / 100 * pr.height) + "px";
      el.style.left = Math.round(pr.left) + "px";
      el.style.width = Math.round(pr.width) + "px";
    }
    g.appendChild(el);
  }
  function freeSnapLinesX(excl){
    var ex = Array.isArray(excl) ? excl : (excl == null ? [] : [excl]);
    var xs = [0, 50, 100];
    freeList().forEach(function(f, i){
      if (ex.indexOf(i) >= 0 || !f) return;
      xs.push(f.x, f.x + f.w / 2, f.x + f.w);
    });
    return xs;
  }
  function freeSnapLinesY(excl){
    var ex = Array.isArray(excl) ? excl : (excl == null ? [] : [excl]);
    var ys = [0, 50, 100];
    freeList().forEach(function(f, i){
      if (ex.indexOf(i) >= 0 || !f) return;
      ys.push(f.y, f.y + f.h / 2, f.y + f.h);
    });
    return ys;
  }
  function selectFree(i, el, ev){
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selPseudo = null; selExtra = null; selFig = null; selCover = null;
    selKeys = []; selPrimaryKey = null;
    var peers = freeGroupPeers(i);
    selFree = i;
    selFreeSet = peers;
    paintSel();
    layoutBlockBar();
    var f = freeList()[i];
    if (peers.length > 1) status("已选中组合（" + peers.length + " 个图形）：整组拖动 / 复制 / 删除 · 工具条可取消组合 / 锁定");
    else if (f && f.locked) status("已选中已锁定的自由图形：点工具条「🔒 解锁」后可移动 / 缩放 / 删除");
    else status("已选中自由图形：拖动移动 · 拖四周小方块缩放 · 拖顶部黄色 ⟳ 圆点（或工具条 ↺/↻）旋转 · 双击改文字 · 工具条改颜色 / 层序 / 步号");
  }
  function selectFreeMulti(indices, primary){
    var uniq = [];
    (indices || []).forEach(function(x){ if (x != null && uniq.indexOf(x) < 0) uniq.push(x); });
    uniq = uniq.filter(function(x){ return !!freeList()[x]; });
    uniq = expandFreeGroups(uniq);
    uniq.sort(function(a, b){ return a - b; });
    if (!uniq.length){ clearSel(); return; }
    if (uniq.length === 1){
      selectFree(uniq[0], document.querySelector('#body .free-item[data-free="' + uniq[0] + '"]'), {});
      return;
    }
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selPseudo = null; selExtra = null; selFig = null; selCover = null;
    selKeys = []; selPrimaryKey = null;
    selFree = (primary != null && uniq.indexOf(primary) >= 0) ? primary : uniq[uniq.length - 1];
    selFreeSet = uniq;
    paintSel();
    layoutBlockBar();
    status(isSameFreeGroup(uniq)
      ? ("已选中组合（" + uniq.length + " 个图形）：整组拖动 / 复制 / 删除 · 工具条可取消组合 / 锁定")
      : ("已选中 " + uniq.length + " 个自由图形：拖动任一图形整组移动 · 工具条可组合 / 对齐 / 等距分布 / 锁定 / 删除"));
  }
  function toggleFreeSel(i, ev){
    var peers = freeGroupPeers(i);
    var base = freeSelIndices();
    if (!base.length) base = peers.slice();
    else if (ev.ctrlKey || ev.metaKey){
      var allIn = peers.every(function(x){ return base.indexOf(x) >= 0; });
      if (allIn) base = base.filter(function(x){ return peers.indexOf(x) < 0; });
      else peers.forEach(function(x){ if (base.indexOf(x) < 0) base.push(x); });
    } else if (ev.shiftKey){
      peers.forEach(function(x){ if (base.indexOf(x) < 0) base.push(x); });
    } else base = peers.slice();
    selectFreeMulti(base, i);
  }
  function freeGroupSelected(){
    var idxs = freeSelIndices();
    if (idxs.length < 2){ status("先多选（Ctrl / Shift 点选或框选）至少两个自由图形再组合"); return; }
    finishEdit(); pushUndo();
    var gid = freeNewGroupId();
    var list = freeList();
    idxs.forEach(function(i){ if (list[i]) list[i].group = gid; });
    rerenderFreeKeep(idxs, "已组合 " + idxs.length + " 个图形（点任一图形整组选中 / 拖动；工具条可取消组合）");
  }
  function freeUngroupSelected(){
    var idxs = freeSelIndices(), list = freeList();
    var any = idxs.some(function(i){ return list[i] && String(list[i].group || "").trim(); });
    if (!any){ status("选中的图形不在组合里"); return; }
    finishEdit(); pushUndo();
    idxs.forEach(function(i){ if (list[i]) list[i].group = ""; });
    rerenderFreeKeep(idxs, "已取消组合（可单独选中每个图形）");
  }
  function freeLockSelected(){
    var idxs = freeSelIndices(); if (!idxs.length) return;
    var list = freeList();
    var allLocked = idxs.every(function(i){ var f = list[i]; return !!(f && f.locked); });
    finishEdit(); pushUndo();
    idxs.forEach(function(i){ var f = list[i]; if (f) f.locked = !allLocked; });
    rerenderFreeKeep(idxs, allLocked
      ? ("已解锁 " + idxs.length + " 个自由图形")
      : ("已锁定 " + idxs.length + " 个自由图形（锁定后不能拖动 / 缩放 / 旋转 / 删除，选中后点工具条解锁）"));
  }
  // 自由元素改动后重新渲染并保持选中（渲染器负责补 .freelayer，布局与手柄跟着刷新）
  function rerenderFreeSelect(idx, msg){
    var sc = scrollSnapshot();
    E.render(true);
    markBlocks();
    scrollRestore(sc);
    layoutSteps();
    var applySel = function(){
      scrollRestore(sc);
      var el = document.querySelector('#body .free-item[data-free="' + idx + '"]');
      if (el){ selectFree(idx, el, {}); if (msg) status(msg); }
      else clearSel();
      layoutGrips(); layoutSteps(); layoutFreeUI(); layoutFreeBar();
    };
    applySel();
    setTimeout(applySel, 120);
  }
  // 重新渲染后保持多选集合（对齐 / 分布等批量操作使用）
  function rerenderFreeKeep(set, msg){
    var sc = scrollSnapshot();
    E.render(true);
    markBlocks();
    scrollRestore(sc);
    layoutSteps();
    var keep = (set || []).slice();
    var applySel = function(){
      scrollRestore(sc);
      var valid = keep.filter(function(i){ return !!document.querySelector('#body .free-item[data-free="' + i + '"]'); });
      selectFreeMulti(valid, valid.length ? valid[0] : null);
      if (msg) status(msg);
      layoutGrips(); layoutSteps(); layoutFreeUI(); layoutFreeBar();
    };
    applySel();
    setTimeout(applySel, 120);
  }
  function freeSelectionApply(msg, mutate){
    var idxs = freeSelIndices();
    if (!idxs.length) return;
    finishEdit(); pushUndo();
    mutate(idxs);
    rerenderFreeKeep(idxs, msg);
  }
  function freeAlign(mode){
    var allIdxs = freeSelIndices();
    if (allIdxs.length < 2){ status("先多选（Ctrl / Shift 点选）至少两个自由图形再对齐"); return; }
    var idxs = allIdxs.filter(function(i){ return !isFreeLocked(i); });
    if (idxs.length < 2){ status("已锁定的图形不参与对齐：先解锁"); return; }
    var list = freeList();
    var items = idxs.map(function(i){ return list[i]; }).filter(Boolean);
    if (items.length < 2) return;
    var minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
    items.forEach(function(f){
      minX = Math.min(minX, f.x); minY = Math.min(minY, f.y);
      maxX = Math.max(maxX, f.x + f.w); maxY = Math.max(maxY, f.y + f.h);
    });
    var cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
    var names = { left: "左对齐", center: "水平居中", right: "右对齐", top: "顶对齐", middle: "垂直居中", bottom: "底对齐" };
    freeSelectionApply("已" + (names[mode] || "对齐"), function(){
      items.forEach(function(f){
        if (mode === "left") f.x = freeRound(minX, 2);
        else if (mode === "center") f.x = freeRound(cx - f.w / 2, 2);
        else if (mode === "right") f.x = freeRound(maxX - f.w, 2);
        else if (mode === "top") f.y = freeRound(minY, 2);
        else if (mode === "middle") f.y = freeRound(cy - f.h / 2, 2);
        else if (mode === "bottom") f.y = freeRound(maxY - f.h, 2);
      });
    });
  }
  function freeDistribute(axis){
    var allIdxs = freeSelIndices();
    if (allIdxs.length < 3){ status("等距分布需要至少选 3 个自由图形"); return; }
    var idxs = allIdxs.filter(function(i){ return !isFreeLocked(i); });
    if (idxs.length < 3){ status("已锁定的图形不参与分布：先解锁"); return; }
    var list = freeList();
    var items = idxs.map(function(i){ return list[i]; }).filter(Boolean);
    if (items.length < 3) return;
    freeSelectionApply(axis === "h" ? "已横向等距分布" : "已纵向等距分布", function(){
      if (axis === "h"){
        items.sort(function(a, b){ return a.x - b.x; });
        var first = items[0], last = items[items.length - 1];
        var span = (last.x + last.w) - first.x;
        var sumW = 0; items.forEach(function(f){ sumW += f.w; });
        var gap = (span - sumW) / (items.length - 1);
        var curX = first.x;
        items.forEach(function(f){ f.x = freeRound(curX, 2); curX += f.w + gap; });
      } else {
        items.sort(function(a, b){ return a.y - b.y; });
        var firstY = items[0], lastY = items[items.length - 1];
        var spanY = (lastY.y + lastY.h) - firstY.y;
        var sumH = 0; items.forEach(function(f){ sumH += f.h; });
        var gapY = (spanY - sumH) / (items.length - 1);
        var curY = firstY.y;
        items.forEach(function(f){ f.y = freeRound(curY, 2); curY += f.h + gapY; });
      }
    });
  }
  function freeApply(idx, msg, mutate){
    finishEdit(); pushUndo();
    mutate();
    rerenderFreeSelect(idx, msg);
  }
  function freeInsertKind(kind){
    var p = cur(); if (!p) return;
    var f = p.s.free || (p.s.free = []);
    finishEdit(); pushUndo();
    var n = f.length;
    var def;
    if (kind === "text"){
      def = { kind: "text", x: 30 + (n % 4) * 4, y: 30 + (n % 4) * 4, w: 30, h: 8, rot: 0, fill: "", stroke: "", strokeW: 0, text: "双击输入文字", color: "", scale: 1, step: 0 };
    } else if (kind === "image"){
      def = { kind: "image", x: 28 + (n % 4) * 4, y: 24 + (n % 4) * 4, w: 34, h: 24, rot: 0, fill: "", stroke: "", strokeW: 0, text: "", color: "", scale: 1, step: 0, img: "", fit: "cover" };
    } else if (kind === "line" || kind === "arrow"){
      def = { kind: kind, x: 28 + (n % 4) * 4, y: 34 + (n % 4) * 4, w: 26, h: 8, rot: 0, fill: "", stroke: "blue", strokeW: 3, text: "", color: "", scale: 1, step: 0 };
    } else if (kind === "ellipse"){
      def = { kind: "ellipse", x: 30 + (n % 4) * 4, y: 28 + (n % 4) * 4, w: 22, h: 14, rot: 0, fill: "blue", stroke: "", strokeW: 0, text: "", color: "", scale: 1, step: 0 };
    } else if (kind === "round"){
      def = { kind: "round", x: 30 + (n % 4) * 4, y: 28 + (n % 4) * 4, w: 26, h: 14, rot: 0, fill: "blue", stroke: "", strokeW: 0, text: "", color: "", scale: 1, step: 0 };
    } else {
      def = { kind: "rect", x: 30 + (n % 4) * 4, y: 28 + (n % 4) * 4, w: 26, h: 14, rot: 0, fill: "blue", stroke: "", strokeW: 0, text: "", color: "", scale: 1, step: 0 };
    }
    def.x = Math.min(100 - def.w, def.x);
    def.y = Math.min(100 - def.h, def.y);
    f.push(def);
    renumberSlide(p.s);
    var idx = f.length - 1;
    if (kind === "image"){
      rerenderFreeSelect(idx, "已插入自由图片：请选择一张图片（也可稍后双击图片换图）");
      pickFreeImage(idx);
      return;
    }
    rerenderFreeSelect(idx, "已插入自由图形：拖动移动 · 四周小方块缩放 · 顶部圆点旋转 · 双击改文字 · 工具条改颜色 / 层序 / 步号");
  }
  function pickFreeImage(idx){
    var f = freeList()[idx];
    if (!f) return;
    try {
      window.chrome.webview.postMessage("nova-deck-pick-image|free|" + idx);
      status("选择图片…（最多 8MB，会随课件打包进单文件）");
    } catch(e){ status("当前环境不能选文件，可双击图片重试"); }
  }
  function freeCycleFit(){
    var f = freeSelected(); if (!f) return;
    if (!freeGuardLocked()) return;
    if (String(f.kind || "").toLowerCase() !== "image") return;
    finishEdit(); pushUndo();
    var nv = (String(f.fit || "cover").toLowerCase() === "contain") ? "cover" : "contain";
    f.fit = nv;
    f.cropX = 0; f.cropY = 0; f.cropW = 100; f.cropH = 100;
    rerenderFreeSelect(selFree, nv === "contain"
      ? "图片显示：完整（按比例完整显示，不裁剪）"
      : "图片显示：铺满（按比例铺满，超出部分裁掉）");
  }
  // ── 自由图片裁剪弹层 ──
  var cropState = null;   // { idx, x, y, w, h, natW, natH, drag }
  function openFreeCrop(idx){
    var p = cur(); if (!p) return;
    var f = (p.s.free || [])[idx];
    if (f && f.locked){ status("图片已锁定：先在工具条解锁再裁剪"); return; }
    if (!f || String(f.kind || "").toLowerCase() !== "image" || !f.img){
      status("先给自由图片选一张图片再裁剪");
      return;
    }
    var ui = id("edCropUI"); if (!ui) return;
    finishEdit();
    var cw = Math.max(2, Math.min(100, Number(f.cropW) || 100)) / 100;
    var ch = Math.max(2, Math.min(100, Number(f.cropH) || 100)) / 100;
    var cx = Math.max(0, Math.min(1 - cw, (Number(f.cropX) || 0) / 100));
    var cy = Math.max(0, Math.min(1 - ch, (Number(f.cropY) || 0) / 100));
    var st = { idx: idx, x: cx, y: cy, w: cw, h: ch, natW: 0, natH: 0, drag: null };
    cropState = st;
    ui.style.display = "flex";
    var stage = ui.querySelector(".edCropStage");
    var imgEl = ui.querySelector(".edCropStage img");
    stage.style.width = "0px"; stage.style.height = "0px";
    imgEl.onload = function(){
      if (cropState !== st) return;
      st.natW = imgEl.naturalWidth || 4;
      st.natH = imgEl.naturalHeight || 3;
      var maxW = Math.max(260, Math.min(window.innerWidth * 0.72, 920));
      var maxH = Math.max(200, Math.min(window.innerHeight * 0.62, 620));
      var sc = Math.min(maxW / st.natW, maxH / st.natH);
      stage.style.width = Math.round(st.natW * sc) + "px";
      stage.style.height = Math.round(st.natH * sc) + "px";
      paintFreeCrop();
    };
    imgEl.onerror = function(){
      if (cropState !== st) return;
      closeFreeCrop();
      status("图片读取失败，无法裁剪");
    };
    imgEl.src = f.img;
    if (imgEl.complete && imgEl.naturalWidth){
      imgEl.onload();
    } else {
      paintFreeCrop();
    }
  }
  function closeFreeCrop(){
    if (cropState) cropState.drag = null;
    cropState = null;
    var ui = id("edCropUI"); if (ui) ui.style.display = "none";
  }
  function paintFreeCrop(){
    var st = cropState; if (!st) return;
    var ui = id("edCropUI"); if (!ui) return;
    var rect = ui.querySelector(".edCropRect"); if (!rect) return;
    rect.style.left = (st.x * 100) + "%";
    rect.style.top = (st.y * 100) + "%";
    rect.style.width = (st.w * 100) + "%";
    rect.style.height = (st.h * 100) + "%";
    Array.prototype.forEach.call(ui.querySelectorAll(".edCH"), function(h){
      var d = h.getAttribute("data-ch") || "";
      var hx = d.indexOf("w") >= 0 ? st.x : (d.indexOf("e") >= 0 ? st.x + st.w : st.x + st.w / 2);
      var hy = d.indexOf("n") >= 0 ? st.y : (d.indexOf("s") >= 0 ? st.y + st.h : st.y + st.h / 2);
      h.style.left = (hx * 100) + "%";
      h.style.top = (hy * 100) + "%";
    });
  }
  function freeCropDown(ev){
    var st = cropState; if (!st) return;
    var t = ev.target;
    if (!t || !t.closest) return;
    var hnd = t.closest(".edCH");
    var rect = t.closest(".edCropRect");
    if (!hnd && !rect) return;
    ev.preventDefault(); ev.stopPropagation();
    var stage = t.closest(".edCropStage");
    if (!stage){ var ui = id("edCropUI"); stage = ui && ui.querySelector(".edCropStage"); }
    var sr = stage ? stage.getBoundingClientRect() : { width: 1, height: 1 };
    st.drag = {
      mode: hnd ? hnd.getAttribute("data-ch") : "move",
      sx: ev.clientX, sy: ev.clientY,
      x0: st.x, y0: st.y, w0: st.w, h0: st.h,
      sw: sr.width || 1, sh: sr.height || 1
    };
  }
  function freeCropMove(ev){
    var st = cropState; if (!st || !st.drag) return;
    var d = st.drag;
    var dx = (ev.clientX - d.sx) / d.sw, dy = (ev.clientY - d.sy) / d.sh;
    var MIN = 0.06;
    if (d.mode === "move"){
      st.x = Math.max(0, Math.min(1 - st.w, d.x0 + dx));
      st.y = Math.max(0, Math.min(1 - st.h, d.y0 + dy));
    } else {
      var l = d.x0, t0 = d.y0, r = d.x0 + d.w0, b = d.y0 + d.h0;
      if (d.mode.indexOf("w") >= 0) l = Math.max(0, Math.min(r - MIN, l + dx));
      if (d.mode.indexOf("e") >= 0) r = Math.min(1, Math.max(l + MIN, r + dx));
      if (d.mode.indexOf("n") >= 0) t0 = Math.max(0, Math.min(b - MIN, t0 + dy));
      if (d.mode.indexOf("s") >= 0) b = Math.min(1, Math.max(t0 + MIN, b + dy));
      st.x = l; st.y = t0; st.w = r - l; st.h = b - t0;
    }
    paintFreeCrop();
  }
  function freeCropUp(ev){
    if (cropState) cropState.drag = null;
  }
  function freeCropReset(){
    if (!cropState) return;
    cropState.x = 0; cropState.y = 0; cropState.w = 1; cropState.h = 1;
    paintFreeCrop();
  }
  function applyFreeCrop(){
    var st = cropState; if (!st) return;
    var p = cur(); if (!p) return;
    var f = (p.s.free || [])[st.idx];
    if (!f){ closeFreeCrop(); return; }
    finishEdit(); pushUndo();
    var pr = freePageRect();
    var cw = Math.max(2, Math.min(100, freeRound(st.w * 100, 2)));
    var ch = Math.max(2, Math.min(100, freeRound(st.h * 100, 2)));
    var cx = Math.max(0, Math.min(100 - cw, freeRound(st.x * 100, 2)));
    var cy = Math.max(0, Math.min(100 - ch, freeRound(st.y * 100, 2)));
    var cropped = cx > 0.01 || cy > 0.01 || cw < 99.99 || ch < 99.99;
    // 裁剪后框的宽高比跟着裁剪区域走（保持图片不被拉伸）：宽度尽量不变，只调高度
    if (cropped && st.natW > 0 && st.natH > 0 && pr && pr.width > 0 && pr.height > 0){
      var cropAspect = (st.natW * st.w) / (st.natH * st.h);
      var pxW = (Number(f.w) || 20) / 100 * pr.width;
      var newH = Math.max(2, Math.min(100, Math.round((pxW / cropAspect) / pr.height * 10000) / 100));
      f.h = newH;
      f.y = Math.max(0, Math.min(100 - newH, Number(f.y) || 0));
    }
    f.cropX = cx; f.cropY = cy; f.cropW = cw; f.cropH = ch;
    var idx = st.idx;
    closeFreeCrop();
    rerenderFreeSelect(idx, cropped
      ? "已裁剪图片（保留原图 " + Math.round(cw) + "% × " + Math.round(ch) + "% 区域；点「显示：完整」可恢复整张图）"
      : "已恢复整张图片");
  }
  function freeCycleFill(){
    var f = freeSelected(); if (!f) return;
    if (!freeGuardLocked()) return;
    var isLine = /line|arrow/.test(String(f.kind || "").toLowerCase());
    var arr = isLine ? FREE_LINE_COLORS : FREE_FILLS;
    var curv = String(isLine ? (f.stroke || "blue") : (f.fill || "")).toLowerCase();
    var nextv = arr[(arr.indexOf(curv) + 1) % arr.length];
    freeApply(selFree, isLine ? ("已换线条颜色：" + (FREE_LINE_CN[nextv] || "")) : ("已换填充：" + (FREE_FILL_CN[nextv] || "无")), function(){
      if (isLine) f.stroke = nextv; else f.fill = nextv;
    });
  }
  function freeCycleStrokeW(){
    var f = freeSelected(); if (!f) return;
    if (!freeGuardLocked()) return;
    var isLine = /line|arrow/.test(String(f.kind || "").toLowerCase());
    var arr = isLine ? [2, 4, 6] : [0, 2, 4];
    var curv = Math.round(Number(f.strokeW) || 0);
    var at = arr.indexOf(curv);
    var nextv = arr[(at + 1) % arr.length];
    freeApply(selFree, (isLine ? "线条粗细：" : "边线：") + (nextv ? (nextv + "px") : "无"), function(){
      f.strokeW = nextv;
    });
  }
  function freeCycleColor(){
    var f = freeSelected(); if (!f) return;
    if (!freeGuardLocked()) return;
    var arr = [""].concat(COLOR_ORDER);
    var curv = String(f.color || "").toLowerCase();
    var nextv = arr[(arr.indexOf(curv) + 1) % arr.length];
    freeApply(selFree, "文字颜色：" + (nextv ? COLOR_CN[nextv] : "默认"), function(){ f.color = nextv; });
  }
  function freeBumpScale(d){
    var f = freeSelected(); if (!f) return;
    if (!freeGuardLocked()) return;
    var v = Number(f.scale) || 1;
    var nv = Math.max(0.5, Math.min(2.5, Math.round((v + d) * 100) / 100));
    freeApply(selFree, "文字大小：" + Math.round(nv * 100) + "%", function(){ f.scale = nv; });
  }
  function freeRotateBy(deg){
    var f = freeSelected();
    if (!f || freeSelIndices().length > 1) return;
    if (!freeGuardLocked()) return;
    finishEdit(); pushUndo();
    var nr = (Number(f.rot) || 0) + deg;
    while (nr > 180) nr -= 360;
    while (nr < -180) nr += 360;
    f.rot = Math.round(nr * 10) / 10;
    var elR = document.querySelector('#body .free-item[data-free="' + selFree + '"]');
    paintFreeElStyle(elR, f);
    layoutFreeUI(); layoutFreeBar(); scheduleSteps();
    status("已旋转：" + Math.round(f.rot) + "°（也可拖顶部黄色 ⟳ 圆点自由旋转）");
  }
  function freeMoveZ(dir){
    var list = freeList();
    if (selFree == null || !list[selFree]) return;
    if (!freeGuardLocked()) return;
    if (freeSelIndices().length > 1){ status("组合 / 多选状态下暂不支持单独调整层序，先取消组合或只选一个"); return; }
    var to = selFree + dir;
    if (to < 0 || to >= list.length){ status(dir > 0 ? "已经在最上层" : "已经在最下层"); return; }
    var idxOld = selFree;
    finishEdit(); pushUndo();
    var tmp = list[idxOld]; list[idxOld] = list[to]; list[to] = tmp;
    selFree = to;
    rerenderFreeSelect(to, "已" + (dir > 0 ? "上移一层" : "下移一层") + "（层序 " + (to + 1) + "/" + list.length + "）");
  }
  function freeDuplicate(){
    var p = cur(), list = freeList();
    var allIds = freeSelIndices();
    var idxs = allIds.filter(function(i){ return !isFreeLocked(i); });
    if (!p || !allIds.length) return;
    if (!idxs.length){ status("选中的自由图形已锁定：先解锁再复制"); return; }
    finishEdit(); pushUndo();
    var added = [], gmap = {};
    idxs.forEach(function(i){
      if (!list[i]) return;
      var c = JSON.parse(JSON.stringify(list[i]));
      c.x = Math.min(100 - Math.max(3, c.w), (Number(c.x) || 0) + 3);
      c.y = Math.min(100 - Math.max(3, c.h), (Number(c.y) || 0) + 3);
      c.step = 0;
      c.locked = false;
      var og = String(c.group || "").trim();
      if (og){ if (!gmap[og]) gmap[og] = freeNewGroupId(); c.group = gmap[og]; }
      p.s.free = p.s.free || list;
      p.s.free.push(c);
      added.push(p.s.free.length - 1);
    });
    if (!added.length) return;
    renumberSlide(p.s);
    rerenderFreeKeep(added, "已复制 " + added.length + " 个图形（可拖动移到目标位置）");
  }
  function freeStartText(i, ev){
    var p = cur(), f = (p && p.s.free || [])[i];
    if (!f) return;
    if (f.locked){ status("已锁定：先在工具条解锁再编辑"); return; }
    var kind = String(f.kind || "rect").toLowerCase();
    if (kind === "line" || kind === "arrow"){ status("直线 / 箭头暂不支持文字，可改用文本框"); return; }
    if (kind === "image"){ selectFree(i, document.querySelector('#body .free-item[data-free="' + i + '"]'), {}); pickFreeImage(i); return; }
    var host = document.querySelector('#body .free-item[data-free="' + i + '"]');
    if (!host) return;
    var el = host.querySelector(".free-txt");
    if (!el){
      el = document.createElement("div");
      el.className = "free-txt";
      el.setAttribute("data-free-f", "text");
      host.appendChild(el);
    }
    el.innerHTML = rich(f.text || "");
    beginEdit(el, function(v){ f.text = v; }, ev, false);
    status("输入文字（Enter 换行 · Esc 或点别处完成）");
  }
  function openFreeStepEditor(idxOpt){
    var p = cur();
    var idxF = (idxOpt == null) ? selFree : idxOpt;
    if (!p || idxF == null) return;
    var f = (p.s.free || [])[idxF];
    if (!f) return;
    if (f.locked){ status("已锁定：先在工具条解锁再修改步号"); return; }
    var el = document.querySelector('#body .free-item[data-free="' + idxF + '"]');
    if (!el) return;
    var curStep = f.step | 0;
    var idxKeep = idxF;
    var badge = fakeStepBadge(el.getBoundingClientRect());
    var inp = document.createElement("input");
    inp.type = "number"; inp.min = "0"; inp.className = "edStepInput";
    inp.value = String(curStep);
    inp.style.left = badge.style.left; inp.style.top = badge.style.top;
    (id("edSteps") || document.body).appendChild(inp);
    inp.focus(); try { inp.select(); } catch(e){}
    var done = function(apply){
      if (!inp.parentNode) return;
      var v = parseInt(inp.value, 10);
      inp.parentNode.removeChild(inp);
      if (badge) badge.style.display = "";
      if (apply && !isNaN(v) && v >= 0 && v !== curStep){
        var pp = cur(), ff = (pp && (pp.s.free || [])[idxKeep]);
        if (!ff){ scheduleSteps(); return; }
        finishEdit(); pushUndo();
        ff.step = v;
        renumberSlide(pp.s);
        rerenderFreeSelect(idxKeep, v > 0 ? ("已设为第 " + (ff.step | 0) + " 步显示") : "已设为常驻显示（不按步隐藏）");
      } else scheduleSteps();
    };
    inp.addEventListener("keydown", function(e){
      e.stopPropagation();
      if (e.key === "Enter"){ e.preventDefault(); done(true); }
      else if (e.key === "Escape"){ e.preventDefault(); done(false); }
    });
    inp.addEventListener("blur", function(){ done(true); });
    inp.addEventListener("click", function(e){ e.stopPropagation(); });
  }
  function deleteFreeSelected(){
    var p = cur();
    var allIds = freeSelIndices();
    var idxs = allIds.filter(function(i){ return !isFreeLocked(i); });
    if (!p || !allIds.length || !p.s.free) return;
    if (!idxs.length){ status("选中的自由图形已锁定：点工具条「🔒 解锁」后再删除"); return; }
    finishEdit(); pushUndo();
    idxs.slice().sort(function(a, b){ return b - a; }).forEach(function(i){
      if (i >= 0 && i < p.s.free.length) p.s.free.splice(i, 1);
    });
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    var skipped = allIds.length - idxs.length;
    status("已删除 " + idxs.length + " 个自由图形" + (skipped ? ("（" + skipped + " 个已锁定，未删除）") : ""));
  }
  function copyFreeToClip(){
    var list = freeList();
    var items = freeSelIndices().map(function(i){ return list[i]; }).filter(Boolean)
      .map(function(f){ return JSON.parse(JSON.stringify(f)); });
    if (!items.length){ status("先选中要复制的自由图形"); return; }
    if (items.length === 1) setClip({ type: "free", data: items[0] });
    else setClip({ type: "freeMulti", items: items });
    status("已复制 " + items.length + " 个自由图形，翻到任意页点「粘贴」");
  }
  function pasteFree(p){
    var f = p.s.free || (p.s.free = []);
    var raws = clip.type === "freeMulti" ? (clip.items || []) : [clip.data];
    var added = [], gmap = {};
    raws.forEach(function(raw, j){
      if (!raw) return;
      var c = JSON.parse(JSON.stringify(raw));
      c.x = Math.min(100 - Math.max(3, c.w), (Number(c.x) || 0) + 3 + j);
      c.y = Math.min(100 - Math.max(3, c.h), (Number(c.y) || 0) + 3 + j);
      c.step = 0;
      c.locked = false;
      var og = String(c.group || "").trim();
      if (og){ if (!gmap[og]) gmap[og] = freeNewGroupId(); c.group = gmap[og]; }
      f.push(c);
      added.push(f.length - 1);
    });
    if (!added.length){ status("剪贴板里没有可粘贴的图形"); return; }
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    selectFreeMulti(added, added[0]);
    status("已粘贴 " + added.length + " 个自由图形（可拖动调位置 · 工具条改颜色 / 步号）");
  }
  function layoutFreeBar(){
    var fb = id("edFreeBar"); if (!fb) return;
    var f = freeSelected();
    var idxs = freeSelIndices();
    if (!editOn || !f){
      fb.style.display = "none";
      var fuC = id("edFreeUI"); if (fuC) fuC.style.display = "none";
      return;
    }
    var multi = idxs.length > 1;
    var kind = String(f.kind || "rect").toLowerCase();
    var isLine = kind === "line" || kind === "arrow";
    var isImage = kind === "image";
    var allLocked = idxs.length > 0 && idxs.every(function(i){ return isFreeLocked(i); });
    var sameGroup = isSameFreeGroup(idxs);
    var anyGrouped = idxs.some(function(i){ var fq = freeList()[i]; return !!(fq && String(fq.group || "").trim()); });
    var info = id("edFreeInfo");
    if (info) info.textContent = multi
      ? (sameGroup ? ("组合 · " + idxs.length + " 个图形") : ("已选 " + idxs.length + " 个自由图形" + (allLocked ? "（已锁定）" : "")))
      : (isImage ? "自由图片" : "自由图形") + (allLocked ? "（已锁定）" : "");
    var singleIds = ["edFreeFill", "edFreeStroke", "edFreeFit", "edFreeCrop", "edFreeColor", "edFreeMinus", "edFreePlus", "edFreeEdit", "edFreeRotL", "edFreeRotR", "edFreeStep"];
    var multiIds = ["edFreeAlL", "edFreeAlC", "edFreeAlR", "edFreeAlT", "edFreeAlM", "edFreeAlB", "edFreeDistH", "edFreeDistV"];
    singleIds.forEach(function(x){
      var b = id(x); if (!b) return;
      if (multi || allLocked){ b.style.display = "none"; return; }
      if (isLine && (x === "edFreeFit" || x === "edFreeCrop" || x === "edFreeColor" || x === "edFreeMinus" || x === "edFreePlus" || x === "edFreeEdit")) b.style.display = "none";
      else if (isImage && (x === "edFreeFill" || x === "edFreeStroke" || x === "edFreeColor" || x === "edFreeMinus" || x === "edFreePlus")) b.style.display = "none";
      else if (!isImage && (x === "edFreeFit" || x === "edFreeCrop")) b.style.display = "none";
      else b.style.display = "";
    });
    multiIds.forEach(function(x){
      var b = id(x); if (b) b.style.display = (multi && !allLocked && !sameGroup) ? "" : "none";
    });
    ["edFreeUp", "edFreeDown"].forEach(function(x){
      var b = id(x); if (b) b.style.display = (multi || allLocked) ? "none" : "";
    });
    var grpBtn = id("edFreeGroup");
    if (grpBtn) grpBtn.style.display = (multi && !allLocked && !sameGroup) ? "" : "none";
    var ungrpBtn = id("edFreeUngroup");
    if (ungrpBtn) ungrpBtn.style.display = (anyGrouped && !allLocked) ? "" : "none";
    var lockBtn = id("edFreeLock");
    if (lockBtn){
      lockBtn.style.display = "";
      lockBtn.textContent = allLocked ? "🔒 解锁" : "🔓 锁定";
    }
    var dupBtn = id("edFreeDup");
    if (dupBtn) dupBtn.style.display = allLocked ? "none" : "";
    var delBtn = id("edFreeDel");
    if (delBtn) delBtn.style.display = allLocked ? "none" : "";
    if (!multi){
      var fill = String(f.fill || "").toLowerCase();
      var sc = String(f.stroke || "blue").toLowerCase();
      var fbFill = id("edFreeFill");
      if (fbFill) fbFill.textContent = (isLine ? "颜色：" : "填充：") + (isLine ? (FREE_LINE_CN[sc] || "蓝") : (FREE_FILL_CN[fill] || "无"));
      var sw = Math.round(Number(f.strokeW) || 0);
      var fbStroke = id("edFreeStroke");
      if (fbStroke) fbStroke.textContent = (isLine ? "粗细：" : "边线：") + (isLine ? (sw <= 2 ? "细" : (sw >= 6 ? "粗" : "中")) : (sw <= 0 ? "无" : (sw <= 2 ? "细" : "粗")));
      var colv = String(f.color || "").toLowerCase();
      var fbCol = id("edFreeColor");
      if (fbCol) fbCol.textContent = "字色：" + (colv ? (COLOR_CN[colv] || colv) : "默认");
      var fbFit = id("edFreeFit");
      if (fbFit) fbFit.textContent = "显示：" + (String(f.fit || "cover").toLowerCase() === "contain" ? "完整" : "铺满");
      var fbEdit = id("edFreeEdit");
      if (fbEdit) fbEdit.textContent = isImage ? "换图" : "✎ 文字";
    }
    // 选中包围框（多选时取整体包围框）
    var minL = 1e9, minT = 1e9, maxR = -1e9, maxB = -1e9;
    idxs.forEach(function(gi){
      var e = document.querySelector('#body .free-item[data-free="' + gi + '"]');
      if (!e) return;
      var rr = e.getBoundingClientRect();
      if (rr.width < 1 && rr.height < 1) return;
      if (rr.left < minL) minL = rr.left; if (rr.top < minT) minT = rr.top;
      if (rr.right > maxR) maxR = rr.right; if (rr.bottom > maxB) maxB = rr.bottom;
    });
    if (minL > maxR){ fb.style.display = "none"; var fuH = id("edFreeUI"); if (fuH) fuH.style.display = "none"; return; }
    layoutFreeUI();
    fb.style.display = "flex";
    var w = fb.offsetWidth || 620;
    var bh = fb.offsetHeight || 34;
    // 旋转按钮在选中框顶部正上方（约 40px 高），工具条默认放到下方，避免把旋转圆点遮住；
    // 下方空间不够时再放到上方，并留出旋转按钮 + 连线的距离。
    var belowTop = maxB + 12;
    var top;
    if (belowTop + bh <= window.innerHeight - 8) top = belowTop;
    else if (minT - bh - 52 >= 8) top = minT - bh - 52;
    else top = Math.max(8, window.innerHeight - bh - 8);
    fb.style.left = Math.round(Math.max(206, Math.min(minL, window.innerWidth - w - 12))) + "px";
    fb.style.top = Math.round(top) + "px";
  }
  function layoutFreeUI(){
    var ui = id("edFreeUI"); if (!ui) return;
    var f = freeSelected();
    if (!editOn || !f || freeSelIndices().length > 1 || f.locked){ ui.style.display = "none"; return; }
    var pr = freePageRect();
    if (!pr){ ui.style.display = "none"; return; }
    ui.style.display = "block";
    var cx = pr.left + (f.x + f.w / 2) / 100 * pr.width;
    var cy = pr.top + (f.y + f.h / 2) / 100 * pr.height;
    var hw = f.w / 100 * pr.width / 2, hh = f.h / 100 * pr.height / 2;
    var rad = (Number(f.rot) || 0) * Math.PI / 180;
    var cosR = Math.cos(rad), sinR = Math.sin(rad);
    var pt = function(lx, ly){
      return { x: cx + lx * cosR - ly * sinR, y: cy + lx * sinR + ly * cosR };
    };
    var stem = ui.querySelector(".edFStem");
    if (stem){
      var sm = pt(0, -(hh + 14));
      stem.style.left = Math.round(sm.x - 1) + "px";
      stem.style.top = Math.round(sm.y - 14) + "px";
      stem.style.transform = (Math.abs(Number(f.rot) || 0) > 0.01) ? ("rotate(" + (Number(f.rot) || 0) + "deg)") : "";
    }
    Array.prototype.forEach.call(ui.querySelectorAll(".edFHandle"), function(hnd){
      var dir = hnd.getAttribute("data-fh");
      var pos;
      if (dir === "rot"){
        pos = pt(0, -(hh + 28));
      } else {
        var lx = dir.indexOf("w") >= 0 ? -hw : (dir.indexOf("e") >= 0 ? hw : 0);
        var ly = dir.indexOf("n") >= 0 ? -hh : (dir.indexOf("s") >= 0 ? hh : 0);
        pos = pt(lx, ly);
      }
      hnd.style.left = Math.round(pos.x - hnd.offsetWidth / 2) + "px";
      hnd.style.top = Math.round(pos.y - hnd.offsetHeight / 2) + "px";
    });
  }
  // ── 封面自由排版：在封面页 layoutMode=canvas 时直接拖动封面各行 / 分割线 ──
  function coverNodeKey(node){
    if (!node || !node.closest || !node.closest(".cover")) return "";
    if (node.hasAttribute && node.hasAttribute("data-cf")) return "cv:" + node.getAttribute("data-cf");
    if (node.classList && node.classList.contains("cover-rule")) return "cv:rule";
    return "";
  }
  function coverDown(ev){
    if (!editOn || ev.button !== 0) return false;
    if (ev.ctrlKey || ev.metaKey || ev.shiftKey) return false;
    var t = ev.target;
    if (!t || !t.closest) return false;
    var p = cur(); if (!p || !isCoverPage(p.s)) return false;
    var s = p.s;
    if (String(s.layoutMode || "").toLowerCase() !== "canvas") return false;
    if (editing && editing.el && editing.el.contains(t)) return false;
    var node = t.closest(".cover [data-cf], .cover .cover-rule");
    if (!node) return false;
    var key = coverNodeKey(node);
    if (!key) return false;
    var field = node.getAttribute("data-cf") || "rule";
    var pw = id("pagewrap");
    var pr = pw ? pw.getBoundingClientRect() : null;
    if (!pr || pr.width < 10 || pr.height < 10) return false;
    ev.preventDefault(); ev.stopPropagation();
    finishEdit();
    var snap = snapshot();
    selectCover(field, node);
    s.canvasPos = s.canvasPos || {};
    if (!s.canvasPos[key]){
      var r = node.getBoundingClientRect();
      var w = Math.max(2, Math.min(100, Math.round(r.width / pr.width * 10000) / 100));
      var h = Math.max(2, Math.min(100, Math.round(r.height / pr.height * 10000) / 100));
      s.canvasPos[key] = {
        x: Math.max(0, Math.min(100 - w, Math.round((r.left - pr.left) / pr.width * 10000) / 100)),
        y: Math.max(0, Math.min(100 - h, Math.round((r.top - pr.top) / pr.height * 10000) / 100)),
        w: w, h: h
      };
    }
    var pos = s.canvasPos[key];
    coverDrag = {
      key: key, field: field, el: node, snap: snap,
      startX: ev.clientX, startY: ev.clientY,
      orig: { x: Number(pos.x) || 0, y: Number(pos.y) || 0, w: Number(pos.w) || 10, h: Number(pos.h) || 5 },
      pr: { left: pr.left, top: pr.top, width: pr.width, height: pr.height },
      moved: false
    };
    document.body.classList.add("ed-free-drag");
    return true;
  }
  function coverMove(ev){
    if (!coverDrag) return;
    var d = coverDrag;
    var p = cur(); if (!p) return;
    var pos = (p.s.canvasPos || {})[d.key]; if (!pos) return;
    var dx = ev.clientX - d.startX, dy = ev.clientY - d.startY;
    if (!d.moved && Math.abs(dx) + Math.abs(dy) < 3) return;
    d.moved = true;
    var nx = d.orig.x + dx / d.pr.width * 100;
    var ny = d.orig.y + dy / d.pr.height * 100;
    nx = Math.max(0, Math.min(100 - d.orig.w, nx));
    ny = Math.max(0, Math.min(100 - d.orig.h, ny));
    pos.x = Math.round(nx * 100) / 100;
    pos.y = Math.round(ny * 100) / 100;
    d.el.style.position = "absolute";
    d.el.style.left = pos.x + "%";
    d.el.style.top = pos.y + "%";
    d.el.style.width = d.orig.w + "%";
    d.el.style.height = d.orig.h + "%";
    d.el.style.margin = "0";
    d.el.style.boxSizing = "border-box";
    ev.preventDefault();
  }
  function coverUp(ev){
    if (!coverDrag) return;
    var d = coverDrag; coverDrag = null;
    document.body.classList.remove("ed-free-drag");
    if (d.moved){
      undo.push(d.snap);
      if (undo.length > 60) undo.shift();
      redo.length = 0;
      markDirty();
      coverSup = true;
      setTimeout(function(){ coverSup = false; }, 0);
      var field = d.field;
      E.render(true); markBlocks(); paintIns();
      var el2 = field === "rule"
        ? document.querySelector('#body .cover .cover-rule')
        : document.querySelector('#body .cover [data-cf="' + field + '"]');
      if (el2 && field !== "rule") selectCover(field, el2);
      status(field === "rule" ? "已移动封面分割线（位置已保存）" : "已移动封面「" + field + "」（位置已保存）");
    } else {
      layoutBlockBar();
    }
  }
  // ── 自由画布通用交互：canvasPos 元素（正文块 / 图 / 揭示 / 整件 / 封面行）直接拖动 / 缩放 / 旋转 ──
  function isCanvasPage(s){ return !!(s && String(s.layoutMode || "").toLowerCase() === "canvas"); }
  function selectedCanvasEl(){
    var p = cur();
    if (!p || !isCanvasPage(p.s)) return null;
    if (selFree != null) return null;
    if (cvMulti.length) return null;
    var el = null;
    if (selCover && selCover.el) el = selCover.el;
    else if (selExtra && selExtra.el) el = selExtra.el;
    else if (selFig && selFig.el) el = selFig.el;
    else if (selPseudo && selPseudo.el) el = selPseudo.el;
    else if (selIdx.length === 1 && selIdx[0] != null)
      el = document.querySelector('#body [data-edb="' + selIdx[0] + '"]') || document.querySelector('#body [data-bidx="' + selIdx[0] + '"]');
    else if (selRevs.length === 1 && selRevPrimary != null)
      el = document.querySelector('#body .rev-item[data-ridx="' + selRevPrimary + '"]');
    if (!el || !el.closest) return null;
    if (el.classList && el.classList.contains("free-item")) return null;
    var host = el.closest('[data-ckey]');
    if (!host) return null;
    var key = host.getAttribute('data-ckey');
    return key ? { key: key, el: host } : null;
  }
  function selectCanvasOwner(host, ev){
    if (!host) return;
    // 旧式封面：页标题 / 教材定位 / 目标卡（不在 .cover 里，按 cv:title / cv:meta / cv:goals 选中）
    if (host.id === "title" || (host.classList && (host.classList.contains("covermeta") || host.classList.contains("covergoals")))){
      var pCvS = cur();
      if (!pCvS || !isCanvasPage(pCvS.s)) return;
      var kindCv = host.id === "title" ? "cv:title" : (host.classList.contains("covermeta") ? "cv:meta" : "cv:goals");
      selectPseudo(kindCv, host);
      status("封面元素可自由定位：拖动移动 · 手柄缩放 / 旋转 · 工具条调层级 / 居中 · 方向键微调");
      return;
    }
    if (host.closest(".cover") && (host.hasAttribute("data-cf") || host.classList.contains("cover-rule"))){
      selectCover(host.getAttribute("data-cf") || "rule", host);
      return;
    }
    var fg = host.closest("figure.fig[data-fig]");
    if (fg){ selectFig(+fg.getAttribute("data-fig"), fg, ev || {}); return; }
    var rev = host.classList.contains("revbox") ? host.querySelector(".rev-item[data-ridx]") : host.closest(".rev-item");
    if (rev && rev.closest(".revbox")){
      var ri = rev.hasAttribute("data-ridx") ? +rev.getAttribute("data-ridx") : 0;
      selectReveal(ri, rev, ev || {});
      return;
    }
    var ex = host.hasAttribute("data-edx") ? host : host.closest("[data-edx]");
    if (ex && ex.getAttribute("data-edx")){
      selectExtra(ex.getAttribute("data-edx"), ex, ev || {});
      return;
    }
    if (host.classList.contains("task")){ selectPseudo("task", host); return; }
    var root = host.hasAttribute("data-edb") ? host : host.closest("[data-edb]");
    if (root && root.hasAttribute("data-edb")){
      selectBlock(+root.getAttribute("data-edb"), root, ev || {});
      return;
    }
    var br = host.closest("[data-bidx]");
    if (br && br.hasAttribute("data-bidx")) selectBlock(+br.getAttribute("data-bidx"), br, ev || {});
  }
  // ── 自由画布多选：Ctrl / Shift 点选、框选；整组拖动、对齐分布、层级 / 锁定 / 复制 / 删除 ──
  function cvElOfKey(key){
    if (!key) return null;
    var el = document.querySelector('#body [data-ckey="' + key + '"]');
    if (el) return el;
    // 旧式封面的页标题在 #body 之外（#title），统一按 data-ckey 找
    var t = id("title");
    return (t && t.getAttribute && t.getAttribute("data-ckey") === key) ? t : null;
  }
  function cvFlowKeys(keys){
    var out = [];
    (keys || []).forEach(function(k){
      if (!k || k.indexOf("cv:") === 0) return;
      var parts = k.indexOf("+") >= 0 ? k.split("+") : [k];
      parts.forEach(function(p){
        if (p === "widget" || p === "dst-note" || p === "dst-replay") return;
        if (p === "task" || p === "hint2") p = "p:" + p;
        if (out.indexOf(p) < 0) out.push(p);
      });
    });
    return out;
  }
  function clearSingleSelForCvMulti(){
    selIdx = []; selPrimary = null; selAnchor = null;
    selRevs = []; selRevPrimary = null; selPseudo = null; selExtra = null; selFig = null; selCover = null;
    selKeys = []; selPrimaryKey = null; selFree = null; selFreeSet = [];
  }
  function cvSelPoses(){
    var p = cur(); if (!p) return [];
    var m = p.s.canvasPos || {};
    return cvMulti.map(function(k){ return { key: k, pos: m[k] }; }).filter(function(it){ return !!it.pos; });
  }
  function setCvMulti(keys, primary){
    var p = cur(); if (!p || !isCanvasPage(p.s)) return;
    var uniq = [];
    (keys || []).forEach(function(k){
      if (!k) return;
      var ck = k.indexOf("p:") === 0 ? k.slice(2) : k;
      if (uniq.indexOf(ck) < 0) uniq.push(ck);
    });
    if (!uniq.length){ clearSel(); return; }
    if (uniq.length === 1){
      var el1 = cvElOfKey(uniq[0]);
      if (el1){ selectCanvasOwner(el1, {}); return; }
    }
    finishEdit();
    clearSingleSelForCvMulti();
    cvMulti = uniq;
    cvMultiPrimary = (primary && uniq.indexOf(primary) >= 0) ? primary : uniq[0];
    paintSel();
    var bar = id("edBlockBar"); if (bar) bar.style.display = "none";
    var fb = id("edFreeBar"); if (fb) fb.style.display = "none";
    layoutCvMultiBar();
    status("已选中 " + uniq.length + " 个画布元素：可整组拖动 · 对齐 / 分布 / 层级 / 锁定 / 删除（Esc 取消）");
  }
  function toggleCvMultiKey(key, ev){
    var p = cur(); if (!p || !isCanvasPage(p.s) || !key) return;
    if (!cvMulti.length){
      var tg = selectedCanvasEl();
      if (tg){
        cvMulti = [tg.key];
      } else {
        // 没有已有选择：Ctrl+点 就是单选它（下一次 Ctrl+点 才开始多选）
        var elFirst = cvElOfKey(key);
        if (elFirst) selectCanvasOwner(elFirst, ev || {});
        return;
      }
    }
    var at = cvMulti.indexOf(key);
    if (at >= 0) cvMulti.splice(at, 1); else cvMulti.push(key);
    if (!cvMulti.length){ clearSel(); status("已取消选择"); return; }
    if (cvMulti.length === 1){
      var only = cvMulti[0]; cvMulti = []; cvMultiPrimary = null;
      var elOnly = cvElOfKey(only);
      if (elOnly) selectCanvasOwner(elOnly, ev || {});
      return;
    }
    cvMultiPrimary = at < 0 ? key : cvMulti[cvMulti.length - 1];
    finishEdit();
    clearSingleSelForCvMulti();
    paintSel();
    var bar = id("edBlockBar"); if (bar) bar.style.display = "none";
    layoutCvMultiBar();
    status("已选中 " + cvMulti.length + " 个画布元素：可整组拖动 · 对齐 / 分布 / 层级 / 锁定 / 删除（Esc 取消）");
  }
  function layoutCvMultiBar(){
    var mb = id("edCvMultiBar"); if (!mb) return;
    var p = cur();
    if (!editOn || !p || !isCanvasPage(p.s) || cvMulti.length < 2){ mb.style.display = "none"; return; }
    var info = id("edCvMultiInfo");
    if (info) info.textContent = "已选 " + cvMulti.length + " 项";
    var minL = 1e9, minT = 1e9, maxR = -1e9, maxB = -1e9;
    cvMulti.forEach(function(k){
      var el = cvElOfKey(k); if (!el) return;
      var r = el.getBoundingClientRect();
      if (r.width < 1 && r.height < 1) return;
      if (r.left < minL) minL = r.left; if (r.top < minT) minT = r.top;
      if (r.right > maxR) maxR = r.right; if (r.bottom > maxB) maxB = r.bottom;
    });
    if (minL > maxR){ mb.style.display = "none"; return; }
    mb.style.display = "flex";
    var w = mb.offsetWidth || 520, h = mb.offsetHeight || 40;
    var top = minT - h - 10;
    if (top < 50) top = maxB + 8;
    mb.style.left = Math.round(Math.max(206, Math.min(minL, window.innerWidth - w - 12))) + "px";
    mb.style.top = Math.round(top) + "px";
    var lk = id("edCvMultiLock");
    if (lk){
      var its = cvSelPoses();
      lk.textContent = its.length && its.every(function(it){ return it.pos.locked; }) ? "🔓 解锁全部" : "🔓 锁定全部";
    }
  }
  function applyCvPosToDom(key, pos){
    var el = cvElOfKey(key);
    if (el) applyCvStyle(el, pos);
  }
  function cvBatch(kind){
    var p = cur(); if (!p || cvMulti.length < 2) return false;
    var m = p.s.canvasPos || (p.s.canvasPos = {});
    var items = cvSelPoses();
    if (!items.length) return false;
    finishEdit();
    if (kind === "lock"){
      pushUndo();
      var allLocked = items.every(function(it){ return it.pos.locked; });
      items.forEach(function(it){
        it.pos.locked = !allLocked;
        applyCvPosToDom(it.key, it.pos);
      });
      paintSel(); layoutCanvasUI(); layoutCvMultiBar();
      status(allLocked ? ("已解锁 " + items.length + " 个元素") : ("已锁定 " + items.length + " 个元素（解锁后才能继续调整）"));
      return true;
    }
    var movable = items.filter(function(it){ return !it.pos.locked; });
    if (!movable.length){ status("选中的元素都已锁定：先点「解锁全部」"); return true; }
    pushUndo();
    if (kind === "zUp" || kind === "zDown"){
      movable.forEach(function(it){
        it.pos.z = Math.max(0, Math.min(999, (Number(it.pos.z) || 0) + (kind === "zUp" ? 1 : -1)));
        applyCvPosToDom(it.key, it.pos);
      });
      paintSel(); layoutCanvasUI(); layoutCvMultiBar();
      status("已调整 " + movable.length + " 个元素的层级");
      return true;
    }
    var minX = 1e9, minY = 1e9, maxX = -1e9, maxY = -1e9;
    movable.forEach(function(it){
      var o = it.pos, w = Number(o.w) || 0, h = Number(o.h) || 0;
      if (o.x < minX) minX = o.x; if (o.y < minY) minY = o.y;
      if (o.x + w > maxX) maxX = o.x + w; if (o.y + h > maxY) maxY = o.y + h;
    });
    var cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
    var r2 = function(v){ return Math.round(v * 100) / 100; };
    if (kind === "alL" || kind === "alC" || kind === "alR"){
      movable.forEach(function(it){
        var w = Number(it.pos.w) || 0;
        var v = kind === "alL" ? minX : (kind === "alC" ? cx - w / 2 : maxX - w);
        it.pos.x = r2(Math.max(0, Math.min(100 - w, v)));
        applyCvPosToDom(it.key, it.pos);
      });
    } else if (kind === "alT" || kind === "alM" || kind === "alB"){
      movable.forEach(function(it){
        var h = Number(it.pos.h) || 0;
        var v = kind === "alT" ? minY : (kind === "alM" ? cy - h / 2 : maxY - h);
        it.pos.y = r2(Math.max(0, Math.min(100 - h, v)));
        applyCvPosToDom(it.key, it.pos);
      });
    } else if (kind === "distH"){
      if (movable.length < 3){ status("横向等距至少选 3 个元素"); return false; }
      var hs = movable.slice().sort(function(a, b){ return a.pos.x - b.pos.x; });
      var sumW = 0; hs.forEach(function(it){ sumW += Number(it.pos.w) || 0; });
      var gap = (maxX - minX - sumW) / (hs.length - 1);
      var curX = minX;
      hs.forEach(function(it){
        var w = Number(it.pos.w) || 0;
        it.pos.x = r2(Math.max(0, Math.min(100 - w, curX)));
        curX += w + gap;
        applyCvPosToDom(it.key, it.pos);
      });
    } else if (kind === "distV"){
      if (movable.length < 3){ status("纵向等距至少选 3 个元素"); return false; }
      var vs = movable.slice().sort(function(a, b){ return a.pos.y - b.pos.y; });
      var sumH = 0; vs.forEach(function(it){ sumH += Number(it.pos.h) || 0; });
      var gapV = (maxY - minY - sumH) / (vs.length - 1);
      var curY = minY;
      vs.forEach(function(it){
        var h = Number(it.pos.h) || 0;
        it.pos.y = r2(Math.max(0, Math.min(100 - h, curY)));
        curY += h + gapV;
        applyCvPosToDom(it.key, it.pos);
      });
    } else if (kind === "sameW" || kind === "sameH"){
      var pk = (cvMultiPrimary && m[cvMultiPrimary]) ? m[cvMultiPrimary] : movable[0].pos;
      if (kind === "sameW"){
        var tw = Math.max(2, Math.min(100, Number(pk.w) || 10));
        movable.forEach(function(it){
          it.pos.w = r2(tw);
          it.pos.x = Math.max(0, Math.min(100 - tw, Number(it.pos.x) || 0));
          applyCvPosToDom(it.key, it.pos);
        });
      } else {
        var th = Math.max(2, Math.min(100, Number(pk.h) || 10));
        movable.forEach(function(it){
          it.pos.h = r2(th);
          it.pos.y = Math.max(0, Math.min(100 - th, Number(it.pos.y) || 0));
          applyCvPosToDom(it.key, it.pos);
        });
      }
    } else return false;
    paintSel(); layoutCanvasUI(); layoutCvMultiBar(); scheduleSteps();
    status("已对 " + movable.length + " 个元素应用整组操作");
    return true;
  }
  function cvMultiDelete(){
    if (cvMulti.length < 2) return;
    var keys = cvFlowKeys(cvMulti);
    if (!keys.length){ status("选中的元素不支持批量删除"); return; }
    deleteKeySelection(keys);
  }
  function cvMultiCopy(){
    var keys = cvFlowKeys(cvMulti);
    if (!keys.length){ status("选中的元素没有可复制的内容"); return; }
    copyKeysToClip(keys);
  }
  // ── 自由画布属性面板：精确输入 X / Y / 宽 / 高 / 旋转 / 层级 ──
  function layoutCvProps(){
    var panel = id("edCvProps"); if (!panel) return;
    var p = cur();
    var tg = selectedCanvasEl();
    if (!editOn || !p || !isCanvasPage(p.s) || !tg){ panel.style.display = "none"; return; }
    var pos = (p.s.canvasPos || {})[tg.key];
    if (!pos){ panel.style.display = "none"; return; }
    panel.style.display = "block";
    var title = id("edCvPropsTitle");
    if (title) title.textContent = "画布属性 · " + tg.key;
    var setV = function(idn, v){
      var inp = id(idn);
      if (inp && document.activeElement !== inp) inp.value = String(Math.round((Number(v) || 0) * 100) / 100);
    };
    setV("edCvPX", pos.x); setV("edCvPY", pos.y); setV("edCvPW", pos.w); setV("edCvPH", pos.h);
    setV("edCvPRot", pos.rot || 0); setV("edCvPZ", pos.z || 0);
    var lk = id("edCvPLock");
    if (lk) lk.textContent = pos.locked ? "🔓 解锁" : "🔓 锁定";
  }
  function applyCvProps(){
    var p = cur(); if (!p) return;
    var tg = selectedCanvasEl(); if (!tg) return;
    var pos = (p.s.canvasPos || {})[tg.key]; if (!pos) return;
    if (pos.locked){ status("已锁定：先点「🔓 解锁」再改属性"); layoutCvProps(); return; }
    var numv = function(idn, dflt){
      var el = id(idn); var v = el ? parseFloat(el.value) : NaN;
      return isFinite(v) ? v : dflt;
    };
    var w = Math.max(2, Math.min(100, numv("edCvPW", pos.w)));
    var h = Math.max(2, Math.min(100, numv("edCvPH", pos.h)));
    var x = Math.max(0, Math.min(100 - w, numv("edCvPX", pos.x)));
    var y = Math.max(0, Math.min(100 - h, numv("edCvPY", pos.y)));
    var rot = Math.max(-180, Math.min(180, numv("edCvPRot", pos.rot || 0)));
    var z = Math.max(0, Math.min(999, Math.round(numv("edCvPZ", pos.z || 0))));
    if (Math.abs(x - pos.x) < 1e-6 && Math.abs(y - pos.y) < 1e-6 &&
        Math.abs(w - pos.w) < 1e-6 && Math.abs(h - pos.h) < 1e-6 &&
        Math.abs(rot - (pos.rot || 0)) < 1e-6 && z === (pos.z || 0)){
      layoutCvProps();
      return;
    }
    finishEdit(); pushUndo();
    pos.x = Math.round(x * 100) / 100; pos.y = Math.round(y * 100) / 100;
    pos.w = Math.round(w * 100) / 100; pos.h = Math.round(h * 100) / 100;
    pos.rot = Math.round(rot * 10) / 10; pos.z = z;
    applyCvStyle(tg.el, pos); layoutCanvasUI(); updateCvBarBtns(); layoutCvProps(); scheduleSteps();
    status("已更新元素属性：" + pos.w + "% × " + pos.h + "% @ (" + pos.x + "%, " + pos.y + "%)");
  }
  function cvSnapLinesX(excludeKey){
    var xs = [0, 50, 100], p = cur();
    if (!p) return xs;
    var m = p.s.canvasPos || {};
    Object.keys(m).forEach(function(k){
      if (k === excludeKey) return;
      var b = m[k]; if (!b) return;
      var x = Number(b.x) || 0, w = Number(b.w) || 0;
      xs.push(x, x + w / 2, x + w);
    });
    (p.s.free || []).forEach(function(f){
      if (!f) return;
      xs.push(Number(f.x) || 0, (Number(f.x) || 0) + (Number(f.w) || 0) / 2, (Number(f.x) || 0) + (Number(f.w) || 0));
    });
    return xs;
  }
  function cvSnapLinesY(excludeKey){
    var ys = [0, 50, 100], p = cur();
    if (!p) return ys;
    var m = p.s.canvasPos || {};
    Object.keys(m).forEach(function(k){
      if (k === excludeKey) return;
      var b = m[k]; if (!b) return;
      var y = Number(b.y) || 0, h = Number(b.h) || 0;
      ys.push(y, y + h / 2, y + h);
    });
    (p.s.free || []).forEach(function(f){
      if (!f) return;
      ys.push(Number(f.y) || 0, (Number(f.y) || 0) + (Number(f.h) || 0) / 2, (Number(f.y) || 0) + (Number(f.h) || 0));
    });
    return ys;
  }
  function applyCvStyle(el, pos){
    if (!el || !el.style || !pos) return;
    el.style.position = "absolute";
    el.style.left = pos.x + "%";
    el.style.top = pos.y + "%";
    el.style.width = pos.w + "%";
    el.style.height = pos.h + "%";
    el.style.margin = "0";
    el.style.boxSizing = "border-box";
    var rot = Number(pos.rot) || 0;
    el.style.transform = Math.abs(rot) > 0.01 ? ("rotate(" + rot + "deg)") : "";
    if (Number(pos.z)) el.style.zIndex = String(Number(pos.z) | 0);
    el.classList.toggle("canvas-locked", !!pos.locked);
  }
  function layoutCanvasUI(){
    var ui = id("edCvUI"); if (!ui) return;
    if (cvMulti.length){
      ui.style.display = "none";
      layoutCvMultiBar();
      layoutCvProps();
      return;
    }
    var tg = selectedCanvasEl();
    if (!tg || !editOn){ ui.style.display = "none"; layoutCvProps(); return; }
    var p = cur(), pos = p && (p.s.canvasPos || {})[tg.key];
    var pr = freePageRect();
    if (!pos || !pr || pos.locked){ ui.style.display = "none"; layoutCvProps(); layoutCvMultiBar(); return; }
    ui.style.display = "block";
    layoutCvProps();
    var cx = pr.left + ((Number(pos.x) || 0) + (Number(pos.w) || 10) / 2) / 100 * pr.width;
    var cy = pr.top + ((Number(pos.y) || 0) + (Number(pos.h) || 10) / 2) / 100 * pr.height;
    var hw = (Number(pos.w) || 10) / 100 * pr.width / 2;
    var hh = (Number(pos.h) || 10) / 100 * pr.height / 2;
    var rad = (Number(pos.rot) || 0) * Math.PI / 180;
    var cosR = Math.cos(rad), sinR = Math.sin(rad);
    var pt = function(lx, ly){ return { x: cx + lx * cosR - ly * sinR, y: cy + lx * sinR + ly * cosR }; };
    var stem = ui.querySelector(".edFStem");
    if (stem){
      var sm = pt(0, -(hh + 14));
      stem.style.left = Math.round(sm.x - 1) + "px";
      stem.style.top = Math.round(sm.y - 14) + "px";
      stem.style.transform = (Math.abs(Number(pos.rot) || 0) > 0.01) ? ("rotate(" + (Number(pos.rot) || 0) + "deg)") : "";
    }
    Array.prototype.forEach.call(ui.querySelectorAll(".edFHandle"), function(hnd){
      var dir = hnd.getAttribute("data-cvh");
      var q;
      if (dir === "rot") q = pt(0, -(hh + 28));
      else {
        var lx = dir.indexOf("w") >= 0 ? -hw : (dir.indexOf("e") >= 0 ? hw : 0);
        var ly = dir.indexOf("n") >= 0 ? -hh : (dir.indexOf("s") >= 0 ? hh : 0);
        q = pt(lx, ly);
      }
      hnd.style.left = Math.round(q.x - hnd.offsetWidth / 2) + "px";
      hnd.style.top = Math.round(q.y - hnd.offsetHeight / 2) + "px";
    });
  }
  function updateCvBarBtns(){
    var ids = ["edCvRotL","edCvRotR","edCvRot0","edCvZUp","edCvZDown","edCvCenterH","edCvCenterV","edCvLock"];
    var tg = selectedCanvasEl();
    var show = !!tg && editOn;
    ids.forEach(function(x){
      var b = id(x);
      if (b) b.style.display = show ? "" : "none";
    });
    if (!show) return;
    var p = cur(), pos = p && (p.s.canvasPos || {})[tg.key] || {};
    var lk = id("edCvLock");
    if (lk) lk.textContent = pos.locked ? "🔓 解锁" : "🔓 锁定";
  }
  function cvDown(ev){
    if (!editOn || ev.button !== 0) return false;
    var t = ev.target;
    if (!t || !t.closest) return false;
    var p = cur(); if (!p || !isCanvasPage(p.s)) return false;
    if (t.closest("#edBar,#edRail,#edIns,#edText,#edBlockBar,#edMultiBar,#edCvMultiBar,#edCvProps,#edFreeBar,#edFreeUI,#edGrips,#edInsertMenu,#edPasteMenu,#edConvertMenu,#edColorMenu,#edMarkBar,#edCropUI,#edCycleUI")) return false;
    if (editing && editing.el && editing.el.contains(t)) return false;
    var hnd = t.closest("[data-cvh]");
    if (hnd){
      var tg = selectedCanvasEl(); if (!tg) return false;
      var pos = (p.s.canvasPos || {})[tg.key]; if (!pos) return false;
      ev.preventDefault(); ev.stopPropagation();
      if (pos.locked){ status("已锁定：点工具条「🔓 解锁」后再调整"); return true; }
      var dir = hnd.getAttribute("data-cvh");
      var pr = freePageRect(); if (!pr) return false;
      cvDrag = {
        mode: dir === "rot" ? "rot" : "size", handle: dir,
        key: tg.key, el: tg.el, snap: snapshot(),
        startX: ev.clientX, startY: ev.clientY,
        orig: { x: Number(pos.x) || 0, y: Number(pos.y) || 0, w: Number(pos.w) || 10, h: Number(pos.h) || 10, rot: Number(pos.rot) || 0 },
        pr: { left: pr.left, top: pr.top, width: pr.width, height: pr.height }, moved: false
      };
      document.body.classList.add("ed-free-drag");
      return true;
    }
    var host = t.closest("#body [data-ckey], #title[data-ckey]");
    if (!host || !(host.closest("#body") || host.id === "title")) return false;
    if (ev.ctrlKey || ev.metaKey || ev.shiftKey) return false;
    var key = host.getAttribute("data-ckey"); if (!key) return false;
    var pos = (p.s.canvasPos || {})[key]; if (!pos) return false;
    var isMultiHit = cvMulti.length > 1 && cvMulti.indexOf(key) >= 0;
    if (cvMulti.length && !isMultiHit){
      cvMulti = []; cvMultiPrimary = null;
      var cmb0 = id("edCvMultiBar"); if (cmb0) cmb0.style.display = "none";
      paintSel();
    }
    if (pos.locked){
      if (!isMultiHit) selectCanvasOwner(host, ev);
      status("该元素已锁定：在工具条点「🔓 解锁」后才能移动 / 缩放 / 旋转");
      return true;
    }
    var pr = freePageRect(); if (!pr) return false;
    var group = null, origs = null;
    if (isMultiHit){
      var mAll = p.s.canvasPos || {};
      origs = {}; group = [];
      cvMulti.forEach(function(gk){
        var go = mAll[gk]; if (!go || go.locked) return;
        origs[gk] = { x: Number(go.x) || 0, y: Number(go.y) || 0, w: Number(go.w) || 0, h: Number(go.h) || 0 };
        group.push(gk);
      });
      if (group.length < 2){ group = null; origs = null; }
    }
    cvDrag = {
      mode: "move", key: key, el: host, snap: snapshot(),
      group: group, origs: origs,
      startX: ev.clientX, startY: ev.clientY,
      orig: { x: Number(pos.x) || 0, y: Number(pos.y) || 0, w: Number(pos.w) || 10, h: Number(pos.h) || 10, rot: Number(pos.rot) || 0 },
      pr: { left: pr.left, top: pr.top, width: pr.width, height: pr.height },
      moved: false, selected: !!group
    };
    return true;
  }
  function cvMove(ev){
    if (!cvDrag) return false;
    var d = cvDrag, p = cur(); if (!p) return false;
    var pos = (p.s.canvasPos || {})[d.key]; if (!pos) return false;
    var dx = ev.clientX - d.startX, dy = ev.clientY - d.startY;
    if (!d.moved && Math.abs(dx) + Math.abs(dy) < 3) return false;
    if (!d.moved && !d.selected){
      d.selected = true;
      document.body.classList.add("ed-free-drag");
      selectCanvasOwner(d.el, ev);
    }
    d.moved = true;
    var pr = d.pr;
    var dxp = dx / pr.width * 100, dyp = dy / pr.height * 100;
    var o = d.orig;
    clearGuides();
    if (d.mode === "rot"){
      var cx = pr.left + (o.x + o.w / 2) / 100 * pr.width;
      var cy = pr.top + (o.y + o.h / 2) / 100 * pr.height;
      var ang = Math.atan2(ev.clientY - cy, ev.clientX - cx) * 180 / Math.PI + 90;
      if (ev.shiftKey) ang = Math.round(ang / 15) * 15;
      ang = Math.round(ang * 10) / 10;
      while (ang > 180) ang -= 360;
      while (ang < -180) ang += 360;
      pos.rot = ang;
      applyCvStyle(d.el, pos); layoutCanvasUI(); updateCvBarBtns();
      status("旋转：" + Math.round(ang) + "°（按住 Shift 每 15° 吸附）");
      ev.preventDefault();
      return true;
    }
    if (d.mode === "move"){
      var nx = o.x + dxp, ny = o.y + dyp;
      var xs = [nx, nx + o.w / 2, nx + o.w], bestX = null;
      cvSnapLinesX(d.key).forEach(function(c){
        xs.forEach(function(v){
          var dd = c - v;
          if (Math.abs(dd) <= FREE_SNAP_PCT && (!bestX || Math.abs(dd) < Math.abs(bestX.d))) bestX = { d: dd, g: c };
        });
      });
      if (bestX){ nx += bestX.d; showGuide("v", bestX.g); }
      var ys = [ny, ny + o.h / 2, ny + o.h], bestY = null;
      cvSnapLinesY(d.key).forEach(function(c){
        ys.forEach(function(v){
          var dd = c - v;
          if (Math.abs(dd) <= FREE_SNAP_PCT && (!bestY || Math.abs(dd) < Math.abs(bestY.d))) bestY = { d: dd, g: c };
        });
      });
      if (bestY){ ny += bestY.d; showGuide("h", bestY.g); }
      if (d.group && d.origs){
        // 多选整组移动：先按主元素吸附得到总位移，再限制在页面内，整组一起平移
        var fdx = nx - o.x, fdy = ny - o.y;
        var minDx = -1e9, maxDx = 1e9, minDy = -1e9, maxDy = 1e9;
        d.group.forEach(function(gk){
          var og = d.origs[gk]; if (!og) return;
          minDx = Math.max(minDx, -og.x); maxDx = Math.min(maxDx, 100 - og.w - og.x);
          minDy = Math.max(minDy, -og.y); maxDy = Math.min(maxDy, 100 - og.h - og.y);
        });
        fdx = Math.max(minDx, Math.min(maxDx, fdx));
        fdy = Math.max(minDy, Math.min(maxDy, fdy));
        d.group.forEach(function(gk){
          var og = d.origs[gk]; if (!og) return;
          var gp = p.s.canvasPos[gk]; if (!gp) return;
          gp.x = Math.round((og.x + fdx) * 100) / 100;
          gp.y = Math.round((og.y + fdy) * 100) / 100;
          var gel = cvElOfKey(gk);
          if (gel) applyCvStyle(gel, gp);
        });
        layoutCanvasUI(); layoutCvMultiBar();
        status("位置：" + d.group.length + " 个元素整体移动（松开保存）");
        ev.preventDefault();
        return true;
      }
      pos.x = Math.round(Math.max(0, Math.min(100 - o.w, nx)) * 100) / 100;
      pos.y = Math.round(Math.max(0, Math.min(100 - o.h, ny)) * 100) / 100;
      applyCvStyle(d.el, pos); layoutCanvasUI(); updateCvBarBtns();
      status("位置：" + pos.x.toFixed(1) + "% , " + pos.y.toFixed(1) + "%（松开保存）");
      ev.preventDefault();
      return true;
    }
    // 缩放：把手柄位移换到元素本地坐标（与自由图形一致，支持旋转后缩放）
    var h0 = d.handle || "";
    var hx = h0.indexOf("e") >= 0 ? 1 : (h0.indexOf("w") >= 0 ? -1 : 0);
    var hy = h0.indexOf("s") >= 0 ? 1 : (h0.indexOf("n") >= 0 ? -1 : 0);
    var rad = (o.rot || 0) * Math.PI / 180;
    var cosR = Math.cos(rad), sinR = Math.sin(rad);
    var ldx = dxp * cosR + dyp * sinR;
    var ldy = -dxp * sinR + dyp * cosR;
    var nw = Math.max(2, o.w + hx * ldx);
    var nh = Math.max(2, o.h + hy * ldy);
    var clx = hx * (nw - o.w) / 2, cly = hy * (nh - o.h) / 2;
    var cgx = clx * cosR - cly * sinR, cgy = clx * sinR + cly * cosR;
    var ncx = (o.x + o.w / 2) + cgx, ncy = (o.y + o.h / 2) + cgy;
    if (Math.abs(o.rot) < 0.01){
      if (hx !== 0){
        var ex = ncx + hx * nw / 2, bx = null;
        cvSnapLinesX(d.key).forEach(function(c){
          var dd = c - ex;
          if (Math.abs(dd) <= FREE_SNAP_PCT && (!bx || Math.abs(dd) < Math.abs(bx.d))) bx = { d: dd, g: c };
        });
        if (bx){ nw = Math.max(2, nw + hx * bx.d); ncx += bx.d / 2; showGuide("v", bx.g); }
      }
      if (hy !== 0){
        var ey = ncy + hy * nh / 2, by = null;
        cvSnapLinesY(d.key).forEach(function(c){
          var dd = c - ey;
          if (Math.abs(dd) <= FREE_SNAP_PCT && (!by || Math.abs(dd) < Math.abs(by.d))) by = { d: dd, g: c };
        });
        if (by){ nh = Math.max(2, nh + hy * by.d); ncy += by.d / 2; showGuide("h", by.g); }
      }
    }
    nw = Math.min(100, nw); nh = Math.min(100, nh);
    pos.w = Math.round(nw * 100) / 100;
    pos.h = Math.round(nh * 100) / 100;
    pos.x = Math.round(Math.max(0, Math.min(100 - nw, ncx - nw / 2)) * 100) / 100;
    pos.y = Math.round(Math.max(0, Math.min(100 - nh, ncy - nh / 2)) * 100) / 100;
    applyCvStyle(d.el, pos); layoutCanvasUI(); updateCvBarBtns();
    status("尺寸：" + pos.w.toFixed(1) + "% × " + pos.h.toFixed(1) + "%（松开保存）");
    ev.preventDefault();
    return true;
  }
  function cvUp(ev){
    if (!cvDrag) return false;
    var d = cvDrag; cvDrag = null;
    document.body.classList.remove("ed-free-drag");
    clearGuides();
    if (d.moved){
      undo.push(d.snap);
      if (undo.length > 60) undo.shift();
      redo.length = 0;
      markDirty();
      cvSup = true;
      setTimeout(function(){ cvSup = false; }, 0);
      layoutCanvasUI(); updateCvBarBtns(); layoutCvMultiBar(); scheduleSteps();
      status(d.group
        ? ("已保存 " + d.group.length + " 个元素的位置（可继续整组拖动 / 对齐 / 调层级，Esc 取消选择）")
        : "已保存位置（可在工具条微调层级 / 旋转 / 居中，或再点「恢复流式布局」）");
    }
    return true;
  }
  function cvAct(kind){
    var p = cur(); if (!p) return;
    var tg = selectedCanvasEl(); if (!tg) return;
    var m = p.s.canvasPos || (p.s.canvasPos = {});
    var pos = m[tg.key]; if (!pos) return;
    if (kind === "lock"){
      finishEdit(); pushUndo();
      pos.locked = !pos.locked;
      applyCvStyle(tg.el, pos); layoutCanvasUI(); updateCvBarBtns(); markDirty();
      status(pos.locked ? "已锁定：不能再拖动 / 缩放 / 旋转（点「解锁」恢复）" : "已解锁");
      return;
    }
    if (pos.locked){ status("已锁定：点工具条「🔓 解锁」后再调整"); return; }
    finishEdit(); pushUndo();
    var rot = Number(pos.rot) || 0;
    if (kind === "rotL") rot -= 15;
    else if (kind === "rotR") rot += 15;
    else if (kind === "rot0") rot = 0;
    if (kind === "rotL" || kind === "rotR" || kind === "rot0"){
      while (rot > 180) rot -= 360;
      while (rot < -180) rot += 360;
      pos.rot = Math.round(rot * 10) / 10;
    } else if (kind === "zUp"){
      pos.z = Math.min(999, (Number(pos.z) || 0) + 1);
    } else if (kind === "zDown"){
      pos.z = Math.max(0, (Number(pos.z) || 0) - 1);
    } else if (kind === "centerH"){
      pos.x = Math.round((100 - (Number(pos.w) || 10)) / 2 * 100) / 100;
    } else if (kind === "centerV"){
      pos.y = Math.round((100 - (Number(pos.h) || 10)) / 2 * 100) / 100;
    }
    applyCvStyle(tg.el, pos); layoutCanvasUI(); updateCvBarBtns(); markDirty();
    if (kind === "rotL" || kind === "rotR" || kind === "rot0") status("旋转：" + Math.round(Number(pos.rot) || 0) + "°");
    else if (kind === "zUp" || kind === "zDown") status("层级：" + (Number(pos.z) || 0));
    else if (kind === "centerH") status("已水平居中");
    else if (kind === "centerV") status("已垂直居中");
  }
  function freeDown(ev){
    if (!editOn || ev.button !== 0) return false;
    var t = ev.target;
    if (!t || !t.closest) return false;
    if (t.closest("#edFreeBar,#edCvUI,#edCvMultiBar,#edCvProps,#edBar,#edRail,#edIns,#edText,#edBlockBar,#edMultiBar,#edInsertMenu,#edPasteMenu,#edConvertMenu,#edColorMenu,#edMarkBar,#edCropUI,#edCycleUI")) return false;
    if (ev.ctrlKey || ev.metaKey || ev.shiftKey) return false;   // 多选点选交给 click
    var hnd = t.closest("[data-fh]");
    if (hnd && selFree != null && freeSelIndices().length === 1){
      var fH = freeSelected(); if (!fH) return false;
      if (fH.locked){ status("已锁定：先在工具条解锁再操作"); return true; }
      freeDrag = {
        mode: hnd.getAttribute("data-fh") === "rot" ? "rot" : "size",
        handle: hnd.getAttribute("data-fh"),
        idx: selFree, snap: snapshot(),
        startX: ev.clientX, startY: ev.clientY,
        orig: { x: +fH.x, y: +fH.y, w: +fH.w, h: +fH.h, rot: +fH.rot || 0 },
        moved: false, pr: freePageRect(),
        el: document.querySelector('#body .free-item[data-free="' + selFree + '"]')
      };
      document.body.classList.add("ed-free-drag");
      return true;
    }
    var fr = t.closest(".free-item[data-free]");
    if (!fr || !fr.closest("#body")) return false;
    if (editing && editing.el && editing.el.contains(t)) return false;
    var idx = +fr.getAttribute("data-free");
    var f = freeList()[idx];
    if (!f) return false;
    if (f.locked){
      var beforeL = freeSelIndices();
      if (beforeL.indexOf(idx) < 0 || !isSameFreeGroup(beforeL)) selectFree(idx, fr, {});
      status("已锁定：点工具条「🔒 解锁」后才能移动 / 缩放 / 旋转");
      return true;
    }
    var before = freeSelIndices();
    if (before.indexOf(idx) < 0) selectFree(idx, fr, {});
    var groupIdxs = freeSelIndices().filter(function(i){ return !isFreeLocked(i); });
    if (!groupIdxs.length){ status("选中的自由图形已锁定"); return true; }
    var groupOrigs = [], els = [];
    groupIdxs.forEach(function(gi){
      var it = freeList()[gi];
      if (!it) return;
      groupOrigs.push({ i: gi, x: +it.x, y: +it.y, w: +it.w, h: +it.h });
      els.push(document.querySelector('#body .free-item[data-free="' + gi + '"]'));
    });
    if (!groupOrigs.length) return false;
    freeDrag = {
      mode: "move", idx: idx, idxs: groupIdxs, groupOrigs: groupOrigs, els: els,
      multi: groupOrigs.length > 1, snap: snapshot(),
      startX: ev.clientX, startY: ev.clientY,
      moved: false, pr: freePageRect()
    };
    document.body.classList.add("ed-free-drag");
    return true;
  }
  function freeMove(ev){
    if (!freeDrag) return;
    var d = freeDrag;
    var p = cur(), f = p && (p.s.free || [])[d.idx];
    if (!f) return;
    var pr = d.pr || freePageRect();
    if (!pr || !pr.width || !pr.height) return;
    var dx = ev.clientX - d.startX, dy = ev.clientY - d.startY;
    if (!d.moved && Math.abs(dx) + Math.abs(dy) < 3) return;
    d.moved = true;
    var dxp = dx / pr.width * 100, dyp = dy / pr.height * 100;
    var o = d.orig;
    clearGuides();
    if (d.mode === "rot"){
      var cx = pr.left + (o.x + o.w / 2) / 100 * pr.width;
      var cy = pr.top + (o.y + o.h / 2) / 100 * pr.height;
      var ang = Math.atan2(ev.clientY - cy, ev.clientX - cx) * 180 / Math.PI + 90;
      if (ev.shiftKey) ang = Math.round(ang / 15) * 15;
      ang = Math.round(ang * 10) / 10;
      while (ang > 180) ang -= 360;
      while (ang < -180) ang += 360;
      f.rot = ang;
      paintFreeElStyle(d.el, f);
      layoutFreeUI(); layoutFreeBar(); scheduleSteps();
      status("旋转：" + Math.round(ang) + "°（按住 Shift 每 15° 吸附）");
      ev.preventDefault();
      return;
    }
    if (d.mode === "move"){
      var go = d.groupOrigs || [];
      var minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
      go.forEach(function(g){
        minX = Math.min(minX, g.x); minY = Math.min(minY, g.y);
        maxX = Math.max(maxX, g.x + g.w); maxY = Math.max(maxY, g.y + g.h);
      });
      if (!isFinite(minX)) return;
      var gw = maxX - minX, gh = maxY - minY;
      var nx = minX + dxp, ny = minY + dyp;
      var exIdxs = d.idxs || [d.idx];
      var xs = [nx, nx + gw / 2, nx + gw];
      var candX = freeSnapLinesX(exIdxs), bestX = null;
      candX.forEach(function(c){
        xs.forEach(function(v){
          var dd = c - v;
          if (Math.abs(dd) <= FREE_SNAP_PCT && (!bestX || Math.abs(dd) < Math.abs(bestX.d))) bestX = { d: dd, g: c };
        });
      });
      if (bestX){ nx += bestX.d; showGuide("v", bestX.g); }
      var ys = [ny, ny + gh / 2, ny + gh];
      var candY = freeSnapLinesY(exIdxs), bestY = null;
      candY.forEach(function(c){
        ys.forEach(function(v){
          var dd = c - v;
          if (Math.abs(dd) <= FREE_SNAP_PCT && (!bestY || Math.abs(dd) < Math.abs(bestY.d))) bestY = { d: dd, g: c };
        });
      });
      if (bestY){ ny += bestY.d; showGuide("h", bestY.g); }
      nx = Math.max(0, Math.min(100 - gw, nx));
      ny = Math.max(0, Math.min(100 - gh, ny));
      var shiftX = nx - minX, shiftY = ny - minY;
      var flist = freeList();
      go.forEach(function(g, gi){
        var it = flist[g.i]; if (!it) return;
        it.x = freeRound(g.x + shiftX, 2);
        it.y = freeRound(g.y + shiftY, 2);
        var ee = (d.els || [])[gi] || document.querySelector('#body .free-item[data-free="' + g.i + '"]');
        paintFreeElStyle(ee, it);
      });
      layoutFreeUI(); layoutFreeBar(); scheduleSteps();
      ev.preventDefault();
      return;
    }
    // 缩放：把手柄位移换到元素本地坐标（考虑旋转）
    var h0 = d.handle || "";
    var hx = h0.indexOf("e") >= 0 ? 1 : (h0.indexOf("w") >= 0 ? -1 : 0);
    var hy = h0.indexOf("s") >= 0 ? 1 : (h0.indexOf("n") >= 0 ? -1 : 0);
    var rad = (o.rot || 0) * Math.PI / 180;
    var cosR = Math.cos(rad), sinR = Math.sin(rad);
    var ldx = dxp * cosR + dyp * sinR;
    var ldy = -dxp * sinR + dyp * cosR;
    var nw = Math.max(3, o.w + hx * ldx);
    var nh = Math.max(3, o.h + hy * ldy);
    var clx = hx * (nw - o.w) / 2, cly = hy * (nh - o.h) / 2;
    var cgx = clx * cosR - cly * sinR;
    var cgy = clx * sinR + cly * cosR;
    var ocx = o.x + o.w / 2, ocy = o.y + o.h / 2;
    var ncx = ocx + cgx, ncy = ocy + cgy;
    // 未旋转时对拖动的那条边做吸附（页面边缘 / 中线 / 其他元素边线）
    if (Math.abs(o.rot) < 0.01){
      if (hx !== 0){
        var ex = ncx + hx * nw / 2;
        var cx2 = freeSnapLinesX(d.idx), bx = null;
        cx2.forEach(function(c){
          var dd = c - ex;
          if (Math.abs(dd) <= FREE_SNAP_PCT && (!bx || Math.abs(dd) < Math.abs(bx.d))) bx = { d: dd, g: c };
        });
        if (bx){ nw = Math.max(3, nw + hx * bx.d); ncx += bx.d / 2; showGuide("v", bx.g); }
      }
      if (hy !== 0){
        var ey = ncy + hy * nh / 2;
        var cy2 = freeSnapLinesY(d.idx), by = null;
        cy2.forEach(function(c){
          var dd = c - ey;
          if (Math.abs(dd) <= FREE_SNAP_PCT && (!by || Math.abs(dd) < Math.abs(by.d))) by = { d: dd, g: c };
        });
        if (by){ nh = Math.max(3, nh + hy * by.d); ncy += by.d / 2; showGuide("h", by.g); }
      }
    }
    nw = Math.min(100, nw); nh = Math.min(100, nh);
    f.w = freeRound(nw, 2); f.h = freeRound(nh, 2);
    f.x = freeRound(Math.max(0, Math.min(100 - nw, ncx - nw / 2)), 2);
    f.y = freeRound(Math.max(0, Math.min(100 - nh, ncy - nh / 2)), 2);
    paintFreeElStyle(d.el, f);
    layoutFreeUI(); layoutFreeBar(); scheduleSteps();
    ev.preventDefault();
  }
  function freeUp(ev){
    if (!freeDrag) return;
    var d = freeDrag;
    freeDrag = null;
    document.body.classList.remove("ed-free-drag");
    clearGuides();
    if (d.moved){
      undo.push(d.snap);
      if (undo.length > 60) undo.shift();
      redo.length = 0;
      markDirty();
      freeSup = true;
      setTimeout(function(){ freeSup = false; }, 0);
      var f = freeList()[d.idx];
      if (f){
        if (d.mode === "rot") status("已旋转：" + Math.round(Number(f.rot) || 0) + "°（按住 Shift 每 15° 吸附）");
        else if (d.mode === "size") status("已缩放自由图形（旋转为 0 时自动吸附对齐）");
        else if (d.multi) status("已整组移动 " + ((d.groupOrigs || []).length) + " 个自由图形（自动吸附对齐）");
        else status("已移动自由图形（自动吸附对齐）");
      }
    }
    layoutFreeUI(); layoutFreeBar(); layoutSteps();
  }
  function deleteSelected(){
    if (selCover){ status("封面文字不能删除；不需要就在右栏「封面信息」里清空"); return; }
    var p = cur(); if (!p) return;
    if (selPseudo && String(selPseudo.kind || "").indexOf("cv:") === 0){
      status("封面元素不能删除；不需要可在右栏属性里清空对应内容");
      return;
    }
    if (cvMulti.length > 1){ cvMultiDelete(); return; }
    if (selFree != null){ deleteFreeSelected(); return; }
    // 统一多选：一次删掉选中的所有元素
    if (selKeys.length){ deleteKeySelection(selKeys.slice()); return; }
    // 删页级插图
    if (selFig){ deleteFig(); return; }
    // 删整件元素：置空方式来自注册表（null / emptyList / emptyText）
    if (selExtra && selExtra.kind === "embed"){
      finishEdit(); pushUndo();
      p.s.embed = null;
      renumberSlide(p.s);
      clearSel();
      relayout(E.pageIndex());
      status("已删除外部教具（可用「＋插入 → 外部教具」再加回来）");
      return;
    }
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
      ids.forEach(function(ridx){
        if (ridx >= 0 && ridx < list.length){
          cvRemapAfterDrop(p.s, "r:", ridx);
          list.splice(ridx, 1);
        }
      });
      renumberSlide(p.s);
      clearSel();
      relayout(E.pageIndex());
      status("已删除 " + ids.length + " 条揭示");
      return;
    }
    if (!selIdx.length) return;
    var blocks = p.s.blocks || [];
    var ids = selIdx.slice().sort(function(a, b){ return b - a; });
    finishEdit();
    pushUndo();
    ids.forEach(function(bi){
      if (bi >= 0 && bi < blocks.length){
        cvRemapAfterDrop(p.s, "b:", bi);
        blocks.splice(bi, 1);
      }
    });
    clearSel();
    relayout(E.pageIndex());
    status("已删除 " + ids.length + " 块" + (blocks.length ? "" : "（本页正文已清空，可用「＋插入」再加内容）"));
  }
  // 统一多选删除：正文块 / 揭示卡 / 插图按索引从大到小删，整件元素 / 伪元素按注册表置空
  function deleteKeySelection(keys){
    var p = cur(); if (!p) return;
    var bs = [], rs = [], fs = [], extras = [], pseudos = [];
    keys.forEach(function(k){
      if (k.indexOf("b:") === 0) bs.push(+k.slice(2));
      else if (k.indexOf("r:") === 0) rs.push(+k.slice(2));
      else if (k.indexOf("f:") === 0) fs.push(+k.slice(2));
      else if (k.indexOf("p:") === 0) pseudos.push(k.slice(2));
      else extras.push(k === "embed" ? "embed" : k.slice(2));
    });
    var blocks = p.s.blocks || [];
    finishEdit();
    pushUndo();
    bs.sort(function(a, b){ return b - a; }).forEach(function(bi){
      if (bi >= 0 && bi < blocks.length){ cvRemapAfterDrop(p.s, "b:", bi); blocks.splice(bi, 1); }
    });
    var revs = p.s.reveal || [];
    rs.sort(function(a, b){ return b - a; }).forEach(function(ri){
      if (ri >= 0 && ri < revs.length){ cvRemapAfterDrop(p.s, "r:", ri); revs.splice(ri, 1); }
    });
    var figs = p.s.figures || [];
    fs.sort(function(a, b){ return b - a; }).forEach(function(fi){
      if (fi >= 0 && fi < figs.length){ cvRemapAfterDrop(p.s, "f:", fi); figs.splice(fi, 1); }
    });
    extras.forEach(function(kind){
      if (kind === "embed"){ p.s.embed = null; return; }
      var m = EX_META[kind] || {};
      if (!m.data) return;
      if (m.del === "null") p.s[m.data] = null;
      else if (m.del === "emptyText") p.s[m.data] = "";
      else p.s[m.data] = [];
      if (m.step) p.s[m.step] = 0;
    });
    pseudos.forEach(function(kind){
      if (kind === "task") p.s.do = "";
    });
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    status("已删除选中的 " + keys.length + " 个元素");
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
    // 旧式封面页标题：就地改字
    if (selPseudo && selPseudo.el && selPseudo.kind === "cv:title"){
      startTitle(selPseudo.el, null);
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
    setVisualStyle(el, blkStyleCss({ scale: p.s[k.scale], font: p.s[k.font] }));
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
  // ── 页级插图：图注 / 大小 / 位置 / 换图 / 显示步号 / 删除 ──
  function figureData(){
    var p = cur();
    if (!p || !selFig) return null;
    return (p.s.figures || [])[selFig.i] || null;
  }
  function moveFigToStep(i, desired){
    var p = cur(); if (!p) return;
    var arr = p.s.figures || [];
    var f = arr[i]; if (!f) return;
    finishEdit(); pushUndo();
    f.step = desired | 0;
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    reselectFig(i);
    status("插图已设为第 " + (f.step | 0) + " 步（位置不变，可与其他元素同号同时出现）");
  }
  // 找元素当前在正文里的位置：它前面最后一个内容块的下标（最前返回 -1）
  function stageAnchorOf(el){
    if (!el) return -1;
    var roots = document.querySelectorAll("#body [data-bidx]");
    var last = -1;
    for (var i = 0; i < roots.length; i++){
      var r = roots[i];
      try {
        if (r.compareDocumentPosition(el) & Node.DOCUMENT_POSITION_FOLLOWING)
          last = Math.max(last, +r.getAttribute("data-bidx"));
      } catch(e){}
    }
    return last;
  }
  function moveFigVertical(dir){
    var p = cur(); if (!p || !selFig) return;
    var i = selFig.i, f = (p.s.figures || [])[i]; if (!f) return;
    var blocks = (p.s.blocks || []).length;
    var curSlot = (typeof f.afterBlock === "number" && f.afterBlock >= -1) ? (f.afterBlock | 0) : stageAnchorOf(selFig.el);
    var next = curSlot + dir;
    if (next < -1 || next > blocks - 1){
      status(dir < 0 ? "已经在最上面" : "已经在最下面");
      return;
    }
    finishEdit(); pushUndo();
    f.afterBlock = next;
    var layF = String(f.layout || "right").toLowerCase();
    if (layF === "right" || layF === "left") f.layout = "bottom";
    clearSel();
    relayout(E.pageIndex());
    reselectFig(i);
    var where = next < 0 ? "最前" : "第 " + (next + 1) + " 个内容块之后";
    status("插图已" + (dir < 0 ? "上移" : "下移") + " → " + where + "（步号不变）");
  }
  function moveEmbedVertical(dir){
    var p = cur(); if (!p || !p.s.embed) return;
    var el = document.querySelector('#body [data-edx="embed"]');
    if (!el) return;
    var blocks = (p.s.blocks || []).length;
    var emb = p.s.embed;
    var curSlot = (typeof emb.afterBlock === "number" && emb.afterBlock >= -1) ? (emb.afterBlock | 0) : stageAnchorOf(el);
    var next = curSlot + dir;
    if (next < -1 || next > blocks - 1){
      status(dir < 0 ? "已经在最上面" : "已经在最下面");
      return;
    }
    finishEdit(); pushUndo();
    emb.afterBlock = next;
    var layE = String(emb.layout || "bottom").toLowerCase();
    if (layE === "right" || layE === "left") emb.layout = "bottom";
    clearSel();
    relayout(E.pageIndex());
    var el2 = document.querySelector('#body [data-edx="embed"]');
    if (el2) selectExtra("embed", el2, {});
    var whereE = next < 0 ? "最前" : "第 " + (next + 1) + " 个内容块之后";
    status("外部教具已" + (dir < 0 ? "上移" : "下移") + " → " + whereE + "（步号不变）");
  }
  function moveEmbedToStep(desired){
    var p = cur(); if (!p || !p.s.embed) return;
    finishEdit(); pushUndo();
    p.s.embed.step = desired | 0;
    renumberSlide(p.s);
    clearSel();
    relayout(E.pageIndex());
    var el = document.querySelector('[data-edx="embed"]');
    if (el) selectExtra("embed", el, {});
    status("外部教具已设为第 " + (p.s.embed.step | 0) + " 步（位置不变，可与其他元素同号同时出现）");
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
    cvRemapAfterDrop(p.s, "f:", selFig.i);
    arr.splice(selFig.i, 1);
    clearSel();
    rerenderFig("已删除这张插图");
  }
  // 自由图片（C# 文件对话框选完图片后回调）
  window.__novaEdApplyFreeImg = function(idx, data, name){
    var p = cur(); if (!p) return;
    var f = (p.s.free || [])[idx];
    if (!f || !data) return;
    finishEdit(); pushUndo();
    f.kind = "image";
    f.img = data;
    if (String(f.fit || "").toLowerCase() !== "contain") f.fit = "cover";
    rerenderFreeSelect(idx, "已设置自由图片" + (name ? "：" + name : "") + "（双击可换图 · 工具条可切换 裁剪 / 完整）");
  };
  // 分栏容器栏内图片（C# 文件对话框选完图片后回调）
  window.__novaEdApplyColImg = function(bi, ci, data, name){
    var p = cur(); if (!p) return;
    var b = (p.s.blocks || [])[bi];
    if (!b || String(b.type || "").toLowerCase() !== "cols") return;
    var cols = b.columns || [];
    var col = cols[ci]; if (!col || !data) return;
    finishEdit(); pushUndo();
    col.img = data;
    relayout(E.pageIndex());
    selectBlock(bi, blockFirstEl(bi), {});
    status("已设置第 " + (ci + 1) + " 栏图片（再点 🖼 可换图 · 点 🚫 可移除）");
  };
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
      step: 0,
    };
    renumberSlide(p.s);
    relayout(E.pageIndex());
    status("已插入外部教具（" + p.s.embed.caption + "）：保存后随课件单文件带走 · 点角标设显示步号");
  };
  window.__novaEdDeleteEmbed = function(){
    var p = cur(); if (!p || !p.s.embed) return;
    finishEdit(); pushUndo();
    delete p.s.embed;
    renumberSlide(p.s);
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
  // 拖拽调整任意元素的显示顺序：所有元素都走统一的 flow items（与上下箭头同一套 key 表）
  function flowItemsForDrag(){
    var flow = window.__novaFlow;
    if (!flow || !flow.items) return [];
    return flow.items.filter(function(it){ return it && it.el && it.el.getBoundingClientRect; });
  }
  function gripDraggedItem(it, dragSet){
    if (!it || !it.keys || !dragSet) return false;
    for (var i = 0; i < it.keys.length; i++) if (dragSet[it.keys[i]]) return true;
    return false;
  }
  function gripPointerDown(ev){
    var g = ev.target && ev.target.closest ? ev.target.closest(".edGrip") : null;
    if (!g || !editOn) return;
    ev.preventDefault(); ev.stopPropagation();
    var key = g.getAttribute("data-lkey");
    if (!key) return;
    var items = flowItemsForDrag();
    var hit = null;
    for (var i = 0; i < items.length; i++){
      if ((items[i].keys || [])[0] === key){ hit = items[i]; break; }
    }
    if (!hit) return;
    // 多选状态下拖动其中任意一项：整组一起搬（顺序不变，步号不变）
    var multi = selKeys.length > 0 && selKeys.indexOf(key) >= 0;
    var dragKeys = multi ? selKeys.slice() : hit.keys.slice();
    var dragSet = {};
    dragKeys.forEach(function(k){ dragSet[k] = 1; });
    gdrag = { key: key, keys: hit.keys.slice(), dragKeys: dragKeys, dragSet: dragSet, multi: multi,
              el: hit.el, gripEl: g, gripTop: parseFloat(g.style.top) || 0, y0: ev.clientY };
    g.classList.add("on");
    document.body.classList.add("ed-moveblock");
  }
  function gripDropPos(ev, gd){
    var items = flowItemsForDrag();
    var pos = 0;
    for (var n = 0; n < items.length; n++){
      var it = items[n];
      if (!it.el || !gd) continue;
      if (gripDraggedItem(it, gd.dragSet)) continue;
      var r = it.el.getBoundingClientRect();
      if (r.width < 1 && r.height < 1) continue;
      if (ev.clientY > r.top + r.height / 2) pos++;
    }
    return pos;
  }
  function gripPointerMove(ev){
    if (!gdrag) return;
    if (gdrag.gripEl) gdrag.gripEl.style.top = Math.round(gdrag.gripTop + (ev.clientY - gdrag.y0)) + "px";
    var items = flowItemsForDrag();
    var y = null;
    for (var n = 0; n < items.length; n++){
      var it = items[n];
      if (!it.el || gripDraggedItem(it, gdrag.dragSet)) continue;
      var r = it.el.getBoundingClientRect();
      if (r.width < 1 && r.height < 1) continue;
      if (ev.clientY < r.top + r.height / 2){ y = r.top - 4; break; }
    }
    if (y == null){
      var lastR = null;
      for (var k = items.length - 1; k >= 0; k--){
        if (items[k].el && !gripDraggedItem(items[k], gdrag.dragSet)){ lastR = items[k].el.getBoundingClientRect(); break; }
      }
      if (lastR) y = lastR.bottom + 4;
    }
    var bodyEl = id("body");
    showLine(bodyEl ? bodyEl.getBoundingClientRect() : null, y);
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
    scheduleGrips();
    var p = cur(); if (!p) return;
    var flow = window.__novaFlow;
    if (!flow || !flow.groups) return;
    var groups = flow.groups.map(function(g0){ return g0.slice(); });
    var draggedGroups = [], remain = [];
    groups.forEach(function(grp){
      if (grp.some(function(k){ return !!g.dragSet[k]; })) draggedGroups.push(grp);
      else remain.push(grp);
    });
    if (!draggedGroups.length) return;
    var pos = gripDropPos(ev, g);
    var ins = Math.max(0, Math.min(pos, remain.length));
    var finalGroups = remain.slice(0, ins).concat(draggedGroups, remain.slice(ins));
    var flat = [];
    finalGroups.forEach(function(grp){ grp.forEach(function(k){ flat.push(k); }); });
    if (flat.join("|") === (flow.order || []).join("|")){ scheduleGrips(); return; }
    finishEdit(); pushUndo();
    p.s.layout = flat;
    var keepSel = g.multi ? selKeys.slice() : null;
    var keepPk = selPrimaryKey;
    clearSel();
    relayout(E.pageIndex());
    if (keepSel){
      setKeySelection(keepSel, keepPk, { silent: true });
      layoutBlockBar();
    }
    status(g.multi
      ? ("已整组拖动调整顺序（共 " + keepSel.length + " 个元素，步号不变）")
      : ("已拖动调整顺序（现在排第 " + (ins + 1) + " 位，步号不变）"));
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
                '<i>' + cnt + ' 页 · ' + (all[k].c.minutes || 0) + '′</i>' +
                '<button class="edCycEdit" title="修改教学环节（名称 / 分钟 / 顺序 / 增删）">✎</button></div>';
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
    Array.prototype.forEach.call(rail.querySelectorAll(".edCycEdit"), function(b){
      b.onclick = function(ev){ ev.stopPropagation(); openCycleModal(); };
    });
    var now = rail.querySelector(".edP.now");
    if (now && now.scrollIntoView) now.scrollIntoView({ block: "nearest" });
  }

  // ── 教学环节管理：改名 / 分钟 / 排序 / 增删 / 页面跨环节移动 ──
  function nextCycleId(){
    var ids = {};
    (D.cycles || []).forEach(function(c){ if (c && c.id) ids[c.id] = 1; });
    var n = (D.cycles || []).length + 1;
    while (ids["c" + n]) n++;
    return "c" + n;
  }
  function globalIndexForSlide(slide){
    var all = pages();
    for (var k = 0; k < all.length; k++) if (all[k].s === slide) return k;
    return 0;
  }
  function openCycleModal(){
    finishEdit();
    var ui = id("edCycleUI"); if (!ui) return;
    ui.style.display = "flex";
    paintCycleModal();
  }
  function closeCycleModal(){
    var ui = id("edCycleUI"); if (ui) ui.style.display = "none";
  }
  function paintCycleModal(){
    var ui = id("edCycleUI"); if (!ui) return;
    var list = D.cycles || [];
    var host = ui.querySelector(".edCycList"); if (!host) return;
    host.innerHTML = list.map(function(c, ci){
      var cnt = (c.slides || []).length;
      return '<div class="edCycRow" data-ci="' + ci + '">' +
        '<b>环节 ' + (ci + 1) + '</b>' +
        '<input class="edCycName" data-ci="' + ci + '" type="text" maxlength="24" value="' + attr(c.label || "") + '" placeholder="环节名称">' +
        '<input class="edCycMin" data-ci="' + ci + '" type="number" min="0" max="180" step="1" value="' + (c.minutes || 0) + '" title="环节分钟数">' +
        '<span class="edCycCnt">' + cnt + ' 页</span>' +
        '<button data-ca="up" data-ci="' + ci + '"' + (ci === 0 ? ' disabled' : '') + ' title="上移环节">↑</button>' +
        '<button data-ca="down" data-ci="' + ci + '"' + (ci === list.length - 1 ? ' disabled' : '') + ' title="下移环节">↓</button>' +
        '<button data-ca="addpage" data-ci="' + ci + '" title="在本环节末尾新增一页">＋页</button>' +
        '<button data-ca="del" data-ci="' + ci + '" class="danger"' + (list.length <= 1 ? ' disabled' : '') + ' title="删除环节（其中的页并入相邻环节，不丢页）">删除</button>' +
        '</div>';
    }).join("");
    Array.prototype.forEach.call(host.querySelectorAll(".edCycName"), function(inp){
      inp.onchange = function(){
        var ci = +inp.getAttribute("data-ci");
        var c = (D.cycles || [])[ci]; if (!c) return;
        var nv = inp.value.trim().slice(0, 24) || "课堂环节";
        if (nv === (c.label || "")) return;
        finishEdit(); pushUndo();
        c.label = nv;
        paintRail(); paintIns();
        status("已修改环节名称：" + nv);
      };
    });
    Array.prototype.forEach.call(host.querySelectorAll(".edCycMin"), function(inp){
      inp.onchange = function(){
        var ci = +inp.getAttribute("data-ci");
        var c = (D.cycles || [])[ci]; if (!c) return;
        var nv = Math.max(0, Math.min(180, parseInt(inp.value, 10) || 0));
        if (nv === (c.minutes || 0)) return;
        finishEdit(); pushUndo();
        c.minutes = nv;
        paintRail(); paintIns();
        status("已修改环节分钟：" + nv + " 分钟");
      };
    });
    Array.prototype.forEach.call(host.querySelectorAll("[data-ca]"), function(b){
      b.onclick = function(){ cycleAct(b.getAttribute("data-ca"), +b.getAttribute("data-ci")); };
    });
  }
  function cycleAct(act, ci){
    var list = D.cycles || [];
    var c = list[ci]; if (!c) return;
    if (act === "up" || act === "down"){
      var to = act === "up" ? ci - 1 : ci + 1;
      if (to < 0 || to >= list.length) return;
      var curSlide = (cur() || {}).s;
      finishEdit(); pushUndo();
      list[ci] = list[to]; list[to] = c;
      relayout(curSlide ? globalIndexForSlide(curSlide) : 0);
      paintCycleModal();
      status("已调整环节顺序（环节 " + (to + 1) + "）");
    } else if (act === "del"){
      if (list.length <= 1){ status("至少保留一个教学环节"); return; }
      var cs = (cur() || {}).s;
      var slides = (c.slides || []).slice();
      var target = list[ci - 1] || list[ci + 1];
      finishEdit(); pushUndo();
      if (target) target.slides = (target.slides || []).concat(slides);
      list.splice(ci, 1);
      relayout(cs ? globalIndexForSlide(cs) : 0);
      paintCycleModal();
      status("已删除环节「" + (c.label || "") + "」" + (slides.length ? ("，其中 " + slides.length + " 页已并入相邻环节") : ""));
    } else if (act === "addpage"){
      finishEdit(); pushUndo();
      c.slides = c.slides || [];
      var blank = { title: "新页面", blocks: [], type: "generic", do: "", minutes: 5, core: false, cut: 0 };
      c.slides.push(blank);
      closeCycleModal();
      relayout(globalIndexForSlide(blank));
      status("已在环节「" + (c.label || "") + "」末尾新增一页");
    }
  }
  function addCycle(){
    finishEdit(); pushUndo();
    var list = D.cycles || (D.cycles = []);
    var blank = { title: "新页面", blocks: [], type: "generic", do: "", minutes: 5, core: false, cut: 0 };
    list.push({ id: nextCycleId(), label: "新环节", minutes: 5, slides: [blank] });
    relayout(globalIndexForSlide(blank));
    paintCycleModal();
    status("已新增教学环节「新环节」：可在卡片里改名 / 改分钟，或点「＋页」继续加页");
  }
  // ── 自由画布实验：把本页全部流式元素测量成页面百分比矩形（可恢复） ──
  function canvasLeafKeyEl(node){
    if (!node || node.nodeType !== 1 || !node.classList) return "";
    // 旧式封面（is-cover）：页标题 / 教材定位 / 目标卡也可自由定位
    if (node.id === "title") return "cv:title";
    if (node.classList.contains("covermeta")) return "cv:meta";
    if (node.classList.contains("covergoals")) return "cv:goals";
    // 封面自由排版：封面各行（cv:<data-cf>）与分割线（cv:rule）独立定位
    if (node.closest && node.closest(".cover")){
      if (node.classList.contains("cover-rule")) return "cv:rule";
      if (node.hasAttribute && node.hasAttribute("data-cf")) return "cv:" + node.getAttribute("data-cf");
    }
    if (node.classList.contains("revbox")){
      var ri = node.querySelector(".rev-item[data-ridx]");
      return ri ? ("r:" + ri.getAttribute("data-ridx")) : "";
    }
    if (node.classList.contains("embedbox")) return "embed";
    if (node.classList.contains("fig") && node.hasAttribute("data-fig")) return "f:" + node.getAttribute("data-fig");
    if (node.hasAttribute("data-bidx") && !node.classList.contains("q-grid")) return "b:" + node.getAttribute("data-bidx");
    if (node.classList.contains("widget")) return "widget";
    var edx = node.getAttribute("data-edx");
    if (edx) return edx === "embed" ? "embed" : ("x:" + edx);
    return "";
  }
  function canvasKeyEl(el){
    if (!el || !el.classList) return "";
    if (el.classList.contains("task")) return "task";
    if (el.classList.contains("hint2")) return "hint2";
    if (el.classList.contains("q-grid")){
      var keys = [];
      Array.prototype.forEach.call(el.querySelectorAll("[data-bidx], figure.fig[data-fig], .embedbox"), function(c){
        var k = canvasLeafKeyEl(c);
        if (k && keys.indexOf(k) < 0) keys.push(k);
      });
      return keys.length ? keys.join("+") : "";
    }
    var k0 = canvasLeafKeyEl(el);
    if (k0) return k0;
    if (el.classList.contains("dst-note")) return "dst-note";
    if (el.classList.contains("dst-replay")) return "dst-replay";
    return "";
  }
  // 把当前页（已是当前渲染状态）的元素测量成页面百分比矩形；供「转为自由画布」与整课批量转换共用
  function measureCanvasMapForCurrent(){
    var p = cur(); if (!p) return { err: "没有页面" };
    var s = p.s;
    var isCv = isCoverPage(s);
    var pw = id("pagewrap");
    var pr = pw ? pw.getBoundingClientRect() : null;
    if (!pr || pr.width < 10 || pr.height < 10) return { err: "页面尺寸异常，无法转换" };
    var bodyEl = id("body");
    if (!bodyEl) return { err: "页面内容尚未就绪，请稍后再试" };
    var round2 = function(v){ return Math.round(v * 100) / 100; };
    var clampN = function(v, lo, hi){ return Math.max(lo, Math.min(hi, v)); };
    var map = {}, measured = 0, isCvLegacy = false;
    // 封面页：测量封面各行（品牌 / 版本 / 章节 / 节号 / 课题 / 课时 / 单位 / 水印 / 分割线），
    // 转为自由排版后每行都能直接拖动定位
    var nodesForMeasure = [];
    if (isCv){
      var coverEl = bodyEl.querySelector(".cover[data-cover]");
      isCvLegacy = !coverEl;
      if (coverEl) nodesForMeasure = Array.prototype.slice.call(coverEl.querySelectorAll("[data-cf], .cover-rule"));
      else {
        // 旧式封面（is-cover）：标题在 #body 之外；教材定位 / 目标条 / 目标卡 / 正文块都在 #body 里
        var titleEl0 = id("title");
        if (titleEl0) nodesForMeasure.push(titleEl0);
        Array.prototype.forEach.call(bodyEl.children, function(el){ if (el && el.classList) nodesForMeasure.push(el); });
      }
    } else {
      nodesForMeasure = Array.prototype.slice.call(bodyEl.children);
    }
    nodesForMeasure.forEach(function(el){
      if (!el || !el.classList) return;
      if (el.classList.contains("freelayer")) return;
      var key = canvasKeyEl(el);
      if (!key) return;
      var r = el.getBoundingClientRect();
      if (r.width < 1 && r.height < 1) return;
      var w = clampN(round2(r.width / pr.width * 100), 2, 100);
      var h = clampN(round2(r.height / pr.height * 100), 2, 100);
      map[key] = {
        x: clampN(round2((r.left - pr.left) / pr.width * 100), 0, 100 - w),
        y: clampN(round2((r.top - pr.top) / pr.height * 100), 0, 100 - h),
        w: w,
        h: h
      };
      measured++;
    });
    if (!measured) return { err: isCv ? "封面上没有可自由排版的元素" : "本页没有可转换的内容" };
    return { map: map, measured: measured, isCv: isCv, isCvLegacy: isCvLegacy };
  }
  function toggleCanvasMode(){
    var p = cur(); if (!p) return;
    var s = p.s;
    var isCanvas = String(s.layoutMode || "").toLowerCase() === "canvas";
    var isCv = isCoverPage(s);
    if (isCanvas){
      finishEdit(); pushUndo();
      s.layoutMode = "";
      relayout(E.pageIndex());
      status(isCv
        ? "已恢复封面模板排版（原自由位置保留，可再点「封面自由排版」重新进入或重新测量）"
        : "已恢复流式布局（原 canvasPos 保留，可再次转为自由画布重新测量）");
      return;
    }
    var m = measureCanvasMapForCurrent();
    if (m.err){ status(m.err); return; }
    var isCvLegacy = m.isCvLegacy;
    finishEdit(); pushUndo();
    s.canvasPos = m.map;
    s.layoutMode = "canvas";
    relayout(E.pageIndex());
    status(isCv
      ? (isCvLegacy
        ? "旧式封面已进入自由排版：直接拖动页标题 / 教材定位 / 目标条 / 目标卡摆放位置，手柄可缩放旋转；再点按钮恢复原排版"
        : "封面已进入自由排版：直接拖动封面各行移动位置（品牌 / 版本 / 章节 / 节号 / 课题 / 课时 / 单位 / 水印 / 分割线），A−A＋ 调字号，自由图形照常叠加；再点按钮恢复封面模板")
      : "已转为自由画布：测量并锁定 " + m.measured + " 个元素（正文 / 图 / 揭示 / 整件元素）· 可拖动 / 缩放 / 旋转 / 多选对齐 · 再点按钮恢复流式");
  }
  // 整课自由排版：把所有页面一次转成自由画布（已经是自由画布的页保留原版式）；
  // 若整课都已经是自由画布，再点则全部恢复流式/模板排版（canvasPos 保留，可再次进入）
  function convertAllPagesCanvas(){
    var all = pages(); if (!all.length) return;
    finishEdit();
    var idx0 = E.pageIndex();
    var allCanvas = all.every(function(it){ return String(it.s.layoutMode || "").toLowerCase() === "canvas"; });
    if (allCanvas){
      pushUndo();
      all.forEach(function(it){ if (it && it.s) it.s.layoutMode = ""; });
      goTo(idx0); relayout(idx0);
      status("整课已恢复流式 / 模板排版（" + all.length + " 页，原自由位置保留，可再点「整课自由画布」重新进入）");
      return;
    }
    pushUndo();
    var done = 0, skipped = 0;
    for (var i = 0; i < all.length; i++){
      goTo(i);
      var p = cur(); if (!p) continue;
      if (String(p.s.layoutMode || "").toLowerCase() === "canvas"){ done++; continue; }
      var m = measureCanvasMapForCurrent();
      if (!m || !m.map){ skipped++; continue; }
      p.s.canvasPos = m.map;
      p.s.layoutMode = "canvas";
      done++;
    }
    goTo(idx0);
    relayout(idx0);
    status("整课已转为自由画布：" + done + " 页" + (skipped ? ("，" + skipped + " 页无内容已跳过") : "") +
           "（每页可单独恢复，版式在 yaml 内容更新时保留）");
  }
  function movePageToCycle(targetCi){
    var p = cur(); if (!p) return;
    var list = D.cycles || [];
    var tc = list[targetCi]; if (!tc) return;
    if (targetCi === p.ci) return;
    var moved = p.s, src = p.c;
    finishEdit(); pushUndo();
    src.slides.splice(p.si, 1);
    tc.slides = tc.slides || [];
    tc.slides.push(moved);
    if ((src.slides || []).length === 0){
      var atS = list.indexOf(src);
      if (atS >= 0) list.splice(atS, 1);
    }
    relayout(globalIndexForSlide(moved));
    status("已把本页移到环节「" + (tc.label || "") + "」末尾");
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
    var cycOpts = (D.cycles || []).map(function(c, ci){
      return '<option value="' + ci + '"' + (ci === p.ci ? ' selected' : '') + '>环节 ' + (ci + 1) + ' · ' + esc(c.label || "课堂环节") + '</option>';
    }).join("");
    ins.innerHTML =
      '<h4>本页属性</h4>' +
      '<label>标题</label><input id="edTitle" type="text" value="' + attr(s.title || "") + '">' +
      '<label>教学环节（本页所属）</label><select id="edPageCycle">' + cycOpts + '</select>' +
      '<div class="mini"><button id="edCycleMgr">管理教学环节（名称 / 分钟 / 增删）…</button></div>' +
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
    var pcSel = id("edPageCycle");
    if (pcSel) pcSel.onchange = function(){ movePageToCycle(+pcSel.value); };
    var cmBtn = id("edCycleMgr");
    if (cmBtn) cmBtn.onclick = function(){ openCycleModal(); };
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

    var cbBtn = id("edCanvasBtn");
    if (cbBtn){
      var isCvP = isCoverPage(s);
      var isCvCanvas = String(s.layoutMode || "").toLowerCase() === "canvas";
      cbBtn.textContent = isCvCanvas ? (isCvP ? "恢复封面排版" : "恢复流式布局") : (isCvP ? "封面自由排版" : "转为自由画布");
      cbBtn.title = isCvP
        ? "封面自由排版：把封面各行变成可拖动定位（位置保存在 canvasPos），再点恢复封面模板"
        : "把本页正文块 / 图 / 揭示 / 整件元素从流式排版转为按百分比自由定位，再点可恢复流式";
    }
    var cabBtn = id("edCanvasAllBtn");
    if (cabBtn){
      var allPgCv = pages();
      var allCvNow = allPgCv.length > 0 && allPgCv.every(function(it){ return String(it.s.layoutMode || "").toLowerCase() === "canvas"; });
      cabBtn.textContent = allCvNow ? "整课恢复流式" : "整课自由画布";
      cabBtn.title = allCvNow
        ? "整课都是自由画布：点一下把所有页恢复为流式 / 模板排版（原自由位置保留）"
        : "整课所有页面一次转为自由画布（已转换的页保留原版式；每页仍可单独恢复）";
    }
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

    // 分栏容器：双击栏内小标题 / 正文 / 图注就地修改
    if (t === "cols"){
      var cellC = atom && atom.closest ? atom.closest("[data-col-f]") : null;
      if (!cellC && ev && ev.target && ev.target.closest) cellC = ev.target.closest("[data-col-f]");
      var colElC = cellC && cellC.closest ? cellC.closest("[data-col]") : null;
      if (!cellC || !colElC){ status("双击栏内文字可直接修改；栏右上角 🖼 加图 / 🎨 换色 / ✕ 删栏"); return; }
      var ciC = +colElC.getAttribute("data-col");
      var fldC = cellC.getAttribute("data-col-f");
      var colC = (b.columns || [])[ciC]; if (!colC) return;
      if (fldC === "title"){
        cellC.innerHTML = rich(colC.title || "");
        beginEdit(cellC, function(v){ colC.title = v; }, ev, true);
      } else if (fldC === "caption"){
        cellC.textContent = colC.caption || "";
        beginEdit(cellC, function(v){ colC.caption = v.trim(); }, ev, true);
      } else {
        cellC.innerHTML = rich(colC.text || "");
        beginEdit(cellC, function(v){ colC.text = v; }, ev, false);
      }
      return;
    }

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
    if (marqueeSup){ marqueeSup = false; ev.preventDefault(); ev.stopPropagation(); return; }
    if (freeSup){ freeSup = false; ev.preventDefault(); ev.stopPropagation(); return; }
    if (coverSup){ coverSup = false; ev.preventDefault(); ev.stopPropagation(); return; }
    if (cvSup){ cvSup = false; ev.preventDefault(); ev.stopPropagation(); return; }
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
    // 顶栏 / 右栏 / 浮动工具条 / 弹出菜单 / 强调色条 / 拖动柄：不算「点空白」，别把选中清掉
    if (t.closest("#edBar,#edRail,#edIns,#edText,#edBlockBar,#edMultiBar,#edFreeBar,#edFreeUI,#edCvUI,#edCvMultiBar,#edCvProps,#edGrips,#edInsertMenu,#edPasteMenu,#edConvertMenu,#edColorMenu,#edMarkBar,#edCropUI,#edCycleUI")) return;
    if (editing && editing.el && editing.el.contains(t)) return;   // 正在改这块：交给浏览器原生编辑
    // 自由画布页：点画布元素 Ctrl / Shift 多选；点空白处退出多选；点已选中的成员保持多选（方便对齐）
    var cvHostClick = t.closest("[data-ckey]");
    var pCvNow = cur();
    if (cvHostClick && pCvNow && isCanvasPage(pCvNow.s) && !cvHostClick.closest(".free-item")){
      var cvKeyClick = cvHostClick.getAttribute("data-ckey");
      if (ev.ctrlKey || ev.metaKey || ev.shiftKey){
        ev.preventDefault(); ev.stopPropagation();
        toggleCvMultiKey(cvKeyClick, ev);
        return;
      }
      if (cvMulti.length > 1 && cvMulti.indexOf(cvKeyClick) >= 0){
        ev.preventDefault(); ev.stopPropagation();
        return;
      }
      if (cvMulti.length){
        cvMulti = []; cvMultiPrimary = null;
        var cmbC = id("edCvMultiBar"); if (cmbC) cmbC.style.display = "none";
        paintSel();
      }
      // 旧式封面的页标题 / 教材定位 / 目标卡：直接进入画布选中（页标题在 #body 之外，别落到下面的流程）
      if (cvKeyClick === "cv:title" || cvKeyClick === "cv:meta" || cvKeyClick === "cv:goals"){
        ev.preventDefault(); ev.stopPropagation();
        selectCanvasOwner(cvHostClick, ev);
        return;
      }
    }
    // 自由画布元素（自由图形 / 文本框）：单击选中；Ctrl / Shift 点选多选
    var frClick = t.closest(".free-item[data-free]");
    if (frClick && frClick.closest("#body")){
      ev.preventDefault(); ev.stopPropagation();
      var fiClick = +frClick.getAttribute("data-free");
      if (ev.ctrlKey || ev.metaKey || ev.shiftKey) toggleFreeSel(fiClick, ev);
      else selectFree(fiClick, frClick, ev);
      return;
    }
    // 分栏容器每栏右上角的 加图 / 换色 / 删栏 按钮
    var colBtn = t.closest("[data-col-act]");
    if (colBtn){
      ev.preventDefault(); ev.stopPropagation();
      var hostCols = colBtn.closest("[data-edb]");
      if (hostCols) colAct(colBtn.getAttribute("data-col-act"), +hostCols.getAttribute("data-edb"), +colBtn.getAttribute("data-col"));
      return;
    }
    // Ctrl / Shift 点选：跨类型时进入统一多选（纯块 / 纯揭示卡走各自原来的多选逻辑）
    var tKey = keyOfFlowTarget(t);
    if (tKey && tryToggleMulti(tKey, ev)){ ev.preventDefault(); ev.stopPropagation(); return; }
    // 页级插图：单击选中（改大小 / 位置 / 图注 / 换图）
    var fg = t.closest("figure.fig[data-fig]");
    if (fg){
      ev.preventDefault(); ev.stopPropagation();
      selectFig(+fg.getAttribute("data-fig"), fg, ev);
      return;
    }
    // 封面某一行：单击选中（调字号 / 双击改字）；自由排版下分割线也可选中拖动
    var cvd = t.closest("[data-cf], .cover-rule");
    if (cvd && cvd.closest(".cover")){
      var cvField = cvd.getAttribute("data-cf") || "rule";
      var pCv = cur();
      if (cvField === "rule" && !(pCv && isCoverPage(pCv.s) && String(pCv.s.layoutMode || "").toLowerCase() === "canvas")) return;
      ev.preventDefault(); ev.stopPropagation();
      selectCover(cvField, cvd);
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
  // Ctrl / Shift 点选跨类型元素：进入统一多选（纯块 / 纯揭示卡仍沿用老的多选逻辑）
  function tryToggleMulti(key, ev){
    if (!(ev.ctrlKey || ev.metaKey || ev.shiftKey)) return false;
    key = canonFlowKey(key);
    var curKeys = selectionKeysNow();
    var allBlocks = key.indexOf("b:") === 0 && curKeys.every(function(k){ return k.indexOf("b:") === 0; });
    var allRevs = key.indexOf("r:") === 0 && curKeys.every(function(k){ return k.indexOf("r:") === 0; });
    if (allBlocks || allRevs) return false;
    var base = curKeys.slice();
    var at = base.indexOf(key);
    if (ev.shiftKey && !ev.ctrlKey && !ev.metaKey && base.length){
      // Shift：按当前页面排版顺序从最后一个选中项连选到这一项
      var order = selectableFlowItems().map(function(it){ return it.key; });
      var a = order.indexOf(base[base.length - 1]), b = order.indexOf(key);
      if (a >= 0 && b >= 0){
        var lo = Math.min(a, b), hi = Math.max(a, b);
        setKeySelection(order.slice(lo, hi + 1), key);
        return true;
      }
    }
    if (at >= 0) base.splice(at, 1); else base.push(key);
    setKeySelection(base, key);
    return true;
  }
  // ── 框选：从页面空白处按住拖出矩形，选中范围内的任意元素（Ctrl+A 全选、Esc 取消） ──
  function marqueeAllowed(t){
    if (!editOn || !t || !t.closest) return false;
    if (t.closest("#edBar,#edRail,#edIns,#edText,#edBlockBar,#edMultiBar,#edCvMultiBar,#edCvProps,#edFreeBar,#edFreeUI,#edCvUI,#edInsertMenu,#edPasteMenu,#edConvertMenu,#edColorMenu,#edMarkBar,#edGrips,#edLine,#edSteps,#edMarquee,#edCropUI,#edCycleUI")) return false;
    if (t.closest(".widget,.col-ed,[data-col-act],.cover,[data-cf],.covermeta,.covergoals")) return false;
    if (t.closest(".free-item,.freelayer")) return false;
    if (t.closest("canvas.geocv")) return false;
    if (editing && editing.el && editing.el.contains(t)) return false;
    if (!t.closest("#stage")) return false;
    return true;
  }
  function marqueeDown(ev){
    if (!editOn || ev.button !== 0 || ev.ctrlKey || ev.metaKey) return false;
    if (!marqueeAllowed(ev.target)) return false;
    var p = cur();
    if (p && isCoverPage(p.s)) return false;
    marquee = { x0: ev.clientX, y0: ev.clientY, active: false };
    document.body.classList.add("ed-marqueeing");
    return false;
  }
  function marqueeMove(ev){
    if (!marquee) return false;
    var dx = ev.clientX - marquee.x0, dy = ev.clientY - marquee.y0;
    if (!marquee.active && Math.abs(dx) < 5 && Math.abs(dy) < 5) return false;
    marquee.active = true;
    var el = id("edMarquee");
    if (el){
      el.style.display = "block";
      el.style.left = Math.round(Math.min(marquee.x0, ev.clientX)) + "px";
      el.style.top = Math.round(Math.min(marquee.y0, ev.clientY)) + "px";
      el.style.width = Math.round(Math.abs(dx)) + "px";
      el.style.height = Math.round(Math.abs(dy)) + "px";
    }
    ev.preventDefault();
    return true;
  }
  function marqueeUp(ev){
    if (!marquee) return false;
    var m = marquee;
    marquee = null;
    document.body.classList.remove("ed-marqueeing");
    var el = id("edMarquee");
    if (el) el.style.display = "none";
    if (!m.active) return false;
    marqueeSup = true;
    setTimeout(function(){ marqueeSup = false; }, 0);
    var l = Math.min(m.x0, ev.clientX), t = Math.min(m.y0, ev.clientY);
    var r = l + Math.abs(ev.clientX - m.x0), b = t + Math.abs(ev.clientY - m.y0);
    // 框选里只要有自由画布图形，优先选中这些图形（叠加层在最上面）
    var freeHits = [];
    Array.prototype.forEach.call(document.querySelectorAll('#body .free-item[data-free]'), function(fel){
      var rr = fel.getBoundingClientRect();
      if (rr.width < 2 && rr.height < 2) return;
      if (rr.right < l || rr.left > r || rr.bottom < t || rr.top > b) return;
      var fi = +fel.getAttribute('data-free');
      if (freeHits.indexOf(fi) < 0) freeHits.push(fi);
    });
    if (freeHits.length){
      freeHits = expandFreeGroups(freeHits);
      selectFreeMulti(freeHits, freeHits[0]);
      return true;
    }
    // 自由画布页：框选范围内的画布元素（正文 / 图 / 揭示 / 整件 / 封面行）进入画布多选
    var pMq = cur();
    if (pMq && isCanvasPage(pMq.s)){
      var cvHits = [];
      var cvNodesMq = Array.prototype.slice.call(document.querySelectorAll('#body [data-ckey]'));
      var tMq = id("title");
      if (tMq && tMq.getAttribute("data-ckey")) cvNodesMq.push(tMq);
      cvNodesMq.forEach(function(cel){
        var ck = cel.getAttribute('data-ckey'); if (!ck || cvHits.indexOf(ck) >= 0) return;
        var rr = cel.getBoundingClientRect();
        if (rr.width < 2 && rr.height < 2) return;
        if (rr.right < l || rr.left > r || rr.bottom < t || rr.top > b) return;
        cvHits.push(ck);
      });
      if (!cvHits.length){ clearSel(); status("框选范围内没有元素"); return true; }
      setCvMulti(cvHits, cvHits[0]);
      return true;
    }
    var its = selectableFlowItems();
    var keys = [];
    its.forEach(function(it){
      if (!it.el || !it.el.getBoundingClientRect) return;
      var rr = it.el.getBoundingClientRect();
      if (rr.width < 2 && rr.height < 2) return;
      if (rr.right < l || rr.left > r || rr.bottom < t || rr.top > b) return;
      keys.push(it.key);
    });
    if (!keys.length){ clearSel(); status("框选范围内没有元素"); }
    else setKeySelection(keys, keys[0]);
    return true;
  }
  // 双击：进入就地改字（块正文 / 交互件文字 / 页标题）
  function onDblClick(ev){
    if (!editOn) return;
    var t = ev.target;
    if (!t || !t.closest) return;
    if (t.closest("#edBar,#edRail,#edIns,#edText,#edBlockBar,#edMultiBar,#edCvMultiBar,#edCvProps,#edFreeBar,#edFreeUI,#edCvUI,#edGrips,#edInsertMenu,#edPasteMenu,#edConvertMenu,#edColorMenu,#edMarkBar,#edCropUI")) return;
    if (t.closest(".col-ed")) return;
    if (editing && editing.el && editing.el.contains(t)) return;
    // 自由画布元素：双击改文字
    var frDbl = t.closest(".free-item[data-free]");
    if (frDbl && frDbl.closest("#body")){
      ev.preventDefault(); ev.stopPropagation();
      var fiD = +frDbl.getAttribute("data-free");
      selectFree(fiD, frDbl, ev);
      freeStartText(fiD, ev);
      return;
    }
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
    cvRemapBeforeInsert(p.s, "b:", at);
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
      '<button id="edCycleBtn" title="修改教学环节：名称 / 分钟 / 顺序 / 增删 / 页面归属">教学环节</button>' +
      '<button id="edCanvasBtn" title="把本页正文块 / 图 / 揭示 / 整件元素 / 封面行转为按百分比自由定位，再点可恢复流式 / 模板排版">转为自由画布</button>' +
      '<button id="edCanvasAllBtn" title="整课所有页面一次转为自由画布（已转换的页保留原版式）；整课都是自由画布时再点全部恢复流式 / 模板排版">整课自由画布</button>' +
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
    id("edCycleBtn").onclick = openCycleModal;
    id("edCanvasBtn").onclick = toggleCanvasMode;
    id("edCanvasAllBtn").onclick = convertAllPagesCanvas;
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
      var cycUiK = id("edCycleUI");
      if (cycUiK && cycUiK.style.display === "flex"){
        if (ev.key === "Escape"){ ev.preventDefault(); ev.stopPropagation(); closeCycleModal(); }
        return;
      }
      if (cropState){
        if (ev.key === "Escape"){ ev.preventDefault(); ev.stopPropagation(); closeFreeCrop(); status("已取消裁剪"); return; }
        if (ev.key === "Enter"){ ev.preventDefault(); ev.stopPropagation(); applyFreeCrop(); return; }
        return;
      }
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
      // 自由画布：方向键微调选中的画布元素（多选整组移动；Shift 加速）
      if (!selFree && !ev.ctrlKey && !ev.metaKey && !ev.altKey &&
          (ev.key === "ArrowLeft" || ev.key === "ArrowRight" || ev.key === "ArrowUp" || ev.key === "ArrowDown")){
        var pKeyN = cur();
        var cvKeysN = cvMulti.length ? cvMulti.slice() : (selectedCanvasEl() ? [selectedCanvasEl().key] : []);
        if (pKeyN && isCanvasPage(pKeyN.s) && cvKeysN.length){
          var mN = pKeyN.s.canvasPos || {};
          var movableCv = cvKeysN.filter(function(k){ return mN[k] && !mN[k].locked; });
          if (!movableCv.length){
            ev.preventDefault(); ev.stopPropagation();
            status("选中的画布元素已锁定：先点「解锁」再移动");
            return;
          }
          ev.preventDefault(); ev.stopPropagation();
          finishEdit(); pushUndo();
          var stepCv = ev.shiftKey ? 2 : 0.5;
          var dxCv = ev.key === "ArrowLeft" ? -stepCv : (ev.key === "ArrowRight" ? stepCv : 0);
          var dyCv = ev.key === "ArrowUp" ? -stepCv : (ev.key === "ArrowDown" ? stepCv : 0);
          movableCv.forEach(function(k){
            var o = mN[k]; if (!o) return;
            o.x = Math.round(Math.max(0, Math.min(100 - (Number(o.w) || 0), (Number(o.x) || 0) + dxCv)) * 100) / 100;
            o.y = Math.round(Math.max(0, Math.min(100 - (Number(o.h) || 0), (Number(o.y) || 0) + dyCv)) * 100) / 100;
            applyCvPosToDom(k, o);
          });
          layoutCanvasUI(); updateCvBarBtns(); layoutCvMultiBar(); scheduleSteps();
          status("已微调画布元素位置" + (movableCv.length > 1 ? ("（" + movableCv.length + " 个一起移动）") : "") + "（Shift + 方向键加速）");
          return;
        }
      }
      // 选中自由图形：方向键微调位置（多选时整组一起动；Shift 加速）
      if (selFree != null && !ev.ctrlKey && !ev.metaKey && !ev.altKey &&
          (ev.key === "ArrowLeft" || ev.key === "ArrowRight" || ev.key === "ArrowUp" || ev.key === "ArrowDown")){
        var idxsN = freeSelIndices();
        if (idxsN.length){
          ev.preventDefault(); ev.stopPropagation();
          var movableN = idxsN.filter(function(i){ return !isFreeLocked(i); });
          if (!movableN.length){ status("选中的自由图形已锁定：点工具条「🔒 解锁」后再移动"); return; }
          finishEdit(); pushUndo();
          var stepN = ev.shiftKey ? 2 : 0.5;
          var dxN = ev.key === "ArrowLeft" ? -stepN : (ev.key === "ArrowRight" ? stepN : 0);
          var dyN = ev.key === "ArrowUp" ? -stepN : (ev.key === "ArrowDown" ? stepN : 0);
          var listN = freeList();
          movableN.forEach(function(fi){
            var ft = listN[fi]; if (!ft) return;
            ft.x = Math.max(0, Math.min(100 - ft.w, freeRound(ft.x + dxN, 2)));
            ft.y = Math.max(0, Math.min(100 - ft.h, freeRound(ft.y + dyN, 2)));
            paintFreeElStyle(document.querySelector('#body .free-item[data-free="' + fi + '"]'), ft);
          });
          layoutFreeUI(); layoutFreeBar(); scheduleSteps();
          status("已微调位置" + (movableN.length > 1 ? ("（" + movableN.length + " 个图形一起移动）") : "") + "（Shift + 方向键加速）");
          return;
        }
      }
      if ((ev.ctrlKey || ev.metaKey) && String(ev.key).toLowerCase() === "g" && selFree != null){
        ev.preventDefault();
        if (ev.shiftKey) freeUngroupSelected(); else freeGroupSelected();
        return;
      }
      if ((ev.ctrlKey || ev.metaKey) && String(ev.key).toLowerCase() === "a"){
        ev.preventDefault(); ev.stopPropagation();
        var pSelA = cur();
        if (pSelA && isCanvasPage(pSelA.s)){
          var cvAllA = [];
          var cvNodesA = Array.prototype.slice.call(document.querySelectorAll('#body [data-ckey]'));
          var tA = id("title");
          if (tA && tA.getAttribute("data-ckey")) cvNodesA.push(tA);
          cvNodesA.forEach(function(cel){
            var ka = cel.getAttribute('data-ckey');
            if (ka && cvAllA.indexOf(ka) < 0) cvAllA.push(ka);
          });
          if (!cvAllA.length){ status("这一页没有可选元素"); return; }
          if (cvAllA.length === 1) selectCanvasOwner(cvElOfKey(cvAllA[0]), {});
          else setCvMulti(cvAllA, cvAllA[0]);
          return;
        }
        var itsA = selectableFlowItems();
        if (!itsA.length){ status("这一页没有可选元素"); return; }
        var ksA = itsA.map(function(it){ return it.key; });
        setKeySelection(ksA, ksA[0]);
        return;
      }
      if ((ev.ctrlKey || ev.metaKey) && String(ev.key).toLowerCase() === "d" &&
          (selFree != null || cvMulti.length || selKeys.length || selIdx.length || selRevs.length || selExtra || selFig)){
        ev.preventDefault(); duplicateSelected(); return;
      }
      if ((ev.ctrlKey || ev.metaKey) && String(ev.key).toLowerCase() === "c" &&
          (selFree != null || cvMulti.length || selKeys.length || selIdx.length || selRevs.length || selExtra || selFig)){
        ev.preventDefault(); copySelected(); return;
      }
      if ((ev.ctrlKey || ev.metaKey) && String(ev.key).toLowerCase() === "z"){ ev.preventDefault(); doUndo(); return; }
      if ((ev.ctrlKey || ev.metaKey) && String(ev.key).toLowerCase() === "y"){ ev.preventDefault(); doRedo(); return; }
      if (ev.key === "Delete" && (selFree != null || cvMulti.length || selKeys.length || selIdx.length || selRevs.length || selPseudo || selExtra || selFig)){
        ev.preventDefault(); deleteSelected(); return;
      }
      if (ev.key === "Escape"){ closeBlock(); clearSel(); }
    });

    // 块排序手柄 / 落点线 / 步骤序号角标 / 交互件拖动 / 粘贴图片
    var grips = document.createElement("div"); grips.id = "edGrips";
    var line = document.createElement("div"); line.id = "edLine";
    var stepsLayer = document.createElement("div"); stepsLayer.id = "edSteps";
    document.body.appendChild(grips); document.body.appendChild(line); document.body.appendChild(stepsLayer);
    // 框选矩形 + 多选工具条
    var mqEl = document.createElement("div"); mqEl.id = "edMarquee";
    var multiBarEl = document.createElement("div");
    multiBarEl.id = "edMultiBar";
    multiBarEl.innerHTML =
      '<span class="mi" id="edMultiInfo">已选 0 项</span>' +
      '<button id="edMultiUp">↑ 上移</button><button id="edMultiDown">↓ 下移</button>' +
      '<button id="edMultiCopy">复制</button><button id="edMultiDup">就地复制</button>' +
      '<button id="edMultiDel" class="danger">🗑 删除</button><button id="edMultiClear">取消</button>';
    document.body.appendChild(mqEl); document.body.appendChild(multiBarEl);
    id("edMultiUp").onclick = function(){ moveKeysBy(-1); };
    id("edMultiDown").onclick = function(){ moveKeysBy(1); };
    id("edMultiCopy").onclick = copySelected;
    id("edMultiDup").onclick = duplicateSelected;
    id("edMultiDel").onclick = deleteSelected;
    id("edMultiClear").onclick = function(){ clearSel(); status("已取消选择"); };
    // 自由画布多选工具条：对齐 / 分布 / 等宽等高 / 层级 / 锁定 / 复制 / 删除
    var cvMultiBarEl = document.createElement("div");
    cvMultiBarEl.id = "edCvMultiBar";
    cvMultiBarEl.innerHTML =
      '<span class="mi" id="edCvMultiInfo">已选 0 项</span>' +
      '<button data-cvb="alL" title="左边缘对齐">左对齐</button>' +
      '<button data-cvb="alC" title="水平居中对齐">水平居中</button>' +
      '<button data-cvb="alR" title="右边缘对齐">右对齐</button>' +
      '<button data-cvb="alT" title="顶边对齐">顶对齐</button>' +
      '<button data-cvb="alM" title="垂直居中对齐">垂直居中</button>' +
      '<button data-cvb="alB" title="底边对齐">底对齐</button>' +
      '<button data-cvb="distH" title="至少选 3 个元素：左右间隔相等">横向等距</button>' +
      '<button data-cvb="distV" title="至少选 3 个元素：上下间隔相等">纵向等距</button>' +
      '<button data-cvb="sameW" title="以主元素宽度为准">等宽</button>' +
      '<button data-cvb="sameH" title="以主元素高度为准">等高</button>' +
      '<button data-cvb="zUp" title="层级上移">层＋</button>' +
      '<button data-cvb="zDown" title="层级下移">层−</button>' +
      '<button data-cvb="lock" id="edCvMultiLock">🔓 锁定全部</button>' +
      '<button id="edCvMultiDup" title="每个元素原位克隆一份">就地复制</button>' +
      '<button id="edCvMultiDel" class="danger">🗑 删除</button>' +
      '<button id="edCvMultiClear">取消</button>';
    document.body.appendChild(cvMultiBarEl);
    cvMultiBarEl.addEventListener("click", function(ev){
      var b = ev.target && ev.target.closest ? ev.target.closest("[data-cvb]") : null;
      if (!b) return;
      ev.preventDefault(); ev.stopPropagation();
      cvBatch(b.getAttribute("data-cvb"));
    });
    id("edCvMultiDup").onclick = function(){
      if (cvMulti.length < 2) return;
      var fks = cvFlowKeys(cvMulti);
      if (!fks.length){ status("选中的元素不支持就地复制"); return; }
      duplicateKeySelection(fks);
    };
    id("edCvMultiDel").onclick = function(){ cvMultiDelete(); };
    id("edCvMultiClear").onclick = function(){ clearSel(); status("已取消选择"); };
    // 自由画布属性面板：精确输入位置 / 尺寸 / 旋转 / 层级
    var cvPropsEl = document.createElement("div");
    cvPropsEl.id = "edCvProps";
    cvPropsEl.innerHTML =
      '<div class="cvt"><span id="edCvPropsTitle">画布属性</span><button id="edCvPLock">🔓 锁定</button></div>' +
      '<div class="cvg">' +
      '<label>X%</label><input id="edCvPX" type="number" step="0.1">' +
      '<label>Y%</label><input id="edCvPY" type="number" step="0.1">' +
      '<label>宽%</label><input id="edCvPW" type="number" step="0.1" min="2" max="100">' +
      '<label>高%</label><input id="edCvPH" type="number" step="0.1" min="2" max="100">' +
      '<label>旋转°</label><input id="edCvPRot" type="number" step="1" min="-180" max="180">' +
      '<label>层级</label><input id="edCvPZ" type="number" step="1" min="0" max="999">' +
      '</div><div class="cvh">改完按回车或点别处生效；方向键可 0.5% 微调</div>';
    document.body.appendChild(cvPropsEl);
    ["edCvPX","edCvPY","edCvPW","edCvPH","edCvPRot","edCvPZ"].forEach(function(x){
      var inp = id(x);
      if (inp) inp.addEventListener("change", function(){ applyCvProps(); });
    });
    id("edCvPLock").onclick = function(){ cvAct("lock"); };
    // 自由画布元素：对齐参考线 + 缩放手柄 + 工具条
    var guidesEl = document.createElement("div"); guidesEl.id = "edGuides";
    var freeUiEl = document.createElement("div"); freeUiEl.id = "edFreeUI";
    var fStemEl = document.createElement("div"); fStemEl.className = "edFStem";
    freeUiEl.appendChild(fStemEl);
    ["nw","n","ne","e","se","s","sw","w","rot"].forEach(function(d){
      var h = document.createElement("div");
      h.className = "edFHandle" + (d === "rot" ? " rot" : "");
      h.setAttribute("data-fh", d);
      if (d === "rot"){ h.textContent = "⟳"; h.title = "拖动旋转（按住 Shift 每 15° 吸附；也可用工具条 ↺ / ↻）"; }
      else h.title = "拖动缩放";
      freeUiEl.appendChild(h);
    });
    var freeBarEl = document.createElement("div"); freeBarEl.id = "edFreeBar";
    freeBarEl.innerHTML =
      '<span class="finfo" id="edFreeInfo">自由图形</span>' +
      '<button id="edFreeFill">填充：蓝</button><button id="edFreeStroke">边线：无</button>' +
      '<button id="edFreeFit">显示：铺满</button>' +
      '<button id="edFreeCrop" title="裁剪图片：拖动选框保留需要的区域">✂ 裁剪</button>' +
      '<button id="edFreeColor">字色：默认</button>' +
      '<button id="edFreeMinus">A−</button><button id="edFreePlus">A＋</button>' +
      '<button id="edFreeEdit">✎ 文字</button>' +
      '<button id="edFreeRotL" title="逆时针旋转 15°">↺ 15°</button>' +
      '<button id="edFreeRotR" title="顺时针旋转 15°">↻ 15°</button>' +
      '<button id="edFreeAlL">左对齐</button><button id="edFreeAlC">水平居中</button><button id="edFreeAlR">右对齐</button>' +
      '<button id="edFreeAlT">顶对齐</button><button id="edFreeAlM">垂直居中</button><button id="edFreeAlB">底对齐</button>' +
      '<button id="edFreeDistH">横向等距</button><button id="edFreeDistV">纵向等距</button>' +
      '<button id="edFreeGroup" title="把选中的多个自由图形编为一组（Ctrl+G）">组合</button>' +
      '<button id="edFreeUngroup" title="取消组合（Ctrl+Shift+G）">取消组合</button>' +
      '<button id="edFreeLock" title="锁定后不能拖动 / 缩放 / 旋转 / 删除，防止误操作">🔓 锁定</button>' +
      '<button id="edFreeUp">↑ 上层</button><button id="edFreeDown">↓ 下层</button>' +
      '<button id="edFreeStep"># 步号</button><button id="edFreeDup">复制</button>' +
      '<button id="edFreeDel" class="danger">🗑 删除</button>';
    // 自由画布元素（正文块 / 图 / 揭示 / 整件 / 封面行）的缩放 / 旋转手柄层
    var cvUiEl = document.createElement("div"); cvUiEl.id = "edCvUI";
    var cStemEl = document.createElement("div"); cStemEl.className = "edFStem";
    cvUiEl.appendChild(cStemEl);
    ["nw","n","ne","e","se","s","sw","w","rot"].forEach(function(d){
      var h = document.createElement("div");
      h.className = "edFHandle" + (d === "rot" ? " rot" : "");
      h.setAttribute("data-fh", d);
      h.setAttribute("data-cvh", d);
      if (d === "rot"){ h.textContent = "⟳"; h.title = "拖动旋转（按住 Shift 每 15° 吸附）"; }
      else h.title = "拖动缩放";
      cvUiEl.appendChild(h);
    });
    document.body.appendChild(guidesEl); document.body.appendChild(freeUiEl); document.body.appendChild(cvUiEl); document.body.appendChild(freeBarEl);
    // 自由图片裁剪弹层
    var cropEl = document.createElement("div"); cropEl.id = "edCropUI";
    var cropHandles = ["nw","n","ne","e","se","s","sw","w"].map(function(d){
      return '<div class="edCH" data-ch="' + d + '"></div>';
    }).join("");
    cropEl.innerHTML =
      '<div class="edCropCard">' +
      '<div class="edCropHead"><span class="edCropTitle">✂ 裁剪图片</span>' +
      '<span class="edCropTip">拖动选框移动 · 拖四角 / 四边调整范围 · Enter 完成 · Esc 取消</span>' +
      '<button id="edCropReset">复位</button>' +
      '<button id="edCropCancel">取消</button>' +
      '<button id="edCropOk" class="primary">完成</button></div>' +
      '<div class="edCropStage"><img id="edCropImg" alt=""><div class="edCropRect">' + cropHandles + '</div></div>' +
      '</div>';
    document.body.appendChild(cropEl);
    id("edCropReset").onclick = freeCropReset;
    id("edCropCancel").onclick = function(){ closeFreeCrop(); status("已取消裁剪"); };
    id("edCropOk").onclick = applyFreeCrop;
    // 教学环节管理弹层
    var cycleEl = document.createElement("div"); cycleEl.id = "edCycleUI";
    cycleEl.innerHTML =
      '<div class="edCycCard">' +
      '<div class="edCycHead"><span class="edCycTitle">教学环节管理</span>' +
      '<span class="edCycTip">直接改名称 / 分钟 · ↑↓ 调顺序 · ＋页 加页 · 删除时页并入相邻环节</span>' +
      '<button id="edCycAdd" class="primary">＋ 添加环节</button>' +
      '<button id="edCycClose">关闭</button></div>' +
      '<div class="edCycList"></div></div>';
    document.body.appendChild(cycleEl);
    id("edCycAdd").onclick = addCycle;
    id("edCycClose").onclick = closeCycleModal;
    cycleEl.addEventListener("pointerdown", function(ev){
      if (ev.target === cycleEl) closeCycleModal();
    });
    cycleEl.addEventListener("keydown", function(ev){
      if (ev.key === "Escape"){ ev.stopPropagation(); closeCycleModal(); }
    });
    id("edFreeFill").onclick = freeCycleFill;
    id("edFreeStroke").onclick = freeCycleStrokeW;
    id("edFreeColor").onclick = freeCycleColor;
    id("edFreeMinus").onclick = function(){ freeBumpScale(-0.1); };
    id("edFreePlus").onclick = function(){ freeBumpScale(0.1); };
    id("edFreeFit").onclick = freeCycleFit;
    id("edFreeCrop").onclick = function(){ if (selFree != null) openFreeCrop(selFree); };
    id("edFreeEdit").onclick = function(){
      if (selFree == null) return;
      var fE = freeSelected();
      if (fE && String(fE.kind || "").toLowerCase() === "image") pickFreeImage(selFree);
      else freeStartText(selFree, null);
    };
    id("edFreeRotL").onclick = function(){ freeRotateBy(-15); };
    id("edFreeRotR").onclick = function(){ freeRotateBy(15); };
    id("edFreeAlL").onclick = function(){ freeAlign("left"); };
    id("edFreeAlC").onclick = function(){ freeAlign("center"); };
    id("edFreeAlR").onclick = function(){ freeAlign("right"); };
    id("edFreeAlT").onclick = function(){ freeAlign("top"); };
    id("edFreeAlM").onclick = function(){ freeAlign("middle"); };
    id("edFreeAlB").onclick = function(){ freeAlign("bottom"); };
    id("edFreeDistH").onclick = function(){ freeDistribute("h"); };
    id("edFreeDistV").onclick = function(){ freeDistribute("v"); };
    id("edFreeGroup").onclick = freeGroupSelected;
    id("edFreeUngroup").onclick = freeUngroupSelected;
    id("edFreeLock").onclick = freeLockSelected;
    id("edFreeUp").onclick = function(){ freeMoveZ(1); };
    id("edFreeDown").onclick = function(){ freeMoveZ(-1); };
    id("edFreeStep").onclick = function(){ openFreeStepEditor(); };
    id("edFreeDup").onclick = freeDuplicate;
    id("edFreeDel").onclick = deleteSelected;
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
      '<button id="edSelColAdd">＋ 栏</button>' +
      '<button id="edSelItemAdd">＋ 条目</button><button id="edSelItemDel">− 末条</button>' +
      '<button id="edSelToneA">甲·蓝</button><button id="edSelToneB">乙·绿</button>' +
      '<button id="edSelStpLay">布局：横</button>' +
      '<button id="edSelFigLay">位置：右</button><button id="edSelFigSrc">换图</button>' +
      '<button id="edCvRotL" title="自由画布：逆时针旋转 15°">↺ 15°</button>' +
      '<button id="edCvRotR" title="自由画布：顺时针旋转 15°">↻ 15°</button>' +
      '<button id="edCvRot0" title="自由画布：角度归零">0°</button>' +
      '<button id="edCvZUp" title="自由画布：层级上移">层＋</button>' +
      '<button id="edCvZDown" title="自由画布：层级下移">层−</button>' +
      '<button id="edCvCenterH" title="自由画布：水平居中">居中H</button>' +
      '<button id="edCvCenterV" title="自由画布：垂直居中">居中V</button>' +
      '<button id="edCvLock" title="自由画布：锁定 / 解锁">🔓 锁定</button>' +
      '<button id="edSelDel" class="danger">🗑 删除</button>';
    document.body.appendChild(blockBar);
    id("edCvRotL").onclick = function(){ cvAct("rotL"); };
    id("edCvRotR").onclick = function(){ cvAct("rotR"); };
    id("edCvRot0").onclick = function(){ cvAct("rot0"); };
    id("edCvZUp").onclick = function(){ cvAct("zUp"); };
    id("edCvZDown").onclick = function(){ cvAct("zDown"); };
    id("edCvCenterH").onclick = function(){ cvAct("centerH"); };
    id("edCvCenterV").onclick = function(){ cvAct("centerV"); };
    id("edCvLock").onclick = function(){ cvAct("lock"); };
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
    id("edSelColAdd").onclick = addColToSelected;
    id("edSelItemAdd").onclick = addListItem;
    id("edSelItemDel").onclick = removeLastItem;
    id("edSelToneA").onclick = function(){ cycleTone(0); };
    id("edSelToneB").onclick = function(){ cycleTone(1); };
    id("edSelStpLay").onclick = cycleStepsLayout;
    id("edSelFigLay").onclick = cycleFigLayout;
    id("edSelFigSrc").onclick = pickFigImage;
    id("edSelDel").onclick = deleteSelected;
    document.addEventListener("pointerdown", function(ev){
      if (ev.target && ev.target.closest && ev.target.closest("#edCropUI")){ freeCropDown(ev); return; }
      if (ev.target && ev.target.closest && ev.target.closest("#edCycleUI")) return;
      if (ev.target && ev.target.closest && ev.target.closest("#edBar,#edRail,#edIns,#edText,#edBlockBar,#edMultiBar,#edCvMultiBar,#edCvProps,#edFreeBar,#edMarquee")) return;
      if (editOn && geoDown(ev)) return;
      if (editOn && cvDown(ev)) return;
      if (editOn && coverDown(ev)) return;
      if (editOn && freeDown(ev)) return;
      gripPointerDown(ev);
      widgetDown(ev);
      marqueeDown(ev);
    }, true);
    document.addEventListener("pointermove", function(ev){
      if (cropState){ freeCropMove(ev); return; }
      if (geoDrag){ geoMove(ev); return; }
      if (cvDrag){ cvMove(ev); return; }
      if (coverDrag){ coverMove(ev); return; }
      if (freeDrag){ freeMove(ev); return; }
      if (marqueeMove(ev)) return;
      gripPointerMove(ev); widgetMove(ev);
    }, true);
    document.addEventListener("pointerup", function(ev){
      if (cropState){ freeCropUp(ev); return; }
      if (geoDrag){ geoUp(ev); return; }
      if (cvDrag){ cvUp(ev); return; }
      if (coverDrag){ coverUp(ev); return; }
      if (freeDrag){ freeUp(ev); return; }
      if (marqueeUp(ev)) return;
      gripPointerUp(ev); widgetUp(ev);
    }, true);
    document.addEventListener("paste", onPaste, true);
    var onScrollResize = function(){ scheduleGrips(); scheduleSteps(); try { layoutCanvasUI(); } catch(e){} };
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
