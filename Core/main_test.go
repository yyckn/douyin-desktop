package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"douyin/internal/dy"
)

// Exercise the real duplex JSON transport without any network calls.
func TestPrivatePipeLogin(t *testing.T) {
	dir := t.TempDir()
	client, err := dy.NewAt(dir, &http.Transport{})
	if err != nil {
		t.Fatal(err)
	}
	sr, cw := io.Pipe()
	cr, sw := io.Pipe()
	defer cw.Close()
	defer cr.Close()
	defer sr.Close()
	defer sw.Close()
	s := newServer(client, sw)
	go s.serve(sr)
	dec := json.NewDecoder(cr)
	send := func(line string) {
		t.Helper()
		if _, err := io.WriteString(cw, line+"\n"); err != nil {
			t.Fatal(err)
		}
	}
	receive := func() envelope {
		t.Helper()
		var r envelope
		if err := dec.Decode(&r); err != nil {
			t.Fatal(err)
		}
		return r
	}
	send(`{"id":1,"method":"SignedIn","args":{"cookies":[{"name":"sessionid","value":"ignored-input"}]}}`)
	if r := receive(); r.ID != 1 || string(r.Result) != "false" {
		t.Fatal("external input affected profile")
	}
	send(`{"id":2,"method":"SyncCookies","args":{}}`)
	if r := receive(); r.Callback != 1 || r.Method != "Cookies" {
		t.Fatal("missing official page callback")
	}
	send(`{"callback":1,"result":[{"name":"sessionid","value":"synthetic-fixture-only","domain":".douyin.com","expires":-1}]}`)
	if r := receive(); r.ID != 2 || string(r.Result) != "true" {
		t.Fatalf("sync failed %s", r.Error)
	}
	f := filepath.Join(dir, "cookies.dpapi")
	raw, err := os.ReadFile(f)
	if err != nil || len(raw) == 0 || bytes.Contains(raw, []byte("synthetic-fixture-only")) {
		t.Fatal("state was not protected")
	}
	c2, err := dy.NewAt(dir, &http.Transport{})
	if err != nil || !c2.SignedIn() {
		t.Fatal("saved state did not reload")
	}
	send(`{"id":3,"method":"Logout"}`)
	if r := receive(); r.ID != 3 || string(r.Result) != "true" {
		t.Fatalf("logout failed %s", r.Error)
	}
	if _, err = os.Stat(f); !errors.Is(err, os.ErrNotExist) {
		t.Fatal("logout left profile state")
	}
	send(`{"id":4,"method":"Chats"}`)
	if r := receive(); r.ID != 4 || r.Error == "" {
		t.Fatal("unauthenticated chats accepted")
	}
}

func TestCursorRetryAndRefresh(t *testing.T) {
	var pages pageCache
	key := pageKey{Method: "picks"}
	ctx := context.Background()
	n := 0
	read := func() (any, error) {
		n++
		if n == 2 {
			return nil, errors.New("temporary")
		}
		return n, nil
	}
	if v, err := pages.take(ctx, key, 0, read); v != 1 || err != nil {
		t.Fatal("first page")
	}
	if _, err := pages.take(ctx, key, 1, nil); err == nil {
		t.Fatal("failure ignored")
	}
	if v, err := pages.take(ctx, key, 1, nil); v != 3 || err != nil {
		t.Fatal("retry failed")
	}
	if _, err := pages.take(ctx, key, 1, nil); err == nil {
		t.Fatal("duplicate pagination")
	}
	if v, err := pages.take(ctx, key, 0, read); v != 4 || err != nil {
		t.Fatal("refresh failed")
	}
	pages.clear()
	if _, err := pages.take(ctx, key, 1, nil); err == nil {
		t.Fatal("stale cursor after logout")
	}
}

type roundTrip func(*http.Request) (*http.Response, error)

func (f roundTrip) RoundTrip(req *http.Request) (*http.Response, error) { return f(req) }

