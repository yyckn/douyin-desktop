package dy

import "testing"

func TestChatPinnedSetting(t *testing.T) {
	for _, v := range []uint64{0, 1} {
		info := pb(nil).str(1, "abc").uint(7, v).uint(12, 900)
		ch, err := chat(pb(nil).bytes(1, pb(nil).str(1, "abc").bytes(51, info)), "me")
		if err != nil || ch.Pinned != (v == 1) || ch.PinnedAt != v*900 {
			t.Fatal(ch, err)
		}
		receipt := pb(nil).bytes(1, info)
		if at, err := pinReceipt(receipt, "abc", v == 1); err != nil || at != v*900 {
			t.Fatal(at, err)
		}
		if _, err := pinReceipt(receipt, "other", v == 1); err == nil {
			t.Fatal("wrong conversation")
		}
		if _, err := pinReceipt(receipt, "abc", v == 0); err == nil {
			t.Fatal("wrong setting")
		}
		if _, err := pinReceipt(receipt.uint(2, 1), "abc", v == 1); err == nil {
			t.Fatal("error response")
		}
	}
}
