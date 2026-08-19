# Nova 浏览器 · 开发路线图

> 外壳自研（WPF）+ WebView2 最新内核，终极目标：**模仿 Maxthon，超越 Maxthon**。
> 每完成一项就勾选，避免开发过程上下文丢失。

最后更新：2026-08-10

> **2026-08-10 决定**：开源发布（阶段 5）**延后**——先日常自用、按实际体验持续打磨（阶段 4.5），打磨成熟后再启动发布。

## 阶段 0：骨架（✅ 已完成）

- [x] WPF + WebView2 项目骨架（`Nova.Browser`，net9.0-windows）
- [x] 多标签页：新建 / 关闭 / 切换（Ctrl+T、Ctrl+W、Ctrl+Tab、中键关闭）
- [x] 地址栏：URL / 搜索自动识别，Ctrl+L 聚焦全选
- [x] 导航：后退 / 前进 / 刷新 / 停止（Alt+←/→、F5、Esc）
- [x] 无边框自定义标题栏（WindowChrome）：拖拽、双击最大化、贴边吸附、边缘拉伸
- [x] 自定义最小化 / 最大化 / 关闭按钮（最大化↔还原图标自动切换）
- [x] Nova（女娲）图标：PNG + 多尺寸 ICO（`tools/make-icon.ps1` 可重新生成）
- [x] 任务栏 / Alt+Tab / exe 图标（`WM_SETICON` 修复无边框窗口不显示图标）
- [x] 标签栏左侧 Nova logo
- [x] "+" 号紧跟最后一个标签（模仿 Maxthon）
- [x] 标签页 / "+" 号悬停为默认箭头光标（模仿 Maxthon）

## 阶段 1：核心体验

- [x] 新窗口请求（target=_blank / window.open）在 Nova 内新开标签页（修复甩给系统浏览器的 bug）
- [x] 标签页右键菜单：新建 / 刷新 / 复制网址 / 关闭 / 关闭其他 / 关闭右侧
- [x] 后退 / 前进按钮右键历史菜单（自维护历史，含标题）
- [x] 双击标签关闭、双击空白处新建标签（标签栏空白处按住可拖动窗口）
- [x] 自定义新标签页（NTP）：常用网站、搜索框、深色主题
- [x] 主页 / 默认搜索引擎设置（持久化到 %LocalAppData%\Nova\settings.json）
- [x] 设置面板（主页 URL、默认搜索引擎、数据目录查看）

## 阶段 2：Maxthon 灵魂

- [x] 鼠标手势（按住右键画线：后退 / 前进 / 刷新 / 停止 / 关闭标签 / 新建标签）
- [x] 超级拖拽（拖链接 → 新标签打开；拖文字 → 搜索引擎搜索）
- [x] 广告猎手（内置规则过滤，WebView2 请求拦截）
- [x] 网页截图（整页 / 选区）
- [x] 资源嗅探（媒体 / 图片一键下载）
- [x] 会话恢复（崩溃 / 重启后恢复全部标签：焦点标签真加载、其余标题占位懒加载）
- [x] 标签拖拽换位（卡牌式幽灵卡片 + 帧循环驱动的丝滑动画）

## 阶段 3：超越

- [x] 分屏（Maxthon 式：两侧各开多标签、标签可跨侧拖动、分隔条可调宽，F10 开关）
- [x] 多窗口（Ctrl+N 新建窗口、标签右键"移动到新窗口"、窗口间 Cookie/登录态互通、
      会话文件只由主窗口写、关闭最后一个标签即关窗口；
      标签可直接拖出标签栏 → 新建非全屏窗口 / 拖到其他窗口标签栏 → 合并，窗口间互拖）
- [x] **"扔"标签**（原创交互，别家没有）：拖住标签快速甩出 → 卡片自动飞向**最近的 Nova 窗口**
      标签栏末尾落地，全程无需精确对准；甩动靠速度阈值判定（1.2 DIP/ms），慢速拖出仍是新建窗口，
      无其他窗口时自动回退新建窗口
- [x] **阅读模式**（F9 或工具栏书本按钮）：自研正文提取启发式（打分 = 文本量+段落数-链接密度，
      语义标签加分；清理导航/广告/表单/脚本 + 剥 on* 事件与 javascript: 链接防注入）→ 本地
      reader.html 深色排版（站点名/标题/作者/正文，图片按原网址补全带 Referer 防盗链）；
      切换即 GoBack 还原原文；会话恢复保存原网址；页面无可读正文时按钮闪红提示
