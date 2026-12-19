package main

import (
	"context"
	"errors"
	"io"
	runtimeDebug "runtime/debug"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	box "github.com/sagernet/sing-box"
	C "github.com/sagernet/sing-box/constant"
	"github.com/sagernet/sing-box/experimental/deprecated"
	"github.com/sagernet/sing-box/include"
	"github.com/sagernet/sing-box/log"
	"github.com/sagernet/sing-box/option"
	E "github.com/sagernet/sing/common/exceptions"
	"github.com/sagernet/sing/common/json"
	"github.com/sagernet/sing/service"
)

type bridgeEntry struct {
	instance *box.Box
	cancel   context.CancelFunc
}

var (
	bridgeMu     sync.Mutex
	bridgeMap    = make(map[int64]*bridgeEntry)
	bridgeNextID atomic.Int64
	initOnce     sync.Once
	baseCtx      context.Context
)

func getBaseContext() context.Context {
	initOnce.Do(func() {
		logFactory := log.NewDefaultFactory(
			context.Background(),
			log.Formatter{BaseTime: time.Now(), DisableColors: true},
			io.Discard,
			"",
			nil,
			false,
		)
		_ = logFactory.Start()
		log.SetStdLogger(logFactory.Logger())
		baseCtx = include.Context(service.ContextWith(
			context.Background(),
			deprecated.NewStderrManager(log.StdLogger()),
		))
	})
	return baseCtx
}

func versionString() string {
	if C.Version == "" {
		return "unknown"
	}
	return C.Version
}

func startInstance(configJSON string) (int64, error) {
	trimmed := strings.TrimSpace(configJSON)
	if trimmed == "" {
		return 0, errors.New("empty sing-box config json")
	}

	ctx := getBaseContext()
	options, err := json.UnmarshalExtendedContext[option.Options](ctx, []byte(trimmed))
	if err != nil {
		return 0, E.Cause(err, "decode config")
	}
	if options.Log == nil {
		options.Log = &option.LogOptions{}
	}
	options.Log.Disabled = true
	options.Log.DisableColor = true

	runCtx, cancel := context.WithCancel(service.ExtendContext(ctx))
	instance, err := box.New(box.Options{
		Context: runCtx,
		Options: options,
	})
	if err != nil {
		cancel()
		return 0, E.Cause(err, "create service")
	}

	if err = instance.Start(); err != nil {
		cancel()
		_ = instance.Close()
		return 0, E.Cause(err, "start service")
	}

	id := bridgeNextID.Add(1)
	bridgeMu.Lock()
	bridgeMap[id] = &bridgeEntry{
		instance: instance,
		cancel:   cancel,
	}
	bridgeMu.Unlock()
	return id, nil
}

func stopInstance(handle int64) error {
	if handle <= 0 {
		return nil
	}
	bridgeMu.Lock()
	entry, ok := bridgeMap[handle]
	if ok {
		delete(bridgeMap, handle)
	}
	bridgeMu.Unlock()
	if !ok || entry == nil {
		return nil
	}
	entry.cancel()
	err := entry.instance.Close()
	runtimeDebug.FreeOSMemory()
	return err
}

func stopAllInstances() {
	bridgeMu.Lock()
	entries := make([]*bridgeEntry, 0, len(bridgeMap))
	for id, entry := range bridgeMap {
		entries = append(entries, entry)
		delete(bridgeMap, id)
	}
	bridgeMu.Unlock()

	for _, entry := range entries {
		if entry == nil {
			continue
		}
		entry.cancel()
		_ = entry.instance.Close()
	}
	if len(entries) > 0 {
		runtimeDebug.FreeOSMemory()
	}
}
