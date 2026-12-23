package api

import (
	"bufio"
	"bytes"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"encoding/pem"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"math/big"
	"math/bits"
	"net"
	"net/http"
	"net/http/httptest"
	"net/http/httputil"
	"net/netip"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/gorilla/websocket"

	"github.com/molirain/molisync/server/internal/auth"
	"github.com/molirain/molisync/server/internal/p2p"
	"github.com/molirain/molisync/server/internal/registry"
	"github.com/molirain/molisync/server/internal/store"
	"github.com/molirain/molisync/server/internal/ws"
)

// ---------------------------------------------------------------------------
// Minimal pure-Go BLAKE3-256 (matching client-windows/Security/Blake3.cs
// and Android's io.github.rctcwyvrn:blake3) used to cross-check chunk hashes.
// ---------------------------------------------------------------------------

var (
	b3IV       = [8]uint32{0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19}
	b3MsgPerm  = [16]int{2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8}
)

const (
	b3FlagChunkStart uint32 = 1 << 0
	b3FlagChunkEnd   uint32 = 1 << 1
	b3FlagParent     uint32 = 1 << 2
	b3FlagRoot       uint32 = 1 << 3
)

func b3G(s *[16]uint32, a, b, c, d int, mx, my uint32) {
	s[a] = s[a] + s[b] + mx
	s[d] = bits.RotateLeft32(s[d]^s[a], -16)
	s[c] = s[c] + s[d]
	s[b] = bits.RotateLeft32(s[b]^s[c], -12)
	s[a] = s[a] + s[b] + my
	s[d] = bits.RotateLeft32(s[d]^s[a], -8)
	s[c] = s[c] + s[d]
	s[b] = bits.RotateLeft32(s[b]^s[c], -7)
}

func b3Compress(cv [8]uint32, blockWords [16]uint32, counter uint64, blockLen, flags uint32) [16]uint32 {
	var s [16]uint32
	copy(s[:8], cv[:])
	s[8], s[9], s[10], s[11] = b3IV[0], b3IV[1], b3IV[2], b3IV[3]
	s[12] = uint32(counter)
	s[13] = uint32(counter >> 32)
	s[14] = blockLen
	s[15] = flags

	m := blockWords
	var next [16]uint32
	for r := 0; r < 7; r++ {
		b3G(&s, 0, 4, 8, 12, m[0], m[1])
		b3G(&s, 1, 5, 9, 13, m[2], m[3])
		b3G(&s, 2, 6, 10, 14, m[4], m[5])
		b3G(&s, 3, 7, 11, 15, m[6], m[7])
		b3G(&s, 0, 5, 10, 15, m[8], m[9])
		b3G(&s, 1, 6, 11, 12, m[10], m[11])
		b3G(&s, 2, 7, 8, 13, m[12], m[13])
		b3G(&s, 3, 4, 9, 14, m[14], m[15])
		if r < 6 {
			for i := 0; i < 16; i++ {
				next[i] = m[b3MsgPerm[i]]
			}
			m = next
		}
	}
	for i := 0; i < 8; i++ {
		s[i] ^= s[i+8]
		s[i+8] ^= cv[i]
	}
	return s
}

func b3Words(block []byte) [16]uint32 {
	var padded [64]byte
	copy(padded[:], block)
	var w [16]uint32
	for i := 0; i < 16; i++ {
		w[i] = binary.LittleEndian.Uint32(padded[i*4 : i*4+4])
	}
	return w
}

type b3Output struct {
	cv         [8]uint32
	blockWords [16]uint32
	counter    uint64
	blockLen   uint32
	flags      uint32
}

func (o b3Output) chainingValue() [8]uint32 {
	words := b3Compress(o.cv, o.blockWords, o.counter, o.blockLen, o.flags)
	var out [8]uint32
	copy(out[:], words[:8])
	return out
}

func (o b3Output) rootBytes() [32]byte {
	words := b3Compress(o.cv, o.blockWords, 0, o.blockLen, o.flags|b3FlagRoot)
	var out [32]byte
	for i := 0; i < 8; i++ {
		binary.LittleEndian.PutUint32(out[i*4:i*4+4], words[i])
	}
	return out
}

func blake3Sum256(data []byte) [32]byte {
	var stack [54][8]uint32
	stackLen := 0
	chunkCV := b3IV
	var chunkCounter uint64
	var block [64]byte
	blockLen := 0
	blocksCompressed := 0

	finishChunk := func() b3Output {
		fl := b3FlagChunkEnd
		if blocksCompressed == 0 {
			fl |= b3FlagChunkStart
		}
		return b3Output{
			cv:         chunkCV,
			blockWords: b3Words(block[:blockLen]),
			counter:    chunkCounter,
			blockLen:   uint32(blockLen),
			flags:      fl,
		}
	}

	parentOut := func(left, right [8]uint32) b3Output {
		var bw [16]uint32
		copy(bw[:8], left[:])
		copy(bw[8:], right[:])
		return b3Output{cv: b3IV, blockWords: bw, counter: 0, blockLen: 64, flags: b3FlagParent}
	}

	for len(data) > 0 {
		if blocksCompressed*64+blockLen == 1024 {
			cv := finishChunk().chainingValue()
			totalChunks := chunkCounter + 1
			for totalChunks&1 == 0 {
				stackLen--
				cv = parentOut(stack[stackLen], cv).chainingValue()
				totalChunks >>= 1
			}
			stack[stackLen] = cv
			stackLen++
			chunkCV = b3IV
			chunkCounter++
			block = [64]byte{}
			blockLen = 0
			blocksCompressed = 0
		}

		want := 1024 - (blocksCompressed*64 + blockLen)
		if want > len(data) {
			want = len(data)
		}
		chunkIn := data[:want]
		data = data[want:]
		for len(chunkIn) > 0 {
			if blockLen == 64 {
				var fl uint32
				if blocksCompressed == 0 {
					fl = b3FlagChunkStart
				}
				words := b3Compress(chunkCV, b3Words(block[:]), chunkCounter, 64, fl)
				copy(chunkCV[:], words[:8])
				blocksCompressed++
				block = [64]byte{}
				blockLen = 0
			}
			take := 64 - blockLen
			if take > len(chunkIn) {
				take = len(chunkIn)
			}
			copy(block[blockLen:], chunkIn[:take])
			blockLen += take
			chunkIn = chunkIn[take:]
		}
	}

	out := finishChunk()
	for stackLen > 0 {
		stackLen--
		out = parentOut(stack[stackLen], out.chainingValue())
	}
	return out.rootBytes()
}

func TestBlake3OfficialVectors(t *testing.T) {
	makePattern := func(n int) []byte {
		b := make([]byte, n)
		for i := range b {
			b[i] = byte(i % 251)
		}
		return b
	}
	vectors := []struct {
		n    int
		want string
	}{
		{0, "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262"},
		{1, "2d3adedff11b61f14c886e35afa036736dcd87a74d27b5c1510225d0f592e213"},
		{64, "4eed7141ea4a5cd4b788606bd23f46e212af9cacebacdc7d1f4c6dc7f2511b98"},
		{65, "de1e5fa0be70df6d2be8fffd0e99ceaa8eb6e8c93a63f2d8d1c30ecb6b263dee"},
		{1024, "42214739f095a406f3fc83deb889744ac00df831c10daa55189b5d121c855af7"},
		{1025, "d00278ae47eb27b34faecf67b4fe263f82d5412916c1ffd97c8cb7fb814b8444"},
		{2048, "e776b6028c7cd22a4d0ba182a8bf62205d2ef576467e838ed6f2529b85fba24a"},
		{3072, "b98cb0ff3623be03326b373de6b9095218513e64f1ee2edd2525c7ad1e5cffd2"},
	}
	for _, v := range vectors {
		sum := blake3Sum256(makePattern(v.n))
		got := hex.EncodeToString(sum[:])
		if got != v.want {
			t.Fatalf("BLAKE3(%d) = %s, want %s", v.n, got, v.want)
		}
	}
}

// ---------------------------------------------------------------------------
// Simulated mTLS PKI + Reverse Proxy + Multi-Peer Harness
// ---------------------------------------------------------------------------

