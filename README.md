# 抖音 Desktop

面向 Windows x64 的非官方抖音客户端。使用 WinUI 3 构建界面，以 Windows 原生媒体播放器播放视频，由 Go 核心处理数据和媒体请求。仅支持抖音，不含 TikTok。

[首版功能与更新日志](CHANGELOG.md) · [问题反馈](https://github.com/yyckn/douyin-desktop/issues) · [开源协议](LICENSE)

![抖音 Desktop 深色主题下的精选页，展示左侧导航、分类标签和视频列表](docs/images/Douyin_Desktop-introduce-1.png)

## 安装与使用

1. 使用 Windows 10 2004（19041）或更新版本，安装 [.NET 10 Runtime x64](https://dotnet.microsoft.com/download/dotnet/10.0)。登录和验证等功能需要 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)。
2. 运行 `Douyin_Desktop-Setup-v1.0.0-x64.exe`，通过桌面或开始菜单的「抖音 Desktop」打开。源码用户可按下文构建安装包。
3. 默认打开推荐页。滚轮或上下滑动换片，双击点赞。在设置中可修改启动页、快捷键、默认清晰度和双击操作。

## 功能

- 浏览精选、推荐、关注、朋友、短剧和直播，搜索作品与用户。离开推荐再返回时接着看。
- 支持弹幕、倍速、连续播放、合集、作者作品、小窗、窗口全屏和全屏。清晰度取决于平台提供的片源和本机解码能力。
- 登录后可以使用私信、通知、评论、收藏、观看历史和多账号管理。网页组件用于官方登录、验证及部分平台服务。
- 选择目录后在后台下载，通过 Windows 通知中心查看进度和操作任务。

## 构建

使用 Windows x64、PowerShell、Git 和 .NET 10 SDK。首次构建需要联网。脚本可自动获取 Go 和 NSIS 工具。

```powershell
git clone https://github.com/yyckn/douyin-desktop.git
Set-Location douyin-desktop
.\build.ps1
.\Packaging\Build-Installer.ps1
```

默认构建运行 Go 短测试。可用 `-SkipTests` 跳过。安装包输出到 `dist`，版本来自 [应用项目文件](App/MyDouyin.csproj)。安装包包含 Windows App SDK 运行文件，.NET 运行时单独安装。

[App](App) 包含 WinUI 界面和播放器，[Core](Core) 提供后台服务，二者通过[标准输入输出协议](Core/protocol.md)通信。[Packaging](Packaging) 包含安装脚本，[Tests](Tests) 包含界面测试脚本。

## 数据与隐私

程序安装在 `%LOCALAPPDATA%\Programs\MyDouyin.WinUI`。独立数据目录 `%LOCALAPPDATA%\MyDouyin.WinUI` 保存账号、设置、播放进度和下载路径。核心登录数据使用 Windows DPAPI 保护。覆盖安装和卸载会保留数据。反馈问题时请移除账号、私信、Cookie 和本地路径等个人信息。

## 来源与许可

本项目基于 [margbug01/mydouyin](https://github.com/margbug01/mydouyin/tree/6ff210c112a6850ce1596547161bee71aea7e8fb) 的抖音功能改编。Windows 端重写了界面、播放、账号宿主和进程通信，调整了媒体源选择与缓存。代码采用 [Apache License 2.0](LICENSE)，保留[上游及第三方声明](NOTICE)。抖音名称、标志及平台内容归各自权利人所有。本项目与抖音官方无隶属关系。
