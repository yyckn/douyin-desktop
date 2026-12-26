package dy

import "testing"

func TestChatRichCards(t *testing.T) {
	const id = "7097473243912621351"
	for _, tc := range []struct {
		kind uint64
		body string
		want Share
	}{
		{70, `{"actions":[{"schema":"snssdk1128://aweme/detail/7097473243912621351"}],"poi":{"name":"西湖"},"title":"游记"}`, Share{ID: id, Location: "西湖", Title: "游记"}},
		{70, `{"data":"{\"aweme_info\":{\"aweme_id\":7097473243912621351,\"desc\":\"商品视频\",\"cover\":{\"url_list\":[\"https://p/c.jpg\"]}}}","product_id":"3999911111111111111"}`, Share{ID: id, Shopping: true, Title: "商品视频", Cover: "https://p/c.jpg"}},
		{8, `{"itemId":7097473243912621351,"content_title":"数字ID"}`, Share{ID: id, Title: "数字ID"}},
		{70, `{"action":{"url":"https://www.douyin.com/note/7097473243912621351"}}`, Share{ID: id, Album: true}},
		{70, `{"title":"该视频无法查看"}`, Share{Unavailable: "视频无法查看", Title: "该视频无法查看"}},
		{8, `{"item_id":"7097473243912621351","is_delete":true}`, Share{ID: id, Unavailable: "作品已删除"}},
		{70, `{"product_info":{"item_id":"7097473243912621351"}}`, Share{}},
		{70, `{"poi":{"id":"7097473243912621351","name":"商店"}}`, Share{}},
		{70, `{"url":"https://example.org/video/7097473243912621351"}`, Share{}},
		{7, `{"text":"视频已删除"}`, Share{}},
	} {
		ch, err := chat(pb(nil).bytes(2, pb(nil).uint(6, tc.kind).str(8, tc.body)), "me")
		if err != nil || len(ch.Msgs) != 1 || ch.Msgs[0].Share != tc.want {
			t.Errorf("case %s: got %+v err=%v", tc.body, ch.Msgs, err)
		}
	}
}
