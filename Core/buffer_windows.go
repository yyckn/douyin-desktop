package main

import (
	"crypto/rand"
	"errors"
	"golang.org/x/sys/windows"
	"os"
	"path/filepath"
)

func bufferSpaceAvailable(_ *os.File) bool {
	path, err := windows.UTF16PtrFromString(os.TempDir())
	var free uint64
	return err == nil && windows.GetDiskFreeSpaceEx(path, &free, nil, nil) == nil && free > 512<<20
}

func newBufferFile() (*os.File, error) {
	if !bufferSpaceAvailable(nil) {
		return nil, errors.New("视频缓存空间不足")
	}
	name := filepath.Join(os.TempDir(), "MyDouyin-"+rand.Text()+".tmp")
	path, err := windows.UTF16PtrFromString(name)
	if err != nil {
		return nil, err
	}
	handle, err := windows.CreateFile(path, windows.GENERIC_READ|windows.GENERIC_WRITE|windows.DELETE, 0, nil, windows.CREATE_NEW, windows.FILE_ATTRIBUTE_NORMAL|windows.FILE_FLAG_DELETE_ON_CLOSE, 0)
	if err != nil {
		return nil, err
	}
	return os.NewFile(uintptr(handle), name), nil
}
