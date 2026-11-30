using System.Buffers.Binary;
using System.Security.Cryptography;
using Encrynx.Core.Protocol;

namespace Encrynx.Core.Mesh;

public sealed record RoomMessage(string Code, string SenderName, TextMessage Message);
public sealed record MeshReception(byte[]? Relay = null, RoomMessage? Message = null, bool NewPeer = false, string? Rejection = null);

// Serialize calls to a node so packet verification, deduplication, and room membership stay ordered.
public sealed class RoomMesh
{
    private const int MaxPeers = 1024;
    private const int MaxRememberedPackets = 4096;
    private readonly DeviceIdentity _identity;
    private readonly Func<string, PeerIdentity?> _knownPeer;
    private readonly byte[] _meshKey;
    private readonly Dictionary<string, PeerIdentity> _peers = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, string> _rooms = [];
    private readonly HashSet<ulong> _seen = [];
    private readonly Queue<(ulong Packet, long Received)> _seenOrder = [];

    public RoomMesh(DeviceIdentity identity, Func<string, PeerIdentity?> knownPeer)
    {
        _identity = identity;
        _knownPeer = knownPeer;
        using var meshKey = ECDiffieHellman.Create(ProtocolCrypto.Curve);
        _meshKey = meshKey.ExportSubjectPublicKeyInfo();
    }

    public void JoinRoom(string code)
    {
        if (!RoomCodes.IsValid(code))
            throw new ArgumentException("Use a four-digit room code.", nameof(code));
        _rooms[BinaryPrimitives.ReadUInt64BigEndian(RoomCodes.Tag(code))] = code;
    }

    public void LeaveRoom(string code) => _rooms.Remove(BinaryPrimitives.ReadUInt64BigEndian(RoomCodes.Tag(code)));

    public byte[] Announce(DateTimeOffset now) =>
        Sign(MeshPacket.Create(MeshPacket.Announce, _identity.Id, now.ToUnixTimeMilliseconds(),
            MeshPayloads.Announce(_identity.Name, _identity.PublicKey.Span, _meshKey)));

    public byte[] SendRoomMessage(string code, TextMessage message)
    {
        if (!_rooms.ContainsValue(code) || message.Text.Length > ChatPayloadCodec.MaxTextLength)
            throw new ArgumentException("Join the room and use a message of up to 2,000 characters.");
        MeshPacket header = MeshPacket.Create(MeshPacket.Room, _identity.Id, message.Timestamp.ToUnixTimeMilliseconds(), []);
        return Sign(header with { Payload = RoomCodes.Seal(code, MeshPayloads.Chat(message), header) });
    }

    public MeshReception Receive(ReadOnlySpan<byte> bytes, DateTimeOffset now)
    {
        MeshPacket? packet = MeshPacket.Decode(bytes);
        if (packet is null)
            return new MeshReception(Rejection: "Malformed mesh packet.");
        if (packet.SenderId == _identity.Id)
            return new MeshReception();

        long received = now.ToUnixTimeMilliseconds();
        if (packet.Timestamp < received - 900_000 || packet.Timestamp > received + 300_000)
            return new MeshReception(Rejection: "Mesh packet timestamp was outside the accepted window.");

        while (_seenOrder.TryPeek(out var oldest) && oldest.Received < received - 1_200_000)
            _seen.Remove(_seenOrder.Dequeue().Packet);
        ulong packetId = BinaryPrimitives.ReadUInt64BigEndian(packet.Id);
        if (_seen.Contains(packetId))
            return new MeshReception();

        try
        {
            PeerIdentity? known = _peers.GetValueOrDefault(packet.SenderId) ?? _knownPeer(packet.SenderId);
            PeerIdentity? peer = packet.Type == MeshPacket.Announce
                ? MeshPayloads.ReadAnnounce(packet.SenderId, packet.Payload)
                : known;
            if (peer is null)
                return new MeshReception();
            if ((known is not null && !known.PublicKey.AsSpan().SequenceEqual(peer.PublicKey))
                || ProtocolCrypto.DeviceIdFor(peer.PublicKey) != peer.Id
                || !ProtocolCrypto.VerifySignature(peer.PublicKey, packet.SigningBytes(), packet.Signature))
                return new MeshReception(Rejection: "Mesh packet identity or signature did not match.");

            _seen.Add(packetId);
            _seenOrder.Enqueue((packetId, received));
            if (_seen.Count > MaxRememberedPackets)
                _seen.Remove(_seenOrder.Dequeue().Packet);

            bool newPeer = packet.Type == MeshPacket.Announce && !_peers.ContainsKey(peer.Id);
            if (packet.Type == MeshPacket.Announce)
            {
                if (newPeer && _peers.Count == MaxPeers)
                    _peers.Remove(_peers.Keys.First());
                _peers[peer.Id] = peer;
            }

            RoomMessage? message = OpenRoom(packet, peer.Name);
            byte[]? relay = packet.Ttl > 1 && packet.RecipientId != _identity.Id
                ? (packet with { Ttl = (byte)(packet.Ttl - 1) }).Encode()
                : null;
            return new MeshReception(relay, message, newPeer);
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
        {
            return new MeshReception(Rejection: "Mesh packet authentication or payload check failed.");
        }
    }

    private byte[] Sign(MeshPacket packet) => (packet with { Signature = _identity.Sign(packet.SigningBytes()) }).Encode();

    private RoomMessage? OpenRoom(MeshPacket packet, string sender)
    {
        if (packet.Type != MeshPacket.Room || packet.RecipientId != MeshPacket.Broadcast || packet.Payload.Length < RoomCodes.MinimumPayload
            || !_rooms.TryGetValue(BinaryPrimitives.ReadUInt64BigEndian(packet.Payload), out string? code))
            return null;
        byte[] plaintext = RoomCodes.Open(code, packet);
        try
        {
            return new RoomMessage(code, sender, MeshPayloads.ReadChat(plaintext, packet.Timestamp));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
