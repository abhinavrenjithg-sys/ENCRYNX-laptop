using System.Security.Cryptography;

namespace Encrynx.Core.Protocol;

public sealed class DeviceIdentity : IDisposable
{
    private readonly ECDsa _key;

    private DeviceIdentity(ECDsa key, string name)
    {
        _key = key;
        Name = name[..Math.Min(name.Length, 64)];
        PublicKey = key.ExportSubjectPublicKeyInfo();
        Id = ProtocolCrypto.DeviceIdFor(PublicKey.Span);
        Fingerprint = ProtocolCrypto.FingerprintFor(PublicKey.Span);
    }

    public string Id { get; }
    public string Name { get; internal set; }
    public ReadOnlyMemory<byte> PublicKey { get; }
    public string Fingerprint { get; }

    internal static DeviceIdentity Create(string name) => new(ECDsa.Create(ProtocolCrypto.Curve), name);

    internal static DeviceIdentity Import(ReadOnlySpan<byte> privateKey, string name)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(privateKey, out int bytesRead);
            ProtocolCrypto.RequireP256(key.ExportParameters(false).Curve, bytesRead, privateKey.Length);
            return new DeviceIdentity(key, name);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    internal byte[] ExportPrivateKey() => _key.ExportPkcs8PrivateKey();

    internal byte[] SignHello(byte[] ephemeralSpki) => Sign(ProtocolCrypto.HelloPayload(Id, ephemeralSpki));

    internal byte[] Sign(ReadOnlySpan<byte> data)
    {
        lock (_key)
            return _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    public void Dispose() => _key.Dispose();
}

public sealed record PeerIdentity(string Id, string Name, byte[] PublicKey);
