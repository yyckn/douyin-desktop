package dy

import (
	"context"
	"errors"
	"net/http"
	"strconv"
	"sync"
	"testing"
	"time"
)

func TestReplyDirectDoesNotWaitForBrowser(t *testing.T) {
	c, reqs := fakeDouyin(func(r *http.Request) string {
		switch r.URL.Query().Get("cursor") {
		case "0":
			return `{"status_code":0,"comments":[{"cid":"a"}],"cursor":20,"has_more":1}`
		case "20":
			return `{"status_code":0,"comments":[{"cid":"b"}],"cursor":21,"has_more":0}`
		default:
			t.Fatal("wrong page")
			return ""
		}
	})
	w := &fakeWeb{}
	c.SetWeb(w)
	writeGate.lock(true)
	defer writeGate.unlock()
	read := c.CommentPages("video", "root", "target")
	for i := range 2 {
		ctx, cancel := context.WithTimeout(t.Context(), time.Second)
		trace := &CommentTiming{}
		got, err := read(TraceComments(ctx, trace))
		cancel()
		if err != nil || len(got) != 1 || trace.Direct != 1 || trace.Page != 0 {
			t.Fatalf("page %d: %+v %v", i, trace, err)
		}
	}
	if tail, err := read(t.Context()); err != nil || len(tail) != 0 || len(*reqs) != 2 || len(w.scripts) != 0 {
		t.Fatal("unexpected extra request")
	}
	if (*reqs)[0].URL.Query().Get("insert_ids") != "target" || (*reqs)[1].URL.Query().Has("insert_ids") {
		t.Fatal("target on wrong page")
	}
}

func TestCommentsStopOnChallenge(t *testing.T) {
	for _, parent := range []string{"", "root"} {
		for _, tc := range []struct {
			body     string
			expected error
		}{
			{`{"status_code":2154}`, ErrVerify},
			{`{"status_code":0,"verify_data":{"required":true}}`, ErrVerify},
			{`{"status_code":8}`, ErrNeedLogin},
		} {
			c, reqs := fakeDouyin(func(*http.Request) string { return tc.body })
			w := &fakeWeb{}
			c.SetWeb(w)
			_, err := c.CommentPages("video", parent, "")(t.Context())
			if !errors.Is(err, tc.expected) || len(w.scripts) != 0 || len(*reqs) != 1 {
				t.Fatalf("%v, %d requests", err, len(*reqs))
			}
		}
	}
}

func TestReplyPageFallbackAndScope(t *testing.T) {
	c, reqs := fakeDouyin(func(*http.Request) string { return "" })
	w := &fakeWeb{replies: []string{reply(`{"status_code":0,"comments":[{"cid":"one"}],"cursor":1,"has_more":1}`), reply(`{"status_code":0,"comments":[{"cid":"two"}]}`)}}
	c.SetWeb(w)
	next := c.Replies("video", "thread")
	for i := range 2 {
		rows, err := next()
		if err != nil || len(rows) != 1 || len(*reqs) != 1 || len(w.scripts) != i+1 {
			t.Fatalf("page %d: %v", i, err)
		}
	}
	if _, err := c.Replies("video", "other")(); err != nil || len(*reqs) != 2 {
		t.Fatal("page preference leaked")
	}
}

func TestReplyGateCancellation(t *testing.T) {
	writeGate.lock(true)
	defer writeGate.unlock()
	ctx, cancel := context.WithCancel(t.Context())
	defer cancel()
	done := make(chan error, 1)
	go func() { done <- writeGate.lockComment(ctx, true) }()
	deadline := time.Now().Add(time.Second)
	for {
		writeGate.mu.Lock()
		n := writeGate.replies
		writeGate.mu.Unlock()
		if n > 0 {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("not queued")
		}
		time.Sleep(time.Millisecond)
	}
	cancel()
	select {
	case err := <-done:
		if !errors.Is(err, context.Canceled) {
			t.Fatal(err)
		}
	case <-time.After(time.Second):
		t.Fatal("stale request did not leave the queue")
	}
}

