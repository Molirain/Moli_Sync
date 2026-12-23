using System.Net.WebSockets;

namespace MoliSync.Client.Net;

/// <summary>
/// Adapts a <see cref="ClientWebSocket"/> to a bidirectional byte <see cref="Stream"/>
/// over binary WebSocket frames. Used for server-relayed P2P transfers so streams
/// traverse reverse proxies (Nginx, Caddy, etc.) identically to /api/v1/ws.
/// </summary>
public sealed class WebSocketByteStream : Stream
{
    private const int MaxWriteChunkSize = 64 * 1024;

    private readonly ClientWebSocket _socket;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private bool _disposed;
    private bool _eof;

    public WebSocketByteStream(ClientWebSocket socket)
    {
        _socket = socket ?? throw new ArgumentNullException(nameof(socket));
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_eof)
            {
                return 0;
            }

            while (true)
            {
                var result = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _eof = true;
                    return 0;
                }
                if (result.MessageType != WebSocketMessageType.Binary)
                {
                    throw new InvalidDataException("relay websocket received a non-binary frame");
                }
                if (result.Count > 0)
                {
                    return result.Count;
                }
            }
        }
        finally
        {
            _readGate.Release();
        }
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var chunkLen = Math.Min(MaxWriteChunkSize, buffer.Length - offset);
                var slice = buffer.Slice(offset, chunkLen);
                await _socket
                    .SendAsync(slice, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken)
                    .ConfigureAwait(false);
                offset += chunkLen;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _socket
                    .CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, closeCts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort close handshake.
        }
        finally
        {
            _socket.Dispose();
            _writeGate.Dispose();
            _readGate.Dispose();
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _socket.Dispose();
            _writeGate.Dispose();
            _readGate.Dispose();
        }
        base.Dispose(disposing);
    }
}
