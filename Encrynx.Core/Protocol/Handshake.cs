using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Encrynx.Core.Protocol;

public static class Handshake
{
    public static async Task<SecureChannel> RunAsync(
        Stream input,
        Stream output,
        DeviceIdentity local,
        Action<PeerIdentity>? checkKnownIdentity = null,
        CancellationToken cancellationToken = default)
    {
        using var ephemeral = ECDiffieHellman.Create(ProtocolCrypto.Curve);
        byte[] ephemeralSpki = ephemeral.ExportSubjectPublicKeyInfo();
        var hello = new HelloFrame(
            "HELLO", 1, local.Id, local.Name, Convert.ToBase64String(local.PublicKey.Span),
            Convert.ToBase64String(ephemeralSpki), Convert.ToBase64String(local.SignHello(ephemeralSpki)));

        Task sendHello = FrameCodec.WriteAsync(output, WireJson.Encode(hello), cancellationToken).AsTask();
        Task<byte[]?> receiveHello = FrameCodec.ReadAsync(input, cancellationToken).AsTask();
        await Task.WhenAll(sendHello, receiveHello).ConfigureAwait(false);
        byte[] frame = await receiveHello.ConfigureAwait(false)
            ?? throw new EndOfStreamException("The peer closed the connection before sending HELLO.");

        try
        {
            HelloFrame? remote = WireJson.Decode<HelloFrame>(frame);
            if (remote is null || remote.Type != "HELLO" || remote.Version != 1 || string.IsNullOrEmpty(remote.Id))
                throw new InvalidDataException("Expected a version 1 HELLO frame.");
            if (remote.Id == local.Id)
                throw new InvalidDataException("The peer used this PC's device ID.");

            byte[] identitySpki = WireJson.DecodeBase64(remote.IdentityKey);
            string name = string.IsNullOrWhiteSpace(remote.Name) ? remote.Id : remote.Name;
            var peer = new PeerIdentity(remote.Id, name[..Math.Min(name.Length, 64)], identitySpki);
            checkKnownIdentity?.Invoke(peer);

            if (remote.Id != ProtocolCrypto.DeviceIdFor(identitySpki))
                throw new InvalidDataException("The peer device ID does not match its identity key.");
            byte[] remoteEphemeral = WireJson.DecodeBase64(remote.EphemeralKey);
            if (remoteEphemeral.AsSpan().SequenceEqual(ephemeralSpki))
                throw new InvalidDataException("The peer reflected this PC's ephemeral key.");
            if (!ProtocolCrypto.VerifyHello(identitySpki, remote.Id, remoteEphemeral, WireJson.DecodeBase64(remote.Signature)))
                throw new InvalidDataException("The peer's HELLO signature is invalid.");

            using var keys = ProtocolCrypto.DeriveSessionKeys(ephemeral, local.Id, ephemeralSpki, peer.Id, remoteEphemeral);
            return new SecureChannel(input, output, peer, new SecureSession(local.Id, peer.Id, keys));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException)
        {
            throw new InvalidDataException("The peer sent invalid HELLO data or an invalid P-256 key.", ex);
        }
    }

    private sealed record HelloFrame(
        [property: JsonPropertyName("t")] string Type,
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("ik")] string? IdentityKey,
        [property: JsonPropertyName("ek")] string? EphemeralKey,
        [property: JsonPropertyName("sig")] string? Signature);
}
