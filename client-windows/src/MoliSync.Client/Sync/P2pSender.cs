using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MoliSync.Client.Logging;
using MoliSync.Client.Net;
using MoliSync.Client.Security;
using MoliSync.Client.Services;

namespace MoliSync.Client.Sync;

/// <summary>
/// Outbound P2P transfer. Direct LAN/VPN candidates are raced with the Happy
/// Eyeballs connector; if none answers or the direct TLS handshake fails, the
/// same session automatically continues through the server WebSocket relay.
/// Every chunk carries a BLAKE3-256 digest and the sender waits for FILE_ACK
/// frames from the receiver before reporting success.
/// </summary>
public sealed class P2pSender
{
    private static readonly TimeSpan DirectTlsHandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RelayConnectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(60);

    private readonly ClientIdentity _identity;
    private readonly PinnedServerCertificateValidator _serverValidator;
    private readonly Uri _serverUri;
    private readonly IClientLog _log;

    /// <summary>This client's server-assigned DeviceID, used as the manifest sender.</summary>
    private readonly Func<string> _selfDeviceId;

    public P2pSender(
        ClientIdentity identity,
        PinnedServerCertificateValidator serverValidator,
        Uri serverUri,
        IClientLog log,
        Func<string>? selfDeviceId = null)
    {
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _serverValidator = serverValidator ?? throw new ArgumentNullException(nameof(serverValidator));
        _serverUri = serverUri ?? throw new ArgumentNullException(nameof(serverUri));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _selfDeviceId = selfDeviceId ?? (() => identity.DeviceId);
    }

    public async Task<ConnectionPath> SendAsync(
        P2pSession session,
        IReadOnlyList<EndpointModel> endpoints,
        IReadOnlyList<string> paths,
        string deviceName,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            throw new ArgumentException("no files to send", nameof(paths));
        }

        var files = paths
            .Select(path => new P2pFileMeta
            {
                Name = Path.GetFileName(path),
                Size = new FileInfo(path).Length,
                MimeType = MimeTypes.FromFileName(path),
            })
            .ToArray();
        var total = files.Sum(file => file.Size);

        var (connection, peerTls, stream) = await OpenTransportAsync(session, endpoints, cancellationToken)
            .ConfigureAwait(false);

        var manifestSent = false;
        var currentIndex = 0;
        try
        {
            await P2pFrames.WriteManifestAsync(stream, new P2pManifest
            {
                SessionId = session.SessionId,
                Ticket = session.Ticket,
                DeviceId = _selfDeviceId(),
                DeviceFingerprint = _identity.DeviceId,
                DeviceName = deviceName,
                Files = files.ToList(),
            }, cancellationToken).ConfigureAwait(false);
            manifestSent = true;

            var sent = 0L;
            var buffer = new byte[256 * 1024];
            for (var index = 0; index < paths.Count; index++)
            {
                currentIndex = index;
                cancellationToken.ThrowIfCancellationRequested();
                var file = files[index];
                var fileOffset = 0L;
                await using var source = new FileStream(
                    paths[index],
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    buffer.Length,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);

                if (source.Length != file.Size)
                {
                    throw new IOException($"{file.Name} 在传输开始后发生了变化");
                }

                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    var chunk = buffer.AsMemory(0, read);
                    var hash = Blake3.Hash(chunk.Span);
                    await P2pFrames
                        .WriteDataAsync(stream, index, fileOffset, hash, chunk, cancellationToken)
                        .ConfigureAwait(false);
                    fileOffset += read;
                    sent += read;
                    progress?.Report(sent);
                }

                if (fileOffset != file.Size)
                {
                    throw new IOException($"{file.Name} 读取不完整");
                }
            }

            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            await WaitForFileAcksAsync(stream, files.Length, cancellationToken).ConfigureAwait(false);

