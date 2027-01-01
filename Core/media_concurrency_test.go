package main

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net/http"
	"os"
	"sync/atomic"
	"testing"
	"time"
)

const fixtureURL = "https://cdn.douyinvod.com/test.mp4"

func testProxy(transport roundTrip) *mediaProxy {
	return &mediaProxy{host: "127.0.0.1:15011", routes: make(map[string]string), client: &http.Client{Transport: transport}}
}

func testPrefix() *http.Response {
	return &http.Response{StatusCode: 200, Header: make(http.Header), ContentLength: 8, Body: io.NopCloser(bytes.NewReader([]byte("12345678")))}
}

func TestPrefetchCoalescingExpiryAndCancellation(t *testing.T) {
	var calls atomic.Int32
	entered, release := make(chan struct{}), make(chan struct{})
	p := testProxy(func(r *http.Request) (*http.Response, error) {
		if calls.Add(1) == 1 {
			close(entered)
			select {
			case <-release:
			case <-r.Context().Done():
				return nil, r.Context().Err()
			}
		}
		return testPrefix(), nil
	})
	results := make(chan error, 16)
	load := func() { _, err := p.prefetch(t.Context(), fixtureURL); results <- err }
	go load()
	select {
	case <-entered:
	case <-time.After(3 * time.Second):
		t.Fatal("no owner")
	}
	for range 15 {
		go load()
	}
	ctx, cancel := context.WithTimeout(t.Context(), 10*time.Millisecond)
	defer cancel()
	if _, err := p.prefetch(ctx, fixtureURL); !errors.Is(err, context.DeadlineExceeded) {
		t.Fatalf("waiter: %v", err)
	}
	close(release)
	for range 16 {
		if err := <-results; err != nil {
			t.Fatal(err)
		}
	}
	if calls.Load() != 1 || len(p.prefetching) != 0 {
		t.Fatal("duplicate fetch or stuck inflight entry")
	}
	p.prefixes[fixtureURL].expires = time.Now().Add(-time.Second)
	if _, err := p.prefetch(t.Context(), fixtureURL); err != nil || calls.Load() != 2 {
		t.Fatalf("expired prefix reused: %v", err)
	}
	if _, err := p.prefetch(t.Context(), fixtureURL+"?v=2"); err != nil || calls.Load() != 3 {
		t.Fatalf("different URL reused: %v", err)
	}
}

func TestFailedPreloadAllowsRetry(t *testing.T) {
	var calls atomic.Int32
	p := testProxy(func(r *http.Request) (*http.Response, error) {
		if calls.Add(1) == 1 {
			return nil, io.ErrUnexpectedEOF
		}
		return testPrefix(), nil
	})
	if _, err := p.prefetch(t.Context(), fixtureURL); err == nil {
		t.Fatal("failed response accepted")
	}
	if _, err := p.prefetch(t.Context(), fixtureURL); err != nil || calls.Load() != 2 {
		t.Fatalf("failure cached: %v", err)
	}
}

func TestBufferWakesAllReaders(t *testing.T) {
	f, err := os.CreateTemp(t.TempDir(), "buffer-*")
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(t.Context())
	b := &vodBuffer{file: f, ctx: ctx, cancel: cancel, done: make(chan struct{})}
	defer b.close()
	result := make(chan error, 12)
	for range 12 {
		go func() {
			out := make([]byte, 4)
			n, err := b.read(t.Context(), 0, out)
			if err == nil && (n != 4 || string(out) != "data") {
				err = io.ErrUnexpectedEOF
			}
			result <- err
		}()
	}
	limit := time.Now().Add(time.Second)
	for {
		b.waitMu.Lock()
		waiting := b.progress != nil
		b.waitMu.Unlock()
		if waiting {
			break
		}
		if time.Now().After(limit) {
			t.Fatal("reader did not block")
		}
		time.Sleep(time.Millisecond)
	}
	if !b.append([]byte("data")) {
		t.Fatal("write")
	}
	for range 12 {
		select {
		case err := <-result:
			if err != nil {
				t.Fatal(err)
			}
		case <-time.After(time.Second):
			t.Fatal("missed notification")
		}
	}
	cancel()
	if _, err := b.read(t.Context(), 4, make([]byte, 4)); !errors.Is(err, io.ErrClosedPipe) {
		t.Fatalf("close: %v", err)
	}
}
