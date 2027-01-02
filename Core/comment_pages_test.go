package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"strings"
	"testing"
	"time"

	"douyin/internal/dy"
)

func TestCommentCursorPreservedOnVerification(t *testing.T) {
	var p pageCache
	key := pageKey{Method: "replies", Comment: "one"}
	other := pageKey{Method: "history"}
	n := 0
	f := func(ctx context.Context) (any, error) {
		if ctx.Err() != nil {
			t.Fatal("old page context reused")
		}
		n++
		if n == 2 {
			return nil, dy.ErrVerify
		}
		return n, nil
	}
	first, cancel := context.WithCancel(t.Context())
	if _, err := p.takeContext(first, key, 0, f); err != nil {
		t.Fatal(err)
	}
	cancel()
	if _, err := p.take(t.Context(), key, 1, nil); !errors.Is(err, dy.ErrVerify) {
		t.Fatal(err)
	}
	if _, err := p.take(t.Context(), other, 0, func() (any, error) { return "history", nil }); err != nil {
		t.Fatal(err)
	}
	p.afterVerification()
	if _, err := p.take(t.Context(), other, 1, nil); err == nil {
		t.Fatal("retained private cursor")
	}
	if got, err := p.take(t.Context(), key, 1, nil); err != nil || got != 3 {
		t.Fatalf("lost guest position after an unrelated write: %v", err)
	}
	p.clear()
	if _, err := p.take(t.Context(), key, 2, nil); err == nil {
		t.Fatal("retained on logout")
	}
}

// Exercise the worker's actual guest selection, including the RPC write guard.
// Both HTTP schemes are handled in memory; no browser or real profile is used.
func TestGuestCommentWorker(t *testing.T) {
	var out bytes.Buffer
	tr := &http.Transport{}
	body := `{"comments":[{"cid":"a","reply_comment_total":1,"reply_comment":[{"cid":"b"}]}]}`
	reads := 0
	fake := roundTrip(func(req *http.Request) (*http.Response, error) {
		data := "{}"
		if req.Method == http.MethodGet {
			reads++
			data = body
		}
		return &http.Response{StatusCode: http.StatusOK, Header: make(http.Header), Body: io.NopCloser(strings.NewReader(data))}, nil
	})
	for _, scheme := range []string{"https", "http"} {
		tr.RegisterProtocol(scheme, fake)
	}
	c, err := dy.NewAt(t.TempDir(), tr)
	if err != nil {
		t.Fatal(err)
	}
	s := newServer(c, &out)
	call := func(method string) response {
		t.Helper()
		out.Reset()
		ctx, cancel := context.WithTimeout(t.Context(), time.Second)
		defer cancel()
		s.handle(ctx, cancel, envelope{ID: 1, Method: method, Args: args{ID: "video", CommentID: "a", Target: "focus"}})
		var r response
		if err := json.Unmarshal(out.Bytes(), &r); err != nil || r.ID != 1 {
			t.Fatal("unexpected browser callback or missing result", err)
		}
		return r
	}
	r := call("comments")
	if r.Error != "" || r.Comments == nil || !r.Comments.Guest || r.Comments.Direct != 1 || !bytes.Contains(out.Bytes(), []byte("IncludedReplies")) {
		t.Fatal("guest did not get direct comments with included replies", r.Error)
	}
	body = `{"comments":[{"cid":"b"}]}`
	r = call("replies")
	if r.Error != "" || r.Comments == nil || !r.Comments.Guest || r.Comments.Direct != 1 {
		t.Fatal("guest did not get direct replies", r.Error)
	}
	body = ""
	if r = call("replies"); r.Error == "" || r.Verify || !r.GuestEmpty || r.GuestRestricted || r.Comments == nil {
		t.Fatal("empty body was retried")
	}
	body = `{"status_code":2154}`
	if r = call("replies"); r.Verify || r.NeedLogin || !r.GuestRestricted || r.Comments == nil {
		t.Fatal("guest rejection should be scoped to the list")
	}
	if r = call("publishcomment"); !r.NeedLogin {
		t.Fatal("guest publication allowed")
	}
	for _, method := range []string{"setcommentliked", "collectcommentsticker"} {
		if r = call(method); r.Error == "" || r.NeedLogin || r.Verify {
			t.Fatal("guest write allowed or prompted", method)
		}
	}
	if reads != 4 {
		t.Fatalf("unexpected read count: %d", reads)
	}
}