- [x] 性能优化：后台标签节流（非当前标签 TrySuspendAsync 挂起 / 切回立即 Resume 唤醒，
      3s 轮询；加载中与阅读模式过渡不挂起，音频等无法挂起的自动 30s 退避；设置面板可关）＋
      会话恢复懒加载（焦点标签真加载、其余占位，点开才导航）
- [x] 隐私：隔离模式（Ctrl+Shift+N 新建私密窗口：独立临时 UserDataFolder，Cookie/历史与正常窗口
      完全隔离，关闭后目录延迟整体删除，不参与会话保存/恢复，标题带"· 私密"标识）、一键清理
      （设置面板按钮 / Ctrl+Shift+Delete：确认后清除全部标签的 Cookie、缓存、网站数据与浏览历史）

## 阶段 4：功能深化（规划 2026-08-10，按依赖顺序排列）

- [x] ① 主题系统：全部颜色收敛为"主题变量"（Theme/Dark·Light·Cyan·Purple 四套资源字典，
      XAML 全部 DynamicResource 引用，ThemeManager 运行时整本换字典即时生效）；
      内置 4 套主题（深色默认 / 浅色 / 科技青蓝 / 潮流紫），设置切换即时生效；
      NTP 与阅读页通过 ?theme= 参数用 CSS 变量跟随主题；WebView 底色随主题
- [x] ⑨ 设置面板分门别类：重构为分类导航（常规 / 外观 / 字体与页面 / 下载 / 隐私 / 性能 / 关于），
      收纳全部现有与新增设置（同时作为后续模块的设置"总装车间"）
- [x] ② 页面列宽限制：设置开关（700~1200px）+ 字体字号 / 字体族 / 最小字号，
      PagePrefsScript 注入 CSS（html>body 限宽居中、html 字号、min 字号 max()、字体族），
      NTP/阅读页本地页跳过；设置保存后对所有标签实时重放
- [x] ③ 字体字号：默认字号（12~24）+ 最小字号（10~18）+ 页面字体（微软雅黑/宋体/楷体等），
      与 ② 共用一套注入机制
- [x] ⑥ NTP 卡片定制：Maxthon 式——卡片增删改（名称/网址/Emoji 图标）+ 拖拽排序 +
      持久化到 %LocalAppData%\Nova\ntp-cards.json（与浏览数据分离，一键清理不误删）；
      外壳 postMessage 读写（ntp-get-cards / ntp-save-cards）
- [x] ⑦ 邮箱 / 微信 / QQ 快捷卡片：默认卡片含 QQ 邮箱 / 163 邮箱 / 微信网页版，
      编辑器内"常用入口"预设一键填入；登录态靠共享 Cookie 自动保持
- [x] ④ 下载管理器：接管 WebView2 DownloadStarting（设置 ResultFilePath 到默认目录 +
      同名自动编号）→ DownloadManager（暂停/继续/取消/打开/打开文件夹/清除已完成，
      历史持久化 downloads.json）；下载窗口自动弹出 + 工具栏按钮；设置"默认下载目录"（可浏览）
- [x] ⑤ 数据本地同步：设置 + NTP 卡片 + 书签打包成 AES-256 加密 .nova 备份
      （Rfc2898DeriveBytes 100k 次），设置面板"备份与同步"导出/导入，导入后即时广播生效
- [x] ⑧ 渲染级优化：GPU 光栅化 + 禁用 Chromium 窗口遮挡探测（--enable-gpu-rasterization /
      CalculateNativeWinOcclusion）、窗口最小化暂停悬停轮询；
      既有：后台挂起、崩溃自愈、阅读页防闪屏、主题底色防白闪
- [x] 补充·书签管理器：BookmarkWindow（文件夹分类 + 增删改查 + 双击打开 + 添加当前页），
      工具栏星标按钮，持久化 bookmarks.json，随备份导出
- [x] 补充·快捷键自定义：截图/阅读模式/分屏热键可在设置里改（F1~F12 或禁用），
      KeyboardHook 动态读设置实时生效，冲突校验
- [x] 补充·关于页：设置"关于"分类（版本号 / 数据目录 / 说明）

## 阶段 4.5：日常打磨（进行中，2026-08-10 起）

> 用户决定：发布还早，先自己用着。按真实使用体验持续打磨，发现问题/不舒服就记录在这里。

- [x] 发布版 EXE：`publish.ps1` 一键发布（默认 self-contained 单文件便携版 `dist\Nova\Nova.exe`，
      自带 .NET 运行时双击即跑；`-Fw` 出框架依赖版），n 形 Nova 图标已嵌入 exe；
      `run.bat` 升级为优先启动发布版、未发布则退回 dotnet run
