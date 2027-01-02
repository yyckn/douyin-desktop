package main

import (
	"context"
	"errors"
	"sync"
	"time"

	"douyin/internal/dy"
)

type pageKey struct {
	Method, ID, SecUID, Keyword, Comment, Target, Parent, Sub string
	Tab                                                       int
}
type cursor struct {
	mu      sync.Mutex
	used    time.Time
	index   int
	blocked bool
	read    func(context.Context) (any, error)
}
type pageCache struct {
	mu      sync.Mutex
	cursors map[pageKey]*cursor
	resume  map[pageKey]int
	// Only a reply challenge should affect other threads. The client also
	// checks the post-verification deadline before using the official page.
	replyPage bool
}

func (p *pageCache) clear() {
	p.mu.Lock()
	p.cursors = nil
	p.resume = nil
	p.replyPage = false
	p.mu.Unlock()
}

// Called with the worker profile exclusively locked. Retain only public
// pagination positions, not results. A login, logout or switch clears all.
func (p *pageCache) afterVerification() {
	p.mu.Lock()
	defer p.mu.Unlock()
	p.resume = make(map[pageKey]int)
	p.replyPage = false
	for k, cur := range p.cursors {
		if k.Method != "comments" && k.Method != "replies" {
			delete(p.cursors, k)
			continue
		}
		if cur.blocked {
			p.resume[k] = cur.index
			if k.Method == "replies" {
				p.replyPage = true
			}
			cur.blocked = false
		}
	}
}

// Keep only the cursor, never past pages of media URLs. A refreshed query
// gets an independent cursor even if its previous request is still in flight.
func (p *pageCache) take(ctx context.Context, k pageKey, n int, read func() (any, error)) (any, error) {
	var f func(context.Context) (any, error)
	if read != nil {
		f = func(context.Context) (any, error) { return read() }
	}
	return p.takeContext(ctx, k, n, f)
}

