using System.Buffers.Binary;

namespace Encrynx.Core.Protocol;

public static class FrameCodec
{
    public const int MaxFrameLength = 65_536;

    public static async ValueTask<byte[]?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[sizeof(int)];
        int firstRead = await stream.ReadAsync(header, cancellationToken).ConfigureAwait(false);
        if (firstRead == 0)
            return null;

        await stream.ReadExactlyAsync(header.AsMemory(firstRead), cancellationToken).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        ValidateLength(length);

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    public static async ValueTask WriteAsync(
        Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        ValidateLength(payload.Length);

        var frame = new byte[sizeof(int) + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, payload.Length);
        payload.CopyTo(frame.AsMemory(sizeof(int)));
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateLength(int length)
    {
        if (length is < 1 or > MaxFrameLength)
            throw new InvalidDataException($"Invalid frame length {length}. Expected 1 through {MaxFrameLength} bytes.");
    }
}
