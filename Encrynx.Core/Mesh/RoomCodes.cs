using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Encrynx.Core.Protocol;

namespace Encrynx.Core.Mesh;

public static class RoomCodes
{
    internal const int TagLength = 8;
    internal const int MinimumPayload = TagLength + NonceLength + AuthTagLength;
    private const int NonceLength = 12;
    private const int AuthTagLength = 16;

    public static bool IsValid(string? code) => code?.Length == 4 && code.All(char.IsAsciiDigit);

    public static string Generate() => RandomNumberGenerator.GetInt32(1000, 10_000).ToString(CultureInfo.InvariantCulture);

    public static string ConversationId(string code) => "ROOM" + code;

    internal static byte[] Tag(string code) => SHA256.HashData(Encoding.UTF8.GetBytes("ENCRYNX-ROOM-TAG-v1|" + code))[..TagLength];

    internal static byte[] Seal(string code, ReadOnlySpan<byte> chat, MeshPacket header)
    {
        byte[] payload = new byte[MinimumPayload + chat.Length];
        Tag(code).CopyTo(payload, 0);
        Span<byte> nonce = payload.AsSpan(TagLength, NonceLength);
        RandomNumberGenerator.Fill(nonce);

        using var cipher = CreateCipher(code);
        cipher.Encrypt(nonce, chat, payload.AsSpan(TagLength + NonceLength, chat.Length),
            payload.AsSpan(payload.Length - AuthTagLength), Aad(header));
        return payload;
    }

    internal static byte[] Open(string code, MeshPacket packet)
    {
        ReadOnlySpan<byte> payload = packet.Payload;
        if (payload.Length < MinimumPayload || !payload[..TagLength].SequenceEqual(Tag(code)))
            throw new CryptographicException("Room code does not match the packet.");
        var plaintext = new byte[payload.Length - MinimumPayload];
        using var cipher = CreateCipher(code);
        cipher.Decrypt(payload.Slice(TagLength, NonceLength), payload[(TagLength + NonceLength)..^AuthTagLength],
            payload[^AuthTagLength..], plaintext, Aad(packet));
        return plaintext;
    }

    private static AesGcm CreateCipher(string code)
    {
        byte[] prk = HMACSHA256.HashData("ENCRYNX-ROOM-SALT-v1"u8, Encoding.UTF8.GetBytes(code));
        byte[] key = HMACSHA256.HashData(prk, "ENCRYNX-ROOM-KEY-v1\u0001"u8);
        try
        {
            return new AesGcm(key, AuthTagLength);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(prk);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] Aad(MeshPacket header) => ProtocolCrypto.Sha256Framed(
        "ENCRYNX-MESH-ROOM-v1"u8.ToArray(), Encoding.UTF8.GetBytes(header.SenderId), header.Id,
        Encoding.UTF8.GetBytes(header.Timestamp.ToString(CultureInfo.InvariantCulture)));
}
