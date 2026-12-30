package dy

import (
	"encoding/json"
	"strconv"
	"strings"
	"time"
)

// Spark is a server snapshot, not a locally counted run of messages.
// State 1 = lit, 2 = gray or lighting up, 3 = recovery, 4 = count only.
// Only a current state 2 can be considered for an automatic message.
type Spark struct {
	Days     int
	State    int
	Day      string
	Progress bool
	updated  int64
}

var sparkZone = time.FixedZone("UTC+8", 8*60*60)

func sparkTime(v string) int64 {
	n, _ := strconv.ParseInt(v, 10, 64)
	if n >= 1_000_000_000_000 {
		n /= 1000
	}
	return n
}

func sparkDays(values ...flexID) int {
	for _, v := range values {
		if n, err := strconv.Atoi(string(v)); err == nil && n > 0 && n <= 100000 {
			return n
		}
	}
	return 0
}

// A conversation can be split across pages. Prefer a dated update over
// an older snapshot, and explicit status over a counter of the same age.
func newerSpark(a, b *Spark) *Spark {
	if b == nil {
		return a
	}
	if a == nil {
		return b
	}
	if a.updated != b.updated {
		if a.updated > b.updated {
			return a
		}
		return b
	}
	if a.State == 4 || b.State == 1 || (a.State == 2 && b.State == 3) {
		return b
	}
	return a
}

func chatSpark(ext map[string]string, now time.Time) *Spark {
	raw := ext["a:consecutive_chat_data"]
	parts := strings.Split(ext["a:consecutive_chat"], ":")
	days := sparkDays(flexID(parts[0]))
	day := now.In(sparkZone).Format(time.DateOnly)
	current := now.Unix()
	if raw != "" {
		var data struct {
			Updated flexID `json:"update_time_ms"`
			Count   struct {
				Days   flexID `json:"consecutive_count"`
				Expiry flexID `json:"expire_time"`
			} `json:"consecutive_count_info"`
			Windows []struct {
				Start, End, State, Days flexID
				RealDays                flexID `json:"real_days"`
				Text                    string
				Short                   string `json:"simplify_text"`
			} `json:"flame_infos"`
		}
		if json.Unmarshal([]byte(raw), &data) != nil {
			return nil
		}
		updated, _ := strconv.ParseInt(string(data.Updated), 10, 64)
		if len(data.Windows) > 0 {
			// Past or future windows must never cause an automatic send.
			var state int
			progress := false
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
				// The server also uses 2 for "点亮中", not just an unlit streak.
				progress = progress || strings.TrimSpace(w.Text) == "点亮中" || strings.TrimSpace(w.Short) == "点亮中"
				days = sparkDays(w.Days, w.RealDays, data.Count.Days, flexID(strconv.Itoa(days)))
			}
			if state == 0 {
				return nil
			}
			return &Spark{Days: days, State: state, Day: day, Progress: progress, updated: updated}
		}
		// Some newer snapshots contain only a live counter. It gives us the
		// number of days, not permission to message or proof of a lit streak.
		if n := sparkDays(data.Count.Days); n > 0 && current < sparkTime(string(data.Count.Expiry)) && updated/1000 <= current && (days == 0 || len(parts) < 3) {
			return &Spark{Days: n, State: 4, Day: day, Progress: true, updated: updated}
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
