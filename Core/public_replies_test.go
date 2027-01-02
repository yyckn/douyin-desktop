package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"strings"
	"testing"
	"time"

	"douyin/internal/dy"
)

// A real signed-in worker with an in-memory HTTP service. Inspect each request
// on the wire, rather than trusting the telemetry flag or the UI's login state.
type commentFixture struct {
	server    *server
	client    *dy.Client
	output    bytes.Buffer
	requests  []*http.Request
	body      string
	code      int
	challenge bool
}

func signedInCommentFixture(t *testing.T) *commentFixture {
	t.Helper()
	f := &commentFixture{body: `{"comments":[{"cid":"a"}],"has_more":1,"cursor":20}`, code: 200}
	tr := &http.Transport{}
	fake := roundTrip(func(r *http.Request) (*http.Response, error) {
		if r.Method != "GET" {
			t.Fatal("unexpected account action")
		}
		f.requests = append(f.requests, r)
		h := make(http.Header)
		if f.challenge {
			h.Set("X-Vc-Bdturing-Parameters", "test")
		}
		return &http.Response{StatusCode: f.code, Status: http.StatusText(f.code), Header: h, Body: io.NopCloser(strings.NewReader(f.body))}, nil
	})
	for _, scheme := range []string{"http", "https"} {
		tr.RegisterProtocol(scheme, fake)
	}
	client, err := dy.NewAt(t.TempDir(), tr)
	if err != nil {
		t.Fatal(err)
	}
	if err = client.SaveCookies([]dy.Cookie{
		{Name: "sessionid", Value: "test-account"}, {Name: "ttwid", Value: "same-device"},
		{Name: "UIFID", Value: "test-account"}, {Name: "msToken", Value: "test-account"},
		{Name: "s_v_web_id", Value: "test-account"}, {Name: "other", Value: "test-account"},
	}); err != nil {
		t.Fatal(err)
	}
	f.client = client
	f.server = newServer(client, &f.output)
	f.server.videos.add(dy.Video{ID: "public", PlayURL: "https://fixture.invalid/v", Public: true},
		dy.Video{ID: "private", PlayURL: "https://fixture.invalid/p"})
	return f
}

func (f *commentFixture) call(t *testing.T, method string, a args) response {
	t.Helper()
	f.output.Reset()
	ctx, cancel := context.WithTimeout(t.Context(), time.Second)
	defer cancel()
	f.server.handle(ctx, cancel, envelope{ID: 42, Method: method, Args: a})
	var r response
	if err := json.Unmarshal(f.output.Bytes(), &r); err != nil || r.ID != 42 {
		t.Fatal("unexpected WebView callback or missing result", err)
	}
	if !f.client.SignedIn() {
		t.Fatal("guest read modified signed-in account")
	}
	return r
}

func TestGuestOnlyEvenWhenSignedIn(t *testing.T) {
	for _, id := range []string{"public", "private", "unknown"} {
		for _, method := range []string{"comments", "replies"} {
			t.Run(method+"/"+id, func(t *testing.T) {
				f := signedInCommentFixture(t)
				f.client.KeepReplyPage() // a different account operation was verified
				a := args{ID: id, Public: true, Target: "focus"}
				if method == "replies" {
					a.CommentID = "parent"
				}
				for i := range 2 {
					a.Page = i
					got := f.call(t, method, a)
					if got.Error != "" || len(f.requests) != i+1 {
						t.Fatalf("unexpected RPC result: %v requests=%d", got.Error, len(f.requests))
					}
					req := f.requests[i]
					if req.Header.Get("Cookie") != "ttwid=same-device" || req.Header.Get("uifid") != "" ||
						strings.Contains(req.URL.RawQuery, "test-account") || got.Comments == nil || !got.Comments.Guest || got.Comments.Direct != 1 {
						t.Fatalf("page=%d: account session reached visitor read or wrong route: %+v", i, got.Comments)
					}
					if req.URL.Query().Get("cursor") != []string{"0", "20"}[i] || req.URL.Query().Get("insert_ids") != []string{"focus", ""}[i] {
						t.Fatal("lost page or focus")
					}
					f.server.videos.clear()
					f.body = `{"status_code":0,"comments":[{"cid":"b"}],"verify_data":"{}"}`
				}
			})
		}
	}
}

