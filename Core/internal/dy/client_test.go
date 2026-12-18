package dy

import (
	"douyin/internal/media"
	"douyin/internal/sign"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"slices"
	"strings"
	"testing"
	"time"
)

func TestPager(t *testing.T) {
	pages := [][]int{{}, {1, 2}, {}, {3}}
	i := 0
	p := pager(func() ([]int, bool, error) {
		i++
		return pages[i-1], i < len(pages), nil
	})
	var got []int
	for range 4 {
		page, err := p()
		if err != nil {
			t.Fatal(err)
		}
		got = append(got, page...)
	}
	if fmt.Sprint(got) != "[1 2 3]" || i != len(pages) {
		t.Fatalf("got %v after %d fetches", got, i)
	}
}

// Search (two pages), a user's posts and the logged-in user's following list.
// Live: skipped unless LIVE is set.
func TestCovers(t *testing.T) {
	var list []aweme
	err := json.Unmarshal([]byte(`[{"aweme_id":"1","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?1"]},
		"cover":{"url_list":["c"]},"origin_cover":{"url_list":["o"]},"universal_cover_horizontal169_big":{"url_list":["w"]}}},
		{"aweme_id":"2","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?2"]},"cover":{"url_list":["c2"]}}}]`), &list)
	if err != nil {
		t.Fatal(err)
	}
	vs := videos(list)
	if len(vs) != 2 || vs[0].Cover != "c" || vs[0].Poster != "o" || vs[0].WideCover != "w" ||
		vs[1].Cover != "c2" || vs[1].Poster != "c2" || vs[1].WideCover != "" {
		t.Fatalf("covers: %+v", vs)
	}
}

// A comment's images and sticker, as the lists give them, are its pictures.
func TestCommentPics(t *testing.T) {
	var x comment
	err := json.Unmarshal([]byte(`{"cid":"1","text":"好[赞]","user":{"nickname":"甲","sec_uid":"sec-a"},"reply_to_username":"乙","reply_to_user_sec_id":"sec-b","image_list":[{"medium_url":{"url_list":["i1","i2"]},"origin_url":{"url_list":["o1"]}},{"medium_url":{"url_list":["i3"]}},{"medium_url":{"url_list":[]}}],
		"sticker":{"static_url":{"url_list":["s1"]},"animate_url":{"url_list":["a1"]}}}`), &x)
	if err != nil {
		t.Fatal(err)
	}
	want := []CommentPic{
		{Thumb: "i1", Origin: "o1"},
		{Thumb: "i3", Origin: "i3"},
		{Thumb: "s1", Origin: "a1", Sticker: true},
	}
	if cm := x.comment(); cm.Text != "好[赞]" || cm.AuthorID != "sec-a" || cm.ReplyToID != "sec-b" || !slices.Equal(cm.Pics, want) {
		t.Fatalf("comment: %+v", cm)
	}
	if err := json.Unmarshal([]byte(`{"cid":"2","text":"t","sticker":null,"image_list":null}`), &x); err != nil || x.comment().Pics != nil {
		t.Fatalf("plain comment: %v %v", err, x.comment().Pics)
	}
}

type verifyRT struct{ n *int }

func (v verifyRT) RoundTrip(*http.Request) (*http.Response, error) {
	*v.n++
	h := http.Header{"X-Vc-Bdturing-Parameters": {"eyJ0eXBlIjoidmVyaWZ5In0="}}
	return &http.Response{StatusCode: 200, Status: "200 OK", Header: h, Body: io.NopCloser(strings.NewReader(""))}, nil
}

// An answer held back for Douyin's verification is ErrVerify. Replies held
// back from the client are asked of the page, which may have passed the
// verification in a run before (#256): its answer comes without the
// verification shown, and the page is asked from then on, the client not.
// Held back in the page too, they are ErrVerify, for the app to show it.
func TestSearchHeldBack(t *testing.T) {
	c := &Client{http: &http.Client{Transport: funcRT(func(*http.Request) (*http.Response, error) {
		h := http.Header{"X-Vc-Bdturing-Parameters": {"eyJ0eXBlIjoidmVyaWZ5In0="}}
		return &http.Response{StatusCode: 200, Status: "200 OK", Header: h, Body: io.NopCloser(strings.NewReader(searchHeld))}, nil
	})}, signer: sign.New(ua)}
	c.login.Store(&login{cookie: "sessionid=s"})
	if _, err := c.Search("猫")(); !errors.Is(err, ErrVerify) {
		t.Fatalf("client held back: %v", err)
	}
	w := &fakeWeb{replies: []string{reply(searchHeld),
		reply(`{"status_code":0,"data":[{"aweme_info":{"aweme_id":"7","desc":"猫","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?7"]}}}}],"has_more":0,"cursor":10}`)}}
	c.SetWeb(w)
	if _, err := c.Search("猫")(); !errors.Is(err, ErrVerify) || len(w.scripts) != 0 {
		t.Fatalf("held back, not passed yet: %v, the page asked %d times", err, len(w.scripts))
	}
	c.KeepReplyPage() // what the app does once the page passed
	if _, err := c.Search("猫")(); !errors.Is(err, ErrVerify) {
		t.Fatalf("page held back: %v", err)
	}
	vs, err := c.Search("猫")()
	if err != nil || len(vs) != 1 || vs[0].ID != "7" {
		t.Fatalf("page passed: %v %v", vs, err)
	}
	if want, _ := json.Marshal(SearchVerifyPath("猫")); !strings.Contains(w.scripts[0], strings.Trim(string(want), `"`)) {
		t.Fatalf("page asked %q", w.scripts[0])
	}
}

// liveSearchReply is the live search's answer in the shape recorded
// 2026-12-03: each room is a JSON string in lives.rawdata; one has ended.
func liveSearchReply(rooms ...string) string {
	type entry struct {
		Type  int `json:"type"`
		Lives struct {
			Raw string `json:"rawdata"`
		} `json:"lives"`
	}
	r := struct {
		Code    int     `json:"status_code"`
		Data    []entry `json:"data"`
		HasMore int     `json:"has_more"`
		Cursor  int     `json:"cursor"`
	}{Cursor: 15}
	for _, raw := range rooms {
		e := entry{Type: 1}
		e.Lives.Raw = raw
		r.Data = append(r.Data, e)
	}
	b, _ := json.Marshal(r)
	return string(b)
}

// The live search lists the rooms on air found, which open as the live
// list's do; one that has ended is left out.
func TestSearchLive(t *testing.T) {
	var asked *http.Request
	body := liveSearchReply(
		`{"id_str":"9","status":2,"title":"巅峰赛","owner":{"nickname":"国一野猪","sec_uid":"s9","web_rid":"645585351083"},"stream_url":{"hls_pull_url":"http://pull-hls.test/9.m3u8"}}`,
		`{"id_str":"8","status":4,"title":"下播了","owner":{"nickname":"别人","web_rid":"1"},"stream_url":{"hls_pull_url":"http://pull-hls.test/8.m3u8"}}`)
	c := &Client{http: &http.Client{Transport: funcRT(func(r *http.Request) (*http.Response, error) {
		asked = r
		return &http.Response{StatusCode: 200, Status: "200 OK", Body: io.NopCloser(strings.NewReader(body))}, nil
	})}, signer: sign.New(ua)}
	c.login.Store(&login{cookie: "sessionid=s"})
	vs, err := c.SearchLive("王者荣耀")()
	if err != nil || len(vs) != 1 {
		t.Fatalf("rooms: %+v %v", vs, err)
	}
	if v := vs[0]; v.Live == nil || v.Live.WebRID != "645585351083" || v.Author != "国一野猪" || v.Desc != "巅峰赛" || !strings.HasPrefix(v.Live.HLS, "https://") {
		t.Fatalf("room %+v %+v", v, v.Live)
	}
	if q := asked.URL.Query(); asked.URL.Path != "/aweme/v1/web/live/search/" || q.Get("search_channel") != "aweme_live" || q.Get("keyword") != "王者荣耀" {
		t.Fatalf("asked %s", asked.URL)
	}
}

