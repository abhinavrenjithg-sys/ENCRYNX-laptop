using System.Globalization;
using System.Text.Json;

namespace Encrynx.Core.Protocol;

public enum DeliveryState
{
    Pending,
    Sent,
    Delivered,
    Read,
    Failed
}

public abstract record ChatPayload(Guid Id);
public sealed record TextMessage(Guid Id, string Text, DateTimeOffset Timestamp) : ChatPayload(Id);
public sealed record Receipt(Guid Id, DeliveryState State) : ChatPayload(Id);
public sealed record MediaStart(Guid Id, string Kind, string Mime, int Size, int Chunks, byte[] Sha256,
    DateTimeOffset Timestamp, long DurationMs) : ChatPayload(Id);
public sealed record MediaChunk(Guid Id, int Index, byte[] Data) : ChatPayload(Id);

public static class ChatPayloadCodec
{
    public const int MaxTextLength = 2_000;
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static byte[] Encode(TextMessage message)
    {
        if (message.Text.Length > MaxTextLength)
            throw new ArgumentException($"Messages can contain at most {MaxTextLength} characters.", nameof(message));

        return WireJson.Encode(new
        {
            type = "MSG",
            id = message.Id,
            text = message.Text,
            ts = message.Timestamp.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture)
        });
    }

    public static byte[] Encode(Receipt receipt)
    {
        string state = receipt.State switch
        {
            DeliveryState.Delivered => "DELIVERED",
            DeliveryState.Read => "READ",
            _ => throw new ArgumentException("A receipt must be DELIVERED or READ.", nameof(receipt))
        };
        return WireJson.Encode(new { type = "ACK", id = receipt.Id, state });
    }

    public static byte[] Encode(MediaStart start) => WireJson.Encode(new
    {
        type = "MEDIA_START",
        id = start.Id,
        kind = start.Kind,
        mime = start.Mime,
        size = start.Size,
        chunks = start.Chunks,
        sha = Convert.ToBase64String(start.Sha256),
        ts = start.Timestamp.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture),
        dur = start.DurationMs
    });

    public static byte[] Encode(MediaChunk chunk) => WireJson.Encode(new
    {
        type = "MEDIA_CHUNK",
        id = chunk.Id,
        i = chunk.Index,
        d = Convert.ToBase64String(chunk.Data)
    });

    public static ChatPayload? Decode(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string type = RequiredString(root, "type");
        if (type is not ("MSG" or "ACK" or "MEDIA_START" or "MEDIA_CHUNK"))
            return null;

        if (!Guid.TryParseExact(RequiredString(root, "id"), "D", out Guid id))
            throw new InvalidDataException("Invalid message ID.");

        if (type == "MEDIA_CHUNK")
            return new MediaChunk(id, RequiredInt(root, "i"), WireJson.DecodeBase64(RequiredString(root, "d")));

        if (type == "MEDIA_START")
        {
            // Android falls back to "now" for a bad timestamp; do the same.
            DateTimeOffset started = DateTimeOffset.TryParseExact(RequiredString(root, "ts"), TimestampFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsed) ? parsed : DateTimeOffset.UtcNow;
            long duration = root.TryGetProperty("dur", out JsonElement dur) && dur.ValueKind == JsonValueKind.Number
                && dur.TryGetInt64(out long ms) ? ms : 0;
            return new MediaStart(id, RequiredString(root, "kind"), RequiredString(root, "mime"),
                RequiredInt(root, "size"), RequiredInt(root, "chunks"),
                WireJson.DecodeBase64(RequiredString(root, "sha")), started, duration);
        }

        if (type == "ACK")
        {
            return RequiredString(root, "state") switch
            {
                "DELIVERED" => new Receipt(id, DeliveryState.Delivered),
                "READ" => new Receipt(id, DeliveryState.Read),
                _ => throw new InvalidDataException("Invalid receipt state.")
            };
        }

        string text = RequiredString(root, "text");
        if (text.Length > MaxTextLength)
            throw new InvalidDataException("Message exceeds the character limit.");

        if (!DateTimeOffset.TryParseExact(RequiredString(root, "ts"), TimestampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset timestamp))
            throw new InvalidDataException("Invalid message timestamp.");

        return new TextMessage(id, text, timestamp);
    }

    private static int RequiredInt(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out JsonElement value)
            || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number))
            throw new InvalidDataException($"Missing or invalid {property}.");
        return number;
    }

    private static string RequiredString(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out JsonElement value)
            || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Missing or invalid {property}.");

        return value.GetString()!;
    }
}
