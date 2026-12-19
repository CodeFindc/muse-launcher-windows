//go:build cgo

package main

/*
#include <stdlib.h>
*/
import "C"
import (
	"fmt"
	"unsafe"
)

//export muse_box_version
func muse_box_version() (ret *C.char) {
	defer func() {
		if r := recover(); r != nil {
			ret = C.CString("unknown")
		}
	}()
	return C.CString(versionString())
}

//export muse_box_start
func muse_box_start(configJSON *C.char, errOut **C.char) (ret C.longlong) {
	defer func() {
		if r := recover(); r != nil {
			if errOut != nil {
				*errOut = C.CString(fmt.Sprintf("muse_box panic: %v", r))
			}
			ret = 0
		}
	}()
	if errOut != nil {
		*errOut = nil
	}
	if configJSON == nil {
		if errOut != nil {
			*errOut = C.CString("config json is null")
		}
		return 0
	}
	id, err := startInstance(C.GoString(configJSON))
	if err != nil {
		if errOut != nil {
			*errOut = C.CString(err.Error())
		}
		return 0
	}
	return C.longlong(id)
}

//export muse_box_stop
func muse_box_stop(handle C.longlong) {
	defer func() { _ = recover() }()
	_ = stopInstance(int64(handle))
}

//export muse_box_stop_all
func muse_box_stop_all() {
	defer func() { _ = recover() }()
	stopAllInstances()
}

//export muse_box_free
func muse_box_free(ptr *C.char) {
	defer func() { _ = recover() }()
	if ptr != nil {
		C.free(unsafe.Pointer(ptr))
	}
}

func main() {}
