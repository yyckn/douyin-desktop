package dy

import (
	"bytes"
	"cmp"
	"encoding/json"
	"net/url"
	"slices"
	"strings"
)

// Work cards may wrap the original share in JSON strings or action schemas.
// Keep decimal IDs exact. Do not follow the links or treat a product/POI as a video.
func decodeWorkCard(raw []byte, kind uint64, share Share) Share {
	if len(raw) > 512<<10 {
		return share
	}
	decode := func(b []byte) any {
		d := json.NewDecoder(bytes.NewReader(b))
		d.UseNumber()
		var v any
		if d.Decode(&v) != nil {
			return nil
		}
		return v
	}
	work := kind == 8 || kind == 77 || kind == 105
	var candidate, title, reason string
	if !validWorkID(share.ID) || !work {
		share.ID = ""
	}
	var workHint bool
	remaining := 2048
	var visit func(any, string, int)
	visit = func(v any, key string, depth int) {
		if depth > 10 || remaining <= 0 {
			return
		}
		remaining--
		switch x := v.(type) {
		case []any:
			for _, child := range x {
				visit(child, key, depth+1)
			}
		case string:
			s := strings.TrimSpace(x)
			if strings.HasPrefix(s, "{") || strings.HasPrefix(s, "[") && strings.HasSuffix(s, "]") {
				visit(decode([]byte(s)), key, depth+1)
			} else if strings.Contains(s, "://") {
				if id, album := sharedWorkLink(s); id != "" && share.ID == "" {
					share.ID = id
					share.Album = share.Album || album
				}
			}
		case map[string]any:
			text := func(names ...string) string {
				for _, k := range names {
					switch val := x[k].(type) {
					case string:
						if s := strings.TrimSpace(val); s != "" {
							return s
						}
					case json.Number:
						return val.String()
					}
				}
				return ""
			}
			id := text("aweme_id", "awemeId", "aweme_id_str", "awemeIdStr")
			isWork := key == "aweme" || key == "aweme_info" || key == "awemeInfo" || key == "video_info" || key == "item_info" || key == "aweme_data" || key == "awemeInfoV2"
			if isWork && id == "" {
				id = text("item_id", "itemId", "id")
			}
			if share.ID == "" && validWorkID(id) {
				share.ID = id
			}
			hint := isWork || text("content_title", "aweme_type", "awemeType") != "" || key == "share" || key == "share_info" || key == "video"
			if item := text("itemId", "item_id", "item_id_str", "itemIdStr"); validWorkID(item) && (candidate == "" || hint && !workHint) && (depth == 0 || hint || key == "data" || key == "content" || key == "extra" || key == "card") {
				workHint = hint
				candidate = item
			}
			if depth == 0 || hint || id != "" || key == "aweme_status" || key == "status" && work {
				share.Title = cmp.Or(share.Title, text("content_title", "contentTitle", "aweme_title", "desc"))
				title = cmp.Or(title, text("title", "description"))
				share.Album = share.Album || text("aweme_type", "awemeType") == "68"
				if x["is_delete"] == true || x["is_deleted"] == true || text("is_delete", "is_deleted") == "1" {
					reason = "作品已删除"
				}
				if x["is_available"] == false || x["can_view"] == false || x["is_valid"] == false || text("can_view", "is_available") == "0" {
					reason = cmp.Or(reason, "作品暂时无法查看")
				}
			}
			if key == "poi" || key == "poi_info" || key == "poiInfo" {
				share.Location = cmp.Or(share.Location, text("poi_name", "poiName", "name"))
			}
			share.Location = cmp.Or(share.Location, text("poi_name", "poiName"))
			if text("product_id", "promotion_id", "commodity_id") != "" || x["product"] != nil || x["promotion"] != nil || x["product_info"] != nil || key == "product_info" || key == "promotion_info" {
				share.Shopping = true
			}
			if share.Cover == "" {
				for _, field := range []string{"cover_url", "coverUrl", "cover", "origin_cover", "video_cover", "thumb_url"} {
					if cover := sharedCover(x[field]); cover != "" {
						share.Cover = cover
						break
					}
				}
			}
			if reason == "" {
				for _, key := range []string{"invalid_reason", "unavailable_reason", "status_desc", "notice", "hint", "title", "content_title", "text", "fallback_text", "push_detail"} {
					s, _ := x[key].(string)
					if len(s) > 180 {
						continue
					}
					for _, phrase := range []string{"视频无法查看", "视频暂时无法查看", "视频已删除", "作品已删除", "作品无法查看", "作品已失效", "作品不存在", "视频已失效", "视频不存在", "作品暂时无法查看", "作品已被删除", "视频已被删除", "作品已设为私密"} {
						if strings.Contains(s, phrase) && (key == "invalid_reason" || key == "unavailable_reason" || key == "status_desc" || len(strings.TrimSpace(s))-len(phrase) <= 6) {
							reason = phrase
							break
						}
					}
				}
			}
			keys := make([]string, 0, len(x))
			for k := range x {
				keys = append(keys, k)
			}
			slices.Sort(keys)
			for _, k := range keys {
				switch k {
				case "author", "user", "sender", "avatar", "music", "recommendations", "related_awemes", "comment", "desc", "title", "content_title", "text":
					continue
				}
				visit(x[k], k, depth+1)
			}
		}
	}
	visit(decode(raw), "", 0)
	if share.ID == "" && (work || workHint || !share.Shopping && share.Location == "") {
		share.ID = candidate
	}
	if !validWorkID(share.ID) {
		share.ID = ""
	}
	if share.ID == "" && reason == "" {
		if !work {
			return Share{}
		}
		reason = "作品暂时无法查看"
	}
	share.Unavailable = reason
	share.Title = cmp.Or(share.Title, title)
	return share
}

func validWorkID(s string) bool {
	return len(s) >= 15 && len(s) <= 20 && strings.Trim(s, "0123456789") == ""
}

func sharedCover(v any) string {
	if m, ok := v.(map[string]any); ok {
		v = cmp.Or(m["url_list"], m["urlList"], m["url"])
	}
	if a, ok := v.([]any); ok && len(a) > 0 {
		v = a[0]
	}
	s, _ := v.(string)
	if strings.HasPrefix(s, "https://") {
		return s
	}
	return ""
}

func sharedWorkLink(s string) (string, bool) {
	u, err := url.Parse(s)
	if err != nil {
		return "", false
	}
	host := strings.ToLower(u.Hostname())
	path := strings.Trim(u.Path, "/")
	switch u.Scheme {
	case "https", "http":
		if host != "douyin.com" && !strings.HasSuffix(host, ".douyin.com") {
			return "", false
		}
	case "snssdk1128", "aweme":
		path = host + "/" + path
	default:
		return "", false
	}
	parts := strings.Split(path, "/")
	if strings.HasPrefix(path, "aweme/detail") || strings.HasPrefix(path, "video/") {
		if id := u.Query().Get("item_id"); validWorkID(id) {
			return id, false
		}
	}
	if len(parts) > 1 {
		k, id := parts[len(parts)-2], parts[len(parts)-1]
		if (k == "video" || k == "note" || k == "detail" || k == "aweme") && validWorkID(id) {
			return id, k == "note"
		}
	}
	q := u.Query()
	for _, k := range []string{"aweme_id", "awemeId", "modal_id", "group_id"} {
		if id := q.Get(k); validWorkID(id) {
			return id, false
		}
	}
	return "", false
}
