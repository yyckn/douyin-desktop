# 抖音 Desktop

面向 Windows x64、x86 和 ARM64 的非官方抖音客户端。使用 WinUI 3 构建界面，支持 libmpv 和 Windows 原生播放引擎，由 Go 核心处理数据和媒体请求。

[国内下载（CNB）](https://cnb.cool/yyckn/douyin-desktop/-/releases/latest) · [GitHub Releases](https://github.com/yyckn/douyin-desktop/releases) · [问题反馈](https://github.com/yyckn/douyin-desktop/issues) · [开源协议](LICENSE)

![抖音 Desktop 使用界面](docs/images/Douyin_Desktop-introduce-1.png)

## 安装与使用

1. 支持 Windows 10 2004（19041）或更新版本。请安装与客户端架构一致的 [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)，不需要安装 SDK。登录和验证等功能需要 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)。
2. 按系统架构选择 `Douyin_Desktop-Setup-v版本号-架构.exe`（普通 64 位电脑选 x64，32 位电脑选 x86，Windows on Arm 选 arm64），通过桌面或开始菜单的「抖音 Desktop」打开。源码用户可按下文构建安装包。
3. 默认打开推荐页。滚轮或上下滑动换片，双击点赞。在设置中可修改启动页、快捷键、默认清晰度和双击操作。

Windows 10 用户可将「抖音 Desktop」固定到开始菜单。普通 EXE 安装版提供黑色满底的小、中磁贴。宽、大磁贴需要额外注册受信任的[磁贴身份包](Packaging/StartTiles/README.md)。Windows 11 的开始菜单没有可调整大小的磁贴。

## 功能

- 浏览精选、推荐、关注、朋友、短剧和直播，搜索作品与用户。离开推荐再返回时接着看。
- 支持弹幕、倍速、连续播放、合集、作者作品、小窗、窗口全屏和全屏。清晰度取决于平台提供的片源和本机解码能力。
- 查看评论和回复始终使用游客身份，不启动 WebView2。展开回复使用 [MyDouyin 的 opendy 游客读取器](https://github.com/margbug01/MyDouyin/tree/329cb06d77e47d6a7158b921cc26a7747847e7b3/opendy)。平台限制访问时保留已加载内容，可在原位置手动重试，不弹出账号验证。
- 登录后可以使用私信、通知、发布评论、收藏、观看历史和多账号管理。网页组件用于官方登录、验证及部分平台服务。
- 选择目录后在后台下载，通过 Windows 通知中心查看进度和操作任务。
- 从 1.3.1 起，可在「设置 → 更新 → 更新源」选择 CNB 国内镜像（默认）或 Github Release。检查和下载失败时自动尝试备用源。客户端验证 CNB 清单签名和安装包 SHA-256，导航栏显示下载百分比及安装状态。

镜像维护和签名步骤见[版本发布说明](docs/releasing.md)。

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

### 构建双引擎版

双引擎版额外需要 Visual Studio 对应架构的 C++ 生成工具、Windows SDK 和 7-Zip。首次构建会下载并校验 [mpv 开发包](https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261210)。不指定 `-WithMpv` 时仅包含 Windows 原生引擎。

```powershell
.\build.ps1 -WithMpv
.\Packaging\Build-Installer.ps1 -WithMpv
```

默认构建 x64。构建其他架构时，两条命令都要加 `-Arch x86` 或 `-Arch arm64`。双引擎版安装包输出到 `dist`，与仅原生版共用安装位置和用户数据。打包时可将 `-WithMpv` 换成 `-MpvTest`，将测试安装包单独输出到 `dist\libmpv-test`。公开分发前需核对该构建中 libmpv、FFmpeg 及其依赖的许可和源码提供要求。

在「设置 → 播放 → 播放引擎」选择「libmpv（高性能）」或「Windows原生（兼容性好）」，下次打开视频时生效。含 libmpv 的版本默认使用 libmpv，升级时保留已保存的引擎设置。直播、图文和独立音轨回放仍用 Windows 原生。libmpv 出错或长时间无画面时，本条视频会尝试切回原生引擎。对比时可用同一视频和清晰度，按日志中的 `play.engine`、`play.first_frame`、`play.playing` 和 `play.fallback` 核对实际引擎、首帧时间和回退情况。

## 数据与隐私

程序安装在 `%LOCALAPPDATA%\Programs\MyDouyin.WinUI`。独立数据目录 `%LOCALAPPDATA%\MyDouyin.WinUI` 保存账号、设置、播放进度和下载路径。核心登录数据使用 Windows DPAPI 保护。覆盖安装和卸载会保留数据。反馈问题时请移除账号、私信、Cookie 和本地路径等个人信息。

### 本地诊断日志

在「设置 → 关于 → 诊断日志」打开日志文件夹。程序默认在 `%LOCALAPPDATA%\MyDouyin.WinUI\Diagnostics` 写入 `diagnostics.log`，约 2 MiB 后轮换为 `diagnostics.previous.log`，仅保留这两份文件。日志不自动上传。反馈时请说明发生时间和操作，检查后仅分享相关时间段，避免分享整个应用数据目录。

- 时间戳带本地时区。`session` 区分启动会话，`play` 是会话内的播放序号，0 表示未关联播放。`req` 关联客户端请求与核心处理时间。HTTP 和浏览器辅助事件需结合时间及接口类别判断，并发时无法仅按相邻行确定归属。
- `play.resolved` 记录准备耗时和预取状态。`play.opened` 表示媒体已打开，`play.playing` 表示首次观察到播放状态，无法证明首帧已经显示。`play.ui_gap` 表示界面定时器间隔超过 1 秒。`play.buffer_start`、`play.buffer_end`、`play.stalled` 和 `play.error` 分别记录缓冲、进度停滞与播放错误。
- `side.wait` 区分缓存命中、等待已有请求和新请求。`comments.added` 将取数等待与插入列表耗时分开，插入耗时不含之后的屏幕绘制。
- `http` 记录核心直连、网页辅助请求及本地媒体代理的状态。0 表示未取得有效 HTTP 状态。代理仅记录慢响应头和失败请求，播放器直连 CDN 时可能只能取得媒体错误码。日志不保存请求正文、地址、Cookie、账号标识或评论内容。

## 来源与许可

本项目基于 [margbug01/mydouyin](https://github.com/margbug01/mydouyin/tree/6ff210c112a6850ce1596547161bee71aea7e8fb) 的抖音功能改编。Windows 端重写了界面、播放、账号宿主和进程通信，调整了媒体源选择与缓存。代码采用 [Apache License 2.0](LICENSE)，保留[上游及第三方声明](NOTICE)。抖音名称、标志及平台内容归各自权利人所有。本项目与抖音官方无隶属关系。
