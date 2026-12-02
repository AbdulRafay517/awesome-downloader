using System.Buffers.Binary;
using AwesomeDownloader.Core.Backend;
using Google.Protobuf;
using VideoStreaming;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class UmpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static byte[] VarInt(long value)
    {
        var v = (uint)value;
        if (v < 0x80) return [(byte)v];
        if (v < 1 << 14) return [(byte)(0x80 | (v & 0x3f)), (byte)(v >> 6)];
        if (v < 1 << 21) return [(byte)(0xC0 | (v & 0x1f)), (byte)(v >> 5), (byte)(v >> 13)];
        if (v < 1 << 28) return [(byte)(0xE0 | (v & 0x0f)), (byte)(v >> 4), (byte)(v >> 12), (byte)(v >> 20)];
        var five = new byte[5];
        five[0] = 0xF0;
        BinaryPrimitives.WriteUInt32LittleEndian(five.AsSpan(1), v);
        return five;
    }

    internal static byte[] Part(int type, ReadOnlySpan<byte> payload) => [.. VarInt(type), .. VarInt(payload.Length), .. payload];

    private static async Task<List<(int Type, byte[] Payload)>> ReadAll(Stream stream)
    {
        var parts = new List<(int, byte[])>();
        await foreach (var part in Ump.ReadPartsAsync(stream, Ct)) parts.Add(part);
        return parts;
    }

    private static byte[] EveryWidth() =>
    [
        0x05, 1, 1,
        0x81, 0x02, 1, 2,
        0xC3, 0x01, 0x01, 1, 3,
        0xE1, 0x00, 0x00, 0x01, 1, 4,
        0xF0, 0x04, 0x03, 0x02, 0x01, 1, 5,
    ];

    private static void AssertEveryWidth(List<(int Type, byte[] Payload)> parts)
    {
        Assert.Equal([5, 129, 8227, 1048577, 16909060], parts.Select(p => p.Type));
        Assert.Equal([[1], [2], [3], [4], [5]], parts.Select(p => p.Payload));
    }

    [Fact]
    public async Task VarIntsDecodeEveryWidth() => AssertEveryWidth(await ReadAll(new MemoryStream(EveryWidth())));

    [Fact]
    public async Task PartsSplitAcrossReads() => AssertEveryWidth(await ReadAll(new OneByteStream(EveryWidth())));

    [Fact]
    public void EncoderMatchesReferenceWidths()
    {
        Assert.Equal([0x7f], VarInt(127));
        Assert.Equal([0x81, 0x02], VarInt(129));
        Assert.Equal([0xC0, 0x00, 0x02], VarInt(1 << 14));
        Assert.Equal([0xE0, 0x00, 0x00, 0x02], VarInt(1 << 21));
        Assert.Equal([0xF0, 0x00, 0x00, 0x00, 0x10], VarInt(1 << 28));
    }

    [Fact]
    public async Task TruncatedPartThrows()
    {
        var part = Part(21, [1, 2, 3]);
        Assert.Equal("The YouTube stream ended mid-part.",
            (await Assert.ThrowsAsync<IOException>(() => ReadAll(new MemoryStream(part[..^1])))).Message);
        Assert.Equal("The YouTube stream ended mid-part.",
            (await Assert.ThrowsAsync<IOException>(() => ReadAll(new MemoryStream([0xC3, 0x01])))).Message);
        Assert.Empty(await ReadAll(new MemoryStream()));
    }

    [Fact]
    public async Task OversizedPartIsRejected()
    {
        byte[] header = [.. VarInt(21), .. VarInt(Ump.MaxPartBytes + 1)];
        Assert.Equal("Invalid YouTube stream part.",
            (await Assert.ThrowsAsync<InvalidDataException>(() => ReadAll(new MemoryStream(header)))).Message);
    }

    [Fact]
    public void ProtosRoundTrip()
    {
        var bytes = new VideoPlaybackAbrRequest { StreamerContext = new() { PoToken = ByteString.CopyFrom(7, 8, 9) } }.ToByteArray();
        Assert.Equal([7, 8, 9], VideoPlaybackAbrRequest.Parser.ParseFrom(bytes).StreamerContext.PoToken.ToByteArray());
    }

    private sealed class OneByteStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(1, count), cancellationToken);
    }
}
