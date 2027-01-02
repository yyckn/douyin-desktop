package main

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func TestRandomReadWithCappedRanges(t *testing.T) {
	data := bytes.Repeat([]byte("capped partial response test"), 19000)
	for _, mode := range []string{"capped", "full", "changed", "tag", "open", "wrongSize"} {
		t.Run(mode, func(t *testing.T) {
			calls := 0
			p := &mediaProxy{client: &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
				calls++
				w := httptest.NewRecorder()
				w.Header().Set("ETag", `"v1"`)
				if mode == "capped" {
					var start int
					fmt.Sscanf(req.Header.Get("Range"), "bytes=%d-", &start)
					req.Header.Set("Range", fmt.Sprintf("bytes=%d-%d", start, min(start+32767, len(data)-1)))
				} else if mode != "open" || !strings.HasSuffix(req.Header.Get("Range"), "-") {
					req.Header.Del("Range")
				}
				src := data
				switch mode {
				case "tag":
					w.Header().Set("ETag", `"v2"`)
				case "changed":
					src = bytes.Clone(data)
					src[99] ^= 1
				case "wrongSize":
					src = src[1:]
				}
				http.ServeContent(w, req, "clip.mp4", time.Time{}, bytes.NewReader(src))
				return w.Result(), nil
			})}}
			meta := &videoPrefix{data: data[:128], total: int64(len(data)), etag: `"v1"`}
			reader := &prefixReader{proxy: p, ctx: t.Context(), address: "https://cdn.douyinvod.com/random.mp4", videoPrefix: meta}
			defer reader.closeTail()
			got, err := io.ReadAll(reader)
			if mode == "tag" || mode == "changed" || mode == "wrongSize" {
				if err == nil || !bytes.Equal(got, meta.data) {
					t.Fatalf("unsafe splice: %v bytes=%d", err, len(got))
				}
				return
			}
			if err != nil || !bytes.Equal(got, data) {
				t.Fatalf("read %d/%d, upstream=%d, error=%v", len(got), len(data), calls, err)
			}
			if mode == "capped" && calls != (len(data)-128+32767)/32768 || mode != "capped" && calls > 2 {
				t.Fatalf("unexpected upstream calls: %d", calls)
			}
			t.Logf("read %d bytes; upstream calls=%d", len(got), calls)
		})
	}
}

// Simulate the demuxer's two overlapping EOF probes with the sequential
// download still close to the beginning of a much larger file.
func TestSeekTailReaders(t *testing.T) {
	for _, mode := range []string{"reuse", "open", "suffix", "sequential", "cancel", "changed"} {
		t.Run(mode, func(t *testing.T) {
			data := bytes.Repeat([]byte("testmedia12345"), 300000)
			meta := &videoPrefix{data: data[:65536], total: int64(len(data)), etag: `"stable"`}
			tmp, err := os.CreateTemp(t.TempDir(), "tail-*")
			if err != nil {
				t.Fatal(err)
			}
			ctx, cancel := context.WithCancel(t.Context())
			b := &vodBuffer{ctx: ctx, cancel: cancel, file: tmp, done: make(chan struct{}), meta: meta}
			defer b.close()
			if !b.append(meta.data) {
				t.Fatal("write prefix")
			}
			var calls atomic.Int32
			hit := make(chan struct{})
			p := &mediaProxy{client: &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
				n := calls.Add(1)
				if n == 1 {
					close(hit)
				}
				if mode == "cancel" {
					<-req.Context().Done()
					return nil, req.Context().Err()
				}
				w := httptest.NewRecorder()
				w.Header().Set("ETag", meta.etag)
				if mode == "changed" {
					w.Header().Set("ETag", `"different"`)
				}
				if mode == "sequential" || mode == "open" && !strings.HasSuffix(req.Header.Get("Range"), "-") || mode == "suffix" && !strings.HasPrefix(req.Header.Get("Range"), "bytes=-") {
					req.Header.Del("Range")
				}
				http.ServeContent(w, req, "x.mp4", time.Time{}, bytes.NewReader(data))
				return w.Result(), nil
			})}}
			client, stop := context.WithTimeout(t.Context(), 2500*time.Millisecond)
			defer stop()
			result := make(chan error, 10)
			count := 10
			if mode == "changed" {
				count = 1
			}
			for i := range count {
				go func() {
					start := len(data) - []int{61302, 564864}[i%2]
					r := &prefixReader{buffer: b, videoPrefix: meta, proxy: p, ctx: client, address: "https://cdn.douyinvod.com/seek.mp4", offset: int64(start)}
					defer r.closeTail()
					got := make([]byte, 1024)
					_, e := io.ReadFull(r, got)
					if e == nil && !bytes.Equal(got, data[start:start+len(got)]) {
						e = errors.New("bad tail data")
					}
					result <- e
				}()
			}
			select {
			case <-hit:
			case <-time.After(time.Second):
				t.Fatal("no tail request")
			}
			if mode == "cancel" {
				cancel()
			}
			if mode == "sequential" {
				time.Sleep(65 * time.Millisecond)
				if !b.append(data[len(meta.data):]) {
					t.Fatal("write remainder")
				}
			}
			for range count {
				select {
				case e := <-result:
					if (e != nil) != (mode == "cancel" || mode == "changed") {
						t.Errorf("read: %v", e)
					}
				case <-time.After(time.Second):
					t.Fatal("tail wait blocked")
				}
			}
			t.Logf("%d clients; upstream calls=%d", count, calls.Load())
			maxCalls := int32(1)
			if mode == "open" {
				maxCalls = 2
			}
			if mode == "sequential" || mode == "suffix" {
				maxCalls = 3
			}
			if calls.Load() > maxCalls {
				t.Errorf("duplicate or unbounded tail downloads: %d", calls.Load())
			}
		})
	}
}

