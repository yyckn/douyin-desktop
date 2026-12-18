package dy

import (
	"encoding/json"
	"fmt"
	"net/url"
	"strings"
)

type CollectFolder struct {
	ID    string `json:"collects_id_str"`
	Name  string `json:"collects_name"`
	Cover struct {
		URLs []string `json:"url_list"`
	} `json:"collects_cover"`
}

type collectFolderPage struct {
	Code    *int            `json:"status_code"`
	Folders []CollectFolder `json:"collects_list"`
	Cursor  json.Number     `json:"cursor"`
	More    json.RawMessage `json:"has_more"`
}

func (p collectFolderPage) code() int {
	if p.Code == nil {
		return 0 // checked separately to distinguish a missing status from success
	}
	return *p.Code
}

func (c *Client) CollectFolders() ([]CollectFolder, error) {
	const path = "/aweme/v1/web/collects/list/"
	var folders []CollectFolder
	seen := map[string]bool{}
	for cursor := "0"; ; {
		q := url.Values{"cursor": {cursor}, "count": {"20"}}
		var r collectFolderPage
		err := c.accountList(path, q.Encode(), "", &r)
		if r.code() == 8 {
			return nil, ErrNeedLogin
		}
		if err != nil {
			return nil, fmt.Errorf("读取收藏夹：%w", err)
		}
		if r.Code == nil {
			return nil, fmt.Errorf("读取收藏夹：抖音响应缺少状态码")
		}
		for _, folder := range r.Folders {
			if folder.ID != "" && folder.Name != "" && !seen[folder.ID] {
				folders = append(folders, folder)
				seen[folder.ID] = true
			}
		}
		if string(r.More) != "1" && string(r.More) != "true" {
			return folders, nil
		}
		if r.Cursor.String() == "" || r.Cursor.String() == cursor {
			return nil, fmt.Errorf("读取收藏夹：抖音没有返回下一页")
		}
		cursor = r.Cursor.String()
	}
}

func (c *Client) CreateCollectFolder(name string, public bool) (CollectFolder, error) {
	q := url.Values{"action": {"1"}, "collects_name": {name}, "secret": {fmt.Sprint(b2i(!public))}}
	// A lost response to creation must not create a second folder on retry.
	b, err := c.sendResult(writeHost+"/aweme/v1/web/collects/maintain/", q.Encode(), "", form, 1, true, true)
	if err != nil {
		return CollectFolder{}, fmt.Errorf("创建收藏夹：%w", err)
	}
	var r struct {
		Folder CollectFolder `json:"collects_info"`
	}
	if err := json.Unmarshal(b, &r); err != nil {
		return CollectFolder{}, err
	}
	if r.Folder.ID == "" {
		return CollectFolder{}, fmt.Errorf("抖音未返回新收藏夹的 ID")
	}
	if r.Folder.Name == "" {
		r.Folder.Name = name
	}
	return r.Folder, nil
}

// PutInCollectFolder sends the destination and the full selection, as the web picker does.
func (c *Client) PutInCollectFolder(id string, folder CollectFolder, selected []string) error {
	q := url.Values{
		"item_ids":             {id},
		"item_type":            {"2"},
		"to_collects_id":       {folder.ID},
		"collects_name":        {folder.Name},
		"update_collects_sort": {"true"},
	}
	query := q.Encode()
	var selection strings.Builder
	for _, id := range selected {
		selection.WriteString("&move_collects_list=")
		selection.WriteString(url.QueryEscape(id))
	}
	// A rejected or ambiguous move must not be submitted again automatically.
	return c.send("/aweme/v1/web/collects/video/move/", query+selection.String(), "", form, 1)
}
