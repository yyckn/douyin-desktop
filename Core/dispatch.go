package main

import (
	"context"
	"encoding/json"
	"errors"
	"strconv"
	"strings"
	"time"

	"douyin/internal/dy"
)

type args struct {
	WithPageInfo                                           bool
	Request, Play                                          int64
	ID, URL, Keyword, SecUID, UID, AuthorUID               string
	Text, Name, CommentID, ReplyID, ReplyToReplyID, Target string
	Page, Tab, AwemeType                                   int
	On, Reply, Verified, Confirm, Full, Public, Refresh    bool
	Path, StickerID                                        string
	Data                                                   []byte
	Cursor                                                 int64
	Length, From, At                                       time.Duration
	To                                                     json.RawMessage
	Parent, Sub                                            dy.LivePartition
	Room                                                   dy.Live
	Gift                                                   dy.LiveGift
	Video                                                  dy.Video
	Folder                                                 dy.CollectFolder
	Selected                                               []string
	Mentions                                               []dy.PublishMention
	Pic                                                    dy.CommentPic
}

func done(err error) (any, error) { return err == nil, err }

func (s *server) dispatch(ctx context.Context, method string, a args) (any, error) {
	c := s.client
	switch method {
	case "signedin":
		return c.SignedIn(), nil
	case "synccookies":
		return s.syncCookies(a.Verified)
	case "requestverify":
		return s.requestVerify(ctx)
	case "logout":
		s.reset()
		return done(c.Logout())
	case "buffervideo":
		return s.proxy.startPlaybackBuffer(a.URL, a.Play)
	case "bufferprogress":
		return s.proxy.bufferProgress(a.URL), nil
	case "bufferstatus":
		return s.proxy.bufferStatus(a.URL, a.On), nil
	case "mediaproxy":
		return s.proxy.register(a.URL)
	case "prefetchvideo":
		return s.proxy.prefetch(ctx, a.URL)
	case "tabs":
		return dy.Tabs, nil
	case "sharecode":
		return c.ShareCode(a.ID)
	case "feed":
		return c.FeedContext(ctx)
	case "hotsearch":
		return c.HotSearch()
	case "suggest":
		return c.Suggest(a.Keyword)
	case "searchmention":
		return c.SearchMention(a.Keyword)
	case "searchusers":
		if a.Page != 0 {
			return []dy.User{}, nil
		}
		return c.SearchUsers(a.Keyword)
	case "self":
		return c.Self()
	case "profile":
		if a.SecUID == "" {
			return c.Self()
		}
		return c.Profile(a.SecUID)
	case "video":
		if !a.Refresh {
			if video, ok := s.videos.get(a.ID); ok {
				return video, nil
			}
		}
		return c.Video(a.ID)
	case "resolveshortlink":
		if !dy.IsShortLink(a.URL) {
			return nil, errors.New("请输入抖音分享短链接")
		}
		return c.ResolveShortLink(ctx, a.URL)
	case "commentsearchprompt":
		return c.CommentSearchPrompt(a.ID)
	case "commentgroup":
		return c.CommentGroup(a.ID)
	case "emojilist":
		return c.EmojiList()
	case "emojis":
		return c.Emojis()
	case "danmaku":
		to := a.Length
		if len(a.To) > 0 {
			if err := json.Unmarshal(a.To, &to); err != nil {
				return nil, err
			}
		}
		return c.Danmaku(a.ID, a.Length, a.From, to)
	case "liveroom":
		return c.LiveRoom(ctx, a.ID)
	case "followlive":
		if a.Page != 0 {
			return []dy.Video{}, nil
		}
		return c.FollowLiveContext(ctx)
	case "livecategories":
		return c.LiveCategories(ctx), nil
	case "liveguestpoll":
		return s.guestMessages(ctx, a.Room)
	case "livepoll":
		return s.liveMessages(ctx, a.Room)
	case "livelottery":
		return c.LiveLottery(ctx, a.Room)
	case "picks", "search", "searchgeneral", "searchgeneralelsevideos", "searchlive", "comments", "replies", "posts", "liked", "following", "followers", "related", "mixvideos", "livepartitionrooms", "liverooms", "livereplays":
		return s.page(ctx, method, a)
	}
	// The remaining calls access profile-specific resources or change state.
	if !c.SignedIn() {
		return nil, dy.ErrNeedLogin
	}
	switch method {
	case "followfeed", "friendfeed", "watchlater", "history", "collected", "collectedmixes", "myposts", "notices", "noticesread":
		return s.page(ctx, method, a)
	case "unread":
		return c.Unread()
	case "pinchat":
		return s.inbox.pin(c, a)
	case "chats":
		return s.inbox.fetch(c)
	case "dmpicture":
		return s.inbox.picture(c, a)
	case "dmstickers":
		return s.inbox.catalog(c, a)
	case "senddirectmessage", "sendattachment":
		return s.inbox.send(c, method, a)
	case "publishcomment":
		return s.publish(a)
	case "collectcommentsticker":
		return done(c.CollectCommentSticker(a.Pic))
	case "setliked":
		return done(c.SetLiked(a.ID, a.On))
	case "setsaved":
		return done(c.SetSaved(a.ID, a.AwemeType, a.On))
	case "setrecommended":
		return done(c.SetRecommended(a.ID, a.On))
	case "setwatchlater":
		return done(c.SetWatchLater(a.ID, a.On))
	case "setfollowed":
		return c.SetFollowed(a.UID, a.SecUID, a.On)
	case "setcommentliked":
		return done(c.SetCommentLiked(a.ID, a.CommentID, a.Reply, a.On))
	case "watched":
		return done(c.Watched(a.ID, a.AuthorUID, a.AwemeType))
	case "marknotinterested":
		return done(c.MarkNotInterested(a.ID))
	case "sharefriends":
		return c.ShareFriends()
	case "shareto":
		var to dy.Sharee
		if !a.Confirm || json.Unmarshal(a.To, &to) != nil || to.ID == "" {
			return nil, errors.New("请确认分享对象")
		}
		return done(c.ShareTo(a.Video, to, false))
	case "collectfolders":
		return c.CollectFolders()
	case "createcollectfolder":
		return c.CreateCollectFolder(a.Name, a.Public)
	case "putincollectfolder":
		return done(c.PutInCollectFolder(a.ID, a.Folder, a.Selected))
	case "mydanmaku":
		return c.MyDanmaku(a.ID, a.UID, a.Length)
	case "deletedanmaku":
		return done(c.DeleteDanmaku(a.ID))
	case "senddanmaku":
		if a.UID == "" {
			u, err := c.Self()
			if err != nil {
				return nil, err
			}
			a.UID = u.UID
		}
		return done(c.SendDanmaku(a.ID, a.UID, a.At, a.Text))
	case "sendlivecomment", "readlivegifts", "sendlivegift":
		return s.roomAction(ctx, method, a)
	}
	return nil, errors.New("不支持此操作")
}

func (s *server) roomAction(ctx context.Context, method string, a args) (any, error) {
	if _, err := strconv.ParseUint(a.Room.WebRID, 10, 64); err != nil || strings.HasPrefix(a.Room.WebRID, "+") {
		return nil, errors.New("无效的直播间")
	}
	if method == "sendlivegift" && (!a.Confirm || a.Gift.ID <= 0 || a.Gift.Price <= 0) {
		return nil, errors.New("请确认礼物及价格")
	}
	if err := s.Load(ctx, "https://live.douyin.com/"+a.Room.WebRID, true); err != nil {
		return nil, err
	}
	defer s.Load(ctx, dy.LoginURL, false)
	eval := func(ctx context.Context, js string) (any, error) {
		raw, err := s.Eval(ctx, js)
		if err != nil {
			return nil, err
		}
		var result string
		err = json.Unmarshal(raw, &result)
		return result, err
	}
	switch method {
	case "sendlivecomment":
		return dy.SendLiveComment(ctx, eval, a.Room, a.Text)
	case "readlivegifts":
		return dy.ReadLiveGifts(ctx, eval, a.Room)
	default:
		return done(dy.SendLiveGift(ctx, eval, a.Room, a.Gift))
	}
}
