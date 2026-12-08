#!/usr/bin/env python3
"""G5 讲题引擎：题目 -> storyboard -> 数学校验 -> Edge TTS -> 单文件 HTML。

Nova 客户端只负责收题、预览和播放；本服务负责生成。默认只监听 127.0.0.1，
生产环境可原样部署到学校/云服务器（把 LLM Key 放服务端，不经过客户端）。

用法：
    python research/video-lesson/tools/g5_engine.py --port 8765

环境变量（可选，客户端请求里的 llm 字段优先）：
    NOVA_LLM_BASE   例如 https://api.deepseek.com/v1
    NOVA_LLM_KEY
    NOVA_LLM_MODEL  例如 deepseek-chat
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import http.client
import json
import os
import re
import socket
import sys
import threading
import time
import traceback
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import engine_runtime

ROOT = engine_runtime.app_root()
if not engine_runtime.is_frozen():
    sys.path.insert(0, str(ROOT / "tools"))

import build_g3  # noqa: E402
from lint_lesson import METRIC_LABELS, RECOVERABLE_RULES, lint as lint_lesson, load_skeleton  # noqa: E402
from problem_model import list_cards  # noqa: E402
from proof_links import apply_links  # noqa: E402
from verify_math import auto_geom_checks, run_checks, storyboard_points  # noqa: E402

BUILD_LOCK = threading.Lock()
MAX_BODY = 25 * 1024 * 1024

SYSTEM_PROMPT = """你是中国初中数学老师，正在为一节讲题微课写分镜脚本。
只输出一个 JSON 对象，不要 Markdown，不要解释。JSON 必须符合 nova.storyboard/0。

结构：
{
  "schema": "nova.storyboard/0",
  "id": "英文短横线 id",
  "title": "课题",
  "subtitle": "方法副标题",
  "problem": {
    "text": "完整题干，行内公式用 \\\\( ... \\\\)",
    "condition": "关键条件",
    "note": "题型",
    "marks": [
      {"text": "与 text 完全一致的片段", "style": "wave", "figure": ["AB", "AC"],
       "at": {"section": "intro", "sentence": 1, "frac": 0.35}}
    ]
  },
  "figure": {"xMin": -5, "xMax": 5, "yMin": -5, "yMax": 5},
  "boardPersist": true,
  "boardLayout": {"layout": "split", "regions": [
    {"id": "main", "title": "主板书 · 规范过程", "width": 0.62},
    {"id": "side", "title": "副板书 · 思路", "width": 0.38}
  ]},
  "sections": [
    {
      "id": "intro",
      "label": "读题",
      "gap": {"seconds": 10, "label": "AB 和 AC 有什么关系？", "hint": "它们相等", "hintAfter": 3,
              "answer": "等腰三角形", "answerAfter": 8},
      "sentences": [
        {"say": "给 TTS 的口语，数学符号用中文读法", "show": "屏幕字幕，行内公式用 \\\\( ... \\\\)"}
      ],
      "focus": [
        {"at": {"section": "intro", "sentence": 1, "frac": 0.6}, "seconds": 6,
         "figure": ["AB", "AC"], "label": "请看这两条边"}
      ],
      "figureNotes": [
        {"text": "① 等腰", "tone": "key",
         "at": {"section": "intro", "sentence": 1, "frac": 0.5}}
      ],
      "board": [
        {"sentence": 1, "kind": "phase", "role": "phase", "level": 3, "region": "main", "text": "① 读题"}
      ],
      "figures": []
    }
  ],
  "checks": [
    {"type": "value_at", "label": "顶点 y=-1", "expr": "2**2-4*2+3", "expect": "-1"}
  ]
}

硬性规则：
1. 3 到 6 段；每段 2 到 5 句；总时长约 2 到 6 分钟。
2. say 是口语，不要出现 LaTeX、括号坐标口令；坐标写成“一逗号二”这类可读文本时，show 必须写 \\\\((1,2)\\\\)。
3. show 与 board.text 用 LaTeX，行内公式用 \\\\( ... \\\\)；JSON 里的反斜杠要转义。
4. board 的 sentence 是本段第几句（从 1 开始）——填"这句话讲完，黑板上就该出现这一行"的那一句；
   推导结果挂在把结果说出口的那一句，不要挂在上一句（否则板书会比解说快一步）；kind 只能是 phase/step/key/question/answer/small。
5. checks 分两类：
   数值题至少 2 条 SymPy 校验（** 表示乘方，expect 写精确值）；
   几何题至少 4 条 geom 校验，用图里的点名声明条件，坐标算出来必须满足它们：
   {"type":"geom","op":"equal_length","label":"AB = AC","a":"A","b":"B","c":"A","d":"C"}
   {"type":"geom","op":"perpendicular","label":"AD ⊥ BC","a":"A","b":"D","c":"B","d":"C"}
   {"type":"geom","op":"midpoint","label":"D 是 BC 中点","point":"D","a":"B","b":"C"}
   {"type":"geom","op":"collinear","label":"B、D、C 共线","points":["B","D","C"]}
   {"type":"geom","op":"nondegenerate","label":"A、B、C 不共线","points":["A","B","C"]}
   {"type":"geom","op":"angle","label":"∠ADB = 90°","at":"D","from":"A","to":"B","expect":90}
   画图前先在草稿里算清楚：等长、垂直、共线、中点，写错一个都会让整节课被拦下。
6. 几何题优先用构造式图形（type=construction），点由关系定义，不要写像素坐标；
   几何题的 figures 不能为空：先把题干里的图形（三角形、四边形和已知线段）画出来，再开始讲解，不要只写字不画图。
   {"type":"construction","objects":[
     {"id":"B","type":"point","x":0,"y":0,"label":"B"},
     {"id":"C","type":"point","x":6,"y":0,"label":"C"},
     {"id":"A","type":"point","x":3,"y":4,"label":"A"},
     {"id":"AB","type":"segment","a":"A","b":"B"},
     {"id":"D","type":"midpoint","a":"B","b":"C","label":"D","sentence":2},
     {"id":"AD","type":"segment","a":"A","b":"D","aux":true,"sentence":3},
     {"type":"ticks","from":"A","to":"B","count":1,"sentence":3},
     {"type":"rightAngle","atPoint":"D","from":"A","to":"C","sentence":5}
   ]}
7. 标注要"让图自己说条件"：等长用 ticks（count 表示几道杠，不同组用不同道数）；直角用 rightAngle（atPoint 是顶点）；等角用 angle（atPoint 顶点 + from/to 两边 + radius/count/label）。
   直角 / 等长记号里的 atPoint、from、to 必须是已经在 construction.objects 里定义过的点；
   点标签只写 A、B、C 这样的名字，坐标写在 x / y 里，不要写成 C(3,0)。
   写 figures 之前先做一次"点名清点"：题干和你的讲解里出现的每个大写字母，都必须先在 construction.objects 里建成点
   （题干说" D 是 BC 中点"，就先有 midpoint D，再连 BD、DC；题干说"作 AD ⊥ BC"，就先有 foot D）。
   讲解里提到的每个点、每条线段（包括中线分出的 BD、DC 这种半段）都必须先在 figures / construction.objects 里定义，
   引用时用同一个 id；不要引用没有定义过的组名或临时名字。checks 里用的点名也必须在清点表里。
   圆题要先画整圆：{"type":"circle","center":"O","through":"A"}（through 是圆上一点，也可以写 "r":5）；
   要强调某段弧时再叠一条 arc，不要用一条弧代替整个圆。
   圆弧用 {"type":"arc","center":"O","from":"A","to":"B"}（默认逆时针从 A 到 B，要另一侧写 "cw":true，辅助弧写 "aux":true）；
   弧长写在 arc 的 "label" 上（纯文本，如 "2π"）；圆心角用 angle + "label"（如 "60°"）；等弧用 arc 的 "count" 画杠。
   动点用 {"type":"movingPoint","label":"P","from":"B","to":"C","seconds":6}（沿线段匀速走；绕圆走写 center+through，来回重复写 "repeat":true）；
   要留下走过的轨迹就加 "trail":true。
   不等式解集画数轴：{"type":"numberLine","min":-3,"max":6,"step":1,
     "intervals":[{"from":1,"to":4,"openFrom":true,"openTo":false,"label":"1<x≤4"}]}
   （端点取不到写 openFrom/openTo；第二组解集加 "tone":"gold" 区分）。
   统计题画条形图 / 频数分布直方图：
      {"type":"bars","yLabel":"人数","data":[{"label":"篮球","value":16},{"label":"足球","value":10}]}
   （图会自动铺满图区，不用写坐标；直方图写 "gap":0 让柱子相邻；折线统计图加 "line":true；
     要突出某一类写 "highlight":[序号]，序号从 0 开始）。
   扇形统计图：{"type":"pie","data":[{"label":"篮球","value":16},{"label":"足球","value":10}]}
   （数值可以是人数，会自动按比例分；同样不用写坐标）。
   图形变换用 {"type":"transform","op":"rotate","center":[0,0],"angleDeg":90,"showArcs":true,
     "vertices":[{"x":2,"y":0,"label":"A"},{"x":4,"y":0,"label":"B"},{"x":2,"y":3,"label":"C"}]}
   （平移写 "op":"translate","by":[3,0]；轴对称写 "op":"reflect","axis":[[0,-1],[0,5]]；
     像点会自动生成 A′、B′、C′，可以直接在 checks 和板书里引用）。
   尺规作图的弧用 {"type":"compass","center":[0,0],"r":3,"fromDeg":-132,"toDeg":132}
   （只画这一段圆弧，不是整圆；整圆用 circle，辅助圆/辅助线写 "aux":true）。
   三视图用 {"type":"views","panels":[{"title":"主视图","cells":[[0,0],[1,0]]},
     {"title":"左视图","cells":[[0,0]]},{"title":"俯视图","cells":[[0,0],[1,0]]}]}
   （cells 是单位方格坐标，y 向上，一格一个小立方体；三个视图按主、左、俯的顺序写）。
   动点的位置随时间变，不要把它写进 checks，也不要让 checks 依赖它。
