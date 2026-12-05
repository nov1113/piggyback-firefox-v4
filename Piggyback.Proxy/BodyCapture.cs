using System.IO.Compression;
using System.Text;

namespace Piggyback.Proxy;

/// <summary>Collects up to a fixed number of bytes while counting all of them.</summary>
public sealed class BodyCapture(int limit)
{
    private readonly MemoryStream _buffer = new();
    private long _size;

    public void Append(ReadOnlySpan<byte> data)
    {
        _size += data.Length;
        var room = limit - (int)_buffer.Length;
        if (room > 0) _buffer.Write(data[..Math.Min(room, data.Length)]);
    }

    public CapturedBody? Build(string? contentEncoding, string? contentType)
    {
        if (_size == 0) return null;

        var bytes = _buffer.ToArray();
        var truncated = _size > bytes.Length;
        var encoding = contentEncoding?.Trim().ToLowerInvariant();

        // A truncated compressed body cannot be decoded reliably, so it stays as base64.
        if (!string.IsNullOrEmpty(encoding) && encoding != "identity")
        {
            if (truncated || !TryDecompress(bytes, encoding, out var plain, out var cut))
                return new CapturedBody("base64", Convert.ToBase64String(bytes), _size, truncated);

            bytes = plain;
            truncated = cut;
        }

        return TryUtf8(bytes, truncated, out var text)
            ? new CapturedBody("utf8", text, _size, truncated)
              {
                  Parsed = truncated ? null : BodyParser.Parse(text, contentType)
              }
            : new CapturedBody("base64", Convert.ToBase64String(bytes), _size, truncated);
    }

    private bool TryDecompress(byte[] input, string encoding, out byte[] output, out bool cut)
    {
        output = [];
        cut = false;
        try
        {
            using var source = new MemoryStream(input);
            using Stream? decoder = encoding switch
            {
                "gzip" => new GZipStream(source, CompressionMode.Decompress),
                "deflate" => new ZLibStream(source, CompressionMode.Decompress),
                "br" => new BrotliStream(source, CompressionMode.Decompress),
                _ => null
            };
            if (decoder is null) return false;

            using var result = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = decoder.Read(chunk, 0, chunk.Length)) > 0)
            {
                var room = limit - (int)result.Length;
                result.Write(chunk, 0, Math.Min(room, read));
                if (read > room) { cut = true; break; }
            }
            output = result.ToArray();
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    private static bool TryUtf8(byte[] bytes, bool truncated, out string text)
    {
        text = "";
        if (Array.IndexOf(bytes, (byte)0) >= 0) return false;

        var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
        // A cut may split a multi-byte character, so allow dropping up to 3 bytes.
        var maxDrop = truncated ? Math.Min(3, bytes.Length) : 0;
        for (var drop = 0; drop <= maxDrop; drop++)
        {
            try
            {
                text = strict.GetString(bytes, 0, bytes.Length - drop);
                return true;
            }
            catch (DecoderFallbackException) { }
        }
        return false;
    }
}
