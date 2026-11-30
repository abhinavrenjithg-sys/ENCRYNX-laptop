namespace Encrynx.Core.Protocol;

public sealed class SecureChannel : IAsyncDisposable
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SecureSession _session;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private bool _writeFailed;
    private bool _disposed;

    internal SecureChannel(Stream input, Stream output, PeerIdentity peer, SecureSession session)
    {
        _input = input;
        _output = output;
        _session = session;
        Peer = peer;
    }

    public PeerIdentity Peer { get; }

    // A connection has one receive loop. Concurrent senders use this same writer.
    public async ValueTask<SecureReadResult?> ReadAsync(CancellationToken cancellationToken = default)
    {
        byte[]? frame = await FrameCodec.ReadAsync(_input, cancellationToken).ConfigureAwait(false);
        return frame is null ? null : _session.Open(frame);
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken = default)
    {
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_writeFailed)
                throw new IOException("The secure connection's writer has failed.");

            await FrameCodec.WriteAsync(_output, _session.Seal(plaintext.Span), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _writeFailed = true;
            throw;
        }
        finally
        {
            _writer.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _writer.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed)
            {
                _disposed = true;
                _session.Dispose();
            }
        }
        finally
        {
            _writer.Release();
        }
    }
}
