package p2p

import (
	"errors"
	"io"
	"net"
	"sync"
	"time"

	"github.com/gorilla/websocket"
)

const wsRelayWriteChunkSize = 64 * 1024

// WebSocketConn adapts a gorilla/websocket connection to a streaming net.Conn
// over binary WebSocket frames. This allows relayed P2P byte streams to travel
// cleanly through any HTTP/1.1 reverse proxy (Nginx, NPM, Caddy, Traefik, etc.)
// that already supports WebSocket upgrades for /api/v1/ws.
type WebSocketConn struct {
	ws *websocket.Conn

	readMu sync.Mutex
	reader io.Reader

	writeMu sync.Mutex

	closeOnce sync.Once
}

// NewWebSocketConn wraps an upgraded WebSocket connection as a net.Conn.
func NewWebSocketConn(ws *websocket.Conn) *WebSocketConn {
	return &WebSocketConn{ws: ws}
}

// Read streams bytes out of consecutive binary WebSocket messages.
func (c *WebSocketConn) Read(p []byte) (int, error) {
	c.readMu.Lock()
	defer c.readMu.Unlock()

	for {
		if c.reader == nil {
			messageType, reader, err := c.ws.NextReader()
			if err != nil {
				if websocket.IsCloseError(err,
					websocket.CloseNormalClosure,
					websocket.CloseGoingAway,
					websocket.CloseNoStatusReceived,
				) {
					return 0, io.EOF
				}
				return 0, err
			}
			if messageType != websocket.BinaryMessage {
				return 0, errors.New("p2p: relay websocket only accepts binary frames")
			}
			c.reader = reader
		}

		n, err := c.reader.Read(p)
		if errors.Is(err, io.EOF) {
			c.reader = nil
			if n > 0 {
				return n, nil
			}
			continue
		}
		return n, err
	}
}

// Write splits p into bounded binary WebSocket frames.
func (c *WebSocketConn) Write(p []byte) (int, error) {
	c.writeMu.Lock()
	defer c.writeMu.Unlock()

	total := 0
	for len(p) > 0 {
		chunk := p
		if len(chunk) > wsRelayWriteChunkSize {
			chunk = p[:wsRelayWriteChunkSize]
		}
		if err := c.ws.WriteMessage(websocket.BinaryMessage, chunk); err != nil {
			return total, err
		}
		total += len(chunk)
		p = p[len(chunk):]
	}
	return total, nil
}

// Close sends a normal close frame (best effort) and closes the underlying socket.
func (c *WebSocketConn) Close() error {
	var err error
	c.closeOnce.Do(func() {
		c.writeMu.Lock()
		_ = c.ws.WriteControl(
			websocket.CloseMessage,
			websocket.FormatCloseMessage(websocket.CloseNormalClosure, ""),
			time.Now().Add(time.Second),
		)
		c.writeMu.Unlock()
		err = c.ws.Close()
	})
	return err
}

func (c *WebSocketConn) LocalAddr() net.Addr                { return c.ws.LocalAddr() }
func (c *WebSocketConn) RemoteAddr() net.Addr               { return c.ws.RemoteAddr() }
func (c *WebSocketConn) SetDeadline(t time.Time) error      { return c.ws.UnderlyingConn().SetDeadline(t) }
func (c *WebSocketConn) SetReadDeadline(t time.Time) error  { return c.ws.SetReadDeadline(t) }
func (c *WebSocketConn) SetWriteDeadline(t time.Time) error { return c.ws.SetWriteDeadline(t) }