func TestSeekCappedTail(t *testing.T) {
	data := bytes.Repeat([]byte("testmedia0123456"), 275000)
	meta := &videoPrefix{data: data[:256], total: int64(len(data))}
	f, err := os.CreateTemp(t.TempDir(), "suffix-*")
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(t.Context())
	b := &vodBuffer{ctx: ctx, cancel: cancel, file: f, meta: meta, done: make(chan struct{})}
	defer b.close()
	var calls int
	p := &mediaProxy{client: &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
		calls++
		var start int
		fmt.Sscanf(req.Header.Get("Range"), "bytes=%d-", &start)
		req.Header.Set("Range", fmt.Sprintf("bytes=%d-%d", start, min(len(data)-1, start+8191)))
		w := httptest.NewRecorder()
		http.ServeContent(w, req, "x.mp4", time.Time{}, bytes.NewReader(data))
		return w.Result(), nil
	})}}
	for _, need := range []int{61302, 564864, 61302} {
		base := len(data) - need
		r := &prefixReader{proxy: p, ctx: ctx, buffer: b, videoPrefix: meta, address: "https://cdn.douyinvod.com/index.mp4", offset: int64(base)}
		got, err := io.ReadAll(r)
		r.closeTail()
		if err != nil || !bytes.Equal(got, data[base:]) {
			t.Fatalf("tail %d, got %d: %v", need, len(got), err)
		}
		if need == 564864 {
			// A cached suffix is usable even when the main reader is
			// less than 512 KiB from the requested offset.
			b.written.Store(int64(len(data) - 70000))
		}
		t.Logf("tail %d, requests=%d", need, calls)
	}
	if calls > 80 {
		t.Fatalf("read irrelevant segments: %d", calls)
	}
}

func TestStopDuringMiddleSeek(t *testing.T) {
	ctx, cancel := context.WithCancel(t.Context())
	defer cancel()
	b := &vodBuffer{ctx: ctx, cancel: cancel, ready: make(chan struct{}), done: make(chan struct{}), meta: &videoPrefix{total: 10 << 20}}
	close(b.ready)
	started := make(chan struct{})
	p := &mediaProxy{host: "localhost", routes: map[string]string{"/clip": "https://cdn.douyinvod.com/index.mp4"}, buffers: map[string]*vodBuffer{"/clip": b},
		client: &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
			close(started)
			<-req.Context().Done()
			return nil, req.Context().Err()
		})}}
	r := httptest.NewRequestWithContext(t.Context(), "GET", "http://localhost/clip", nil)
	r.Header.Set("Range", "bytes=3145728-3145900")
	done := make(chan struct{})
	go func() { defer close(done); p.ServeHTTP(httptest.NewRecorder(), r) }()
	select {
	case <-started:
	case <-time.After(time.Second):
		t.Fatal("seek did not start")
	}
	cancel()
	select {
	case <-done:
	case <-time.After(time.Second):
		t.Fatal("seek survived video switch")
	}
}

func TestContentRangeValidation(t *testing.T) {
	for header, valid := range map[string]bool{
		"bytes 20-29/30": true, "Bytes 20-29/40": true, "bytes 20-30/30": false, "bytes 20-28/30": false,
		"bytes 19-28/30": false, "20-29/30": false, "bytes 20-29/*": false, "bytes +20-29/30": false,
		"bytes 20-29/9223372036854775808": false, "notbytes 20-29/30": false} {
		resp := &http.Response{Header: http.Header{"Content-Range": {header}}, ContentLength: 10}
		if _, _, ok := partialRange(resp, 20); ok != valid {
			t.Errorf("header %q accepted=%v", header, ok)
		}
	}
}
