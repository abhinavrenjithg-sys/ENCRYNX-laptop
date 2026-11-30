using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Encrynx.Core.Mesh;

public sealed class MeshFragments
{
    private const int HeaderSize = 4;
    private const int MaxPending = 16;
    private readonly Dictionary<ushort, PartialPacket> _pending = [];

    public static byte[][] Split(ReadOnlySpan<byte> packet, int attValueLength)
    {
        int payloadLength = attValueLength - HeaderSize;
        if (payloadLength < 1 || packet.IsEmpty || packet.Length > MeshPacket.MaxWireLength)
            return [];
        int count = (packet.Length + payloadLength - 1) / payloadLength;
        if (count > byte.MaxValue)
            return [];

        ushort id = (ushort)RandomNumberGenerator.GetInt32(0, 65_536);
        var fragments = new byte[count][];
        for (int index = 0; index < count; index++)
        {
            int offset = index * payloadLength;
            int length = Math.Min(payloadLength, packet.Length - offset);
            var fragment = new byte[HeaderSize + length];
            BinaryPrimitives.WriteUInt16BigEndian(fragment, id);
            fragment[2] = (byte)index;
            fragment[3] = (byte)count;
            packet.Slice(offset, length).CopyTo(fragment.AsSpan(HeaderSize));
            fragments[index] = fragment;
        }
        return fragments;
    }

    public byte[]? Accept(ReadOnlySpan<byte> fragment, long monotonicMilliseconds)
    {
        if (fragment.Length <= HeaderSize || fragment.Length > 514 || fragment[2] >= fragment[3])
            return null;

        foreach (var entry in _pending.Where(entry => monotonicMilliseconds - entry.Value.Started > 30_000).ToArray())
            _pending.Remove(entry.Key);

        ushort id = BinaryPrimitives.ReadUInt16BigEndian(fragment);
        int index = fragment[2];
        int count = fragment[3];
        if (!_pending.TryGetValue(id, out PartialPacket? packet))
        {
            if (_pending.Count >= MaxPending)
                return null;
            packet = new PartialPacket(count, monotonicMilliseconds);
            _pending.Add(id, packet);
        }
        if (packet.Parts.Length != count || packet.Parts[index] is not null)
            return null;

        packet.Length += fragment.Length - HeaderSize;
        if (packet.Length > MeshPacket.MaxWireLength)
        {
            _pending.Remove(id);
            return null;
        }
        packet.Parts[index] = fragment[HeaderSize..].ToArray();
        if (++packet.Received < count)
            return null;

        _pending.Remove(id);
        var bytes = new byte[packet.Length];
        int position = 0;
        foreach (byte[] part in packet.Parts)
        {
            part.CopyTo(bytes, position);
            position += part.Length;
        }
        return bytes;
    }

    private sealed class PartialPacket(int count, long started)
    {
        public byte[][] Parts { get; } = new byte[count][];
        public long Started { get; } = started;
        public int Received { get; set; }
        public int Length { get; set; }
    }
}
