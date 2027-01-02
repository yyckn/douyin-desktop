package dy

import (
	"context"
	"errors"
	"net/http"
	"strconv"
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
		if err != nil || len(got) != 1 || trace.Direct != 1 || !trace.Guest {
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
			timing := &CommentTiming{}
			rows, err := read(TraceComments(t.Context(), timing))
			if err != nil || len(rows) != 1 || rows[0].ID != want || timing.Direct != 1 || !timing.Guest {
				t.Fatal(err, rows, timing)
			}
		}
		if len(*requests) != 2 || len(w.scripts) != 0 {
			t.Fatal("unexpected requests")
		}
	}
}

func TestGuestCommentIdentityDoesNotDependOnTracingOrProfile(t *testing.T) {
	for _, parent := range []string{"", "root"} {
		for _, signedIn := range []bool{false, true} {
			c, reqs := fakeDouyin(func(*http.Request) string { return `{"comments":[{"cid":"1"}],"has_more":1,"cursor":20}` })
			c.login.Store(&login{signedIn: signedIn, cookie: "ttwid=existing; sessionid=old; other=old", uifid: "old"})
			w := &fakeWeb{}
			c.SetWeb(w)
			read := c.CommentPages("v", parent, "")
			if _, err := read(t.Context()); err != nil {
				t.Fatal(err)
			}
			c.login.Store(&login{signedIn: true, cookie: "sessionid=new; ttwid=new", uifid: "new"})
			c.KeepReplyPage()
			if _, err := read(t.Context()); err != nil {
				t.Fatal(err)
			}
			if len(*reqs) != 2 || len(w.scripts) != 0 || !c.SignedIn() {
				t.Fatal("unexpected browser or account change")
			}
			for _, req := range *reqs {
				if req.Header.Get("Cookie") != "ttwid=existing" || req.Header.Get("uifid") != "" {
					t.Fatal("leaked session across pages")
				}
			}
		}
	}
}

func TestCommentCancellationAndRetryKeepPosition(t *testing.T) {
	for _, parent := range []string{"", "root"} {
		calls := 0
		c, reqs := fakeDouyin(func(r *http.Request) string {
			calls++
			if calls == 1 {
				return `{"comments":[{"cid":"one"}],"has_more":1,"cursor":17}`
			}
			if r.URL.Query().Get("cursor") != "17" {
				t.Fatal("skipped or replayed page")
			}
			if calls == 2 {
				return `{"status_code":2154}`
			}
			return `{"comments":[{"cid":"two"}]}`
		})
		read := c.CommentPages("v", parent, "")
		ctx, cancel := context.WithCancel(t.Context())
		cancel()
		if _, err := read(ctx); !errors.Is(err, context.Canceled) || len(*reqs) != 0 {
			t.Fatal("cancelled read sent to server")
		}
		if rows, err := read(t.Context()); err != nil || len(rows) != 1 || rows[0].ID != "one" {
			t.Fatal(err, rows)
		}
		if _, err := read(t.Context()); !errors.Is(err, ErrVerify) || len(*reqs) != 2 {
			t.Fatal("retry on denial", err)
		}
		if rows, err := read(t.Context()); err != nil || len(rows) != 1 || rows[0].ID != "two" || len(*reqs) != 3 {
			t.Fatal(err, rows)
		}
	}
}

func TestGuestEmptyPagesDoNotSpin(t *testing.T) {
	c, requests := fakeDouyin(func(r *http.Request) string {
		cursor, _ := strconv.Atoi(r.URL.Query().Get("cursor"))
		return `{"comments":[],"has_more":1,"cursor":` + strconv.Itoa(cursor+1) + `}`
	})
	_, err := c.CommentPages("v", "", "")(t.Context())
	if err == nil || len(*requests) != 3 {
		t.Fatal("unexpected paging", err, len(*requests))
	}
}
