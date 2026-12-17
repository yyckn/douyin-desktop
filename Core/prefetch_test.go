package main

import (
	"bytes"
	"context"
	"fmt"
	"net/http"
	"net/http/httptest"
	"testing"
	"time"
)

func TestPrefetchRanges(t *testing.T) {
	data := bytes.Repeat([]byte("abcdefghijk"), prefixBytes/10)
	p := &mediaProxy{host: "127.0.0.1:15000", routes: map[string]string{}}
	calls := 0
	p.client = &http.Client{Transport: roundTrip(func(req *http.Request) (*http.Response, error) {
		calls++
		if calls == 1 && req.Header.Get("Range") != fmt.Sprintf("bytes=0-%d", prefixBytes-1) {
			t.Fatal("not bounded")
		}
		rec := httptest.NewRecorder()
		http.ServeContent(rec, req, "sample.mp4", time.Time{}, bytes.NewReader(data))
		return rec.Result(), nil
	})}
	url, err := p.prefetch(context.Background(), "https://cdn.douyinvod.com/sample.mp4")
	if err != nil {
		t.Fatal(err)
	}
	for _, q := range []struct{ start, end, calls int }{
		{0, 65, 1}, {1000, 2345, 1}, {prefixBytes - 5, prefixBytes + 99, 2}, {prefixBytes + 10, len(data) - 1, 3},
	} {
		req := httptest.NewRequest("GET", url, nil)
		req.Header.Set("Range", fmt.Sprintf("bytes=%d-%d", q.start, q.end))
		rec := httptest.NewRecorder()
		p.ServeHTTP(rec, req)
		if rec.Code != 206 || !bytes.Equal(rec.Body.Bytes(), data[q.start:q.end+1]) || calls != q.calls {
			t.Fatalf("range %+v returned %d after %d calls", q, rec.Code, calls)
		}
	}
	for i := 0; i < 4; i++ {
		if _, err := p.prefetch(context.Background(), fmt.Sprintf("https://cdn.douyinvod.com/%d.mp4", i)); err != nil {
			t.Fatal(err)
		}
	}
	if len(p.prefixes) != 3 {
		t.Fatal("unbounded cache")
	}
}
