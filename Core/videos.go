// Adapted from MyDouyin internal/core/mode_douyin.go (Apache-2.0).
// This bounded cache reuses the metadata delivered by the user's own feeds.
// No media bytes or signed addresses are persisted to disk.
package main

import (
	"slices"
	"sync"
	"time"

	"douyin/internal/dy"
)

type cachedVideo struct {
	v       dy.Video
	expires time.Time
}
type videoCache struct {
	mu    sync.Mutex
	items map[string]cachedVideo
	order []string
}

func (c *videoCache) add(videos ...dy.Video) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.items == nil {
		c.items = make(map[string]cachedVideo)
	}
	expires := time.Now().Add(15 * time.Minute)
	for _, v := range videos {
		if v.ID == "" || v.Live != nil || v.PlayURL == "" && !v.IsAlbum() {
			continue
		}
		if _, ok := c.items[v.ID]; ok {
			c.touch(v.ID)
		} else {
			c.order = append(c.order, v.ID)
		}
		c.items[v.ID] = cachedVideo{v, expires}
		if len(c.order) > 160 {
			delete(c.items, c.order[0])
			c.order = c.order[1:]
		}
	}
}

func (c *videoCache) touch(id string) {
	if i := slices.Index(c.order, id); i >= 0 {
		c.order = slices.Delete(c.order, i, i+1)
	}
	c.order = append(c.order, id)
}
func (c *videoCache) get(id string) (dy.Video, bool) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if item, ok := c.items[id]; ok && time.Now().Before(item.expires) {
		c.touch(id)
		return item.v, true
	}
	return dy.Video{}, false
}

func (c *videoCache) clear() {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.items = nil
	c.order = nil
}