// generalReply is 综合's first page in the shape recorded 2026-12-08: a card
// of accounts, a video, a 合集 card of two, a 图文 post, related words.
const generalReply = `{"status_code":0,"has_more":1,"cursor":10,"extra":{"logid":"L1"},"data":[
	{"type":4,"user_list":[{"user_info":{"nickname":"庆余年官方"}}]},
	{"type":1,"aweme_info":{"aweme_id":"1","desc":"一","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?1"]}}}},
	{"type":16,"aweme_mix_info":{"mix_items":[
		{"aweme_id":"2","desc":"二","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?2"]}}},
		{"aweme_id":"3","desc":"三","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?3"]}}}]}},
	{"type":1,"aweme_info":{"aweme_id":"4","aweme_type":68,"images":[{"url_list":["https://x/p.jpg"],"width":3,"height":4}]}},
	{"type":6,"related_word_list":[{"related_word":"庆余年第二季"}]}]}`

// 综合 lists its videos, those of its 合集 cards and its 图文 posts in order,
// leaving its accounts and related words out (#358); the next page carries
// the search_id the first gave.
func TestSearchGeneral(t *testing.T) {
	var asked []*http.Request
	c := &Client{http: &http.Client{Transport: funcRT(func(r *http.Request) (*http.Response, error) {
		asked = append(asked, r)
		body := generalReply
		if len(asked) > 1 {
			body = `{"status_code":0,"has_more":0,"cursor":20,"data":[{"type":1,"aweme_info":{"aweme_id":"5","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?5"]}}}}]}`
		}
		return &http.Response{StatusCode: 200, Status: "200 OK", Body: io.NopCloser(strings.NewReader(body))}, nil
	})}, signer: sign.New(ua)}
	c.login.Store(&login{cookie: "sessionid=s"})
	next := c.SearchGeneral("庆余年")
	var ids []string
	for range 3 {
		vs, err := next()
		if err != nil {
			t.Fatal(err)
		}
		for _, v := range vs {
			ids = append(ids, v.ID)
		}
	}
	if fmt.Sprint(ids) != "[1 2 3 4 5]" || len(asked) != 2 {
		t.Fatalf("got %v in %d requests", ids, len(asked))
	}
	q, q2 := asked[0].URL.Query(), asked[1].URL.Query()
	if asked[0].URL.Path != generalSearchPath || q.Get("search_channel") != "aweme_general" || q.Get("keyword") != "庆余年" || q2.Get("offset") != "10" || q2.Get("search_id") != "L1" {
		t.Fatalf("asked %s then %s", asked[0].URL, asked[1].URL)
	}
}

// Held back on 综合's first page, SearchGeneralElseVideos falls back to 视频
// and puts 综合 on cooldown so consecutive searches go straight to 视频 without
// poking the throttled endpoint again. Held back on a later page, it seamlessly
// continues on 视频 without duplicating already-returned videos (#459).
func TestSearchGeneralElseVideos(t *testing.T) {
	video := `{"status_code":0,"has_more":0,"cursor":10,"data":[
		{"aweme_info":{"aweme_id":"1","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?1"]}}}},
		{"aweme_info":{"aweme_id":"7","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?7"]}}}}]}`
	generalHeld := true
	now := time.Date(2026, 12, 10, 12, 0, 0, 0, time.UTC)
	var paths []string
	c := &Client{
		http: &http.Client{Transport: funcRT(func(r *http.Request) (*http.Response, error) {
			paths = append(paths, r.URL.Path)
			body := video
			if r.URL.Path == generalSearchPath {
				body = generalReply
				if generalHeld || r.URL.Query().Get("offset") != "0" {
					body = searchHeld
				}
			}
			return &http.Response{StatusCode: 200, Status: "200 OK", Body: io.NopCloser(strings.NewReader(body))}, nil
		})},
		signer:        sign.New(ua),
		replyCooldown: 5 * time.Minute,
		nowFunc:       func() time.Time { return now },
	}
	c.login.Store(&login{cookie: "sessionid=s"})

	// First search: general held back -> falls back to search/item.
	vs, err := c.SearchGeneralElseVideos("猫")()
	if err != nil || len(vs) != 2 || vs[1].ID != "7" || fmt.Sprint(paths) != fmt.Sprint([]string{generalSearchPath, searchPath}) {
		t.Fatalf("held back at first: %v %v, asked %v", vs, err, paths)
	}

	// Second search during cooldown: skips general/search/single completely and goes straight to search/item.
	paths = nil
	vs, err = c.SearchGeneralElseVideos("狗")()
	if err != nil || len(vs) != 2 || fmt.Sprint(paths) != fmt.Sprint([]string{searchPath}) {
		t.Fatalf("during cooldown: %v %v, asked %v", vs, err, paths)
	}

	// After cooldown expires, general succeeds on page 1 (4 items including ID "1")
	// and hits verify on page 2 -> seamlessly falls back to search/item, deduplicating ID "1".
	now = now.Add(6 * time.Minute)
	generalHeld, paths = false, nil
	next := c.SearchGeneralElseVideos("猫")
	if vs, err := next(); err != nil || len(vs) != 4 {
		t.Fatalf("综合 page 1: %v %v", vs, err)
	}
	vs, err = next()
	if err != nil || len(vs) != 1 || vs[0].ID != "7" || fmt.Sprint(paths) != fmt.Sprint([]string{generalSearchPath, generalSearchPath, searchPath}) {
		t.Fatalf("held back on page 2: vs=%v err=%v asked=%v", vs, err, paths)
	}
}

// The live list goes on past a page of rooms already shown, as one with no
// login gets often, and ends after three such pages in a row.
func TestLiveRoomsPastRepeats(t *testing.T) {
	roomJSON := func(id string) string {
		return `{"type":1,"data":{"id_str":"` + id + `","owner":{"nickname":"n` + id + `","web_rid":"` + id + `"},"stream_url":{"hls_pull_url":"http://pull-hls.test/` + id + `.m3u8"}}}`
	}
	pages := []string{"1,2", "1,2", "3", "3", "3", "3", "4"}
	asked := 0
	c := &Client{http: &http.Client{Transport: funcRT(func(r *http.Request) (*http.Response, error) {
		var entries []string
		for _, id := range strings.Split(pages[min(asked, len(pages)-1)], ",") {
			entries = append(entries, roomJSON(id))
		}
		asked++
		body := `{"status_code":0,"data":[` + strings.Join(entries, ",") + `]}`
		return &http.Response{StatusCode: 200, Status: "200 OK", Body: io.NopCloser(strings.NewReader(body))}, nil
	})}, signer: sign.New(ua)}
	c.login.Store(&login{cookie: "ttwid=t"})
	next := c.LiveRooms()
	var got []string
	for range 4 {
		vs, err := next()
		if err != nil {
			t.Fatal(err)
		}
		for _, v := range vs {
			got = append(got, v.Author)
		}
	}
	if fmt.Sprint(got) != "[n1 n2 n3]" || asked != 6 {
		t.Fatalf("got %v after %d pages", got, asked)
	}
}

type funcRT func(*http.Request) (*http.Response, error)

func (f funcRT) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

const videoDetailReply = `{"aweme_detail":{"aweme_id":"42","video":{"play_addr":{"url_list":["https://cdn/aweme/v1/play/42"]}}}}`

func TestSignedInPersonalLists(t *testing.T) {
	const list = `{"status_code":0,"aweme_list":[{"aweme_id":"42","video":{"play_addr":{"url_list":["https://cdn/aweme/v1/play/42"]}}}]}`
	web := &fakeWeb{replies: []string{
		reply(list), reply(list), reply(strings.Replace(list, "{", `{"has_more":1,"cursor":10,`, 1)),
		reply(list), reply(`{"status_code":8}`), `{"http":403}`,
	}}
	c := &Client{configDir: t.TempDir()}
	c.login.Store(&login{signedIn: true})
	c.SetWeb(web)
	collected := c.Collected()
	for i, next := range []Pager[Video]{c.MyPosts("self"), c.Liked("self"), collected, collected} {
		rows, err := next()
		if err != nil || len(rows) != 1 {
			t.Fatalf("page %d: %d rows, %v", i, len(rows), err)
		}
	}
	for i, fragment := range []string{"/aweme/post/", "/aweme/favorite/", "/aweme/listcollection/", "cursor=10"} {
		if !strings.Contains(web.scripts[i], fragment) {
			t.Fatalf("page %d missing %s", i, fragment)
		}
	}
	if _, err := c.Liked("self")(); !errors.Is(err, ErrNeedLogin) {
		t.Fatalf("expired login: %v", err)
	}
	if _, err := c.Collected()(); err == nil || errors.Is(err, ErrVerify) || !strings.Contains(err.Error(), "403") {
		t.Fatalf("denied: %v", err)
	}
}

