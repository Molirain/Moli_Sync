// Package api wires the HTTP routes of the control plane.
package api

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"mime"
	"net"
	"net/http"
	"runtime/debug"
	"strconv"
	"strings"
	"time"

	"github.com/gorilla/websocket"

	"github.com/molirain/molisync/server/internal/auth"
	"github.com/molirain/molisync/server/internal/p2p"
	"github.com/molirain/molisync/server/internal/store"
	"github.com/molirain/molisync/server/internal/telemetry"
	"github.com/molirain/molisync/server/internal/thumbnail"
	"github.com/molirain/molisync/server/internal/updatecheck"
	"github.com/molirain/molisync/server/internal/ws"
)

// Deps are the collaborators required by the HTTP surface.
type Deps struct {
	Auth      *auth.Middleware
	Hub       *ws.Hub
	Store     *store.Store
	Sessions  *p2p.Store
	Relay     *p2p.Relay
	Telemetry *telemetry.Reporter
	// Thumbs renders and caches image previews. Optional.
	Thumbs *thumbnail.Cache
	// Updates reports whether a newer server release exists.
	Updates *updatecheck.Checker
	// Version is the server build version advertised to clients.
	Version string
	Logger  *slog.Logger
}

// NewRouter builds the complete HTTP handler, including the middleware chain.
func NewRouter(deps Deps) http.Handler {
	logger := deps.Logger
	if logger == nil {
		logger = slog.Default()
	}

	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", handleHealth)
	mux.Handle("GET /api/v1/me", deps.Auth.RequireDevice(http.HandlerFunc(handleMe(deps))))
	mux.Handle("GET /api/v1/stats", deps.Auth.RequireDevice(http.HandlerFunc(handleStats(deps))))
	mux.Handle("GET /api/v1/devices", deps.Auth.RequireDevice(http.HandlerFunc(handleDevices(deps.Hub))))
	mux.Handle("GET /api/v1/ws", deps.Auth.RequireDevice(deps.Hub))
	mux.Handle("GET /api/v1/records", deps.Auth.RequireDevice(http.HandlerFunc(handleListRecords(deps))))
	mux.Handle("POST /api/v1/records/text", deps.Auth.RequireDevice(http.HandlerFunc(handleCreateText(deps))))
	mux.Handle("POST /api/v1/records/blob", deps.Auth.RequireDevice(http.HandlerFunc(handleCreateBlob(deps))))
	mux.Handle("GET /api/v1/blobs/{id}", deps.Auth.RequireDevice(http.HandlerFunc(handleBlob(deps))))
	mux.Handle("GET /api/v1/blobs/{id}/thumb", deps.Auth.RequireDevice(http.HandlerFunc(handleBlobThumbnail(deps))))
	mux.Handle("GET /api/v1/relay/{id}", deps.Auth.RequireDevice(http.HandlerFunc(handleRelay(deps))))
	mux.Handle("DELETE /api/v1/records/{id}", deps.Auth.RequireDevice(http.HandlerFunc(handleDeleteRecord(deps))))
	mux.HandleFunc("/", handleNotFound)

	return recoverPanics(logger, securityHeaders(accessLog(logger, mux)))
}

type healthResponse struct {
	Status string `json:"status"`
	Time   int64  `json:"time"`
}

func handleHealth(w http.ResponseWriter, _ *http.Request) {
	writeJSON(w, http.StatusOK, healthResponse{Status: "ok", Time: time.Now().UnixMilli()})
}

type meResponse struct {
	DeviceID        string              `json:"device_id"`
	CommonName      string              `json:"common_name,omitempty"`
	Fingerprint     string              `json:"fingerprint,omitempty"`
	ProxyIP         string              `json:"proxy_ip"`
	AuthenticatedAt int64               `json:"authenticated_at"`
	ServerVersion   string              `json:"server_version,omitempty"`
	ServerUpdate    *updatecheck.Status `json:"server_update,omitempty"`
}

