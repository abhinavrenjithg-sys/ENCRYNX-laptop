using System.Buffers.Binary;
using System.Security.Cryptography;
using Encrynx.Core.Protocol;

namespace Encrynx.Core.Mesh;

internal sealed record MeshPacket(byte Type, byte Ttl, long Timestamp, byte[] Id, string SenderId,
    string RecipientId, byte[] Payload, byte[] Signature)
{
    public const byte Announce = 1;
    public const byte Room = 6;
    public const string Broadcast = "FFFFFFFFFFFFFFFF";
    public const int MaxPayload = 8 * 1024;
    public const int MaxWireLength = HeaderSize + MaxPayload + 1 + MaxSignature;
    private const int HeaderSize = 38;
    private const int MaxSignature = 72;
    private const byte MaxTtl = 7;

    public static MeshPacket Create(byte type, string sender, long timestamp, byte[] payload) =>
        new(type, MaxTtl, timestamp, RandomNumberGenerator.GetBytes(8), sender, Broadcast, payload, []);

    public byte[] SigningBytes()
    {
        ReadOnlySpan<byte> prefix = "ENCRYNX-MESH-v1"u8;
        byte[] bytes = new byte[prefix.Length + HeaderSize - 2 + Payload.Length];
        prefix.CopyTo(bytes);
        bytes[prefix.Length] = 1;
        bytes[prefix.Length + 1] = Type;
        WriteFields(bytes.AsSpan(prefix.Length + 2));
        return bytes;
    }

    public byte[] Encode()
    {
        byte[] bytes = new byte[HeaderSize + Payload.Length + 1 + Signature.Length];
        bytes[0] = 1;
        bytes[1] = Type;
        bytes[2] = Ttl;
        WriteFields(bytes.AsSpan(4));
        int signatureOffset = HeaderSize + Payload.Length;
        bytes[signatureOffset] = (byte)Signature.Length;
        Signature.CopyTo(bytes, signatureOffset + 1);
        return bytes;
    }

    public static MeshPacket? Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize + 1 || bytes[0] != 1 || bytes[1] is < Announce or > Room || bytes[2] > MaxTtl)
            return null;

        int payloadLength = BinaryPrimitives.ReadUInt16BigEndian(bytes[36..]);
        int signatureOffset = HeaderSize + payloadLength;
        if (payloadLength > MaxPayload || signatureOffset >= bytes.Length)
            return null;

        int signatureLength = bytes[signatureOffset];
        if (signatureLength is 0 or > MaxSignature || bytes.Length != signatureOffset + 1 + signatureLength)
            return null;

        return new MeshPacket(bytes[1], bytes[2], BinaryPrimitives.ReadInt64BigEndian(bytes[4..]),
            bytes[12..20].ToArray(), Convert.ToHexString(bytes[20..28]), Convert.ToHexString(bytes[28..36]),
            bytes[HeaderSize..signatureOffset].ToArray(), bytes[(signatureOffset + 1)..].ToArray());
    }

    private void WriteFields(Span<byte> fields)
    {
        BinaryPrimitives.WriteInt64BigEndian(fields, Timestamp);
        Id.CopyTo(fields[8..]);
        Convert.FromHexString(SenderId).CopyTo(fields[16..]);
        Convert.FromHexString(RecipientId).CopyTo(fields[24..]);
        BinaryPrimitives.WriteUInt16BigEndian(fields[32..], checked((ushort)Payload.Length));
        Payload.CopyTo(fields[34..]);
    }
}
