using System.Security.Cryptography;
using System.Text;
using Encrynx.Core.Protocol;
using Encrynx.Core.Storage;

namespace Encrynx.Core.Tests;

public sealed class MediaTransferTests
{
    private static byte[] Sample(int size)
    {
        var data = new byte[size];
        RandomNumberGenerator.Fill(data);
        return data;
    }

    [Fact]
    public void SplitsAndReassemblesAPhoto()
    {
        byte[] photo = Sample(MediaTransfer.ChunkBytes * 3 + 17);
        byte[][] chunks = MediaTransfer.Split(photo);
        Assert.Equal(4, chunks.Length);

        var incoming = new MediaTransfer.Incoming(new MediaStart(Guid.NewGuid(), MediaTransfer.KindImage,
            MediaTransfer.MimeImage, photo.Length, chunks.Length, SHA256.HashData(photo), DateTimeOffset.UtcNow, 0));
        // Out of order and with a duplicate, as a reconnecting sender might produce.
        Assert.False(incoming.Accept(2, chunks[2]));
        Assert.False(incoming.Accept(0, chunks[0]));
        Assert.False(incoming.Accept(0, chunks[0]));
        Assert.False(incoming.Accept(3, chunks[3]));
        Assert.True(incoming.Accept(1, chunks[1]));
        Assert.Equal(photo, incoming.Assemble());
    }

    [Fact]
    public void RejectsATamperedFile()
    {
        byte[] photo = Sample(1000);
        byte[] hash = SHA256.HashData(photo);
        photo[10] ^= 1;
        var incoming = new MediaTransfer.Incoming(new MediaStart(Guid.NewGuid(), MediaTransfer.KindImage,
            MediaTransfer.MimeImage, photo.Length, 1, hash, DateTimeOffset.UtcNow, 0));
        Assert.True(incoming.Accept(0, photo));
        Assert.Throws<InvalidDataException>(() => incoming.Assemble());
    }

    [Theory]
    [InlineData("VIDEO", "video/mp4", 100, 1, 0)]
    [InlineData("IMAGE", "image/png", 100, 1, 0)]
    [InlineData("IMAGE", "image/jpeg", 2_000_000, 82, 0)]
    [InlineData("IMAGE", "image/jpeg", 100, 2, 0)]
    [InlineData("VOICE", "audio/mp4", 100, 1, 0)]
    [InlineData("VOICE", "audio/mp4", 100, 1, 90_000)]
    public void RejectsBadAnnouncements(string kind, string mime, int size, int chunks, long duration)
    {
        var start = new MediaStart(Guid.NewGuid(), kind, mime, size, chunks, new byte[32], DateTimeOffset.UtcNow, duration);
        Assert.Throws<InvalidDataException>(() => new MediaTransfer.Incoming(start));
    }

    [Fact]
    public void RejectsWrongChunkLength()
    {
        var incoming = new MediaTransfer.Incoming(new MediaStart(Guid.NewGuid(), MediaTransfer.KindImage,
            MediaTransfer.MimeImage, MediaTransfer.ChunkBytes + 5, 2, new byte[32], DateTimeOffset.UtcNow, 0));
        Assert.Throws<InvalidDataException>(() => incoming.Accept(1, new byte[6]));
        Assert.Throws<InvalidDataException>(() => incoming.Accept(2, new byte[5]));
    }

