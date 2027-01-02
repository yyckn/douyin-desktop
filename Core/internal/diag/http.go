// Package diag emits only fixed labels and numeric measurements on the private
// stderr pipe. No URL, headers, identifiers, messages or payloads cross it.
package diag

import (
	"fmt"
	"net/http"
	"os"
	"time"
)

var enabled = os.Getenv("MYDOUYIN_DIAGNOSTICS") == "1"

var routes = map[string]string{
	"/aweme/v1/web/commit/follow/user/":   "follow",
	"/aweme/v1/web/commit/item/digg/":     "like",
	"/aweme/v1/web/aweme/collect/":        "collect",
	"/aweme/v1/web/comment/digg":          "comment_like",
	"/aweme/v1/web/history/write/":        "history_write",
	"/aweme/v1/web/tab/feed/":             "feed",
	"/aweme/v1/web/aweme/detail/":         "detail",
	"/aweme/v1/web/comment/list/":         "comments",
	"/aweme/v1/web/comment/list/reply/":   "replies",
	"/aweme/v1/web/danmaku/get_v2/":       "danmaku",
	"/aweme/v1/web/aweme/post/":           "posts",
	"/aweme/v1/web/aweme/favorite/":       "likes",
	"/aweme/v1/web/aweme/listcollection/": "collections",
	"/aweme/v1/web/mix/aweme/":            "mix",
	"/aweme/v1/web/history/read/":         "history",
	"/aweme/v1/web/search/item/":          "search",
}

func HTTP(source, path string, status int, start time.Time, size int) {
	if !enabled {
		return
	}
	route := routes[path]
	if route == "" {
		route = "other"
	}
	fmt.Fprintf(os.Stderr, "dylog %s %s %d %d %d\n", source, route, status, time.Since(start).Milliseconds(), size)
}

// Media requests stream long after headers arrive. Measure response headers
// only and avoid logging every successful byte-range request.
func Media(source string, client *http.Client, req *http.Request) (*http.Response, error) {
	start := time.Now()
	resp, err := client.Do(req)
	if err != nil {
		HTTP(source, "", 0, start, -1)
	} else if resp.StatusCode >= 400 || time.Since(start) >= 500*time.Millisecond {
		HTTP(source, "", resp.StatusCode, start, -1)
	}
	return resp, err
}

func Stream(event string, offset, total int64) {
	if enabled {
		fmt.Fprintf(os.Stderr, "dylog stream %s %d %d\n", event, offset, total)
	}
}

func PlayStream(event string, offset, total, play int64) {
	if enabled {
		fmt.Fprintf(os.Stderr, "dylog stream %s %d %d %d\n", event, offset, total, play)
	}
}
