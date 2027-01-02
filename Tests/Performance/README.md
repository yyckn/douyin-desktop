# 离线性能与回归测试

这些脚本只面向 Windows x64 交互桌面，要求 PowerShell 7、项目要求的 .NET SDK 和 Go。首次还原可能需要联网。完整的播放测试还需 PATH 中的 ffmpeg（含 libx264），及与构建架构一致的双引擎 DLL。测试不会把真实安装目录、配置、账号或正式版 core.exe 当作夹具使用。

## 一次运行

从仓库根目录执行。输出目录必须是一个**从未使用**的路径，建议放到 .tools 下；一套数据只用一次。不要放到 App 或 Core 内。

```powershell
$test = './Tests/Performance'
$go = (Resolve-Path .tools/go/bin/go.exe).Path
$mpv = (Resolve-Path .tools/mpv).Path
$to = Join-Path $PWD '.tools/perf-new'
pwsh -NoProfile -File "$test/Measure.ps1" -Output $to -Go $go -Mpv $mpv -Runs 1
pwsh -NoProfile -File "$test/Measure.ps1" -Output $to -Reuse -NoPictures -Label stress -Runs 3 -Stress
pwsh -NoProfile -File "$test/Measure.ps1" -Output $to -Reuse -NoPictures -Label native -Runs 1 -WindowsEngine -Stress
pwsh -NoProfile -File "$test/Measure.ps1" -Output $to -Reuse -Label feed -Runs 1 -Feed
pwsh -NoProfile -File "$test/Measure.ps1" -Output $to -Reuse -Label hdr -Runs 1 -Stress -Hdr
pwsh -NoProfile -File "$test/Measure.ps1" -Output $to -Reuse -Label hdrNative -Runs 1 -Stress -Hdr -WindowsEngine
```

带视频夹具的压力测试覆盖附带回复、普通回复、受限回复及其分页、预加载受限后重开侧栏和手动重试。另有合成的计数差异用例：一级标记 5 条、展开收到 8 条，及已达到预估数但仍有下一页，检查合并去重、折叠重开、重开后滚到底部自动加载第 25 条评论、滚动监听释放、空响应提示。测试确认读取不会弹出验证、改变登录状态或清空已加载内容；发布验证只用模拟服务返回，不实际发评论。可选的 `-Hdr` 需要 ffmpeg 的 libx265 和所选引擎的 HEVC Main 10 解码支持。它在本地合成 4K PQ、竖屏 HLG 和 10 位 SDR 片段，检查单档、同分辨率 HDR/SDR、多档切换、清晰度菜单及短时间续播。libmpv 还会检查暂停时的 HDR/SDR 切换、回退 Windows 后的片源标签和输出表面状态。Dolby Vision 仅验证元数据及标签逻辑；不检测显示器实际亮度或色彩。

开启 `-Hdr` 并使用 libmpv 时，测试还会把同一段 4K HLG 交给正式缓存服务，模拟小段 206、只支持后缀 Range、不可定位但有备用地址、仅支持整文件四种响应，检查 783 ms 续播、首帧后的进度、引擎和片源标识。测试数据只来自本机生成的片段，转发器不会访问真实 CDN。测试机需要有可用的 D3D11 设备。

- 用当前源码的副本构建框架依赖的 Release；测试代码**只注入副本**。脚本遇到已失效的替换点直接报错。单实例、配置和诊断按每次运行的 Sandbox 隔离；不注册系统通知。Go 进程、管道、序列化、视图模型、WinUI 布局、播放及图文缓存均保留。只用确定性数据替换 Go 业务分发；不访问抖音账号。测试目录中的 MyDouyin.exe 不是发行版。
- 记录每次的 trace.txt、results.json、诊断日志和退出码。首轮会用 RenderTargetBitmap 保存离屏 XAML 截图，窗口材质区域可能透明，合成器或硬件视频平面可能为空。图片与压力测试会影响时延和占用，不能混入正式样本。
- `-Reuse` 复用**自己已构建的隔离副本**，不会重新拷贝改过的源文件；修改代码后请换输出目录。每次使用新 Label。只在确定受信的目录内使用。
- `-Feed` 单独测推荐流启动和拖动，播放 320×180 的本地静音测试片。其他模式默认从精选开始。未安装 ffmpeg 时不测视频；无 libmpv 时以原生引擎为准；引擎选择请对照 Sandbox/Diagnostics 的 play.engine。
- `-Stress` 适用于带新实现的精选副本。包含输入失效、对话状态、4 类消息模板、混合成功/取消、隔离工作进程退出并恢复、UTF-8 分帧、图文异常和解码、滚动预览、窗口宽度与深浅色、设置呈现和释放等。测试只终止启动该用例的副本内对应的 core.exe。检查设置页弱引用时才强制 GC，正式测量和生产应用不强制回收。不能把弱引用归零当作全部原生内存无泄漏。
- 画面旋转回归随带视频夹具的 `-Stress` 运行。在实际 WinUI 菜单和窄窗子菜单连续左右旋转，检查解码表面方向与边界、底部抽屉、自由缩放、5 秒续播边界及预览方向；用本地横竖图片检查旋转后仍能横向拖动翻页。分别以默认引擎和 `-WindowsEngine` 运行可覆盖两个解码器。原生菜单在失焦时会自动关闭，请在空闲的交互会话或隔离的测试桌面运行。
- 私信回归使用本机回环地址提供测试图，检查实际按钮、封面、类型、标题、表情及图片解码，覆盖 128 条混合消息的滚动复用和切换会话。生成了 test.mp4 时，还会从卡片打开本地视频，检查播放队列、起播位置和返回后的显示。

