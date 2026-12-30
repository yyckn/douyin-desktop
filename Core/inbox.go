package main

import (
	"bytes"
	"crypto/sha256"
	"errors"
	"fmt"
	"image"
	_ "image/gif"
	_ "image/jpeg"
	_ "image/png"
	"io"
	"os"
	"path/filepath"
	"strings"
	"sync"

	"douyin/internal/dy"
)

type inbox struct {
	mu       sync.RWMutex
	chats    map[string]dy.Chat
	pictures map[string]*dy.DMPicture
	stickers map[string]dy.DMSticker
}

type conversation struct {
	Spark    *dy.Spark
	ID       string
	Group    bool
	Pinned   bool
	PinnedAt uint64
	Peer     dy.User
	Msgs     []dy.Message
}

func (i *inbox) clear() {
	i.mu.Lock()
	defer i.mu.Unlock()
	i.chats = nil
	i.pictures = nil
	i.stickers = nil
}

func (i *inbox) fetch(c *dy.Client) ([]conversation, error) {
	chats, err := c.Chats()
	if err != nil {
		return nil, err
	}
	out := make([]conversation, 0, len(chats))
	index := make(map[string]dy.Chat, len(chats))
	pictures := make(map[string]*dy.DMPicture)
	for _, ch := range chats {
		out = append(out, conversation{Spark: ch.Spark, ID: ch.ID, Group: ch.Group, Pinned: ch.Pinned, PinnedAt: ch.PinnedAt, Peer: ch.Peer, Msgs: ch.Msgs})
		for _, m := range ch.Msgs {
			if p := m.Picture; p != nil {
				pictures[p.ID] = p
			}
		}
		ch.Msgs = nil
		index[ch.ID] = ch
	}
	i.mu.Lock()
	i.chats = index
	i.pictures = pictures
	i.mu.Unlock()
	return out, nil
}

func (i *inbox) picture(c *dy.Client, a args) ([]byte, error) {
	i.mu.RLock()
	p := i.pictures[a.ID]
	i.mu.RUnlock()
	if p == nil {
		return nil, errors.New("请刷新会话后重试")
	}
	return p.Load(c.Image, a.Full)
}

func (i *inbox) catalog(c *dy.Client, a args) (any, error) {
	if a.Tab < 1 || a.Tab > 3 {
		return nil, errors.New("无效的表情分组")
	}
	items, n, err := c.DMStickers(dy.StickerTab(a.Tab), a.Cursor)
	if err != nil {
		return nil, err
	}
	out := make([]map[string]string, 0, len(items))
	i.mu.Lock()
	defer i.mu.Unlock()
	if i.stickers == nil || len(i.stickers) > 4096 {
		i.stickers = make(map[string]dy.DMSticker)
	}
	for _, s := range items {
		id := fmt.Sprintf("%x", sha256.Sum256([]byte(fmt.Sprintf("%d:%s:%s", a.Tab, s.Name, s.Preview()))))
		i.stickers[id] = s
		out = append(out, map[string]string{"id": id, "name": s.Name, "url": s.Preview()})
	}
	return map[string]any{"items": out, "next": n}, nil
}

func (i *inbox) sticker(id string) (*dy.DMSticker, error) {
	i.mu.RLock()
	v, ok := i.stickers[id]
	i.mu.RUnlock()
	if !ok {
		return nil, errors.New("表情已过期，请重新选择")
	}
	return &v, nil
}

func localFile(path string) bool {
	return filepath.IsAbs(path) && len(filepath.VolumeName(path)) == 2 && !strings.Contains(path[2:], ":")
}

func (i *inbox) send(c *dy.Client, method string, a args) (dy.Message, error) {
	i.mu.RLock()
	ch, ok := i.chats[a.ID]
	i.mu.RUnlock()
	if !ok {
		return dy.Message{}, errors.New("请刷新私信后重新选择会话")
	}
	if method == "senddirectmessage" {
		return c.SendDirectMessage(ch, a.Text)
	}
	var attachment *dy.DMAttachment
	if a.StickerID != "" {
		v, err := i.sticker(a.StickerID)
		if err != nil {
			return dy.Message{}, err
		}
		attachment = v.Attachment()
	} else {
		if a.Path != "" && !localFile(a.Path) {
			return dy.Message{}, errors.New("请选择本地文件")
		}
		if len(a.Data) > 16<<20 {
			return dy.Message{}, errors.New("剪贴板图片不能超过 16 MB")
		}
		var err error
		attachment, err = dy.DMFile(a.Path, a.Data)
		if err != nil {
			return dy.Message{}, err
		}
	}
	msg, err := c.SendAttachment(ch, attachment, nil)
	if err == nil && attachment.IsImage() && attachment.Size <= 16<<20 {
		if p := attachment.LocalPicture(); p != nil {
			i.mu.Lock()
			if i.pictures == nil {
				i.pictures = make(map[string]*dy.DMPicture)
			}
			i.pictures[p.ID] = p
			i.mu.Unlock()
			msg.Picture = p
		}
	}
	return msg, err
}

func (s *server) publish(a args) (dy.Comment, error) {
	req := dy.PublishCommentReq{VideoID: a.ID, Text: a.Text, ReplyID: a.ReplyID, ReplyToReplyID: a.ReplyToReplyID, Mentions: a.Mentions}
	if a.StickerID != "" {
		v, err := s.inbox.sticker(a.StickerID)
		if err != nil {
			return dy.Comment{}, err
		}
		req.Sticker = v
	} else if len(a.Data) > 0 || a.Path != "" {
		data := a.Data
		name := "clipboard.png"
		if a.Path != "" {
			if !localFile(a.Path) {
				return dy.Comment{}, errors.New("请选择本地图片")
			}
			file, err := os.Open(a.Path)
			if err != nil {
				return dy.Comment{}, errors.New("无法打开图片")
			}
			defer file.Close()
			data, err = io.ReadAll(io.LimitReader(file, dy.MaxCommentImageBytes+1))
			if err != nil {
				return dy.Comment{}, errors.New("读取图片失败")
			}
			name = filepath.Base(a.Path)
		} else {
			req.Pasted = true
		}
		if len(data) > dy.MaxCommentImageBytes {
			return dy.Comment{}, errors.New("评论图片不能超过 10 MB")
		}
		cfg, format, err := image.DecodeConfig(bytes.NewReader(data))
		if err != nil {
			return dy.Comment{}, errors.New("请选择 JPG、PNG 或 GIF 图片")
		}
		me, err := s.client.Self()
		if err != nil {
			return dy.Comment{}, err
		}
		pic, err := s.client.UploadCommentImage(data, name, me.UID, dy.CommentImage{Width: cfg.Width, Height: cfg.Height, Format: format})
		if err != nil {
			return dy.Comment{}, err
		}
		req.Image = &pic
	}
	return s.client.PublishComment(req)
}

func (i *inbox) pin(c *dy.Client, a args) (uint64, error) {
	i.mu.RLock()
	ch, ok := i.chats[a.ID]
	i.mu.RUnlock()
	if !ok {
		return 0, errors.New("请刷新私信后重新选择会话")
	}
	return c.PinChat(ch, a.On)
}
