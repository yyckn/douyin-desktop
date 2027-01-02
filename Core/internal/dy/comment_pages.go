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

var ErrCommentDeferred = errors.New("等待前台加载评论")

// Report only timings, route and guest status, never content or account identifiers.
type CommentTiming struct {
	Guest                              bool
	ReplyPage                          bool  `json:"-"`
	Prefetch                           bool  `json:"-"`
	Request                            int64 `json:"-"`
	Resume                             bool  `json:"-"`
	Direct, Page                       int
	DirectMs, GateMs, PageMs, DecodeMs int64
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

// CommentPages shares the normal read-only client between roots and replies.
// Only a successful HTTP response with no body can require one page read.
// A challenge, denial, login error or timeout ends this attempt immediately.
func (c *Client) CommentPages(videoID, parent, target string) func(context.Context) ([]Comment, error) {
	return c.commentPages(videoID, parent, target, false)
}

// PublicReplyPages selects a read-only scope before I/O, independently of
// diagnostics. Do not switch identity after a failed read.
func (c *Client) PublicReplyPages(videoID, parent, target string) func(context.Context) ([]Comment, error) {
	return c.commentPages(videoID, parent, target, parent != "")
}

func (c *Client) commentPages(videoID, parent, target string, publicReply bool) func(context.Context) ([]Comment, error) {
	path := commentsPath
	if parent != "" {
		path = repliesPath
	}
	cursor, done, preferPage := 0, false, false
	return func(ctx context.Context) ([]Comment, error) {
		trace := CommentTrace(ctx)
		guest := publicReply || trace != nil && trace.Guest
		for !done {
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

			// Once a signed-in viewer has explicitly verified reply access, do
			// not discard that verified session just because the next work is
			// public. A fresh challenge still stops the read immediately.
			useVerifiedPage := trace != nil && c.onPage() &&
				(trace.Resume || (parent != "" && trace.ReplyPage && (!guest || c.SignedIn())))
			// As in RepliesAt, reuse a recently successful official reader
			// across adjacent threads. A cold reader still starts directly.
			accountReply := parent != "" && !guest && c.SignedIn()
			warm := accountReply && c.now().UnixNano() < c.warmRepliesUntil.Load()
			page := c.web != nil && (preferPage || useVerifiedPage || warm)
			var b []byte
			var err error
			if !page {
				start := time.Now()
				c.ensureAnonymous(ctx)
				reader := c.cookies()
				if publicReply && reader.signedIn {
					// Same device, public data only. Never mutate the profile,
					// create another device, or retry with different credentials.
					reader = login{cookie: extractCookiePair(reader.cookie, "ttwid")}
				}
				b, err = c.callWithLoginContext(ctx, reader, "GET", path, q, "")
				if trace != nil {
					trace.Guest = guest
					trace.Direct++
					trace.DirectMs += time.Since(start).Milliseconds()
				}
				if err != nil {
					return nil, heldBack(err, path, q)
				}
				// Public reads must not open the account browser on an empty
				// response. Only the explicitly verified page may be resumed.
				if len(bytes.TrimSpace(b)) == 0 {
					if guest {
						return nil, errors.New("游客暂时无法读取这页评论或回复，请稍后重试")
					}
					page = c.web != nil
				}
			}
			if page {
				if trace != nil && trace.Prefetch {
					return nil, ErrCommentDeferred
				}
				if err = ctx.Err(); err != nil {
					return nil, err
				}
				start := time.Now()
				if trace != nil {
					trace.Guest = !c.SignedIn()
				}
				b, err = c.pageReadContext(ctx, path, q, "")
				if trace != nil {
					trace.Page++
					trace.PageMs += time.Since(start).Milliseconds()
				}
				if err != nil {
					return nil, heldBack(err, path, q)
				}
			}
			if err = ctx.Err(); err != nil {
				return nil, err
			}
			if len(bytes.TrimSpace(b)) == 0 {
				return nil, errors.New("没有收到评论数据，请稍后重试")
			}
			start := time.Now()
			r, err := decodeComments(b)
			if err != nil {
				if publicReply && !page && c.SignedIn() && errors.Is(err, ErrNeedLogin) {
					// A public-read restriction says nothing about account expiry.
					return nil, errors.New("这组回复不支持游客查看，请在抖音中查看")
				}
				return nil, heldBack(err, path, q)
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
			if accountReply && page && len(out) != 0 {
				c.warmRepliesUntil.Store(c.now().Add(c.cooldown()).UnixNano())
			}
			preferPage = page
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
