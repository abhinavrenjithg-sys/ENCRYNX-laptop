using System.Globalization;
using Encrynx.Core.Mesh;
using Encrynx.Core.Protocol;

namespace Encrynx.Core.Tests;

public sealed class RoomTests
{
    [Fact]
    public void AcceptsSignedPacketsProducedByAndroidPhase1()
    {
        // Produced with Phase 1's MeshPacket, MeshPayloads, and MeshRooms, using a fresh test key.
        const string announcement = "AQEHAAAAAaIrd8gAAQIDBAUGBwhwrN+NZDaq7v//////////AMoADkFuZHJvaWQg7aC+7bSdAFsw"
            + "WTATBgcqhkjOPQIBBggqhkjOPQMBBwNCAASICEOl4sy5VfBHSjKLmyXHu8K662jij8EftDGEbQ5whS+qZTznmAm+ps"
            + "ZjQsjPT0E4T/JPn4B9xFSS/ggqJ5xVAFswWTATBgcqhkjOPQIBBggqhkjOPQMBBwNCAASICEOl4sy5VfBHSjKLmyXHu"
            + "8K662jij8EftDGEbQ5whS+qZTznmAm+psZjQsjPT0E4T/JPn4B9xFSS/ggqJ5xVRzBFAiEA/gDnfLvmbt7v2oLB8Y"
            + "qaTWmX5MKVmwjkLk5Eb6faGGkCIHhPULLXUWR02AEDajEDVg0L0mcc6iH0A+og19AuEKDV";
        const string encrypted = "AQYHAAAAAaIrd8gACAcGBQQDAgFwrN+NZDaq7v//////////AGdJstf8ePqSFrI63Jhy3+sLtnzSSt3g"
            + "ZPNSL/Nx3AaXjB3wGcFXOa7+N0L+3lq2d2XZDZbSLgE5ajNY1LjUqGwxDLoKXdd7lI2LMeHCvFEWrBOXqqgLzpLya"
            + "VYezPgTXoDFlyzHtiOlRzBFAiAwGsPSzf4mdGyyyogWbHN7aYOGvbTijat0jssUb2j1UAIhAM3g8pargjjAdDcgQNC2"
            + "LCAkGMhj6rG1y01htvnVuVND";

        using var local = DeviceIdentity.Create("Windows");
        var mesh = new RoomMesh(local, _ => null);
        var when = DateTimeOffset.Parse("2026-11-30T08:00:00Z", CultureInfo.InvariantCulture);
        mesh.JoinRoom("0042");
        Assert.True(mesh.Receive(Convert.FromBase64String(announcement), when).NewPeer);
        RoomMessage message = Assert.IsType<RoomMessage>(mesh.Receive(Convert.FromBase64String(encrypted), when).Message);
        Assert.Equal("0042", message.Code);
        Assert.Equal("Android 🤝", message.SenderName);
        Assert.Equal(new TextMessage(Guid.Parse("29fec6b0-aea6-4015-a366-75f09ac15c46"), "Café 🚀\0 from Android", when),
            message.Message);
    }

    [Fact]
    public void RoomCodesAcceptLeadingZerosAndJavaTextUsesModifiedUtf8()
    {
        Assert.True(RoomCodes.IsValid("0042"));
        Assert.False(RoomCodes.IsValid("42"));
        Assert.False(RoomCodes.IsValid("１２３４"));
        Assert.Equal("ROOM0042", RoomCodes.ConversationId("0042"));
        Assert.Equal(Convert.FromHexString("41C080C3A9EDA0BDEDB880"), MeshPayloads.EncodeText("A\0é😀"));
    }

    [Fact]
    public void SignedEncryptedRoomMessagesRelayAndValidateBeforeDeduplication()
    {
        using var identityA = DeviceIdentity.Create("Phone 😀");
        using var identityB = DeviceIdentity.Create("Relay");
        using var identityC = DeviceIdentity.Create("PC");
        var phone = new RoomMesh(identityA, _ => null);
        var relay = new RoomMesh(identityB, _ => null);
        var pc = new RoomMesh(identityC, _ => null);
        var now = DateTimeOffset.Parse("2026-11-30T08:00:00Z", CultureInfo.InvariantCulture);

        phone.JoinRoom("0042");
        pc.JoinRoom("0042");
        byte[] announcement = phone.Announce(now);
        MeshReception announced = relay.Receive(announcement, now);
        Assert.True(announced.NewPeer);
        Assert.NotNull(announced.Relay);
        Assert.True(pc.Receive(announced.Relay, now).NewPeer);

        var message = new TextMessage(Guid.NewGuid(), "Café 🚀\0 after class", now);
        byte[] packet = phone.SendRoomMessage("0042", message);
        byte[] tampered = packet.ToArray();
        tampered[60] ^= 0x40;
        Assert.NotNull(relay.Receive(tampered, now).Rejection);
        MeshReception forwarded = relay.Receive(packet, now);
        Assert.Null(forwarded.Message);
        Assert.NotNull(forwarded.Relay);
        Assert.Equal((byte)6, forwarded.Relay[2]);
        Assert.Null(relay.Receive(packet, now).Relay);

        MeshReception accepted = pc.Receive(forwarded.Relay, now);
        Assert.Equal(new RoomMessage("0042", "Phone 😀", message), accepted.Message);
        Assert.Null(pc.Receive(forwarded.Relay, now).Message);
        Assert.NotNull(pc.Receive(phone.SendRoomMessage("0042", message with { Timestamp = now.AddMinutes(-16) }), now).Rejection);

        pc.LeaveRoom("0042");
        pc.JoinRoom("0043");
        Assert.Null(pc.Receive(phone.SendRoomMessage("0042", message), now).Message);
    }

    [Fact]
    public void MinimumMtuFragmentsReassembleOutOfOrderAndIgnoreDuplicates()
    {
        byte[] packet = Enumerable.Range(0, 900).Select(index => (byte)index).ToArray();
        byte[][] fragments = MeshFragments.Split(packet, 20);
        Assert.All(fragments, part => Assert.InRange(part.Length, 5, 20));
        var receiver = new MeshFragments();
        Assert.Null(receiver.Accept(fragments[^1], 1));
        Assert.Null(receiver.Accept(fragments[^1], 2));
        foreach (byte[] part in fragments.Skip(1).SkipLast(1).Reverse())
            Assert.Null(receiver.Accept(part, 3));
        Assert.Equal(packet, receiver.Accept(fragments[0], 4));
    }
}
