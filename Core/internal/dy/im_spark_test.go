package dy

import (
	"testing"
	"time"
)

func TestChatSparkWindow(t *testing.T) {
	now := time.Unix(1800000000, 0)
	ext := map[string]string{"a:consecutive_chat": "35:1799998000:1800080000"}
	for _, tc := range []struct {
		raw  string
		want int
	}{
		{`{"flame_infos":[{"start":1799900000,"end":1800000000,"state":2},{"start":1800000000,"end":1800010000,"state":1}]}`, 1},
		{`{"flame_infos":[{"start":"1799999000000","end":1800000001000,"state":"2"}]}`, 2},
		{`{"flame_infos":[{"start":1799900000,"end":1800000001,"state":3}]}`, 3},
		{`{"flame_infos":[{"start":1800000001,"end":1800100000,"state":2}]}`, 0},
		{`{"flame_infos":[{"start":1799999900,"end":1800100000,"state":9}]}`, 0},
		{`{"flame_infos":[{"start":1799999999,"end":1800100000,"state":1},{"start":1799999999,"end":1800100000,"state":2}]}`, 0},
		{"invalid", 0},
	} {
		ext["a:consecutive_chat_data"] = tc.raw
		s := chatSpark(ext, now)
		if tc.want == 0 {
			if s != nil {
				t.Fatalf("unexpected spark %#v", s)
			}
			continue
		}
		if s == nil || s.State != tc.want || s.Days != 35 || s.Day != now.In(sparkZone).Format(time.DateOnly) {
			t.Fatalf("bad spark %#v", s)
		}
	}
}

func TestChatSparkCoreMetadata(t *testing.T) {
	entry := pb(nil).str(1, "a:consecutive_chat_data").str(2, `{"flame_infos":[{"state":2,"start":1700000000,"end":2200000000}]}`)
	for _, kind := range []uint64{1, 2} {
		info := pb(nil).str(1, "chat").uint(3, kind).bytes(50, pb(nil).bytes(11, entry))
		ch, err := chat(pb(nil).bytes(1, info), "me")
		if err != nil || (kind == 1 && (ch.Spark == nil || ch.Spark.State != 2)) || (kind == 2 && ch.Spark != nil) {
			t.Fatalf("kind %d, spark %#v, %v", kind, ch.Spark, err)
		}
	}
}

func TestSparkProgress(t *testing.T) {
	now := time.Unix(1800000000, 0)
	read := func(s string) *Spark { return chatSpark(map[string]string{"a:consecutive_chat_data": s}, now) }
	active := read(`{"update_time_ms":1799999999000,"flame_infos":[{"days":1,"state":2,"text":"点亮中","start":1799999000,"end":1800002000}]}`)
	if active == nil || !active.Progress || active.Days != 1 || active.State != 2 {
		t.Fatalf("progress: %+v", active)
	}
	counted := read(`{"consecutive_count_info":{"consecutive_count":"4","expire_time":"1800000001000"}}`)
	if counted == nil || counted.Days != 4 || counted.State != 4 {
		t.Fatalf("count: %+v", counted)
	}
	if read(`{"consecutive_count_info":{"consecutive_count":4,"expire_time":1800000000}}`) != nil {
		t.Fatal("expired counter")
	}
	if read(`{"consecutive_count_info":{"consecutive_count":4,"expire_time":1800000010},"flame_infos":[{"state":2,"start":1799999000,"end":1800000000}]}`) != nil {
		t.Fatal("stale window")
	}
	lit := read(`{"update_time_ms":1799999998000,"flame_infos":[{"real_days":"12","state":1,"start":1799999000,"end":1800002000}]}`)
	if lit == nil || lit.Days != 12 || newerSpark(lit, active) != active || newerSpark(active, lit) != active {
		t.Fatal("newest snapshot must win regardless of order")
	}
	if newerSpark(counted, lit) != lit || newerSpark(lit, counted) != lit {
		t.Fatal("counter must not replace newer status")
	}
}

func TestChatSparkDates(t *testing.T) {
	now := time.Unix(1800000000, 0)
	for text, want := range map[string]int{"": 0, "9:1799999999:1800010000": 1, "9:1799913600:1800010000": 2, "9:1799913600:1800000000": 0, "0:1799913600:1800010000": 0} {
		s := chatSpark(map[string]string{"a:consecutive_chat": text}, now)
		if want == 0 && s != nil || want != 0 && (s == nil || s.State != want) {
			t.Fatalf("%q = %#v", text, s)
		}
	}
}
