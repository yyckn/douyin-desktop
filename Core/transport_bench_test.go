package main

import (
	"bytes"
	"context"
	"io"
	"net/http"
	"testing"
)

// Isolate the copy and framing cost: no OS pipe backpressure.
func BenchmarkPipeBatch(b *testing.B) {
	type message struct{ Text, Time string }
	type thread struct {
		ID   string
		Msgs []message
	}
	rows := make([]thread, 120)
	for i := range rows {
		rows[i].ID = "fixture"
		for range 24 {
			rows[i].Msgs = append(rows[i].Msgs, message{"周六早上出发吧。", "2026-10-01T12:34:56+08:00"})
		}
	}
	s := server{out: io.Discard}
	r := response{ID: 1, Result: rows}
	b.ReportAllocs()
	for b.Loop() {
		s.send(r)
	}
}

// Repeatedly return to the exact same signed URL, without a real CDN.
func BenchmarkPrefetchHit(b *testing.B) {
	body := bytes.Repeat([]byte{7}, prefixBytes)
	proxy := mediaProxy{host: "127.0.0.1:15001", routes: map[string]string{}}
	proxy.client = &http.Client{Transport: roundTrip(func(r *http.Request) (*http.Response, error) {
		return &http.Response{StatusCode: 200, ContentLength: int64(len(body)), Header: make(http.Header), Body: io.NopCloser(bytes.NewReader(body))}, nil
	})}
	const address = "https://cdn.douyinvod.com/perf.mp4"
	if _, err := proxy.prefetch(context.Background(), address); err != nil {
		b.Fatal(err)
	}
	b.ReportAllocs()
	for b.Loop() {
		if _, err := proxy.prefetch(context.Background(), address); err != nil {
			b.Fatal(err)
		}
	}
}