- [x] 图标修复：make-icon.ps1 的 `$pngs += byte[]` 会展开成单字节（ico 损坏、exe 无图标），
      改用 List[byte[]] 后重新生成 7 尺寸合法 ICO 并重新发布
- [x] 窗口自由缩放：WindowChrome 边缘热区 6→10（最大化状态需先还原才能拖边，系统规则）
- [x] 深色控件适配：App.xaml 全局 ComboBox/ComboBoxItem/ScrollBar 深色模板（下拉框白底看不清已解决）
- [x] 弹窗无边框：设置/下载/书签/资源嗅探 4 个窗口去掉系统标题栏，改自绘深色标题栏 + 关闭按钮
- [x] 悬停聚焦轮询：鼠标静止判定 2s→4s
- [x] NTP 卡片双模式（Maxthon 式长方形卡片）：背景色卡（7 色板可选）/ 网页截图（favicon 卡面，
      多源回退 DuckDuckGo→Yandex→Google，失败退回首字）；编辑弹窗加样式选择 + 色板；
      NtpCard 增加 mode/color 字段，JSON 统一 camelCase（顺带修复旧版 JS/C# 字段名大小写不一致隐患）
- [x] 下拉框点不开修复：ComboBox 深色模板漏了 ToggleButton（点击开合控件），补上透明 ToggleButton
- [x] 四边四角拖拽缩放：WindowChrome 的 ResizeBorderThickness 在部分环境不生效，
      改 WndProc 手动处理 WM_NCHITTEST（非最大化时四边 10px/四角返回 HT* 命中码），
      顶部边缘调高度、左右下边与四角全部可拖
- [x] NTP 卡片交互增强：拖拽排序加插入位置指示线（目标卡左/右侧高亮，松手精确落位）；
      卡片悬停显示 🗑 删除快捷图标（confirm 确认后删除并保存）
- [x] 窗口四边四角缩放最终修复：WindowChrome 会抢先吞掉 WM_NCHITTEST（hook 收不到），
      直接移除 WindowChrome，改纯 Win32 手动命中（四边 10px/四角 HT*），拖动/贴边/双击等原有逻辑
      不依赖 WindowChrome，全部保留
- [x] NTP 卡片拖拽与超级拖拽冲突修复：超拽 mousedown 对 `[draggable="true"]` 元素让位，
      不再把卡片拖拽误判成"拖链接 → 新标签页"
- [x] 移除 WindowChrome 后的三处补偿：① 标签栏空白拖动改由 WPF 接管（窗口级 PreviewMouseLeftButtonDown
      兜底，与标签 MouseDown 顺序协同不冲突）；② Win11 无边框窗口的 resize 边框线用
      DwmExtendFrameIntoClientArea(margins=-1) 消除（保留阴影）；③ 双击标签栏空白由"新建标签"
      改为"最大化/还原"（双击标签仍是关闭标签）
- [x] 蓝色外框最终消除：Win11 无边框窗口的 accent 蓝色边框（DwmExtendFrameIntoClientArea(-1) 会加重、
      DWMWA_BORDER_COLOR 管不住扩展区域渲染）→ 改 WM_NCCALCSIZE 返回 0（客户区覆盖整个窗口，
      与"窗口放大盖边框"同思路但更彻底），缩放/拖动不受影响（走 NCHITTEST/HTCAPTION）
- [x] 四边缩放回归修复（最终方案）：此前 NCCALCSIZE=0 删掉系统边框后，缩放只能靠 NCHITTEST，
      但左右下边缘被 WebView2（Chromium 多层子窗口）吃掉、子类化宿主也无效。
      **正解：保留系统边框（非客户区，WebView2 无法覆盖，天然提供四边/四角缩放），
      用 DWMWA_BORDER_COLOR 把边框染成主题 PanelAlt 色（视觉融合）+ DWMWA_WINDOW_CORNER_PREFERENCE 圆角，
      主题切换时同步边框色（订阅 ThemeManager.Changed，OnClosed 退订）**
