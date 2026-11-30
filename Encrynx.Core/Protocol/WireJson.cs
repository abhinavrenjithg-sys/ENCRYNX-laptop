using System.Text.Encodings.Web;
using System.Text.Json;

namespace Encrynx.Core.Protocol;

internal static class WireJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        // The JSON is sent over RFCOMM and is never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T? Decode<T>(ReadOnlySpan<byte> json) => JsonSerializer.Deserialize<T>(json, Options);

    public static byte[] DecodeBase64(string? text)
    {
        if (text is null)
            throw new FormatException("Missing Base64 value.");

        byte[] bytes = Convert.FromBase64String(text);
        if (text != Convert.ToBase64String(bytes))
            throw new FormatException("Expected standard Base64 with padding.");

        return bytes;
    }
}
