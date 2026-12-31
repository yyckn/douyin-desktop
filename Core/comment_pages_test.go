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
	if _, err := p.takeContext(t.Context(), other, 0, f); err != nil {
		t.Fatal(err)
	}
	p.afterVerification()
	if _, err := p.take(t.Context(), other, 1, nil); err == nil {
		t.Fatal("retained private cursor")
	}
	trace := &dy.CommentTiming{}
	if _, err := p.take(dy.TraceComments(t.Context(), trace), key, 1, nil); err != nil || !trace.Resume {
		t.Fatalf("lost page: %v", err)
	}
	trace = &dy.CommentTiming{}
	if _, err := p.take(dy.TraceComments(t.Context(), trace), key, 2, nil); err != nil || trace.Resume {
		t.Fatal("unexpected second resume")
	}
	p.clear()
	if _, err := p.take(t.Context(), key, 3, nil); err == nil {
		t.Fatal("retained on logout")
	}
}

func TestVerifiedReplyWindowIsScoped(t *testing.T) {
	var p pageCache
	first := pageKey{Method: "replies", Comment: "first"}
	second := pageKey{Method: "replies", Comment: "second"}
	comments := pageKey{Method: "comments"}
	deny := func() (any, error) { return nil, dy.ErrVerify }
	check := func(key pageKey, wantPage, wantResume bool) {
		t.Helper()
		trace := &dy.CommentTiming{}
		if _, err := p.take(dy.TraceComments(t.Context(), trace), key, 0, func() (any, error) { return nil, nil }); err != nil {
			t.Fatal(err)
		}
		if trace.ReplyPage != wantPage || trace.Resume != wantResume {
			t.Fatalf("got %+v for %s", trace, key.Method)
		}
	}
	if _, err := p.take(t.Context(), first, 0, deny); !errors.Is(err, dy.ErrVerify) {
		t.Fatal(err)
	}
	check(second, false, false)
	p.afterVerification()
	check(second, true, false)
	check(first, true, true)
	check(first, true, false)
	check(comments, false, false)
	p.clear()
	check(second, false, false)
	if _, err := p.take(t.Context(), comments, 0, deny); !errors.Is(err, dy.ErrVerify) {
		t.Fatal(err)
	}
	p.afterVerification()
	check(comments, false, true)
	check(first, false, false)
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
		s.handle(ctx, cancel, envelope{ID: 1, Method: method, Args: args{ID: "video", CommentID: "a"}})
		var r response
		if err := json.Unmarshal(out.Bytes(), &r); err != nil || r.ID != 1 {
			t.Fatal("unexpected browser callback or missing result", err)
		}
		return r
	}
	r := call("comments")
	if r.Error != "" || r.Comments == nil || !r.Comments.Guest || r.Comments.Direct != 1 ||
		r.Comments.Page != 0 || !bytes.Contains(out.Bytes(), []byte("IncludedReplies")) {
		t.Fatal("guest did not get direct comments with included replies", r.Error)
	}
	body = `{"comments":[{"cid":"b"}]}`
	r = call("replies")
	if r.Error != "" || r.Comments == nil || !r.Comments.Guest || r.Comments.Direct != 1 || r.Comments.Page != 0 {
		t.Fatal("guest did not get direct replies", r.Error)
	}
	body = ""
	if r = call("replies"); r.Error == "" || r.Verify || r.Deferred || r.Comments == nil || r.Comments.Page != 0 {
		t.Fatal("empty body was retried")
	}
	body = `{"status_code":2154}`
	if r = call("replies"); !r.Verify || r.Comments == nil || r.Comments.Page != 0 {
		t.Fatal("challenge not propagated")
	}
	for _, method := range []string{"publishcomment", "setcommentliked", "collectcommentsticker"} {
		if !call(method).NeedLogin {
			t.Fatal("guest write allowed", method)
		}
	}
	if reads != 4 {
		t.Fatalf("unexpected read count: %d", reads)
	}
}