8. 辅助线必须真的画出来：口播里一说到"连接 / 连结 / 延长 / 作垂线 / 作高 / 取中点"，
   这一段就必须有一个 aux:true 的图元接住，并用 sentence（或 at.sentence）挂在说这句话的句子上；
   先说一句"我们试着连一下"，下一句再让它出现；不要一次把所有辅助线画完。
   口播说了线、图上却没有对应图元，成片会出现"只说不画"，这一条会被拦下要求重写。
9. 三层信息不要重复：
   题干 = 原题；读题段用 problem.marks 在原文上画波浪线（style=wave）或高亮（style=mark），讲到哪标到哪；
   主板书 = 规范解题过程（claim/reason/answer），只写要交给学生的正式步骤；
   副板书 = 思路、口诀、易错（role=tip/warn），一直保留；
   图形旁批 figureNotes = 3 到 5 个纯文本短词（2 到 6 个字，不要写 LaTeX），按讲解顺序出现。
10. 讲题节奏必须像真老师，一段只推进一个台阶，按"三步一拍"：
   ① 先在题干上画记（marks，并写 figure 关联图上元素）；
   ② 再说"请看图形"，用 focus 圈出对应图元（label 写一句指图的话）；
   ③ 再在图上做记号（ticks / rightAngle / angle），然后设问；
   不要把两三个条件塞进同一段，也不要一段就讲完所有步骤。
11. 设问的顺序必须是「先设问 → 停一停 → 再讲为什么」，不能反过来：
    gap 挂在"要讲的那一步之前"（上一段末尾），问完就停；label 只问方向和下一步（以问号结尾），
    不要在设问之前就说出答案——设问答案在这段口播里出现，这条设问就作废；
    hint 在第 3 秒左右给一个方向，answer 放在最后 1–2 秒，seconds 给 8–12 秒；
    如果这一步要停在本段中间问，就把本段拆成两段（前一段只铺条件，后一段讲这一步），
    不要等本段讲完了再把设问挂在末尾——那时答案已经在板书上，设问就失效了；
    设问之后的下一段先讲"为什么这样做"（哪条定理、哪个条件逼出这一步），
    不要再把刚才的问题重复问一遍，也不要把答案再念一遍；每一拍只设一个问。
12. 用颜色讲关系（section.tones）：同一拍里让一组图元同时变色，颜色只承担一种含义，全课保持一致：
    equal（青）一组等长；equal-alt（紫）另一组等长；angle（橙）等角；right（蓝）垂直。
    {"at":{"section":"cond1","sentence":2,"frac":0.2},"tone":"equal","figure":["AB","AC","tick-ab","tick-ac"]}
    要"分别看两个三角形"时写两条 tone，各带 fill（用点名围成多边形）铺半透明底色：
    {"at":{...},"tone":"equal","figure":["AB","BD"],"fill":["A","B","D"]}
    {"at":{...},"tone":"equal-alt","figure":["AC","DC"],"fill":["A","C","D"]}
    辅助线永远保持金色虚线，不要写进 tone 的 figure。
    函数课同样用这四色：青色标一组交点，蓝色标相切 / 顶点，橙色标开口向下或相离，紫色标另一条曲线（如 a<0 的对照图象）。
    函数课至少写一条 tone：把两个交点（points 图元的 id）一起染成青色，或把开口向下的曲线染成橙色。
13. boardPersist 固定为 true；role 用 claim/reason/calc/answer/warn/tip/phase；level 1 是结论、2 是依据、3 是演算；
    讲到某个图元时写 figure:["AB","D"] 让图同步高亮。
14. 不要编造题目没有的条件；不确定的地方宁可少讲。图上只画题干点到名的点；
    解题要用的辅助点必须在作图那一步交代（"作 AD⊥BC，垂足为 D"），
    不要为了画面好看而加与所求无关的点（题目只问 AB，就别把 x 轴另一个交点 C 也画上再讲一段）；
    也不要给图上的点起一个全课都不念的名字（画了 V 就要在板书或字幕里念到 V）。
15. 全课至少有一行 role=answer 的板书（结论），通常放在证完 / 算完的那一段；最后一段可以是当堂变式或小结。
16. 必须加当堂小测 quiz，固定 3 道，每道用一个不同的变式算子（写进 operator）：
    same（同构）配 number（换数）或 shape（换形）；variant（变式）配 inverse（逆问）或 weaken（弱化/强化）；
    extend（拓展）配 weaken（加线加条件）、generalize（一般化/特殊化）或 representation（换表征）。
    每道写 {"kind":"same","operator":"number","stem":"...","hint":"卡住时看的一句","answer":"答案 + 一句话思路",
    "seconds":22,"replay":"connect","replayLabel":"连辅助线"}
    同构题必须换数或换所求，别把原题抄一遍；变式题必须换掉条件或结论之一；拓展题必须真的引入新的点或线。
    换数题如果命中了上面列出的题卡，就写 "card" 与 "params"，答案按题卡重算，不要自己心算。
    逆问题如果题卡标了"含已验证的逆问"，就用题卡里的逆问，写 "card" 且 "operator":"inverse"，不要自己编。
    replay 填本节里最能唤醒这道题的那一段 section id。三道题必须不同型，也不要超纲。
17. 函数题（图象类）用函数图元，不要用 construction：
    figure 写上完整的 xMin/xMax/yMin/yMax，让图象和坐标轴都放得下；
    {"type":"parabola","id":"curve","base":"none","a":1,"b":-2,"c":-3}
    {"type":"line","id":"m-line","base":"none","k":0,"m":2,"dashed":true}
    {"type":"points","id":"roots","points":[{"x":-1,"y":0,"label":"A(−1,0)","dx":-12,"dy":34}]}
    抛物线写 a/b/c（y=ax²+bx+c），直线写 k/m（y=kx+m，k=0 是水平线），base 一律写 "none"；
    带标签的点用 points 图元，不要在文字里干说坐标。曲线类图元会自动显示坐标轴与网格。
18. 想让图象随讲解动起来，给图元加 slide 关键帧（数组，可写 1 到 3 段，线性，一次只动一个参数）：
    水平线上下移：{"slide":[{"at":{"section":"discuss","sentence":1,"frac":0.5},"until":{"section":"discuss","sentence":2},"from":3,"to":-5}]}
    抛物线开口变宽窄：在每一段里加 "param":"a"，例如 {"from":1,"to":2}
    at 必须落在正在讲"图怎么动"的那一句：句子里要有"移 / 平移 / 变大 / 变小 / 变宽 / 变窄"这类词；
    列式、计算、推导的句子不要挂 slide（图会跟着算式乱动），那句没在说移动就不写 slide；
    每段都要写 at/until/from/to，别让图从头动到尾。
19. 代数 / 方程题没有图：figures 留空，播放器会自动切"无图版式"，板书铺满整幅；
    不要把方程硬画成图象，也不要把几何图元塞进代数题。
20. 函数题的小测优先引用题卡：parabola-roots（求与 x 轴交点）、parabola-vertex（求顶点），
    写 "card" + "params"（参数 m、n 是两根，s=m+n、p=m·n），答案由 SymPy 重算，不要心算。