func TestReadOnlyRangeProxy(t *testing.T) {
	for _, bad := range []string{"https://foo.douyin.com.evil.local/", "http://127.0.0.1/", "file:///C:/a", "https://www.douyin.com:8443", "https://user@www.douyin.com/"} {
		if u, e := url.Parse(bad); e == nil && allowedMedia(u) {
			t.Errorf("media allowlist failed: %s", bad)
		}
	}
	p := &mediaProxy{host: "127.0.0.1:15000", routes: map[string]string{"/video.mp4": "https://media.douyinvod.com/video.mp4"}}
	p.client = &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
		if req.Header.Get("Range") != "bytes=4-7" || req.Header.Get("Referer") != "https://www.douyin.com/" || req.Header.Get("Cookie") != "" || req.Header.Get("Authorization") != "" {
			t.Fatal("incorrect upstream headers")
		}
		return &http.Response{StatusCode: 206, Body: io.NopCloser(strings.NewReader("abcd")), Header: http.Header{"Content-Range": {"bytes 4-7/100"}, "Set-Cookie": {"discard=1"}}}, nil
	})}
	for _, tc := range []struct {
		method, path string
		status       int
	}{{"GET", "/video.mp4", 206}, {"POST", "/video.mp4", 404}, {"GET", "/missing", 404}} {
		req := httptest.NewRequest(tc.method, "http://"+p.host+tc.path, nil)
		req.Header.Set("Range", "bytes=4-7")
		req.Header.Set("Authorization", "discard")
		req.Header.Set("Cookie", "discard=1")
		result := httptest.NewRecorder()
		p.ServeHTTP(result, req)
		if result.Code != tc.status || result.Header().Get("Set-Cookie") != "" {
			t.Errorf("unexpected status or headers: %v", result)
		}
		if tc.status == 206 && (result.Body.String() != "abcd" || result.Header().Get("Content-Range") != "bytes 4-7/100") {
			t.Fatal("lost range response")
		}
	}
}

func TestVerificationResult(t *testing.T) {
	for _, raw := range []string{"true", "false", "null", "", `{"state":"failed"}`, `{"state":"unavailable"}`, `{"state":"pending"}`} {
		if verificationPassed([]byte(raw)) {
			t.Fatalf("unexpected verification completion for %q", raw)
		}
	}
	if !verificationPassed([]byte(`{"state":"passed"}`)) {
		t.Fatal("explicit verification success was ignored")
	}
}

func TestChallengeOnlyOnOfficialOrigin(t *testing.T) {
	s := new(server)
	if !s.rememberChallenge(&dy.VerifyError{URL: "https://www.douyin.com/aweme/v1/web/comment/list/?item_id=123"}) || !strings.Contains(s.challenge, "item_id=123") {
		t.Fatal("missing challenge")
	}
	s.rememberChallenge(&dy.VerifyError{URL: "https://foreign.example/aweme/v1/web/comment/list/"})
	if s.challenge != "" {
		t.Fatal("untrusted challenge address")
	}
	if !s.rememberChallenge(dy.ErrVerify) || s.challenge != "" {
		t.Fatal("generic verification error must not generate a write")
	}
}

func TestCancelledCallback(t *testing.T) {
	var out bytes.Buffer
	s := &server{out: &out}
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	if _, err := s.invoke(ctx, "Load", nil); !errors.Is(err, context.Canceled) {
		t.Fatal("canceled callback was not released")
	}
	s.callbacks.Range(func(_, _ any) bool { t.Fatal("callback retained"); return false })
}
func TestVideoCacheHonorsProfileAndLifetime(t *testing.T) {
	s := new(server)
	s.videos.add(dy.Video{ID: "123", PlayURL: "https://cdn.douyinvod.com/fixture.mp4"})
	got, err := s.dispatch(t.Context(), "video", args{ID: "123"})
	if err != nil || got.(dy.Video).ID != "123" {
		t.Fatal("feed entry not reused")
	}
	s.videos.clear()
	if _, ok := s.videos.get("123"); ok {
		t.Fatal("cache retained across logout")
	}
}