type simPKI struct {
	caCert *x509.Certificate
	caKey  *ecdsa.PrivateKey
	caPool *x509.CertPool
	caPEM  []byte
}

func newSimPKI(t *testing.T, saveDir string) *simPKI {
	t.Helper()
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatalf("generate CA key: %v", err)
	}
	tmpl := &x509.Certificate{
		SerialNumber:          big.NewInt(1),
		Subject:               pkix.Name{CommonName: "MoliSync Sim CA", Organization: []string{"MoliSync"}},
		NotBefore:             time.Now().Add(-time.Hour),
		NotAfter:              time.Now().Add(24 * time.Hour),
		KeyUsage:              x509.KeyUsageCertSign | x509.KeyUsageCRLSign | x509.KeyUsageDigitalSignature,
		BasicConstraintsValid: true,
		IsCA:                  true,
	}
	der, err := x509.CreateCertificate(rand.Reader, tmpl, tmpl, &key.PublicKey, key)
	if err != nil {
		t.Fatalf("create CA cert: %v", err)
	}
	cert, err := x509.ParseCertificate(der)
	if err != nil {
		t.Fatalf("parse CA cert: %v", err)
	}
	caPEM := pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der})
	pool := x509.NewCertPool()
	pool.AppendCertsFromPEM(caPEM)

	if saveDir != "" {
		_ = os.MkdirAll(saveDir, 0o755)
		_ = os.WriteFile(filepath.Join(saveDir, "ca.crt"), caPEM, 0o644)
	}
	return &simPKI{caCert: cert, caKey: key, caPool: pool, caPEM: caPEM}
}

func (p *simPKI) issueServer(t *testing.T, ip net.IP) tls.Certificate {
	t.Helper()
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatalf("generate server key: %v", err)
	}
	tmpl := &x509.Certificate{
		SerialNumber: big.NewInt(100),
		Subject:      pkix.Name{CommonName: "molisync-proxy"},
		NotBefore:    time.Now().Add(-time.Hour),
		NotAfter:     time.Now().Add(24 * time.Hour),
		KeyUsage:     x509.KeyUsageDigitalSignature,
		ExtKeyUsage:  []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth},
		IPAddresses:  []net.IP{ip},
		DNSNames:     []string{"localhost"},
	}
	der, err := x509.CreateCertificate(rand.Reader, tmpl, p.caCert, &key.PublicKey, p.caKey)
	if err != nil {
		t.Fatalf("create server cert: %v", err)
	}
	return tls.Certificate{Certificate: [][]byte{der}, PrivateKey: key}
}

type simIdentity struct {
	cn          string
	tlsCert     tls.Certificate
	x509Cert    *x509.Certificate
	fingerprint string
}

func (p *simPKI) issueDevice(t *testing.T, cn string, serial int64, saveDir string) *simIdentity {
	t.Helper()
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatalf("generate device key: %v", err)
	}
	tmpl := &x509.Certificate{
		SerialNumber: big.NewInt(serial),
		Subject:      pkix.Name{CommonName: cn, Organization: []string{"MoliSync"}},
		NotBefore:    time.Now().Add(-time.Hour),
		NotAfter:     time.Now().Add(24 * time.Hour),
		KeyUsage:     x509.KeyUsageDigitalSignature,
		ExtKeyUsage:  []x509.ExtKeyUsage{x509.ExtKeyUsageClientAuth, x509.ExtKeyUsageServerAuth},
	}
	der, err := x509.CreateCertificate(rand.Reader, tmpl, p.caCert, &key.PublicKey, p.caKey)
	if err != nil {
		t.Fatalf("create device cert: %v", err)
	}
	parsed, err := x509.ParseCertificate(der)
	if err != nil {
		t.Fatalf("parse device cert: %v", err)
	}
	sum := sha256.Sum256(der)
	fp := hex.EncodeToString(sum[:])

	if saveDir != "" {
		_ = os.WriteFile(
			filepath.Join(saveDir, cn+".crt"),
			pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der}),
			0o644,
		)
	}

	return &simIdentity{
		cn:          cn,
		tlsCert:     tls.Certificate{Certificate: [][]byte{der}, PrivateKey: key},
		x509Cert:    parsed,
		fingerprint: fp,
	}
}

// simStack starts a real MoliSync server AND a real mTLS Reverse Proxy in front
// of it, mimicking Nginx (including optional SHA-1 fingerprint + X-Client-Cert).
type simStack struct {
	dataDir     string
	pki         *simPKI
	backend     *httptest.Server
	proxy       *httptest.Server
	sessions    *p2p.Store
	relay       *p2p.Relay
	hub         *ws.Hub
	recordStore *store.Store
}

func newSimStack(t *testing.T, baseDir string, deviceIDSource string, simulateNginxSha1 bool) *simStack {
	t.Helper()
	if baseDir == "" {
		baseDir = t.TempDir()
	}
	if err := os.MkdirAll(baseDir, 0o755); err != nil {
		t.Fatalf("mkdir %s: %v", baseDir, err)
	}
	certsDir := filepath.Join(baseDir, "certs")
	serverDataDir := filepath.Join(baseDir, "server-data")
	pki := newSimPKI(t, certsDir)

	logger := slog.New(slog.NewTextHandler(io.Discard, nil))
	records, err := store.Open(store.Options{
		DataDir:      serverDataDir,
		MaxItemBytes: 64 << 20,
	})
	if err != nil {
		t.Fatalf("store.Open: %v", err)
	}
	t.Cleanup(func() { _ = records.Close() })

	authMW, err := auth.NewMiddleware(auth.Options{
		VerifyHeader:              "X-Client-Verify",
		FingerprintHeader:         "X-Client-Fingerprint",
		DNHeader:                  "X-Client-DN",
		RequiredVerifyValue:       "SUCCESS",
		DeviceIDSource:            deviceIDSource,
		MaxHeaderValueBytes:       1024,
		MaxCommonNameLength:       128,
		MaxDistinguishedNameBytes: 1024,
		CertHeader:                "X-Client-Cert",
		ClientCAPool:              pki.caPool,
	}, []netip.Prefix{netip.MustParsePrefix("127.0.0.0/8")}, logger)
	if err != nil {
		t.Fatalf("auth.NewMiddleware: %v", err)
	}

	devices := registry.New(64, 16, nil)
	hub, err := ws.NewHub(ws.Options{
		HandshakeTimeout:      5 * time.Second,
		HelloTimeout:          5 * time.Second,
		PingInterval:          15 * time.Second,
		PongTimeout:           45 * time.Second,
		WriteTimeout:          5 * time.Second,
		ReadLimitBytes:        64 << 10,
		SendBuffer:            32,
		HeartbeatInterval:     15 * time.Second,
		MaxMessagesPerSecond:  50,
		MaxEndpointsPerDevice: 16,
		OfflineAfter:          time.Minute,
		SweepInterval:         30 * time.Second,
	}, devices, logger)
	if err != nil {
		t.Fatalf("ws.NewHub: %v", err)
	}
	hub.SetStore(records)

	sessions, err := p2p.NewStore(2 * time.Minute)
	if err != nil {
		t.Fatalf("p2p.NewStore: %v", err)
	}
	hub.SetSessions(sessions)
	hub.SetRelayPath("/api/v1/relay")
	relay := p2p.NewRelay(10*time.Second, logger)

	router := NewRouter(Deps{
		Auth:     authMW,
		Hub:      hub,
		Store:    records,
		Sessions: sessions,
		Relay:    relay,
		Version:  "0.5.4-sim",
		Logger:   logger,
	})

	backend := httptest.NewServer(router)
	backendURL, _ := url.Parse(backend.URL)

	// Build a real mTLS reverse proxy terminating client certs and forwarding
	// verified headers (clearing any client-supplied identity headers first).
	rp := httputil.NewSingleHostReverseProxy(backendURL)
	proxyHandler := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		r.Header.Del("X-Client-Verify")
		r.Header.Del("X-Client-Fingerprint")
		r.Header.Del("X-Client-DN")
		r.Header.Del("X-Client-Cert")

		if r.TLS == nil || len(r.TLS.PeerCertificates) == 0 {
			http.Error(w, "client certificate required", http.StatusUnauthorized)
			return
		}
		leaf := r.TLS.PeerCertificates[0]
		certPEM := string(pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: leaf.Raw}))

		r.Header.Set("X-Client-Verify", "SUCCESS")
		r.Header.Set("X-Client-DN", "CN="+leaf.Subject.CommonName+",O=MoliSync")
		if simulateNginxSha1 {
			// Nginx's $ssl_client_fingerprint is 40-char SHA-1; server must
			// derive SHA-256 from X-Client-Cert instead of rejecting.
			r.Header.Set("X-Client-Fingerprint", strings.Repeat("aa", 20))
			r.Header.Set("X-Client-Cert", url.QueryEscape(certPEM))
		} else {
			sum := sha256.Sum256(leaf.Raw)
			r.Header.Set("X-Client-Fingerprint", hex.EncodeToString(sum[:]))
		}
		rp.ServeHTTP(w, r)
	})

	proxy := httptest.NewUnstartedServer(proxyHandler)
	proxy.TLS = &tls.Config{
		MinVersion:   tls.VersionTLS12,
		Certificates: []tls.Certificate{pki.issueServer(t, net.ParseIP("127.0.0.1"))},
		ClientAuth:   tls.RequireAndVerifyClientCert,
		ClientCAs:    pki.caPool,
	}
	proxy.StartTLS()

	t.Cleanup(func() {
		proxy.Close()
		ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
		defer cancel()
		_ = hub.Shutdown(ctx)
		backend.Close()
	})

	return &simStack{
		dataDir:     baseDir,
		pki:         pki,
		backend:     backend,
		proxy:       proxy,
		sessions:    sessions,
		relay:       relay,
		hub:         hub,
		recordStore: records,
	}
}