func TestVideoUsesVerifiedPage(t *testing.T) {
	n := 0
	c := &Client{http: &http.Client{Transport: verifyRT{&n}}, signer: sign.New(ua), configDir: t.TempDir()}
	c.login.Store(&login{cookie: "sessionid=test"})
	web := &fakeWeb{replies: []string{reply(videoDetailReply), `{"http":403}`}}
	c.SetWeb(web)
	if _, err := c.Video("42"); !errors.Is(err, ErrVerify) || len(web.scripts) != 0 {
		t.Fatalf("unverified page: %v, calls=%d", err, len(web.scripts))
	}
	c.KeepReplyPage()
	if v, err := c.Video("42"); err != nil || v.ID != "42" || len(web.scripts) != 1 {
		t.Fatalf("verified page: %v, calls=%d", err, len(web.scripts))
	}
	_, err := c.Video("42")
	if denied, ok := errors.AsType[*VideoForbiddenError](err); !ok || !denied.SignedIn {
		t.Fatalf("page refused: %v", err)
	}
}

func TestGuestVerificationPreservesDevice(t *testing.T) {
	n := 0
	c := &Client{http: &http.Client{Transport: verifyRT{&n}}, signer: sign.New(ua), configDir: t.TempDir()}
	c.login.Store(&login{cookie: "ttwid=guest"})
	_, err := c.Video("42")
	var challenge *VerifyError
	if !errors.As(err, &challenge) || !strings.Contains(challenge.URL, "aweme_id=42") || n != 1 || c.cookies().cookie != "ttwid=guest" {
		t.Fatalf("challenge not forwarded intact: calls=%d error=%v", n, err)
	}
}
func TestCheckLogin(t *testing.T) {
	var gotQuery, gotCookie, gotUIFID string
	var body string
	var status int
	var verifyHeader string
	c := &Client{
		http: &http.Client{Transport: funcRT(func(r *http.Request) (*http.Response, error) {
			gotQuery = r.URL.RawQuery
			gotCookie = r.Header.Get("Cookie")
			gotUIFID = r.Header.Get("uifid")
			h := http.Header{}
			if verifyHeader != "" {
				h.Set("X-Vc-Bdturing-Parameters", verifyHeader)
			}
			return &http.Response{StatusCode: status, Status: fmt.Sprintf("%d", status), Header: h, Body: io.NopCloser(strings.NewReader(body))}, nil
		})},
		signer: sign.New(ua),
	}
	cs := []Cookie{
		{Name: "sessionid", Value: "s1"},
		{Name: "UIFID", Value: "u1"},
		{Name: "msToken", Value: "real_ms_token_123"},
		{Name: "s_v_web_id", Value: "verify_real_fp"},
	}

	status, body, verifyHeader = 200, `{"status_code":0,"user":{"sec_uid":"MS4wLjAB"}}`, ""
	ok, err := c.CheckLogin(cs)
	if err != nil || !ok {
		t.Fatalf("valid login: ok=%v err=%v", ok, err)
	}
	if !strings.Contains(gotQuery, "msToken=real_ms_token_123") || !strings.Contains(gotQuery, "verifyFp=verify_real_fp") {
		t.Fatalf("expected cookie tokens in query, got %q", gotQuery)
	}
	if gotUIFID != "u1" || !strings.Contains(gotCookie, "sessionid=s1") {
		t.Fatalf("headers: uifid=%q cookie=%q", gotUIFID, gotCookie)
	}
	if c.cookies().cookie != "" {
		t.Fatalf("CheckLogin mutated client cookies: %q", c.cookies().cookie)
	}

	for _, loggedOut := range []string{`{"status_code":8}`, `{"status_code":0,"user":null}`, `{"status_code":0,"user":{"sec_uid":""}}`} {
		body = loggedOut
		ok, err = c.CheckLogin(cs)
		if err != nil || ok {
			t.Fatalf("logged out %s: ok=%v err=%v", loggedOut, ok, err)
		}
	}

	status, body, verifyHeader = 200, "", "eyJ0eXBlIjoidmVyaWZ5In0="
	if ok, err := c.CheckLogin(cs); err == nil || ok {
		t.Fatalf("verify challenge: ok=%v err=%v", ok, err)
	}
	status, body, verifyHeader = 500, "err", ""
	if ok, err := c.CheckLogin(cs); err == nil || ok {
		t.Fatalf("server error: ok=%v err=%v", ok, err)
	}
}

func TestPageReadFailureWithoutChallenge(t *testing.T) {
	for _, body := range []string{`{"timeout":true}`, `{"http":200,"text":""}`, `{"http":403}`} {
		c := &Client{signer: sign.New(ua)}
		c.SetWeb(&fakeWeb{replies: []string{body}})
		_, err := c.pageGet("/aweme/v1/web/comment/list/", "")
		if err == nil || errors.Is(err, ErrVerify) {
			t.Fatalf("unexpected verification or success for %s: %v", body, err)
		}
	}
}

func TestPageGetCaptchaFlagReturnsVerify(t *testing.T) {
	c := &Client{signer: sign.New(ua)}
	w := &fakeWeb{replies: []string{`{"http":200,"text":"","verify":true}`}}
	c.SetWeb(w)
	if _, err := c.pageGet("/aweme/v1/web/comment/list/reply/", "item_id=1"); !errors.Is(err, ErrVerify) {
		t.Fatalf("pageGet with verify flag: got %v, want ErrVerify", err)
	}
	if len(w.scripts) != 1 || !strings.Contains(w.scripts[0], "captcha_container") {
		t.Fatalf("expected passive captcha observer in pageGet script, got %q", w.scripts)
	}
}

func TestCommentsFallsBackToPageOnVerifyOrEmpty(t *testing.T) {
	c := &Client{
		http: &http.Client{Transport: funcRT(func(r *http.Request) (*http.Response, error) {
			return &http.Response{StatusCode: 200, Status: "200 OK", Header: http.Header{}, Body: io.NopCloser(strings.NewReader(""))}, nil
		})},
		signer: sign.New(ua),
	}
	c.login.Store(&login{cookie: "sessionid=s"})
	w := &fakeWeb{
		replies: []string{reply(`{"status_code":0,"comments":[{"cid":"c1","text":"页面评论"}],"cursor":1,"has_more":0}`)},
	}
	c.SetWeb(w)

	cs, err := c.Comments("v1")()
	if err != nil || len(cs) != 1 || cs[0].Text != "页面评论" || len(w.scripts) != 1 {
		t.Fatalf("comments fallback: cs=%+v err=%v scripts=%d", cs, err, len(w.scripts))
	}
}

// fakeDouyin answers every request with reply(r) and records the requests.
func fakeDouyin(reply func(*http.Request) string) (*Client, *[]*http.Request) {
	var reqs []*http.Request
	c := &Client{
		http: &http.Client{Transport: funcRT(func(r *http.Request) (*http.Response, error) {
			reqs = append(reqs, r)
			return &http.Response{StatusCode: 200, Status: "200 OK", Header: http.Header{}, Body: io.NopCloser(strings.NewReader(reply(r)))}, nil
		})},
		signer: sign.New(ua),
	}
	return c, &reqs
}

func TestVideosCommentSearchPrompt(t *testing.T) {
	const play = `"video":{"play_addr":{"url_list":["https://example.org/aweme/v1/play?id=a"]}}`
	for _, tc := range []struct {
		name, suggest string
		want          SearchPrompt
	}{
		{"absent", ``, SearchPrompt{}},
		{"comment_top_rec wins over an earlier feed_bottom_rec", `,"suggest_words":{"suggest_words":[
			{"hint_text":"相关搜索","scene":"feed_bottom_rec","words":[{"word":"底部词"}]},
			{"hint_text":" 大家都在搜： ","scene":"comment_top_rec","words":[{"word":"  "},{"word":" 荒野独居生存技巧 ","word_id":"1"}]}]}`,
			SearchPrompt{"大家都在搜", "荒野独居生存技巧"}},
		{"ascii colon and empty hint", `,"suggest_words":{"suggest_words":[{"hint_text":"","scene":"comment_top_rec","words":[{"word":"词"}]}]}`,
			SearchPrompt{"大家都在搜", "词"}},
		{"labelled 大家都在搜 in another scene", `,"suggest_words":{"suggest_words":[
			{"hint_text":"","scene":"detail_inbox_rex","words":[{"word":"收件箱词"}]},
			{"hint_text":"大家都在搜:","scene":"other","words":[{"word":"标注词"}]}]}`,
			SearchPrompt{"大家都在搜", "标注词"}},
		{"only 相关搜索", `,"suggest_words":{"suggest_words":[{"hint_text":"相关搜索","scene":"feed_bottom_rec","words":[{"word":"底部词"}]}]}`,
			SearchPrompt{}},
		{"comment_top_rec with no word", `,"suggest_words":{"suggest_words":[{"hint_text":"大家都在搜：","scene":"comment_top_rec","words":[]}]}`,
			SearchPrompt{}},
	} {
		var list awemeList
		if err := json.Unmarshal([]byte(`{"aweme_list":[{"aweme_id":"v",`+play+tc.suggest+`}]}`), &list); err != nil {
			t.Fatalf("%s: %v", tc.name, err)
		}
		if vs := videos(list.List); len(vs) != 1 || vs[0].CommentSearch != tc.want {
			t.Errorf("%s: got %+v, want %+v", tc.name, vs, tc.want)
		}
	}
}

