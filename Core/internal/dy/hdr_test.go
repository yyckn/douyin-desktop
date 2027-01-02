package dy

import (
	"encoding/json"
	"testing"
)

func TestHDRRenditionsAtSameSize(t *testing.T) {
	gear := func(name string, w, h int) videoGear {
		return videoGear{PlayGear: PlayGear{Name: name, Format: "mp4", H265: 1, Addr: addr{
			URLs: []string{"https://cdn.douyinvod.com/" + name, "https://backup.douyinvod.com/" + name},
			W:    w, H: h, Size: 12345,
		}}}
	}
	regular := gear("normal", 2160, 3840)
	regular.H265 = 0
	regular.HDRBit = json.RawMessage("10")
	generic := gear("unknown-transfer", 1920, 1080)
	generic.IsHDR = json.RawMessage("true")
	dash := gear("hlg_dash", 1920, 1080)
	dash.Format = "dash"
	pq := gear("hevc", 1920, 1080)
	pq.HDRType = json.RawMessage(`"hdr10"`)
	a := aweme{ID: "1"}
	a.Video.Gears = []videoGear{gear("high_HLG", 2160, 3840), regular, gear("dolby_vision", 2160, 3840), dash, pq, generic}
	want := []string{"4K:", "4K:Dolby Vision", "4K:HLG", "1080P:HDR10", "1080P:HDR"}
	vs := videos([]aweme{a})
	if len(vs) != 1 || len(vs[0].Qualities) != len(want) {
		t.Fatalf("missing variants: %+v", vs)
	}
	for i, q := range vs[0].Qualities {
		if q.Name+":"+q.DynamicRange != want[i] || len(q.BackupURLs) != 1 {
			t.Fatalf("tier %d: %+v", i, q)
		}
	}
	a.Video.Gears = []videoGear{pq}
	vs = videos([]aweme{a})
	if len(vs) != 1 || vs[0].PlayURL != pq.Addr.URLs[0] || vs[0].Qualities[0].DynamicRange != "HDR10" {
		t.Fatalf("no auto stream: %+v", vs)
	}
}
