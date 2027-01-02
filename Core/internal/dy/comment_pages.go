package dy

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net/url"
	"time"
)

const (
	commentsPath = "/aweme/v1/web/comment/list/"
	repliesPath  = "/aweme/v1/web/comment/list/reply/"
)

// ErrGuestUnavailable is a read restriction, not an instruction to authenticate.
var ErrGuestUnavailable = errors.New("游客暂时无法查看，请稍后再试")

// An empty HTTP body is distinct from a platform challenge and from an
// actual JSON page with zero rows.
var ErrGuestEmpty = errors.New("暂时没有收到评论数据")

// Diagnostics are output only. They must never select a profile or transport.
type CommentTiming struct {
	GuestReplies       bool
	Guest              bool
	Direct             int
	DirectMs, DecodeMs int64
}

type commentTraceKey struct{}

func TraceComments(ctx context.Context, t *CommentTiming) context.Context {
	return context.WithValue(ctx, commentTraceKey{}, t)
}

func CommentTrace(ctx context.Context) *CommentTiming {
	t, _ := ctx.Value(commentTraceKey{}).(*CommentTiming)
	return t
}

type commentResult struct {
	Code    *int            `json:"status_code"`
	Verify  json.RawMessage `json:"verify_data"`
	List    []comment       `json:"comments"`
	Cursor  int             `json:"cursor"`
	HasMore int             `json:"has_more"`
}

func decodeComments(data []byte) (commentResult, error) {
	var r commentResult
	if err := json.Unmarshal(data, &r); err != nil {
		return r, errors.New("评论数据格式异常，请稍后重试")
	}
	// Some successful payloads carry an empty JSON value encoded as a string.
	// Never discard a challenge object, header, or a nonzero status code.
	verify := bytes.TrimSpace(r.Verify)
	if len(verify) > 0 && verify[0] == '"' {
		var value string
		if json.Unmarshal(verify, &value) == nil {
			verify = bytes.TrimSpace([]byte(value))
		}
	}
	switch string(verify) {
	case "", "null", "false", "0", `""`, "{}", "[]":
	default:
		return r, ErrVerify
	}
	if r.Code == nil {
		if r.List == nil {
			return r, errors.New("未收到有效的评论数据，请稍后重试")
		}
		return r, nil
	}
	switch *r.Code {
	case 0:
		return r, nil
	case 2154:
		return r, ErrVerify
	case 8:
		return r, ErrNeedLogin
	default:
		return r, fmt.Errorf("评论加载失败（状态码 %d）", *r.Code)
	}
}

// guestCommentSession deliberately starts from an empty login, even when the
// current profile is signed out but still has other cookies. The only allowed
// cookie is the existing anonymous device ID. Never change the account or
// rotate the device in response to a rejected request.
func (c *Client) guestCommentSession(ctx context.Context) login {
	c.ensureAnonymous(ctx)
	return login{cookie: extractCookiePair(c.cookies().cookie, "ttwid")}
}

// Keep the public emoji catalogue and the optional comment-search hint in
// the same read scope as the comments that caused them to be requested.
func (c *Client) commentResource(path, query string, v interface{ code() int }) error {
	ctx := context.Background()
	b, err := c.callWithLoginContext(ctx, c.guestCommentSession(ctx), "GET", path, query, "")
	return decodeReply(path, b, err, v)
}

// CommentPages is the anonymous web pager for roots and explicitly targeted
// lookups (insert_ids). The desktop expansion path uses GuestReplies.Pages
// instead, never as a retry after a web challenge.
func (c *Client) CommentPages(videoID, parent, target string) func(context.Context) ([]Comment, error) {
	path := commentsPath
	if parent != "" {
		path = repliesPath
	}
	var reader *login
	cursor, done := 0, false
	return func(ctx context.Context) ([]Comment, error) {
		trace := CommentTrace(ctx)
		for emptyPages := 0; !done; emptyPages++ {
			// Skip an empty intermediate page, but never spin through a
			// service returning only empty pages with advancing cursors.
			if emptyPages >= 3 {
				return nil, errors.New("暂时没有可显示的评论，请稍后重试")
			}
			if err := ctx.Err(); err != nil {
				return nil, err
			}
			id := ""
			if cursor == 0 {
				id = target
			}
			var q string
			if parent == "" {
				q = fmt.Sprintf("aweme_id=%s&cursor=%d&count=20&item_type=0&insert_ids=%s&whale_cut_token=&cut_version=1&rcFT=", url.QueryEscape(videoID), cursor, url.QueryEscape(id))
			} else {
				q = fmt.Sprintf("item_id=%s&comment_id=%s&cut_version=1&cursor=%d&count=20&item_type=0", url.QueryEscape(videoID), url.QueryEscape(parent), cursor)
				if id != "" {
					q += "&insert_ids=" + url.QueryEscape(id)
				}
			}
			start := time.Now()
			if reader == nil {
				session := c.guestCommentSession(ctx)
				reader = &session
			}
			b, err := c.callWithLoginContext(ctx, *reader, "GET", path, q, "")
			if trace != nil {
				trace.Guest = true
				trace.Direct++
				trace.DirectMs += time.Since(start).Milliseconds()
			}
			if err != nil {
				return nil, err
			}
			if err = ctx.Err(); err != nil {
				return nil, err
			}
			if len(bytes.TrimSpace(b)) == 0 {
				return nil, ErrGuestEmpty
			}
			start = time.Now()
			r, err := decodeComments(b)
			if err != nil {
				return nil, err
			}
			out := make([]Comment, len(r.List))
			for i, x := range r.List {
				out[i] = x.comment()
				if parent == "" {
					out[i].IncludedReplies = x.includedReplies()
				}
			}
			if trace != nil {
				trace.DecodeMs += time.Since(start).Milliseconds()
			}
			if err = ctx.Err(); err != nil {
				return nil, err
			}
			done = r.HasMore == 0 || r.Cursor <= cursor
			cursor = r.Cursor
			if len(out) > 0 {
				return out, nil
			}
		}
		return nil, nil
	}
}

// Display replies delivered with the root without fetching them again.
// The UI leaves cursor 0 untouched for a partial preview; it merges by ID
// when the user requests more. Reject malformed and inconsistent previews.
func (x comment) includedReplies() []Comment {
	if x.Replies <= 0 || len(x.IncludedReplies) == 0 {
		return nil
	}
	var items []comment
	if json.Unmarshal(x.IncludedReplies, &items) != nil || len(items) == 0 ||
		len(items) > x.Replies || len(items) > 20 {
		return nil
	}
	seen := make(map[string]bool, len(items))
	result := make([]Comment, len(items))
	for i, item := range items {
		if item.CID == "" || item.CID == x.CID || seen[item.CID] {
			return nil
		}
		seen[item.CID] = true
		result[i] = item.comment()
	}
	return result
}
