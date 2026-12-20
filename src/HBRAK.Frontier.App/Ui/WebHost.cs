using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HBRAK.Frontier.App.Ui;

/// <summary>
/// Spec 25, web host. Kestrel inside the app, bound to 127.0.0.1 only. A random key per start gives a cookie; every call needs the cookie, a Host of our own address,
/// and for POST and DELETE the header X-Frontier and a same-origin Origin. Otherwise 403 and nothing happens. The page is the embedded wwwroot.
/// </summary>
internal sealed class WebHost : IAsyncDisposable
{
    public const int DefaultPort = 5317;
    private static readonly TimeSpan MinGap = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(15);
    private const string Csp = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    private readonly ISession _session;
    private readonly WebApplication _app;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(24);
    private readonly ConcurrentDictionary<string, bool> _cookies = new();
    private readonly Dictionary<string, (string Type, byte[] Bytes)> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hosts;

    public int Port { get; }
    public string KeyText { get; }
    public string Url => $"http://127.0.0.1:{Port.ToString(CultureInfo.InvariantCulture)}/?k={KeyText}";

    private WebHost(ISession session, WebApplication app, int port)
    {
        _session = session;
        _app = app;
        Port = port;
        KeyText = Convert.ToHexString(_key).ToLowerInvariant();
        _hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $"127.0.0.1:{port}", $"localhost:{port}" };
    }

    /// <summary>Starts on <paramref name="firstPort"/> or the next free one.</summary>
    public static async Task<WebHost> StartAsync(ISession session, int firstPort, CancellationToken ct)
    {
        Exception? last = null;
        for (int port = firstPort; port < firstPort + 50 && port <= 65535; port++)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o =>
            {
                o.AddServerHeader = false;
                o.Limits.MaxRequestBodySize = 16 * 1024;
                o.Listen(IPAddress.Loopback, port);   // 127.0.0.1 only, never ::1, never a LAN address
            });
            var app = builder.Build();
            var host = new WebHost(session, app, port);
            host.Map(app);
            try
            {
                await app.StartAsync(ct).ConfigureAwait(false);
                return host;
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or InvalidOperationException || e.InnerException is System.Net.Sockets.SocketException)
            {
                last = e;
                try { await app.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
        }
        throw new IOException("No free port was found for the page.", last);
    }

    public async ValueTask DisposeAsync()
    {
        try { using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)); await _app.StopAsync(cts.Token).ConfigureAwait(false); } catch (Exception) { }
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ pipeline

    private static async Task Deny(HttpContext c, string why = "Forbidden")
    {
        c.Response.StatusCode = 403;
        c.Response.ContentType = "text/plain; charset=utf-8";
        await c.Response.WriteAsync(why).ConfigureAwait(false);
    }

    private bool HasCookie(HttpContext c) => c.Request.Cookies.TryGetValue("frontier", out var v) && v is { Length: > 0 } && _cookies.ContainsKey(v);

    private bool KeyOk(string? k)
    {
        if (string.IsNullOrEmpty(k) || k.Length != KeyText.Length) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(k), Encoding.ASCII.GetBytes(KeyText));
    }

    private void Map(WebApplication app)
    {
        app.Use(async (c, next) =>
        {
            var h = c.Response.Headers;
            h["Content-Security-Policy"] = Csp;
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            h["Cache-Control"] = "no-store";
            h["Cross-Origin-Resource-Policy"] = "same-origin";
            if (!_hosts.Contains(c.Request.Host.Value ?? "")) { await Deny(c, "Wrong host").ConfigureAwait(false); return; }
            string path = c.Request.Path.Value ?? "/";
            if (path == "/" && c.Request.Method == "GET" && c.Request.Query.TryGetValue("k", out var k))
            {
                if (!KeyOk(k.ToString())) { await Deny(c, "Wrong key").ConfigureAwait(false); return; }
                string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
                _cookies[token] = true;
                c.Response.Cookies.Append("frontier", token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true });
                c.Response.StatusCode = 302;
                c.Response.Headers.Location = "/";
                return;
            }
            if (!HasCookie(c)) { await Deny(c, "Open the link that the app printed.").ConfigureAwait(false); return; }
            if (c.Request.Method is "POST" or "DELETE" or "PUT" or "PATCH")
            {
                string origin = c.Request.Headers.Origin.ToString();
                if (c.Request.Headers["X-Frontier"] != "1" || !string.Equals(origin, "http://" + c.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
                { await Deny(c, "Not from this page").ConfigureAwait(false); return; }
            }
            await next().ConfigureAwait(false);
        });

        foreach (var (route, file, type) in new[] { ("/", "index.html", "text/html; charset=utf-8"), ("/index.html", "index.html", "text/html; charset=utf-8"), ("/app.css", "app.css", "text/css; charset=utf-8"), ("/app.js", "app.js", "text/javascript; charset=utf-8") })
            app.MapGet(route, async c =>
            {
                var bytes = Resource(file, type);
                c.Response.ContentType = type;
                await c.Response.Body.WriteAsync(bytes).ConfigureAwait(false);
            });

        app.MapGet("/api/events", Events);
        app.MapGet("/api/items", c => Json(c, ApiResult.Ok(_session.Items(c.Request.Query["q"].ToString()))));
        app.MapGet("/api/places", c => Json(c, ApiResult.Ok(_session.Places())));
        app.MapPost("/api/auto", async c => { var b = await Body(c); if (b is null || !b.Value.TryGetProperty("on", out var on) || on.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { await Json(c, ApiResult.Bad("Say whether auto mode should be on.")); return; } await Json(c, await _session.AutoAsync(on.GetBoolean())); });
        app.MapPost("/api/queue", async c => { var b = await Body(c); if (b is null) { await Json(c, ApiResult.Bad("That job could not be read.")); return; } await Json(c, await _session.AddJobAsync(b.Value)); });
        app.MapPost("/api/queue/run", async c => await Json(c, await _session.RunQueueAsync()));
        app.MapDelete("/api/queue/{id}", async (HttpContext c, string id) => await Json(c, await _session.RemoveAsync(id)));
        app.MapPost("/api/queue/{id}/move", async (HttpContext c, string id) =>
        {
            var b = await Body(c);
            if (b is null || !b.Value.TryGetProperty("to", out var to) || !to.TryGetInt32(out int i)) { await Json(c, ApiResult.Bad("Say where the job should go.")); return; }
            await Json(c, await _session.MoveAsync(id, i));
        });
        app.MapPost("/api/queue/{id}/retry", async (HttpContext c, string id) => await Json(c, await _session.RetryAsync(id)));
        app.MapPost("/api/skip", async c => await Json(c, await _session.SkipAsync()));
        app.MapPost("/api/stop", async c => await Json(c, await _session.StopAsync()));
        app.MapGet("/api/bases", c => Json(c, ApiResult.Ok(_session.Bases())));
        app.MapPost("/api/home/{number:int}", async (HttpContext c, int number) => await Json(c, await _session.SetHomeAsync(number)));
        app.MapPost("/api/flee", async c => await Json(c, await _session.FleeAsync()));
        app.MapPost("/api/park", async c => await Json(c, await _session.ParkAsync()));
        app.MapPost("/api/takeover", async c => await Json(c, await _session.TakeOverAsync()));
        app.MapPost("/api/resume", async c => await Json(c, await _session.ResumeAsync()));
        app.MapPost("/api/answer", async c =>
        {
            var b = await Body(c);
            if (b is null || !b.Value.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || !b.Value.TryGetProperty("index", out var ix) || !ix.TryGetInt32(out int i)) { await Json(c, ApiResult.Bad("That answer could not be read.")); return; }
            await Json(c, await _session.AnswerAsync(id.GetString()!, i));
        });
        app.MapPost("/api/connect", async c =>
        {
            var b = await Body(c);
            string? a = b is { } e && e.TryGetProperty("action", out var ac) && ac.ValueKind == JsonValueKind.String ? ac.GetString() : null;
            await Json(c, a is null ? ApiResult.Bad("Say what to do.") : await _session.ConnectAsync(a));
        });
    }

    private byte[] Resource(string file, string type)
    {
        lock (_files)
        {
            if (_files.TryGetValue(file, out var f)) return f.Bytes;
            using var s = typeof(WebHost).Assembly.GetManifestResourceStream("wwwroot/" + file) ?? throw new FileNotFoundException("The page file " + file + " is missing in the app.");
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            _files[file] = (type, ms.ToArray());
            return _files[file].Bytes;
        }
    }

    private static async Task<JsonElement?> Body(HttpContext c)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(c.Request.Body).ConfigureAwait(false);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (Exception e) when (e is JsonException or Microsoft.AspNetCore.Http.BadHttpRequestException or IOException) { return null; }
    }

    private static async Task Json(HttpContext c, ApiResult r)
    {
        c.Response.StatusCode = r.Status;
        c.Response.ContentType = "application/json; charset=utf-8";
        await c.Response.WriteAsync((r.Body ?? new JsonObject()).ToJsonString()).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ server-sent events

    private async Task Events(HttpContext c)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, c.RequestServices.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping);
        var ct = linked.Token;
        c.Response.ContentType = "text/event-stream";
        c.Response.Headers.CacheControl = "no-cache";
        c.Response.Headers["X-Accel-Buffering"] = "no";
        var signal = new SemaphoreSlim(0, 1);
        void Poke() { try { if (signal.CurrentCount == 0) signal.Release(); } catch (SemaphoreFullException) { } }
        _session.Changed += Poke;
        try
        {
            var last = TimeProvider.System.GetTimestamp();
            bool first = true;
            while (!ct.IsCancellationRequested)
            {
                if (!first)
                {
                    bool changed = await signal.WaitAsync(Heartbeat, ct).ConfigureAwait(false);
                    if (changed)
                    {
                        var gap = MinGap - TimeProvider.System.GetElapsedTime(last);   // at most 2 a second
                        if (gap > TimeSpan.Zero) await Task.Delay(gap, ct).ConfigureAwait(false);
                        while (signal.CurrentCount > 0) await signal.WaitAsync(0, ct).ConfigureAwait(false);
                    }
                }
                first = false;
                last = TimeProvider.System.GetTimestamp();
                await c.Response.WriteAsync("data: " + _session.State().ToJsonString() + "\n\n", ct).ConfigureAwait(false);
                await c.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally { _session.Changed -= Poke; }
    }
}
