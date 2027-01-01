package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"net/http"
	"strings"
	"time"

	"douyin/internal/diag"
)

const prefixBytes = 1536 << 10

type videoPrefix struct {
	data    []byte
	total   int64
	etag    string
	expires time.Time
}

func (p *mediaProxy) prefetch(ctx context.Context, address string) (string, error) {
	local, err := p.register(address)
	if err != nil {
		return "", err
	}
	ctx, cancel := context.WithTimeout(ctx, 8*time.Second)
	defer cancel()

	// A swipe back and a speculative preload can request the same URL.
	// Share only identical unexpired prefixes. A cancelled owner releases its
	// waiters; each retry still has its own deadline and cancellation signal.
	for {
		if err := ctx.Err(); err != nil {
			return "", err
		}
		p.mu.Lock()
		if hit := p.prefixes[address]; hit != nil && time.Now().Before(hit.expires) {
			p.mu.Unlock()
			return local, nil
		}
		if pending := p.prefetching[address]; pending != nil {
			p.mu.Unlock()
			select {
			case <-ctx.Done():
				return "", ctx.Err()
			case <-pending:
				continue
			}
		}
		if p.prefetching == nil {
			p.prefetching = make(map[string]chan struct{})
		}
		p.prefetching[address] = make(chan struct{})
		p.mu.Unlock()
		break
	}
	defer func() {
		p.mu.Lock()
		close(p.prefetching[address])
		delete(p.prefetching, address)
		p.mu.Unlock()
	}()
	resp, err := p.videoRange(ctx, address, 0, prefixBytes-1, "")
	if err != nil {
		return "", err
	}
	defer resp.Body.Close()
	var end, total int64
	if resp.StatusCode == 206 {
		if n, err := fmt.Sscanf(resp.Header.Get("Content-Range"), "bytes 0-%d/%d", &end, &total); err != nil || n != 2 || end < 0 || end >= prefixBytes || end >= total {
			return "", errors.New("无效的视频范围")
		}
	} else if resp.StatusCode == 200 && resp.ContentLength > 0 && resp.ContentLength <= prefixBytes {
		total = resp.ContentLength
		end = total - 1
	} else {
		return "", errors.New("视频不支持分段预读")
	}
	data := make([]byte, end+1)
	if _, err = io.ReadFull(resp.Body, data); err != nil {
		return "", err
	}
	if err = ctx.Err(); err != nil {
		return "", err
	}
	tag := resp.Header.Get("ETag")
	if strings.HasPrefix(tag, "W/") {
		tag = ""
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	// Two upcoming clips and the currently playing clip. Active readers
	// keep their own reference when an entry is evicted.
	now := time.Now()
	if p.prefixes == nil {
		p.prefixes = make(map[string]*videoPrefix)
	}
	oldest := ""
	for key, v := range p.prefixes {
		if now.After(v.expires) {
			delete(p.prefixes, key)
			continue
		}
		if oldest == "" || v.expires.Before(p.prefixes[oldest].expires) {
			oldest = key
		}
	}
	if len(p.prefixes) >= 3 {
		delete(p.prefixes, oldest)
	}
	p.prefixes[address] = &videoPrefix{data, total, tag, now.Add(3 * time.Minute)}
	return local, nil
}

func (p *mediaProxy) videoRange(ctx context.Context, address string, start, end int64, tag string) (*http.Response, error) {
	req, err := http.NewRequestWithContext(ctx, "GET", address, nil)
	if err != nil {
		return nil, err
	}
	mediaHeaders(req)
	if end < 0 {
		req.Header.Set("Range", fmt.Sprintf("bytes=%d-", start))
	} else {
		req.Header.Set("Range", fmt.Sprintf("bytes=%d-%d", start, end))
	}
	if tag != "" {
		req.Header.Set("If-Range", tag)
	}
	return diag.Media("range", p.client, req)
}

// ServeContent handles HEAD, byte ranges and seeks. Open a CDN connection
// only for bytes that the local prefix does not already contain.
type prefixReader struct {
	buffer *vodBuffer
	*videoPrefix
	proxy   *mediaProxy
	ctx     context.Context
	address string
	offset  int64
	retries int
	tail    io.ReadCloser
	flush   func()
}

func (r *prefixReader) closeTail() {
	if r.tail != nil {
		r.tail.Close()
		r.tail = nil
	}
}
func (r *prefixReader) Seek(pos int64, whence int) (int64, error) {
	switch whence {
	case io.SeekStart:
	case io.SeekCurrent:
		pos += r.offset
	case io.SeekEnd:
		pos += r.total
	default:
		return 0, errors.New("invalid seek")
	}
	if pos < 0 {
		return 0, errors.New("invalid offset")
	}
	if pos != r.offset {
		r.closeTail()
		r.offset = pos
	}
	return pos, nil
}
func (r *prefixReader) Read(b []byte) (int, error) {
	if r.offset >= r.total {
		return 0, io.EOF
	}
	if r.offset < int64(len(r.data)) {
		n := copy(b, r.data[r.offset:])
		r.offset += int64(n)
		return n, nil
	}
	if r.buffer != nil && r.tail == nil {
		n, err := r.buffer.read(r.ctx, r.offset, b)
		if err != nil && r.ctx.Err() == nil {
			diag.Stream("cache.read_error", r.offset, r.total)
		}
		if n > 0 || err != nil {
			r.offset += int64(n)
			return n, err
		}
	}
	for {
		n, err := r.readTail(b)
		if err == nil || r.offset >= r.total || r.ctx.Err() != nil {
			return n, err
		}
		r.closeTail()
		diag.Stream("media.interrupted", r.offset, r.total)
		if r.retries >= 2 || errors.Is(err, errMediaChanged) {
			if err == io.EOF {
				err = io.ErrUnexpectedEOF
			}
			return n, err
		}
		r.retries++
		diag.Stream("media.resume", r.offset, r.total)
		if n > 0 {
			return n, nil
		}
		select {
		case <-r.ctx.Done():
			return 0, r.ctx.Err()
		case <-time.After(150 * time.Millisecond):
		}
	}
}

var errMediaChanged = errors.New("视频内容已变化")

func (r *prefixReader) readTail(b []byte) (int, error) {
	if r.tail == nil {
		if r.flush != nil {
			r.flush()
		}
		resp, err := r.proxy.videoRange(r.ctx, r.address, r.offset, r.total-1, r.etag)
		if err != nil {
			return 0, err
		}
		expected := fmt.Sprintf("bytes %d-%d/%d", r.offset, r.total-1, r.total)
		if resp.StatusCode != 206 || resp.Header.Get("Content-Range") != expected ||
			resp.ContentLength >= 0 && resp.ContentLength != r.total-r.offset ||
			r.etag != "" && resp.Header.Get("ETag") != "" && r.etag != resp.Header.Get("ETag") {
			resp.Body.Close()
			return 0, errMediaChanged
		}
		r.tail = resp.Body
	}
	n, err := r.tail.Read(b)
	r.offset += int64(n)
	return n, err
}
