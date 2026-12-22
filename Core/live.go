package main

import (
	"context"
	"encoding/json"
	"errors"
	"sync"
	"time"

	"douyin/internal/dy"
)

// The guest API omits the HTTP cursor. Keep just one read-only WebSocket
// while the user is actually looking at a room's messages.
type guestStream struct {
	roomID   string
	stop     context.CancelFunc
	mu       sync.Mutex
	messages []dy.LiveMessage
	expires  *time.Timer
}

func (g *guestStream) add(batch []dy.LiveMessage) {
	g.mu.Lock()
	defer g.mu.Unlock()
	g.messages = append(g.messages, batch...)
	if len(g.messages) > 256 {
		g.messages = g.messages[len(g.messages)-256:]
	}
}

func (s *server) liveMessages(ctx context.Context, room dy.Live) ([]dy.LiveMessage, error) {
	if s.client.SignedIn() {
		return s.live.get(ctx, s.client, room)
	}
	return s.guestMessages(ctx, room)
}

// Preview is explicitly read-only, even when the rest of the app is signed in.
func (s *server) guestMessages(ctx context.Context, room dy.Live) ([]dy.LiveMessage, error) {
	if room.RoomID == "" {
		return nil, errors.New("直播间还没准备好")
	}
	s.guestMu.Lock()
	defer s.guestMu.Unlock()
	g := s.guest
	if g == nil || g.roomID != room.RoomID {
		if g != nil {
			g.expires.Stop()
			g.stop()
			s.guest = nil
		}
		connCtx, cancel := context.WithCancel(context.Background())
		g = &guestStream{roomID: room.RoomID, stop: cancel}
		detach := context.AfterFunc(ctx, cancel)
		cfg := dy.LiveWSConfig{RoomID: room.RoomID, WebRID: room.WebRID,
			Sign: func(call context.Context, _, _, stub string) (string, error) {
				raw, err := s.invoke(call, "LiveSDK", map[string]string{"stub": stub})
				if err != nil {
					return "", err
				}
				var sig string
				err = json.Unmarshal(raw, &sig)
				return sig, err
			}}
		_, err := s.client.LiveConnectWS(connCtx, cfg, g.add)
		detach()
		if err != nil || ctx.Err() != nil {
			cancel()
			if ctx.Err() != nil {
				return nil, ctx.Err()
			}
			return nil, errors.New("暂时无法连接直播消息，可关闭评论后重试")
		}
		s.guest = g
	}
	if g.expires != nil {
		g.expires.Stop()
	}
	// A lost UI request or navigation must not leave a background socket.
	var timer *time.Timer
	timer = time.AfterFunc(8*time.Second, func() {
		s.guestMu.Lock()
		defer s.guestMu.Unlock()
		if s.guest == g && g.expires == timer {
			g.stop()
			s.guest = nil
		}
	})
	g.expires = timer
	g.mu.Lock()
	defer g.mu.Unlock()
	messages := g.messages
	g.messages = nil
	return messages, nil
}

func (s *server) stopGuest() {
	s.guestMu.Lock()
	defer s.guestMu.Unlock()
	if g := s.guest; g != nil {
		g.expires.Stop()
		g.stop()
		s.guest = nil
	}
}