// A cursor outlives a single RPC. Give each page its own cancellation and trace.
func (p *pageCache) takeContext(ctx context.Context, k pageKey, n int, read func(context.Context) (any, error)) (any, error) {
	p.mu.Lock()
	if p.cursors == nil {
		p.cursors = make(map[pageKey]*cursor)
	}
	cur := p.cursors[k]
	if trace := dy.CommentTrace(ctx); trace != nil && k.Method == "replies" {
		trace.ReplyPage = p.replyPage
	}
	if index, ok := p.resume[k]; ok {
		delete(p.resume, k)
		if trace := dy.CommentTrace(ctx); trace != nil && n == index {
			trace.Resume = true
		}
	}
	if n == 0 {
		if cur == nil && len(p.cursors) >= 64 {
			var oldest pageKey
			first := time.Now()
			for key, c := range p.cursors {
				if c.used.Before(first) {
					first = c.used
					oldest = key
				}
			}
			delete(p.cursors, oldest)
			delete(p.resume, oldest)
		}
		cur = &cursor{read: read}
		p.cursors[k] = cur
	}
	if cur != nil {
		cur.used = time.Now()
	}
	p.mu.Unlock()
	if cur == nil {
		return nil, errors.New("列表已过期，请刷新")
	}
	cur.mu.Lock()
	defer cur.mu.Unlock()
	if n != cur.index {
		return nil, errors.New("页码已变化，请刷新")
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	value, err := cur.read(ctx)
	cur.blocked = errors.Is(err, dy.ErrVerify)
	if err == nil {
		cur.index++
	}
	return value, err
}

func next[T any](f dy.Pager[T]) func() (any, error) {
	return func() (any, error) {
		v, err := f()
		if v == nil {
			v = []T{}
		}
		return v, err
	}
}

func (s *server) page(ctx context.Context, method string, a args) (any, error) {
	c := s.client
	k := pageKey{method, a.ID, a.SecUID, a.Keyword, a.CommentID, a.Target, a.Parent.ID, a.Sub.ID, a.Tab}
	if k.Method == "noticesread" {
		k.Method = "notices"
	}
	if a.Page > 0 {
		return s.pages.take(ctx, k, a.Page, nil)
	}
	var f func() (any, error)
	switch method {
	case "search":
		f = next(c.Search(a.Keyword))
	case "searchgeneral":
		f = next(c.SearchGeneral(a.Keyword))
	case "searchgeneralelsevideos":
		f = next(c.SearchGeneralElseVideos(a.Keyword))
	case "searchlive":
		f = next(c.SearchLive(a.Keyword))
	case "comments", "replies":
		if a.Page < 0 || (method == "replies" && a.CommentID == "") {
			return nil, errors.New("无效的评论请求")
		}
		parent := ""
		pages := c.CommentPages
		if method == "replies" {
			parent = a.CommentID
			// Use service-supplied visibility, never an RPC flag or a failed
			// request. Capture it for the lifetime of this pagination cursor.
			if v, ok := s.videos.get(a.ID); ok && v.Public {
				pages = c.PublicReplyPages
			}
		}
		read := pages(a.ID, parent, a.Target)
		return s.pages.takeContext(ctx, k, 0, func(page context.Context) (any, error) {
			items, err := read(page)
			if items == nil {
				items = []dy.Comment{}
			}
			return items, err
		})
	case "posts", "myposts", "liked", "following", "followers", "livereplays":
		var profile dy.User
		var err error
		if a.SecUID == "" {
			profile, err = c.Self()
			a.SecUID = profile.ID
		} else if method == "livereplays" {
			profile, err = c.Profile(a.SecUID)
		}
		if err != nil {
			return nil, err
		}
		switch method {
		case "posts":
			f = next(c.Posts(a.SecUID))
		case "myposts":
			f = next(c.MyPosts(a.SecUID))
		case "liked":
			f = next(c.Liked(a.SecUID))
		case "following":
			f = next(c.Following(a.SecUID))
		case "followers":
			f = next(c.Followers(a.SecUID))
		case "livereplays":
			f = next(c.LiveReplays(profile))
		}
	case "picks":
		f = next(c.Picks(a.Tab))
	case "related":
		f = next(c.Related(a.ID))
	case "mixvideos":
		f = next(c.MixVideos(a.ID))
	case "livepartitionrooms":
		f = next(c.LivePartitionRooms(a.Parent, a.Sub))
	case "liverooms":
		f = next(c.LiveRooms())
	case "followfeed":
		f = next(c.FollowFeed())
	case "friendfeed":
		f = next(c.FriendFeed())
	case "watchlater":
		f = next(c.WatchLater())
	case "history":
		f = next(c.History())
	case "collected":
		f = next(c.Collected())
	case "collectedmixes":
		f = next(c.CollectedMixes())
	case "notices":
		f = next(c.Notices())
	case "noticesread":
		f = next(c.NoticesRead())
	}
	if f == nil || a.Page < 0 {
		return nil, errors.New("无效的列表请求")
	}
	return s.pages.take(ctx, k, a.Page, f)
}

type livePoll struct {
	mu     sync.Mutex
	roomID string
	poll   func(context.Context) ([]dy.LiveMessage, time.Duration, error)
	after  time.Time
}

func (p *livePoll) reset() {
	p.mu.Lock()
	defer p.mu.Unlock()
	p.roomID = ""
	p.poll = nil
	p.after = time.Time{}
}
func (p *livePoll) get(ctx context.Context, c *dy.Client, room dy.Live) ([]dy.LiveMessage, error) {
	if room.RoomID == "" {
		return nil, errors.New("直播间信息还没准备好")
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.poll == nil || p.roomID != room.RoomID {
		p.poll = c.LivePoll(room)
		p.roomID = room.RoomID
	} else if time.Now().Before(p.after) {
		return []dy.LiveMessage{}, nil
	}
	batch, delay, err := p.poll(ctx)
	p.after = time.Now().Add(delay)
	return batch, err
}
