# Nova Browser
[![GitHub Release](https://img.shields.io/github/v/release/fuxingliang/nova-browser?include_prereleases&label=release&color=4A6FA5)](https://github.com/fuxingliang/nova-browser/releases/latest)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](./LICENSE)
[English README](./README.md)

自研 WPF 外壳 + WebView2（Edge/Chromium）内核的 Windows 浏览器，灵感来自 Maxthon —— **模仿 Maxthon，超越 Maxthon**。

## 下载

> **Windows 便携版（免安装）:**
>
> [nova-browser-v0.1.0-windows-portable.zip](https://github.com/fuxingliang/nova-browser/releases/download/v0.1.0/nova-browser-v0.1.0-windows-portable.zip)
> (~75 MB — 解压后双击 `Nova.exe` 即可运行)
>
> 目标机器无需预装 .NET（self-contained）；首次启动自动加载 WebView2 运行时。
>
> [包含哪些内容？](./docs/portable-release-quickstart.zh-CN.md) · [完整 Release 说明](https://github.com/fuxingliang/nova-browser/releases/tag/v0.1.0)

## 状态

[`v0.1.0`](https://github.com/fuxingliang/nova-browser/releases/tag/v0.1.0) —— 首个公开发布（便携版）

已稳定可用：
- 多标签 / 多窗口，跨窗口拖动 + 崩溃/重启后会话恢复
- Maxthon 式鼠标手势 + 超级拖拽
- 原创"扔"标签、阅读模式、分屏
- 广告过滤、网页截图、资源嗅探

## 特性

- **多标签 / 多窗口**：新建、切换、跨窗口拖动、崩溃/重启后会话恢复
- **Maxthon 灵魂**：鼠标手势（按住右键画线）、超级拖拽（拖链接开新标签 / 拖文字搜索）
- **原创"扔"标签**：甩动标签自动飞向最近的 Nova 窗口落地，无需精确对准
- **阅读模式**（F9）：自研正文提取启发式 + 本地深色排版
- **分屏**（F10）：Maxthon 式左右分屏、标签跨侧拖动、分隔条可调宽
- **广告猎手**：内置规则过滤 + WebView2 请求拦截
- **网页截图 / 资源嗅探**：整页 / 选区截图，媒体 / 图片一键下载
- **隐私**：隔离模式（独立临时 UserDataFolder）、一键清理 Cookie / 缓存 / 历史
- **主题系统**：深色 / 浅色 / 科技青蓝 / 潮流紫，运行时整本换字典即时生效
- **中英文界面**：界面语言可切换（中文 / English），即时生效并记住选择
- **性能**：后台标签节流（TrySuspend/Resume）+ 会话懒加载

## 技术栈

- C# / .NET 9（`net9.0-windows`）
- WPF：自研外壳（无边框标题栏、标签栏、主题、交互手势）
- WebView2：Microsoft Edge / Chromium 内核

## 运行要求

- Windows 10 (19041) / Windows 11
- Microsoft Edge WebView2 运行时
- .NET 9 SDK（仅源码构建需要；便携版 self-contained 无需）

## 构建

```powershell
dotnet build src/Nova.Browser/Nova.Browser.csproj -c Release
```

本地快速运行可参考仓库根目录的 `run.bat`。构建便携版可参考 `publish.ps1`。

## 路线图

开发路线图与已完成项详见 [ROADMAP.md](./ROADMAP.md)。

## License

[MIT](./LICENSE)