func handleMe(deps Deps) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		identity, ok := auth.FromContext(r.Context())
		if !ok {
			writeAPIError(w, http.StatusUnauthorized, "unauthorized", "authentication is required")
			return
		}
		response := meResponse{
			DeviceID:        identity.DeviceID,
			CommonName:      identity.CommonName,
			Fingerprint:     identity.Fingerprint,
			ProxyIP:         identity.ProxyIP.String(),
			AuthenticatedAt: identity.AuthenticatedAt.UnixMilli(),
			ServerVersion:   deps.Version,
		}
		if deps.Updates != nil {
			status := deps.Updates.Status()
			response.ServerUpdate = &status
		}
		writeJSON(w, http.StatusOK, response)
	}
}

type devicesResponse struct {
	Devices []ws.DeviceView `json:"devices"`
}

// statsResponse is the local, authenticated statistics view. It is what the
// operator reads with curl; it is never published publicly.
type statsResponse struct {
	ServerVersion   string              `json:"server_version"`
	ProtocolVersion int                 `json:"protocol_version"`
	DeploymentID    string              `json:"deployment_id"`
	FirstSeen       int64               `json:"first_seen,omitempty"`
	GeneratedAt     int64               `json:"generated_at"`
	Devices         statsDevices        `json:"devices"`
	Platforms       statsPlatforms      `json:"platforms"`
	Records         statsRecords        `json:"records"`
	Telemetry       telemetry.Status    `json:"telemetry"`
	ServerUpdate    *updatecheck.Status `json:"server_update,omitempty"`
}

type statsDevices struct {
	Total     int `json:"total"`
	Online    int `json:"online"`
	Active7d  int `json:"active_7d"`
	Active30d int `json:"active_30d"`
}

type statsPlatforms struct {
	Windows int `json:"windows"`
	Android int `json:"android"`
	Other   int `json:"other"`
}

type statsRecords struct {
	Text  int   `json:"text"`
	Image int   `json:"image"`
	File  int   `json:"file"`
	Bytes int64 `json:"bytes"`
}

func handleStats(deps Deps) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		if deps.Store == nil {
			writeAPIError(w, http.StatusServiceUnavailable, "stats_unavailable", "statistics are not configured")
			return
		}

		ctx, cancel := context.WithTimeout(r.Context(), 5*time.Second)
		defer cancel()
		snapshot, err := deps.Store.Snapshot(ctx)
		if err != nil {
			if deps.Logger != nil {
				deps.Logger.Error("collect statistics", "error", err)
			}
			writeAPIError(w, http.StatusInternalServerError, "stats_failed", "cannot compute statistics")
			return
		}

		online := 0
		if deps.Hub != nil {
			online = len(deps.Hub.Devices())
		}

		response := statsResponse{
			ServerVersion:   deps.Version,
			ProtocolVersion: ws.ProtocolVersion,
			DeploymentID:    snapshot.DeploymentID,
			GeneratedAt:     time.Now().UTC().UnixMilli(),
			Devices: statsDevices{
				Total:     snapshot.Devices.Total,
				Online:    online,
				Active7d:  snapshot.Devices.Active7d,
				Active30d: snapshot.Devices.Active30d,
			},
			Platforms: statsPlatforms{
				Windows: snapshot.Devices.Windows,
				Android: snapshot.Devices.Android,
				Other:   snapshot.Devices.Other,
			},
			Records: statsRecords{
				Text:  snapshot.Records.Text,
				Image: snapshot.Records.Image,
				File:  snapshot.Records.File,
				Bytes: snapshot.Records.Bytes,
			},
		}
		if !snapshot.FirstSeen.IsZero() {
			response.FirstSeen = snapshot.FirstSeen.Unix()
		}
		if deps.Telemetry != nil {
			response.Telemetry = deps.Telemetry.Status()
		}
		if deps.Updates != nil {
			status := deps.Updates.Status()
			response.ServerUpdate = &status
		}

		writeJSON(w, http.StatusOK, response)
	}
}

func handleDevices(hub *ws.Hub) http.HandlerFunc {
	return func(w http.ResponseWriter, _ *http.Request) {
		devices := hub.Devices()
		if devices == nil {
			devices = []ws.DeviceView{}
		}
		writeJSON(w, http.StatusOK, devicesResponse{Devices: devices})
	}
}

