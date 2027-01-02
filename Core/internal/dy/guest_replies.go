package dy

import (
	"context"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"github.com/margbug01/opendy/adapters"
	"github.com/margbug01/opendy/sdk"
	"github.com/margbug01/opendy/sdk/model"
)

// GuestReplies is deliberately a read-only operation. It has neither a
// WebView nor a logged-in session. One SDK instance serves all the threads
// of the worker, and its guest profile survives restarts and account changes.
type GuestReplies func(context.Context, string, string, int64, int) (*model.CommentPage, error)

func NewGuestReplies() GuestReplies {
	client := sync.OnceValues(func() (*sdk.Client, error) {
		dir, err := os.UserCacheDir()
		if err != nil {
			return nil, err
		}
		dir = filepath.Join(dir, "MyDouyin.WinUI", "GuestComments")
		if err := os.MkdirAll(dir, 0700); err != nil {
			return nil, err
		}
		return adapters.NewClient(filepath.Join(dir, "visitor.json"), sdk.Options{RetryAttempts: 1})
	})
	return func(ctx context.Context, video, parent string, cursor int64, count int) (*model.CommentPage, error) {
		c, err := client()
		if err != nil {
			return nil, err
		}
		return c.CommentReplies(ctx, video, parent, cursor, count)
	}
}

type ReplyPage struct {
	Rows    []Comment
	Total   int
	HasMore bool
}

var errReplyRead = errors.New("回复加载失败，请稍后重试")

func replyReadError(err error) error {
	switch {
	case errors.Is(err, context.Canceled), errors.Is(err, context.DeadlineExceeded):
		return err
	case errors.Is(err, sdk.ErrVerifyRequired), errors.Is(err, sdk.ErrNeedLogin), errors.Is(err, sdk.ErrRateLimited):
		// Never populate the verification slot or replay on another transport.
		return ErrGuestUnavailable
	case errors.Is(err, sdk.ErrEmptyResponse):
		return ErrGuestEmpty
	default:
		// Transport and business errors can contain request URLs or remote text.
		return errReplyRead
	}
}

// Pages returns a cursor for a single parent. pageCache serializes calls on
// this cursor; other threads can load concurrently. Neither cancellation nor
// a failed read can consume the page that the viewer wanted to see.
func (load GuestReplies) Pages(video, parent string) func(context.Context) (ReplyPage, error) {
	var cursor int64
	done := false
	return func(ctx context.Context) (ReplyPage, error) {
		empty := ReplyPage{Rows: []Comment{}}
		if video == "" || parent == "" || load == nil {
			return empty, errReplyRead
		}
		if err := ctx.Err(); err != nil {
			return empty, err
		}
		if done {
			return empty, nil
		}
		ctx, cancel := context.WithTimeout(ctx, 12*time.Second)
		defer cancel()
		trace := CommentTrace(ctx)
		next := cursor
		for skipped := 0; skipped < 3; skipped++ {
			start := time.Now()
			page, err := load(ctx, video, parent, next, 20)
			if trace != nil {
				trace.Guest = true
				trace.GuestReplies = true
				trace.Direct++
				trace.DirectMs += time.Since(start).Milliseconds()
			}
			if ctx.Err() != nil {
				return empty, ctx.Err()
			}
			if err != nil {
				return empty, replyReadError(err)
			}
			if page == nil {
				return empty, ErrGuestEmpty
			}
			start = time.Now()
			result := ReplyPage{
				Rows:    make([]Comment, 0, len(page.Comments)),
				Total:   int(min(max(page.Total, 0), 1<<31-1)),
				HasMore: page.HasMore && page.Cursor > next,
			}
			seen := make(map[string]bool, len(page.Comments))
			for _, item := range page.Comments {
				if item.ID == "" || item.ID == parent || seen[item.ID] || (item.AwemeID != "" && item.AwemeID != video) {
					continue
				}
				seen[item.ID] = true
				result.Rows = append(result.Rows, guestReply(item))
			}
			if trace != nil {
				trace.DecodeMs += time.Since(start).Milliseconds()
			}
			if err := ctx.Err(); err != nil {
				return empty, err
			}
			if len(result.Rows) == 0 {
				if len(page.Comments) > 0 {
					return empty, errReplyRead
				}
				if result.HasMore {
					next = page.Cursor
					continue
				}
			}
			cursor, done = page.Cursor, !result.HasMore
			return result, nil
		}
		return empty, ErrGuestEmpty
	}
}

func guestAvatar(u model.User) string {
	// Prefer a thumbnail that Windows can display without a HEIF extension.
	preferred := func(raw string) bool {
		path, _, _ := strings.Cut(raw, "?")
		return !strings.HasSuffix(strings.ToLower(path), ".heic")
	}
	fallback := ""
	if webURL(u.AvatarURL) {
		if preferred(u.AvatarURL) {
			return u.AvatarURL
		}
		fallback = u.AvatarURL
	}
	for _, raw := range u.AvatarURLs {
		if !webURL(raw) {
			continue
		}
		if preferred(raw) {
			return raw
		}
		if fallback == "" {
			fallback = raw
		}
	}
	return fallback
}

func guestReply(x model.Comment) Comment {
	cm := Comment{
		ID: x.ID, Author: x.User.Nickname, AuthorID: x.User.SecUID, Avatar: guestAvatar(x.User),
		Text: x.Text, Place: x.IPLabel, Likes: int(min(max(x.DiggCount, 0), 1<<31-1)),
		ReplyTo: x.ReplyToUsername, ReplyToID: x.ReplyToSecUID, Time: time.Unix(x.CreateTime, 0).UTC(),
	}
	for _, src := range x.ImageURLs {
		if webURL(src) {
			cm.Pics = append(cm.Pics, CommentPic{Thumb: src, Origin: src})
		}
	}
	extras := make([]commentExtra, 0, len(x.TextExtras))
	for _, part := range x.TextExtras {
		extras = append(extras, commentExtra{Start: int(part.Start), End: int(part.End), Type: int(part.Type), SecUID: part.SecUID, Search: part.Hashtag})
	}
	cm.Links = comment{Text: x.Text, Extra: extras}.links()
	return cm
}
