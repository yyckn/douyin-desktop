package main

import (
	"bytes"
	"context"
	"errors"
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
	ctx            context.Context
	cancel         context.CancelFunc
	file           *os.File
	ready          chan struct{}
	meta           *videoPrefix
	written        atomic.Int64
	done           chan struct{}
	play           int64
	sequentialOnly atomic.Bool
	suffix         []byte
	fetching       chan struct{}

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
	return p.startPlaybackBuffer(address, 0)
}

func (b *vodBuffer) log(event string, offset, total int64) {
	diag.PlayStream(event, offset, total, b.play)
}

func (p *mediaProxy) startPlaybackBuffer(address string, play int64) (string, error) {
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
	b := &vodBuffer{ctx: ctx, cancel: cancel, file: file, play: play, ready: make(chan struct{}), done: make(chan struct{})}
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

type bufferProgress struct {
	Fraction   float64
	Sequential bool
}

func (p *mediaProxy) bufferProgress(local string) bufferProgress {
	p.mu.RLock()
	b := p.buffers[strings.TrimPrefix(local, "http://"+p.host)]
	p.mu.RUnlock()
	if b == nil {
		return bufferProgress{Fraction: -1}
	}
	select {
	case <-b.ready:
	default:
		return bufferProgress{}
	}
	if b.meta == nil {
		return bufferProgress{Fraction: -1}
	}
	n := b.written.Load()
	if n >= b.meta.total {
		return bufferProgress{Fraction: 1}
	}
	select {
	case <-b.done:
		if b.written.Load() >= b.meta.total {
			return bufferProgress{Fraction: 1}
		}
		return bufferProgress{Fraction: -1}
	default:
		return bufferProgress{Fraction: float64(n) / float64(b.meta.total), Sequential: b.sequentialOnly.Load()}
	}
}

func (p *mediaProxy) bufferStatus(local string, stop bool) float64 {
	if !stop {
		return p.bufferProgress(local).Fraction
	}
	p.mu.Lock()
	key := strings.TrimPrefix(local, "http://"+p.host)
	b := p.buffers[key]
	delete(p.buffers, key)
	p.mu.Unlock()
	if b != nil {
		b.close()
	}
	return -1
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
			b.log("cache.incomplete", b.written.Load(), b.meta.total)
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
			b.log("media.resume", b.written.Load(), b.meta.total)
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
				b.log("media.full_retry", b.written.Load(), b.meta.total)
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
		limit, size, ok := partialRange(resp, offset)
		start, last, total = offset, limit-1, size
		if !ok || full {
			b.log("cache.range_invalid", offset, total)
			return false
		}
	} else if resp.StatusCode != http.StatusOK {
		return false
	}
	if etag != "" && resp.Header.Get("ETag") != "" && resp.Header.Get("ETag") != etag {
		b.log("cache.tag_changed", offset, total)
		return false
	}
	if resp.StatusCode == http.StatusOK && total < 0 && b.meta != nil {
		total = b.meta.total
		last = total - 1
	}
	if total <= 0 || b.meta != nil && total != b.meta.total || resp.ContentLength >= 0 && resp.ContentLength != last-start+1 {
		b.log("cache.size_invalid", offset, total)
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
				b.log("cache.prefix_changed", offset, total)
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
				b.log("media.interrupted", offset, total)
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
		if available < -(512<<10) && !b.sequentialOnly.Load() {
			return 0, nil
		}
		b.waitMu.Lock()
		// Recheck under the notification lock to avoid missing a write.
		if b.written.Load() > offset {
			b.waitMu.Unlock()
			continue
		}
		if b.meta != nil && len(b.suffix) > 0 && offset >= b.meta.total-int64(len(b.suffix)) && offset < b.meta.total {
			data := b.suffix
			b.waitMu.Unlock()
			return copy(out, data[offset-(b.meta.total-int64(len(data))):]), nil
		}
		if b.progress == nil {
			b.progress = make(chan struct{})
		}
		progress := b.progress
		b.waitMu.Unlock()
		if deadline == nil {
			wait := 2 * time.Second
			if b.sequentialOnly.Load() {
				wait = 6 * time.Second
			}
			deadline = time.NewTimer(wait)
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
			if b.sequentialOnly.Load() {
				// Only abandon the shared download if it actually stops.
				deadline.Reset(6 * time.Second)
			}
		}
	}
}

// MP4 demuxers often ask for the last few KiB and then seek back to the
// beginning of the index. Share one bounded, lazy suffix per active buffer.
// Never add non-contiguous bytes to the progress counter or the disk prefix.
const suffixBytes = 1 << 20

func (b *vodBuffer) suffixRead(r *prefixReader, out []byte) (int, error) {
	for {
		if b.ctx.Err() != nil {
			return 0, io.ErrClosedPipe
		}
		if err := r.ctx.Err(); err != nil {
			return 0, err
		}
		b.waitMu.Lock()
		need := r.total - r.offset
		if int64(len(b.suffix)) >= need {
			data := b.suffix
			b.waitMu.Unlock()
			return copy(out, data[int64(len(data))-need:]), nil
		}
		if b.sequentialOnly.Load() {
			b.waitMu.Unlock()
			return 0, errRangeIgnored
		}
		if active := b.fetching; active != nil {
			b.waitMu.Unlock()
			select {
			case <-b.ctx.Done():
				return 0, io.ErrClosedPipe
			case <-r.ctx.Done():
				return 0, r.ctx.Err()
			case <-active:
				continue
			}
		}
		b.fetching = make(chan struct{})
		b.waitMu.Unlock()

		// Use a separate reader so the normal retry, ETag and segment checks
		// also apply to the suffix. No recursive cache lookup.
		ctx, cancel := context.WithTimeout(r.ctx, 4*time.Second)
		stop := context.AfterFunc(b.ctx, cancel)
		end := prefixReader{videoPrefix: r.videoPrefix, proxy: r.proxy, ctx: ctx, address: r.address, offset: r.total - suffixBytes}
		data := make([]byte, suffixBytes)
		// If the CDN caps ranges below the requested position, do not
		// serially fetch hundreds of irrelevant segments before the index.
		n, err := end.Read(data)
		if err == nil && end.tailEnd < r.offset {
			end.closeTail()
			end.offset = r.offset
			data = data[:need]
			n = 0
		}
		if err == nil {
			_, err = io.ReadFull(&end, data[n:])
		}
		end.closeTail()
		stop()
		cancel()
		b.waitMu.Lock()
		if err == nil {
			b.suffix = data
		} else if errors.Is(err, errRangeIgnored) {
			b.sequentialOnly.Store(true)
		}
		close(b.fetching)
		b.fetching = nil
		b.waitMu.Unlock()
		if err != nil {
			if errors.Is(err, errRangeIgnored) {
				b.log("cache.sequential", r.offset, r.total)
			}
			return 0, err
		}
		b.log("cache.suffix", r.total-int64(len(data)), r.total)
	}
}
