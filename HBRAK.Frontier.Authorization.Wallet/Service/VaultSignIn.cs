using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Sui.Cryptography;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace HBRAK.Frontier.CLI;

public class VaultSignIn
{
    public sealed record Result(string Address, string PublicKey, string Signature, string Nonce, string Network);

    public async Task<Result?> RunAsync(string expectedNetwork = "mainnet", CancellationToken ct = default)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var root = AppContext.BaseDirectory;
        var htmlPath = Path.Combine(root, "WebPage\\login.html");
        var cssPath = Path.Combine(root, "WebPage\\login.css");

        if (!File.Exists(htmlPath)) throw new FileNotFoundException("login.html not found", htmlPath);
        if (!File.Exists(cssPath)) throw new FileNotFoundException("login.css not found", cssPath);

        var htmlTemplate = await File.ReadAllTextAsync(htmlPath, ct);
        var cssContent = await File.ReadAllTextAsync(cssPath, ct);

        var tcs = new TaskCompletionSource<Result?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var port = GetFreeTcpPort();

        var app = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = root
        })
        .WithKestrelOnLoopback(port)
        .Build();

        app.MapGet("/", async ctx =>
        {
            var html = htmlTemplate
                .Replace("__NETWORK__", expectedNetwork)
                .Replace("__NONCE__", nonce);

            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.WriteAsync(html);
        });

        app.MapGet("/login.css", async ctx =>
        {
            ctx.Response.ContentType = "text/css; charset=utf-8";
            await ctx.Response.WriteAsync(cssContent);
        });

        app.MapPost("/callback", async ctx =>
        {
            var payload = await JsonSerializer.DeserializeAsync<WalletCallback>(
                ctx.Request.Body,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
                ct);

            if (payload is not null &&
                !string.IsNullOrWhiteSpace(payload.Address) &&
                !string.IsNullOrWhiteSpace(payload.Signature) &&
                !string.IsNullOrWhiteSpace(payload.Bytes) &&
                string.Equals(payload.Network, expectedNetwork, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(payload.Nonce, nonce, StringComparison.Ordinal))
            {
                try
                {
                    var messageBytes = Convert.FromBase64String(payload.Bytes);
                    var sigBytes = Convert.FromBase64String(payload.Signature);

                    // Parse public key from serialized signature (flag | sig | pubkey)
                    var pubKey = PublicKey.FromSerializedSignature(payload.Signature);
                    var derivedAddress = pubKey.ToSuiAddress();

                    if (string.Equals(derivedAddress, payload.Address, StringComparison.OrdinalIgnoreCase) &&
                        pubKey.VerifyPersonalMessage(messageBytes, payload.Signature))
                    {
                        var pubKeyBase64 = Convert.ToBase64String(pubKey.ToRawBytes());
                        await ctx.Response.WriteAsync("OK. You may close this tab.");
                        tcs.TrySetResult(new Result(payload.Address, pubKeyBase64, payload.Signature, nonce, payload.Network));
                        return;
                    }
                }
                catch { /* fall through */ }
            }

            ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsync("Invalid signature or payload.");
        });

        await app.StartAsync(ct);

        var prettyUrl = $"http://hbrak-frontier.localhost:{port}/";
        TryOpenBrowser(prettyUrl);

        using var _ = ct.Register(() => tcs.TrySetCanceled(ct));
        Result? result = null;
        try { result = await tcs.Task; }
        finally { await app.StopAsync(); await app.DisposeAsync(); }

        return result;
    }

    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static bool TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    private sealed class WalletCallback
    {
        public string Address { get; set; } = "";
        public string Signature { get; set; } = "";
        public string Bytes { get; set; } = "";
        public string Network { get; set; } = "";
        public string Nonce { get; set; } = "";
    }
}

file static class KestrelHelpers
{
    public static WebApplicationBuilder WithKestrelOnLoopback(this WebApplicationBuilder builder, int port)
    {
        builder.WebHost.UseKestrel()
                       .UseUrls($"http://127.0.0.1:{port}");
        return builder;
    }
}