type recordsResponse struct {
	Records []store.Record `json:"records"`
}

type createTextRequest struct {
	Text string `json:"text"`
}

func handleCreateText(deps Deps) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		identity, ok := auth.FromContext(r.Context())
		if !ok {
			writeAPIError(w, http.StatusUnauthorized, "unauthorized", "authentication is required")
			return
		}
		if deps.Store == nil {
			writeAPIError(w, http.StatusServiceUnavailable, "storage_unavailable", "record storage is not configured")
			return
		}

		r.Body = http.MaxBytesReader(w, r.Body, store.MaxTextBytes+1024)
		decoder := json.NewDecoder(r.Body)
		decoder.DisallowUnknownFields()
		var payload createTextRequest
		if err := decoder.Decode(&payload); err != nil {
			writeAPIError(w, http.StatusBadRequest, "invalid_request", "body must be {\"text\": \"...\"}")
			return
		}
		if strings.TrimSpace(payload.Text) == "" {
			writeAPIError(w, http.StatusBadRequest, "invalid_request", "text must not be empty")
			return
		}

		record, err := deps.Store.SaveText(
			r.Context(), identity.DeviceID, senderName(deps, identity), payload.Text,
		)
		if err != nil {
			writeStoreError(w, err)
			return
		}
		deps.Hub.BroadcastRecord(record)
		writeJSON(w, http.StatusCreated, record)
	}
}

func handleCreateBlob(deps Deps) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		identity, ok := auth.FromContext(r.Context())
		if !ok {
			writeAPIError(w, http.StatusUnauthorized, "unauthorized", "authentication is required")
			return
		}
		if deps.Store == nil {
			writeAPIError(w, http.StatusServiceUnavailable, "storage_unavailable", "record storage is not configured")
			return
		}

		query := r.URL.Query()
		kind := strings.ToLower(strings.TrimSpace(query.Get("kind")))
		if kind != store.KindImage && kind != store.KindFile {
			writeAPIError(w, http.StatusBadRequest, "invalid_kind", "kind must be image or file")
			return
		}
		mimeType := strings.TrimSpace(query.Get("mime"))
		if mimeType == "" {
			mimeType = r.Header.Get("Content-Type")
		}
		blake3 := strings.ToLower(strings.TrimSpace(r.Header.Get("X-Blake3")))
		if blake3 != "" && !isBlake3Hex(blake3) {
			writeAPIError(w, http.StatusBadRequest, "invalid_blake3", "X-Blake3 must be 64 lowercase hex characters")
			return
		}

		maxBytes := deps.Store.MaxItemBytes()
		if r.ContentLength > maxBytes {
			writeAPIError(w, http.StatusRequestEntityTooLarge, "too_large", "upload exceeds the configured item limit")
			return
		}
		r.Body = http.MaxBytesReader(w, r.Body, maxBytes+1)

		record, err := deps.Store.SaveBlob(
			r.Context(),
			kind,
			identity.DeviceID,
			senderName(deps, identity),
			query.Get("name"),
			mimeType,
			blake3,
			r.ContentLength,
			r.Body,
		)
		if err != nil {
			var tooLarge *http.MaxBytesError
			if errors.As(err, &tooLarge) {
				writeAPIError(w, http.StatusRequestEntityTooLarge, "too_large", "upload exceeds the configured item limit")
				return
			}
			writeStoreError(w, err)
			return
		}
		deps.Hub.BroadcastRecord(record)
		writeJSON(w, http.StatusCreated, record)
	}
}

