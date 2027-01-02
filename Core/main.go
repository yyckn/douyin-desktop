// MyDouyin.WinUI's local worker. All control traffic is on inherited pipes.
package main

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"io"
	"log"
	"net/url"
	"os"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"douyin/internal/dy"
)

type envelope struct {
	ID       int64
	Method   string
	Args     args
	Callback int64
	Result   json.RawMessage
	Error    string
}

type response struct {
	GuestEmpty      bool              `json:"guestEmpty,omitempty"`
	GuestRestricted bool              `json:"guestRestricted,omitempty"`
	Comments        *dy.CommentTiming `json:"commentsTiming,omitempty"`
	QueueMs         int64             `json:"queueMs"`
	WorkMs          int64             `json:"workMs"`
	ID              int64             `json:"id"`
	Result          any               `json:"result"`
	Error           string            `json:"error"`
	Verify          bool              `json:"verify"`
	NeedLogin       bool              `json:"needLogin,omitempty"`
}

type server struct {
	guestMu    sync.Mutex
	guest      *guestStream
	out        io.Writer
	outputMu   sync.Mutex
	callbackID atomic.Int64
	callbacks  sync.Map
	pending    sync.Map
	slots      chan struct{}

	guestReplyReader dy.GuestReplies
	client           *dy.Client
	profile          sync.RWMutex
	pages            pageCache
	videos           videoCache
	inbox            inbox
	proxy            mediaProxy
	live             livePoll
	challengeMu      sync.Mutex
	challenge        string
}

func main() {
	log.SetOutput(io.Discard)
	// Respect OS file ownership, keep login state separate from upstream.
	client, err := dy.New()
	if err != nil {
		os.Exit(1)
	}
	s := newServer(client, os.Stdout)
	defer s.proxy.clearBuffers()
	s.serve(os.Stdin)
}

func newServer(c *dy.Client, out io.Writer) *server {
	s := &server{out: out, client: c, guestReplyReader: dy.NewGuestReplies(), slots: make(chan struct{}, 16)}
	c.SetWeb(s)
	return s
}

func (s *server) send(v any) {
	// Encode directly to the pipe, including the newline. Marshal plus append
	// used to duplicate every large response before taking the writer lock.
	s.outputMu.Lock()
	defer s.outputMu.Unlock()
	_ = json.NewEncoder(s.out).Encode(v)
}

func (s *server) serve(in io.Reader) {
	lines := bufio.NewScanner(in)
	lines.Buffer(make([]byte, 64<<10), 32<<20)
	for lines.Scan() {
		var m envelope
		if err := json.Unmarshal(lines.Bytes(), &m); err != nil {
			s.send(response{ID: m.ID, Error: "请求参数格式有误"})
			continue
		}
		if m.Callback > 0 {
			if ch, ok := s.callbacks.LoadAndDelete(m.Callback); ok {
				ch.(chan envelope) <- m
			}
			continue
		}
		m.Method = strings.ToLower(m.Method)
		if m.Method == "cancel" {
			if cancel, ok := s.pending.Load(m.Args.Request); ok {
				cancel.(context.CancelFunc)()
			}
			continue
		}
		if m.ID <= 0 {
			continue
		}
		ctx, cancel := context.WithTimeout(context.Background(), 64*time.Second)
		if _, dup := s.pending.LoadOrStore(m.ID, cancel); dup {
			cancel()
			continue
		}
		go s.handle(ctx, cancel, m)
	}
}

