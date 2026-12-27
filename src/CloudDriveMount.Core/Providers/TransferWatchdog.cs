using System.Net;

namespace CloudDriveMount.Core.Providers;

/// <summary>
/// Cancels a transfer only when no bytes have moved for a while, instead of limiting its total duration.
/// A large file on a slow link may take hours; a dead connection is still noticed within the stall timeout.
/// </summary>
internal sealed class TransferWatchdog : IDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _caller;
    private readonly TimeSpan _stallTimeout;

    public TransferWatchdog(TimeSpan stallTimeout, CancellationToken caller)
    {
        _stallTimeout = stallTimeout;
        _caller = caller;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        Token = _cts.Token;
        Touch();
    }

    public CancellationToken Token { get; }

    /// <summary>The saved request timeout, reused as a no-progress limit. Never below 60 s, so slow links are not cut off.</summary>
    public static TimeSpan StallTimeoutFor(int timeoutSeconds) => TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 60, 600));

    public void Touch() => Arm(_stallTimeout);

    /// <summary>All bytes were handed over: also allow the server time to store them (about 1 s per 8 MiB).</summary>
    public void BodySent(long length) => Arm(_stallTimeout + TimeSpan.FromSeconds(length / (8 * 1024 * 1024)));

    private void Arm(TimeSpan delay)
    {
        try { _cts.CancelAfter(delay); }
        catch (ObjectDisposedException) { }
    }

    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> transfer)
    {
        try
        {
            return await transfer(Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Token.IsCancellationRequested && !_caller.IsCancellationRequested)
        {
            throw new TimeoutException($"The transfer stalled: no data moved for {_stallTimeout.TotalSeconds:0} seconds.", ex);
        }
    }

    public async Task CopyAsync(Stream source, Stream destination)
    {
        await RunAsync(async ct =>
        {
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                Touch();
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            return true;
        }).ConfigureAwait(false);
    }

    public async Task<int> ReadUpToAsync(Stream source, Memory<byte> destination)
    {
        return await RunAsync(async ct =>
        {
            int total = 0;
            while (total < destination.Length)
            {
                int read = await source.ReadAsync(destination[total..], ct).ConfigureAwait(false);
                if (read == 0) break;
                Touch();
                total += read;
            }
            return total;
        }).ConfigureAwait(false);
    }

    public void Dispose() => _cts.Dispose();
}

/// <summary>Sends one section of a seekable stream and reports every write that the connection accepted.</summary>
internal sealed class WatchedStreamContent : HttpContent
{
    private readonly Stream _source;
    private readonly long _offset;
    private readonly long _count;
    private readonly TransferWatchdog _watchdog;

    public WatchedStreamContent(Stream source, long offset, long count, TransferWatchdog watchdog)
    {
        _source = source;
        _offset = offset;
        _count = count;
        _watchdog = watchdog;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, _watchdog.Token);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        _source.Position = _offset;
        var buffer = new byte[128 * 1024];
        long remaining = _count;
        while (remaining > 0)
        {
            int read = await _source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("The local file is shorter than expected.");
            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            _watchdog.Touch();
            remaining -= read;
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        _watchdog.BodySent(_count);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _count;
        return true;
    }
}

/// <summary>Read-only view of a stream for client libraries that read the upload body themselves.</summary>
internal sealed class WatchedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly TransferWatchdog _watchdog;

    public WatchedReadStream(Stream inner, TransferWatchdog watchdog)
    {
        _inner = inner;
        _watchdog = watchdog;
    }

    private int Report(int read)
    {
        if (read == 0 || _inner.Position >= _inner.Length)
            _watchdog.BodySent(_inner.Length);
        else
            _watchdog.Touch();
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override int Read(byte[] buffer, int offset, int count) => Report(_inner.Read(buffer, offset, count));
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => Report(await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => Report(await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