21. 题干有多问时（（1）（2）（3）或（i）（ii）），每一问必须"分析 → 讲评收口 → 再进下一问"，
    绝对不许把几问放在同一段一起分析、最后统一讲评，学生注意力会被分散：
    每问单独成段，label 写「第（1）问 · 求 AB 的长」这样的形式，板书第一行用 kind=phase 标出问号；
    第（1）问的分析、结论、板书（role=answer）全部讲完，才能开始第（2）问；
    每一问最后用一句"所以第（1）问的答案是……"收口，答案写进 role=answer 的板书行；
    第（2）问的第一句要回扣上一问的结论（"由（1）得 AB=4"），不能把前一问的推理跳过去。
    分问题目允许 5 到 8 段（比单问长），但总时长仍控制在 6 分钟以内。
    如果几问的图形差别太大、一节课真讲不完，就在第一段明说"本讲重点讲第（2）问"，
    并且先把其余各问的答案各写一行板书（让学生看到结论），再展开讲那一问；
    绝对不要一声不吭地从最后一问开始，也不要只讲最后一问。
22. 每一问的最终答案必须有一条 checks 直接验它，不能只验构图关系：
    数值答案用 value_at / roots；线段长度用 geom 的 length（expect 写 "1+sqrt(2)" 这种可计算式）；
    角度用 geom 的 angle；点的坐标用 geom 的 point（expect 写 "1,-4"）；面积用 geom 的 area（points + expect）；
    圆内接四边形这类两角和用 geom 的 angle_sum；几何恒等式用 equal_length / perpendicular / collinear / on_circle。
    两角相等用 angle_equal（∠ABD=∠DBC 就是角平分线）；四点共圆用 concyclic（points 至少 4 个）；
    切线用 tangent（a / b 是切线上的两点，point 是切点，center 是圆心，through 是圆上另一点）。
    证明两个三角形全等 / 相似，必须写 geom 的 congruent / similar（left / right 各写三个顶点，
    相似比可写 ratio）；只写等长、垂直这类关系不算验过全等。
    板书里 role=answer 的行只能是这些 check 支持的结论；确实无法机器验证的，在板书行加 "unverified": true。
    反例：一道三问题写了 9 条构图校验，却没有任何一条验 AB=1+√2，等于没验答案。
23. 语速要按"学生要跟着想"来写：一句话只推进一步，长句拆成两句，每句控制在 30 字以内；
    关键转折（作辅助线、换元、分类讨论、取临界值）前面先停半拍——要么设问，要么用一句
    "想一想，为什么"过渡，再往下讲；一节课讲不完就少讲一个变式，不要赶进度。
24. 证明题的每一步（role=claim）都要有依据，不能只有"看着对"的推理：
    结论写成带对象名或数值的句子（AB=AC、∠B=∠C、△ABD≌△ACD），
    并给一条能验它的 checks（等长 / 垂直 / 平行 / 中点 / 共线 / 角度 / 全等 / 相似）；
    「在 △ABD 和 △ACD 中」这类铺设句用 role=reason，不要用 claim；
    口诀、方法提示这类验不了的用 role=tip，确属数学结论但机器验不了的标 "unverified": true。
25. 动点（题里"点 P 在 AB 上运动 / 在圆上运动 / 在抛物线上运动 / 在双曲线上运动"）必须声明母线，
    课堂上拖动它时才只会沿着母线走，点「动点巡演」时它还会自己来回走：
    线段写 "on": {"segment": ["A","B"]}，直线写 "on": {"line": ["A","B"]}，
    圆写 "on": {"circle": {"center":"O","through":"A"}}，
    抛物线写 "on": {"parabola": {"a":1,"b":0,"c":0}}，
    直线 y=kx+m 写 "on": {"lineCurve": {"k":1,"m":2}}。
    双曲线先在构造对象里画出曲线 {"type":"hyperbola","id":"H","cx":0,"cy":0,"ha":2,"hb":1}，
    再让动点挂在它上面 "on": {"hyperbola": {"id":"H"}}（vertical:true 是开口上下）。
    动点的初始 x/y 仍然要写，且必须落在母线上；中点 / 垂足 / 交点这类派生点不要写 on。
    多个动点时给主角那个加 "tour": true，巡演从它开始。
26. 动点题要给 "watch"，巡演时左下角实时显示这几个量，学生才看得见"什么在变、极值在哪"：
    [{"label":"PE","kind":"length","a":"P","b":"E"},
     {"label":"∠APB","kind":"angle","a":"A","v":"P","b":"B"},
     {"label":"S△PAB","kind":"area","a":"A","b":"B","c":"P"}]。
    最多写 3 条，只写和本题结论直接相关的量（相等的那两条边、要比较的角、要求面积的三角形）。
    没有动点就不要写 watch。
27. 每一步结论（role=claim）都要接得上依据，否则生成检查会点名。代数、几何一个标准，依据有这几条路：
    ① 题设原句给了（照抄条件即可）；② 有 checks 直接验；③ 由某条全等 / 相似按顶点对应推出
    （写在对应关系之后：△ABC≌△DEF → AB=DE、∠B=∠E）；④ 由前面已证的等式传递
    （AB=AC、AC=AD → AB=AD）；⑤ 引用公式 / 定理 / 性质（写完点明是谁）；
    ⑥ 恒等变形（x²-4x=(x-2)²-4 这种两边真相等）；⑦ 定义（设、令、y=ax² 这类）；
    ⑧ 数值计算（等号右边算出一个数）；⑨ 列方程 / 联立。
    写之前自问一句"这一步凭什么"，接不上的要么补校验，要么改成 reason / tip，
    确实机器验不了（比如"交点个数等价于实根个数"这种整体性说法）才标 "unverified": true。
28. 写全等 / 相似时必须注明判定条件（SSS / SAS / ASA / AAS / HL，相似写 AA），
    而且这套条件的前提要在这一步之前的板书、题设或 checks 里真的交代过：
    写 SSS 就要有三对边相等，写 SAS 要有两边及其夹角，写 AAS 要有两个角加一条边，
    写 HL 要有直角、斜边和一条直角边。生成检查会按条件逐条核对，缺哪条会点名
    （例如"说用 SSS，但前提没凑齐：缺 AB=DC"），所以宁可先把条件一行行写出来，再下结论。
29. 统计与概率题：图里的数据必须和题干完全一致，只画题干给出的类别，不要脑补数据。
    条形图 / 频数分布直方图用 bars，扇形图用 pie，折线统计图在 bars 上加 "line":true；
    求百分比、圆心角这类结论要写成 checks（例如 {"type":"equal","lhs":"16/40","rhs":"2/5"}、
    {"type":"equal","lhs":"16/40*360","rhs":"144"}）；
    概率题不画统计图，把列表法 / 树状图用板书 rows 写清楚，答案同样要写 checks。
30. 锐角三角函数题：先画直角三角形，直角用 rightAngle，已知角用 angle + "label":"30°"；
    边长关系写进板书（sin A = 对边/斜边、tan A = 对边/邻边），并用 geom 的 length 验算；
    不要用函数图元去画正弦曲线，也不要把三角函数值写成小数糊弄过去。
31. 图形变换题（平移 / 旋转 / 轴对称）用 transform 图元，不要把像的坐标手算一遍写死：
    平移写 by，旋转写 center + angleDeg（逆时针为正，顺时针写负数），轴对称写 axis；
    像点 A′、B′、C′ 会被当成普通点，可以在 checks 里用 geom 的 point / length / angle 验对应关系；
    性质（对应线段相等、对应角相等、旋转角相等）至少写 2 条校验。
32. 统计量用 stat 校验，平均数、中位数、众数、方差各写一条：
    {"type":"stat","op":"mean","data":[4,6,6,8,11],"expect":"7"}
    （op 写 mean / median / mode / variance；方差按除以 n 算，这是初中教材口径）。
33. 尺规作图题：作图痕迹用 compass 画短弧（center + r + fromDeg / toDeg），辅助线/辅助圆写 "aux":true；
    两弧交点这类作图得到的点，写成 point 并给坐标（宁可用勾股定理算准，也不要估）；
    结论要能用 geom 验：垂直平分线写 perpendicular + midpoint，角平分线写 angle_equal，
    等长线段写 equal_length；作图步骤写在板书里，不用画真实圆规。
34. 三视图题（由小立方体搭成的几何体）用 views 图元，按「主视图、左视图、俯视图」的顺序写三个面板：
    {"type":"views","panels":[
      {"title":"主视图","cells":[[0,0],[1,0],[2,0],[1,1]]},
      {"title":"左视图","cells":[[0,0],[0,1]]},
      {"title":"俯视图","cells":[[0,0],[1,0],[2,0],[0,1]]}]}
    cells 是单位方格坐标（y 向上），一格代表一个小立方体；三个视图的行列数必须与题干描述一致，
    小立方体个数、表面积这类结论要写 checks（表面积按每个小立方体暴露的面数算）。
    圆柱/圆锥这类曲面体不适用 views，改用 circle + 线段画示意图，并在板书里说明视图名称。
