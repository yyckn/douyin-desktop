# MyDouyin.WinUI 的本机接口

界面作为父进程，以匿名管道发送 UTF-8 JSON，每行一条。请求为 `{"id":1,"method":"Picks","args":{"tab":0,"page":0}}`，应答为 `{"id":1,"result":[],"error":"","verify":false}`。操作失败时显示 error 并按需让用户进入官方验证。请勿将收发内容写入日志。
应答中可选的 `needLogin: true` 表示服务要求登录。网络错误不会清除本地登录信息。
取消用 `{"method":"cancel","args":{"request":1}}`。支持上下文的方法中断网络传输，其他方法丢弃已取消的应答。已经发出的写操作无法撤销，禁止自动重发。
方法不区分大小写。输出字段除标有 JSON 名称的以外保留 Go 大小写，具体结构见 internal/dy。时间段为 int64 纳秒，时间点为 RFC 3339，id、uid 为字符串。分页从 0 递增，收到空数组后停止，0 表示刷新。单项操作未特别标注返回值时成功为 true。

| 方法 | 入参 | 返回值 |
|---|---|---|
| SignedIn / SyncCookies / Logout | SyncCookies 可传 verified 布尔值，用户完成验证后传 true | 前两项返回是否已登录 |
| RequestVerify | 无。界面显示官方页面后调用，触发最近一次需要交互的账号验证（不包含游客评论读取） | 仅收到明确的通过回调时返回 true，其他情况保留手动确认 |
| Feed / FollowFeed / FriendFeed / WatchLater / History / Collected / LiveRooms / FollowLive | page | Video[] |
| Tabs / Picks | 仅 Picks 传 tab 整数、page | Tab[] / Video[] |
| HotSearch / Suggest | 仅 Suggest 传 keyword | Hot[] / string[] |
| Search / SearchGeneral / SearchGeneralElseVideos / SearchLive / SearchUsers | keyword, page | Video[]，SearchUsers 为 User[] |
| SearchMention | keyword | User |
| Self / Profile | Profile 传 secUID | User |
| Posts / MyPosts / Liked / Following / Followers / LiveReplays | secUID 缺省取自己，page | 关注和粉丝返回 User[]，其余 Video[] |
| CollectedMixes | page | CollectedMix[] |
| Video / LiveRoom | id，直播为 WebRID。Video 可传 refresh=true 强制重新读取已缓存的作品 | Video |
| MixVideos / Related | id, page | Video[] |
| ResolveShortLink | url | string |
| Comments | id, page, target 可选 | Comment[] |
| Replies | id, commentID, page，普通展开传 withPageInfo: true | {Rows: Comment[], Total: int, HasMore: bool}；不传 withPageInfo 或使用 target 定位时兼容旧版 Comment[] |
| EmojiList / Emojis | 无 | Emoji[] / 名称到网址的字典 |
| PublishComment | id, text，可选 replyID、replyToReplyID、mentions、path 图片绝对路径或 data 图片 base64 或 stickerID | Comment |
| SetCommentLiked | id, commentID, reply, on | bool |
| SetLiked / SetRecommended / SetSaved / SetWatchLater | id, on，SetSaved 另传 awemeType | bool |
| SetFollowed | uid, secUID, on | int |
| Watched / MarkNotInterested | id，Watched 另传 authorUID, awemeType | bool |
| Danmaku / MyDanmaku | id, length，前者另传 from, to，后者另传 uid | Danmaku[] / DanmakuRef[] |
| SendDanmaku / DeleteDanmaku | 前者 id, uid, at, text，后者仅弹幕 id | bool |
| ShareFriends / ShareTo | ShareTo 传 video, to, confirm=true | Sharee[] / bool |
| ShareCode | id（视频或图文作品） | 抖音码图片的 HTTPS 地址，未提供时为空字符串 |
| CollectFolders / CreateCollectFolder | 创建时传 name, public | CollectFolder[] / CollectFolder |
| PutInCollectFolder | id, folder, selected 为已选收藏夹 ID 数组 | bool |
| LiveCategories / LivePartitionRooms | 后者 parent, sub, page，分区格式 {id_str,type,title} | LiveCategory[] / Video[] |
| LivePoll / LiveLottery / ReadLiveGifts | room 为 Live 对象 | LiveMessage[] / LiveLottery / LiveGift[] |
| SendLiveComment / SendLiveGift | room，评论另传 text，礼物另传 gift 和用户确认后的 confirm=true | LiveMessage / bool |
| Chats / Unread | 无 | {ID,Group,Peer,Msgs}[] / int，私信范围同上游首次同步 |
| SendDirectMessage / SendAttachment | id 为会话 ID，文本传 text；附件传 path 或 data (PNG base64) 或 stickerId | Message |
| DMPicture | id 为图片 ID，full 为布尔值 | 图片 base64 |
| DMStickers | tab 1 互动，2 收藏，3 GIF，cursor 首次为 0 | {items:[{id,name,url}],next} |
| Notices / NoticesRead | page | Notice[]，后者第一页标记已读 |
| MediaProxy | url，直连失败时使用 | 仅回环的临时媒体地址，支持 GET、HEAD、Range |

官方页面由界面按需创建。核心发出 `{"callback":1,"method":"Eval","args":{"js":"..."}}`，界面回复 `{"callback":1,"result":{},"error":""}`。Eval 必须返回异步函数执行结果本身；Load 接收 url 和 layout；Cookies 只读取当前应用的抖音官方登录窗口。核心不接受外部登录导入。


## 账号隔离和直播消息

WinUI 父进程通过 MYDOUYIN_PROFILE 为每个新账号指定 32 位小写十六进制目录标识。默认账号使用 %LOCALAPPDATA%\MyDouyin.WinUI\Core，其他账号使用该目录下以标识命名的子目录。账号切换会结束前一个核心的管道连接并取消待处理请求。这个环境变量只用于选择应用自己的数据目录。

一级评论、二级回复及其预加载、定位和分页始终使用游客身份。普通展开先展示一级列表附带的回复，缺少的内容直接调用 MyDouyin 的 opendy 游客读取器；不把账号 Cookie 交给它，不启动 WebView，也不在失败后换身份重试。一级列表和指定 target 的定位查询仍为独立的游客 HTTP 请求。二级回复按返回的 HasMore 继续分页，不按一级列表的预估数量截断或反复请求。空响应与有效的空列表不同，前者返回 `guestEmpty: true`。服务端限制游客访问时返回 `guestRestricted: true`，不设置 `verify` 或 `needLogin`，不覆盖待处理的账号验证。界面保留已有内容并在原处提供重试，不自动改用账号。游客结果不保证含有当前账号的点赞状态。

发布评论及回复仍使用登录账号，必要时通过官方页面验证，完成验证不自动重发。评论点赞、收藏表情仍须登录；遇到限制时操作失败，不弹出验证窗口。

游客直播使用 LiveSDK 回调临时加载官方组件。完成后关闭独立的 InPrivate 视图，由核心接收直播消息，界面轮询 LivePoll。超过 8 秒无人消费时核心释放游客直播连接。视频和直播画面均由原生播放器呈现。
