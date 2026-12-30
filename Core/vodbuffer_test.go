package main

import (
	"bytes"
	"context"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"strconv"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func TestWholeVideoBuffer(t *testing.T) {
	data := bytes.Repeat([]byte("0123456789"), 400000)
	for _, warm := range []bool{false, true} {
		p := &mediaProxy{host: "127.0.0.1:15000", routes: map[string]string{}}
		var calls atomic.Int32
		p.client = &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
			calls.Add(1)
			w := httptest.NewRecorder()
			http.ServeContent(w, req, "x.mp4", time.Time{}, bytes.NewReader(data))
			return w.Result(), nil
		})}
		address := "https://cdn.douyinvod.com/x.mp4"
		if warm {
			var err error
			address, err = p.prefetch(context.Background(), address)
			if err != nil {
				t.Fatal(err)
			}
		}
		local, err := p.startBuffer(address)
		if err != nil {
			t.Fatal(err)
		}
		b := p.buffers[strings.TrimPrefix(local, "http://"+p.host)]
		select {
		case <-b.done:
		case <-time.After(5 * time.Second):
			t.Fatal("timeout")
		}
		if p.bufferStatus(local, false) != 1 {
			t.Fatal("incomplete")
		}
		for _, start := range []int{0, prefixBytes - 17, len(data) - 1024, 7000} {
			r := httptest.NewRequest("GET", local, nil)
			r.Header.Set("Range", fmt.Sprintf("bytes=%d-%d", start, start+999))
			rec := httptest.NewRecorder()
			p.ServeHTTP(rec, r)
			if rec.Code != 206 || !bytes.Equal(rec.Body.Bytes(), data[start:start+1000]) {
				t.Fatal("bad seek", start, rec.Code)
			}
		}
		want := int32(1)
		if warm {
			want++
		}
		if calls.Load() != want {
			t.Fatal("duplicate download", calls.Load())
		}
		p.bufferStatus(local, true)
		if _, err := b.file.Stat(); err == nil {
			t.Fatal("not closed")
		}
	}
}
func TestBufferWhilePlaying(t *testing.T) {
	p := &mediaProxy{host: "127.0.0.1:15000", routes: map[string]string{}}
	ready := make(chan struct{})
	resume := make(chan struct{})
	p.client = &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
		r, w := io.Pipe()
		go func() {
			defer w.Close()
			w.Write(bytes.Repeat([]byte{7}, 65536))
			close(ready)
			select {
			case <-req.Context().Done():
				return
			case <-resume:
			}
			w.Write(bytes.Repeat([]byte{8}, 65536))
		}()
		return &http.Response{StatusCode: 200, ContentLength: 131072, Header: make(http.Header), Body: r}, nil
	})}
	local, err := p.startBuffer("https://cdn.douyinvod.com/file.mp4")
	if err != nil {
		t.Fatal(err)
	}
	defer p.clearBuffers()
	select {
	case <-ready:
	case <-time.After(time.Second):
		t.Fatal("not reading")
	}
	r := httptest.NewRequest("GET", local, nil)
	r.Header.Set("Range", "bytes=0-4095")
	rec := httptest.NewRecorder()
	p.ServeHTTP(rec, r)
	if !bytes.Equal(rec.Body.Bytes(), bytes.Repeat([]byte{7}, 4096)) || p.bufferStatus(local, false) != 0.5 {
		t.Fatal("partial playback")
	}
	close(resume)
	b := p.buffers[strings.TrimPrefix(local, "http://"+p.host)]
	select {
	case <-b.done:
	case <-time.After(time.Second):
		t.Fatal("stopped buffering")
	}
	if p.bufferStatus(local, false) != 1 {
		t.Fatal("not complete")
	}
}

func TestCancelPlayingBuffer(t *testing.T) {
	p := &mediaProxy{host: "127.0.0.1:15000", routes: map[string]string{}}
	started := make(chan struct{})
	p.client = &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
		close(started)
		<-req.Context().Done()
		return nil, req.Context().Err()
	})}
	local, err := p.startBuffer("https://cdn.douyinvod.com/file.mp4")
	if err != nil {
		t.Fatal(err)
	}
	b := p.buffers[strings.TrimPrefix(local, "http://"+p.host)]
	<-started
	p.bufferStatus(local, true)
	select {
	case <-b.done:
	case <-time.After(time.Second):
		t.Fatal("old source still running")
	}
	if _, err := os.Stat(b.file.Name()); !os.IsNotExist(err) {
		t.Fatal("temp retained", err)
	}
}