func TestVideosPublicVisibility(t *testing.T) {
	for status, want := range map[string]bool{
		`{"private_status":0}`: true, `{"private_status":1}`: false,
		`{"private_status":2}`: false, `{"private_status":0,"part_see":1}`: false, `{}`: false,
	} {
		var list awemeList
		raw := fmt.Sprintf(`{"aweme_list":[{"aweme_id":"v","status":%s,"video":{"play_addr":{"url_list":["https://example.org/aweme/v1/play?id=v"]}}}]}`, status)
		if err := json.Unmarshal([]byte(raw), &list); err != nil {
			t.Fatal(err)
		}
		if vs := videos(list.List); len(vs) != 1 || vs[0].Public != want {
			t.Errorf("visibility %s, want public=%v", status, want)
		}
	}
}

func TestVideosRecommendationStatus(t *testing.T) {
	const play = `"video":{"play_addr":{"url_list":["https://example.org/aweme/v1/play?id=a"]}}`
	for _, status := range []int{0, 1, 2} {
		var list awemeList
		raw := fmt.Sprintf(`{"aweme_list":[{"aweme_id":"v","user_recommend_status":%d,%s}]}`, status, play)
		if err := json.Unmarshal([]byte(raw), &list); err != nil {
			t.Fatal(err)
		}
		if vs := videos(list.List); len(vs) != 1 || vs[0].Recommended != (status == 2) {
			t.Errorf("user_recommend_status %d decoded to %+v", status, vs)
		}
	}
}

func TestVideosLoudness(t *testing.T) {
	const play = `"play_addr":{"url_list":["https://example.org/aweme/v1/play?id=a"]}`
	for _, tc := range []struct {
		name, meta string // meta is the JSON in video.meta's string
		want       media.LoudnessMeta
	}{
		{"as the feed sends it: volume_info's Integrated wins", "", media.LoudnessMeta{Valid: true, LUFS: -23.152, Peak: 0.49545}},
		{"numbers in strings", `{"loudness":"-11.7","peak":"0.81283"}`, media.LoudnessMeta{Valid: true, LUFS: -11.7, Peak: 0.81283}},
		{"bare numbers", `{"loudness":-7.5,"peak":1}`, media.LoudnessMeta{Valid: true, LUFS: -7.5, Peak: 1}},
		{"volume_info as an object", `{"loudness":"-9","volume_info":{"Loudness":-9.9,"Peak":0.5}}`, media.LoudnessMeta{Valid: true, LUFS: -9.9, Peak: 0.5}},
		{"volume_info without Metrics", `{"loudness":"-9","peak":"1","volume_info":"{\"Loudness\":-9.9}"}`, media.LoudnessMeta{Valid: true, LUFS: -9.9, Peak: 1}},
		{"broken volume_info keeps the top level", `{"loudness":"-9","peak":"1","volume_info":"{\"Loudness\":"}`, media.LoudnessMeta{Valid: true, LUFS: -9, Peak: 1}},
		{"peak alone is no loudness", `{"peak":"1","format":"dash"}`, media.LoudnessMeta{}},
		{"loudness empty", `{"loudness":"","peak":"1"}`, media.LoudnessMeta{}},
		{"out of range", `{"loudness":"-75","peak":"1"}`, media.LoudnessMeta{}},
		{"malformed", `{"loudness":"-9",`, media.LoudnessMeta{}},
		{"no meta", "-", media.LoudnessMeta{}},
	} {
		meta := feedMeta
		switch tc.meta {
		case "":
		case "-":
			meta = `""`
		default:
			b, _ := json.Marshal(tc.meta)
			meta = string(b)
		}
		var list awemeList
		if err := json.Unmarshal([]byte(`{"aweme_list":[{"aweme_id":"v","video":{"meta":`+meta+`,`+play+`}}]}`), &list); err != nil {
			t.Fatalf("%s: %v", tc.name, err)
		}
		if vs := videos(list.List); len(vs) != 1 || vs[0].Loudness != tc.want {
			t.Errorf("%s: got %+v, want %+v", tc.name, vs, tc.want)
		}
	}
}

// The suggest_words endpoint answers with no status_code.
func TestCommentSearchPrompt(t *testing.T) {
	body := `{"StabilityStatistics":{"1":"1"},"data":[{"source":"inbox","type":"inbox","words":[{"word":" "},{"word":"《奇遇》全集解说","id":"1"}]}]}`
	c, reqs := fakeDouyin(func(*http.Request) string { return body })
	p, err := c.CommentSearchPrompt("7708362520989355299")
	if err != nil || p != (SearchPrompt{"大家都在搜", "《奇遇》全集解说"}) {
		t.Fatalf("prompt %+v, %v", p, err)
	}
	q := (*reqs)[0].URL.Query()
	if (*reqs)[0].URL.Path != "/aweme/v1/web/api/suggest_words/" || q.Get("from_group_id") != "7708362520989355299" || q.Get("business_id") != "30068" {
		t.Fatalf("request %s", (*reqs)[0].URL)
	}
	body = `{"StabilityStatistics":{"1":"1"},"data":[]}`
	if p, err := c.CommentSearchPrompt("v"); err != nil || p != (SearchPrompt{}) {
		t.Fatalf("empty: %+v, %v", p, err)
	}
}

// Self reads the signed-in account the way Profile reads another's, so the
// top bar's card has its 作品 and 收藏 counts, 抖音号 and IP属地.
func TestSelf(t *testing.T) {
	body := `{"status_code":0,"user":{"sec_uid":"MS4wLjAB","nickname":"我","signature":"签名","uid":"42","unique_id":"me_1","following_count":3,"follower_count":12,"total_favorited":45,"aweme_count":7,"favoriting_count":19,"ip_location":"IP属地：上海"}}`
	c, reqs := fakeDouyin(func(*http.Request) string { return body })
	u, err := c.Self()
	if err != nil {
		t.Fatal(err)
	}
	want := User{ID: "MS4wLjAB", Name: "我", Signature: "签名", UID: "42", Handle: "me_1", Place: "上海",
		Following: 3, Followers: 12, Liked: 45, Works: 7, Saves: 19}
	if u != want || (*reqs)[0].URL.Path != "/aweme/v1/web/user/profile/self/" {
		t.Fatalf("Self = %+v from %s", u, (*reqs)[0].URL)
	}
	body = `{"status_code":0,"user":{}}`
	if _, err := c.Self(); !errors.Is(err, ErrNeedLogin) {
		t.Fatalf("no account: %v", err)
	}
	body = `{"status_code":8}`
	if _, err := c.Self(); !errors.Is(err, ErrNeedLogin) {
		t.Fatalf("expired account: %v", err)
	}
	body = `{"status_code":123}`
	if _, err := c.Self(); err == nil || errors.Is(err, ErrNeedLogin) {
		t.Fatalf("unrelated failure classified as expired: %v", err)
	}
}

