using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Encrynx.Core.Mesh;

namespace Encrynx.Core.Protocol;

/// <summary>
/// Invite cards, invite links and room links, in the same formats as the Android app.
/// Card: <c>ENCRYNX1|deviceId|name|identityKey|meshKey</c> (Base64url, no padding).
/// Invite links: <c>encrynx://join/&lt;card&gt;</c> and <c>https://encrynx.netlify.app/join#&lt;card&gt;</c>.
/// Room links: <c>encrynx://room/1234</c> and <c>https://encrynx.netlify.app/room#1234</c>.
/// </summary>
public static partial class InviteLinks
{
    public const string JoinAppPrefix = "encrynx://join/";
    public const string JoinWebPrefix = "https://encrynx.netlify.app/join#";
    public const string RoomAppPrefix = "encrynx://room/";
    public const string RoomWebPrefix = "https://encrynx.netlify.app/room#";
    private const string CardPrefix = "ENCRYNX1";

    [GeneratedRegex(@"(?:encrynx://join/|https://encrynx\.netlify\.app/join#)([A-Za-z0-9_-]{20,2000})")]
    private static partial Regex JoinPattern();

    [GeneratedRegex(@"(?:encrynx://room/|https://encrynx\.netlify\.app/room#)(\d{4})(?!\d)")]
    private static partial Regex RoomPattern();

    [GeneratedRegex(@"^\s*(\d{4})\s*$")]
    private static partial Regex BareCodePattern();

    /// <summary>This PC's card. The PC has no mesh inbox, so its identity key stands in for the mesh key.</summary>
    public static string Card(DeviceIdentity identity)
    {
        string name = identity.Name.Length > 40 ? identity.Name[..40] : identity.Name;
        string key = B64(identity.PublicKey.Span);
        return $"{CardPrefix}|{identity.Id}|{B64(Encoding.UTF8.GetBytes(name))}|{key}|{key}";
    }

    public static string WebLink(DeviceIdentity identity) => JoinWebPrefix + B64(Encoding.UTF8.GetBytes(Card(identity)));
    public static string AppLink(DeviceIdentity identity) => JoinAppPrefix + B64(Encoding.UTF8.GetBytes(Card(identity)));

    public static string ShareText(DeviceIdentity identity) =>
        $"Chat with me privately on ENCRYNX (works offline over Bluetooth): {WebLink(identity)}\n\n"
        + "Open ENCRYNX → Connect with QR code → Paste invite link.\n"
        + $"Direct app link: {AppLink(identity)}\n— {identity.Name}";

    public static string RoomWebLink(string code) => RoomWebPrefix + code;
    public static string RoomAppLink(string code) => RoomAppPrefix + code;

    public static string RoomShareText(string code) =>
        $"Join my ENCRYNX room {code}: {RoomWebLink(code)}\n"
        + $"Or open ENCRYNX → Join room → paste this link or enter {code}.\nDirect app link: {RoomAppLink(code)}";

    /// <returns>The room code in a room link or a bare 4-digit code, or null.</returns>
    public static string? ExtractRoomCode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        Match link = RoomPattern().Match(text);
        if (link.Success)
            return link.Groups[1].Value;
        Match bare = BareCodePattern().Match(text);
        return bare.Success ? bare.Groups[1].Value : null;
    }

    /// <summary>Reads a peer from an invite link (anywhere in the text) or a raw card.</summary>
    /// <exception cref="InvalidDataException">The text holds no valid ENCRYNX invite.</exception>
    public static PeerIdentity ParsePeer(string text)
    {
        string card = text.Trim();
        Match link = JoinPattern().Match(text);
        if (link.Success)
        {
            try
            {
                card = Encoding.UTF8.GetString(FromB64(link.Groups[1].Value));
            }
            catch (FormatException)
            {
                throw new InvalidDataException("This invite link is damaged.");
            }
        }

        string[] parts = card.Split('|');
        if (parts.Length != 5 || parts[0] != CardPrefix)
            throw new InvalidDataException("This is not an ENCRYNX invite link or code.");
        try
        {
            string name = Encoding.UTF8.GetString(FromB64(parts[2])).Trim();
            byte[] key = FromB64(parts[3]);
            byte[] meshKey = FromB64(parts[4]);
            if (key.Length == 0 || meshKey.Length == 0 || ProtocolCrypto.DeviceIdFor(key) != parts[1])
                throw new InvalidDataException("The invite's device ID doesn't match its key.");
            using (var check = ECDsa.Create())
                check.ImportSubjectPublicKeyInfo(key, out _);
            using (var check = ECDiffieHellman.Create())
                check.ImportSubjectPublicKeyInfo(meshKey, out _);
            return new PeerIdentity(parts[1], name.Length == 0 ? "Unknown device" : name, key);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new InvalidDataException("This invite contains an invalid key.");
        }
    }

    private static string B64(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromB64(string text)
    {
        string s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }
}
