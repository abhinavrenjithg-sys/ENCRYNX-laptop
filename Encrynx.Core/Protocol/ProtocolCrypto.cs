using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Encrynx.Core.Protocol;

public static class ProtocolCrypto
{
    internal static readonly ECCurve Curve = ECCurve.NamedCurves.nistP256;

    public static string DeviceIdFor(ReadOnlySpan<byte> spki) =>
        Convert.ToHexString(SHA256.HashData(spki).AsSpan(0, 8));

    public static string FingerprintFor(ReadOnlySpan<byte> spki)
    {
        string hex = Convert.ToHexString(SHA256.HashData(spki).AsSpan(0, 20));
        var groups = Enumerable.Range(0, 10).Select(index => hex.Substring(index * 4, 4)).ToArray();
        return string.Join(' ', groups[..5]) + "\n" + string.Join(' ', groups[5..]);
    }

    internal static byte[] Sha256Framed(params byte[]?[] parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (byte[]? part in parts)
        {
            BinaryPrimitives.WriteInt32BigEndian(length, part?.Length ?? -1);
            hash.AppendData(length);
            if (part is not null)
                hash.AppendData(part);
        }
        return hash.GetHashAndReset();
    }

    internal static byte[] HelloPayload(string deviceId, byte[] ephemeralSpki) =>
        Sha256Framed("ENCRYNX-HELLO-v1"u8.ToArray(), Encoding.UTF8.GetBytes(deviceId), ephemeralSpki);

    internal static bool VerifyHello(byte[] identitySpki, string deviceId, byte[] ephemeralSpki, byte[] signature) =>
        VerifySignature(identitySpki, HelloPayload(deviceId, ephemeralSpki), signature);

    internal static bool VerifySignature(byte[] identitySpki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        using var identity = ECDsa.Create();
        identity.ImportSubjectPublicKeyInfo(identitySpki, out int bytesRead);
        RequireP256(identity.ExportParameters(false).Curve, bytesRead, identitySpki.Length);
        return identity.VerifyData(data, signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);
    }

    internal static byte[] RawSecret(ECDiffieHellman local, byte[] peerEphemeralSpki)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerEphemeralSpki, out int bytesRead);
        RequireP256(peer.ExportParameters(false).Curve, bytesRead, peerEphemeralSpki.Length);
        using var peerKey = peer.PublicKey;
        return local.DeriveRawSecretAgreement(peerKey);
    }

    internal static byte[] ExtractKey(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> shared) =>
        HMACSHA256.HashData(salt, shared);

    internal static byte[] ExpandMessageKey(ReadOnlySpan<byte> prk, string senderId, string receiverId) =>
        HMACSHA256.HashData(prk, Encoding.UTF8.GetBytes($"ENCRYNX v1 msg {senderId}>{receiverId}\u0001"));

    internal static SessionKeys DeriveSessionKeys(
        ECDiffieHellman local, string localId, byte[] localSpki, string peerId, byte[] peerSpki)
    {
        bool localIsLow = string.CompareOrdinal(localId, peerId) < 0;
        byte[] salt = localIsLow ? Sha256Framed(localSpki, peerSpki) : Sha256Framed(peerSpki, localSpki);
        byte[] shared = RawSecret(local, peerSpki);
        try
        {
            byte[] prk = ExtractKey(salt, shared);
            try
            {
                return new SessionKeys(ExpandMessageKey(prk, localId, peerId), ExpandMessageKey(prk, peerId, localId));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(prk);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    internal static void RequireP256(ECCurve curve, int bytesRead, int length)
    {
        if (bytesRead != length || !curve.IsNamed || curve.Oid.Value != Curve.Oid.Value)
            throw new CryptographicException("Expected one named P-256 key.");
    }
}

internal sealed record SessionKeys(byte[] Send, byte[] Receive) : IDisposable
{
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(Send);
        CryptographicOperations.ZeroMemory(Receive);
    }
}