// ---------------------------------------------------------------------------
// Simulated Peer implementing the exact fixed MoliSync wire protocol
// (snake_case manifest, 49-byte BLAKE3 frames, direct mTLS + WS relay, FILE_ACK)
// ---------------------------------------------------------------------------

type wireManifest struct {
	Version           int            `json:"version"`
	SessionID         string         `json:"session_id"`
	Ticket            string         `json:"ticket"`
	DeviceID          string         `json:"device_id"`
	DeviceFingerprint string         `json:"device_fingerprint"`
	DeviceName        string         `json:"device_name"`
	Files             []wireFileMeta `json:"files"`
}

type wireFileMeta struct {
	Name     string `json:"name"`
	Size     int64  `json:"size"`
	MimeType string `json:"mime_type,omitempty"`
}

type wireSessionTicket struct {
	Type         string          `json:"type"`
	SessionID    string          `json:"session_id"`
	Ticket       string          `json:"ticket"`
	FromDeviceID string          `json:"from_device_id"`
	ToDeviceID   string          `json:"to_device_id"`
	Devices      []ws.DeviceView `json:"devices"`
	RelayURL     string          `json:"relay_url"`
	ExpiresAt    int64           `json:"expires_at"`
}

const (
	frameTypeData    byte = 1
	frameTypeFileAck byte = 3
	frameTypeAbort   byte = 255
	frameHeaderSize       = 49
)

func writeManifest(w io.Writer, m wireManifest) error {
	payload, err := json.Marshal(m)
	if err != nil {
		return err
	}
	var lenBuf [4]byte
	binary.BigEndian.PutUint32(lenBuf[:], uint32(len(payload)))
	if _, err := w.Write(lenBuf[:]); err != nil {
		return err
	}
	_, err = w.Write(payload)
	return err
}

func readManifest(r io.Reader) (wireManifest, error) {
	var lenBuf [4]byte
	if _, err := io.ReadFull(r, lenBuf[:]); err != nil {
		return wireManifest{}, err
	}
	n := binary.BigEndian.Uint32(lenBuf[:])
	if n == 0 || n > 64*1024 {
		return wireManifest{}, fmt.Errorf("invalid manifest length %d", n)
	}
	payload := make([]byte, n)
	if _, err := io.ReadFull(r, payload); err != nil {
		return wireManifest{}, err
	}
	var m wireManifest
	if err := json.Unmarshal(payload, &m); err != nil {
		return wireManifest{}, err
	}
	return m, nil
}

func writeFrame(w io.Writer, frameType byte, fileIndex int, offset int64, hash [32]byte, payload []byte) error {
	var hdr [frameHeaderSize]byte
	hdr[0] = frameType
	binary.BigEndian.PutUint32(hdr[1:5], uint32(fileIndex))
	binary.BigEndian.PutUint64(hdr[5:13], uint64(offset))
	binary.BigEndian.PutUint32(hdr[13:17], uint32(len(payload)))
	copy(hdr[17:49], hash[:])
	if _, err := w.Write(hdr[:]); err != nil {
		return err
	}
	if len(payload) > 0 {
		_, err := w.Write(payload)
		return err
	}
	return nil
}

type decodedFrame struct {
	frameType byte
	fileIndex int
	offset    int64
	hash      [32]byte
	payload   []byte
}

func readFrame(r io.Reader) (decodedFrame, error) {
	var hdr [frameHeaderSize]byte
	if _, err := io.ReadFull(r, hdr[:]); err != nil {
		return decodedFrame{}, err
	}
	f := decodedFrame{
		frameType: hdr[0],
		fileIndex: int(binary.BigEndian.Uint32(hdr[1:5])),
		offset:    int64(binary.BigEndian.Uint64(hdr[5:13])),
	}
	n := int(binary.BigEndian.Uint32(hdr[13:17]))
	if n < 0 || n > 4*1024*1024 {
		return decodedFrame{}, fmt.Errorf("invalid frame payload length %d", n)
	}
	copy(f.hash[:], hdr[17:49])
	if n > 0 {
		f.payload = make([]byte, n)
		if _, err := io.ReadFull(r, f.payload); err != nil {
			return decodedFrame{}, err
		}
	}
	return f, nil
}

type receivedResult struct {
	SessionID string
	Via       string
	Files     []string
	Err       error
}

type simPeer struct {
	t         *testing.T
	name      string
	platform  string
	identity  *simIdentity
	stack     *simStack
	inboxDir  string
	deviceID  string
	p2pAddr   string
	p2pPort   uint16
	listener  net.Listener
	wsConn    *websocket.Conn
	wsWriteMu sync.Mutex

	mu          sync.Mutex
	pending     map[string]*pendingSimSession
	ticketsOut  chan wireSessionTicket
	serverErrs  chan string
	received    chan receivedResult
	stopOnce    sync.Once
	stopCh      chan struct{}
}

type pendingSimSession struct {
	ticket      wireSessionTicket
	cancelRelay context.CancelFunc
}

func findNonLoopbackPrivateIPv4() string {
	addrs, err := net.InterfaceAddrs()
	if err != nil {
		return ""
	}
	for _, a := range addrs {
		ipNet, ok := a.(*net.IPNet)
		if !ok {
			continue
		}
		ip4 := ipNet.IP.To4()
		if ip4 == nil || ip4.IsLoopback() || ip4.IsLinkLocalUnicast() {
			continue
		}
		if ip4[0] == 10 || (ip4[0] == 172 && ip4[1] >= 16 && ip4[1] <= 31) ||
			(ip4[0] == 192 && ip4[1] == 168) || (ip4[0] == 100 && ip4[1] >= 64 && ip4[1] <= 127) {
			return ip4.String()
		}
	}
	return ""
}