func TestCollectedMixes(t *testing.T) {
	c, _ := fakeDouyin(func(r *http.Request) string {
		q := r.URL.Query()
		if r.Method != "GET" || r.URL.Path != "/aweme/v1/web/mix/listcollection/" || q.Get("count") != "20" {
			t.Fatal("unexpected mix request")
		}
		switch q.Get("cursor") {
		case "0":
			return `{"cursor":76,"has_more":1,"mix_infos":[{}, {"mix_id":"42","mix_name":"短剧","cover_url":{"url_list":["cover"]},"author":{"nickname":"作者","sec_uid":"sec"},"statis":{"updated_to_episode":7,"total_episode":10}}]}`
		case "76":
			return `{"cursor":76,"has_more":true,"mix_infos":[{"mix_id":43,"total_episode":8}]}`
		default:
			t.Fatal("wrong cursor")
			return ""
		}
	})
	next := c.CollectedMixes()
	first, err := next()
	want := CollectedMix{Mix: Mix{ID: "42", Name: "短剧", Updated: 7}, Cover: "cover", Author: "作者", AuthorID: "sec", Total: 10}
	if err != nil || len(first) != 1 || first[0] != want {
		t.Fatalf("first: %+v %v", first, err)
	}
	second, err := next()
	if err != nil || len(second) != 1 || second[0].ID != "43" || second[0].Total != 8 {
		t.Fatalf("second: %+v %v", second, err)
	}
	if more, err := next(); err != nil || len(more) > 0 {
		t.Fatalf("end: %+v %v", more, err)
	}
}

func TestMixVideosFrom(t *testing.T) {
	c, reqs := fakeDouyin(func(r *http.Request) string {
		cur := r.URL.Query().Get("cursor")
		return fmt.Sprintf(`{"status_code":0,"cursor":20,"has_more":0,"aweme_list":[{"aweme_id":"ep-at-%s","video":{"play_addr":{"url_list":["https://example.org/aweme/v1/play?id=a"]}}}]}`, cur)
	})
	for _, tc := range []struct {
		p    Pager[Video]
		want string
	}{
		{c.MixVideos("m"), "ep-at-0"},
		{c.MixVideosFrom("m", 2), "ep-at-2"},
		{c.MixVideosFrom("m", -3), "ep-at-0"},
	} {
		vs, err := tc.p()
		if err != nil || len(vs) != 1 || vs[0].ID != tc.want {
			t.Fatalf("want %s, got %+v, %v", tc.want, vs, err)
		}
	}
	if q := (*reqs)[1].URL.Query(); q.Get("mix_id") != "m" || q.Get("cursor") != "2" {
		t.Fatalf("request %s", (*reqs)[1].URL)
	}
}

// feedMeta is a video.meta as the feed sent it, JSON in a string.
const feedMeta = `"{\"bright_ratio_mean\":\"0.0139\",\"brightness_mean\":\"70.1773\",\"diff_overexposure_ratio\":\"0.0006\",\"enable_manual_ladder\":\"1\",\"format\":\"dash\",\"gear_vqm\":\"{\\\"1080p_720p\\\":0,\\\"720p_540p\\\":2}\",\"hrids\":\"260309002\",\"is_cdn_peak\":\"false\",\"is_spatial_video\":\"0\",\"isad\":\"0\",\"loudness\":\"-23.2\",\"net_info\":\"{\\\"dns_list\\\":{},\\\"c_isp\\\":3}\",\"overexposure_ratio_mean\":\"0.0018\",\"peak\":\"0.49545\",\"qprf\":\"1.000\",\"r_1\":\"8.477e+00\",\"r_10\":\"9.389e-03\",\"r_11\":\"8.790e-02\",\"r_2\":\"9.490e-02\",\"r_3\":\"2.362e-05\",\"r_4\":\"7.799e-02\",\"r_6\":\"4.200e-04\",\"r_7\":\"1.320e-02\",\"r_8\":\"5.504e-04\",\"r_9\":\"1.899e-03\",\"sdgs\":\"[\\\"1080_1_1\\\",\\\"720_1_1\\\",\\\"720_2_1\\\",\\\"720_3_1\\\",\\\"540_2_1\\\"]\",\"sr_potential\":\"{\\\"v1.0\\\":{\\\"score\\\":57.75}}\",\"sr_score\":\"1.000\",\"std_brightness\":\"4.8469\",\"strategy_tokens\":\"[\\\"online\\\",\\\"model01_0919\\\",\\\"model02_0919\\\",\\\"remove_vqe4lite\\\"]\",\"title_info\":\"{\\\"avg_br_pc\\\":62,\\\"bottom_res_add\\\":[0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],\\\"bullet_zone\\\":0,\\\"mean_br_l\\\":[0,0,0,0,0,0],\\\"pc60_br_l\\\":[0,0,0,0,0,0],\\\"progress_bar\\\":[0,0,0],\\\"ratio_br_l\\\":[0,0,0,0,0,0],\\\"ratio_br_l_thre220\\\":[0,0,0,0,0,0],\\\"ratio_edge_l\\\":[0,0,0,0,0,0],\\\"std_br_l\\\":[0,0,0,0,0,0],\\\"top_res_add\\\":[0,0,0,0,0,0,0],\\\"version\\\":\\\"v1.0\\\"}\",\"video_meta\":\"{\\\"enable_ssl\\\":false,\\\"enable_adaptive\\\":true,\\\"volume\\\":{\\\"loudness\\\":-23.2,\\\"peak\\\":0.49545,\\\"maximum_momentary_loudness\\\":0,\\\"maximum_short_term_loudness\\\":0,\\\"loudness_range_start\\\":0,\\\"loudness_range_end\\\":0,\\\"loudness_range\\\":0,\\\"version\\\":0}}\",\"volume_info\":\"{\\\"Loudness\\\":-23.2,\\\"LoudnessRangeStart\\\":-27,\\\"Version\\\":2,\\\"LoudnessRange\\\":4.7,\\\"LoudnessRangeEnd\\\":-22.4,\\\"MaximumMomentaryLoudness\\\":-14.6,\\\"MaximumShortTermLoudness\\\":-20.2,\\\"Metrics\\\":{\\\"Version\\\":\\\"1.4.2\\\",\\\"Loudness\\\":{\\\"Integrated\\\":-23.152},\\\"Phase\\\":{\\\"RMSDownmixDiff\\\":-0.019},\\\"RMSStats\\\":{\\\"RTotal\\\":-26.637,\\\"LRDiff\\\":-0.017,\\\"LTotal\\\":-26.654,\\\"Peak\\\":-6.081}},\\\"Peak\\\":0.49545}\",\"vqs_origin\":\"65.58\"}"`

// feedJSON is a page of n videos shaped like /aweme/v1/web/tab/feed/'s,
// with suggest_words and video.meta as Douyin sends them when asked.
func feedJSON(n int, withSuggest, withMeta bool) []byte {
	const info = `"info":"{\"End\":0,\"Start\":0,\"ecpm_boost_tag\":false,\"log_pb\":\"{\\\"reason\\\":\\\"gq_impr_click_aweme_feedbar_rankv1:15\\\"}\",\"qrec_for_search\":\"{}\"}"`
	var items []string
	for i := range n {
		meta := ""
		if withMeta {
			meta = `"meta":` + feedMeta + `,`
		}
		suggest := ""
		if withSuggest {
			suggest = `,"suggest_words":{"suggest_words":[{"hint_text":"大家都在搜：","icon_url":"","scene":"comment_top_rec","words":[{` + info + `,"word":"小聖云南美猴王","word_id":"7663385276849362203"},{` + info + `,"word":"第二个词","word_id":"2"}]},{"hint_text":"","scene":"detail_inbox_rex","words":[{` + info + `,"word":"收件箱","word_id":"3"}]},{"hint_text":"相关搜索","scene":"feed_bottom_rec","words":[{` + info + `,"word":"底部","word_id":"4"}]}]}`
		}
		items = append(items, fmt.Sprintf(`{"aweme_id":"77026852015366996%02d","desc":"视频 %d","create_time":1764000000,"author":{"nickname":"作者","uid":"1","sec_uid":"MS4wLjAB","avatar_thumb":{"url_list":["https://p3.douyinpic.com/a.jpeg"]}},"video":{"duration":15000,%s"cover":{"url_list":["https://p3.douyinpic.com/c.jpeg"]},"play_addr":{"width":1080,"height":1920,"data_size":3000000,"url_list":["https://www.douyin.com/aweme/v1/play/?video_id=v0a&ratio=1080p"]},"bit_rate":[{"gear_name":"normal_1080_0","is_h265":0,"format":"mp4","play_addr":{"width":1080,"height":1920,"data_size":3000000,"url_list":["https://www.douyin.com/aweme/v1/play/?video_id=v0b&ratio=1080p"]}},{"gear_name":"normal_720_0","is_h265":0,"format":"mp4","play_addr":{"width":720,"height":1280,"data_size":2000000,"url_list":["https://www.douyin.com/aweme/v1/play/?video_id=v0c&ratio=720p"]}}]},"statistics":{"digg_count":10,"comment_count":2,"collect_count":1,"share_count":0}%s}`, i, i, meta, suggest))
	}
	return []byte(`{"status_code":0,"aweme_list":[` + strings.Join(items, ",") + `]}`)
}