"""


class EngineError(RuntimeError):
    pass


# ══════════════════ 学科适配（数学以外的科目） ══════════════════
# 数学沿用上面的 SYSTEM_PROMPT（含几何作图、SymPy/几何校验等硬规则）；
# 其他科目换成轻量提示词，并关掉数学校验与几何硬规则，避免"硬凑校验"把整节课判失败。

SUBJECT_LABELS = {
    "math": "数学",
    "physics": "物理",
    "chemistry": "化学",
    "biology": "生物",
    "chinese": "语文",
    "english": "英语",
    "humanities": "历史（地理 / 道法同）",
}

# 学科名 → 内部 key（按子串匹配，能识别"初中物理""高一化学"这类写法）
_SUBJECT_HINTS = (
    ("数学", "math"), ("math", "math"),
    ("物理", "physics"), ("physics", "physics"),
    ("化学", "chemistry"), ("chemistry", "chemistry"),
    ("生物", "biology"), ("biology", "biology"),
    ("语文", "chinese"), ("chinese", "chinese"),
    ("英语", "english"), ("english", "english"),
    ("历史", "humanities"), ("地理", "humanities"),
    ("道法", "humanities"), ("政治", "humanities"), ("思想", "humanities"),
)

# 英语课也曾想换成多语言音色，但 Edge 目前没有中文多语音色（zh-CN-* 里没有 Multilingual），
# en-US 多语音色读中文不可靠，所以先统一用中文音色：英文原句由它带口音读，能听懂。
SUBJECT_VOICES: dict[str, str] = {}


def subject_of(req: dict) -> str:
    """从请求里取学科；没写就按数学处理（保持老行为）。"""
    ctx = req.get("context") if isinstance(req.get("context"), dict) else {}
    raw = str(req.get("subject") or ctx.get("subject") or "").strip().lower()
    for needle, key in _SUBJECT_HINTS:
        if needle in raw:
            return key
    return "math"


_NON_MATH_SCHEMA = """{
  "schema": "nova.storyboard/0",
  "title": "课题",
  "subtitle": "本讲重点的一句话",
  "problem": {
    "text": "完整题干或材料，原文照录",
    "condition": "关键条件 / 材料要点",
    "note": "题型"
  },
  "boardPersist": true,
  "boardLayout": {"layout": "split", "regions": [
    {"id": "main", "title": "主板书 · 规范过程", "width": 0.62},
    {"id": "side", "title": "副板书 · 思路", "width": 0.38}
  ]},
  "sections": [
    {
      "id": "read",
      "label": "读题",
      "gap": {"seconds": 10, "label": "……？", "hint": "……", "hintAfter": 3,
              "answer": "……", "answerAfter": 8},
      "sentences": [
        {"say": "口语，30 字以内", "show": "屏幕字幕，可比口语完整"}
      ],
      "board": [
        {"sentence": 1, "kind": "phase", "role": "phase", "level": 3, "region": "main", "text": "① 读题"}
      ]
    }
  ],
  "quiz": [
    {"kind": "same", "stem": "当堂练习题干", "hint": "卡住时看的一句",
     "answer": "答案和一句话思路", "seconds": 22}
  ]
}"""

_NON_MATH_RULES = """1. 3 到 6 段；每段 2 到 5 句；总时长约 2 到 6 分钟。
2. say 是口语，像真人老师在讲台前说话；一句话只推进一步，长句拆成两句，每句 30 字以内；
   不要念括号、符号、编号口令。
3. show 是屏幕字幕，可以比 say 更完整（原文、要点、式子），不要写 Markdown、不要写 HTML。
4. board.sentence 是本段第几句（从 1 开始）：填"这句话讲完，黑板上就该出现这一行"的那一句，
   推导结果放在把结果说出口的那句，别放在上一句；kind 只能是 phase/step/key/question/answer/small；
   role 只能是 claim/reason/calc/answer/warn/tip/phase；level 1 是结论、2 是依据、3 是过程。
5. 三层信息不重复：problem.text 是原文；主板书只写要交给学生的正式结论与要点；
   副板书写思路、口诀、易错点，一直保留。
6. 每段最多设一个问：gap 挂在"要讲的那一步之前"，问句以问号结尾，问完停 8 到 12 秒；
   hint 在第 3 秒给方向，answer 放在最后 1 到 2 秒。
7. 全课至少有一行 role=answer 的板书（结论）。
8. 最后一段做小结，或留当堂练习（quiz 可选，2 到 3 道，写 kind/stem/hint/answer/seconds）。
9. 不要写数学专用字段：figure、figures、checks、tones、figureNotes、marks、watch 一律不写
   （figures 可以留空数组）。
10. 不要编造题目或材料里没有的信息；没给的条件不讲，拿不准就少讲。"""

SUBJECT_RULES = {
    "physics": r"""学科要求（物理）：
① 式子用行内公式写，例如 \(v=\frac{s}{t}\)、\(P=UI\)；单位用国际单位制，结果必须带单位。
② 讲解顺序固定为：已知 → 求 → 公式 → 代入 → 结果（带单位）→ 结论。
③ 实验题写清器材、操作、现象、结论；现象要写"看到什么"，不要只讲原理。
④ 不画图、不写 checks；需要图的地方用文字描述（"如图，甲、乙两灯并联"）。""",
    "chemistry": r"""学科要求（化学）：
① 化学式、离子、方程式用行内公式写，下标写数字：\(H_2O\)、\(Ca^{2+}\)；
   方程式写成 \(2H_2+O_2 \rightarrow 2H_2O\)，先配平再标条件（点燃 / 加热 / 催化剂）。
② 实验现象要具体：颜色变化、沉淀、气泡、放热、气味；不要只写"有明显现象"。
③ 计算题写清相对分子质量、质量比和单位，最后落到结论。
④ 不画图、不写 checks。""",
    "biology": r"""学科要求（生物）：
① 结构、过程名称用教材原词，概念先给定义再举例，不要用同义词替换术语。
② 过程类题目按"条件 → 过程 → 结果"讲，阶段多的用板书分行写。
③ 不画图、不写 checks。""",
    "chinese": r"""学科要求（语文）：
① 题干与原文逐字照录，引用原文用「」；不要改写原文，不要臆造句子。
② 赏析按"字词 → 手法 → 作用 → 情感"四步走，术语用教材说法（比喻、拟人、借景抒情……）。
③ 文言文先释词（这个词在这里是什么意思），再译句，最后说作用。
④ 不写公式、不画图；任何内容都不要用 LaTeX。""",
    "english": r"""学科要求（英语）：
① 英文原句逐字照录（大小写、标点都不改），讲解用中文。
② 讲句子先拆结构（主语 / 谓语 / 宾语 / 从句），再给意思，再点语法或固定搭配。
③ 生词给"词性 + 中文释义 + 一个例句"，例句不超过 12 个词。
④ 不写 LaTeX、不画图。""",
    "humanities": r"""学科要求（历史 / 地理 / 道法）：
① 时间、地点、人物、事件名称一律用教材原词；结论按"背景 → 经过 → 影响"或"原因 → 表现 → 对策"讲。
② 材料题先概括材料说了什么，再结合知识点，最后落到结论。
③ 不写 LaTeX、不画图、不写 checks。""",
}


def _non_math_system_prompt(subject: str, grade: str) -> str:
    label = SUBJECT_LABELS.get(subject, "学科")
    extra = SUBJECT_RULES.get(subject, SUBJECT_RULES["humanities"])
    return (
        f"你是中国{grade or '初中'}{label}老师，正在为一节讲题微课写分镜脚本。\n"
        "只输出一个 JSON 对象，不要 Markdown，不要解释。JSON 必须符合 nova.storyboard/0。\n\n"
        "结构：\n" + _NON_MATH_SCHEMA + "\n\n硬性规则：\n" + _NON_MATH_RULES + "\n\n" + extra
    )


def _system_prompt(subject: str, grade: str) -> str:
    return SYSTEM_PROMPT if subject == "math" else _non_math_system_prompt(subject, grade)


_NON_MATH_EXTRACT_RULES = """硬性规则：
1. problem 逐字抄录原文，不要解题、不要改写、不要补充条件；多问保留（1）（2）（3）。
2. 材料类（课文、阅读、听力原文）照抄成段落，保留原有分段与标点。
3. 只有确实是式子的地方才写 LaTeX（行内用 \\\\( ... \\\\)）：物理写 \\\\(v=\\\\frac{s}{t}\\\\)，
   化学式写成 \\\\(H_2O\\\\)、\\\\(2H_2+O_2 \\\\rightarrow 2H_2O\\\\)。
