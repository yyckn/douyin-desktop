package main

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"net/http"
	"strconv"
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
	if start < 0 {
		req.Header.Set("Range", fmt.Sprintf("bytes=%d", start)) // suffix: bytes=-length
	} else if end < 0 {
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
	proxy     *mediaProxy
	ctx       context.Context
	address   string
	offset    int64
	retries   int
	tail      io.ReadCloser
	tailEnd   int64 // exclusive; a valid 206 need not run to EOF
	tinyParts int
	openEnded bool
	flush     func()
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
		r.retries, r.tinyParts = 0, 0
		r.offset = pos
	}
	return pos, nil
}
func (r *prefixReader) Read(b []byte) (int, error) {
	if len(b) == 0 {
		return 0, nil
	}
	if err := r.ctx.Err(); err != nil {
		return 0, err
	}
	if r.offset >= r.total {
		return 0, io.EOF
	}
	if r.offset < int64(len(r.data)) {
		n := copy(b, r.data[r.offset:])
		r.offset += int64(n)
		return n, nil
	}
	if r.buffer != nil && r.tail == nil {
		if r.buffer.ctx.Err() != nil {
			return 0, io.ErrClosedPipe
		}
		n, err := r.buffer.read(r.ctx, r.offset, b)
		if err != nil && r.ctx.Err() == nil {
			r.log("cache.read_error")
		}
		if n > 0 || err != nil {
			r.offset += int64(n)
			return n, err
		}
	}
	if r.buffer != nil && r.tail == nil && r.total > 2*suffixBytes && r.total-r.offset <= suffixBytes {
		if r.flush != nil {
			r.flush()
		}
		n, err := r.buffer.suffixRead(r, b)
		if !errors.Is(err, errRangeIgnored) {
			r.offset += int64(n)
			return n, err
		}
	}
	for {
		if r.buffer != nil && r.buffer.sequentialOnly.Load() {
			n, err := r.buffer.read(r.ctx, r.offset, b)
			r.offset += int64(n)
			if err == nil && n == 0 {
				err = io.ErrUnexpectedEOF
			}
			return n, err
		}
		n, err := r.readTail(b)
		if err == nil || r.offset >= r.total || r.ctx.Err() != nil {
			return n, err
		}
		r.closeTail()
		if errors.Is(err, errRangeIgnored) {
			if r.buffer == nil {
				return n, err
			}
			r.buffer.sequentialOnly.Store(true)
			r.log("cache.sequential")
			continue
		}
		r.log("media.interrupted")
		if r.retries >= 2 || errors.Is(err, errMediaChanged) {
			if err == io.EOF {
				err = io.ErrUnexpectedEOF
			}
			return n, err
		}
		r.retries++
		r.log("media.resume")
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

var errRangeIgnored = errors.New("视频源只支持顺序读取")

func (r *prefixReader) log(event string) {
	if r.buffer != nil {
		r.buffer.log(event, r.offset, r.total)
		return
	}
	diag.Stream(event, r.offset, r.total)
}

// Validate before exposing any bytes to the demuxer. Check both endpoints,
// complete object size and representation, not just the HTTP status.
func partialRange(resp *http.Response, offset int64) (end, total int64, valid bool) {
	unit, data, ok := strings.Cut(resp.Header.Get("Content-Range"), " ")
	if !ok || !strings.EqualFold(unit, "bytes") {
		return 0, 0, false
	}
	part, size, ok := strings.Cut(data, "/")
	first, last, dash := strings.Cut(part, "-")
	start, e1 := strconv.ParseUint(first, 10, 63)
	final, e2 := strconv.ParseUint(last, 10, 63)
	length, e3 := strconv.ParseUint(size, 10, 63)
	return int64(final + 1), int64(length), ok && dash &&
		e1 == nil && e2 == nil && e3 == nil && int64(start) == offset && final >= start && final < length &&
		(resp.ContentLength < 0 || resp.ContentLength == int64(final-start+1))
}

func (r *prefixReader) openPart() error {
	suffix := false
	for {
		end := r.total - 1
		if r.openEnded {
			end = -1
		}
		start := r.offset
		if suffix {
			start -= r.total
		}
		resp, err := r.proxy.videoRange(r.ctx, r.address, start, end, r.etag)
		if err != nil {
			return err
		}
		tag := resp.Header.Get("ETag")
		if r.etag != "" && tag != "" && r.etag != tag {
			resp.Body.Close()
			return errMediaChanged
		}
		switch resp.StatusCode {
		case http.StatusPartialContent:
			limit, total, ok := partialRange(resp, r.offset)
			if !ok || total != r.total {
				resp.Body.Close()
				return errMediaChanged
			}
			// Do not spin indefinitely on an upstream sending one byte per request.
			if limit-r.offset < 4096 && limit != r.total {
				r.tinyParts++
				if r.tinyParts > 8 {
					resp.Body.Close()
					return errMediaChanged
				}
			} else {
				r.tinyParts = 0
			}
			r.tailEnd = limit
		case http.StatusOK:
			// Some servers return a full 200 for an explicit end. Never
			// throw away hundreds of MB just to read the MP4 index.
			if resp.ContentLength >= 0 && resp.ContentLength != r.total {
				resp.Body.Close()
				return errMediaChanged
			}
			if r.offset > 0 {
				if r.offset > int64(len(r.data)) || r.offset > prefixBytes {
					resp.Body.Close()
					if !r.openEnded {
						r.openEnded = true
						continue
					}
					if !suffix && r.total-r.offset <= suffixBytes {
						suffix = true
						continue
					}
					return errRangeIgnored
				}
				// Only a verified warm prefix may be joined to this body.
				prefix := make([]byte, r.offset)
				if _, err = io.ReadFull(resp.Body, prefix); err != nil || !bytes.Equal(prefix, r.data[:r.offset]) {
					resp.Body.Close()
					return errMediaChanged
				}
			}
			r.tailEnd = r.total
		default:
			resp.Body.Close()
			return errMediaChanged
		}
		r.tail = resp.Body
		return nil
	}
}

func (r *prefixReader) readTail(b []byte) (int, error) {
	if r.tail == nil {
		if r.flush != nil {
			r.flush()
		}
		if err := r.openPart(); err != nil {
			return 0, err
		}
	}
	n, err := r.tail.Read(b[:min(int64(len(b)), r.tailEnd-r.offset)])
	r.offset += int64(n)
	if r.offset == r.tailEnd {
		r.closeTail()
		// A segment boundary is not EOF. Open the next range lazily.
		return n, nil
	}
	if n == 0 && err == nil {
		err = io.ErrNoProgress
	}
	return n, err
}