func handleListRecords(deps Deps) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		if deps.Store == nil {
			writeAPIError(w, http.StatusServiceUnavailable, "storage_unavailable", "record storage is not configured")
			return
		}
		query := r.URL.Query()
		kind := strings.ToLower(strings.TrimSpace(query.Get("kind")))
		limit := 50
		if raw := query.Get("limit"); raw != "" {
			parsed, err := strconv.Atoi(raw)
			if err != nil || parsed < 1 || parsed > 200 {
				writeAPIError(w, http.StatusBadRequest, "invalid_limit", "limit must be between 1 and 200")
				return
			}
			limit = parsed
		}
		var before int64
		if raw := query.Get("before"); raw != "" {
			parsed, err := strconv.ParseInt(raw, 10, 64)
			if err != nil || parsed < 0 {
				writeAPIError(w, http.StatusBadRequest, "invalid_before", "before must be a Unix millisecond timestamp")
				return
			}
			before = parsed
		}

		records, err := deps.Store.List(r.Context(), kind, limit, before)
		if err != nil {
			writeStoreError(w, err)
			return
		}
		writeJSON(w, http.StatusOK, recordsResponse{Records: records})
	}
}

func handleBlob(deps Deps) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		if deps.Store == nil {
			writeAPIError(w, http.StatusServiceUnavailable, "storage_unavailable", "record storage is not configured")
			return
		}
		record, err := deps.Store.Get(r.Context(), r.PathValue("id"))
		if errors.Is(err, store.ErrNotFound) {
			writeAPIError(w, http.StatusNotFound, "not_found", "record not found")
			return
		}
		if err != nil {
			writeStoreError(w, err)
			return
		}
		if record.Kind == store.KindText || record.BlobID == "" {
			writeAPIError(w, http.StatusNotFound, "not_found", "record has no blob")
			return
		}

		file, err := deps.Store.OpenBlob(record)
		if errors.Is(err, store.ErrNotFound) {
			writeAPIError(w, http.StatusNotFound, "not_found", "blob not found")
			return
		}
		if err != nil {
			writeStoreError(w, err)
			return
		}
		defer file.Close()

		info, err := file.Stat()
		if err != nil {
			writeStoreError(w, err)
			return
		}

		contentType := record.MimeType
		if contentType == "" || strings.ContainsFunc(contentType, func(r rune) bool { return r < 0x20 || r == 0x7f }) {
			contentType = "application/octet-stream"
		}
		disposition := mime.FormatMediaType("attachment", map[string]string{"filename": record.FileName})
		if disposition == "" {
			disposition = "attachment"
		}
		w.Header().Set("Content-Type", contentType)
		w.Header().Set("Content-Disposition", disposition)
		w.Header().Set("X-Content-Type-Options", "nosniff")
		http.ServeContent(w, r, record.FileName, info.ModTime(), file)
	}
}

