package main

import (
	"bytes"
	"context"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"douyin/internal/diag"
)

// One sequential CDN reader per active rendition. Players read the same file
// independently, so a paused player or a small decoder queue cannot stall prefetch.
type vodBuffer struct {
	ctx     context.Context
	cancel  context.CancelFunc
	file    *os.File
	ready   chan struct{}
	meta    *videoPrefix
	written atomic.Int64
	done    chan struct{}

	// A channel exists only while a reader is waiting for the next chunk.
	// Closing it wakes all readers, including simultaneous decoder probes.
	waitMu   sync.Mutex
	progress chan struct{}
}

func (b *vodBuffer) close() {
	b.cancel()
	b.file.Close()
	os.Remove(b.file.Name())
}

func (p *mediaProxy) startBuffer(address string) (string, error) {
	p.mu.RLock()
	if u, err := url.Parse(address); err == nil && u.Host == p.host && u.Scheme == "http" {
		address = p.routes[u.Path]
	}
	p.mu.RUnlock()
	local, err := p.register(address)
	if err != nil {
		return "", err
	}
	file, err := newBufferFile()
	if err != nil {
		return "", err
	}
	ctx, cancel := context.WithCancel(context.Background())
	b := &vodBuffer{ctx: ctx, cancel: cancel, file: file, ready: make(chan struct{}), done: make(chan struct{})}
	p.mu.Lock()
	prefix := p.prefixes[address]
	if prefix != nil && time.Now().After(prefix.expires) {
		prefix = nil
	}
	if p.buffers == nil {
		p.buffers = map[string]*vodBuffer{}
	}
	key := strings.TrimPrefix(local, "http://"+p.host)
	p.buffers[key] = b
	p.mu.Unlock()
	go b.fill(p, address, prefix)
	return local, nil
}

func (p *mediaProxy) bufferStatus(local string, stop bool) float64 {
	p.mu.Lock()
	key := strings.TrimPrefix(local, "http://"+p.host)
	b := p.buffers[key]
	if stop && b != nil {
		delete(p.buffers, key)
	}
	p.mu.Unlock()
	if b == nil {
		return -1
	}
	if stop {
		b.close()
		return -1
	}
	select {
	case <-b.ready:
	default:
		return 0
	}
	if b.meta == nil {
		return -1
	}
	n := b.written.Load()
	if n >= b.meta.total {
		return 1
	}
	select {
	case <-b.done:
		return -1
	default:
		return float64(n) / float64(b.meta.total)
	}
}

func (p *mediaProxy) clearBuffers() {
	p.mu.Lock()
	old := p.buffers
	p.buffers = nil
	p.mu.Unlock()
	for _, b := range old {
		b.close()
	}
}

func (b *vodBuffer) fill(p *mediaProxy, address string, prefix *videoPrefix) {
	defer close(b.done)
	defer func() {
		if b.ctx.Err() == nil && b.meta != nil && b.written.Load() < b.meta.total {
			diag.Stream("cache.incomplete", b.written.Load(), b.meta.total)
		}
	}()
	if prefix != nil {
		b.meta = prefix
		close(b.ready)
		if !b.append(prefix.data) {
			return
		}
	} else {
		defer func() {
			if b.meta == nil {
				close(b.ready)
			}
		}()
	}
	// A CDN can cap a valid 206 reply before the requested end. Keep
	// advancing on complete segments, but bound retries and tiny responses.
	full := false
	for tries, parts := 0, 0; tries < 3 && parts < 512 && b.ctx.Err() == nil; parts++ {
		if b.meta != nil && b.written.Load() >= b.meta.total {
			return
		}
		if tries > 0 && !full {
			select {
			case <-b.ctx.Done():
				return
			case <-time.After(250 * time.Millisecond):
			}
		}
		if tries > 0 && b.meta != nil {
			diag.Stream("media.resume", b.written.Load(), b.meta.total)
		}
		before := b.written.Load()
		more := b.fetch(p, address, full)
		if b.ctx.Err() != nil || b.meta != nil && b.written.Load() >= b.meta.total {
			return
		}
		if more && b.written.Load() > before && !full {
			continue
		}
		if full {
			return
		}
		if b.written.Load() <= prefixBytes {
			// A failed range must not leave the player with only the warm prefix.
			full = true
			if b.meta != nil {
				diag.Stream("media.full_retry", b.written.Load(), b.meta.total)
			}
		}
		tries++
	}
}

func (b *vodBuffer) append(data []byte) bool {
	n, err := b.file.Write(data)
	if err != nil || n != len(data) {
		return false
	}
	b.written.Add(int64(n))
	b.waitMu.Lock()
	if b.progress != nil {
		close(b.progress)
		b.progress = nil
	}
	b.waitMu.Unlock()
	return true
}

