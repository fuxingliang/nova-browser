# Nova Browser —— 便携版首次运行说明

本文说明便携包里有什么、如何在 1 分钟内跑起来。

## 压缩包内容

解压 `nova-browser-vX.Y.Z-windows-portable.zip` 会得到一个 `Nova` 文件夹：

```text
Nova/
├── Nova.exe                          # 浏览器本体（self-contained，无需安装 .NET）
├── Assets/                           # 内置页面与脚本
│   ├── ntp.html                      #   新标签页
│   ├── reader.html                   #   阅读模式
│   ├── tv.html                       #   视频辅助
│   ├── hls.min.js                    #   HLS 播放
│   └── translate.js                  #   网页翻译
└── Microsoft.Web.WebView2.*.xml      # WebView2 SDK 文档（运行不需要）
```

- **无安装、无注册表、无 .NET 依赖**。解压到任意位置，双击 `Nova.exe` 即可。
- 浏览器内核为 **WebView2（Edge/Chromium）**，**不随包附带**——Nova 使用你系统里已有的 WebView2 运行时。

## 运行要求

- Windows 10（build 19041）或 Windows 11
- Microsoft Edge WebView2 运行时
  - Windows 11 与较新的 Windows 10 已内置。
  - 若缺少，安装一次 Evergreen WebView2 运行时，再启动 Nova 即可。

## 首次运行

1. 把压缩包解压到任意目录（如 `D:\Nova`）。
2. 双击 `Nova.exe`。
3. 首次启动时，Nova 会创建数据目录 `%LocalAppData%\Nova` 并加载 WebView2 运行时。

完成——可以上网了。

## 数据存放在哪

所有用户数据都在 `%LocalAppData%\Nova`（按 `Win+R` → 输入 `%LocalAppData%\Nova` 打开）：

| 路径 | 内容 |
|------|------|
| `WebView2\` | Cookie、缓存、历史、登录状态 |
| `settings.json` | 主页、搜索引擎、语言、主题 |
| `bookmarks.json` | 书签 |
| `crash.log` | 未捕获异常日志（仅诊断用） |

因为数据在**程序目录之外**，移动或删除 `Nova` 文件夹都不会影响你的数据。

## 更新

1. 下载新的 `nova-browser-vX.Y.Z-windows-portable.zip`。
2. 解压后覆盖旧的 `Nova` 文件夹（或解压到新目录）。
3. 启动 `Nova.exe`。设置、书签、登录状态会自动保留。

## 恢复出厂

想彻底清空（Cookie、缓存、历史、设置、书签全清）：

1. 关闭 Nova。
2. 删除 `%LocalAppData%\Nova` 文件夹。
3. 重新启动 `Nova.exe`——会从零重建该目录。

只清浏览数据、保留设置的话，删除 `WebView2` 子目录即可。

## 隔离模式

Nova 的隔离（隐私）模式使用独立的临时 `UserDataFolder`，其中的任何操作都不会写入你的常规配置。敏感浏览时使用，关闭会话即清空。

## 常见问题

- **无法启动 / 白屏**：缺少或过旧的 WebView2 运行时——安装/更新后重启。
- **想移动程序**：直接移动 `Nova` 文件夹即可，无需重装、不丢数据。
- **崩溃后**：下次启动时 Nova 会恢复上一次会话（打开的标签）。

## 说明

- 便携版为 **self-contained**：内置 .NET 运行时，目标机器无需安装 .NET。
- 它**不是**单个魔法文件——请把整个 `Nova` 文件夹放在一起（不要把 `Nova.exe` 单独移出文件夹）。
