using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost.Internal;

namespace HBRAK.Frontier.Ghost.RunLog;

/// <summary>Writes every call, result, control call and event to the run log. The call line is written before the inner call starts.</summary>
public sealed class LoggingTransport : IGhostTransport
{
    private const int BigResultBytes = 20 * 1024;

    private readonly IGhostTransport _inner;
    private readonly IRunLog _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, (long Id, string Text)> _last = new();
    private long _nextId;

    public LoggingTransport(IGhostTransport inner, IRunLog log)
    {
        _inner = inner;
        _log = log;
    }

    public async Task<GhostReply> CallAsync(GhostRequest request, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        _log.Write("call", new JsonObject
        {
            ["id"] = id, ["command"] = request.Command, ["arguments"] = request.Arguments.DeepClone(),
            ["priority"] = request.Priority.ToString(), ["controller"] = request.ControllerId,
        });
        GhostReply reply;
        try
        {
            reply = await _inner.CallAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Write("result", new JsonObject { ["id"] = id, ["outcome"] = "Exception", ["error"] = new JsonObject { ["code"] = ex.GetType().Name, ["message"] = ex.Message, ["raw"] = "" } });
            throw;
        }
        _log.Write("result", ResultData(id, request, reply));
        return reply;
    }

    public async Task<GhostReply> ControlAsync(ControlVerb verb, string controllerId, CancellationToken ct)
    {
        _log.Write("control", new JsonObject { ["phase"] = "request", ["verb"] = verb.ToString(), ["controllerId"] = controllerId });
        var reply = await _inner.ControlAsync(verb, controllerId, ct).ConfigureAwait(false);
        _log.Write("control", new JsonObject
        {
            ["phase"] = "reply", ["verb"] = verb.ToString(), ["controllerId"] = controllerId, ["outcome"] = reply.Outcome.ToString(),
            ["ms"] = Ms(reply), ["error"] = ErrorNode(reply.Error),
        });
        return reply;
    }

    public async Task<GhostReply> CatalogAsync(CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        _log.Write("call", new JsonObject { ["id"] = id, ["command"] = "$catalog", ["arguments"] = new JsonObject(), ["priority"] = CallPriority.Normal.ToString() });
        var reply = await _inner.CatalogAsync(ct).ConfigureAwait(false);
        var data = new JsonObject { ["id"] = id, ["outcome"] = reply.Outcome.ToString(), ["ms"] = Ms(reply), ["error"] = ErrorNode(reply.Error) };
        if (reply.Result is { } r)
        {
            var text = r.GetRawText();
            data["length"] = Encoding.UTF8.GetByteCount(text);
            data["sha256"] = CanonicalJson.Sha256(text);
        }
        _log.Write("result", data);
        return reply;
    }

    public async IAsyncEnumerable<GhostEvent> EventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var ev in _inner.EventsAsync(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            _log.Write("event", new JsonObject
            {
                ["name"] = ev.Name, ["receivedAt"] = ev.ReceivedAt.ToString("O", CultureInfo.InvariantCulture), ["payload"] = JsonNode.Parse(ev.Payload.GetRawText()),
            });
            yield return ev;
        }
    }

    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    private JsonObject ResultData(long id, GhostRequest request, GhostReply reply)
    {
        var data = new JsonObject { ["id"] = id, ["outcome"] = reply.Outcome.ToString(), ["ms"] = Ms(reply) };
        if (reply.Result is { } r)
        {
            var text = r.GetRawText();
            JsonNode? stored = null;
            if (Encoding.UTF8.GetByteCount(text) > BigResultBytes)
            {
                var key = request.Command + "\n" + CanonicalJson.Of(request.Arguments);
                lock (_lock)
                {
                    if (_last.TryGetValue(key, out var prev) && prev.Text == text) stored = new JsonObject { ["same_as"] = prev.Id };
                    else _last[key] = (id, text);
                }
            }
            data["result"] = stored ?? JsonNode.Parse(text);
        }
        if (reply.Error is not null) data["error"] = ErrorNode(reply.Error);
        return data;
    }

    private static double Ms(GhostReply r) => Math.Round(r.Elapsed.TotalMilliseconds, 3);

    private static JsonNode? ErrorNode(GhostError? e) => e is null ? null : new JsonObject { ["code"] = e.Code, ["message"] = e.Message, ["raw"] = e.RawJson };
}