func (b *vodBuffer) fetch(p *mediaProxy, address string, full bool) bool {
	offset := b.written.Load()
	end, etag := int64(-1), ""
	if b.meta != nil {
		end = b.meta.total - 1
		etag = b.meta.etag
	}
	ctx, cancel := context.WithCancel(b.ctx)
	defer cancel()
	var resp *http.Response
	var err error
	if full {
		req, e := http.NewRequestWithContext(ctx, http.MethodGet, address, nil)
		if e != nil {
			return false
		}
		mediaHeaders(req)
		resp, err = diag.Media("media", p.client, req)
	} else {
		resp, err = p.videoRange(ctx, address, offset, end, etag)
	}
	if err != nil {
		return true
	}
	defer resp.Body.Close()
	total := resp.ContentLength
	start, last := int64(0), total-1
	if resp.StatusCode == http.StatusPartialContent {
		if n, e := fmt.Sscanf(resp.Header.Get("Content-Range"), "bytes %d-%d/%d", &start, &last, &total); e != nil || n != 3 || start != offset || last < start || last >= total || full {
			diag.Stream("cache.range_invalid", offset, total)
			return false
		}
		if etag != "" && resp.Header.Get("ETag") != "" && resp.Header.Get("ETag") != etag {
			diag.Stream("cache.tag_changed", offset, total)
			return false
		}
	} else if resp.StatusCode != http.StatusOK {
		return false
	}
	if total <= 0 || b.meta != nil && total != b.meta.total || resp.ContentLength >= 0 && resp.ContentLength != last-start+1 {
		diag.Stream("cache.size_invalid", offset, total)
		return false
	}
	if b.meta == nil {
		tag := resp.Header.Get("ETag")
		if strings.HasPrefix(tag, "W/") {
			tag = ""
		}
		b.meta = &videoPrefix{total: total, etag: tag}
		close(b.ready)
	}
	timer := time.AfterFunc(6*time.Second, cancel)
	defer timer.Stop()
	buf := make([]byte, 128<<10)
	// If-Range may return 200. Never splice different objects together.
	if start == 0 && offset > 0 {
		if offset > prefixBytes {
			return false
		}
		old := make([]byte, len(buf))
		for pos := int64(0); pos < offset; {
			size := min(offset-pos, int64(len(buf)))
			if _, err := io.ReadFull(resp.Body, buf[:size]); err != nil {
				return false
			}
			if _, err := b.file.ReadAt(old[:size], pos); err != nil || !bytes.Equal(old[:size], buf[:size]) {
				diag.Stream("cache.prefix_changed", offset, total)
				return false
			}
			pos += size
			timer.Reset(6 * time.Second)
		}
	}
	for b.ctx.Err() == nil && offset <= last {
		n, err := resp.Body.Read(buf[:min(int64(len(buf)), last+1-offset)])
		if n > 0 {
			timer.Reset(6 * time.Second)
			if offset>>24 != (offset+int64(n))>>24 && !bufferSpaceAvailable(b.file) {
				return false
			}
			if !b.append(buf[:n]) {
				return false
			}
			offset += int64(n)
		}
		if err != nil {
			if offset <= last && b.ctx.Err() == nil {
				diag.Stream("media.interrupted", offset, total)
				return false
			}
			return true
		}
	}
	return offset == last+1
}

// A distant seek (including a tail metadata probe) must not wait for the
// entire gap. Fall through to the existing Range reader for those requests.
func (b *vodBuffer) read(ctx context.Context, offset int64, out []byte) (int, error) {
	var deadline *time.Timer
	for {
		available := b.written.Load() - offset
		if available > 0 {
			return b.file.ReadAt(out[:min(available, int64(len(out)))], offset)
		}
		if available < -(512 << 10) {
			return 0, nil
		}
		b.waitMu.Lock()
		// Recheck under the notification lock to avoid missing a write.
		if b.written.Load() > offset {
			b.waitMu.Unlock()
			continue
		}
		if b.progress == nil {
			b.progress = make(chan struct{})
		}
		progress := b.progress
		b.waitMu.Unlock()
		if deadline == nil {
			deadline = time.NewTimer(2 * time.Second)
			defer deadline.Stop()
		}
		select {
		case <-ctx.Done():
			return 0, ctx.Err()
		case <-b.ctx.Done():
			return 0, io.ErrClosedPipe
		case <-b.done:
			if b.written.Load() <= offset {
				return 0, nil
			}
		case <-deadline.C:
			return 0, nil
		case <-progress:
		}
	}
}
