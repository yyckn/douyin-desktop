package main

import (
	"context"
	"errors"
	"testing"

	"douyin/internal/dy"
)

func TestCommentCursorPreservedOnVerification(t *testing.T) {
	var p pageCache
	key := pageKey{Method: "replies", Comment: "one"}
	other := pageKey{Method: "history"}
	n := 0
	f := func(ctx context.Context) (any, error) {
		if ctx.Err() != nil {
			t.Fatal("old page context reused")
		}
		n++
		if n == 2 {
			return nil, dy.ErrVerify
		}
		return n, nil
	}
	first, cancel := context.WithCancel(t.Context())
	if _, err := p.takeContext(first, key, 0, f); err != nil {
		t.Fatal(err)
	}
	cancel()
	if _, err := p.take(t.Context(), key, 1, nil); !errors.Is(err, dy.ErrVerify) {
		t.Fatal(err)
	}
	if _, err := p.takeContext(t.Context(), other, 0, f); err != nil {
		t.Fatal(err)
	}
	p.afterVerification()
	if _, err := p.take(t.Context(), other, 1, nil); err == nil {
		t.Fatal("retained private cursor")
	}
	trace := &dy.CommentTiming{}
	if _, err := p.take(dy.TraceComments(t.Context(), trace), key, 1, nil); err != nil || !trace.Resume {
		t.Fatalf("lost page: %v", err)
	}
	trace = &dy.CommentTiming{}
	if _, err := p.take(dy.TraceComments(t.Context(), trace), key, 2, nil); err != nil || trace.Resume {
		t.Fatal("unexpected second resume")
	}
	p.clear()
	if _, err := p.take(t.Context(), key, 3, nil); err == nil {
		t.Fatal("retained on logout")
	}
}