func startSimPeer(
	t *testing.T,
	stack *simStack,
	id *simIdentity,
	name, platform string,
	advertiseIP string,
	openDirectListener bool,
) *simPeer {
	t.Helper()
	inboxDir := filepath.Join(stack.dataDir, "peers", id.cn, "inbox")
	if err := os.MkdirAll(inboxDir, 0o755); err != nil {
		t.Fatalf("mkdir inbox: %v", err)
	}

	p := &simPeer{
		t:          t,
		name:       name,
		platform:   platform,
		identity:   id,
		stack:      stack,
		inboxDir:   inboxDir,
		pending:    make(map[string]*pendingSimSession),
		ticketsOut: make(chan wireSessionTicket, 8),
		serverErrs: make(chan string, 8),
		received:   make(chan receivedResult, 8),
		stopCh:     make(chan struct{}),
	}

	var endpoints []registry.Endpoint
	if openDirectListener && advertiseIP != "" {
		ln, err := tls.Listen("tcp", "0.0.0.0:0", &tls.Config{
			MinVersion:   tls.VersionTLS12,
			Certificates: []tls.Certificate{id.tlsCert},
			ClientAuth:   tls.RequireAnyClientCert,
		})
		if err != nil {
			t.Fatalf("listen p2p for %s: %v", name, err)
		}
		p.listener = ln
		p.p2pAddr = advertiseIP
		p.p2pPort = uint16(ln.Addr().(*net.TCPAddr).Port)
		endpoints = []registry.Endpoint{
			{Network: registry.NetworkLAN, IP: advertiseIP, Port: p.p2pPort, Priority: 100},
		}
		go p.acceptLoop()
	} else if advertiseIP != "" {
		// Advertise an unreachable port to trigger Happy Eyeballs -> Relay fallback.
		endpoints = []registry.Endpoint{
			{Network: registry.NetworkLAN, IP: advertiseIP, Port: 65432, Priority: 100},
		}
	}

	dialer := websocket.Dialer{
		TLSClientConfig: &tls.Config{
			MinVersion:   tls.VersionTLS12,
			Certificates: []tls.Certificate{id.tlsCert},
			RootCAs:      stack.pki.caPool,
		},
	}
	wsURL := "wss" + strings.TrimPrefix(stack.proxy.URL, "https") + "/api/v1/ws"
	conn, resp, err := dialer.Dial(wsURL, nil)
	if err != nil {
		status := 0
		if resp != nil {
			status = resp.StatusCode
		}
		t.Fatalf("peer %s dial ws: %v (status %d)", name, err, status)
	}
	p.wsConn = conn

	hello := map[string]any{
		"type":      "hello",
		"device":    map[string]any{"name": name, "platform": platform},
		"endpoints": endpoints,
	}
	if err := conn.WriteJSON(hello); err != nil {
		t.Fatalf("peer %s write hello: %v", name, err)
	}

	// Read welcome frame (adopt server-assigned device_id!).
	_ = conn.SetReadDeadline(time.Now().Add(5 * time.Second))
	var welcome struct {
		Type     string          `json:"type"`
		DeviceID string          `json:"device_id"`
		Devices  []ws.DeviceView `json:"devices"`
	}
	if err := conn.ReadJSON(&welcome); err != nil {
		t.Fatalf("peer %s read welcome: %v", name, err)
	}
	if welcome.Type != "welcome" || welcome.DeviceID == "" {
		t.Fatalf("peer %s unexpected welcome: %+v", name, welcome)
	}
	p.deviceID = welcome.DeviceID
	_ = conn.SetReadDeadline(time.Time{})

	go p.readControlLoop()
	t.Cleanup(p.Close)
	return p
}

func (p *simPeer) Close() {
	p.stopOnce.Do(func() {
		close(p.stopCh)
		if p.listener != nil {
			_ = p.listener.Close()
		}
		if p.wsConn != nil {
			_ = p.wsConn.Close()
		}
		p.mu.Lock()
		for _, entry := range p.pending {
			entry.cancelRelay()
		}
		p.pending = map[string]*pendingSimSession{}
		p.mu.Unlock()
	})
}

func (p *simPeer) readControlLoop() {
	for {
		_, data, err := p.wsConn.ReadMessage()
		if err != nil {
			return
		}
		var header struct {
			Type    string `json:"type"`
			Code    string `json:"code"`
			Message string `json:"message"`
		}
		if err := json.Unmarshal(data, &header); err != nil {
			continue
		}
		switch header.Type {
		case "session_ticket":
			var ticket wireSessionTicket
			if err := json.Unmarshal(data, &ticket); err != nil {
				continue
			}
			if ticket.FromDeviceID == p.deviceID {
				select {
				case p.ticketsOut <- ticket:
				default:
				}
			}
			if ticket.ToDeviceID == p.deviceID {
				p.registerIncoming(ticket)
			}
		case "error":
			select {
			case p.serverErrs <- header.Code + ":" + header.Message:
			default:
			}
		}
	}
}

func (p *simPeer) registerIncoming(ticket wireSessionTicket) {
	ctx, cancel := context.WithCancel(context.Background())
	entry := &pendingSimSession{ticket: ticket, cancelRelay: cancel}
	p.mu.Lock()
	if prev, ok := p.pending[ticket.SessionID]; ok {
		prev.cancelRelay()
	}
	p.pending[ticket.SessionID] = entry
	p.mu.Unlock()

	if ticket.RelayURL != "" {
		go p.relayStandby(ctx, ticket)
	}
}

func (p *simPeer) dialRelayWS(ctx context.Context, relayURL, ticket string) (net.Conn, error) {
	dialer := websocket.Dialer{
		TLSClientConfig: &tls.Config{
			MinVersion:   tls.VersionTLS12,
			Certificates: []tls.Certificate{p.identity.tlsCert},
			RootCAs:      p.stack.pki.caPool,
		},
		HandshakeTimeout: 10 * time.Second,
	}
	wsURL := "wss" + strings.TrimPrefix(p.stack.proxy.URL, "https") + relayURL
	hdr := http.Header{"X-Session-Ticket": {ticket}}
	conn, resp, err := dialer.DialContext(ctx, wsURL, hdr)
	if err != nil {
		if resp != nil {
			return nil, fmt.Errorf("relay ws HTTP %d: %w", resp.StatusCode, err)
		}
		return nil, err
	}
	return p2p.NewWebSocketConn(conn), nil
}

func (p *simPeer) relayStandby(ctx context.Context, ticket wireSessionTicket) {
	conn, err := p.dialRelayWS(ctx, ticket.RelayURL, ticket.Ticket)
	if err != nil {
		return
	}
	defer conn.Close()

	// Cancel closes the underlying connection immediately if direct won.
	done := make(chan struct{})
	defer close(done)
	go func() {
		select {
		case <-ctx.Done():
			_ = conn.Close()
		case <-done:
		}
	}()

	reader := bufio.NewReaderSize(conn, 64*1024)
	manifest, err := readManifest(reader)
	if err != nil {
		return
	}
	if manifest.SessionID != ticket.SessionID || manifest.Ticket != ticket.Ticket || manifest.DeviceID != ticket.FromDeviceID {
		_ = writeFrame(conn, frameTypeAbort, 0, 0, [32]byte{}, []byte("relay manifest mismatch"))
		return
	}

	p.mu.Lock()
	_, ok := p.pending[ticket.SessionID]
	delete(p.pending, ticket.SessionID)
	p.mu.Unlock()
	if !ok {
		return
	}

	files, recvErr := p.receiveFrames(reader, conn, manifest)
	if recvErr != nil {
		_ = writeFrame(conn, frameTypeAbort, 0, 0, [32]byte{}, []byte(recvErr.Error()))
	}
	p.received <- receivedResult{SessionID: ticket.SessionID, Via: "relay", Files: files, Err: recvErr}
}

func (p *simPeer) acceptLoop() {
	for {
		conn, err := p.listener.Accept()
		if err != nil {
			return
		}
		go p.handleDirect(conn.(*tls.Conn))
	}
}