func TestReplyResumeOnlyBlockedRead(t *testing.T) {
	c, reqs := fakeDouyin(func(*http.Request) string { return `{"status_code":0,"comments":[]}` })
	w := &fakeWeb{replies: []string{reply(`{"status_code":0,"comments":[{"cid":"ok"}]}`)}}
	c.SetWeb(w)
	c.KeepReplyPage()
	for i := range 2 {
		tr := &CommentTiming{Resume: i == 0}
		rows, err := c.CommentPages("video", strconv.Itoa(i), "")(TraceComments(t.Context(), tr))
		if err != nil || len(rows) != 1-i || len(w.scripts) != 1 || len(*reqs) != i {
			t.Fatalf("i=%d err=%v", i, err)
		}
	}
}
func TestNoPageForCommentPrefetch(t *testing.T) {
	c, reqs := fakeDouyin(func(*http.Request) string { return "" })
	w := &fakeWeb{}
	c.SetWeb(w)
	trace := &CommentTiming{Prefetch: true}
	_, err := c.CommentPages("video", "", "")(TraceComments(t.Context(), trace))
	if !errors.Is(err, ErrCommentDeferred) || len(*reqs) != 1 || len(w.scripts) != 0 || trace.Page != 0 {
		t.Fatal(err, trace)
	}
}

func TestIncludedRepliesAllowPartialButRejectMalformed(t *testing.T) {
	c, _ := fakeDouyin(func(*http.Request) string {
		return `{"comments":[
 {"cid":"1","reply_comment_total":1,"reply_comment":[{"cid":"a","text":"complete"}]},
 {"cid":"2","reply_comment_total":2,"reply_comment":[{"cid":"b"}]},
 {"cid":"3","reply_comment_total":2,"reply_comment":[{"cid":"c"},{"cid":"c"}]},
 {"cid":"4","reply_comment_total":1,"reply_comment":{}}
 ]}`
	})
	rows, err := c.Comments("video")()
	if err != nil || len(rows) != 4 || len(rows[0].IncludedReplies) != 1 || rows[0].IncludedReplies[0].Text != "complete" {
		t.Fatal(err, rows)
	}
	if len(rows[1].IncludedReplies) != 1 || rows[1].IncludedReplies[0].ID != "b" || rows[1].Replies != 2 {
		t.Fatal("missing partial preview or incorrect total")
	}
	for _, r := range rows[2:] {
		if len(r.IncludedReplies) != 0 {
			t.Fatal("duplicate or malformed preview cached")
		}
	}
}

func TestReplyDenialIsNotRetried(t *testing.T) {
	for _, code := range []int{403, 429, 503} {
		c, _ := fakeDouyin(func(*http.Request) string { return "" })
		calls := 0
		c.http.Transport = funcRT(func(*http.Request) (*http.Response, error) {
			calls++
			return &http.Response{StatusCode: code, Status: strconv.Itoa(code), Header: http.Header{}, Body: http.NoBody}, nil
		})
		w := &fakeWeb{}
		c.SetWeb(w)
		_, err := c.Replies("video", "one")()
		if err == nil || calls != 1 || len(w.scripts) != 0 || errors.Is(err, ErrVerify) {
			t.Fatalf("status %d: %v", code, err)
		}
	}
}

func TestReplyGatePrefersReplyButYieldsToNextWrite(t *testing.T) {
	g := &pageGate{}
	g.cond = sync.NewCond(&g.mu)
	g.lock(true)
	order := make(chan string, 3)
	go func() { g.lock(true); order <- "write"; g.unlock() }()
	for range 2 {
		go func() {
			if g.lockComment(t.Context(), true) == nil {
				order <- "reply"
				g.unlock()
			}
		}()
	}
	deadline := time.Now().Add(time.Second)
	for {
		g.mu.Lock()
		waiting := g.replies == 2 && g.interactive == 1
		g.mu.Unlock()
		if waiting {
			break
		}
		if time.Now().After(deadline) {
			g.unlock()
			t.Fatal("did not queue")
		}
		time.Sleep(time.Millisecond)
	}
	g.unlock()
	for _, want := range []string{"reply", "write", "reply"} {
		select {
		case got := <-order:
			if want != got {
				t.Fatalf("want %s, got %s", want, got)
			}
		case <-time.After(time.Second):
			t.Fatal("queue stalled")
		}
	}
}

