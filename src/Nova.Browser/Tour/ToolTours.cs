using System;
using System.Collections.Generic;

namespace Nova.Browser;

/// <summary>
/// 两个教学工具的引导步骤。写法按「老师完成任务」的顺序来：
/// 先讲这一步为什么要做、再讲在哪儿点、最后讲做错了会怎样。
/// 每步的 TargetName 对应窗口 XAML 里的 x:Name（找不到时自动退化成居中说明，不会崩）。
/// </summary>
internal static class ToolTours
{
    public const string SmallExamKey = "small-exam";
    public const string AutoMarkKey = "auto-mark";

    /// <summary>判分是否有可用模型：要么在 Nova 设置里配了默认模型，要么在自动阅卷里加过端点。</summary>
    private static bool ModelReady()
        => AppSettings.LlmEndpoints.Count > 0 || !string.IsNullOrWhiteSpace(AppSettings.LlmModel);

    /// <summary>小考线：建场次 → 定方案 → 手机拍照 → 判分 → 导出/上云。</summary>
    /// <param name="showExamInfo">进入「班级」那一步前先展开考试信息卡（否则下拉是收起的，圈不到）。</param>
    public static IReadOnlyList<TourStep> SmallExamSteps(Action? showExamInfo = null) =>
    [
        new TourStep
        {
            Title = "小考线：把纸卷变成成绩，一共四步",
            Body = () => "① 建场次（考试信息）\n② 定切割方案（哪块是第几题）\n③ 手机扫码拍答卷\n④ 判分、导出；需要时上传云端给家长看\n\n"
                       + "下面按「下一步」照着做就行，中途随时可以「跳过」。",
        },
        new TourStep
        {
            TargetName = "SessionPicker",
            Title = "① 一场考试 = 一个场次",
            Body = () => "左上「当前场次」下拉里选已有的场次；第一次用就点右上「新建场次」，填个名字（留空会自动用「年级+科目+日期」）。\n"
                       + "后面收卷、判分、导出、上云都挂在这个场次上，换考试就换场次。",
        },
        new TourStep
        {
            TargetName = "StepInfo",
            Prepare = showExamInfo,
            Title = "② 建场次：名称、日期、班级",
            Body = () => "点左侧「考试信息」，填考试名称、日期、年级、科目。\n"
                       + "这些字会跟着成绩上云、显示在家长手机上，写清楚一点（例：11月10日 期中复习卷 120分）。",
        },
        new TourStep
        {
            TargetName = "ClassDrop",
            Prepare = showExamInfo,
            Title = "③ 勾上本次参加考试的班级",
            Body = () => "点「班级」下拉勾选参考的班。应收人数、缺交名单、按班导出都按它算。\n"
                       + "同一次考试两个班分开拍也没问题：上传时云端会合成同一场，家长端不会出现两个链接。",
        },
        new TourStep
        {
            TargetName = "StepPlan",
            Title = "④ 定切割方案：告诉 Nova 哪一块是第几题",
            Body = () => "第一次用这张卷子要先做方案：拿一张空白卷（或最清楚的一份）当底图，"
                       + "把每道题的答题区框出来，一题一个框。\n以后同一张卷子直接复用，不用再做。",
        },
        new TourStep
        {
            TargetName = "StepReceive",
            Title = "⑤ 手机扫码拍答卷",
            Body = () => "点「收答卷」出现二维码，手机连同一个 Wi-Fi 扫码就能拍。\n"
                       + "两种拍法：① 手动选人（不花钱，每人点一下）② 顺序拍 + AI 识别（第 1 页要写清姓名学号）。"
                       + "第 2 页起会自动跟着第 1 页认人。",
        },
        new TourStep
        {
            TargetName = "ModelBox",
            Title = "⑥ 判分模型（判分这一步要用大模型）",
            Body = () => ModelReady()
                ? "这里选本地或云端的判分模型。默认用 Nova 设置里的那个，也可以单独给阅卷指定一个。\n"
                  + "本地模型免费、不联网；云端模型更快，按量计费。"
                : "现在还没配判分模型：先到「设置 → 本地 AI」配一个，或在设置里添加一个模型端点。\n"
                  + "没配模型时，拍照收卷、切题都能用，只有「判分」会停住。",
        },
        new TourStep
        {
            TargetName = "GradeActionButton",
            Title = "⑦ 开始判分",
            Body = () => "点「开始判分」，Nova 逐题调模型打分，可以暂停 / 继续。\n"
                       + "判的过程中列表会实时出分；点学生能看每题的切图和得分，不对可以人工复阅改分。",
        },
        new TourStep
        {
            TargetName = "StepExport",
            Title = "⑧ 导出成绩、上云、发家长码",
            Body = () => "「导出」里可以导出成绩表；「成绩上云」把分数和参考答案传到云端，"
                       + "家长用绑定码在手机上看自己孩子的成绩、批改图和参考答案。",
        },
        new TourStep
        {
            Title = "几个常见的卡点",
            Body = () => "· 没有切割方案 → 切不了题：先做方案\n"
                       + "· 学生缺页 / 拍漏 → 在「收答卷」的缺页列表里重拍那一页\n"
                       + "· 家长看不到 → 检查有没有「成绩上云」，以及云端是否勾了「家长端显示完整参考答案」\n"
                       + "· 判分结果怪 → 到「管理标准」核对答案与得分点，再重新判分\n"
                       + "· 想回看图文版：教学 ▾ → 使用教程",
        },
    ];