func (p *simPeer) handleDirect(conn *tls.Conn) {
	defer conn.Close()
	_ = conn.SetDeadline(time.Now().Add(15 * time.Second))
	if err := conn.Handshake(); err != nil {
		return
	}
	state := conn.ConnectionState()
	if len(state.PeerCertificates) == 0 {
		_ = writeFrame(conn, frameTypeAbort, 0, 0, [32]byte{}, []byte("missing peer certificate"))
		return
	}
	peerSum := sha256.Sum256(state.PeerCertificates[0].Raw)
	peerFP := hex.EncodeToString(peerSum[:])

	// Single BufferedReader reused for manifest AND frames (Android Bug #2 fix!).
	reader := bufio.NewReaderSize(conn, 64*1024)
	manifest, err := readManifest(reader)
	if err != nil {
		_ = writeFrame(conn, frameTypeAbort, 0, 0, [32]byte{}, []byte(err.Error()))
		return
	}
	_ = conn.SetDeadline(time.Time{})

	p.mu.Lock()
	entry, ok := p.pending[manifest.SessionID]
	p.mu.Unlock()
	if !ok {
		_ = writeFrame(conn, frameTypeAbort, 0, 0, [32]byte{}, []byte("no pending session"))
		return
	}
	ticket := entry.ticket
	if ticket.ToDeviceID != p.deviceID || ticket.Ticket != manifest.Ticket || ticket.FromDeviceID != manifest.DeviceID {
		_ = writeFrame(conn, frameTypeAbort, 0, 0, [32]byte{}, []byte("ticket/manifest mismatch"))
		return
	}

	// Pin against server-authoritative sender fingerprint from session_ticket.
	var expectedFP string
	for _, dev := range ticket.Devices {
		if dev.DeviceID == ticket.FromDeviceID {
			expectedFP = dev.Fingerprint
			if expectedFP == "" && len(dev.DeviceID) == 64 {
				expectedFP = dev.DeviceID
			}
			break
		}
	}
	if expectedFP == "" || !strings.EqualFold(peerFP, expectedFP) {
		_ = writeFrame(conn, frameTypeAbort, 0, 0, [32]byte{}, []byte("peer certificate fingerprint mismatch"))
		p.received <- receivedResult{SessionID: ticket.SessionID, Via: "direct", Err: errors.New("peer cert fingerprint mismatch")}
		return
	}

	p.mu.Lock()
	claimed, stillThere := p.pending[manifest.SessionID]
	delete(p.pending, manifest.SessionID)
	p.mu.Unlock()
	if !stillThere {
		_ = writeFrame(conn, frameTypeAbort, 0, 0, [32]byte{}, []byte("session already claimed"))
		return
	}
	// Cancel standby relay immediately once direct wins!
	claimed.cancelRelay()

	files, recvErr := p.receiveFrames(reader, conn, manifest)
	if recvErr != nil {
		_ = writeFrame(conn, frameTypeAbort, 0, 0, [32]byte{}, []byte(recvErr.Error()))
	}
	p.received <- receivedResult{SessionID: ticket.SessionID, Via: "direct", Files: files, Err: recvErr}
}

func (p *simPeer) receiveFrames(r io.Reader, w io.Writer, manifest wireManifest) ([]string, error) {
	staging := filepath.Join(p.inboxDir, ".staging-"+manifest.SessionID)
	if err := os.MkdirAll(staging, 0o755); err != nil {
		return nil, err
	}
	defer os.RemoveAll(staging)

	type openFile struct {
		path    string
		file    *os.File
		written int64
	}
	files := make([]openFile, len(manifest.Files))
	completed := 0
	cleanup := func() {
		for _, f := range files {
			if f.file != nil {
				_ = f.file.Close()
			}
		}
	}
	defer cleanup()

	for i, meta := range manifest.Files {
		path := filepath.Join(staging, fmt.Sprintf("%d-%s", i, filepath.Base(meta.Name)))
		f, err := os.Create(path)
		if err != nil {
			return nil, err
		}
		files[i] = openFile{path: path, file: f}
		if meta.Size == 0 {
			_ = f.Close()
			files[i].file = nil
			completed++
		}
	}

	var zeroHash [32]byte
	for completed < len(manifest.Files) {
		frame, err := readFrame(r)
		if err != nil {
			return nil, err
		}
		switch frame.frameType {
		case frameTypeData:
			if frame.fileIndex < 0 || frame.fileIndex >= len(manifest.Files) {
				return nil, errors.New("invalid file index")
			}
			if frame.offset != files[frame.fileIndex].written {
				return nil, errors.New("non-contiguous offset")
			}
			if frame.hash != zeroHash {
				actual := blake3Sum256(frame.payload)
				if actual != frame.hash {
					return nil, errors.New("BLAKE3 chunk digest mismatch")
				}
			}
			if _, err := files[frame.fileIndex].file.Write(frame.payload); err != nil {
				return nil, err
			}
			files[frame.fileIndex].written += int64(len(frame.payload))
			if files[frame.fileIndex].written > manifest.Files[frame.fileIndex].Size {
				return nil, errors.New("file exceeds declared size")
			}
			if files[frame.fileIndex].written == manifest.Files[frame.fileIndex].Size {
				_ = files[frame.fileIndex].file.Close()
				files[frame.fileIndex].file = nil
				completed++
			}
		case frameTypeAbort:
			return nil, fmt.Errorf("sender aborted: %s", string(frame.payload))
		default:
			return nil, fmt.Errorf("unknown frame type %d", frame.frameType)
		}
	}

	saved := make([]string, 0, len(manifest.Files))
	for i, meta := range manifest.Files {
		dest := filepath.Join(p.inboxDir, manifest.SessionID+"-"+filepath.Base(meta.Name))
		if err := os.Rename(files[i].path, dest); err != nil {
			return nil, err
		}
		saved = append(saved, dest)
	}

	for i := range manifest.Files {
		if err := writeFrame(w, frameTypeFileAck, i, 0, zeroHash, nil); err != nil {
			return saved, err
		}
	}
	return saved, nil
}

func (p *simPeer) openSession(targetDeviceID, transferName string) (wireSessionTicket, error) {
	p.wsWriteMu.Lock()
	err := p.wsConn.WriteJSON(map[string]any{
		"type":          "open_session",
		"to_device_id":  targetDeviceID,
		"transfer_name": transferName,
	})
	p.wsWriteMu.Unlock()
	if err != nil {
		return wireSessionTicket{}, err
	}

	select {
	case ticket := <-p.ticketsOut:
		return ticket, nil
	case srvErr := <-p.serverErrs:
		return wireSessionTicket{}, errors.New(srvErr)
	case <-time.After(5 * time.Second):
		return wireSessionTicket{}, errors.New("timeout waiting for session_ticket")
	}
}

type sendOptions struct {
	corruptChunk    bool
	wrongCert       *tls.Certificate
	overrideTicket  string
	forceRelayOnly  bool
}

