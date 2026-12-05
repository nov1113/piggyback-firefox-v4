using System.Diagnostics;
using System.Net;
using System.Text;

namespace Piggyback.Proxy;

public sealed class PageFetcher(ProxyOptions options, RecordStore store) : IDisposable
{
    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<TrafficRecord> FetchAsync(Uri uri, FetchRequest input, CancellationToken ct)
    {
        var record = new TrafficRecord { Method = (input.Method ?? "GET").ToUpperInvariant(), Url = uri.AbsoluteUri };
        var capture = new BodyCapture(options.MaxCaptureBytes);
        var timer = Stopwatch.StartNew();

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(record.Method), uri);
            if (input.Body is not null)
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(input.Body));

            request.Headers.TryAddWithoutValidation("User-Agent", "Piggyback/0.1");
            foreach (var (name, value) in input.Headers ?? [])
            {
                if (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) request.Headers.Remove(name);
                if (!request.Headers.TryAddWithoutValidation(name, value))
                    request.Content?.Headers.TryAddWithoutValidation(name, value);
                record.RequestHeaders.Add(new HeaderEntry(name, value));
            }

            if (input.Body is not null)
            {
                var sent = new BodyCapture(options.MaxCaptureBytes);
                sent.Append(Encoding.UTF8.GetBytes(input.Body));
                record.RequestBody = sent.Build(null, request.Content?.Headers.ContentType?.MediaType);
            }

            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, wait.Token);
            record.TimeToHeadersMs = timer.Elapsed.TotalMilliseconds;
            record.Status = (int)response.StatusCode;
            record.Url = response.RequestMessage?.RequestUri?.AbsoluteUri ?? record.Url; // after redirects
            foreach (var header in response.Headers.Concat(response.Content.Headers))
                foreach (var value in header.Value)
                    record.ResponseHeaders.Add(new HeaderEntry(header.Key, value));

            await using var stream = await response.Content.ReadAsStreamAsync(wait.Token);
            var buffer = new byte[16 * 1024];
            long total = 0;
            int read;
            while (total <= options.MaxCaptureBytes && (read = await stream.ReadAsync(buffer, wait.Token)) > 0)
            {
                capture.Append(buffer.AsSpan(0, read));
                total += read;
            }
            record.Complete = total <= options.MaxCaptureBytes;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException
                                      or FormatException or InvalidOperationException)
        {
            record.Error = $"{e.GetType().Name}: {e.Message}";
        }

        var contentType = record.ResponseHeaders
            .FirstOrDefault(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))?.Value;
        record.ResponseBody = capture.Build(null, contentType);
        record.DurationMs = timer.Elapsed.TotalMilliseconds;
        store.Add(record);
        return record;
    }

    public void Dispose() => _client.Dispose();
}
