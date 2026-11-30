using System.Text;
using Encrynx.Core.Protocol;

namespace Encrynx.Core.Tests;

public sealed class InviteLinkTests
{
    [Fact]
    public void RoundTripsThisPcsInvite()
    {
        using DeviceIdentity identity = DeviceIdentity.Create("Lab PC");
        PeerIdentity fromWeb = InviteLinks.ParsePeer("hi! " + InviteLinks.ShareText(identity));
        Assert.Equal(identity.Id, fromWeb.Id);
        Assert.Equal("Lab PC", fromWeb.Name);
        Assert.Equal(identity.PublicKey.ToArray(), fromWeb.PublicKey);
        Assert.Equal(identity.Id, InviteLinks.ParsePeer(InviteLinks.Card(identity)).Id);
        Assert.Equal(identity.Id, InviteLinks.ParsePeer(InviteLinks.AppLink(identity)).Id);
    }

    [Fact]
    public void ReadsAnAndroidCard()
    {
        // Built exactly like Android QrIdentity.encode(): Base64url without padding.
        using DeviceIdentity phone = DeviceIdentity.Create("x");
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        byte[] key = phone.PublicKey.ToArray();
        string card = $"ENCRYNX1|{phone.Id}|{B64(Encoding.UTF8.GetBytes("Abhinav's S23"))}|{B64(key)}|{B64(key)}";
        PeerIdentity peer = InviteLinks.ParsePeer("https://encrynx.netlify.app/join#" + B64(Encoding.UTF8.GetBytes(card)));
        Assert.Equal("Abhinav's S23", peer.Name);
    }

    [Fact]
    public void RejectsForgedOrBrokenInvites()
    {
        using DeviceIdentity a = DeviceIdentity.Create("A");
        using DeviceIdentity b = DeviceIdentity.Create("B");
        string forged = InviteLinks.Card(a).Replace(a.Id, b.Id);
        Assert.Throws<InvalidDataException>(() => InviteLinks.ParsePeer(forged));
        Assert.Throws<InvalidDataException>(() => InviteLinks.ParsePeer("hello"));
        Assert.Throws<InvalidDataException>(() => InviteLinks.ParsePeer("ENCRYNX1|X|Y|Z|W"));
    }

    [Theory]
    [InlineData("encrynx://room/0042", "0042")]
    [InlineData("join https://encrynx.netlify.app/room#7310 please", "7310")]
    [InlineData(" 9876 ", "9876")]
    [InlineData("12345", null)]
    [InlineData("encrynx://room/12345", null)]
    [InlineData("call me at 1234 tomorrow", null)]
    public void ExtractsRoomCodes(string text, string? code) => Assert.Equal(code, InviteLinks.ExtractRoomCode(text));

    [Fact]
    public void RoomShareTextContainsItsLink() =>
        Assert.Equal("5521", InviteLinks.ExtractRoomCode(InviteLinks.RoomShareText("5521")));
}