// handleRelay tunnels a P2P session through the server when a direct
// connection is impossible. Both participants authenticate with their usual
// device identity and present the same 32-byte session ticket; the server then
// copies bytes in both directions without ever buffering to disk.
//
// Clients should connect over WebSocket (Upgrade: websocket) so full-duplex
// relay streams traverse Nginx, Caddy and other HTTP/1.1 reverse proxies
// identically to /api/v1/ws. A legacy raw HTTP/1.1 hijack path is retained for
// direct connections from older clients.
func handleRelay(deps Deps) http.HandlerFunc {
	upgrader := websocket.Upgrader{
		HandshakeTimeout: 10 * time.Second,
		ReadBufferSize:   64 * 1024,
		WriteBufferSize:  64 * 1024,
		CheckOrigin: func(r *http.Request) bool {
			if deps.Hub != nil {
				return deps.Hub.CheckOrigin(r)
			}
			return strings.TrimSpace(r.Header.Get("Origin")) == ""
		},
	}

	return func(w http.ResponseWriter, r *http.Request) {
		identity, ok := auth.FromContext(r.Context())
		if !ok {
			writeAPIError(w, http.StatusUnauthorized, "unauthorized", "authentication is required")
			return
		}
		if deps.Sessions == nil || deps.Relay == nil {
			writeAPIError(w, http.StatusServiceUnavailable, "relay_unavailable", "relay is not configured")
			return
		}

		ticket := strings.TrimSpace(r.Header.Get("X-Session-Ticket"))
		if ticket == "" {
			writeAPIError(w, http.StatusUnauthorized, "missing_ticket", "X-Session-Ticket is required")
			return
		}

		session, err := deps.Sessions.Verify(r.PathValue("id"), identity.DeviceID, ticket)
		if err != nil {
			writeAPIError(w, http.StatusForbidden, "invalid_session", "session ticket is not valid for this device")
			return
		}

		var conn net.Conn
		mode := "raw"
		if websocket.IsWebSocketUpgrade(r) {
			wsConn, upgradeErr := upgrader.Upgrade(w, r, nil)
			if upgradeErr != nil {
				deps.Logger.Warn("relay websocket upgrade failed", "session_id", session.ID, "error", upgradeErr)
				return
			}
			conn = p2p.NewWebSocketConn(wsConn)
			mode = "websocket"
		} else {
			hijacker, ok := w.(http.Hijacker)
			if !ok {
				writeAPIError(w, http.StatusInternalServerError, "relay_unsupported", "connection cannot be upgraded")
				return
			}
			hijacked, buffer, hijackErr := hijacker.Hijack()
			if hijackErr != nil {
				deps.Logger.Warn("relay hijack failed", "session_id", session.ID, "error", hijackErr)
				return
			}

			_, _ = buffer.WriteString(
				"HTTP/1.1 200 OK\r\n" +
					"Content-Type: application/octet-stream\r\n" +
					"Cache-Control: no-store\r\n" +
					"X-Content-Type-Options: nosniff\r\n" +
					"Connection: close\r\n\r\n")
			if flushErr := buffer.Flush(); flushErr != nil {
				hijacked.Close()
				return
			}

			// A client may pipeline the data plane manifest into the same packet;
			// preserve anything the HTTP layer already buffered.
			conn = hijacked
			if buffered := buffer.Reader.Buffered(); buffered > 0 {
				conn = &bufferedConn{Conn: hijacked, reader: buffer.Reader}
			}
		}

		deps.Logger.Info("relay stream opened",
			"session_id", session.ID,
			"device_id", identity.DeviceID,
			"mode", mode,
		)

		bridgeCtx, cancel := context.WithDeadline(r.Context(), session.ExpiresAt)
		defer cancel()

		onPaired := func() {
			// Consume the one-time session ticket once both distinct peers match.
			deps.Sessions.Close(session.ID)
		}
		if err := deps.Relay.Bridge(bridgeCtx, session.ID, identity.DeviceID, conn, onPaired); err != nil {
			deps.Logger.Warn("relay stream failed",
				"session_id", session.ID,
				"device_id", identity.DeviceID,
				"mode", mode,
				"error", err,
			)
			_ = conn.Close()
		}
	}
}

func handleDeleteRecord(deps Deps) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		identity, ok := auth.FromContext(r.Context())
		if !ok {
			writeAPIError(w, http.StatusUnauthorized, "unauthorized", "authentication is required")
			return
		}
		if deps.Store == nil {
			writeAPIError(w, http.StatusServiceUnavailable, "storage_unavailable", "record storage is not configured")
			return
		}
		err := deps.Store.Delete(r.Context(), r.PathValue("id"), identity.DeviceID)
		switch {
		case errors.Is(err, store.ErrNotFound):
			writeAPIError(w, http.StatusNotFound, "not_found", "record not found")
		case errors.Is(err, store.ErrForbidden):
			writeAPIError(w, http.StatusForbidden, "forbidden", "record belongs to another device")
		case err != nil:
			writeStoreError(w, err)
		default:
			w.WriteHeader(http.StatusNoContent)
		}
	}
}

func senderName(deps Deps, identity auth.Identity) string {
	if deps.Hub != nil {
		if name := deps.Hub.DeviceName(identity.DeviceID); name != "" {
			return name
		}
	}
	if identity.CommonName != "" {
		return identity.CommonName
	}
	return "unknown"
}