func (s *server) handle(ctx context.Context, cancel context.CancelFunc, m envelope) {
	defer cancel()
	started := time.Now()
	defer s.pending.Delete(m.ID)
	defer func() {
		if recover() != nil {
			s.send(response{ID: m.ID, Error: "抖音返回的数据无法解析"})
		}
	}()
	select {
	case s.slots <- struct{}{}:
		defer func() { <-s.slots }()
	case <-ctx.Done():
		return
	}
	if m.Method == "logout" || m.Method == "synccookies" {
		s.profile.Lock()
		defer s.profile.Unlock()
	} else {
		s.profile.RLock()
		defer s.profile.RUnlock()
	}
	if ctx.Err() != nil {
		return
	}
	work := time.Now()
	var timing *dy.CommentTiming
	if m.Method == "comments" || m.Method == "replies" {
		timing = &dy.CommentTiming{Guest: true}
		ctx = dy.TraceComments(ctx, timing)
	}
	v, err := s.dispatch(ctx, m.Method, m.Args)
	if errors.Is(ctx.Err(), context.Canceled) {
		return
	}
	if err == nil {
		switch value := v.(type) {
		case []dy.Video:
			s.videos.add(value...)
		case dy.Video:
			s.videos.add(value)
		}
	}
	r := response{ID: m.ID, Result: v, Comments: timing, QueueMs: work.Sub(started).Milliseconds(), WorkMs: time.Since(work).Milliseconds()}
	if err != nil {
		r.Result = nil
		r.Error = publicError(err)
		// A guest failure must not trigger account expiry or take the single
		// verification slot reserved for an interactive account operation.
		needsLogin := errors.Is(err, dy.ErrNeedLogin)
		challenge := errors.Is(err, dy.ErrVerify) || errors.Is(err, dy.ErrVerifyPassport)
		switch m.Method {
		case "comments", "replies", "emojilist", "emojis", "commentsearchprompt":
			if errors.Is(err, dy.ErrGuestEmpty) {
				r.GuestEmpty = true
			} else if needsLogin || challenge || errors.Is(err, dy.ErrGuestUnavailable) {
				r.GuestRestricted = true
				r.Error = dy.ErrGuestUnavailable.Error()
			}
		case "setcommentliked", "collectcommentsticker":
			// These remain authenticated writes. Report rejection without
			// automatically opening a login or verification flow in the pane.
			if needsLogin || challenge {
				r.Error = "操作未完成，请稍后再试"
			}
		default:
			r.NeedLogin = needsLogin
			r.Verify = s.rememberChallenge(err)
		}
	}
	s.send(r)
}

func publicError(err error) string {
	if _, ok := errors.AsType[*dy.VideoForbiddenError](err); ok {
		return "抖音拒绝访问该作品，请检查登录状态和作品权限（403）"
	}
	if errors.Is(err, context.DeadlineExceeded) {
		return "请求超时，请稍后重试"
	}
	var u *url.Error
	if errors.As(err, &u) {
		return "无法连接抖音，请检查网络后重试"
	}
	if errors.Is(err, dy.ErrNeedLogin) {
		return "请先登录抖音"
	}
	msg := err.Error()
	if strings.Contains(msg, "https://") || strings.Contains(msg, "http://") || strings.Contains(msg, "{\"") || len(msg) > 420 {
		return "抖音未接受请求，请检查登录状态并稍后重试"
	}
	return msg
}

func (s *server) invoke(ctx context.Context, method string, a any) (json.RawMessage, error) {
	ctx, cancel := context.WithTimeout(ctx, 60*time.Second)
	defer cancel()
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	id := s.callbackID.Add(1)
	ch := make(chan envelope, 1)
	s.callbacks.Store(id, ch)
	defer s.callbacks.Delete(id)
	s.send(map[string]any{"callback": id, "method": method, "args": a})
	select {
	case <-ctx.Done():
		return nil, ctx.Err()
	case r := <-ch:
		if r.Error != "" {
			return nil, errors.New(r.Error)
		}
		return r.Result, nil
	}
}

func (s *server) Load(ctx context.Context, address string, layout bool) error {
	if address != "" {
		u, err := url.Parse(address)
		if err != nil || u.Scheme != "https" || (u.Host != "www.douyin.com" && u.Host != "live.douyin.com") || u.User != nil {
			return errors.New("此操作仅支持抖音官方页面")
		}
	}
	_, err := s.invoke(ctx, "Load", map[string]any{"url": address, "layout": layout})
	return err
}

func (s *server) Eval(ctx context.Context, script string) ([]byte, error) {
	return s.invoke(ctx, "Eval", map[string]string{"js": script})
}

