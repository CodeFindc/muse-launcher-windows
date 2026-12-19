package main

import (
	"fmt"
	"net"
	"testing"
	"time"
)

func TestStartAndStopLoopbackInstance(t *testing.T) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("allocate port: %v", err)
	}
	port := ln.Addr().(*net.TCPAddr).Port
	_ = ln.Close()

	cfg := fmt.Sprintf(`{
		"log":{"level":"warn","timestamp":false},
		"inbounds":[{"type":"mixed","tag":"mixed-in","listen":"127.0.0.1","listen_port":%d}],
		"outbounds":[{"type":"direct","tag":"direct"}],
		"route":{"final":"direct"}
	}`, port)

	handle, err := startInstance(cfg)
	if err != nil {
		t.Fatalf("startInstance failed: %v", err)
	}
	if handle <= 0 {
		t.Fatalf("expected positive handle, got %d", handle)
	}
	defer stopInstance(handle)

	conn, err := net.DialTimeout("tcp", fmt.Sprintf("127.0.0.1:%d", port), 2*time.Second)
	if err != nil {
		t.Fatalf("mixed inbound did not listen on port %d: %v", port, err)
	}
	_ = conn.Close()

	if err := stopInstance(handle); err != nil {
		t.Fatalf("stopInstance failed: %v", err)
	}
	// Idempotent second stop
	if err := stopInstance(handle); err != nil {
		t.Fatalf("second stopInstance failed: %v", err)
	}
}
