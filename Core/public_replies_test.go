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

// Real worker, isolated test profile, and a transport that never touches the network.
func TestPublicReplySession(t *testing.T) {
	var output bytes.Buffer
	var calls int
	var sentAccount, sentDevice bool
	body := `{"comments":[{"cid":"r1","user_digged":1}],"cursor":20,"has_more":1}`
	code := 200
	challenge := false
	tr := &http.Transport{}
	fake := roundTrip(func(r *http.Request) (*http.Response, error) {
		calls++
		if r.Method != "GET" || !strings.HasPrefix(r.URL.Path, "/aweme/v1/web/comment/list/") {
			t.Fatal("unexpected read or account action")
		}
		sentDevice = strings.Contains(r.Header.Get("Cookie"), "ttwid=same-device")
		sentAccount = r.Header.Get("Cookie") != "ttwid=same-device" || r.Header.Get("uifid") != ""
		h := make(http.Header)
		if challenge {
			h.Set("X-Vc-Bdturing-Parameters", "challenge")
		}
		return &http.Response{StatusCode: code, Status: http.StatusText(code), Header: h, Body: io.NopCloser(strings.NewReader(body))}, nil
	})
	for _, scheme := range []string{"https", "http"} {
		tr.RegisterProtocol(scheme, fake)
	}
	c, err := dy.NewAt(t.TempDir(), tr)
	if err != nil {
		t.Fatal(err)
	}
	if err = c.SaveCookies([]dy.Cookie{
		{Name: "sessionid", Value: "account"}, {Name: "ttwid", Value: "same-device"},
		{Name: "UIFID", Value: "test"}, {Name: "other", Value: "ignored"},
	}); err != nil {
		t.Fatal(err)
	}
	s := newServer(c, &output)
	s.videos.add(dy.Video{ID: "public", PlayURL: "https://fixture.invalid/v", Public: true},
		dy.Video{ID: "private", PlayURL: "https://fixture.invalid/other"})
	call := func(method, id, parent string, page int, guest bool) response {
		t.Helper()
		previous := calls
		output.Reset()
		ctx, cancel := context.WithTimeout(t.Context(), time.Second)
		defer cancel()
		s.handle(ctx, cancel, envelope{ID: 42, Method: method, Args: args{ID: id, CommentID: parent, Page: page, Public: true}})
		var r response
		if err := json.Unmarshal(output.Bytes(), &r); err != nil || r.ID != 42 {
			t.Fatal("unexpected browser callback or no result", err)
		}
		if !c.SignedIn() || !sentDevice || sentAccount == guest || r.Comments == nil ||
			r.Comments.Guest != guest || calls-previous != 1 || r.Comments.Direct != 1 || r.Comments.Page != 0 {
			t.Fatalf("method=%s id=%s page=%d signedIn=%t device=%t account=%t calls=%d route=%+v", method, id, page, c.SignedIn(), sentDevice, sentAccount, calls-previous, r.Comments)
		}
		return r
	}
	if r := call("comments", "public", "", 0, false); r.Error != "" || !strings.Contains(output.String(), `"Liked":true`) {
		t.Fatal("lost signed-in root likes")
	}
	if r := call("replies", "public", "parent", 0, true); r.Error != "" {
		t.Fatal(r.Error)
	}
	s.videos.clear() // an ongoing reply cursor cannot change identity on cache eviction
	if r := call("replies", "public", "parent", 1, true); r.Error != "" {
		t.Fatal(r.Error)
	}
	s.videos.add(dy.Video{ID: "public", PlayURL: "https://fixture.invalid/v", Public: true},
		dy.Video{ID: "private", PlayURL: "https://fixture.invalid/other"})
	for _, id := range []string{"private", "unknown"} {
		if r := call("replies", id, "parent", 0, false); r.Error != "" {
			t.Fatal(r.Error)
		}
	}
	body = `{"status_code":8}`
	if r := call("replies", "public", "login", 0, true); r.Error == "" || r.Verify || r.NeedLogin {
		t.Fatal("a public read cannot expire the active account")
	}
	body = " "
	if r := call("replies", "public", "empty", 0, true); r.Error == "" || r.Verify {
		t.Fatal("empty is not a challenge")
	}
	code = http.StatusForbidden
	if r := call("replies", "public", "denied", 0, true); r.Error == "" || r.Verify {
		t.Fatal("forbidden is not a challenge")
	}
	code = 200
	challenge = true
	if r := call("replies", "public", "blocked", 0, true); !r.Verify {
		t.Fatal("header challenge lost")
	}
	challenge = false
	body = `{"status_code":2154}`
	if r := call("replies", "public", "blocked2", 0, true); !r.Verify {
		t.Fatal("server challenge lost")
	}
	body = `{"status_code":0,"comments":[{"cid":"r1"}],"verify_data":"{}"}`
	if r := call("replies", "public", "placeholder", 0, true); r.Error != "" || r.Verify {
		t.Fatal("empty encoded placeholder")
	}
	if r := call("comments", "public", "", 0, false); r.Error != "" {
		t.Fatal(r.Error)
	}
}