func (s *server) Cookies() ([]dy.Cookie, error) {
	raw, err := s.invoke(context.Background(), "Cookies", struct{}{})
	if err != nil {
		return nil, err
	}
	var cs []dy.Cookie
	if err = json.Unmarshal(raw, &cs); err != nil {
		return nil, errors.New("无法读取当前登录状态")
	}
	for _, c := range cs {
		domain := strings.TrimPrefix(strings.ToLower(c.Domain), ".")
		if domain != "douyin.com" && domain != "www.douyin.com" {
			return nil, errors.New("登录域名不匹配")
		}
	}
	return cs, nil
}

// Keep the challenge only. Never keep or automatically replay a blocked write.
func (s *server) rememberChallenge(err error) bool {
	if !errors.Is(err, dy.ErrVerify) && !errors.Is(err, dy.ErrVerifyPassport) {
		return false
	}
	var script string
	var read *dy.VerifyError
	var passport *dy.PassportError
	var dm *dy.IMVerifyError
	switch {
	case errors.As(err, &read):
		u, e := url.Parse(read.URL)
		if e == nil && u.Scheme == "https" && u.Host == "www.douyin.com" && strings.HasPrefix(u.Path, "/aweme/") {
			address, _ := json.Marshal(read.URL)
			script = "if (location.origin !== 'https://www.douyin.com') return false; void fetch(" + string(address) + ", {credentials:'include'}).catch(()=>{}); return false;"
		}
	case errors.As(err, &passport):
		script = dy.PassportVerifyJS(passport.Decision)
	case errors.As(err, &dm):
		script = "const passed = await (async()=>{\n" + dm.Script() + "\n})(); return {state:passed===true?'passed':'pending'};"
	}
	s.challengeMu.Lock()
	s.challenge = script
	s.challengeMu.Unlock()
	return true
}

func (s *server) requestVerify(ctx context.Context) (bool, error) {
	s.challengeMu.Lock()
	script := s.challenge
	s.challengeMu.Unlock()
	if script == "" {
		return false, nil
	}
	// The user has already opened the official page. Request interactive verification only.
	if err := s.Load(ctx, dy.LoginURL, true); err != nil {
		return false, err
	}
	raw, err := s.Eval(ctx, script)
	return verificationPassed(raw), err
}

// Only explicit success results from the official challenge callback auto-complete.
// Generic challenges without a success callback require manual confirmation.
func verificationPassed(raw []byte) bool {
	var status struct {
		State string `json:"state"`
	}
	return json.Unmarshal(raw, &status) == nil && status.State == "passed"
}

func (s *server) reset() { s.resetState(false) }

func (s *server) resetState(verified bool) {
	s.proxy.clearBuffers()
	s.proxy.mu.Lock()
	s.proxy.prefixes = nil
	s.proxy.mu.Unlock()
	s.inbox.clear()
	if verified {
		s.pages.afterVerification()
	} else {
		s.pages.clear()
	}
	s.videos.clear()
	s.live.reset()
	s.stopGuest()
	s.challengeMu.Lock()
	s.challenge = ""
	s.challengeMu.Unlock()
	s.client.ResetReplyPage()
}

func (s *server) syncCookies(verified bool) (bool, error) {
	cs, err := s.Cookies()
	if err != nil {
		return false, err
	}
	if len(cs) == 0 {
		return false, errors.New("请先在抖音官方页面完成登录或验证")
	}
	if !verified && !dy.LoggedIn(cs) {
		return false, nil
	}
	wasSignedIn := s.client.SignedIn()
	if wasSignedIn && !dy.LoggedIn(cs) {
		return false, dy.ErrNeedLogin
	}
	if err = s.client.SaveCookies(cs); err != nil {
		return false, err
	}
	// Only retain guest cursors when the account itself did not change.
	resume := verified && wasSignedIn == s.client.SignedIn()
	s.resetState(resume)
	if resume {
		s.client.KeepReplyPage()
	}
	return s.client.SignedIn(), nil
}

var _ dy.Web = (*server)(nil)
