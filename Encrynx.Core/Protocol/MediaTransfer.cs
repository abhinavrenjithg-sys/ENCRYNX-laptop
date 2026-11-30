using System.Security.Cryptography;

namespace Encrynx.Core.Protocol;

/// <summary>
/// Photos and voice notes, sent the same way as the Android app: MEDIA_START announces size and
/// SHA-256, then MEDIA_CHUNK frames carry 24 KB pieces, each inside its own encrypted SEC frame.
/// The receiver only keeps the file if the reassembled bytes match the announced hash.
/// </summary>
public static class MediaTransfer
{
    public const string KindImage = "IMAGE";
    public const string KindVoice = "VOICE";
    public const string MimeImage = "image/jpeg";
    public const string MimeVoice = "audio/mp4";
    public const int ChunkBytes = 24 * 1024;
    public const int MaxFileBytes = 1024 * 1024;
    public const long MaxVoiceMs = 60_000;

    public static bool IsValidKind(string kind) => kind is KindImage or KindVoice;

    public static bool AllowedMime(string kind, string mime) =>
        (kind == KindImage && mime == MimeImage) || (kind == KindVoice && mime == MimeVoice);

    public static int ChunkCount(int size) => size == 0 ? 0 : (size + ChunkBytes - 1) / ChunkBytes;

    public static byte[][] Split(byte[] data)
    {
        if (data.Length is 0 or > MaxFileBytes)
            throw new ArgumentException($"File size out of range: {data.Length}.", nameof(data));
        var chunks = new byte[ChunkCount(data.Length)][];
        for (int i = 0; i < chunks.Length; i++)
        {
            int offset = i * ChunkBytes;
            chunks[i] = data.AsSpan(offset, Math.Min(ChunkBytes, data.Length - offset)).ToArray();
        }
        return chunks;
    }

    /// <summary>Text shown in chat lists and stored as the message text.</summary>
    public static string Label(string kind, long durationMs)
    {
        if (kind != KindVoice)
            return "Photo";
        long seconds = Math.Max(1, (long)Math.Round(durationMs / 1000.0));
        return $"Voice note · {seconds / 60}:{seconds % 60:00}";
    }

    public sealed class Incoming
    {
        private readonly byte[] _expectedSha256;
        private readonly byte[]?[] _chunks;
        private int _received;

        public Incoming(MediaStart start)
        {
            if (!IsValidKind(start.Kind))
                throw new InvalidDataException("Unknown media kind.");
            if (!AllowedMime(start.Kind, start.Mime))
                throw new InvalidDataException("Unsupported media type.");
            if (start.Size is <= 0 or > MaxFileBytes)
                throw new InvalidDataException("File size out of range.");
            if (start.Chunks != ChunkCount(start.Size))
                throw new InvalidDataException("Chunk count does not match size.");
            if (start.Sha256.Length != 32)
                throw new InvalidDataException("Missing file hash.");
            if (start.Kind == KindVoice && start.DurationMs is <= 0 or > MaxVoiceMs + 2_000)
                throw new InvalidDataException("Voice note length out of range.");

            Start = start with { DurationMs = start.Kind == KindVoice ? start.DurationMs : 0 };
            _expectedSha256 = start.Sha256.ToArray();
            _chunks = new byte[start.Chunks][];
        }

        public MediaStart Start { get; }
        public bool IsComplete => _received == _chunks.Length;
        public int Received => _received;
        public int Total => _chunks.Length;

        /// <returns>true once every chunk has arrived.</returns>
        public bool Accept(int index, byte[] data)
        {
            if (index < 0 || index >= _chunks.Length)
                throw new InvalidDataException("Chunk index out of range.");
            int expected = index < _chunks.Length - 1 ? ChunkBytes : Start.Size - ChunkBytes * (_chunks.Length - 1);
            if (data.Length != expected)
                throw new InvalidDataException("Chunk has the wrong length.");
            if (_chunks[index] is null)
            {
                _chunks[index] = data;
                _received++;
            }
            return IsComplete;
        }

        public byte[] Assemble()
        {
            if (!IsComplete)
                throw new InvalidOperationException("Transfer is incomplete.");
            byte[] file = new byte[Start.Size];
            int offset = 0;
            foreach (byte[]? chunk in _chunks)
            {
                chunk!.CopyTo(file, offset);
                offset += chunk.Length;
            }
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), _expectedSha256))
                throw new InvalidDataException("File hash does not match.");
            return file;
        }
    }
}