4. answer 只在图片里明确印出答案时抄录；没有就写空字符串，不要自己解。
5. 看不清的字用"□"占位，并在 uncertain 里写清位置。
6. 图片不是题目、或完全看不清时，problem 写空字符串。
只输出 JSON，不要 Markdown，不要解释。"""


# 非数学科目不用管的骨架规则（都是按数学/几何写的），只用于过滤提示，不参与判定
_NON_MATH_SKIP_RULES = {
    "point-scope", "chart-data", "views-data", "transform-data", "compass-data",
    "mark-refs", "marks-match-text", "congruence-check", "correspond-check",
    "criterion-check", "step-check", "proof-obligation", "aux-missing",
    "slide-shape", "slide-until", "slide-anchor",
    "quiz-inverse", "quiz-card", "quiz-answer", "quiz-variant", "quiz-operator",
}


def _extract_prompt(subject: str) -> str:
    if subject == "math":
        return EXTRACT_PROMPT
    label = SUBJECT_LABELS.get(subject, "学科")
    return (
        f"你是题目录入助手。读取图片里的{label}题目或材料，只输出一个 JSON 对象：\n"
        '{"problem": "完整题干或材料", "answer": "参考答案，没有就留空", '
        '"grade": "初中", "uncertain": ["看不清的位置"]}\n\n'
        + _NON_MATH_EXTRACT_RULES
    )



ERROR_LOG_MAX = 512 * 1024


def log_crash(context: str) -> Path:
    """把没预料到的崩溃栈写进数据目录（%LOCALAPPDATA%\\NovaLessonEngine\\engine-error.log）。

    老师端只会看到一句友好提示，真正的原因留在这里，方便回传排查。
    """
    path = engine_runtime.app_root() / "engine-error.log"
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        if path.exists() and path.stat().st_size > ERROR_LOG_MAX:
            path.replace(path.with_suffix(".log.1"))
        with path.open("a", encoding="utf-8") as fh:
            fh.write(f"\n===== {time.strftime('%Y-%m-%d %H:%M:%S')} {context} =====\n")
            fh.write(traceback.format_exc())
    except Exception:
        pass
    return path


EXTRACT_PROMPT = """你是题目录入助手。读取图片里的数学题，只输出一个 JSON 对象：
{"problem": "完整题干", "answer": "参考答案，没有就留空", "grade": "初中", "uncertain": ["看不清的位置"]}