// #760: a video's 共创 come from cooperation_info as the feed gave them on
// 2026-12-15, each once with their role, the author and accountless ones
// left out; a video without any has none.
func TestVideosCoCreators(t *testing.T) {
	const play = `"video":{"duration":15000,"play_addr":{"width":1080,"height":1920,"url_list":["https://www.douyin.com/aweme/v1/play/?video_id=v"]}}`
	body := `{"status_code":0,"aweme_list":[
		{"aweme_id":"1","author":{"nickname":"主作者","sec_uid":"sec-author"},` + play + `,"cooperation_info":{"co_creators":[
			{"avatar_thumb":{"url_list":["https://p3.douyinpic.com/a.jpeg"]},"follow_status":1,"index":0,"invite_status":1,"nickname":"出镜者","role_id":13,"role_title":"出镜","sec_uid":"sec-a","uid":"11"},
			{"nickname":"主作者","role_title":"策划","sec_uid":"sec-author","uid":"10"},
			{"nickname":"后期者","role_title":" 后期 ","sec_uid":"sec-b","uid":"12"},
			{"nickname":"出镜者","role_title":"出镜","sec_uid":"sec-a","uid":"11"},
			{"nickname":"无账号","role_title":"出镜"}
		],"extra":"{\"is_cooperation\":1}","tag":""}},
		{"aweme_id":"2","author":{"nickname":"独立作者","sec_uid":"sec-solo"},` + play + `}
	]}`
	var r awemeList
	if err := json.Unmarshal([]byte(body), &r); err != nil {
		t.Fatal(err)
	}
	vs := videos(r.List)
	if len(vs) != 2 {
		t.Fatalf("videos: %+v", vs)
	}
	cs := vs[0].CoCreators
	if len(cs) != 2 || cs[0].ID != "sec-a" || cs[0].Name != "出镜者" || cs[0].Role != "出镜" || cs[0].UID != "11" ||
		cs[0].Avatar != "https://p3.douyinpic.com/a.jpeg" || cs[0].FollowStatus != 1 || cs[1].ID != "sec-b" || cs[1].Role != "后期" {
		t.Fatalf("co-creators: %+v", cs)
	}
	if vs[1].CoCreators != nil {
		t.Fatalf("a solo video has co-creators: %+v", vs[1].CoCreators)
	}
}

// Feed's work after the reply arrives: decoding a 20-video page and videos().
func BenchmarkParseFeed(b *testing.B) {
	for _, tc := range []struct{ suggest, meta bool }{{false, false}, {true, false}, {true, true}} {
		body := feedJSON(20, tc.suggest, tc.meta)
		b.Run(fmt.Sprintf("suggest_words=%v/meta=%v", tc.suggest, tc.meta), func(b *testing.B) {
			b.SetBytes(int64(len(body)))
			b.ReportAllocs()
			for b.Loop() {
				var r awemeList
				if err := json.Unmarshal(body, &r); err != nil {
					b.Fatal(err)
				}
				if vs := videos(r.List); len(vs) != 20 || (tc.suggest && vs[19].CommentSearch.Word == "") || vs[19].Loudness.Valid != tc.meta {
					b.Fatalf("parsed %d videos", len(vs))
				}
			}
		})
	}
}

// Followers goes by the min_time each page answers, past a first page that
// comes back empty with more to come, as Douyin's did on 2026-12-02, and
// stops when there is no more or the cursor stops moving.
func TestFollowers(t *testing.T) {
	pages := []string{
		`{"status_code":0,"followers":[],"has_more":true,"min_time":1796202000,"max_time":1796202000}`,
		`{"status_code":0,"followers":[{"sec_uid":"MS4w_a","nickname":"甲","signature":"签名","unique_id":"a_1","follow_status":0,"avatar_thumb":{"url_list":["https://p3/a.jpg"]}},{"sec_uid":"MS4w_b","nickname":"乙","short_id":"9","follow_status":1}],"has_more":true,"min_time":1761052763}`,
		`{"status_code":0,"followers":[{"sec_uid":"MS4w_c","nickname":"丙"}],"has_more":true,"min_time":1761052763}`,
	}
	c, reqs := fakeDouyin(func(*http.Request) string { p := pages[0]; pages = pages[1:]; return p })
	next := c.Followers("MS4w_me")
	var got []User
	for {
		us, err := next()
		if err != nil {
			t.Fatal(err)
		}
		if len(us) == 0 {
			break
		}
		got = append(got, us...)
	}
	want := []User{
		{ID: "MS4w_a", Name: "甲", Signature: "签名", Handle: "a_1", Avatar: "https://p3/a.jpg"},
		{ID: "MS4w_b", Name: "乙", Handle: "9", FollowStatus: 1},
		{ID: "MS4w_c", Name: "丙"},
	}
	if fmt.Sprint(got) != fmt.Sprint(want) {
		t.Fatalf("Followers = %+v", got)
	}
	var cursors []string
	for _, r := range *reqs {
		q := r.URL.Query()
		if r.URL.Path != "/aweme/v1/web/user/follower/list/" || q.Get("sec_user_id") != "MS4w_me" {
			t.Fatalf("asked %s", r.URL)
		}
		cursors = append(cursors, q.Get("max_time")+"/"+q.Get("source_type"))
	}
	if fmt.Sprint(cursors) != "[0/2 1796202000/1 1761052763/1]" {
		t.Fatalf("cursors = %v", cursors)
	}
}

// #227: NewestFirst gives what comes out of order within its hold newest
// first, page by page, and all of it, each once.
func TestNewestFirst(t *testing.T) {
	day := time.Date(2026, 12, 1, 0, 0, 0, 0, time.UTC)
	v := func(n int) Video { return Video{ID: fmt.Sprint(n), Created: day.AddDate(0, 0, n)} }
	pages := [][]Video{{v(9), v(7), v(8)}, {v(5), v(6), v(4)}, {v(2), v(3)}, {v(1)}}
	next := NewestFirst(func() ([]Video, error) {
		if len(pages) == 0 {
			return nil, nil
		}
		vs := pages[0]
		pages = pages[1:]
		return vs, nil
	}, 3)
	var got []string
	for {
		vs, err := next()
		if err != nil {
			t.Fatal(err)
		}
		if len(vs) == 0 {
			break
		}
		for _, x := range vs {
			got = append(got, x.ID)
		}
	}
	if s := fmt.Sprint(got); s != "[9 8 7 6 5 4 3 2 1]" {
		t.Fatalf("gave %s", s)
	}
}

