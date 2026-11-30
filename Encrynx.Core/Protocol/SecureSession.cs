using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Encrynx.Core.Protocol;

public enum SecureFrameRejection
{
    InvalidEnvelope,
    Replay,
    IntegrityFailure
}

internal sealed class SecureSession(string localId, string peerId, SessionKeys keys) : IDisposable
{
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private readonly AesGcm _send = new(keys.Send, TagLength);
    private readonly AesGcm _receive = new(keys.Receive, TagLength);
    private long _sendSequence;
    private long _lastReceivedSequence;

    public byte[] Seal(ReadOnlySpan<byte> plaintext)
    {
        Span<byte> nonce = stackalloc byte[NonceLength];
        RandomNumberGenerator.Fill(nonce);
        return Seal(plaintext, nonce);
    }

    internal byte[] Seal(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> nonce)
    {
        long seq = checked(++_sendSequence);
        var combined = new byte[plaintext.Length + TagLength];
        _send.Encrypt(nonce, plaintext, combined.AsSpan(0, plaintext.Length), combined.AsSpan(plaintext.Length),
            Aad(localId, peerId, seq));

        return WireJson.Encode(new Envelope("SEC", seq, Convert.ToBase64String(nonce), Convert.ToBase64String(combined)));
    }

    public SecureReadResult Open(ReadOnlySpan<byte> frame)
    {
        try
        {
            Envelope? envelope = WireJson.Decode<Envelope>(frame);
            if (envelope is null || envelope.Type != "SEC")
                return new SecureReadResult(null, SecureFrameRejection.InvalidEnvelope);
            if (envelope.Sequence <= _lastReceivedSequence)
                return new SecureReadResult(null, SecureFrameRejection.Replay);

            byte[] nonce = WireJson.DecodeBase64(envelope.Nonce);
            byte[] combined = WireJson.DecodeBase64(envelope.Ciphertext);
            if (nonce.Length != NonceLength || combined.Length < TagLength)
                return new SecureReadResult(null, SecureFrameRejection.InvalidEnvelope);

            var plaintext = new byte[combined.Length - TagLength];
            _receive.Decrypt(nonce, combined.AsSpan(0, plaintext.Length), combined.AsSpan(plaintext.Length), plaintext,
                Aad(peerId, localId, envelope.Sequence));
            _lastReceivedSequence = envelope.Sequence;
            return new SecureReadResult(plaintext, null);
        }
        catch (AuthenticationTagMismatchException)
        {
            return new SecureReadResult(null, SecureFrameRejection.IntegrityFailure);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return new SecureReadResult(null, SecureFrameRejection.InvalidEnvelope);
        }
    }

    internal static byte[] Aad(string senderId, string receiverId, long sequence) =>
        Encoding.UTF8.GetBytes($"ENCRYNX|v1|{senderId}|{receiverId}|{sequence.ToString(CultureInfo.InvariantCulture)}");

    public void Dispose()
    {
        _send.Dispose();
        _receive.Dispose();
    }

    private sealed record Envelope(
        [property: JsonPropertyName("t")] string Type,
        [property: JsonPropertyName("seq")] long Sequence,
        [property: JsonPropertyName("n")] string? Nonce,
        [property: JsonPropertyName("c")] string? Ciphertext);
}

public sealed record SecureReadResult(byte[]? Plaintext, SecureFrameRejection? Rejection);