- [x] 蓝框+最大化间隙终极修复：本机实测 DWMWA_BORDER_COLOR（染色/隐框 COLOR_NONE）HRESULT=0 但视觉完全无效，
      且最大化限制在工作区时系统边框整圈可见（蓝框+任务栏间隙）。
      **正解：WM_NCCALCSIZE 返回 0 让客户区覆盖整窗（边框根本不绘制，蓝框与间隙同时消失）；
      缩放分工：顶部（WPF 标签栏区）走原生 WM_NCHITTEST 热区；被 WebView2 吃掉的下/左/右+下两角
      由 ResizeMouseHook（WH_MOUSE_LL）补偿：左键按下落在 6px 边缘带内即 PostMessage WM_NCLBUTTONDOWN+HT*，
      WPF 默认转 DefWindowProc 启动系统缩放循环；同时钩子在 WM_MOUSEMOVE 时进入边缘带 SetCursor
      显示缩放箭头（并吞掉移动防子窗口改回），给用户可见的拖拽反馈。六个坑：
      ① WPF 会重建 HWND→句柄必须实时取不能缓存；② 钩子回调里不能同步 SendMessage（模态循环会超时废钩子）；
      ③ WebView2 内容窗（Chrome_RenderWidgetHostHWND）跑在独立子进程，GA_ROOT 判归属失效→
      改沿 GetParent 链能走到本窗口即归属；④ 吞掉 WM_MOUSEMOVE 后光标物理位置不再更新→需手动 SetCursorPos 补位置；
      ⑤ 静止时边缘光标乱闪（网页动画重置光标+鼠标微抖跨边界）→DispatcherTimer 30ms 持续 SetCursor 钉住光标 +
      迟滞区（激活后多离开 6px 才释放）；⑥ 迟滞区放行矩形外点后，单边约束的带条件（如 pt.X≥Right-edge）
      变成无限延伸区域（Nova 在前台时半个屏幕都能触发缩放）→用矩形外扩 edge 的包围盒显式钳制，
      且左键按下禁止矩形外触发（避免误吞窗口边缘外的任务栏/桌面点击）。
      手感调优：三边非对称带宽（右 4px 避让网页滚动条、左 8px、下 6px）；下两角角区扩到 16×16 方便对角拖拽；
      缩放光标正在显示时按下自动用放宽档（迟滞宽度+允许探出矩形外几像素），容忍按下瞬间手抖，
      避免本想抓边缘却滑出带外变成网页内容选择（元素变蓝）；WndProc 四角热区同步扩到 16×16（左上角归原生路径管）；
      WM_GETMINMAXINFO 里设 ptMinTrackSize（480×320 DIP×当前 DPI）限制最小尺寸防拖成一个点
      ——注意 handled=true 会绕过 WPF 自身 MinWidth/MinHeight 的应用，必须显式设置。
      已用 SendInput 模拟四边+四角+大角区+左上角+按下容错+最小尺寸钳制+光标反馈+静止保持+边界抗抖+越界保护全绿**
- [x] **屏蔽 NVIDIA 覆盖层“点击 Alt+Z，打开 NVIDIA 信息浮窗”游戏式提醒**：NVIDIA App/GeForce Experience
      启发式把“未知 exe + D3D 设备/3D 活动”当游戏候选，无官方应用侧 opt-out API。两个 D3D 源都切断：
      ① WPF 硬件渲染走 D3D9 → App.OnStartup 设 RenderOptions.ProcessRenderMode=SoftwareOnly
      （Nova 自家 UI 只有标签栏+工具栏两条，软件渲染代价小）；
      ② WPF 版 WebView2 控件用 D3DImage 把网页拉进主进程视觉树（主进程建 D3D9 设备）→
      换 WinForms 版控件经 WindowsFormsHost 做 HWND 托管，网页渲染全在 WebView2 独立进程。
      坑：UseWindowsForms 会注入全局 using（System.Windows.Forms/System.Drawing）与 WPF 同名类型全项目歧义，
      需 <Using Remove> 移除；CoreWebView2CreationProperties 各 UI 框架各自定义需带 WinForms 命名空间。
      验证：scripts/diag-nv.ps1（模块清单，无 NVIDIA 覆盖层 DLL 注入）+ diag-gpu.ps1
      （GPU Engine 计数器，Nova.exe 零 3D 活动）；缩放回归全绿确认 HWND 托管不破坏 GetParent 链判定**
- [ ] 打磨中…（由日常使用反馈驱动，逐项勾选）

## 阶段 4.6：对标 Chrome 补齐（2026-08-11 起）

> 目标：对标 Maxthon、借鉴 Chrome，补日常体感差距最明显的功能。按优先级分三档推进，每项完成即勾选。

### 高优先（日常体感差距最明显）

