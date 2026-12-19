//go:build cgo

package main

/*
#include <stdlib.h>
*/
import "C"
import "unsafe"

//export muse_box_version
func muse_box_version() *C.char {
	return C.CString(versionString())
}

//export muse_box_start
func muse_box_start(configJSON *C.char, errOut **C.char) C.longlong {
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
	_ = stopInstance(int64(handle))
}

//export muse_box_stop_all
func muse_box_stop_all() {
	stopAllInstances()
}

//export muse_box_free
func muse_box_free(ptr *C.char) {
	if ptr != nil {
		C.free(unsafe.Pointer(ptr))
	}
}

func main() {}
