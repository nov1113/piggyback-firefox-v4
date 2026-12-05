using System.Text;

namespace Piggyback.Proxy;

/// <summary>Reads HTTP/1.1 lines and bodies from a socket stream.</summary>
public sealed class WireReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;

    public async ValueTask<int> ReadAsync(Memory<byte> target, CancellationToken ct)
    {
        if (_start == _end)
        {
            _start = 0;
            _end = await stream.ReadAsync(_buffer, ct);
            if (_end == 0) return 0;
        }
        var count = Math.Min(target.Length, _end - _start);
        _buffer.AsMemory(_start, count).CopyTo(target);
        _start += count;
        return count;
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (await ReadAsync(one, ct) == 1)
        {
            if (one[0] == '\n')
            {
                if (line.Count > 0 && line[^1] == '\r') line.RemoveAt(line.Count - 1);
                return Encoding.Latin1.GetString(line.ToArray());
            }
            line.Add(one[0]);
            if (line.Count > 64 * 1024) throw new InvalidDataException("Header line too long.");
        }
        return null;
    }

    public async Task<byte[]> ReadFixedBodyAsync(long length, int max, CancellationToken ct)
    {
        if (length < 0 || length > max) throw new InvalidDataException("Request body too large or invalid.");

        var body = new byte[length];
        var offset = 0;
        while (offset < body.Length)
        {
            var read = await ReadAsync(body.AsMemory(offset), ct);
            if (read == 0) throw new EndOfStreamException("Client closed during request body.");
            offset += read;
        }
        return body;
    }

    public async Task<byte[]> ReadChunkedBodyAsync(int max, CancellationToken ct)
    {
        using var body = new MemoryStream();
        while (true)
        {
            var sizeLine = await ReadLineAsync(ct) ?? throw new EndOfStreamException();
            var size = Convert.ToInt64(sizeLine.Split(';')[0].Trim(), 16);
            if (size == 0) break;

            var chunk = await ReadFixedBodyAsync(size, max - (int)body.Length, ct);
            body.Write(chunk);
            await ReadLineAsync(ct); // CRLF after the chunk
        }
        // Skip trailers up to the blank line.
        while (!string.IsNullOrEmpty(await ReadLineAsync(ct))) { }
        return body.ToArray();
    }
}