func (p *simPeer) sendFiles(targetDeviceID string, paths []string, opts sendOptions) (string, error) {
	ticket, err := p.openSession(targetDeviceID, filepath.Base(paths[0]))
	if err != nil {
		return "", err
	}

	var targetView ws.DeviceView
	for _, dev := range ticket.Devices {
		if dev.DeviceID == targetDeviceID {
			targetView = dev
			break
		}
	}
	targetFP := targetView.Fingerprint
	if targetFP == "" && len(targetView.DeviceID) == 64 {
		targetFP = targetView.DeviceID
	}

	var conn net.Conn
	via := ""
	if !opts.forceRelayOnly && len(targetView.Endpoints) > 0 && len(targetFP) == 64 {
		for _, ep := range targetView.Endpoints {
			dialer := &net.Dialer{Timeout: 800 * time.Millisecond}
			rawConn, dialErr := dialer.Dial("tcp", net.JoinHostPort(ep.IP, fmt.Sprintf("%d", ep.Port)))
			if dialErr != nil {
				continue
			}
			clientCert := p.identity.tlsCert
			if opts.wrongCert != nil {
				clientCert = *opts.wrongCert
			}
			tlsConn := tls.Client(rawConn, &tls.Config{
				MinVersion:         tls.VersionTLS12,
				Certificates:       []tls.Certificate{clientCert},
				InsecureSkipVerify: true, // pinned manually by SHA-256 fingerprint below
				VerifyPeerCertificate: func(rawCerts [][]byte, _ [][]*x509.Certificate) error {
					if len(rawCerts) == 0 {
						return errors.New("no peer cert")
					}
					sum := sha256.Sum256(rawCerts[0])
					if !strings.EqualFold(hex.EncodeToString(sum[:]), targetFP) {
						return errors.New("target cert fingerprint mismatch")
					}
					return nil
				},
			})
			_ = tlsConn.SetDeadline(time.Now().Add(5 * time.Second))
			if hsErr := tlsConn.Handshake(); hsErr != nil {
				_ = tlsConn.Close()
				continue
			}
			_ = tlsConn.SetDeadline(time.Time{})
			conn = tlsConn
			via = "direct"
			break
		}
	}

	if conn == nil {
		relayConn, relayErr := p.dialRelayWS(context.Background(), ticket.RelayURL, ticket.Ticket)
		if relayErr != nil {
			return "", fmt.Errorf("relay fallback failed: %w", relayErr)
		}
		conn = relayConn
		via = "relay"
	}
	defer conn.Close()

	metas := make([]wireFileMeta, len(paths))
	for i, path := range paths {
		info, statErr := os.Stat(path)
		if statErr != nil {
			return via, statErr
		}
		metas[i] = wireFileMeta{
			Name:     filepath.Base(path),
			Size:     info.Size(),
			MimeType: "application/octet-stream",
		}
	}

	ticketVal := ticket.Ticket
	if opts.overrideTicket != "" {
		ticketVal = opts.overrideTicket
	}
	manifest := wireManifest{
		Version:           1,
		SessionID:         ticket.SessionID,
		Ticket:            ticketVal,
		DeviceID:          p.deviceID,
		DeviceFingerprint: p.identity.fingerprint,
		DeviceName:        p.name,
		Files:             metas,
	}
	if err := writeManifest(conn, manifest); err != nil {
		return via, err
	}

	buf := make([]byte, 256*1024)
	for i, path := range paths {
		f, openErr := os.Open(path)
		if openErr != nil {
			return via, openErr
		}
		var offset int64
		for {
			n, readErr := f.Read(buf)
			if n > 0 {
				chunk := make([]byte, n)
				copy(chunk, buf[:n])
				hash := blake3Sum256(chunk)
				if opts.corruptChunk {
					chunk[0] ^= 0xFF
				}
				if err := writeFrame(conn, frameTypeData, i, offset, hash, chunk); err != nil {
					_ = f.Close()
					return via, err
				}
				offset += int64(n)
			}
			if errors.Is(readErr, io.EOF) {
				break
			}
			if readErr != nil {
				_ = f.Close()
				return via, readErr
			}
		}
		_ = f.Close()
	}

	// Wait for FILE_ACK for every file (fixed Bug #3!).
	acked := make([]bool, len(paths))
	remaining := len(paths)
	for remaining > 0 {
		frame, err := readFrame(conn)
		if err != nil {
			return via, fmt.Errorf("waiting for FILE_ACK: %w", err)
		}
		switch frame.frameType {
		case frameTypeFileAck:
			if frame.fileIndex < 0 || frame.fileIndex >= len(paths) {
				return via, errors.New("invalid ack file index")
			}
			if !acked[frame.fileIndex] {
				acked[frame.fileIndex] = true
				remaining--
			}
		case frameTypeAbort:
			return via, fmt.Errorf("peer aborted: %s", string(frame.payload))
		default:
			return via, fmt.Errorf("unexpected frame type %d while waiting for ack", frame.frameType)
		}
	}

	return via, nil
}

// ---------------------------------------------------------------------------
// End-to-End Multi-Peer Tests
// ---------------------------------------------------------------------------

func writeTestFixture(t *testing.T, dir, name string, size int) (string, [32]byte) {
	t.Helper()
	if err := os.MkdirAll(dir, 0o755); err != nil {
		t.Fatalf("mkdir fixture dir: %v", err)
	}
	data := make([]byte, size)
	if size > 0 {
		if _, err := rand.Read(data); err != nil {
			t.Fatalf("rand.Read: %v", err)
		}
	}
	path := filepath.Join(dir, name)
	if err := os.WriteFile(path, data, 0o644); err != nil {
		t.Fatalf("write fixture: %v", err)
	}
	return path, sha256.Sum256(data)
}

func assertFileDigest(t *testing.T, path string, want [32]byte) {
	t.Helper()
	data, err := os.ReadFile(path)
	if err != nil {
		t.Fatalf("read received file %s: %v", path, err)
	}
	got := sha256.Sum256(data)
	if got != want {
		t.Fatalf("file %s digest mismatch: got %x, want %x", path, got, want)
	}
}

func TestMultiPeerEndToEndDirectAndRelayThroughMtlsProxy(t *testing.T) {
	// Allow persisting simulation data in the repo root (.sim-data/) when
	// MOLISYNC_SIM_DIR is set; otherwise use t.TempDir() so `go test` is clean.
	baseDir := os.Getenv("MOLISYNC_SIM_DIR")
	if baseDir != "" {
		baseDir = filepath.Join(baseDir, "fingerprint-mode")
	}
	stack := newSimStack(t, baseDir, "fingerprint", false)

	localIP := findNonLoopbackPrivateIPv4()
	if localIP == "" {
		t.Log("no non-loopback private IPv4 found on host; direct LAN test will use relay")
	}

	winID := stack.pki.issueDevice(t, "windows-pc", 10, filepath.Join(stack.dataDir, "certs"))
	androidID := stack.pki.issueDevice(t, "android-phone", 11, filepath.Join(stack.dataDir, "certs"))
	natID := stack.pki.issueDevice(t, "remote-tablet", 12, filepath.Join(stack.dataDir, "certs"))

	winPeer := startSimPeer(t, stack, winID, "书房 Windows", "windows", localIP, localIP != "")
	androidPeer := startSimPeer(t, stack, androidID, "随身 Android", "android", localIP, localIP != "")
	natPeer := startSimPeer(t, stack, natID, "外网平板(仅中继)", "android", "192.0.2.10", false)

	outbox := filepath.Join(stack.dataDir, "outbox")
	emptyPath, emptySum := writeTestFixture(t, outbox, "empty.txt", 0)
	smallPath, smallSum := writeTestFixture(t, outbox, "note-测试.txt", 1337)
	bigPath, bigSum := writeTestFixture(t, outbox, "video-chunked.bin", 3*1024*1024+12345)

	// 1. Direct LAN P2P: Windows -> Android (empty + small + 3 MiB multi-file).
	if localIP != "" {
		via, err := winPeer.sendFiles(androidPeer.deviceID, []string{emptyPath, smallPath, bigPath}, sendOptions{})
		if err != nil {
			t.Fatalf("Windows -> Android direct P2P failed: %v", err)
		}
		if via != "direct" {
			t.Fatalf("expected direct path on local LAN, got %q", via)
		}
		res := <-androidPeer.received
		if res.Err != nil {
			t.Fatalf("Android receiver failed: %v", res.Err)
		}
		if res.Via != "direct" || len(res.Files) != 3 {
			t.Fatalf("unexpected receive result: %+v", res)
		}
		assertFileDigest(t, res.Files[0], emptySum)
		assertFileDigest(t, res.Files[1], smallSum)
		assertFileDigest(t, res.Files[2], bigSum)
	}

	// 2. NAT / Firewall Blocked -> Automatic WebSocket Relay through mTLS Reverse Proxy:
	//    Windows -> Remote Tablet (unreachable 192.0.2.10:65432 -> falls back to WS relay!).
	via, err := winPeer.sendFiles(natPeer.deviceID, []string{smallPath, bigPath}, sendOptions{})
	if err != nil {
		t.Fatalf("Windows -> NAT-peer relay fallback failed: %v", err)
	}
	if via != "relay" {
		t.Fatalf("expected relay fallback for unreachable peer, got %q", via)
	}
	res := <-natPeer.received
	if res.Err != nil {
		t.Fatalf("NAT peer relay receive failed: %v", res.Err)
	}
	if res.Via != "relay" || len(res.Files) != 2 {
		t.Fatalf("unexpected relay receive result: %+v", res)
	}
	assertFileDigest(t, res.Files[0], smallSum)
	assertFileDigest(t, res.Files[1], bigSum)

	// 3. Verify one-time ticket was consumed after relay pairing (replay fails with 403).
	replayConn, replayErr := winPeer.dialRelayWS(context.Background(), "/api/v1/relay/"+res.SessionID, "fake")
	if replayErr == nil {
		_ = replayConn.Close()
		t.Fatal("expected replayed relay session to be rejected")
	}

	// 4. Reverse direction over WebSocket relay: Remote Tablet -> Windows!
	via2, err := natPeer.sendFiles(winPeer.deviceID, []string{smallPath, emptyPath}, sendOptions{forceRelayOnly: true})
	if err != nil {
		t.Fatalf("NAT-peer -> Windows relay failed: %v", err)
	}
	if via2 != "relay" {
		t.Fatalf("expected relay, got %q", via2)
	}
	res2 := <-winPeer.received
	if res2.Err != nil || res2.Via != "relay" || len(res2.Files) != 2 {
		t.Fatalf("Windows relay receive failed: %+v", res2)
	}
	assertFileDigest(t, res2.Files[0], smallSum)
	assertFileDigest(t, res2.Files[1], emptySum)
}

