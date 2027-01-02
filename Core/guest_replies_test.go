package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"testing"

	"douyin/internal/dy"
	"github.com/margbug01/opendy/sdk"
	"github.com/margbug01/opendy/sdk/model"
)

// Exercise dispatch + cursor caching + transport selection through the IPC
// boundary, including a pending write challenge on a signed-in account.
func TestGuestReaderNoWebFallback(t *testing.T) {
	for _, test := range []struct {
		name              string
		want              error
		restricted, empty bool
	}{
		{"verify", sdk.ErrVerifyRequired, true, false},
		{"login", sdk.ErrNeedLogin, true, false},
		{"throttle", sdk.ErrRateLimited, true, false},
		{"empty", sdk.ErrEmptyResponse, false, true},
		{"timeout", context.DeadlineExceeded, false, false},
		{"unexpected", errors.New("private upstream details"), false, false},
	} {
		t.Run(test.name, func(t *testing.T) {
			f := signedInCommentFixture(t)
			f.server.challenge = "publish"
			attempts := 0
			f.server.guestReplyReader = func(_ context.Context, video, parent string, cursor int64, count int) (*model.CommentPage, error) {
				attempts++
				if video != "work" || parent != "thread" || cursor != 0 || count != 20 {
					t.Fatal("wrong request")
				}
				return nil, fmt.Errorf("diagnostics only: %w", test.want)
			}
			got := f.call(t, "replies", args{ID: "work", CommentID: "thread", WithPageInfo: true})
			if attempts != 1 || len(f.requests) != 0 || got.Error == "" || got.GuestRestricted != test.restricted || got.GuestEmpty != test.empty ||
				got.NeedLogin || got.Verify || f.server.challenge != "publish" || got.Comments == nil || !got.Comments.GuestReplies || !got.Comments.Guest || got.Comments.Direct != 1 {
				t.Fatal("guest request used the wrong transport, prompted or retried")
			}
			if got.Error == test.want.Error() && test.name == "unexpected" {
				t.Fatal("leaked SDK error")
			}
		})
	}
}

func TestGuestReaderPageAndCursor(t *testing.T) {
	f := signedInCommentFixture(t)
	calls := 0
	f.server.guestReplyReader = func(ctx context.Context, video, parent string, cursor int64, count int) (*model.CommentPage, error) {
		if ctx.Err() != nil || video != "work" || parent != "thread" || count != 20 {
			t.Fatal("wrong context")
		}
		calls++
		switch calls {
		case 1:
			if cursor != 0 {
				t.Fatal(cursor)
			}
			return &model.CommentPage{Comments: []model.Comment{{ID: "first", AwemeID: video}}, Total: 8, HasMore: true, Cursor: 77}, nil
		case 2:
			if cursor != 77 {
				t.Fatal(cursor)
			}
			return nil, sdk.ErrVerifyRequired
		case 3:
			if cursor != 77 {
				t.Fatal("lost position on manual retry")
			}
			return &model.CommentPage{Comments: []model.Comment{{ID: "second", AwemeID: video}}, Total: 2, HasMore: false, Cursor: 99}, nil
		default:
			t.Fatal("read after completed page")
			return nil, nil
		}
	}
	a := args{ID: "work", CommentID: "thread", WithPageInfo: true}
	read := func() dy.ReplyPage {
		r := f.call(t, "replies", a)
		if r.Error != "" || r.Verify || r.NeedLogin || r.GuestRestricted || r.GuestEmpty {
			t.Fatal("unexpected error", r.Error)
		}
		var out struct{ Result dy.ReplyPage }
		if err := json.Unmarshal(f.output.Bytes(), &out); err != nil {
			t.Fatal(err)
		}
		return out.Result
	}
	if p := read(); len(p.Rows) != 1 || p.Rows[0].ID != "first" || p.Total != 8 || !p.HasMore {
		t.Fatal("incorrect first page", p)
	}
	a.Page++
	if r := f.call(t, "replies", a); !r.GuestRestricted || r.Verify || r.NeedLogin {
		t.Fatal("challenge must stop without account UI")
	}
	f.server.resetState(true)
	if p := read(); len(p.Rows) != 1 || p.Rows[0].ID != "second" || p.Total != 2 || p.HasMore {
		t.Fatal("wrong retry result", p)
	}
	a.Page++
	if p := read(); p.HasMore || len(p.Rows) != 0 || p.Rows == nil || calls != 3 || len(f.requests) > 0 {
		t.Fatal("end of thread")
	}
}

func TestGuestReaderLegacyArray(t *testing.T) {
	f := signedInCommentFixture(t)
	f.server.guestReplyReader = func(context.Context, string, string, int64, int) (*model.CommentPage, error) {
		return &model.CommentPage{Comments: []model.Comment{{ID: "a"}}}, nil
	}
	r := f.call(t, "replies", args{ID: "work", CommentID: "thread"})
	if _, ok := r.Result.([]any); r.Error != "" || !ok || len(f.requests) > 0 {
		t.Fatal("older shell should still receive a list")
	}
}
