using System.Security.Cryptography;
using System.Text;
using Piggyback.Proxy;

var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.GetSection("Piggyback").Get<ProxyOptions>() ?? new ProxyOptions();

// A new random token on every start, unless one is configured.
var token = builder.Configuration["Piggyback:Token"];
if (string.IsNullOrWhiteSpace(token))
    token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
var tokenBytes = Encoding.UTF8.GetBytes(token);

builder.Services.AddSingleton(options);
builder.Services.AddSingleton<RecordStore>();
builder.Services.AddHostedService<ProxyServer>();
builder.Services.AddSingleton<PageFetcher>();
builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.WriteIndented = true);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.ListenLocalhost(options.ApiPort);
    kestrel.ListenLocalhost(options.TestPort);
});

var app = builder.Build();

var api = app.MapGroup("/api").RequireHost($"*:{options.ApiPort}");
api.AddEndpointFilter(async (context, next) =>
{
    var supplied = Encoding.UTF8.GetBytes(context.HttpContext.Request.Headers["X-Piggyback-Token"].ToString());
    return CryptographicOperations.FixedTimeEquals(supplied, tokenBytes)
        ? await next(context)
        : Results.Json(new ErrorResponse("unauthorized", "Missing or wrong token."), statusCode: 401);
});

api.MapGet("/health", (RecordStore store) => new HealthResponse("ok", options.ProxyPort, store.Count));
api.MapGet("/records", ([AsParameters] RecordQuery query, RecordStore store) => store.Query(query));
api.MapDelete("/records", (RecordStore store) => { store.Clear(); return Results.NoContent(); });

// Fetches a page without any login or browser cookies, over HTTP or HTTPS.
api.MapPost("/fetch", async (FetchRequest input, PageFetcher fetcher, CancellationToken ct) =>
{
    if (!Uri.TryCreate(input.Url, UriKind.Absolute, out var uri)
        || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        || (uri.IsLoopback && uri.Port == options.ApiPort))
        return Results.BadRequest(new ErrorResponse("invalid_url", "Give a full http or https URL."));

    return Results.Ok(await fetcher.FetchAsync(uri, input, ct));
});

// Offline test target, so no internet or other project is needed.
var test = app.MapGroup("/test").RequireHost($"*:{options.TestPort}");
test.MapMethods("/echo", ["GET", "POST", "PUT"], async (HttpRequest request) =>
{
    using var reader = new StreamReader(request.Body);
    return Results.Json(new
    {
        method = request.Method,
        query = request.QueryString.Value,
        body = await reader.ReadToEndAsync(),
        tabHeaderReceived = request.Headers.ContainsKey("X-Piggyback-Tab")
    });
});

// Plain HTML form for testing document and POST capture.
test.MapGet("/page", () => Results.Content("""
    <!DOCTYPE html><title>Piggyback test</title>
    <form method="post" action="/test/echo">
      <input name="user" value="alice"> <input name="password" type="password" value="test-only">
      <button>Send</button>
    </form>
    """, "text/html"));

Console.WriteLine($"API token: {token}");
app.Run();