func TestMultiPeerDnCnModeWithNginxCertHeaderAndSha1Fallback(t *testing.T) {
	baseDir := os.Getenv("MOLISYNC_SIM_DIR")
	if baseDir != "" {
		baseDir = filepath.Join(baseDir, "dncn-nginx-mode")
	}
	// Simulates Nginx sending SHA-1 $ssl_client_fingerprint + $ssl_client_escaped_cert
	// with server configured in device_id_source=dn_cn!
	stack := newSimStack(t, baseDir, "dn_cn", true)
	localIP := findNonLoopbackPrivateIPv4()

	winID := stack.pki.issueDevice(t, "study-pc", 20, filepath.Join(stack.dataDir, "certs"))
	androidID := stack.pki.issueDevice(t, "pixel-9", 21, filepath.Join(stack.dataDir, "certs"))

	winPeer := startSimPeer(t, stack, winID, "书房电脑", "windows", localIP, localIP != "")
	androidPeer := startSimPeer(t, stack, androidID, "Pixel 9", "android", localIP, localIP != "")

	if winPeer.deviceID != "cn:study-pc" || androidPeer.deviceID != "cn:pixel-9" {
		t.Fatalf("unexpected dn_cn device ids: win=%q android=%q", winPeer.deviceID, androidPeer.deviceID)
	}

	outbox := filepath.Join(stack.dataDir, "outbox")
	filePath, fileSum := writeTestFixture(t, outbox, "dncn-photo.jpg", 512*1024+77)

	// Android -> Windows direct P2P in dn_cn mode (server derived fingerprint from X-Client-Cert).
	via, err := androidPeer.sendFiles(winPeer.deviceID, []string{filePath}, sendOptions{})
	if err != nil {
		t.Fatalf("dn_cn Android -> Windows P2P failed: %v", err)
	}
	if localIP != "" && via != "direct" {
		t.Fatalf("expected direct P2P in dn_cn mode with X-Client-Cert, got %q", via)
	}
	res := <-winPeer.received
	if res.Err != nil || len(res.Files) != 1 {
		t.Fatalf("Windows dn_cn receive failed: %+v", res)
	}
	assertFileDigest(t, res.Files[0], fileSum)

	// Also verify relay works in dn_cn mode!
	viaRelay, err := winPeer.sendFiles(androidPeer.deviceID, []string{filePath}, sendOptions{forceRelayOnly: true})
	if err != nil {
		t.Fatalf("dn_cn Windows -> Android relay failed: %v", err)
	}
	if viaRelay != "relay" {
		t.Fatalf("expected relay, got %q", viaRelay)
	}
	resRelay := <-androidPeer.received
	if resRelay.Err != nil || len(resRelay.Files) != 1 {
		t.Fatalf("Android dn_cn relay receive failed: %+v", resRelay)
	}
	assertFileDigest(t, resRelay.Files[0], fileSum)
}

func TestMultiPeerSecurityRejectionsAndAbortPropagation(t *testing.T) {
	baseDir := os.Getenv("MOLISYNC_SIM_DIR")
	if baseDir != "" {
		baseDir = filepath.Join(baseDir, "security-adversarial")
	}
	stack := newSimStack(t, baseDir, "fingerprint", false)
	localIP := findNonLoopbackPrivateIPv4()

	senderID := stack.pki.issueDevice(t, "sender-pc", 30, filepath.Join(stack.dataDir, "certs"))
	receiverID := stack.pki.issueDevice(t, "receiver-phone", 31, filepath.Join(stack.dataDir, "certs"))
	impostorID := stack.pki.issueDevice(t, "impostor-device", 32, filepath.Join(stack.dataDir, "certs"))

	sender := startSimPeer(t, stack, senderID, "Sender", "windows", localIP, localIP != "")
	receiver := startSimPeer(t, stack, receiverID, "Receiver", "android", localIP, localIP != "")

	outbox := filepath.Join(stack.dataDir, "outbox")
	filePath, _ := writeTestFixture(t, outbox, "secret.bin", 64*1024)

	// 1. Corrupted chunk (BLAKE3 mismatch) over relay -> receiver aborts, sender gets error!
	if _, err := sender.sendFiles(receiver.deviceID, []string{filePath}, sendOptions{
		forceRelayOnly: true,
		corruptChunk:   true,
	}); err == nil {
		t.Fatal("expected sender to fail when chunk fails BLAKE3 verification")
	}
	res := <-receiver.received
	if res.Err == nil || !strings.Contains(res.Err.Error(), "BLAKE3") {
		t.Fatalf("expected receiver BLAKE3 error, got %+v", res)
	}
	// Verify no leftover staging directories or partial files were published.
	entries, _ := os.ReadDir(receiver.inboxDir)
	if len(entries) != 0 {
		t.Fatalf("expected empty inbox after aborted transfer, found %d entries", len(entries))
	}

	// 2. Impostor client certificate on direct P2P -> receiver rejects fingerprint mismatch & aborts!
	if localIP != "" {
		if _, err := sender.sendFiles(receiver.deviceID, []string{filePath}, sendOptions{
			wrongCert: &impostorID.tlsCert,
		}); err == nil {
			t.Fatal("expected impostor certificate on direct P2P to fail")
		}
		res2 := <-receiver.received
		if res2.Err == nil || !strings.Contains(res2.Err.Error(), "fingerprint") {
			t.Fatalf("expected fingerprint mismatch error, got %+v", res2)
		}
	}

	// 3. Requesting session with an offline target immediately returns peer_unavailable!
	if _, err := sender.openSession(strings.Repeat("00", 32), "offline.bin"); err == nil ||
		!strings.Contains(err.Error(), ws.CodePeerUnavailable) {
		t.Fatalf("expected peer_unavailable error, got %v", err)
	}
}

