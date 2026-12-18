# 个人栏目搜索验证

在安装了 .NET 10 SDK 和 WebView2 Runtime 的 Windows x64 上，先在抖音 Desktop 登录，退出桌面程序后，从仓库根目录运行

```powershell
dotnet run --project Tools/CollectionProbe -- "电脑"

# 还可以选择 post、like、record、favorite_collection，默认收藏
$env:PROBE_TAB = "like"
dotnet run --project Tools/CollectionProbe -- "电脑"
Remove-Item Env:PROBE_TAB
```

独立的透明窗口使用应用当前账号的 WebView2 用户数据目录。与主程序同时启动可能出现 WebView2 环境冲突（0x8007139F）。仅在本人设备上使用。关键词通过收藏页搜索框提交给抖音，网页可能保留搜索记录。工具不导出登录信息，不落盘保存卡片，只输出计数。

程序与主应用共享 App/PersonalSearch.js。程序等待列表稳定，提交关键词，比较作品 ID，再将最后一张卡片滚入视口，最多重复两次。作品页只验证首批结果。每段最多轮询 24 次，间隔 500 毫秒。请选有较多匹配的词。

- `new` 表示当前批次中初始列表未出现的 ID 数，`added` 表示本次滚动新增的 ID 数。
- `literal` 统计卡片文字直接包含关键词的数量。网页可能按相关性匹配，卡片文字也可能含有时长等字段。
- 没有新增 ID 时无法区分结果完全重合、无结果、已到底、页面变动或需要重新登录。没有翻页证据时不应认定分页成功。

此工具仅验证网页交互和数据读取。WinUI 主程序负责账号切换、加载提示、原生卡片和播放详情。请勿将工具的成功结果当作对播放链路的验证。