- [x] ① 重新打开已关闭标签（Ctrl+Shift+T）：记录已关闭标签（URL/标题）栈，快捷键弹出恢复；标签右键菜单加"重新打开已关闭标签"项
- [x] ② 复制标签（标签右键"复制标签页"）：以当前 URL 新建标签，保留位置相邻
- [x] ③ 固定标签：右键"固定标签页"→ 缩窄显示、置左、隐藏关闭按钮、无法被误关；会话保存恢复固定状态；可右键取消固定
- [x] ④ 地址栏加载进度条：工具栏底部 2px 细进度条，NavigationStarting 起步、ProgressChanged 推进、完成淡出
- [x] ⑤ 页面内查找栏（Ctrl+F）：自绘深色查找条（输入/上一个/下一个/匹配计数/关闭），CoreWebView2.Find 实现，Esc 关闭
- [x] ⑥ 状态栏（左下角）：链接悬停预览 URL + 加载状态文字（正在连接/已加载），点击可开关（设置"外观"）

### 中优先（差异化体验）

- [x] ⑦ 浏览历史窗口：独立窗口按日期分组列出访问记录（URL/标题/时间），支持搜索/清空；工具栏时钟按钮入口；随一键清理清空
- [x] ⑧ 标签静音：标签出现小喇叭图标（可点击/右键静音），CoreWebView2.IsMuted 切换；播放音频时自动显示
      （页面注入音频监听脚本，play/pause/ended/volumechange 事件上报，零轮询；有声=E995 / 静音=E74F 图标切换）
- [x] ⑨ 缩放 UI：地址栏右侧显示缩放百分比，点击重置；Ctrl+滚轮/Ctrl+±/0 联动；设置可记忆站点缩放
      （ZoomFactor 在 WinForms 控件上；站点缩放记忆 SiteZooms 按 host 持久化，导航后自动套用，重置 100% 删除记忆）
- [x] ⑩ 打印入口：工具栏菜单"打印…"（Ctrl+P），ShowPrintUI；随标签右键菜单也可
- [x] ⑪ DevTools 入口：标签右键/工具栏菜单"开发者工具"（F12），OpenDevToolsWindow；与浏览器快捷键一致
- [x] ⑫ 权限管理：接管 PermissionRequested，记忆站点权限（摄像头/麦克风/位置/通知），设置面板"站点权限"分类管理
      （SitePermissions 独立文件 site-permissions.json 随一键清理清除；首次请求弹四选一窗口：允许/拒绝/记住并允许/记住并拒绝）

### 低优先（大工程 / 暂缓）

- [ ] ⑬ 浏览器扩展系统（WebView2 扩展 API，工作量极大）
- [ ] ⑭ 云端账号同步（需后端服务）
- [x] ⑮ 密码管理器（"密码大师"）：自建密码库接管登录保存与自动填充——
      登录表单提交 JS 检测 → 弹"保存密码/更新密码"（三选一）→ PasswordStore DPAPI 加密整库
      （passwords.dat，本机用户可解密）；访问已存站点自动填充（延迟多次尝试、跳站放弃）；
      PasswordManagerWindow 管理界面（搜索/打开站点/编辑/复制密码/删除/清空/手动添加）；
      设置"隐私"入口 + "密码自动保存"总开关；内核自动保存固定关闭避免双弹窗；
      一键清理一并清除；ROADMAP 原文"WebView2 自带自动填充已够用"已过时
- [ ] ⑯ 自动翻译（对接翻译 API）
- [ ] ⑰ 多语言 UI（资源文件 i18n）

## 阶段 5：开源发布（⏸ 延后，待打磨成熟）

- [ ] 中英双语 README + 完整 Release 文案
- [ ] 便携版 / 安装版打包（self-contained，无需预装 .NET）
- [ ] 一键环境预检脚本（降低 WSL / 首次运行门槛）
- [ ] GitHub 仓库整理与开源协议

### 发布后可选的变现点（不阻塞发布，2026-08-11 记）

> 浏览器本身不卖钱，卖的是入口（流量）。个人项目现实路径：先开源攒口碑 → 用户过千后接变现。

- [ ] **搜索分成**（最可行）：默认搜索引擎接入国内搜索联盟（百度/必应/神马等），按用户搜索量分钱；
      已有 SearchEngineId 体系，扩展成一个"联盟引擎"选项即可（AppSettings + SettingsWindow 下拉）
- [ ] 捐赠通道：GitHub Sponsors / 爱发电（为爱发电型项目，用户认可即赞助）
- [ ] 增值服务（可选）：云同步高级额度（当前 WebDAV 用户自带网盘、无服务器成本，付费点弱，暂缓）