// #459: SearchGeneral extracts videos from aweme_list and sub_card_list cards
// and stops sending page-1-only flags on subsequent pages; SearchGeneralElseVideos
// tops up from search/item when general ends early with few videos; SearchLive
// bounds consecutive empty pages; SearchUsers maps verify_check and need_login.
func TestSearchRobustnessAndTopUp(t *testing.T) {
	t.Run("sub_card_list and aweme_list extracted and pagination flags updated", func(t *testing.T) {
		c, reqs := fakeDouyin(func(r *http.Request) string {
			if r.URL.Query().Get("offset") == "0" {
				return `{"status_code":0,"has_more":1,"cursor":10,"extra":{"logid":"L9"},"data":[
					{"aweme_info":{"aweme_id":"a1","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?1"]}}}},
					{"aweme_list":[{"aweme_id":"a2","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?2"]}}}]},
					{"sub_card_list":[{"card_info":{"aweme_info":{"aweme_id":"a3","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?3"]}}}}}]}
				]}`
			}
			return `{"status_code":0,"has_more":0,"cursor":20,"data":[{"aweme_info":{"aweme_id":"a4","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?4"]}}}}]}`
		})
		c.login.Store(&login{cookie: "sessionid=s"})
		next := c.SearchGeneral("测试")
		p1, err := next()
		if err != nil || len(p1) != 3 {
			t.Fatalf("p1 = %v, %v", p1, err)
		}
		p2, err := next()
		if err != nil || len(p2) != 1 || p2[0].ID != "a4" {
			t.Fatalf("p2 = %v, %v", p2, err)
		}
		q1, q2 := (*reqs)[0].URL.Query(), (*reqs)[1].URL.Query()
		if q1.Get("enable_history") != "1" || q1.Get("need_filter_settings") != "1" {
			t.Fatalf("page 1 flags: %s", (*reqs)[0].URL)
		}
		if q2.Get("enable_history") != "0" || q2.Get("need_filter_settings") != "0" {
			t.Fatalf("page 2 flags: %s", (*reqs)[1].URL)
		}
	})

	t.Run("thin general result tops up from search/item without duplicates", func(t *testing.T) {
		c, reqs := fakeDouyin(func(r *http.Request) string {
			if r.URL.Path == generalSearchPath {
				return `{"status_code":0,"has_more":0,"cursor":10,"data":[
					{"aweme_info":{"aweme_id":"v1","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?1"]}}}},
					{"aweme_info":{"aweme_id":"v2","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?2"]}}}}
				]}`
			}
			return `{"status_code":0,"has_more":0,"cursor":10,"data":[
				{"aweme_info":{"aweme_id":"v2","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?2"]}}}},
				{"aweme_info":{"aweme_id":"v3","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?3"]}}}},
				{"aweme_info":{"aweme_id":"v4","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?4"]}}}}
			]}`
		})
		c.login.Store(&login{cookie: "sessionid=s"})
		next := c.SearchGeneralElseVideos("稀缺词")
		p1, err := next()
		if err != nil || len(p1) != 2 {
			t.Fatalf("p1 = %v, %v", p1, err)
		}
		p2, err := next()
		if err != nil || len(p2) != 2 || p2[0].ID != "v3" || p2[1].ID != "v4" {
			t.Fatalf("p2 top-up = %v, %v", p2, err)
		}
		if len(*reqs) != 2 || (*reqs)[0].URL.Path != generalSearchPath || (*reqs)[1].URL.Path != searchPath {
			t.Fatalf("unexpected request sequence: %d", len(*reqs))
		}
	})

	t.Run("duplicate general page followed by verify still falls back and starts cooldown", func(t *testing.T) {
		now := time.Date(2026, 12, 10, 12, 0, 0, 0, time.UTC)
		c, reqs := fakeDouyin(func(r *http.Request) string {
			if r.URL.Path == generalSearchPath {
				switch r.URL.Query().Get("offset") {
				case "0":
					return `{"status_code":0,"has_more":1,"cursor":10,"data":[
						{"aweme_info":{"aweme_id":"v1","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?1"]}}}}
					]}`
				case "10":
					return `{"status_code":0,"has_more":1,"cursor":20,"data":[
						{"aweme_info":{"aweme_id":"v1","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?1"]}}}}
					]}`
				default:
					return searchHeld
				}
			}
			return `{"status_code":0,"has_more":0,"cursor":10,"data":[
				{"aweme_info":{"aweme_id":"v1","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?1"]}}}},
				{"aweme_info":{"aweme_id":"v2","video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?2"]}}}}
			]}`
		})
		c.configDir = t.TempDir()
		c.replyCooldown = 5 * time.Minute
		c.nowFunc = func() time.Time { return now }
		c.login.Store(&login{cookie: "sessionid=s"})

		next := c.SearchGeneralElseVideos("猫")
		p1, err := next()
		if err != nil || len(p1) != 1 || p1[0].ID != "v1" {
			t.Fatalf("p1 = %v, %v", p1, err)
		}
		p2, err := next()
		if err != nil || len(p2) != 1 || p2[0].ID != "v2" {
			t.Fatalf("p2 fallback after duplicate page = %v, %v", p2, err)
		}
		if !c.generalBlocked() {
			t.Fatal("expected general endpoint to enter cooldown after verify_check")
		}
		// Saving new cookies clears cooldown so a newly logged-in account can use general search again.
		if err := c.SaveCookies([]Cookie{{Name: "sessionid", Value: "new-s"}}); err != nil {
			t.Fatal(err)
		}
		if c.generalBlocked() {
			t.Fatal("SaveCookies should clear general verify cooldown")
		}
		if len(*reqs) != 4 || (*reqs)[3].URL.Path != searchPath {
			t.Fatalf("unexpected request count/path: %d", len(*reqs))
		}
	})

	t.Run("SearchLive stops after bounded empty pages", func(t *testing.T) {
		calls := 0
		c, _ := fakeDouyin(func(r *http.Request) string {
			calls++
			// Ended room every page with has_more=1 would loop forever without an empty-page bound.
			return fmt.Sprintf(`{"status_code":0,"has_more":1,"cursor":%d,"data":[{"type":1,"lives":{"rawdata":"{\"id_str\":\"1\",\"status\":4}"}}]}`, calls*15)
		})
		c.login.Store(&login{cookie: "sessionid=s"})
		vs, err := c.SearchLive("无直播关键词")()
		if err != nil || len(vs) != 0 || calls != maxEmptySearchPages {
			t.Fatalf("empty live search: vs=%v err=%v calls=%d (want %d)", vs, err, calls, maxEmptySearchPages)
		}
	})

	t.Run("SearchUsers detects verify_check and need_login", func(t *testing.T) {
		c, _ := fakeDouyin(func(r *http.Request) string {
			return `{"status_code":0,"has_more":0,"user_list":[],"search_nil_info":{"search_nil_type":"verify_check"}}`
		})
		c.login.Store(&login{cookie: "sessionid=s"})
		if _, err := c.SearchUsers("猫"); !errors.Is(err, ErrVerify) {
			t.Fatalf("verify_check: got %v, want ErrVerify", err)
		}
		c2, _ := fakeDouyin(func(r *http.Request) string {
			return `{"status_code":2483,"user_list":[]}`
		})
		c2.login.Store(&login{cookie: "ttwid=t"})
		if _, err := c2.SearchUsers("猫"); !errors.Is(err, ErrNeedLogin) {
			t.Fatalf("status 2483: got %v, want ErrNeedLogin", err)
		}
	})
}

// #461: Notices keeps is_mark_read=0 while NoticesRead sends is_mark_read=1
// only on the first page and populates Notice.ID from nid_str / nid.
func TestNoticesReadMarksFirstPageOnlyAndDecodesID(t *testing.T) {
	c, reqs := fakeDouyin(func(r *http.Request) string {
		if r.URL.Query().Get("max_time") == "0" {
			return `{"status_code":0,"has_more":1,"max_time":1700000100,"notice_list_v2":[
				{"nid_str":"n-2","type":41,"create_time":1700000200,"aweme_id":"v2","digg":{"digg_type":1,"from_user":[{"sec_uid":"u1","nickname":"甲"}],"aweme":{"desc":"作品二"}}}
			]}`
		}
		return `{"status_code":0,"has_more":0,"max_time":1700000000,"notice_list_v2":[
			{"nid":101,"type":33,"create_time":1700000050,"follow":{"from_user":{"sec_uid":"u2","nickname":"乙"}}}
		]}`
	})
	c.login.Store(&login{cookie: "sessionid=s"})

	// Read-only Notices() always keeps is_mark_read=0.
	ns, err := c.Notices()()
	if err != nil || len(ns) != 1 || ns[0].ID != "n-2" {
		t.Fatalf("Notices: %+v, %v", ns, err)
	}
	if (*reqs)[0].URL.Query().Get("is_mark_read") != "0" {
		t.Fatalf("Notices sent is_mark_read=%q, want 0", (*reqs)[0].URL.Query().Get("is_mark_read"))
	}

	// NoticesRead() sends is_mark_read=1 on page 1 and is_mark_read=0 on page 2.
	*reqs = nil
	next := c.NoticesRead()
	p1, err := next()
	if err != nil || len(p1) != 1 || p1[0].ID != "n-2" {
		t.Fatalf("NoticesRead page 1: %+v, %v", p1, err)
	}
	p2, err := next()
	if err != nil || len(p2) != 1 || p2[0].ID != "101" {
		t.Fatalf("NoticesRead page 2: %+v, %v", p2, err)
	}
	if len(*reqs) != 2 || (*reqs)[0].URL.Query().Get("is_mark_read") != "1" || (*reqs)[1].URL.Query().Get("is_mark_read") != "0" {
		t.Fatalf("NoticesRead flags: p1=%q p2=%q", (*reqs)[0].URL.Query().Get("is_mark_read"), (*reqs)[1].URL.Query().Get("is_mark_read"))
	}
}

