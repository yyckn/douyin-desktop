package main

import (
	"context"
	"crypto/rand"
	"errors"
	"io"
	"net"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"

	"douyin/internal/diag"
)

// Only an opaque, random path can address a registered media file.
// No RPC, credentials or user-chosen destination addresses are served over HTTP.
type mediaProxy struct {
	mu          sync.RWMutex
	host        string
	routes      map[string]string
	order       []string
	client      *http.Client
	prefixes    map[string]*videoPrefix
	prefetching map[string]chan struct{}
	buffers     map[string]*vodBuffer
}

func allowedMedia(u *url.URL) bool {
	if u == nil || u.User != nil || u.Port() != "" || u.Scheme != "https" && u.Scheme != "http" {
		return false
	}
	h := strings.ToLower(u.Hostname())
	for _, domain := range []string{"douyinvod.com", "douyin.com", "douyinpic.com", "douyincdn.com", "bytecdn.cn", "byteimg.com", "bytedance.com", "bytevod.com", "ixigua.com", "iesdouyin.com", "zjcdn.com", "bytednsdoc.com", "byteeffecttos.com", "amemv.com", "volccdn.com", "douyinliving.com", "douyinvod.cn"} {
		if h == domain || strings.HasSuffix(h, "."+domain) {
			return true
		}
	}
	return false
}

func (p *mediaProxy) register(address string) (string, error) {
	u, err := url.Parse(address)
	if err != nil || !allowedMedia(u) {
		return "", errors.New("不支持此媒体来源")
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.host == "" {
		ln, err := net.Listen("tcp4", "127.0.0.1:0")
		if err != nil {
			return "", err
		}
		p.routes = map[string]string{}
		p.host = ln.Addr().String()
		tr := http.DefaultTransport.(*http.Transport).Clone()
		tr.Proxy = nil
		tr.ResponseHeaderTimeout = 12 * time.Second
		tr.DisableCompression = true
		tr.MaxIdleConnsPerHost = 8
		p.client = &http.Client{Transport: tr, CheckRedirect: func(req *http.Request, via []*http.Request) error {
			if len(via) > 4 || !allowedMedia(req.URL) {
				return errors.New("无效的媒体重定向")
			}
			return nil
		}}
		server := &http.Server{Handler: p, ReadHeaderTimeout: 4 * time.Second, IdleTimeout: 25 * time.Second, MaxHeaderBytes: 32 << 10}
		go server.Serve(ln)
	}
	key := "/" + rand.Text() + ".mp4"
	p.routes[key] = address
	p.order = append(p.order, key)
	if len(p.order) > 64 {
		for p.buffers[p.order[0]] != nil && len(p.buffers) < len(p.order) {
			p.order = append(p.order[1:], p.order[0])
		}
		delete(p.routes, p.order[0])
		p.order = p.order[1:]
	}
	return "http://" + p.host + key, nil
}

func mediaHeaders(req *http.Request) {
	req.Header.Set("Referer", "https://www.douyin.com/")
	req.Header.Set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36")
}

func (p *mediaProxy) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	p.mu.RLock()
	address := p.routes[r.URL.Path]
	prefix := p.prefixes[address]
	buffer := p.buffers[r.URL.Path]
	host := p.host
	p.mu.RUnlock()
	if r.Host != host || address == "" || r.Method != "GET" && r.Method != "HEAD" {
		http.NotFound(w, r)
		return
	}
	if buffer != nil {
		// A switch of video must also cancel any outstanding CDN seek,
		// not just the sequential download or the client's socket.
		ctx, cancel := context.WithCancel(r.Context())
		stop := context.AfterFunc(buffer.ctx, cancel)
		defer stop()
		defer cancel()
		r = r.WithContext(ctx)
		select {
		case <-ctx.Done():
			return
		case <-buffer.ready:
			if buffer.meta != nil {
				prefix = buffer.meta
			} else {
				buffer = nil
			}
		}
	}
	if prefix != nil && (buffer != nil || time.Now().Before(prefix.expires)) {
		reader := &prefixReader{buffer: buffer, videoPrefix: prefix, proxy: p, ctx: r.Context(), address: address}
		defer reader.closeTail()
		if f, ok := w.(http.Flusher); ok {
			reader.flush = f.Flush
		}
		w.Header().Set("Cache-Control", "no-store")
		w.Header().Set("X-Content-Type-Options", "nosniff")
		w.Header().Set("Content-Type", "video/mp4")
		if prefix.etag != "" {
			w.Header().Set("ETag", prefix.etag)
		}
		http.ServeContent(w, r, "video.mp4", time.Time{}, reader)
		return
	}
	req, err := http.NewRequestWithContext(r.Context(), r.Method, address, nil)
	if err != nil {
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	mediaHeaders(req)
	for _, h := range []string{"Range", "If-Range"} {
		if v := r.Header.Get(h); v != "" {
			req.Header.Set(h, v)
		}
	}
	resp, err := diag.Media("media", p.client, req)
	if err != nil {
		w.WriteHeader(http.StatusBadGateway)
		return
	}
	defer resp.Body.Close()
	w.Header().Set("Cache-Control", "no-store")
	w.Header().Set("X-Content-Type-Options", "nosniff")
	for _, h := range []string{"Accept-Ranges", "Content-Range", "Content-Length", "Last-Modified", "ETag"} {
		if v := resp.Header.Get(h); v != "" {
			w.Header().Set(h, v)
		}
	}
	w.Header().Set("Content-Type", "video/mp4")
	w.WriteHeader(resp.StatusCode)
	if r.Method == "GET" {
		n, err := io.Copy(w, resp.Body)
		if r.Context().Err() == nil && (err != nil || resp.ContentLength >= 0 && n != resp.ContentLength) {
			diag.Stream("media.interrupted", n, resp.ContentLength)
		}
	}
}
