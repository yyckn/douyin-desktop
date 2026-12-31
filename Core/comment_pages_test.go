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

func TestVerifiedReplyWindowIsScoped(t *testing.T) {
	var p pageCache
	first := pageKey{Method: "replies", Comment: "first"}
	second := pageKey{Method: "replies", Comment: "second"}
	comments := pageKey{Method: "comments"}
	deny := func() (any, error) { return nil, dy.ErrVerify }
	check := func(key pageKey, wantPage, wantResume bool) {
		t.Helper()
		trace := &dy.CommentTiming{}
		if _, err := p.take(dy.TraceComments(t.Context(), trace), key, 0, func() (any, error) { return nil, nil }); err != nil {
			t.Fatal(err)
		}
		if trace.ReplyPage != wantPage || trace.Resume != wantResume {
			t.Fatalf("got %+v for %s", trace, key.Method)
		}
	}
	if _, err := p.take(t.Context(), first, 0, deny); !errors.Is(err, dy.ErrVerify) {
		t.Fatal(err)
	}
	check(second, false, false)
	p.afterVerification()
	check(second, true, false)
	check(first, true, true)
	check(first, true, false)
	check(comments, false, false)
	p.clear()
	check(second, false, false)
	if _, err := p.take(t.Context(), comments, 0, deny); !errors.Is(err, dy.ErrVerify) {
		t.Fatal(err)
	}
	p.afterVerification()
	check(comments, false, true)
	check(first, false, false)
}
