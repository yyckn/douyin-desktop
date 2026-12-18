package dy

import (
	"strings"
	"testing"
)

func TestShareCode(t *testing.T) {
	w := &fakeWeb{replies: []string{reply(`{"status_code":0,"qrcode_url":{"url_list":["","https://example.org/q.png"]}}`)}}
	c := &Client{web: w}
	got, err := c.ShareCode("1234567890123456789")
	if err != nil || got != "https://example.org/q.png" {
		t.Fatalf("got %q, err %v", got, err)
	}
	if len(w.scripts) != 1 || !strings.Contains(w.scripts[0], "/web/fancy/qrcode/info/") ||
		!strings.Contains(w.scripts[0], "schema_type=1") || !strings.Contains(w.scripts[0], "object_id=1234567890123456789") {
		t.Fatal("unexpected share-code request")
	}
	if _, err = c.ShareCode("1&object_id=2"); err == nil || len(w.scripts) != 1 {
		t.Fatal("invalid ID must not trigger a request")
	}
	if shareCodeURL([]byte(`{"url_list":["file:///bad","http://example.org/q.png"]}`)) != "" {
		t.Fatal("only HTTPS images should be displayed")
	}
}
