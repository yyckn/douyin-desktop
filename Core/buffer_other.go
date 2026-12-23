//go:build !windows

package main

import "os"

func bufferSpaceAvailable(_ *os.File) bool { return true }
func newBufferFile() (*os.File, error)     { return os.CreateTemp("", "MyDouyin-*.tmp") }
