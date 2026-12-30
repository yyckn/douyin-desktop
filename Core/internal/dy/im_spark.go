package dy

import (
	"encoding/json"
	"strconv"
	"strings"
	"time"
)

// Spark is a server snapshot, not a locally counted run of messages.
// State 1 = lit, 2 = gray, 3 = recovery. Only 2 is eligible for renewal.
type Spark struct {
	Days  int
	State int
	Day   string
}

var sparkZone = time.FixedZone("UTC+8", 8*60*60)

func sparkTime(v string) int64 {
	n, _ := strconv.ParseInt(v, 10, 64)
	if n >= 1_000_000_000_000 {
		n /= 1000
	}
	return n
}

func chatSpark(ext map[string]string, now time.Time) *Spark {
	raw := ext["a:consecutive_chat_data"]
	parts := strings.Split(ext["a:consecutive_chat"], ":")
	days, _ := strconv.Atoi(parts[0])
	if days < 0 || days > 100000 {
		days = 0
	}
	day := now.In(sparkZone).Format(time.DateOnly)
	current := now.Unix()
	if raw != "" {
		var data struct {
			Windows []struct{ Start, End, State flexID } `json:"flame_infos"`
		}
		if json.Unmarshal([]byte(raw), &data) != nil {
			return nil
		}
		if len(data.Windows) > 0 {
			// Past or future windows must never cause an automatic send.
			var state int
			for _, w := range data.Windows {
				start, end := sparkTime(string(w.Start)), sparkTime(string(w.End))
				if start <= 0 || current < start || current >= end {
					continue
				}
				n, _ := strconv.Atoi(string(w.State))
				if n < 1 || n > 3 || (state != 0 && state != n) {
					return nil
				}
				state = n
			}
			if state == 0 {
				return nil
			}
			return &Spark{Days: days, State: state, Day: day}
		}
	}
	// Older snapshots carry only the day count, last lighting and expiry.
	if days <= 0 || len(parts) < 3 {
		return nil
	}
	last, expiry := sparkTime(parts[1]), sparkTime(parts[2])
	if last <= 0 || current < last || current >= expiry {
		return nil
	}
	state := 1
	if time.Unix(last, 0).In(sparkZone).Format(time.DateOnly) != day {
		state = 2
	}
	return &Spark{Days: days, State: state, Day: day}
}
