using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Encrynx.Core.Protocol;

namespace Encrynx.Core.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void RoundTripRejectsTamperingReplayAndReordering()
    {
        using var keysA = new SessionKeys(new byte[32], Enumerable.Repeat((byte)1, 32).ToArray());
        using var keysB = new SessionKeys(keysA.Receive.ToArray(), keysA.Send.ToArray());
        using var a = new SecureSession("A", "B", keysA);
        using var b = new SecureSession("B", "A", keysB);
        byte[] message = """{"type":"MSG"}"""u8.ToArray();

        byte[] first = a.Seal(message);
        JsonObject tampered = JsonNode.Parse(first)!.AsObject();
        byte[] ciphertext = Convert.FromBase64String(tampered["c"]!.GetValue<string>());
        ciphertext[0] ^= 0x80;
        tampered["c"] = Convert.ToBase64String(ciphertext);
        Assert.Equal(SecureFrameRejection.IntegrityFailure, b.Open(WireJson.Encode(tampered)).Rejection);

        JsonObject forged = JsonNode.Parse(first)!.AsObject();
        forged["seq"] = long.MaxValue;
        Assert.Equal(SecureFrameRejection.IntegrityFailure, b.Open(WireJson.Encode(forged)).Rejection);
        Assert.Equal(message, b.Open(first).Plaintext);
        Assert.Equal(SecureFrameRejection.Replay, b.Open(first).Rejection);

        byte[] earlier = a.Seal(message);
        byte[] later = a.Seal(message);
        Assert.Equal(message, b.Open(later).Plaintext);
        Assert.Equal(SecureFrameRejection.Replay, b.Open(earlier).Rejection);
        Assert.Equal(message, a.Open(b.Seal(message)).Plaintext);
    }

    [Fact]
    public async Task FramesUseBigEndianLengthsAndReadToEof()
    {
        using var buffer = new MemoryStream();
        byte[] data = new byte[FrameCodec.MaxFrameLength];
        data[^1] = 42;
        await FrameCodec.WriteAsync(buffer, data);
        await FrameCodec.WriteAsync(buffer, "x"u8.ToArray());
        Assert.Equal(new byte[] { 0, 1, 0, 0 }, buffer.ToArray()[..4]);

        buffer.Position = 0;
        Assert.Equal(data, await FrameCodec.ReadAsync(buffer));
        Assert.Equal("x"u8.ToArray(), await FrameCodec.ReadAsync(buffer));
        Assert.Null(await FrameCodec.ReadAsync(buffer));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65_537)]
    public async Task FramingRejectsInvalidLengths(int length)
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, length);
        using var buffer = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadAsync(buffer).AsTask());
    }

    [Fact]
    public async Task FramingRejectsTruncatedPayloadAndOversizedWrites()
    {
        using var truncated = new MemoryStream([0, 0, 0, 2, 42]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => FrameCodec.ReadAsync(truncated).AsTask());
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(
            () => FrameCodec.WriteAsync(output, new byte[FrameCodec.MaxFrameLength + 1]).AsTask());
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task FullHandshakeAndConcurrentWritesOverADuplexPipe()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string pipeName = $"ENCRYNX-test-{Guid.NewGuid():N}";
        await using var pipeA = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, inBufferSize: 4096, outBufferSize: 4096);
        await using var pipeB = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task wait = pipeA.WaitForConnectionAsync(timeout.Token);
        await pipeB.ConnectAsync(timeout.Token);
        await wait;

        using var identityA = DeviceIdentity.Create("Test laptop");
        using var identityB = DeviceIdentity.Create("Test phone");
        Task<SecureChannel> connectA = Handshake.RunAsync(pipeA, pipeA, identityA, cancellationToken: timeout.Token);
        Task<SecureChannel> connectB = Handshake.RunAsync(pipeB, pipeB, identityB, cancellationToken: timeout.Token);
        await Task.WhenAll(connectA, connectB);
        await using var a = await connectA;
        await using var b = await connectB;
        Assert.Equal(identityB.Id, a.Peer.Id);
        Assert.Equal(identityA.Id, b.Peer.Id);
        Assert.Equal(identityB.PublicKey.ToArray(), a.Peer.PublicKey);

        var sends = Enumerable.Range(0, 12)
            .Select(index => ChatPayloadCodec.Encode(new TextMessage(Guid.NewGuid(), $"Hello {index}",
                new DateTimeOffset(2026, 11, 30, 8, 0, 0, TimeSpan.Zero)))).ToArray();
        Task write = Task.WhenAll(sends.Select(message => a.SendAsync(message, timeout.Token).AsTask()));
        var received = new List<TextMessage>();
        foreach (byte[] _ in sends)
        {
            SecureReadResult? frame = await b.ReadAsync(timeout.Token);
            Assert.NotNull(frame);
            Assert.Null(frame.Rejection);
            received.Add(Assert.IsType<TextMessage>(ChatPayloadCodec.Decode(frame.Plaintext)));
        }
        await write;
        Assert.Equal(sends.Length, received.Select(message => message.Id).Distinct().Count());

        var receipt = new Receipt(received[0].Id, DeliveryState.Delivered);
        await b.SendAsync(ChatPayloadCodec.Encode(receipt), timeout.Token);
        SecureReadResult? reply = await a.ReadAsync(timeout.Token);
        Assert.NotNull(reply);
        Assert.Null(reply.Rejection);
        Assert.Equal(receipt, ChatPayloadCodec.Decode(reply.Plaintext));
    }

    [Fact]
    public async Task HandshakeRejectsInvalidHello()
    {
        using var identity = DeviceIdentity.Create("Test laptop");
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await FrameCodec.WriteAsync(input, """{"t":"HELLO","v":2}"""u8.ToArray());
        input.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => Handshake.RunAsync(input, output, identity));
    }
}
