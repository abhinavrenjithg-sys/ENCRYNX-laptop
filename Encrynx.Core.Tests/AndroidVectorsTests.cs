using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Encrynx.Core.Protocol;

namespace Encrynx.Core.Tests;

public sealed class AndroidVectorsTests
{
    private static readonly JsonElement Vectors =
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "test-vectors.json")));

    [Fact]
    public void IdentityKeysAndDerHelloSignatureMatch()
    {
        using var identityA = ECDsa.Create();
        using var identityB = ECDsa.Create();
        identityA.ImportECPrivateKey(EcPrivateKey("identityA_private_scalar_hex"), out _);
        identityB.ImportECPrivateKey(EcPrivateKey("identityB_private_scalar_hex"), out _);
        byte[] spkiA = identityA.ExportSubjectPublicKeyInfo();
        byte[] spkiB = identityB.ExportSubjectPublicKeyInfo();

        Assert.Equal(Base64("identityA_spki"), spkiA);
        Assert.Equal(Base64("identityB_spki"), spkiB);
        Assert.Equal(Value("deviceIdA"), ProtocolCrypto.DeviceIdFor(spkiA));
        Assert.Equal(Value("deviceIdB"), ProtocolCrypto.DeviceIdFor(spkiB));
        Assert.Equal(Value("fingerprintA"), ProtocolCrypto.FingerprintFor(spkiA));

        byte[] ephemeralA = Base64("ephemeralA_spki");
        byte[] payload = ProtocolCrypto.HelloPayload(Value("deviceIdA"), ephemeralA);
        Assert.Equal(Hex("helloPayloadA_hex"), payload);
        Assert.True(ProtocolCrypto.VerifyHello(spkiA, Value("deviceIdA"), ephemeralA, Base64("helloSignatureA_der")));
        byte[] signature = identityA.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        Assert.True(ProtocolCrypto.VerifyHello(spkiA, Value("deviceIdA"), ephemeralA, signature));
        Assert.False(ProtocolCrypto.VerifyHello(spkiB, Value("deviceIdA"), ephemeralA, signature));
    }

    [Fact]
    public void RawEcdhHkdfAndDirectionalKeysMatch()
    {
        using var ephemeralA = ReadEphemeral("A");
        using var ephemeralB = ReadEphemeral("B");
        byte[] spkiA = ephemeralA.ExportSubjectPublicKeyInfo();
        byte[] spkiB = ephemeralB.ExportSubjectPublicKeyInfo();
        Assert.Equal(Base64("ephemeralA_spki"), spkiA);
        Assert.Equal(Base64("ephemeralB_spki"), spkiB);

        string idA = ProtocolCrypto.DeviceIdFor(Base64("identityA_spki"));
        string idB = ProtocolCrypto.DeviceIdFor(Base64("identityB_spki"));
        Assert.True(string.CompareOrdinal(idA, idB) < 0);
        Assert.Equal(Value("low_id"), idA);
        Assert.Equal(Value("high_id"), idB);

        byte[] shared = ProtocolCrypto.RawSecret(ephemeralA, spkiB);
        Assert.Equal(Hex("ecdh_shared_secret_hex"), shared);
        Assert.Equal(shared, ProtocolCrypto.RawSecret(ephemeralB, spkiA));
        byte[] salt = ProtocolCrypto.Sha256Framed(spkiA, spkiB);
        Assert.Equal(Hex("salt_hex"), salt);
        byte[] prk = ProtocolCrypto.ExtractKey(salt, shared);
        Assert.Equal(Hex("prk_hex"), prk);
        Assert.Equal(Hex("key_low_to_high_hex"), ProtocolCrypto.ExpandMessageKey(prk, idA, idB));
        Assert.Equal(Hex("key_high_to_low_hex"), ProtocolCrypto.ExpandMessageKey(prk, idB, idA));

        using var keysA = ProtocolCrypto.DeriveSessionKeys(ephemeralA, idA, spkiA, idB, spkiB);
        using var keysB = ProtocolCrypto.DeriveSessionKeys(ephemeralB, idB, spkiB, idA, spkiA);
        Assert.Equal(Hex("A_send_key_hex"), keysA.Send);
        Assert.Equal(Hex("key_high_to_low_hex"), keysA.Receive);
        Assert.Equal(keysA.Send, keysB.Receive);
        Assert.Equal(keysA.Receive, keysB.Send);
    }

    [Fact]
    public void AndroidSecEnvelopeSealsAndOpensByteForByte()
    {
        using var ephemeralA = ReadEphemeral("A");
        using var ephemeralB = ReadEphemeral("B");
        byte[] spkiA = ephemeralA.ExportSubjectPublicKeyInfo();
        byte[] spkiB = ephemeralB.ExportSubjectPublicKeyInfo();
        string idA = Value("deviceIdA");
        string idB = Value("deviceIdB");
        using var keysA = ProtocolCrypto.DeriveSessionKeys(ephemeralA, idA, spkiA, idB, spkiB);
        using var keysB = ProtocolCrypto.DeriveSessionKeys(ephemeralB, idB, spkiB, idA, spkiA);
        using var sender = new SecureSession(idA, idB, keysA);
        using var receiver = new SecureSession(idB, idA, keysB);

        JsonElement frame = Vectors.GetProperty("frame1_from_A_to_B");
        long seq = frame.GetProperty("seq").GetInt64();
        string nonce = frame.GetProperty("nonce").GetString()!;
        string envelope = frame.GetProperty("envelope_json").GetString()!;
        byte[] inner = Encoding.UTF8.GetBytes(frame.GetProperty("inner_json").GetString()!);
        Assert.Equal(frame.GetProperty("aad_utf8").GetString(), Encoding.UTF8.GetString(SecureSession.Aad(idA, idB, seq)));

        byte[] sealedFrame = sender.Seal(inner, Convert.FromBase64String(nonce));
        Assert.Equal(envelope, Encoding.UTF8.GetString(sealedFrame));
        using var document = JsonDocument.Parse(sealedFrame);
        Assert.Equal(seq, document.RootElement.GetProperty("seq").GetInt64());
        Assert.Equal(nonce, document.RootElement.GetProperty("n").GetString());
        Assert.Equal(frame.GetProperty("ciphertext").GetString(), document.RootElement.GetProperty("c").GetString());

        SecureReadResult opened = receiver.Open(Encoding.UTF8.GetBytes(envelope));
        Assert.Null(opened.Rejection);
        Assert.Equal(inner, opened.Plaintext);
        Assert.Equal(inner, ChatPayloadCodec.Encode(Assert.IsType<TextMessage>(ChatPayloadCodec.Decode(opened.Plaintext))));
    }

    [Fact]
    public void FramedHashDistinguishesNullFromEmpty()
    {
        Assert.Equal(SHA256.HashData(Convert.FromHexString("FFFFFFFF00000000")),
            ProtocolCrypto.Sha256Framed(null, []));
    }

    private static ECDiffieHellman ReadEphemeral(string name)
    {
        var key = ECDiffieHellman.Create();
        key.ImportECPrivateKey(EcPrivateKey($"ephemeral{name}_private_scalar_hex"), out _);
        return key;
    }

    private static byte[] EcPrivateKey(string scalarName)
    {
        // RFC 5915 ECPrivateKey with the fixed scalar and curve. The provider computes the public point.
        var writer = new AsnWriter(AsnEncodingRules.DER);
        var curveTag = new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true);
        writer.PushSequence();
        writer.WriteInteger(1);
        writer.WriteOctetString(Hex(scalarName));
        writer.PushSequence(curveTag);
        writer.WriteObjectIdentifier("1.2.840.10045.3.1.7");
        writer.PopSequence(curveTag);
        writer.PopSequence();
        return writer.Encode();
    }

    private static string Value(string name) => Vectors.GetProperty(name).GetString()!;
    private static byte[] Base64(string name) => Convert.FromBase64String(Value(name));
    private static byte[] Hex(string name) => Convert.FromHexString(Value(name));
}