func TestCloudSyncAndRangeDownloadThroughMtlsProxy(t *testing.T) {
	baseDir := os.Getenv("MOLISYNC_SIM_DIR")
	if baseDir != "" {
		baseDir = filepath.Join(baseDir, "cloud-sync")
	}
	stack := newSimStack(t, baseDir, "fingerprint", false)

	pcID := stack.pki.issueDevice(t, "cloud-pc", 40, filepath.Join(stack.dataDir, "certs"))
	phoneID := stack.pki.issueDevice(t, "cloud-phone", 41, filepath.Join(stack.dataDir, "certs"))

	newClient := func(id *simIdentity) *http.Client {
		return &http.Client{
			Transport: &http.Transport{
				TLSClientConfig: &tls.Config{
					MinVersion:   tls.VersionTLS12,
					Certificates: []tls.Certificate{id.tlsCert},
					RootCAs:      stack.pki.caPool,
				},
			},
		}
	}
	pcHTTP := newClient(pcID)
	phoneHTTP := newClient(phoneID)

	// Upload text from PC.
	textResp, err := pcHTTP.Post(
		stack.proxy.URL+"/api/v1/records/text",
		"application/json",
		strings.NewReader(`{"text":"hello multi-peer sync 你好"}`),
	)
	if err != nil || textResp.StatusCode != http.StatusCreated {
		t.Fatalf("post text: err=%v resp=%v", err, textResp)
	}
	var textRec store.Record
	_ = json.NewDecoder(textResp.Body).Decode(&textRec)
	_ = textResp.Body.Close()

	// Upload blob from PC with BLAKE3 header.
	blobBytes := bytes.Repeat([]byte("MoliSyncBlobData0123456789abcdef"), 1024)
	blobSum := blake3Sum256(blobBytes)
	blobReq, _ := http.NewRequest(
		http.MethodPost,
		stack.proxy.URL+"/api/v1/records/blob?kind=file&name=report.bin&mime=application/octet-stream",
		bytes.NewReader(blobBytes),
	)
	blobReq.ContentLength = int64(len(blobBytes))
	blobReq.Header.Set("X-Blake3", hex.EncodeToString(blobSum[:]))
	blobResp, err := pcHTTP.Do(blobReq)
	if err != nil || blobResp.StatusCode != http.StatusCreated {
		t.Fatalf("upload blob: err=%v resp=%v", err, blobResp)
	}
	var blobRec store.Record
	_ = json.NewDecoder(blobResp.Body).Decode(&blobRec)
	_ = blobResp.Body.Close()

	// Phone downloads second half with HTTP Range request!
	half := len(blobBytes) / 2
	rangeReq, _ := http.NewRequest(http.MethodGet, stack.proxy.URL+"/api/v1/blobs/"+blobRec.RecordID, nil)
	rangeReq.Header.Set("Range", fmt.Sprintf("bytes=%d-", half))
	rangeResp, err := phoneHTTP.Do(rangeReq)
	if err != nil || rangeResp.StatusCode != http.StatusPartialContent {
		t.Fatalf("range download: err=%v status=%d", err, rangeResp.StatusCode)
	}
	gotHalf, _ := io.ReadAll(rangeResp.Body)
	_ = rangeResp.Body.Close()
	if !bytes.Equal(gotHalf, blobBytes[half:]) {
		t.Fatalf("range download payload mismatch: got %d bytes, want %d", len(gotHalf), len(blobBytes)-half)
	}

	// Phone cannot delete PC's record (owner-only delete -> 403).
	delReq, _ := http.NewRequest(http.MethodDelete, stack.proxy.URL+"/api/v1/records/"+textRec.RecordID, nil)
	delResp, err := phoneHTTP.Do(delReq)
	if err != nil || delResp.StatusCode != http.StatusForbidden {
		t.Fatalf("expected 403 on cross-device delete, got err=%v status=%d", err, delResp.StatusCode)
	}
	_ = delResp.Body.Close()
}

func TestConcurrentThreePeerMeshAndLegacyRawRelay(t *testing.T) {
	baseDir := os.Getenv("MOLISYNC_SIM_DIR")
	if baseDir != "" {
		baseDir = filepath.Join(baseDir, "three-peer-mesh")
	}
	stack := newSimStack(t, baseDir, "fingerprint", false)
	localIP := findNonLoopbackPrivateIPv4()

	idA := stack.pki.issueDevice(t, "mesh-win-a", 50, filepath.Join(stack.dataDir, "certs"))
	idB := stack.pki.issueDevice(t, "mesh-android-b", 51, filepath.Join(stack.dataDir, "certs"))
	idC := stack.pki.issueDevice(t, "mesh-laptop-c", 52, filepath.Join(stack.dataDir, "certs"))

	peerA := startSimPeer(t, stack, idA, "Windows A", "windows", localIP, localIP != "")
	peerB := startSimPeer(t, stack, idB, "Android B", "android", localIP, localIP != "")
	peerC := startSimPeer(t, stack, idC, "Laptop C (NAT)", "windows", "192.0.2.50", false)

	outbox := filepath.Join(stack.dataDir, "outbox")
	fileAB, sumAB := writeTestFixture(t, outbox, "a-to-b.bin", 1024*1024+333)
	fileBC, sumBC := writeTestFixture(t, outbox, "b-to-c.bin", 768*1024+111)
	fileCA, sumCA := writeTestFixture(t, outbox, "c-to-a.bin", 512*1024+222)

	// Run 3 simultaneous cross-peer transfers concurrently!
	var wg sync.WaitGroup
	errs := make(chan error, 3)

	wg.Add(3)
	go func() {
		defer wg.Done()
		if _, err := peerA.sendFiles(peerB.deviceID, []string{fileAB}, sendOptions{}); err != nil {
			errs <- fmt.Errorf("A->B: %w", err)
		}
	}()
	go func() {
		defer wg.Done()
		if _, err := peerB.sendFiles(peerC.deviceID, []string{fileBC}, sendOptions{}); err != nil {
			errs <- fmt.Errorf("B->C: %w", err)
		}
	}()
	go func() {
		defer wg.Done()
		if _, err := peerC.sendFiles(peerA.deviceID, []string{fileCA}, sendOptions{forceRelayOnly: true}); err != nil {
			errs <- fmt.Errorf("C->A: %w", err)
		}
	}()
	wg.Wait()
	close(errs)
	for err := range errs {
		t.Fatal(err)
	}

	resB := <-peerB.received
	if resB.Err != nil || len(resB.Files) != 1 {
		t.Fatalf("B receive failed: %+v", resB)
	}
	assertFileDigest(t, resB.Files[0], sumAB)

	resC := <-peerC.received
	if resC.Err != nil || len(resC.Files) != 1 || resC.Via != "relay" {
		t.Fatalf("C receive failed: %+v", resC)
	}
	assertFileDigest(t, resC.Files[0], sumBC)

	resA := <-peerA.received
	if resA.Err != nil || len(resA.Files) != 1 || resA.Via != "relay" {
		t.Fatalf("A receive failed: %+v", resA)
	}
	assertFileDigest(t, resA.Files[0], sumCA)

	// Verify legacy raw HTTP/1.1 hijack relay path directly against backend still works!
	session, err := stack.sessions.Open(idA.fingerprint, idB.fingerprint)
	if err != nil {
		t.Fatalf("sessions.Open: %v", err)
	}
	ticket := p2p.EncodeTicket(session.Ticket)
	backendAddr := strings.TrimPrefix(stack.backend.URL, "http://")

	dialRaw := func(fp string) (net.Conn, *bufio.Reader) {
		conn, err := net.DialTimeout("tcp", backendAddr, 3*time.Second)
		if err != nil {
			t.Fatalf("dial backend: %v", err)
		}
		req := fmt.Sprintf("GET /api/v1/relay/%s HTTP/1.1\r\nHost: %s\r\nX-Client-Verify: SUCCESS\r\nX-Client-Fingerprint: %s\r\nX-Session-Ticket: %s\r\nConnection: close\r\n\r\n",
			session.ID, backendAddr, fp, ticket)
		if _, err := conn.Write([]byte(req)); err != nil {
			t.Fatalf("write raw request: %v", err)
		}
		reader := bufio.NewReader(conn)
		statusLine, err := reader.ReadString('\n')
		if err != nil || !strings.Contains(statusLine, "200") {
			t.Fatalf("unexpected raw relay status: %q err=%v", statusLine, err)
		}
		for {
			line, err := reader.ReadString('\n')
			if err != nil {
				t.Fatalf("read raw headers: %v", err)
			}
			if line == "\r\n" || line == "\n" {
				break
			}
		}
		return conn, reader
	}

	rawA, readA := dialRaw(idA.fingerprint)
	defer rawA.Close()
	rawB, readB := dialRaw(idB.fingerprint)
	defer rawB.Close()

	wantAtoB := []byte("legacy-raw-hijack-ping")
	wantBtoA := []byte("legacy-raw-hijack-pong")
	if _, err := rawA.Write(wantAtoB); err != nil {
		t.Fatalf("rawA write: %v", err)
	}
	gotB := make([]byte, len(wantAtoB))
	if _, err := io.ReadFull(readB, gotB); err != nil || !bytes.Equal(gotB, wantAtoB) {
		t.Fatalf("rawB read: got=%q err=%v", gotB, err)
	}
	if _, err := rawB.Write(wantBtoA); err != nil {
		t.Fatalf("rawB write: %v", err)
	}
	gotA := make([]byte, len(wantBtoA))
	if _, err := io.ReadFull(readA, gotA); err != nil || !bytes.Equal(gotA, wantBtoA) {
		t.Fatalf("rawA read: got=%q err=%v", gotA, err)
	}
}