            _log.Info($"P2P sent {paths.Count} file(s), {total} bytes via {connection.Path}");
            return connection.Path;
        }
        catch (Exception exception) when (manifestSent)
        {
            try
            {
                var reason = exception is OperationCanceledException ? "canceled" : exception.Message;
                using var abortCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await P2pFrames.WriteAbortAsync(stream, currentIndex, reason, abortCts.Token).ConfigureAwait(false);
                await stream.FlushAsync(abortCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort abort notification.
            }
            throw;
        }
        finally
        {
            if (peerTls is not null)
            {
                await peerTls.DisposeAsync().ConfigureAwait(false);
            }
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<(PeerConnection Connection, SslStream? PeerTls, Stream Stream)> OpenTransportAsync(
        P2pSession session,
        IReadOnlyList<EndpointModel> endpoints,
        CancellationToken cancellationToken)
    {
        var canPinDirect = DeviceView.IsFingerprint(session.ToFingerprint);
        if (!canPinDirect)
        {
            _log.Info("target certificate fingerprint is unavailable; using server relay directly");
            var relay = await OpenRelayAsync(session, cancellationToken).ConfigureAwait(false);
            return (relay, null, relay.Stream);
        }

        var candidates = endpoints
            .Select(endpoint => new P2PEndpoint(
                endpoint.Ip,
                endpoint.Port,
                string.Equals(endpoint.Network, EndpointNetworks.Vpn, StringComparison.Ordinal)
                    ? EndpointNetwork.Vpn
                    : EndpointNetwork.Lan,
                endpoint.Priority))
            .ToArray();

        var connector = new HappyEyeballsConnector(
            new HappyEyeballsOptions
            {
                RelayFallback = (_, token) => OpenRelayAsync(session, token),
            },
            _log);

        var connection = await connector.ConnectAsync(candidates, cancellationToken).ConfigureAwait(false);
        if (connection.Path == ConnectionPath.Relay)
        {
            return (connection, null, connection.Stream);
        }

        SslStream? peerTls = null;
        try
        {
            peerTls = new SslStream(connection.Stream, leaveInnerStreamOpen: false);
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeCts.CancelAfter(DirectTlsHandshakeTimeout);
            await peerTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = connection.Endpoint!.IpAddress,
                ClientCertificates = new X509CertificateCollection { _identity.Certificate },
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // Identity is pinned by fingerprint instead of a shared CA.
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && MatchesTarget(certificate, session.ToFingerprint),
            }, handshakeCts.Token).ConfigureAwait(false);
            return (connection, peerTls, peerTls);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (peerTls is not null)
            {
                await peerTls.DisposeAsync().ConfigureAwait(false);
            }
            await connection.DisposeAsync().ConfigureAwait(false);

            if (string.IsNullOrEmpty(session.RelayUrl))
            {
                throw;
            }

            _log.Warn($"direct P2P TLS handshake failed ({exception.Message}); falling back to server relay");
            var relay = await OpenRelayAsync(session, cancellationToken).ConfigureAwait(false);
            return (relay, null, relay.Stream);
        }
    }

    private static async Task WaitForFileAcksAsync(
        Stream stream,
        int fileCount,
        CancellationToken cancellationToken)
    {
        var acknowledged = new bool[fileCount];
        var remaining = fileCount;

        using var ackCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ackCts.CancelAfter(AckTimeout);

        while (remaining > 0)
        {
            P2pFrame frame;
            try
            {
                frame = await P2pFrames.ReadAsync(stream, ackCts.Token).ConfigureAwait(false);
            }
            catch (EndOfStreamException exception)
            {
                throw new IOException("对端在确认接收完成前断开了连接", exception);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("等待对端确认接收超时");
            }

            switch (frame.Type)
            {
                case P2pFrameType.FileAck:
                    if (frame.FileIndex < 0 || frame.FileIndex >= fileCount)
                    {
                        throw new InvalidDataException("对端返回了非法的文件确认索引");
                    }
                    if (!acknowledged[frame.FileIndex])
                    {
                        acknowledged[frame.FileIndex] = true;
                        remaining--;
                    }
                    break;

                case P2pFrameType.Abort:
                    var reason = Encoding.UTF8.GetString(frame.Payload);
                    throw new IOException(string.IsNullOrWhiteSpace(reason)
                        ? "对端中止了传输"
                        : $"对端中止了传输：{reason}");

                default:
                    throw new InvalidDataException($"等待确认时收到未知帧类型 ({frame.Type})");
            }
        }
    }

    private bool MatchesTarget(X509Certificate certificate, string expectedFingerprint)
    {
        if (!DeviceView.IsFingerprint(expectedFingerprint))
        {
            return false;
        }

        var raw = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
        var ownsRaw = !ReferenceEquals(raw, certificate);
        try
        {
            var fingerprint = Convert.ToHexString(SHA256.HashData(raw.RawData)).ToLowerInvariant();
            return string.Equals(fingerprint, expectedFingerprint, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (ownsRaw)
            {
                raw.Dispose();
            }
        }
    }

    private async Task<PeerConnection> OpenRelayAsync(P2pSession session, CancellationToken cancellationToken)
    {
        var stream = await OpenRelayStreamAsync(session, cancellationToken).ConfigureAwait(false);
        _log.Info("P2P relay stream established");
        return PeerConnection.FromRelay(stream);
    }

    /// <summary>
    /// Opens the server relay for a session over WebSocket so bidirectional
    /// byte streams pass cleanly through reverse proxies (Nginx, Caddy, etc.).
    /// The caller owns the returned stream.
    /// </summary>
    public async Task<Stream> OpenRelayStreamAsync(P2pSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var relayUrl = session.RelayUrl
            ?? throw new InvalidOperationException("server did not provide a relay URL");

        var relayUri = BuildRelayWebSocketUri(_serverUri, relayUrl);
        var socket = new ClientWebSocket();
        socket.Options.ClientCertificates.Add(_identity.Certificate);
        socket.Options.RemoteCertificateValidationCallback = _serverValidator.Validate;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.SetRequestHeader("X-Session-Ticket", session.Ticket);

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(RelayConnectTimeout);
            await socket.ConnectAsync(relayUri, connectCts.Token).ConfigureAwait(false);
            return new WebSocketByteStream(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static Uri BuildRelayWebSocketUri(Uri serverUri, string relayUrl)
    {
        if (Uri.TryCreate(relayUrl, UriKind.Absolute, out var absolute))
        {
            var absBuilder = new UriBuilder(absolute);
            if (string.Equals(absBuilder.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                absBuilder.Scheme = Uri.UriSchemeWss;
            }
            else if (string.Equals(absBuilder.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                absBuilder.Scheme = Uri.UriSchemeWs;
            }
            return absBuilder.Uri;
        }

        var builder = new UriBuilder(serverUri)
        {
            Scheme = string.Equals(serverUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? Uri.UriSchemeWss
                : Uri.UriSchemeWs,
        };
        var basePath = builder.Path.TrimEnd('/');
        var relativePath = relayUrl.StartsWith('/') ? relayUrl : "/" + relayUrl;
        builder.Path = basePath + relativePath;
        return builder.Uri;
    }
}