func writeStoreError(w http.ResponseWriter, err error) {
	switch {
	case errors.Is(err, store.ErrTooLarge):
		writeAPIError(w, http.StatusRequestEntityTooLarge, "too_large", "item exceeds the configured size limit")
	case errors.Is(err, store.ErrInvalidKind):
		writeAPIError(w, http.StatusBadRequest, "invalid_kind", "unknown record kind")
	case errors.Is(err, store.ErrNotFound):
		writeAPIError(w, http.StatusNotFound, "not_found", "record not found")
	default:
		writeAPIError(w, http.StatusInternalServerError, "storage_error", "cannot access record storage")
	}
}

func isBlake3Hex(value string) bool {
	if len(value) != 64 {
		return false
	}
	for _, character := range value {
		if (character < '0' || character > '9') && (character < 'a' || character > 'f') {
			return false
		}
	}
	return true
}

func handleNotFound(w http.ResponseWriter, r *http.Request) {
	writeAPIError(w, http.StatusNotFound, "not_found", fmt.Sprintf("no route for %s %s", r.Method, r.URL.Path))
}

func securityHeaders(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("X-Content-Type-Options", "nosniff")
		w.Header().Set("X-Frame-Options", "DENY")
		w.Header().Set("Referrer-Policy", "no-referrer")
		w.Header().Set("Cache-Control", "no-store")
		next.ServeHTTP(w, r)
	})
}

func accessLog(logger *slog.Logger, next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		started := time.Now()
		recorder := &responseRecorder{ResponseWriter: w}
		next.ServeHTTP(recorder, r)
		status := recorder.status
		if status == 0 {
			status = http.StatusOK
		}
		logger.Info("request",
			"method", r.Method,
			"path", r.URL.Path,
			"status", status,
			"bytes", recorder.bytes,
			"duration_ms", time.Since(started).Milliseconds(),
			"remote", r.RemoteAddr,
		)
	})
}

func recoverPanics(logger *slog.Logger, next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		defer func() {
			recovered := recover()
			if recovered == nil {
				return
			}
			if recovered == http.ErrAbortHandler {
				panic(recovered)
			}
			logger.Error("panic while serving request",
				"error", fmt.Sprint(recovered),
				"path", r.URL.Path,
				"stack", string(debug.Stack()),
			)
			writeAPIError(w, http.StatusInternalServerError, "internal_error", "internal server error")
		}()
		next.ServeHTTP(w, r)
	})
}

// responseRecorder captures the status code without hiding the optional
// interfaces the WebSocket upgrade depends on.
type responseRecorder struct {
	http.ResponseWriter
	status int
	bytes  int64
}

func (r *responseRecorder) WriteHeader(status int) {
	if r.status == 0 {
		r.status = status
	}
	r.ResponseWriter.WriteHeader(status)
}

func (r *responseRecorder) Write(data []byte) (int, error) {
	if r.status == 0 {
		r.status = http.StatusOK
	}
	written, err := r.ResponseWriter.Write(data)
	r.bytes += int64(written)
	return written, err
}

func (r *responseRecorder) Flush() {
	if flusher, ok := r.ResponseWriter.(http.Flusher); ok {
		flusher.Flush()
	}
}

func (r *responseRecorder) Hijack() (net.Conn, *bufio.ReadWriter, error) {
	hijacker, ok := r.ResponseWriter.(http.Hijacker)
	if !ok {
		return nil, nil, errors.New("response writer does not support hijacking")
	}
	return hijacker.Hijack()
}

func (r *responseRecorder) Unwrap() http.ResponseWriter {
	return r.ResponseWriter
}

// bufferedConn replays bytes that the HTTP server already read from the socket
// before the handler hijacked the connection.
type bufferedConn struct {
	net.Conn
	reader *bufio.Reader
}

func (c *bufferedConn) Read(p []byte) (int, error) {
	return c.reader.Read(p)
}

func writeJSON(w http.ResponseWriter, status int, payload any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(payload)
}

func writeAPIError(w http.ResponseWriter, status int, code, message string) {
	body := struct {
		Error struct {
			Code    string `json:"code"`
			Message string `json:"message"`
		} `json:"error"`
	}{}
	body.Error.Code = code
	body.Error.Message = message
	writeJSON(w, status, body)
}