    [Fact]
    public void ReadsAndroidMediaFrames()
    {
        byte[] sha = SHA256.HashData(Encoding.UTF8.GetBytes("voice"));
        string json = "{\"type\":\"MEDIA_START\",\"id\":\"3f2a6c1e-8a1b-4c3d-9e8f-0a1b2c3d4e5f\",\"kind\":\"VOICE\","
            + "\"mime\":\"audio/mp4\",\"size\":5,\"chunks\":1,\"sha\":\"" + Convert.ToBase64String(sha)
            + "\",\"ts\":\"2026-11-30T10:15:30.250Z\",\"dur\":4200}";
        var start = Assert.IsType<MediaStart>(ChatPayloadCodec.Decode(Encoding.UTF8.GetBytes(json)));
        Assert.Equal("VOICE", start.Kind);
        Assert.Equal(4200, start.DurationMs);
        Assert.Equal(sha, start.Sha256);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 10, 15, 30, 250, TimeSpan.Zero), start.Timestamp);

        string chunkJson = "{\"type\":\"MEDIA_CHUNK\",\"id\":\"3f2a6c1e-8a1b-4c3d-9e8f-0a1b2c3d4e5f\",\"i\":0,\"d\":\"dm9pY2U=\"}";
        var chunk = Assert.IsType<MediaChunk>(ChatPayloadCodec.Decode(Encoding.UTF8.GetBytes(chunkJson)));
        Assert.Equal("voice"u8.ToArray(), chunk.Data);
        Assert.Equal(start.Id, chunk.Id);
    }

    [Fact]
    public void EncodesFramesAndroidCanRead()
    {
        var start = new MediaStart(Guid.NewGuid(), MediaTransfer.KindImage, MediaTransfer.MimeImage, 10, 1,
            new byte[32], DateTimeOffset.UtcNow, 0);
        var decoded = Assert.IsType<MediaStart>(ChatPayloadCodec.Decode(ChatPayloadCodec.Encode(start)));
        Assert.Equal(start.Id, decoded.Id);
        Assert.Equal(start.Size, decoded.Size);
        Assert.Equal(start.Sha256, decoded.Sha256);

        string json = Encoding.UTF8.GetString(ChatPayloadCodec.Encode(new MediaChunk(start.Id, 0, [1, 2, 3])));
        Assert.Contains("\"type\":\"MEDIA_CHUNK\"", json);
        Assert.Contains("\"i\":0", json);
        Assert.Contains("\"d\":\"AQID\"", json);
    }

    [Fact]
    public void ChunkFramesStayUnderTheFrameLimit()
    {
        // Inner JSON, then AES-GCM, then Base64 inside the SEC envelope: about 1.8x growth.
        byte[] inner = ChatPayloadCodec.Encode(new MediaChunk(Guid.NewGuid(), 42, Sample(MediaTransfer.ChunkBytes)));
        int envelope = (inner.Length + 16 + 2) / 3 * 4 + 200;
        Assert.True(envelope < FrameCodec.MaxFrameLength, $"envelope {envelope} bytes");
    }

    [Fact]
    public void StoresMediaEncryptedAndKeepsTheKind()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, $"media-test-{Guid.NewGuid():N}");
        try
        {
            byte[] photo = Sample(4096);
            var id = Guid.NewGuid();
            using (var store = LocalStore.Open(directory, "Test laptop"))
            {
                store.SaveMedia(id, photo);
                Assert.True(store.TryAddIncoming("PEER", new TextMessage(id, "Photo", DateTimeOffset.UtcNow),
                    mediaKind: MediaTransfer.KindImage));
                Assert.True(store.HasMessage(id));
            }

            byte[] onDisk = File.ReadAllBytes(Path.Combine(directory, "media", $"{id:N}.bin"));
            Assert.False(onDisk.AsSpan().IndexOf(photo.AsSpan(0, 64)) >= 0);
            using var reloaded = LocalStore.Open(directory, "Test laptop");
            Assert.Equal(photo, reloaded.ReadMedia(id));
            StoredMessage message = Assert.Single(reloaded.GetMessages("PEER"));
            Assert.Equal(MediaTransfer.KindImage, message.MediaKind);
            Assert.Equal("Voice note · 0:04", MediaTransfer.Label(MediaTransfer.KindVoice, 4200));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DeletesMessagesChatsAndTheirMediaAcrossRestarts()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, $"delete-test-{Guid.NewGuid():N}");
        try
        {
            var keep = new TextMessage(Guid.NewGuid(), "keep me", DateTimeOffset.UtcNow.AddSeconds(-3));
            var drop = new TextMessage(Guid.NewGuid(), "drop me", DateTimeOffset.UtcNow.AddSeconds(-2));
            var photo = Guid.NewGuid();
            using (var store = LocalStore.Open(directory, "Test laptop"))
            {
                store.AddOutgoing("A", keep);
                store.AddOutgoing("A", drop);
                store.SaveMedia(photo, Sample(100));
                store.TryAddIncoming("B", new TextMessage(photo, "Photo", DateTimeOffset.UtcNow), mediaKind: MediaTransfer.KindImage);
                store.TryAddIncoming("B", new TextMessage(Guid.NewGuid(), "hello", DateTimeOffset.UtcNow));

                Assert.False(store.DeleteMessage("B", drop.Id));
                Assert.True(store.DeleteMessage("A", drop.Id));
                Assert.Equal(2, store.DeleteConversation("B"));
                Assert.Null(store.ReadMedia(photo));
                Assert.Equal(0, store.GetUnreadCount("B"));
                // History keeps working after a rewrite.
                store.AddOutgoing("A", new TextMessage(Guid.NewGuid(), "after", DateTimeOffset.UtcNow));
            }

            using var reloaded = LocalStore.Open(directory, "Test laptop");
            Assert.Equal(["keep me", "after"], reloaded.GetMessages("A").Select(m => m.Text).ToArray());
            Assert.Empty(reloaded.GetMessages("B"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