func TestTailRecovery(t *testing.T) {
	for _, mode := range []string{"resume", "changed", "truncated", "wrongRange"} {
		t.Run(mode, func(t *testing.T) {
			data := []byte("0123456789")
			calls := 0
			p := &mediaProxy{client: &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
				calls++
				start := 2
				if mode == "resume" && calls == 2 {
					start = 5
				}
				if got := req.Header.Get("Range"); got != fmt.Sprintf("bytes=%d-9", start) {
					t.Fatal(got)
				}
				w := httptest.NewRecorder()
				w.Header().Set("ETag", "original")
				if mode == "changed" {
					w.Header().Set("ETag", "other")
				}
				w.Header().Set("Content-Range", fmt.Sprintf("bytes %d-9/10", start))
				if mode == "wrongRange" {
					w.Header().Set("Content-Range", "bytes 1-9/10")
				}
				w.Header().Set("Content-Length", fmt.Sprint(10-start))
				w.WriteHeader(206)
				if mode == "resume" && calls == 1 {
					w.Write(data[2:5])
				} else if mode != "truncated" {
					w.Write(data[start:])
				}
				return w.Result(), nil
			})}}
			r := &prefixReader{proxy: p, ctx: context.Background(), address: "https://cdn.douyinvod.com/x.mp4", videoPrefix: &videoPrefix{data: data[:2], total: 10, etag: "original"}}
			defer r.closeTail()
			got, err := io.ReadAll(r)
			if mode == "resume" {
				if err != nil || !bytes.Equal(got, data) || calls != 2 {
					t.Fatal(string(got), err, calls)
				}
			} else {
				want := 1
				if mode == "truncated" {
					want = 3
				}
				if err == nil || calls != want || len(got) != 2 {
					t.Fatal(string(got), err, calls)
				}
			}
		})
	}
}

func TestWarmPrefixBoundary(t *testing.T) {
	data := bytes.Repeat([]byte("0123456789"), 200000)
	for _, mode := range []string{"denied", "ignored", "capped", "changed", "tag", "cancelled"} {
		t.Run(mode, func(t *testing.T) {
			var calls atomic.Int32
			p := &mediaProxy{host: "127.0.0.1:15000", routes: map[string]string{}}
			p.client = &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
				call := calls.Add(1)
				w := httptest.NewRecorder()
				w.Header().Set("ETag", strconv.Quote("v1"))
				if call == 2 {
					switch mode {
					case "denied", "changed", "cancelled":
						w.WriteHeader(403)
						return w.Result(), nil
					case "ignored":
						req.Header.Del("Range")
					case "tag":
						w.Header().Set("ETag", strconv.Quote("v2"))
						req.Header.Del("If-Range")
					case "capped":
						req.Header.Set("Range", fmt.Sprintf("bytes=%d-%d", prefixBytes, prefixBytes+65535))
					}
				}
				if call == 3 && mode != "capped" {
					if req.Header.Get("Range") != "" || req.Header.Get("If-Range") != "" {
						t.Error("expected unconditional GET")
					}
					if mode == "changed" {
						bad := bytes.Clone(data)
						bad[prefixBytes-1]++
						w.Write(bad)
						return w.Result(), nil
					}
					if mode == "cancelled" {
						<-req.Context().Done()
						return nil, req.Context().Err()
					}
				}
				http.ServeContent(w, req, "x.mp4", time.Time{}, bytes.NewReader(data))
				return w.Result(), nil
			})}
			local, e := p.prefetch(t.Context(), "https://cdn.douyinvod.com/x.mp4")
			if e != nil {
				t.Fatal(e)
			}
			route, e := p.startBuffer(local)
			if e != nil {
				t.Fatal(e)
			}
			defer p.bufferStatus(route, true)
			b := p.buffers[strings.TrimPrefix(route, "http://"+p.host)]
			if mode == "cancelled" {
				time.AfterFunc(400*time.Millisecond, b.cancel)
			}
			select {
			case <-b.done:
			case <-time.After(4 * time.Second):
				t.Fatal("timeout")
			}
			if mode == "changed" || mode == "cancelled" {
				if b.written.Load() != prefixBytes {
					t.Fatal("unsafe splice")
				}
				return
			}
			got := make([]byte, len(data))
			if _, err := b.file.ReadAt(got, 0); err != nil || !bytes.Equal(data, got) || p.bufferStatus(route, false) != 1 {
				t.Fatal("corrupt or incomplete data", err)
			}
			if calls.Load() > 3 {
				t.Fatal("excessive retries")
			}
		})
	}
}
