using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace HBRAK.Frontier.Ghost.Transport;

public sealed class ProcessGhostTransport : IGhostTransport
{
    private const int EventBufferSize = 10_000;
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CatalogTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan[] Backoff = { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15) };
    private static readonly TimeSpan HealthyUptime = TimeSpan.FromSeconds(60);

    private readonly GhostTransportOptions _o;
    private readonly IProcessRunner _runner;
    private readonly TimeProvider _time;
    private readonly ILogger<ProcessGhostTransport> _log;
    private readonly SemaphoreSlim _all;
    private readonly SemaphoreSlim _normal;
    private readonly CancellationTokenSource _disposed = new();

    public ProcessGhostTransport(GhostTransportOptions o, IProcessRunner runner, TimeProvider time, ILogger<ProcessGhostTransport> log)
    {
        _o = o;
        _runner = runner;
        _time = time;
        _log = log;
        var slots = Math.Max(1, o.MaxConcurrentCalls);
        _all = new SemaphoreSlim(slots, slots);
        var normalSlots = Math.Max(1, slots - 1);   // one slot stays free for Safety calls
        _normal = new SemaphoreSlim(normalSlots, normalSlots);
    }

    public Task<GhostReply> CallAsync(GhostRequest request, CancellationToken ct)
    {
        var args = GhostCli.Call(_o, request.ControllerId);
        var stdin = GhostCli.CallStdin(request.Command, request.Arguments);
        return RunAsync(args, stdin, request.Timeout, request.Priority, requireJson: true, ct);
    }

    public Task<GhostReply> ControlAsync(ControlVerb verb, string controllerId, CancellationToken ct) =>
        RunAsync(GhostCli.Control(_o, verb, controllerId), null, ControlTimeout, CallPriority.Safety, requireJson: false, ct);

    public Task<GhostReply> CatalogAsync(CancellationToken ct) =>
        RunAsync(GhostCli.Catalog(_o), null, CatalogTimeout, CallPriority.Normal, requireJson: true, ct);

    private async Task<GhostReply> RunAsync(IReadOnlyList<string> args, string? stdin, TimeSpan timeout, CallPriority priority, bool requireJson, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposed.Token);
        var token = linked.Token;
        var normal = priority == CallPriority.Normal;
        if (normal) await _normal.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _all.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var start = _time.GetTimestamp();
                ProcessResult r;
                try
                {
                    r = await _runner.RunAsync(_o.ExePath, args, stdin, timeout, token).ConfigureAwait(false);
                }
                catch (Win32Exception ex)
                {
                    return Fail(GhostOutcome.BadRequest, "exe_not_found", ex.Message, start);
                }
                catch (FileNotFoundException ex)
                {
                    return Fail(GhostOutcome.BadRequest, "exe_not_found", ex.Message, start);
                }
                return Map(r, requireJson, _time.GetElapsedTime(start));
            }
            finally
            {
                _all.Release();
            }
        }
        finally
        {
            if (normal) _normal.Release();
        }
    }

    private GhostReply Fail(GhostOutcome outcome, string code, string message, long start) =>
        new(outcome, null, new GhostError(code, message, message), _time.GetElapsedTime(start));

    private static GhostReply Map(ProcessResult r, bool requireJson, TimeSpan elapsed)
    {
        var stdout = r.StdOut.Trim();
        var stderr = r.StdErr.Trim();
        if (r.TimedOut)
            return new GhostReply(GhostOutcome.Unknown, null, new GhostError("timeout", "The call timed out; the action may still have happened.", stderr), elapsed);

        if (r.ExitCode == 0)
        {
            if (TryParse(stdout, out var el)) return new GhostReply(GhostOutcome.Ok, el, null, elapsed);
            if (!requireJson && stdout.Length == 0) return new GhostReply(GhostOutcome.Ok, null, null, elapsed);
            return new GhostReply(GhostOutcome.Unknown, null, new GhostError("bad_output", "Exit code 0 but stdout is not valid JSON.", stdout), elapsed);
        }

        if (r.ExitCode == 1)
            return new GhostReply(GhostOutcome.GameRefused, null, ParseError(stdout, stderr), elapsed);

        var outcome = r.ExitCode switch
        {
            2 => GhostOutcome.BadRequest,
            3 => GhostOutcome.NoClient,
            4 => GhostOutcome.AmbiguousClient,
            5 => GhostOutcome.WaitTimeout,
            6 => GhostOutcome.ProtocolMismatch,
            _ => GhostOutcome.Unknown,
        };
        var raw = stderr.Length > 0 ? stderr : stdout;
        return new GhostReply(outcome, null, new GhostError(SnakeCase(outcome), stderr, raw), elapsed);
    }

    private static GhostError ParseError(string stdout, string stderr)
    {
        foreach (var text in new[] { stdout, stderr })
        {
            if (!TryParse(text, out var el) || el.ValueKind != JsonValueKind.Object) continue;
            string? code = null;
            if (el.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("code", out var dc) && dc.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(dc.GetString()))
                code = dc.GetString();
            if (code is null && el.TryGetProperty("code", out var c))
            {
                if (c.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(c.GetString())) code = c.GetString();
                else if (c.ValueKind == JsonValueKind.Number) code = c.GetRawText();
            }
            var message = el.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : text;
            // "game_error" is generic: the specific code, like no_ship, is data.detail.reason. Pairing codes stay as they are; their reason and wait go into the message.
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object)
            {
                var reason = detail.TryGetProperty("reason", out var rs) && rs.ValueKind == JsonValueKind.String ? rs.GetString() : null;
                if (!string.IsNullOrEmpty(reason))
                {
                    if (code is null or "game_error") code = reason;
                    else message += " (" + reason + ")";
                }
                if (detail.TryGetProperty("seconds_left", out var sl) && sl.ValueKind == JsonValueKind.Number) message += " (seconds_left=" + sl.GetRawText() + ")";
            }
            return new GhostError(code ?? "unparsed_error", message, text);
        }
        var fallback = stderr.Length > 0 ? stderr : stdout;
        return new GhostError("unparsed_error", fallback, fallback);
    }

    private static bool TryParse(string text, out JsonElement element)
    {
        element = default;
        if (text.Length == 0) return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            element = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string SnakeCase(GhostOutcome o)
    {
        var s = o.ToString();
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsUpper(s[i]) && i > 0) sb.Append('_');
            sb.Append(char.ToLowerInvariant(s[i]));
        }
        return sb.ToString();
    }

    // ---- events ----

    public async IAsyncEnumerable<GhostEvent> EventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new EventBuffer(EventBufferSize, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposed.Token);
        var pump = Task.Run(() => PumpAsync(buffer, linked.Token), CancellationToken.None);
        try
        {
            while (await buffer.WaitToReadAsync(linked.Token).ConfigureAwait(false))
            {
                while (buffer.TryRead(out var ev)) yield return ev;
            }
        }
        finally
        {
            linked.Cancel();
            try { await pump.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    private async Task PumpAsync(EventBuffer writer, CancellationToken ct)
    {
        var attempt = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var started = _time.GetTimestamp();
                var exitCode = 0;
                writer.Add(new GhostEvent("$connected", _time.GetUtcNow(), Payload("{}")), control: true);
                try
                {
                    await foreach (var line in _runner.StreamLinesAsync(_o.ExePath, GhostCli.Events(_o), ct).ConfigureAwait(false))
                        if (line.Trim().Length > 0) writer.Add(ParseEvent(line.Trim()), control: false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    exitCode = -1;
                    _log.LogWarning("ghost events stream failed: {Message}", ex.Message);
                }
                writer.Add(new GhostEvent("$disconnected", _time.GetUtcNow(), Payload("{\"exitCode\":" + exitCode.ToString(CultureInfo.InvariantCulture) + "}")), control: true);

                if (_time.GetElapsedTime(started) >= HealthyUptime) attempt = 0;
                var delay = Backoff[Math.Min(attempt, Backoff.Length - 1)];
                attempt++;
                await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            writer.Complete();
        }
    }

    private GhostEvent ParseEvent(string line)
    {
        var now = _time.GetUtcNow();
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("event", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(n.GetString()))
            {
                var payload = root.TryGetProperty("payload", out var p) && p.ValueKind != JsonValueKind.Null ? p.Clone() : Payload("{}");
                return new GhostEvent(n.GetString()!, now, payload);
            }
        }
        catch (JsonException)
        {
        }
        return new GhostEvent("$unparsed", now, Payload(new JsonObject { ["line"] = line }.ToJsonString()));
    }

    private static JsonElement Payload(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public ValueTask DisposeAsync()
    {
        _disposed.Cancel();
        return ValueTask.CompletedTask;
    }
}
