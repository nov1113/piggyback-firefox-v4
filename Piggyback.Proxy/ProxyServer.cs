using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Piggyback.Proxy;

/// <summary>HTTP forward proxy on loopback. One request per client connection.</summary>
public sealed class ProxyServer(ProxyOptions options, RecordStore store, ILogger<ProxyServer> logger)
    : BackgroundService
{
    private const string TabHeader = "X-Piggyback-Tab";

    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Proxy-Connection", "Keep-Alive", "Proxy-Authorization", "Proxy-Authenticate",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Expect"
    };

    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        ActivityHeadersPropagator = null,
        RequestHeaderEncodingSelector = (_, _) => Encoding.Latin1,
        ResponseHeaderEncodingSelector = (_, _) => Encoding.Latin1
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, options.ProxyPort);
        listener.Start();
        logger.LogInformation("Proxy listening on 127.0.0.1:{Port}", options.ProxyPort);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var socket = await listener.AcceptTcpClientAsync(stoppingToken);
                _ = HandleAsync(socket, stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task HandleAsync(TcpClient socket, CancellationToken ct)
    {
        using var _ = socket;
        try
        {
            var stream = socket.GetStream();
            var reader = new WireReader(stream);

            using var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headTimeout.CancelAfter(TimeSpan.FromSeconds(30));

            var requestLine = await reader.ReadLineAsync(headTimeout.Token);
            if (requestLine is null) return;
            var parts = requestLine.Split(' ');
            if (parts.Length != 3) return;

            var headers = new List<HeaderEntry>();
            string? line;
            while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(headTimeout.Token)))
            {
                var colon = line.IndexOf(':');
                if (colon > 0) headers.Add(new HeaderEntry(line[..colon], line[(colon + 1)..].Trim()));
                if (headers.Count > 200) return;
            }

            if (parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                await TunnelAsync(parts[1], reader, stream, ct);
            else
                await ForwardAsync(parts[0], parts[1], headers, reader, stream, ct);
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Connection ended with an error");
        }
    }

    private async Task ForwardAsync(string method, string target, List<HeaderEntry> headers,
        WireReader reader, NetworkStream client, CancellationToken ct)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp
            || (uri.IsLoopback && uri.Port == options.ProxyPort))
        {
            await WriteErrorAsync(client, 400, "Bad Request", ct);
            return;
        }

        var record = new TrafficRecord
        {
            Method = method,
            Url = uri.AbsoluteUri,
            TabId = Find(headers, TabHeader)
        };
        headers.RemoveAll(h => h.Name.Equals(TabHeader, StringComparison.OrdinalIgnoreCase));
        record.RequestHeaders = headers;

        var timer = Stopwatch.StartNew();
        var capture = new BodyCapture(options.MaxCaptureBytes);
        string? responseEncoding = null;
        var headersSent = false;
        try
        {
            var body = await ReadRequestBodyAsync(headers, reader, client, ct);
            var requestCapture = new BodyCapture(options.MaxCaptureBytes);
            requestCapture.Append(body);
            record.RequestBody = requestCapture.Build(Find(headers, "Content-Encoding"), Find(headers, "Content-Type"));

            using var request = BuildRequest(method, uri, headers, body);

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(100));
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, wait.Token);

            record.TimeToHeadersMs = timer.Elapsed.TotalMilliseconds;
            record.Status = (int)response.StatusCode;
            foreach (var header in response.Headers.NonValidated)
                foreach (var value in header.Value)
                    record.ResponseHeaders.Add(new HeaderEntry(header.Key, value));
            foreach (var header in response.Content.Headers.NonValidated)
                foreach (var value in header.Value)
                    record.ResponseHeaders.Add(new HeaderEntry(header.Key, value));
            responseEncoding = Find(record.ResponseHeaders, "Content-Encoding");

            var status = (int)response.StatusCode;
            var isHead = method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
            var hasBody = !isHead && status >= 200 && status != 204 && status != 304;
            var length = response.Content.Headers.ContentLength;
            var chunked = hasBody && length is null;

            var head = new StringBuilder($"HTTP/1.1 {status} {response.ReasonPhrase}\r\n");
            foreach (var header in record.ResponseHeaders)
            {
                if (HopByHop.Contains(header.Name)) continue;
                if (!isHead && header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                head.Append($"{header.Name}: {header.Value}\r\n");
            }
            if (hasBody && length is not null) head.Append($"Content-Length: {length}\r\n");
            if (chunked) head.Append("Transfer-Encoding: chunked\r\n");
            head.Append("Connection: close\r\n\r\n");

            await client.WriteAsync(Encoding.Latin1.GetBytes(head.ToString()), ct);
            headersSent = true;

            if (hasBody)
            {
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[16 * 1024];
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    capture.Append(buffer.AsSpan(0, read));
                    if (chunked) await client.WriteAsync(Encoding.ASCII.GetBytes($"{read:X}\r\n"), ct);
                    await client.WriteAsync(buffer.AsMemory(0, read), ct);
                    if (chunked) await client.WriteAsync("\r\n"u8.ToArray(), ct);
                }
                if (chunked) await client.WriteAsync("0\r\n\r\n"u8.ToArray(), ct);
            }
            record.Complete = true;
        }
        catch (Exception e)
        {
            record.Error = $"{e.GetType().Name}: {e.Message}";
            if (!headersSent && !ct.IsCancellationRequested)
                await WriteErrorAsync(client, 502, "Bad Gateway", ct);
        }
        finally
        {
            record.ResponseBody = capture.Build(responseEncoding, Find(record.ResponseHeaders, "Content-Type"));
            record.DurationMs = timer.Elapsed.TotalMilliseconds;
            // Never record calls to our own API, because they carry the token.
            if (!(uri.IsLoopback && uri.Port == options.ApiPort))
            {
                store.Add(record);
                logger.LogInformation("{Method} {Url} -> {Status}", method, uri.GetLeftPart(UriPartial.Path), record.Status);
            }
        }
    }

    private async Task<byte[]> ReadRequestBodyAsync(List<HeaderEntry> headers, WireReader reader,
        NetworkStream client, CancellationToken ct)
    {
        if (Find(headers, "Expect")?.Contains("100-continue", StringComparison.OrdinalIgnoreCase) == true)
            await client.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct);

        if (Find(headers, "Transfer-Encoding")?.Contains("chunked", StringComparison.OrdinalIgnoreCase) == true)
            return await reader.ReadChunkedBodyAsync(options.MaxForwardBytes, ct);

        return long.TryParse(Find(headers, "Content-Length"), out var length)
            ? await reader.ReadFixedBodyAsync(length, options.MaxForwardBytes, ct)
            : [];
    }

    private static HttpRequestMessage BuildRequest(string method, Uri uri, List<HeaderEntry> headers, byte[] body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), uri);
        if (body.Length > 0 || method is "POST" or "PUT" or "PATCH")
            request.Content = new ByteArrayContent(body);

        // Headers named in "Connection" are also hop-by-hop.
        var listed = (Find(headers, "Connection") ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, value) in headers)
        {
            if (HopByHop.Contains(name) || listed.Contains(name)) continue;
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;

            // Only ask for encodings that .NET can decode.
            if (name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation(name, "gzip, deflate, br");
                continue;
            }
            if (!request.Headers.TryAddWithoutValidation(name, value))
                request.Content?.Headers.TryAddWithoutValidation(name, value);
        }
        return request;
    }

    /// <summary>Step 1a: HTTPS and WebSockets pass through unread.</summary>
    private async Task TunnelAsync(string authority, WireReader reader, NetworkStream client, CancellationToken ct)
    {
        if (!Uri.TryCreate($"http://{authority}", UriKind.Absolute, out var uri)
            || (uri.IsLoopback && uri.Port == options.ProxyPort))
        {
            await WriteErrorAsync(client, 400, "Bad Request", ct);
            return;
        }

        using var server = new TcpClient();
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(15));
            await server.ConnectAsync(uri.DnsSafeHost, uri.Port, wait.Token);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            await WriteErrorAsync(client, 502, "Bad Gateway", ct);
            return;
        }

        await client.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct);
        var remote = server.GetStream();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var upload = Task.Run(async () =>
        {
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await reader.ReadAsync(buffer, stop.Token)) > 0)
                await remote.WriteAsync(buffer.AsMemory(0, read), stop.Token);
        }, stop.Token);
        var download = remote.CopyToAsync(client, stop.Token);

        await Task.WhenAny(upload, download);
        stop.Cancel();
        try { await Task.WhenAll(upload, download); }
        catch (Exception e) when (e is OperationCanceledException or IOException) { }
    }

    private static string? Find(IEnumerable<HeaderEntry> headers, string name) =>
        headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static async Task WriteErrorAsync(NetworkStream client, int status, string reason, CancellationToken ct)
    {
        var text = $"HTTP/1.1 {status} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await client.WriteAsync(Encoding.ASCII.GetBytes(text), ct);
    }

    public override void Dispose()
    {
        _client.Dispose();
        base.Dispose();
    }
}