// A verified reply pane may reuse the same official page for adjacent
// threads. It must not keep ordinary reads on the page after the deadline.
func TestReplyPageWindow(t *testing.T) {
	c, requests := fakeDouyin(func(*http.Request) string { return `{"status_code":0,"comments":[{"cid":"direct"}]}` })
	w := &fakeWeb{replies: []string{reply(`{"status_code":0,"comments":[{"cid":"page"}]}`)}}
	c.SetWeb(w)
	now := time.Now()
	c.nowFunc = func() time.Time { return now }
	check := func(parent string, want string) {
		t.Helper()
		timing := &CommentTiming{ReplyPage: true}
		rows, err := c.CommentPages("video", parent, "")(TraceComments(t.Context(), timing))
		if err != nil || len(rows) != 1 || rows[0].ID != want {
			t.Fatalf("%s: %v %v", want, rows, err)
		}
	}
	check("a", "direct")
	c.KeepReplyPage()
	check("b", "page")
	check("c", "page")
	check("", "direct")
	now = now.Add(c.cooldown() + time.Second)
	check("d", "direct")
	c.KeepReplyPage()
	c.ResetReplyPage()
	check("e", "direct")
	if len(*requests) != 4 || len(w.scripts) != 2 {
		t.Fatalf("direct %d, web %d", len(*requests), len(w.scripts))
	}
}

func TestRenewedReplyChallengeStops(t *testing.T) {
	c, reqs := fakeDouyin(func(*http.Request) string { t.Fatal("unexpected retry"); return "" })
	w := &fakeWeb{replies: []string{`{"http":200,"verify":true}`}}
	c.SetWeb(w)
	c.KeepReplyPage()
	_, err := c.CommentPages("video", "b", "")(TraceComments(t.Context(), &CommentTiming{ReplyPage: true}))
	if !errors.Is(err, ErrVerify) || len(*reqs) != 0 || len(w.scripts) != 1 {
		t.Fatal("did not stop for verification")
	}
}

// A guest reads through the current signed-out client. Even a previous
// verification in a different thread must not start a background browser.
func TestGuestCommentPages(t *testing.T) {
	for _, parent := range []string{"", "root"} {
		c, requests := fakeDouyin(func(r *http.Request) string {
			if r.Method != http.MethodGet || r.Header.Get("Cookie") != "" {
				t.Fatal("not a public read")
			}
			if (parent == "" && r.URL.Path != commentsPath) || (parent != "" && r.URL.Path != repliesPath) {
				t.Fatal("incorrect route")
			}
			switch r.URL.Query().Get("cursor") {
			case "0":
				return `{"comments":[{"cid":"a"}],"has_more":1,"cursor":20}`
			case "20":
				return `{"comments":[{"cid":"b"}]}`
			default:
				t.Fatal("lost pager")
				return ""
			}
		})
		w := &fakeWeb{}
		c.SetWeb(w)
		c.KeepReplyPage()
		read := c.CommentPages("video", parent, "")
		for _, want := range []string{"a", "b"} {
			timing := &CommentTiming{Guest: true, ReplyPage: true}
			rows, err := read(TraceComments(t.Context(), timing))
			if err != nil || len(rows) != 1 || rows[0].ID != want || timing.Direct != 1 || timing.Page != 0 {
				t.Fatal(err, rows, timing)
			}
		}
		if len(*requests) != 2 || len(w.scripts) != 0 {
			t.Fatal("unexpected requests")
		}
	}
}

func TestGuestCommentStopsWithoutBrowser(t *testing.T) {
	for _, parent := range []string{"", "root"} {
		for _, tc := range []struct {
			body string
			want error
		}{
			{"  ", nil},
			{`{"status_code":8}`, ErrNeedLogin},
			{`{"status_code":2154}`, ErrVerify},
			{`{"verify_data":{"required":true}}`, ErrVerify},
		} {
			for _, prefetch := range []bool{false, true} {
				c, requests := fakeDouyin(func(*http.Request) string { return tc.body })
				w := &fakeWeb{}
				c.SetWeb(w)
				timing := &CommentTiming{Guest: true, Prefetch: prefetch}
				_, err := c.CommentPages("video", parent, "")(TraceComments(t.Context(), timing))
				if err == nil || errors.Is(err, ErrCommentDeferred) || (tc.want != nil && !errors.Is(err, tc.want)) ||
					len(*requests) != 1 || len(w.scripts) != 0 || timing.Page != 0 {
					t.Fatal(err, timing)
				}
			}
		}
	}
}

func TestGuestCommentManualResume(t *testing.T) {
	c, requests := fakeDouyin(func(*http.Request) string { t.Fatal("unrequested direct retry"); return "" })
	w := &fakeWeb{replies: []string{reply(`{"comments":[{"cid":"ok"}]}`)}}
	c.SetWeb(w)
	c.KeepReplyPage()
	trace := &CommentTiming{Guest: true, Resume: true}
	rows, err := c.CommentPages("video", "root", "")(TraceComments(t.Context(), trace))
	if err != nil || len(rows) != 1 || rows[0].ID != "ok" || len(*requests) != 0 || len(w.scripts) != 1 || trace.Page != 1 {
		t.Fatal(err, trace)
	}
}