// Exercise the web resources: root lists and focused insert_ids lookups.
// The ordinary reply reader is exercised separately in guest_replies_test.go.
func TestGuestOnlyRestrictionDoesNotReplaceWriteVerification(t *testing.T) {
	for _, method := range []string{"comments", "replies"} {
		for _, tc := range []struct {
			name, body string
			status     int
			header     bool
		}{
			{"login", `{"status_code":8}`, 200, false},
			{"challenge", `{"status_code":2154}`, 200, false},
			{"explicit", `{"status_code":0,"verify_data":{"show":true}}`, 200, false},
			{"header", "", 200, true},
			{"forbidden", "", 403, false},
			{"busy", "", 429, false},
			{"empty", "  ", 200, false},
			{"broken", "{", 200, false},
		} {
			t.Run(method+"/"+tc.name, func(t *testing.T) {
				f := signedInCommentFixture(t)
				f.server.challenge = "pending publish"
				f.challenge = tc.header
				f.code = tc.status
				f.body = tc.body
				a := args{ID: "public"}
				if method == "replies" {
					a.CommentID, a.Target = "thread", "focus"
				}
				r := f.call(t, method, a)
				if r.Error == "" || r.Verify || r.NeedLogin || r.GuestEmpty != (tc.name == "empty") || r.GuestRestricted != (tc.name != "broken" && tc.name != "empty") || len(f.requests) != 1 || f.server.challenge != "pending publish" {
					t.Fatalf("guest read must stop inline without retry or account UI: error=%t verify=%t needLogin=%t requests=%d", r.Error != "", r.Verify, r.NeedLogin, len(f.requests))
				}
			})
		}
	}
}

func TestGuestOnlyAuxiliaryReads(t *testing.T) {
	for _, method := range []string{"emojilist", "emojis", "commentsearchprompt"} {
		t.Run(method, func(t *testing.T) {
			f := signedInCommentFixture(t)
			f.challenge = true
			f.server.challenge = "pending publish"
			r := f.call(t, method, args{ID: "public"})
			if len(f.requests) != 1 || f.requests[0].Header.Get("Cookie") != "ttwid=same-device" ||
				r.Error == "" || r.Verify || r.NeedLogin || f.server.challenge != "pending publish" {
				t.Fatal("auxiliary resource used account or interfered with verification")
			}
		})
	}
}

func TestGuestOnlyBlockedPaginationAfterAccountVerification(t *testing.T) {
	for _, method := range []string{"comments", "replies"} {
		t.Run(method, func(t *testing.T) {
			f := signedInCommentFixture(t)
			a := args{ID: "unknown"}
			if method == "replies" {
				a.CommentID, a.Target = "thread", "focus"
			}
			if r := f.call(t, method, a); r.Error != "" {
				t.Fatal(r.Error)
			}
			a.Page = 1
			f.body = `{"status_code":2154}`
			if r := f.call(t, method, a); !r.GuestRestricted || r.Verify || r.NeedLogin {
				t.Fatal("guest denial changed account")
			}
			f.server.resetState(true)
			f.client.KeepReplyPage()
			if len(f.requests) != 2 {
				t.Fatal("account operation retried comments")
			}
			f.body = `{"status_code":0,"comments":[{"cid":"allowed"}]}`
			if r := f.call(t, method, a); r.Error != "" || r.Comments == nil || !r.Comments.Guest || r.Comments.Direct != 1 {
				t.Fatal("lost guest cursor", r.Error)
			}
			if len(f.requests) != 3 {
				t.Fatal("unexpected attempt count")
			}
			for _, req := range f.requests[1:] {
				if req.URL.Query().Get("cursor") != "20" || req.Header.Get("Cookie") != "ttwid=same-device" {
					t.Fatal("retry changed cursor or account")
				}
			}
		})
	}
}