## 交替比较两个版本

```powershell
$old = Join-Path $PWD '.tools/perf-old'
$ref = Join-Path $PWD '.tools/perf-source-reference'
git worktree add --detach $ref 6fbda1d
pwsh -NoProfile -File "$test/Measure.ps1" -Source $ref -Output $old -Go $go -Mpv $mpv -Runs 1
pwsh -NoProfile -File "$test/Measure.ps1" -Output $old -Reuse -Label feed -Runs 1 -Feed
pwsh -NoProfile -File "$test/Compare.ps1" -Before $old -After $to -Report .tools/perf-pages -Pairs 7 -Label ab
pwsh -NoProfile -File "$test/Compare.ps1" -Before $old -After $to -Report .tools/perf-feed -Pairs 7 -Label fd -Feed
```

使用相同测试脚本、素材、配置和桌面缩放。每组先预热，再交替 AB、BA，每个样本新进程、新数据目录；不是冷磁盘或断网实测。输出 samples.csv、summary.csv 和单次日志。保留慢样本，百分比为两组中位数之差 / 原中位数。程序自动检查窗口大小和缩放比例。比较期间不要切换显示器、启动编译或进行其他高负载操作。

- activateMs、picksMs 为进程启动到窗口激活、精选首个容器完成布局；feedFrameSizeMs 到读取解码器视频尺寸，feedClockMs 到播放进度 ≥ 0.35 秒。不是显示器出光时间。
- contactRefreshMs 为 120 会话相同数据的筛选/布局；snapshotUpdateMs 为已接收快照的应用和布局；switchThreadMs 为切换 24 行消息的会话并布局。重复布局使用每次进程内的平均值，再比较多次进程中位数。
- chatsIpcMs 固定相同的 JSON 测管道；typedIpcMs 使用每版真实 Go 消息类型、相同语义的 120×24 条合成文本，包含序列化/传输/反序列化。不是线上加载耗时。
- albumMs 用内存 HTTP 夹具读取 100×256 KiB 并写入、读回临时文件，不含公网或图片显示。Alloc 是此段进程内累计托管分配，不是内存占用。Private/Working 按 UI 和 Go 两进程取样求和；工作集可能有共享页重计；不含 GPU、WebView2 或第三方进程。
- firstDragMs、repeatDragMs 测触发手势、预览创建或复用、位移与同步布局，非实机手指延迟、帧率或完整切换动画。

## Go 压测

```powershell
Push-Location Core
& $go vet ./...
& $go test -count=1 ./...
& $go test -count=100 -run '^(TestPrefetchCoalescingExpiryAndCancellation|TestFailedPreloadAllowsRetry|TestBufferWakesAllReaders|TestSimultaneousFrames)$' .
& $go test -run '^$' -bench 'Benchmark(PipeBatch|PrefetchHit|ChatPayload)$' -benchmem -benchtime 500ms -count 5 .
Pop-Location
```

如本机有兼容的 C 工具链，可在单独进程设置 CGO_ENABLED=1 及 CC 后运行 `go test -race -short -count=1 ./...`。比较旧版时只把 messaging_bench_test.go 和 transport_bench_test.go 放入旧版 Core 的临时副本，并用 -run '^$' 跳过针对新实现的断言。重复地址命中模拟的是未过期的同一 URL，不代表真实 CDN 吞吐。
