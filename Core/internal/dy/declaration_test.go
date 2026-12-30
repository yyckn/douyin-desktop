package dy

import (
	"encoding/json"
	"testing"
)

func TestAuthorDeclaration(t *testing.T) {
	for _, tc := range []struct{ raw, want string }{
		{`{"warn":true,"type":44,"content":"作者声明：内容由 AI 生成","notice":null}`, "作者声明：内容由 AI 生成"},
		{`{"warn":true,"type":336,"content":"作者声明：个人观点，仅供参考"}`, "作者声明：个人观点，仅供参考"},
		{`{"warn":true,"type":351,"content":"个人观点，仅供参考"}`, ""},
		{`{"warn":false,"content":"作者声明：测试"}`, ""},
		{`{"notice":" 作者声明：虚构演绎，仅供娱乐 "}`, "作者声明：虚构演绎，仅供娱乐"},
		{`null`, ""}, {`[]`, ""}, {`{}`, ""},
	} {
		var item aweme
		if err := json.Unmarshal([]byte(`{"aweme_id":"42","video":{"play_addr":{"url_list":["https://example.org/test.mp4"]}},"risk_infos":`+tc.raw+`}`), &item); err != nil {
			t.Fatal(err)
		}
		got := videos([]aweme{item})
		if len(got) != 1 || got[0].AuthorDeclaration != tc.want {
			t.Fatalf("risk_infos=%s want %q, got %#v", tc.raw, tc.want, got)
		}
	}
}
