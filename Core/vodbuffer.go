package main

import (
	"context"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"strings"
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
	for tries := 0; tries < 3 && b.ctx.Err() == nil; tries++ {
		if b.meta != nil && b.written.Load() >= b.meta.total {
			return
		}
		if tries > 0 {
			select {
			case <-b.ctx.Done():
				return
			case <-time.After(250 * time.Millisecond):
			}
		}
		if tries > 0 && b.meta != nil {
			diag.Stream("media.resume", b.written.Load(), b.meta.total)
		}
		if !b.fetch(p, address) {
			return
		}
	}
}

func (b *vodBuffer) append(data []byte) bool {
	n, err := b.file.Write(data)
	if err != nil || n != len(data) {
		return false
	}
	b.written.Add(int64(n))
	return true
}

func (b *vodBuffer) fetch(p *mediaProxy, address string) bool {
	offset := b.written.Load()
	end, etag := int64(-1), ""
	if b.meta != nil {
		end = b.meta.total - 1
		etag = b.meta.etag
	}
	ctx, cancel := context.WithCancel(b.ctx)
	defer cancel()
	resp, err := p.videoRange(ctx, address, offset, end, etag)
	if err != nil {
		return true
	}
	defer resp.Body.Close()
	total := resp.ContentLength
	if resp.StatusCode == http.StatusPartialContent {
		var start, last int64
		if n, err := fmt.Sscanf(resp.Header.Get("Content-Range"), "bytes %d-%d/%d", &start, &last, &total); err != nil || n != 3 || start != offset || last != total-1 {
			return false
		}
	} else if resp.StatusCode != http.StatusOK || offset != 0 {
		return false
	}
	if resp.ContentLength >= 0 && resp.ContentLength != total-offset || etag != "" && resp.Header.Get("ETag") != "" && resp.Header.Get("ETag") != etag {
		return false
	}
	if total <= 0 || (b.meta != nil && total != b.meta.total) {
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
	for b.ctx.Err() == nil && offset < total {
		n, err := resp.Body.Read(buf[:min(int64(len(buf)), total-offset)])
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
			if offset < total && b.ctx.Err() == nil {
				diag.Stream("media.interrupted", offset, total)
			}
			return true
		}
	}
	return false
}

// A distant seek (including a tail metadata probe) must not wait for the
// entire gap. Fall through to the existing Range reader for those requests.
func (b *vodBuffer) read(ctx context.Context, offset int64, out []byte) (int, error) {
	deadline := time.Now().Add(2 * time.Second)
	for {
		available := b.written.Load() - offset
		if available > 0 {
			return b.file.ReadAt(out[:min(available, int64(len(out)))], offset)
		}
		if available < -(512<<10) || time.Now().After(deadline) {
			return 0, nil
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
		case <-time.After(12 * time.Millisecond):
		}
	}
}
