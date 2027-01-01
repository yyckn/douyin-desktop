package main

import (
	"bytes"
	"encoding/json"
	"sync"
	"testing"
	"time"

	"douyin/internal/dy"
)

// Use the real Go DTO. This also counts empty metadata on the wire.
func BenchmarkChatPayload(b *testing.B) {
	at := time.Date(2026, 11, 18, 19, 30, 0, 0, time.FixedZone("CST", 8*3600))
	rows := make([]conversation, 120)
	for i := range rows {
		rows[i].ID = "fixture"
		for j := range 24 {
			rows[i].Msgs = append(rows[i].Msgs, dy.Message{Mine: j%3 == 2, Text: "周六早上出发吧。", Time: at})
		}
	}
	var out bytes.Buffer
	s := server{out: &out}
	r := response{ID: 1, Result: rows}
	s.send(r)
	b.ReportAllocs()
	for b.Loop() {
		out.Reset()
		s.send(r)
	}
	b.ReportMetric(float64(out.Len()), "wire-B/op")
}

func TestSimultaneousFrames(t *testing.T) {
	var out bytes.Buffer
	s := server{out: &out}
	var wg sync.WaitGroup
	for i := range 64 {
		wg.Go(func() { s.send(response{ID: int64(i), Result: "第一行\n第二行"}) })
	}
	wg.Wait()
	lines := bytes.Split(bytes.TrimSpace(out.Bytes()), []byte{'\n'})
	seen := map[int64]bool{}
	for _, line := range lines {
		var got response
		if json.Unmarshal(line, &got) != nil || got.Result != "第一行\n第二行" || seen[got.ID] {
			t.Fatalf("invalid or duplicate result: %s", line)
		}
		seen[got.ID] = true
	}
	if len(seen) != 64 {
		t.Fatalf("received %d replies", len(seen))
	}
}

func TestChatPayload(t *testing.T) {
	input := []dy.Message{
		{Mine: true, Text: "普通消息"},
		{Sender: dy.User{ID: "group", Name: "昵称"}, Share: dy.Share{ID: "12", Shopping: true, Comment: "评论"}},
		{Tip: true, Text: "提示"},
		{Sticker: &dy.Sticker{URLs: []string{"https://fixture.invalid/image"}}},
		{Picture: &dy.DMPicture{ID: "photo"}},
	}
	payload, err := json.Marshal(input)
	if err != nil {
		t.Fatal(err)
	}
	var decoded []dy.Message
	if err = json.Unmarshal(payload, &decoded); err != nil || len(decoded) != len(input) ||
		!decoded[0].Mine || decoded[0].Text != input[0].Text || decoded[1].Sender.Name != "昵称" ||
		decoded[1].Share != input[1].Share || !decoded[2].Tip || decoded[3].Sticker == nil ||
		decoded[4].Picture == nil || decoded[4].Picture.ID != "photo" {
		t.Fatalf("message lost in JSON round trip: %s %v", payload, err)
	}
}
