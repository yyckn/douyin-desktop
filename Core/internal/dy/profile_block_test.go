package dy

import (
	"encoding/json"
	"testing"
)

func TestProfileBlocked(t *testing.T) {
	for _, tc := range []struct {
		body string
		want bool
	}{
		{`{"is_block":true}`, true},
		{`{"is_block":1}`, true},
		{`{"is_block":false}`, false},
		{`{"is_blocked":true}`, false},
		{`{"is_block":null}`, false},
		{`{}`, false},
	} {
		var p profile
		if err := json.Unmarshal([]byte(tc.body), &p); err != nil || p.user().Blocked != tc.want {
			t.Errorf("profile %s: blocked=%v err=%v", tc.body, p.user().Blocked, err)
		}
	}
}
