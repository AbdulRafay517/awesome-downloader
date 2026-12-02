using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace AwesomeDownloader.Core.Backend;

// Port of googlevideo's UmpReader: a UMP body is a sequence of (varint type, varint size, payload) parts.
internal static class Ump
{
    internal const int MaxPartBytes = 64 * 1024 * 1024;

    internal static async IAsyncEnumerable<(int Type, byte[] Payload)> ReadPartsAsync(Stream body, [EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        int start = 0, end = 0;
        var eof = false;
        while (true)
        {
            if (TryParseHeader(buffer.AsSpan(start, end - start), out var type, out var size, out var headerLength))
            {
                if (size > MaxPartBytes) throw new InvalidDataException("Invalid YouTube stream part.");
                var needed = headerLength + (int)size;
                if (end - start >= needed)
                {
                    var payload = buffer.AsSpan(start + headerLength, (int)size).ToArray();
                    start += needed;
                    yield return (type, payload);
                    continue;
                }
                if (needed > buffer.Length) Array.Resize(ref buffer, Math.Max(needed, buffer.Length * 2));
            }
            if (eof)
            {
                if (end > start) throw new IOException("The YouTube stream ended mid-part.");
                yield break;
            }
            if (start > 0)
            {
                buffer.AsSpan(start, end - start).CopyTo(buffer);
                end -= start;
                start = 0;
            }
            if (end == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
            var n = await body.ReadAsync(buffer.AsMemory(end), ct);
            if (n == 0) eof = true;
            end += n;
        }
    }

    private static bool TryParseHeader(ReadOnlySpan<byte> data, out int type, out long size, out int length)
    {
        type = 0;
        size = 0;
        length = 0;
        if (!TryReadVarInt(data, out var t, out var a) || !TryReadVarInt(data[a..], out size, out var b)) return false;
        type = (int)t;
        length = a + b;
        return true;
    }

    private static bool TryReadVarInt(ReadOnlySpan<byte> data, out long value, out int length)
    {
        value = 0;
        length = 0;
        if (data.IsEmpty) return false;
        var b1 = data[0];
        length = b1 < 0x80 ? 1 : b1 < 0xC0 ? 2 : b1 < 0xE0 ? 3 : b1 < 0xF0 ? 4 : 5;
        if (data.Length < length) return false;
        value = length switch
        {
            1 => b1,
            2 => (b1 & 0x3f) | data[1] << 6,
            3 => (b1 & 0x1f) | data[1] << 5 | data[2] << 13,
            4 => (b1 & 0x0f) | data[1] << 4 | data[2] << 12 | data[3] << 20,
            _ => BinaryPrimitives.ReadUInt32LittleEndian(data[1..5]),
        };
        return true;
    }
}
