using System.Buffers.Binary;
using Encrynx.Core.Protocol;

namespace Encrynx.Core.Mesh;

internal static class MeshPayloads
{
    public static byte[] Announce(string name, ReadOnlySpan<byte> identityKey, byte[] meshKey)
    {
        using var output = new MemoryStream();
        WriteField(output, EncodeText(name));
        WriteField(output, identityKey);
        WriteField(output, meshKey);
        return output.ToArray();
    }

    public static PeerIdentity ReadAnnounce(string id, ReadOnlySpan<byte> bytes)
    {
        string name = DecodeText(ReadField(ref bytes)).Trim();
        byte[] key = ReadField(ref bytes).ToArray();
        ReadOnlySpan<byte> meshKey = ReadField(ref bytes);
        if (!bytes.IsEmpty || name.Length > 64 || key.Length is 0 or > 1024 || meshKey.Length is 0 or > 1024)
            throw new InvalidDataException("Invalid mesh announcement.");

        return new PeerIdentity(id, string.IsNullOrWhiteSpace(name) ? id : name, key);
    }

    public static byte[] Chat(TextMessage message)
    {
        using var output = new MemoryStream();
        WriteField(output, EncodeText(message.Id.ToString("D")));
        WriteField(output, EncodeText(message.Text));
        return output.ToArray();
    }

    public static TextMessage ReadChat(ReadOnlySpan<byte> bytes, long timestamp)
    {
        string id = DecodeText(ReadField(ref bytes));
        string text = DecodeText(ReadField(ref bytes));
        if (!bytes.IsEmpty || !Guid.TryParseExact(id, "D", out Guid messageId) || text.Length > ChatPayloadCodec.MaxTextLength)
            throw new InvalidDataException("Invalid mesh chat message.");
        return new TextMessage(messageId, text, DateTimeOffset.FromUnixTimeMilliseconds(timestamp));
    }

    private static ReadOnlySpan<byte> ReadField(ref ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2)
            throw new InvalidDataException("Truncated mesh payload.");
        int length = BinaryPrimitives.ReadUInt16BigEndian(bytes);
        if (bytes.Length - 2 < length)
            throw new InvalidDataException("Truncated mesh field.");
        ReadOnlySpan<byte> field = bytes.Slice(2, length);
        bytes = bytes[(2 + length)..];
        return field;
    }

    private static void WriteField(Stream output, ReadOnlySpan<byte> field)
    {
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)field.Length));
        output.Write(length);
        output.Write(field);
    }

    // Android's DataOutputStream.writeUTF encodes UTF-16 code units with modified UTF-8.
    internal static byte[] EncodeText(string text)
    {
        var bytes = new byte[text.Length * 3];
        int position = 0;
        foreach (char unit in text)
        {
            if (unit is > '\0' and <= '\u007f')
            {
                bytes[position++] = (byte)unit;
            }
            else if (unit <= '\u07ff')
            {
                bytes[position++] = (byte)(0xc0 | (unit >> 6));
                bytes[position++] = (byte)(0x80 | (unit & 0x3f));
            }
            else
            {
                bytes[position++] = (byte)(0xe0 | (unit >> 12));
                bytes[position++] = (byte)(0x80 | ((unit >> 6) & 0x3f));
                bytes[position++] = (byte)(0x80 | (unit & 0x3f));
            }
        }
        return bytes[..position];
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[bytes.Length];
        int count = 0;
        for (int index = 0; index < bytes.Length; index++)
        {
            byte first = bytes[index];
            chars[count++] = first switch
            {
                <= 0x7f => (char)first,
                >= 0xc0 and <= 0xdf => (char)(((first & 0x1f) << 6) | Continuation(bytes, ++index)),
                >= 0xe0 and <= 0xef => (char)(((first & 0x0f) << 12) | (Continuation(bytes, ++index) << 6)
                    | Continuation(bytes, ++index)),
                _ => throw new InvalidDataException("Invalid modified UTF-8.")
            };
        }
        return new string(chars, 0, count);
    }

    private static int Continuation(ReadOnlySpan<byte> bytes, int index)
    {
        if (index >= bytes.Length || (bytes[index] & 0xc0) != 0x80)
            throw new InvalidDataException("Invalid modified UTF-8 continuation.");
        return bytes[index] & 0x3f;
    }
}
