package p2p

import (
	"context"
	"io"
	"net"
	"sync/atomic"
	"testing"
	"time"
)

func TestRelayPairsConnectionsAndCopiesBothWays(t *testing.T) {
	relay := NewRelay(2*time.Second, nil)

	leftLocal, leftPeer := net.Pipe()
	rightLocal, rightPeer := net.Pipe()
	deadline := time.Now().Add(5 * time.Second)
	for _, conn := range []net.Conn{leftPeer, rightPeer} {
		_ = conn.SetDeadline(deadline)
	}

	var paired atomic.Int32
	done := make(chan error, 2)
	go func() {
		done <- relay.Bridge(context.Background(), "session-1", "device-a", leftLocal, func() { paired.Add(1) })
	}()
	go func() {
		done <- relay.Bridge(context.Background(), "session-1", "device-b", rightLocal, func() { paired.Add(1) })
	}()

	payload := []byte("hello relay")
	go func() {
		_, _ = leftPeer.Write(payload)
	}()

	got := make([]byte, len(payload))
	if _, err := io.ReadFull(rightPeer, got); err != nil {
		t.Fatalf("read: %v", err)
	}
	if string(got) != string(payload) {
		t.Fatalf("payload = %q, want %q", got, payload)
	}

	go func() {
		_, _ = rightPeer.Write(payload)
	}()
	if _, err := io.ReadFull(leftPeer, got); err != nil {
		t.Fatalf("reverse read: %v", err)
	}
	if string(got) != string(payload) {
		t.Fatalf("reverse payload = %q, want %q", got, payload)
	}

	_ = leftPeer.Close()
	_ = rightPeer.Close()

	for i := 0; i < 2; i++ {
		select {
		case err := <-done:
			if err != nil {
				t.Fatalf("bridge returned error: %v", err)
			}
		case <-time.After(5 * time.Second):
			t.Fatal("relay bridge did not terminate")
		}
	}
	if paired.Load() != 1 {
		t.Fatalf("onPaired called %d times, want 1", paired.Load())
	}
}

func TestRelayNeverPairsSameDeviceWithItself(t *testing.T) {
	relay := NewRelay(2*time.Second, nil)

	firstLocal, firstPeer := net.Pipe()
	secondLocal, secondPeer := net.Pipe()
	otherLocal, otherPeer := net.Pipe()
	defer firstPeer.Close()
	defer secondPeer.Close()
	defer otherPeer.Close()

	firstErr := make(chan error, 1)
	go func() {
		firstErr <- relay.Bridge(context.Background(), "session-dup", "device-a", firstLocal, nil)
	}()

	// Give the first caller time to park in waiting map.
	time.Sleep(30 * time.Millisecond)

	secondErr := make(chan error, 1)
	go func() {
		secondErr <- relay.Bridge(context.Background(), "session-dup", "device-a", secondLocal, nil)
	}()

	// First connection from the same device must be superseded instead of paired.
	select {
	case err := <-firstErr:
		if err == nil {
			t.Fatal("expected first same-device waiter to be superseded")
		}
	case <-time.After(2 * time.Second):
		t.Fatal("first waiter was not superseded")
	}

	// Now the distinct peer arrives and pairs with the second connection.
	otherErr := make(chan error, 1)
	go func() {
		otherErr <- relay.Bridge(context.Background(), "session-dup", "device-b", otherLocal, nil)
	}()

	msg := []byte("real peer")
	go func() { _, _ = secondPeer.Write(msg) }()

	buf := make([]byte, len(msg))
	if _, err := io.ReadFull(otherPeer, buf); err != nil {
		t.Fatalf("read from distinct peer: %v", err)
	}
	if string(buf) != string(msg) {
		t.Fatalf("got %q, want %q", buf, msg)
	}

	_ = secondPeer.Close()
	_ = otherPeer.Close()

	for _, ch := range []chan error{secondErr, otherErr} {
		select {
		case err := <-ch:
			if err != nil {
				t.Fatalf("paired bridge error: %v", err)
			}
		case <-time.After(3 * time.Second):
			t.Fatal("paired bridge did not finish")
		}
	}
}

func TestRelayTimesOutWaitingForPeer(t *testing.T) {
	relay := NewRelay(50*time.Millisecond, nil)
	local, peer := net.Pipe()
	defer peer.Close()

	start := time.Now()
	err := relay.Bridge(context.Background(), "lonely", "device-a", local, nil)
	if err == nil {
		t.Fatal("expected a timeout error")
	}
	if elapsed := time.Since(start); elapsed > 2*time.Second {
		t.Fatalf("timeout took too long: %s", elapsed)
	}
}

func TestRelayHonoursContextCancellation(t *testing.T) {
	relay := NewRelay(5*time.Second, nil)
	local, peer := net.Pipe()
	defer peer.Close()

	ctx, cancel := context.WithTimeout(context.Background(), 50*time.Millisecond)
	defer cancel()

	start := time.Now()
	err := relay.Bridge(ctx, "canceled", "device-a", local, nil)
	if err == nil {
		t.Fatal("expected context error")
	}
	if elapsed := time.Since(start); elapsed > 2*time.Second {
		t.Fatalf("context cancel took too long: %s", elapsed)
	}
}
