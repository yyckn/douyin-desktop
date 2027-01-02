package dy

import (
	"context"
	"errors"
	"testing"

	"github.com/margbug01/opendy/sdk"
	"github.com/margbug01/opendy/sdk/model"
)

func TestGuestThreadData(t *testing.T) {
	calls := 0
	pager := GuestReplies(func(ctx context.Context, v, p string, cur int64, limit int) (*model.CommentPage, error) {
		calls++
		if _, ok := ctx.Deadline(); !ok || v != "v" || p != "p" || cur != 0 || limit != 20 {
			t.Fatal("wrong guest query")
		}
		return &model.CommentPage{Total: 5, HasMore: false, Comments: []model.Comment{
			{ID: "child", AwemeID: v, Text: "@甲 https://example.org/test", CreateTime: 123, IPLabel: "江苏", DiggCount: 7,
				User:            model.User{Nickname: "乙", SecUID: "other", AvatarURL: "https://example.org/a.HEIC?f=web", AvatarURLs: []string{"https://example.org/a.jpg"}},
				ReplyToUsername: "甲", ReplyToSecUID: "first", TextExtras: []model.TextExtra{{Start: 0, End: 2, SecUID: "first"}},
				ImageURLs: []string{"", "file:///private", "https://example.org/photo.jpg"}},
			{ID: "child"}, {ID: "p"}, {ID: ""}, {ID: "foreign", AwemeID: "another"},
			{ID: "second", Text: "另一条"},
		}}, nil
	}).Pages("v", "p")
	trace := &CommentTiming{}
	page, e := pager(TraceComments(t.Context(), trace))
	if e != nil || page.HasMore || page.Total != 5 || len(page.Rows) != 2 || trace.Direct != 1 || !trace.Guest || !trace.GuestReplies {
		t.Fatal("missing guest rows", e, page, trace)
	}
	c := page.Rows[0]
	if c.ID != "child" || c.Author != "乙" || c.AuthorID != "other" || c.Avatar != "https://example.org/a.jpg" || c.Time.Unix() != 123 ||
		c.Place != "江苏" || c.Likes != 7 || c.ReplyTo != "甲" || c.ReplyToID != "first" || len(c.Pics) != 1 || len(c.Links) != 2 ||
		c.Links[0].Kind != CommentMention || c.Links[0].Target != "first" || c.Links[1].Kind != CommentURL {
		t.Fatalf("incomplete reply: %+v", c)
	}
	if p, e := pager(t.Context()); e != nil || p.Rows == nil || len(p.Rows) != 0 || calls != 1 {
		t.Fatal("extra read at end")
	}
}

func TestGuestThreadCancellationAndManualRetry(t *testing.T) {
	calls := 0
	active, cancel := context.WithCancel(t.Context())
	defer cancel()
	pager := GuestReplies(func(_ context.Context, v, p string, cur int64, n int) (*model.CommentPage, error) {
		if cur != 0 {
			t.Fatal("cancelled or failed attempt consumed cursor")
		}
		calls++
		switch calls {
		case 1:
			cancel()
		case 2:
			return nil, sdk.ErrEmptyResponse
		case 3:
			return nil, nil
		case 4:
			return &model.CommentPage{Comments: []model.Comment{{ID: "x", AwemeID: "wrong"}}}, nil
		}
		return &model.CommentPage{HasMore: true, Cursor: 1, Comments: []model.Comment{{ID: "x"}}}, nil
	}).Pages("v", "p")
	stale, stop := context.WithCancel(t.Context())
	stop()
	if _, e := pager(stale); !errors.Is(e, context.Canceled) || calls != 0 {
		t.Fatal(e)
	}
	if _, e := pager(active); !errors.Is(e, context.Canceled) || calls != 1 {
		t.Fatal(e)
	}
	for _, expected := range []error{ErrGuestEmpty, ErrGuestEmpty, errReplyRead} {
		if _, e := pager(t.Context()); !errors.Is(e, expected) {
			t.Fatal(e)
		}
	}
	if p, e := pager(t.Context()); e != nil || !p.HasMore || calls != 5 || len(p.Rows) != 1 {
		t.Fatal("retry", p, e)
	}
}

func TestGuestThreadCursorEdges(t *testing.T) {
	for _, test := range []struct {
		name  string
		again int
		valid bool
	}{
		{"empty_then_page", 1, true}, {"empty_forever", 9, false}, {"stale_cursor", 0, true},
	} {
		t.Run(test.name, func(t *testing.T) {
			calls := 0
			pager := GuestReplies(func(_ context.Context, v, p string, cur int64, n int) (*model.CommentPage, error) {
				if cur != int64(calls) {
					t.Fatal("unexpected cursor")
				}
				calls++
				if calls <= test.again {
					return &model.CommentPage{HasMore: true, Cursor: cur + 1}, nil
				}
				return &model.CommentPage{HasMore: true, Cursor: cur, Comments: []model.Comment{{ID: "one"}}}, nil
			}).Pages("v", "p")
			page, e := pager(t.Context())
			if test.valid && (e != nil || page.HasMore || len(page.Rows) != 1 || calls != test.again+1) {
				t.Fatal("cursor", page, e)
			}
			if !test.valid && (!errors.Is(e, ErrGuestEmpty) || calls != 3) {
				t.Fatal("empty page loop", calls, e)
			}
		})
	}
}