func TestPublicReplyManualResumeAndVerifiedWindow(t *testing.T) {
	c, requests := fakeDouyin(func(r *http.Request) string {
		if r.Header.Get("Cookie") != "ttwid=existing" || r.Header.Get("uifid") != "" {
			t.Fatal("account credentials used for public replies")
		}
		if r.URL.Query().Get("comment_id") == "first" {
			return `{"status_code":2154}`
		}
		return `{"comments":[{"cid":"direct"}]}`
	})
	c.login.Store(&login{signedIn: true, cookie: "sessionid=fixture; ttwid=existing", uifid: "account"})
	now := time.Now()
	c.nowFunc = func() time.Time { return now }
	w := &fakeWeb{replies: []string{
		reply(`{"comments":[{"cid":"resumed"}],"cursor":20,"has_more":1}`),
		reply(`{"comments":[{"cid":"next"}]}`),
		reply(`{"comments":[{"cid":"official"}]}`),
	}}
	c.SetWeb(w)
	read := c.PublicReplyPages("video", "first", "")
	if _, err := read(t.Context()); !errors.Is(err, ErrVerify) || len(w.scripts) != 0 || len(*requests) != 1 {
		t.Fatal("did not stop on challenge", err)
	}
	c.KeepReplyPage()
	for i, want := range []string{"resumed", "next"} {
		trace := &CommentTiming{Resume: i == 0}
		rows, err := read(TraceComments(t.Context(), trace))
		if err != nil || len(rows) != 1 || rows[0].ID != want || trace.Guest || trace.Page != 1 || trace.Direct != 0 {
			t.Fatal("lost verified cursor", err, trace)
		}
	}
	trace := &CommentTiming{ReplyPage: true}
	rows, err := c.PublicReplyPages("video", "other", "")(TraceComments(t.Context(), trace))
	if err != nil || len(rows) != 1 || rows[0].ID != "official" || trace.Guest || trace.Page != 1 || len(*requests) != 1 {
		t.Fatal("discarded the verified reply session", err, trace)
	}
	now = now.Add(c.cooldown() + time.Second)
	trace = &CommentTiming{ReplyPage: true}
	rows, err = c.PublicReplyPages("video", "later", "")(TraceComments(t.Context(), trace))
	if err != nil || len(rows) != 1 || rows[0].ID != "direct" || !trace.Guest || len(*requests) != 2 ||
		len(w.scripts) != 3 || !c.SignedIn() {
		t.Fatal("verified reply window was not bounded", err, trace)
	}
}

func TestReplyReaderTracksSuccessNotChallenges(t *testing.T) {
	c, calls := fakeDouyin(func(r *http.Request) string {
		switch r.URL.Query().Get("comment_id") {
		case "empty":
			return ""
		case "denied":
			return `{"status_code":2154}`
		}
		return `{"comments":[{"cid":"direct"}]}`
	})
	now := time.Now()
	c.nowFunc = func() time.Time { return now }
	c.login.Store(&login{signedIn: true})
	w := &fakeWeb{replies: []string{
		reply(`{"comments":[{"cid":"page"}]}`),
		reply(`{"comments":[{"cid":"page"}]}`),
		`{"http":200,"verify":true}`,
		reply(`{"comments":[{"cid":"page"}]}`),
	}}
	c.SetWeb(w)
	check := func(id, want string) {
		t.Helper()
		tr := &CommentTiming{}
		rows, err := c.CommentPages("video", id, "")(TraceComments(t.Context(), tr))
		if want == "blocked" {
			if !errors.Is(err, ErrVerify) || tr.Direct+tr.Page != 1 {
				t.Fatal(err, tr)
			}
		} else if err != nil || len(rows) != 1 || rows[0].ID != want {
			t.Fatal(id, rows, err)
		}
	}
	check("first", "direct")
	check("denied", "blocked")
	check("second", "direct")
	check("empty", "page")
	now = now.Add(c.cooldown() - time.Second)
	check("third", "page")
	check("", "direct")
	now = now.Add(2 * time.Second)
	check("fourth", "blocked")
	if c.onPage() {
		t.Fatal("reader choice is not verification")
	}
	now = now.Add(c.cooldown())
	check("cold", "direct")
	check("empty", "page")
	c.ResetReplyPage()
	check("reset", "direct")
	if len(*calls) != 8 || len(w.scripts) != 4 {
		t.Fatalf("direct %d page %d", len(*calls), len(w.scripts))
	}
}