    /// <summary>自动阅卷：登录智学网 → 配模型 → 选标准 → 开始 → 看记录/导出。</summary>
    /// <param name="expandWindow">窗口可能被「最小化为一行」，进入正文步骤前先展开。</param>
    public static IReadOnlyList<TourStep> AutoMarkSteps(Action? expandWindow = null) =>
    [
        new TourStep
        {
            Title = "自动阅卷：让 Nova 替你一份份判智学网 / 好阅卷上的卷子",
            Body = () => "它作用在「当前标签页」的阅卷页（智学网 / 好阅卷）上：抓答题卡图片 → 调大模型判分 → 填分 →（可选）提交。\n\n"
                       + "前提两个：① 已经在 Nova 里登录智学网或好阅卷 ② 配好了判分模型。下面按顺序走一遍。",
        },
        new TourStep
        {
            TargetName = "StatusText",
            Prepare = expandWindow,
            Title = "① 先在 Nova 标签页里登录智学网 / 好阅卷、打开阅卷页",
            Body = () => "用 Nova 打开智学网或好阅卷，进入某次考试的阅卷页并登录。\n"
                       + "换别的浏览器不行——自动阅卷读的就是 Nova 当前这个标签页。",
        },
        new TourStep
        {
            TargetName = "ManageModelsButton",
            Title = "② 配判分模型（本地或云端）",
            Body = () => ModelReady()
                ? "已经配过模型了。这里还能再加一个专给阅卷用的（本地 llama.cpp / vLLM，或云端 OpenAI 兼容的视觉模型），"
                  + "和网页翻译用的模型互不影响。"
                : "现在还没有判分模型：点「管理模型…」加一个，填服务地址 + 模型名（必须是能看图的模型）。\n"
                  + "本地模型免费；云端模型按量计费。没配模型时点「开始」会直接提示。",
        },
        new TourStep
        {
            TargetName = "RubricPicker",
            Title = "③ 选评分标准（决定判分口径）",
            Body = () => "评分标准里写清每题满分、参考答案、怎么给分。点「管理标准…」可以新建或导入：Word、文本都行，"
                       + "也可以直接粘贴参考答案截图让模型读出来。\n标准不对，判分一定不对——先核对这一份。",
        },
        new TourStep
        {
            Title = "④ 把答题卡滚到屏幕中间、缩放到看得清",
            Body = () => "Nova 取的是「页面上最大的可见答题区」：图片、画布、背景图都认。\n"
                       + "答题卡太小或只露一半容易抓错，滚到屏幕中间、缩放到能看清题号最稳。",
        },
        new TourStep
        {
            TargetName = "AutoSubmitCheck",
            Title = "⑤ 第一次先别开自动提交",
            Body = () => "建议先关掉「自动提交」：每判完一份停下来让你核对分数，按「提交并继续」。\n"
                       + "确认判得准，再打开自动提交跑整班。",
        },
        new TourStep
        {
            TargetName = "StartButton",
            Title = "⑥ 点开始",
            Body = () => "点「开始」后 Nova 自动判下一份（按图片地址或顶部「已阅 N/M」变化判断翻页）。\n"
                       + "随时能点「停止」；状态栏会写清楚卡在哪一步。",
        },
        new TourStep
        {
            TargetName = "RecordList",
            Title = "⑦ 看记录、导出对账",
            Body = () => "每判一份记一行：学生、分数、耗时。全部判完点「导出CSV」，"
                       + "可以和智学网上的分逐条对账。",
        },
        new TourStep
        {
            Title = "卡住了看这里",
            Body = () => "· 「找不到答题卡图片」→ 把答题卡滚到屏幕中间、等图加载完，再点开始\n"
                       + "· 判得很慢 → 调小「送图长边」、减少并发，或换成本地模型\n"
                       + "· 分数普遍偏低 → 先核对评分标准里的答案和得分点\n"
                       + "· 页面翻不动 → 关掉自动提交，用「提交并继续」手动推进\n"
                       + "· 想回看图文版：教学 ▾ → 使用教程",
        },
    ];
}