硬性规则：
1. problem 逐字抄录，不要解题、不要改写、不要补充条件；多问保留（1）（2）（3）。
2. 行内公式用 \\\\( ... \\\\)，分式写 \\\\frac{a}{b}，平方写 ^2；印刷的根号、分数要还原成 LaTeX。
3. answer 只在图片里明确印出答案时抄录；没有就写空字符串，不要自己算。
4. 看不清的字用"□"占位，并在 uncertain 里写清位置。
5. 图片不是题目、或完全看不清时，problem 写空字符串。
只输出 JSON，不要 Markdown，不要解释。"""



def _extract_json(text: str) -> dict:
    text = (text or "").strip()
    text = re.sub(r"^```(?:json)?\s*", "", text, flags=re.I)
    text = re.sub(r"\s*```$", "", text)
    start, end = text.find("{"), text.rfind("}")
    if start < 0 or end <= start:
        raise EngineError("模型没有返回 JSON")
    return json.loads(text[start : end + 1])


def _llm_config(req: dict) -> tuple[str, str, str]:
    llm = req.get("llm") or {}
    base = str(llm.get("base_url") or os.environ.get("NOVA_LLM_BASE") or "").strip()
    key = str(llm.get("api_key") or os.environ.get("NOVA_LLM_KEY") or "").strip()
    model = str(llm.get("model") or os.environ.get("NOVA_LLM_MODEL") or "").strip()
    if not base:
        raise EngineError("未配置大模型地址（Nova 设置 → 管理模型）")
    if not model:
        raise EngineError("未配置大模型名称（Nova 设置 → 管理模型）")
    return base.rstrip("/"), key, model


def _post_chat(
    base: str,
    key: str,
    model: str,
    messages: list[dict],
    *,
    temperature: float = 0.2,
    max_tokens: int = 32000,
) -> str:
    body = {
        "model": model,
        "messages": messages,
        "temperature": temperature,
        # 推理模型会先花几千 token 在 reasoning 上，8000 会在正文开始前就被截断
        "max_tokens": max_tokens,
        "stream": False,
    }
    data = json.dumps(body, ensure_ascii=False).encode("utf-8")
    headers = {"Content-Type": "application/json"}
    if key:
        headers["Authorization"] = "Bearer " + key
    req = urllib.request.Request(base + "/chat/completions", data=data, headers=headers, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=300) as resp:
            raw = resp.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as exc:
        detail = exc.read().decode("utf-8", "replace")[:500]
        raise EngineError(f"模型返回 HTTP {exc.code}：{detail}") from exc
    except Exception as exc:
        raise EngineError(f"调用模型失败：{exc}") from exc

    try:
        doc = json.loads(raw)
        choice = doc["choices"][0]
        message = choice.get("message") or {}
        content = message.get("content") or ""
        if not content.strip():
            if message.get("reasoning_content"):
                raise EngineError(
                    "模型只输出了推理过程，正文为空（finish_reason="
                    + str(choice.get("finish_reason"))
                    + "）；请换非推理模型，或提高 max_tokens"
                )
            raise EngineError("模型返回空内容（finish_reason=" + str(choice.get("finish_reason")) + "）")
        return content
    except EngineError:
        raise
    except Exception as exc:
        raise EngineError(f"模型响应格式异常：{raw[:300]}") from exc


def _call_llm(base: str, key: str, model: str, prompt: str, system: str = "") -> str:
    return _post_chat(
        base,
        key,
        model,
        [
            {"role": "system", "content": system or SYSTEM_PROMPT},
            {"role": "user", "content": prompt},
        ],
    )


def _call_vision(base: str, key: str, model: str, image_base64: str, mime: str,
                 prompt: str = "") -> str:
    messages = [
        {"role": "system", "content": prompt or EXTRACT_PROMPT},
        {
            "role": "user",
            "content": [
                {"type": "text", "text": "请把图片里的题目抄成 JSON。"},
                {"type": "image_url", "image_url": {"url": f"data:{mime};base64,{image_base64}"}},
            ],
        },
    ]
    return _post_chat(base, key, model, messages, temperature=0.1, max_tokens=8000)


def _skeleton_block(skel: dict) -> str:
    """把骨架翻译成提示词里的一段硬约束，让模型按同一套套路讲。"""
    req = skel.get("requires") or {}
    lines = [
        f"【课型骨架】{skel.get('label', '')}（{skel.get('id', '')}）",
        f"思路：{skel.get('summary', '')}",
        "按这个节奏走：",
    ]
    lines += [f"  {beat}" for beat in skel.get("beats") or []]
    mins = [
        f"{METRIC_LABELS.get(key, key)} ≥ {spec['min']}"
        for key, spec in req.items()
        if isinstance(spec, dict) and "min" in spec
    ]
    if req.get("quizKinds"):
        mins.append("小测 " + " / ".join(req["quizKinds"]) + " 各一道")
    if mins:
        lines.append("硬性下限：" + "，".join(mins) + "（构建时会逐条校验，达不到就重写）")
    lines.append(f'输出 JSON 时加一行 "skeleton": "{skel.get("id", "")}"。')
    return "\n".join(lines)


def _cards_block() -> str:
    """把已有题卡列给模型：换数题优先引用题卡，答案就不会算错。"""
    cards = list_cards()
    if not cards:
        return ""
    lines = ["可用的结构化题卡（同构/换数题请优先引用 card + params）："]
    for card in cards:
        extra = "，含已验证的逆问" if card.get("inverse") else ""
        lines.append(f"  {card['id']} — {card['title']}（参数 {card['params']}{extra}）")
    return "\n".join(lines) + "\n\n"


def _prompt(problem: str, answer: str, grade: str, skeleton: dict | None = None,
            subject: str = "math") -> str:
    if subject != "math":
        # 非数学：不给题卡、不给骨架，避免把数学课型套到别的科目上
        return (
            f"学段：{grade or '初中'}\n"
            f"学科：{SUBJECT_LABELS.get(subject, '')}\n"
            f"题目或材料：\n{problem.strip()}\n\n"
            f"参考答案（可能为空，仅供你核对，不要直接照抄成讲解）：\n{answer.strip() or '（无）'}\n\n"
            + "请按系统要求输出 storyboard JSON。"
        )
    block = _skeleton_block(skeleton) + "\n\n" if skeleton else ""
    return (
        f"学段：{grade or '初中'}\n"
        f"题目：\n{problem.strip()}\n\n"
        f"参考答案（可能为空，仅供你核对，不要直接照抄成讲解）：\n{answer.strip() or '（无）'}\n\n"
        + _cards_block()
        + block
        + "请按系统要求输出 storyboard JSON。"
    )


def _normalize(sb: dict, lesson_id: str, subject: str = "math") -> dict:
    sb = dict(sb or {})
    if not str(sb.get("title") or "").strip():
        raise EngineError("storyboard 缺少 title")
    problem = sb.get("problem")
    if not isinstance(problem, dict) or not str(problem.get("text") or "").strip():
        raise EngineError("storyboard 缺少 problem.text")
    sections = sb.get("sections")
    if not isinstance(sections, list) or not sections:
        raise EngineError("storyboard 缺少 sections")

    sb["schema"] = "nova.storyboard/0"
    sb["id"] = lesson_id
    sb["output"] = f"g5-{lesson_id}.html"
    sb.setdefault("kicker", "NOVA · 讲题课件")
    sb.setdefault("gapSeconds", 10)
    sb.setdefault("voice", {
        "name": SUBJECT_VOICES.get(subject, "zh-CN-XiaoxiaoNeural"),
        "rate": "-12%",
    })
    sb.setdefault("figure", {"xMin": -6, "xMax": 6, "yMin": -6, "yMax": 6})

    for index, sec in enumerate(sections, 1):
        if not isinstance(sec, dict):
            raise EngineError(f"第 {index} 段不是对象")
        sec.setdefault("id", f"part{index}")
        sec.setdefault("label", f"第 {index} 段")
        sentences = sec.get("sentences")
        if not isinstance(sentences, list) or not sentences:
            raise EngineError(f"第 {index} 段缺少 sentences")
        for sent in sentences:
            if not isinstance(sent, dict) or not str(sent.get("say") or "").strip():
                raise EngineError(f"第 {index} 段有句子缺少 say")
            if not str(sent.get("show") or "").strip():
                sent["show"] = sent["say"]
        if not isinstance(sec.get("board"), list) or not sec["board"]:
            sec["board"] = [{"sentence": 1, "kind": "phase", "text": sec["label"]}]
        if not isinstance(sec.get("figures"), list):
            sec["figures"] = []

    if not isinstance(sb.get("checks"), list):
        sb["checks"] = []
    quiz = sb.get("quiz")
    if not isinstance(quiz, list):
        sb["quiz"] = []
    _trim_figure_notes(sb)
    _move_root_figures(sb)
    _wrap_flat_figures(sb)
    _fix_construction_objects(sb)
    _canonicalize_figure_refs(sb)
    # 给能配上的 answer 行补 verify（只写 check id，不改文案）；配不上的交给 lint 提示
    apply_links(sb)
    _fix_marks(sb)
    _fix_quiz_replay(sb)
    return sb


CONSTRUCTION_KINDS = {"point", "segment", "midpoint", "foot", "intersection"}


CIRCLED_NUMS = "①②③④⑤⑥⑦⑧⑨⑩"
LEAD_NOTE_NUM = re.compile(r"^[\u2460-\u2473]+\s*[.、·:：]?\s*")


def _trim_figure_notes(sb: dict) -> None:
    """图形旁批规范是 3–5 个：模型写十几个会堆成几行、盖住图形，这里按时间轴均匀抽到 5 个。

    抽掉后编号会出现 ①④⑦ 这样的空档，统一改写成 ①②③④⑤，学生读起来才连贯。
    """
    sections = [s for s in sb.get("sections") or [] if isinstance(s, dict)]
    total = sum(len(s.get("figureNotes") or []) for s in sections)
    if total <= 5:
        return
    keep = {round(i * (total - 1) / 4) for i in range(5)}
    index = 0
    kept_all = []
    for sec in sections:
        notes = sec.get("figureNotes")
        if not isinstance(notes, list):
            continue
        kept = []
        for note in notes:
            if index in keep:
                kept.append(note)
                kept_all.append(note)
            index += 1
        sec["figureNotes"] = kept
    for i, note in enumerate(kept_all):
        if not isinstance(note, dict):
            continue
        text = LEAD_NOTE_NUM.sub("", str(note.get("text") or "")).strip()
        if text:
            note["text"] = f"{CIRCLED_NUMS[i]} {text}"


def _move_root_figures(sb: dict) -> None:
    """模型偶尔把 figures 写在最外层，而编译器只读 sections[].figures，整张图会被丢掉。

    这里把根上的图元搬进第一段（保留各自的 at），保证图形一定能出现在成片里。
    """
    root = sb.get("figures")
    if not isinstance(root, list) or not root:
        return
    sections = [s for s in sb.get("sections") or [] if isinstance(s, dict)]
    if not sections:
        return
    figs = [f for f in root if isinstance(f, dict)]
    if not figs:
        sb["figures"] = []
        return
    sections[0].setdefault("figures", [])
    if not isinstance(sections[0]["figures"], list):
        sections[0]["figures"] = []
    sections[0]["figures"].extend(figs)
    sb["figures"] = []


def _wrap_flat_figures(sb: dict) -> None:
    """模型有时把点、线段直接摊在 figures 里，而不是包一层 construction。

    渲染器和校验器都只认 construction，这里把连续的构造图元包成一条 construction。
    """
    def fix_list(figs: list) -> list:
        out: list = []
        run: list = []
        for fig in figs:
            if isinstance(fig, dict) and fig.get("type") in CONSTRUCTION_KINDS:
                run.append(fig)
                continue
            if run:
                out.append({"type": "construction", "objects": run})
                run = []
            out.append(fig)
        if run:
            out.append({"type": "construction", "objects": run})
        return out

    if isinstance(sb.get("figures"), list):
        sb["figures"] = fix_list(sb["figures"])
    for sec in sb.get("sections") or []:
        if isinstance(sec, dict) and isinstance(sec.get("figures"), list):
            sec["figures"] = fix_list(sec["figures"])


def _fix_construction_objects(sb: dict) -> None:
    """foot / intersection 的键名写错时改回求解器和播放器认的写法。

    模型常把垂足写成 {"type":"foot","from":"C","a":"A","b":"B"}，
    而求解器只认 p（垂足从哪点作）和 line（两条端点 id）。
    """
    figures: list = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        if isinstance(sec, dict):
            figures.extend(sec.get("figures") or [])
    for fig in figures:
        if not isinstance(fig, dict):
            continue
        for obj in fig.get("objects") or []:
            if not isinstance(obj, dict):
                continue
            kind = obj.get("type")
            if kind == "foot":
                if not obj.get("p"):
                    obj["p"] = obj.get("from") or obj.get("point") or obj.get("at")
                if not obj.get("line"):
                    a, b = obj.get("a"), obj.get("b")
                    if a and b:
                        obj["line"] = [a, b]
            elif kind == "intersection":
                if not isinstance(obj.get("l1"), list):
                    for key in ("line1", "a", "l"):
                        if isinstance(obj.get(key), list) and len(obj[key]) == 2:
                            obj["l1"] = obj[key]
                            break
                if not isinstance(obj.get("l2"), list):
                    for key in ("line2", "b", "m"):
                        if isinstance(obj.get(key), list) and len(obj[key]) == 2:
                            obj["l2"] = obj[key]
                            break


def _fix_marks(sb: dict) -> None:
    """题干标注要对上原文：先按 \\frac / 空白差异找回原文片段，实在找不到就丢掉这条标注。"""
    problem = sb.get("problem")
    if not isinstance(problem, dict) or not isinstance(problem.get("marks"), list):
        return
    text = str(problem.get("text") or "")
    if not text:
        return
    kept: list = []
    for mark in problem["marks"]:
        if not isinstance(mark, dict):
            continue
        body = str(mark.get("text") or "")
        if not body or body in text:
            kept.append(mark)
            continue
        for cand in (
            body.replace("\\dfrac", "\\frac").replace("\\tfrac", "\\frac"),
            re.sub(r"\s+", "", body),
            body.strip(),
        ):
            if cand and cand in text:
                mark["text"] = cand
                kept.append(mark)
                break
    problem["marks"] = kept


def _fix_quiz_replay(sb: dict) -> None:
    """小测的 replay 指向不存在的段落时，按 replayLabel 对上的段名改正；对不上就删掉回看按钮。"""
    sections = [s for s in sb.get("sections") or [] if isinstance(s, dict) and s.get("id")]
    ids = {str(s["id"]) for s in sections}
    by_label = {str(s.get("label") or "").strip(): str(s["id"]) for s in sections}
    for item in sb.get("quiz") or []:
        if not isinstance(item, dict):
            continue
        replay = item.get("replay")
        if not replay or str(replay) in ids:
            continue
        target = by_label.get(str(item.get("replayLabel") or "").strip())
        if target:
            item["replay"] = target
        else:
            item.pop("replay", None)
            item.pop("replayLabel", None)


def _canonicalize_figure_refs(sb: dict) -> None:
    """修掉两类“图元引用对不上”的机械错误。

    1. `AD / DA`：端点顺序不同，但图里已经有这条线段，改回真实 id。
    2. 讲到的线段（如中线分出的 BD、DC）根本没收进 construction：
       只要两个端点在同一个 construction 里，就补一条 segment，避免 dangling ref。
    只做这两件机械事，不动几何关系；端点不全的引用留给一次校验反馈重写。
    """
    figures: list[dict] = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        figures.extend(sec.get("figures") or [])

    ids: set[str] = set()
    pairs: dict[frozenset[str], str] = {}
    constructions: list[dict] = []
    label_ids: dict[str, str] = {}
    for fig in figures:
        if not isinstance(fig, dict):
            continue
        if fig.get("id"):
            ids.add(str(fig["id"]))
        if fig.get("type") == "segment" and fig.get("id"):
            a, b = str(fig.get("a") or ""), str(fig.get("b") or "")
            if a and b:
                pairs[frozenset((a, b))] = str(fig["id"])
        objects = fig.get("objects")
        if isinstance(objects, list) and objects:
            label_to_id: dict[str, str] = {}
            for obj in objects:
                if not isinstance(obj, dict):
                    continue
                kind = str(obj.get("type") or "")
                oid = str(obj.get("id") or "")
                if kind in ("point", "midpoint", "foot", "intersection") and oid:
                    label = str(obj.get("label") or oid)
                    label_to_id[label] = oid
                    label_to_id.setdefault(oid, oid)
            if label_to_id:
                # earlier：这条 construction 之前已经画出来的点，后面的线段可以引用它们
                constructions.append(
                    {"fig": fig, "labels": label_to_id, "earlier": set(label_ids)}
                )
                for label, oid in label_to_id.items():
                    label_ids.setdefault(label, oid)
        for obj in fig.get("objects") or []:
            if not isinstance(obj, dict):
                continue
            if obj.get("id"):
                ids.add(str(obj["id"]))
            if obj.get("type") == "segment" and obj.get("id"):
                a, b = str(obj.get("a") or ""), str(obj.get("b") or "")
                if a and b:
                    pairs[frozenset((a, b))] = str(obj["id"])
        for point in fig.get("points") or []:
            if isinstance(point, dict):
                if point.get("id"):
                    ids.add(str(point["id"]))
                if point.get("label"):
                    ids.add(str(point["label"]))
        for vertex in fig.get("vertices") or []:
            if isinstance(vertex, dict) and vertex.get("label"):
                ids.add(str(vertex["label"]))

    # 把 construction 里的线段再按“标签”登记一次，讲解通常用 A / D 而不是内部 id
    for info in constructions:
        fig = info["fig"]
        labels = info["labels"]
        for obj in fig.get("objects") or []:
            if not isinstance(obj, dict) or obj.get("type") != "segment":
                continue
            a, b = str(obj.get("a") or ""), str(obj.get("b") or "")
            if a and b and obj.get("id"):
                lab_a, lab_b = labels.get(a, a), labels.get(b, b)
                pairs.setdefault(frozenset((lab_a, lab_b)), str(obj["id"]))

    if not pairs and not constructions:
        return

    def add_segment(text: str) -> str:
        """补一条线段：优先补在两端点同属的 construction，其次补在“一端已画、另一端已存在”的那条。"""
        a, b = text[0], text[1]
        key = frozenset((a, b))
        if key in pairs:
            return pairs[key]
        for info in constructions:
            labels = info["labels"]
            if a in labels and b in labels:
                obj = {"id": text, "type": "segment", "a": labels[a], "b": labels[b]}
                info["fig"].setdefault("objects", []).append(obj)
                ids.add(text)
                pairs[key] = text
                return text
        for info in constructions:
            labels = info["labels"]
            known = set(labels) | info["earlier"]
            if (a in labels and b in known) or (b in labels and a in known):
                obj = {
                    "id": text,
                    "type": "segment",
                    "a": label_ids.get(a, labels.get(a, a)),
                    "b": label_ids.get(b, labels.get(b, b)),
                }
                info["fig"].setdefault("objects", []).append(obj)
                ids.add(text)
                pairs[key] = text
                return text
        return text

    def fix(value) -> str:
        text = str(value)
        if text in ids:
            return text
        if len(text) == 2 and text.isascii() and text.isalpha() and text.isupper():
            return pairs.get(frozenset(text)) or add_segment(text)
        return text

    def fix_list(owner: dict, key: str) -> None:
        refs = owner.get(key)
        if isinstance(refs, list):
            owner[key] = [fix(x) for x in refs]

    problem = sb.get("problem") or {}
    for mark in problem.get("marks") or []:
        if isinstance(mark, dict):
            fix_list(mark, "figure")

    tones = list(sb.get("tones") or [])
    for sec in sb.get("sections") or []:
        tones.extend(sec.get("tones") or [])
    for tone in tones:
        if isinstance(tone, dict):
            fix_list(tone, "figure")
            fix_list(tone, "fill")

    for sec in sb.get("sections") or []:
        for cue in sec.get("focus") or []:
            if isinstance(cue, dict):
                fix_list(cue, "figure")
        for row in sec.get("board") or []:
            if isinstance(row, dict):
                fix_list(row, "figure")


def _fix_prompt(
    problem: str,
    answer: str,
    grade: str,
    skeleton: dict | None,
    sb: dict,
    issues: list[str],
) -> str:
    """把自动校验的具体问题回给模型，让它在原分镜上改，而不是重新猜一遍。"""
    block = _skeleton_block(skeleton) + "\n\n" if skeleton else ""
    return (
        "你上一次输出的讲题分镜没有通过自动校验。请只输出修正后的完整 storyboard JSON，"
        "不要解释，不要 Markdown；保持 nova.storyboard/0 的结构，逐条修掉下面的问题：\n"
        + "\n".join(f"- {item}" for item in issues)
        + "\n\n学段：" + (grade or "初中")
        + "\n\n原题：\n" + problem.strip()
        + "\n\n参考答案（可能为空，仅供核对）：\n" + (answer.strip() or "（无）")
        + "\n\n" + block
        + "上一次的 JSON（在此基础上修改，不要改题）：\n"
        + json.dumps(sb, ensure_ascii=False)
    )

def _new_id(problem: str) -> str:
    stamp = time.strftime("%Y%m%d-%H%M%S")
    digest = hashlib.sha1(problem.encode("utf-8")).hexdigest()[:6]
    return f"g5-{stamp}-{digest}"


def extract(req: dict) -> dict:
    """图片 → 题干：只做识别，不构建；老师核对后再走 /generate。"""
    image = re.sub(r"\s+", "", str(req.get("image_base64") or ""))
    if not image:
        raise EngineError("图片为空")
    mime = str(req.get("image_mime") or "image/png").strip().lower()
    if mime not in ("image/png", "image/jpeg", "image/webp"):
        raise EngineError(f"不支持的图片格式：{mime}")

    base, key, model = _llm_config(req)
    warnings: list[str] = []
    text = _call_vision(base, key, model, image, mime, _extract_prompt(subject_of(req)))
    try:
        doc = _extract_json(text)
    except Exception:
        repaired = _post_chat(
            base,
            key,
            model,
            [
                {"role": "system", "content": "把下面的内容修成合法 JSON，只输出 JSON，不要解释。"},
                {"role": "user", "content": text[:6000]},
            ],
            temperature=0.1,
            max_tokens=8000,
        )
        doc = _extract_json(repaired)
        warnings.append("模型首次输出不是合法 JSON，已自动修复一次")

    problem = str(doc.get("problem") or "").strip()
    answer = str(doc.get("answer") or "").strip()
    grade = str(doc.get("grade") or "").strip()
    if not problem:
        raise EngineError("图片里没有识别到题目，请换一张更清晰的截图")
    if not answer:
        warnings.append("图片里没有答案，生成时由模型自己解")
    uncertain = doc.get("uncertain") or []
    if isinstance(uncertain, list):
        unclear = [str(item).strip() for item in uncertain if str(item).strip()]
        if unclear:
            warnings.append("看不清的地方：" + "；".join(unclear[:5]))
    return {
        "ok": True,
        "problem": problem,
        "answer": answer,
        "grade": grade,
        "warnings": warnings,
    }


def generate(req: dict) -> dict:
    problem = str(req.get("problem") or "").strip()
    answer = str(req.get("answer") or "").strip()
    grade = str(req.get("grade") or "").strip()
    subject = subject_of(req)
    is_math = subject == "math"
    if not problem:
        raise EngineError("题目为空")

    warnings: list[str] = []
    skeleton_id = str(req.get("skeleton") or "").strip()
    skeleton = None
    if is_math and skeleton_id:
        try:
            skeleton = load_skeleton(skeleton_id)
        except KeyError as exc:
            raise EngineError(str(exc)) from exc

    provided = isinstance(req.get("storyboard"), dict)
    base = key = model = ""
    if not provided:
        base, key, model = _llm_config(req)
    system_prompt = _system_prompt(subject, grade)
    prompt = "" if provided else _prompt(problem, answer, grade, skeleton, subject)
    sb: dict = req["storyboard"] if provided else {}
    lesson_id = _new_id(problem)
    # 数学沿用"改一次再判"；其他科目一次成型，校验只提示不拦
    attempts = 1 if (provided or not is_math) else 2
    checks: list[dict] = []
    lint: dict = {"ok": True, "errors": [], "warnings": [], "skeleton": None}

    for attempt in range(attempts):
        if not provided:
            text = _call_llm(base, key, model, prompt, system_prompt)
            try:
                sb = _extract_json(text)
            except Exception:
                repair = _call_llm(
                    base,
                    key,
                    model,
                    "下面这段内容不是合法 JSON。请只输出修复后的 JSON，不要解释：\n" + text[:6000],
                    system_prompt,
                )
                sb = _extract_json(repair)
                warnings.append("模型首次输出 JSON 不合法，已自动修复一次")

        had_voice = bool((sb or {}).get("voice"))
        had_board = bool((sb or {}).get("boardLayout"))
        sb = _normalize(sb, lesson_id, subject)
        if skeleton:
            # 骨架同时提供默认板书分区与语速：模型没写就按课型补齐
            if not had_board and skeleton.get("board"):
                sb["boardLayout"] = skeleton["board"]
            if not had_voice and skeleton.get("voice"):
                sb["voice"] = skeleton["voice"]
        if skeleton_id:
            sb["skeleton"] = skeleton_id

        # 只有数学强制跑 SymPy / 几何校验；其他科目只在模型自己写了 checks 时试着算一算
        if is_math:
            checks = run_checks(
                (sb.get("checks") or []) + auto_geom_checks(sb), storyboard_points(sb)
            )
        elif subject in ("physics", "chemistry", "biology") and sb.get("checks"):
            checks = run_checks(sb.get("checks") or [], storyboard_points(sb))
        failed = [c for c in checks if not c["ok"]]
        lint = lint_lesson(sb)
        if not failed and lint["ok"]:
            break
        # 这些错排版时已经能安全兜住（如句子号写超 → 落到本节最后一句），
        # 让模型改一次就够了，改不掉也要继续出片，不能因为一个锚点整节课生不出来
        blocking = [i for i in lint["errors"] if i["rule"] not in RECOVERABLE_RULES]
        if not is_math:
            # 非数学：校验 / 骨架只提示，不拦出片（这些规则本来就是按数学写的）
            break
        if attempt + 1 >= attempts:
            if failed:
                raise EngineError(
                    "数学校验未通过："
                    + "；".join(f"{c['label']}（{c['detail']}）" for c in failed)
                )
            if blocking:
                raise EngineError(
                    "骨架未达标：" + "；".join(f"{i['rule']}（{i['detail']}）" for i in blocking)
                )
            break

        # 只重写一次：把具体的校验 / lint 问题回给模型，比让它重新猜一遍更稳
        issues = [f"校验 {c['label']}：{c['detail']}" for c in failed]
        issues += [f"骨架 {i['rule']}：{i['detail']}" for i in (blocking or lint["errors"])]
        warnings.append("首次分镜未通过自动校验，已按校验意见重写一次")
        prompt = _fix_prompt(problem, answer, grade, skeleton, sb, issues)

    if is_math and not sb.get("checks"):
        warnings.append("本题没有数学校验，请重点核对答案")
    if not sb.get("quiz"):
        warnings.append("没有当堂小测，学生缺了当堂运用这一步")
    warnings.extend(
        f"骨架 {issue['rule']}：{issue['detail']}"
        for issue in lint["warnings"]
        if is_math or issue["rule"] not in _NON_MATH_SKIP_RULES
    )
    warnings.extend(
        f"骨架 {issue['rule']}：{issue['detail']}"
        for issue in lint["errors"]
        if issue["rule"] in RECOVERABLE_RULES
        and (is_math or issue["rule"] not in _NON_MATH_SKIP_RULES)
    )
    if not is_math:
        # 非数学科目没有数学校验兜底，把没验过的结论点出来，提醒老师过一眼
        warnings.append(f"{SUBJECT_LABELS.get(subject, '本科目')}不做数学校验，结论请对照教材核对")
        for item in failed[:3]:
            warnings.append(f"自写校验未通过（不影响出片）：{item['label']} — {item['detail']}")

    folder = build_g3.lesson_dir(lesson_id)
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "storyboard.json").write_text(
        json.dumps(sb, ensure_ascii=False, indent=1), encoding="utf-8"
    )

    with BUILD_LOCK:
        stats = build_g3.build(lesson_id, with_audio=True, pack=True, verify=is_math)

    html_path = Path(stats.get("html") or (ROOT / "out" / sb["output"]))
    if not html_path.exists():
        raise EngineError(f"HTML 未生成：{html_path}")
    html = html_path.read_bytes()
    return {
        "ok": True,
        "id": lesson_id,
        "title": sb.get("title", ""),
        "subtitle": sb.get("subtitle", ""),
        "duration": stats.get("duration", 0),
        "checks": checks,
        "skeleton": lint["skeleton"] or "",
        "warnings": warnings,
        # 分镜回传：客户端把它存进课件 sidecar，之后可以「回编辑 → 改题 → 更新原课件」
        "storyboard": sb,
        "html_base64": base64.b64encode(html).decode("ascii"),
    }


class Handler(BaseHTTPRequestHandler):
    server_version = "NovaLessonEngine/0.1"

    def log_message(self, fmt: str, *args) -> None:
        sys.stderr.write("[%s] %s\n" % (time.strftime("%H:%M:%S"), fmt % args))

    def _send(self, code: int, payload: dict) -> None:
        raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self) -> None:
        if self.path.rstrip("/") in ("/health", ""):
            self._send(200, {"ok": True, "service": "nova-lesson-engine"})
        else:
            self._send(404, {"ok": False, "error": "not found"})

    def do_POST(self) -> None:
        path = self.path.rstrip("/")
        if path not in ("/generate", "/extract"):
            self._send(404, {"ok": False, "error": "not found"})
            return
        try:
            length = int(self.headers.get("Content-Length") or 0)
            if length <= 0 or length > MAX_BODY:
                raise EngineError("请求体为空或过大")
            req = json.loads(self.rfile.read(length).decode("utf-8"))
            self._send(200, extract(req) if path == "/extract" else generate(req))
        except EngineError as exc:
            self._send(200, {"ok": False, "error": str(exc)})
        except Exception as exc:
            # 老师看不懂栈，但重试往往就过了；原因写进日志，界面给一句能操作的提示
            log_path = log_crash(path)
            self._send(200, {
                "ok": False,
                "error": (
                    f"{type(exc).__name__}: {exc}\n\n"
                    f"这是生成器的内部错误，题目已经保留。再点一次「生成课件」通常就能过；"
                    f"若反复出现，请把这份日志发给开发者：{log_path}"
                ),
            })


def _keep_console_alive() -> None:
    """窗口版 exe 的 stdout 是 cp936 管道，板书里的 −、√ 直接 print 会抛 UnicodeEncodeError，
    把整次生成带崩（2026-10-30 实测）。这里只要求"不崩"：编不出来的字符用 ? 代替。"""
    for stream in (sys.stdout, sys.stderr):
        if stream is None:
            continue
        try:
            stream.reconfigure(errors="replace")
        except Exception:
            pass


def _engine_alive(host: str, port: int) -> bool:
    """端口上是不是已经有一个健康的本引擎在服务（不走代理，直接 HTTP 探活）。"""
    conn = None
    try:
        conn = http.client.HTTPConnection(host, port, timeout=2)
        conn.request("GET", "/health")
        resp = conn.getresponse()
        return resp.status == 200 and b'"ok": true' in resp.read(4096)
    except Exception:
        return False
    finally:
        if conn is not None:
            try:
                conn.close()
            except Exception:
                pass


class _SingleInstanceServer(ThreadingHTTPServer):
    """同一端口只允许一个引擎实例。

    Windows 的 SO_REUSEADDR 允许第二个进程绑同一个端口，两个监听队列抢连接，
    客户端探活会随机失败、界面显示"引擎未就绪"（2026-10-30 实测）。
    改成 SO_EXCLUSIVEADDRUSE：第二个实例绑不上，安静退出，客户端仍连到健康的那一个。
    """

    daemon_threads = True
    allow_reuse_address = False

    def server_bind(self) -> None:
        if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        super().server_bind()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8765)
    args = parser.parse_args()
    _keep_console_alive()
    engine_runtime.ensure_app_dirs()
    try:
        server = _SingleInstanceServer((args.host, args.port), Handler)
    except OSError as exc:
        if _engine_alive(args.host, args.port):
            print(f"lesson engine already running on {args.host}:{args.port}", flush=True)
            return 0
        print(f"cannot bind {args.host}:{args.port}: {exc}", flush=True)
        return 1
    print(f"nova lesson engine: http://{args.host}:{args.port}", flush=True)
    print(f"data: {ROOT}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