// #766: each notice carries its kind by Douyin's type, and a like folding
// several likers keeps them all.
func TestNoticesKindAndLikers(t *testing.T) {
	c, _ := fakeDouyin(func(*http.Request) string {
		return `{"status_code":0,"has_more":0,"max_time":1,"notice_list_v2":[
			{"nid_str":"c","type":31,"create_time":5,"aweme_id":"v1","comment":{"comment_type":2,"comment":{"text":"回复内容","user":{"sec_uid":"u1","nickname":"甲"}}}},
			{"nid_str":"l","type":41,"create_time":4,"aweme_id":"v1","digg":{"digg_type":3,"from_user":[{"sec_uid":"u2","nickname":"乙"},{"sec_uid":"u3","nickname":"丙"},{"sec_uid":"u4","nickname":"丁"}],"comment":{"text":"我的评论"}}},
			{"nid_str":"f","type":33,"create_time":3,"follow":{"from_user":{"sec_uid":"u5","nickname":"戊"}}},
			{"nid_str":"x","type":45,"create_time":2}
		]}`
	})
	c.login.Store(&login{cookie: "sessionid=s"})
	ns, err := c.Notices()()
	if err != nil || len(ns) != 3 {
		t.Fatalf("Notices: %+v, %v", ns, err)
	}
	if ns[0].Kind != NoticeComment || ns[0].Action != "回复了你的评论" || ns[0].User.Name != "甲" {
		t.Fatalf("reply: %+v", ns[0])
	}
	if l := ns[1]; l.Kind != NoticeLike || l.Action != "赞了你的评论" || l.User.Name != "乙" || len(l.Others) != 2 || l.Others[0].ID != "u3" || l.Others[1].Name != "丁" {
		t.Fatalf("like: %+v", l)
	}
	if ns[2].Kind != NoticeFollow || ns[2].User.ID != "u5" {
		t.Fatalf("follow: %+v", ns[2])
	}
}

func TestPostsNewer(t *testing.T) {
	type mockPost struct {
		id     string
		sec    int64
		pinned bool
	}
	baseSec := int64(1790000000)
	// Build a realistic creator timeline: 2 pinned (old timestamps) +
	// 50 chronological posts spanning a 90-day empty gap, a 25-post dense burst
	// inside 1 day, and steady daily posts.
	pinned := []mockPost{
		{id: "pin1", sec: baseSec - 500*86400, pinned: true},
		{id: "pin2", sec: baseSec - 400*86400, pinned: true},
	}
	var chrono []mockPost // newest-first
	// Newest 10 steady daily posts
	for i := 0; i < 10; i++ {
		chrono = append(chrono, mockPost{id: fmt.Sprintf("n%02d", i), sec: baseSec - int64(i)*86400})
	}
	// Dense burst: 25 posts inside 1 day (30 minutes apart) after a 5-day gap
	burstTop := baseSec - 15*86400
	for i := 0; i < 25; i++ {
		chrono = append(chrono, mockPost{id: fmt.Sprintf("b%02d", i), sec: burstTop - int64(i)*1800})
	}
	// 90-day empty gap, then 15 older posts 2 days apart
	oldTop := burstTop - 90*86400
	for i := 0; i < 15; i++ {
		chrono = append(chrono, mockPost{id: fmt.Sprintf("o%02d", i), sec: oldTop - int64(i)*2*86400})
	}

	encodePost := func(p mockPost) string {
		top := 0
		if p.pinned {
			top = 1
		}
		return fmt.Sprintf(`{"aweme_id":%q,"desc":%q,"create_time":%d,"is_top":%d,"video":{"play_addr":{"url_list":["https://x/aweme/v1/play/?id=%s"]}}}`,
			p.id, p.id, p.sec, top, p.id)
	}

	servePosts := func(r *http.Request) string {
		q := r.URL.Query()
		var maxC, minC int64
		fmt.Sscan(q.Get("max_cursor"), &maxC)
		fmt.Sscan(q.Get("min_cursor"), &minC)
		var out []mockPost
		hasMore := 0
		if maxC == 0 {
			out = append(out, pinned...)
			lim := min(18, len(chrono))
			out = append(out, chrono[:lim]...)
			if len(chrono) > 18 {
				hasMore = 1
			}
		} else {
			maxSec := maxC / 1000
			minSec := minC / 1000
			var matched []mockPost
			for _, p := range chrono {
				if p.sec < maxSec && (minC == 0 || p.sec > minSec) {
					matched = append(matched, p)
				}
			}
			if len(matched) > 18 {
				out = matched[:18]
				hasMore = 1
			} else {
				out = matched
			}
		}
		var nextMax int64
		if len(out) > 0 {
			nextMax = out[len(out)-1].sec * 1000
		}
		var items []string
		for _, p := range out {
			items = append(items, encodePost(p))
		}
		return fmt.Sprintf(`{"status_code":0,"has_more":%d,"max_cursor":%d,"aweme_list":[%s]}`,
			hasMore, nextMax, strings.Join(items, ","))
	}

	t.Run("reconstructs full timeline across gap, burst, and pinned posts", func(t *testing.T) {
		c, _ := fakeDouyin(servePosts)
		c.login.Store(&login{cookie: "sessionid=s"})
		c.nowFunc = func() time.Time { return time.Unix(baseSec+3600, 0) }

		// Anchor at o05 (index 40 in chrono)
		anchor := chrono[40]
		olderPage, err := c.PostsFrom("au", anchor.sec*1000+1000)()
		if err != nil || len(olderPage) == 0 || olderPage[0].ID != anchor.id {
			t.Fatalf("PostsFrom: err=%v len=%d", err, len(olderPage))
		}
		hintSpan := olderPage[0].Created.UnixMilli() - olderPage[len(olderPage)-1].Created.UnixMilli()
		prev := c.PostsNewer("au", anchor.sec*1000, 0, hintSpan)

		got := olderPage
		steps := 0
		for {
			steps++
			if steps > 20 {
				t.Fatalf("too many upward pages (%d)", steps)
			}
			batch, more, err := prev()
			if err != nil {
				t.Fatalf("step %d: %v", steps, err)
			}
			got = append(batch, got...)
			if !more {
				break
			}
		}
		// Ground truth from pinned + chrono[0..end]
		var want []string
		for _, p := range pinned {
			want = append(want, p.id)
		}
		for _, p := range chrono {
			want = append(want, p.id)
		}
		var gotIDs []string
		for _, v := range got {
			gotIDs = append(gotIDs, v.ID)
		}
		if !slices.Equal(gotIDs, want) {
			t.Fatalf("reconstructed %d items, want %d:\n got=%v\nwant=%v", len(gotIDs), len(want), gotIDs, want)
		}
		// Subsequent call stays cleanly done.
		if vs, more, err := prev(); err != nil || more || len(vs) != 0 {
			t.Fatalf("after done: vs=%d more=%v err=%v", len(vs), more, err)
		}
	})

	t.Run("stops at ceilMs without fetching max_cursor=0 and MyPostsNewer drops strategy", func(t *testing.T) {
		c, reqs := fakeDouyin(servePosts)
		c.login.Store(&login{cookie: "sessionid=s"})
		c.nowFunc = func() time.Time { return time.Unix(baseSec+3600, 0) }

		anchor := chrono[40]
		ceil := chrono[17] // oldest item of page 1
		prev := c.MyPostsNewer("me", anchor.sec*1000, ceil.sec*1000, 10*86400*1000)

		var got []Video
		for {
			batch, more, err := prev()
			if err != nil {
				t.Fatal(err)
			}
			got = append(batch, got...)
			if !more {
				break
			}
		}
		for _, r := range *reqs {
			if r.URL.Query().Get("max_cursor") == "0" {
				t.Fatalf("unexpected max_cursor=0 request with ceilMs set: %s", r.URL.RawQuery)
			}
			if r.URL.Query().Has("publish_video_strategy_type") {
				t.Fatalf("MyPostsNewer sent publish_video_strategy_type: %s", r.URL.RawQuery)
			}
		}
		// Should cover chrono[17..39] inclusive of ceil (chrono[17]) and exclusive of anchor (chrono[40]).
		var want, gotIDs []string
		for _, p := range chrono[17:40] {
			want = append(want, p.id)
		}
		for _, v := range got {
			gotIDs = append(gotIDs, v.ID)
		}
		if !slices.Equal(gotIDs, want) {
			t.Fatalf("ceil range mismatch:\n got=%v\nwant=%v", gotIDs, want)
		}
	})
}

const searchHeld = `{"status_code":0,"aweme_list":null,"has_more":0,"cursor":10,"search_nil_info":{"search_nil_type":"verify_check","is_load_more":"first_flush","search_nil_item":"verify_check","text_type":9},"data":[]}`
