package p2p

import (
	"context"
	"errors"
	"io"
	"log/slog"
	"net"
	"sync"
	"time"
)

// relayDrainGrace bounds how long the reverse direction is allowed to flush
// (for example FILE_ACK frames) after one side finishes sending and closes.
const relayDrainGrace = 5 * time.Second

// Relay pairs the two distinct participants of a session on a raw or
// WebSocket-wrapped stream and copies bytes in both directions. Nothing is
// buffered to disk: the payload is protected end-to-end by session tickets
// and mTLS transport.
type Relay struct {
	mu      sync.Mutex
	waiting map[string]*waitingPeer
	timeout time.Duration
	logger  *slog.Logger
}

type waitingPeer struct {
	deviceID string
	conn     net.Conn
	matched  chan pairedStream
	replaced chan struct{}
}

type pairedStream struct {
	peer net.Conn
	done chan struct{}
}

// NewRelay creates a relay manager.
func NewRelay(timeout time.Duration, logger *slog.Logger) *Relay {
	if timeout <= 0 {
		timeout = 30 * time.Second
	}
	if logger == nil {
		logger = slog.Default()
	}
	return &Relay{
		waiting: make(map[string]*waitingPeer),
		timeout: timeout,
		logger:  logger,
	}
}

// Bridge pairs two participants of a session by session id and distinct device
// identity. Both callers block until the bridged byte copy finishes, ensuring
// HTTP handlers, access logs and graceful shutdown track the full stream life.
//
// If the same device opens a second relay connection while already waiting,
// the older waiting connection is cleanly closed and replaced instead of
// pairing the device with itself.
//
// onPaired, when non-nil, is invoked once when the two peers are matched (for
// example to consume the one-time session ticket).
func (r *Relay) Bridge(
	ctx context.Context,
	id string,
	deviceID string,
	conn net.Conn,
	onPaired func(),
) error {
	if id == "" {
		return errors.New("relay: session id is required")
	}

	r.mu.Lock()
	existing, waiting := r.waiting[id]
	if waiting && deviceID != "" && existing.deviceID == deviceID {
		// Same device reconnected (e.g., multiple tabs or retry): replace the
		// stale waiter so a device can never bridge to itself.
		close(existing.replaced)
		delete(r.waiting, id)
		waiting = false
	}

	if !waiting {
		entry := &waitingPeer{
			deviceID: deviceID,
			conn:     conn,
			matched:  make(chan pairedStream, 1),
			replaced: make(chan struct{}),
		}
		r.waiting[id] = entry
		r.mu.Unlock()

		defer func() {
			r.mu.Lock()
			if current, ok := r.waiting[id]; ok && current == entry {
				delete(r.waiting, id)
			}
			r.mu.Unlock()
		}()

		timer := time.NewTimer(r.timeout)
		defer timer.Stop()

		select {
		case pair := <-entry.matched:
			defer close(pair.done)
			bridge(conn, pair.peer)
			return nil
		case <-entry.replaced:
			_ = conn.Close()
			return errors.New("relay: superseded by a newer connection from the same device")
		case <-ctx.Done():
			_ = conn.Close()
			return ctx.Err()
		case <-timer.C:
			_ = conn.Close()
			return errors.New("relay: peer did not connect in time")
		}
	}

	delete(r.waiting, id)
	r.mu.Unlock()

	if onPaired != nil {
		onPaired()
	}

	done := make(chan struct{})
	existing.matched <- pairedStream{peer: conn, done: done}
	<-done
	return nil
}

func bridge(left, right net.Conn) {
	defer left.Close()
	defer right.Close()

	done := make(chan struct{}, 2)
	copyOne := func(dst, src net.Conn) {
		_, _ = io.Copy(dst, src)
		if closer, ok := dst.(interface{ CloseWrite() error }); ok {
			_ = closer.CloseWrite()
		}
		done <- struct{}{}
	}

	go copyOne(left, right)
	go copyOne(right, left)

	// Wait for the first direction to finish (EOF or error), then give the
	// reverse direction a short grace window to flush remaining control frames
	// (such as FILE_ACK) before forcing both sockets closed.
	<-done
	grace := time.NewTimer(relayDrainGrace)
	defer grace.Stop()
	select {
	case <-done:
	case <-grace.C:
		_ = left.Close()
		_ = right.Close()
		<-done
	}
}
