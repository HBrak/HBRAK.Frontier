using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using HBRAK.Frontier.Ghost.Internal;

namespace HBRAK.Frontier.Ghost.RunLog;

/// <summary>Plays a recorded run back as a transport. Never starts a process.</summary>
public sealed partial class ReplayTransport : IGhostTransport
{
    private sealed class Recorded
    {
        public long Id;
        public long CallSeq;
        public long EndSeq;
        public string Command = "";
        public string CanonicalArgs = "";
        public GhostReply? Reply;
    }

    private readonly ReplayMode _mode;
    private readonly double _eventSpeed;
    private readonly TimeProvider _time;
    private readonly List<GhostEvent> _events;
    private readonly List<GhostReply> _controlReplies;
    private readonly List<List<Recorded>> _groups;        // Strict
    private readonly Dictionary<string, List<Recorded>> _byKey;   // Lookup
    private readonly object _lock = new();
    private readonly HashSet<Recorded> _used = new();
    private readonly Dictionary<string, int> _lookupPos = new();
    private int _group;
    private int _controlPos;

    private ReplayTransport(ReplayMode mode, double eventSpeed, TimeProvider time, List<Recorded> calls, List<GhostEvent> events, List<GhostReply> controls)
    {
        _mode = mode;
        _eventSpeed = eventSpeed;
        _time = time;
        _events = events;
        _controlReplies = controls;
        _groups = BuildGroups(calls);
        _byKey = calls.GroupBy(c => Key(c.Command, c.CanonicalArgs)).ToDictionary(g => g.Key, g => g.ToList());
    }

    public static ReplayTransport Load(string path, ReplayMode mode, double eventSpeed = 0, TimeProvider? time = null)
    {
        var calls = new List<Recorded>();
        var byId = new Dictionary<long, Recorded>();
        var resolved = new Dictionary<long, JsonElement?>();
        var events = new List<GhostEvent>();
        var controls = new List<GhostReply>();

        foreach (var file in Parts(path))
        {
            foreach (var line in ReadLines(file))
            {
                if (line.Trim().Length == 0) continue;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }   // a truncated line
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("kind", out var k) || k.ValueKind != JsonValueKind.String
                        || !root.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object) continue;
                    var seq = root.TryGetProperty("seq", out var s) && s.TryGetInt64(out var sv) ? sv : 0;
                    switch (k.GetString())
                    {
                        case "call": ReadCall(d, seq, calls, byId); break;
                        case "result": ReadResult(d, seq, byId, resolved); break;
                        case "event": ReadEvent(d, root, events); break;
                        case "control": ReadControl(d, controls); break;
                    }
                }
            }
        }
        return new ReplayTransport(mode, eventSpeed, time ?? TimeProvider.System, calls, events, controls);
    }

    private static IEnumerable<string> ReadLines(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        while (sr.ReadLine() is { } line) yield return line;
    }

    private static IEnumerable<string> Parts(string path)
    {
        if (Directory.Exists(path)) return PartsIn(path);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        return PartRegex().IsMatch(Path.GetFileName(path)) ? PartsIn(dir) : new[] { path };
    }

    private static IEnumerable<string> PartsIn(string dir) =>
        Directory.GetFiles(dir, "run*.jsonl").Where(f => PartRegex().IsMatch(Path.GetFileName(f))).OrderBy(PartNumber).ToList();

    private static int PartNumber(string file)
    {
        var m = PartRegex().Match(Path.GetFileName(file));
        return m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
    }

    [GeneratedRegex(@"^run(?:\.(\d{3,}))?\.jsonl$")]
    private static partial Regex PartRegex();

    private static void ReadCall(JsonElement d, long seq, List<Recorded> calls, Dictionary<long, Recorded> byId)
    {
        if (!d.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id)) return;
        var command = d.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
        if (command.StartsWith('$')) return;   // $catalog replies carry only a hash
        var args = d.TryGetProperty("arguments", out var a) ? CanonicalJson.Of(a) : "{}";
        var rec = new Recorded { Id = id, CallSeq = seq, EndSeq = seq, Command = command, CanonicalArgs = args };
        calls.Add(rec);
        byId[id] = rec;
    }

    private static void ReadResult(JsonElement d, long seq, Dictionary<long, Recorded> byId, Dictionary<long, JsonElement?> resolved)
    {
        if (!d.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id) || !byId.TryGetValue(id, out var rec)) return;
        rec.EndSeq = seq;
        var outcome = d.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String && Enum.TryParse<GhostOutcome>(o.GetString(), out var oc) ? oc : GhostOutcome.Unknown;
        var ms = d.TryGetProperty("ms", out var m) && m.TryGetDouble(out var msv) ? msv : 0;
        JsonElement? result = null;
        if (d.TryGetProperty("result", out var r))
        {
            if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("same_as", out var sa) && sa.TryGetInt64(out var refId))
                result = resolved.GetValueOrDefault(refId);
            else
                result = r.Clone();
            resolved[id] = result;
        }
        GhostError? error = null;
        if (d.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object)
            error = new GhostError(Str(e, "code"), Str(e, "message"), Str(e, "raw"));
        rec.Reply = new GhostReply(outcome, result, error, TimeSpan.FromMilliseconds(ms));
    }

    private static void ReadEvent(JsonElement d, JsonElement root, List<GhostEvent> events)
    {
        var name = Str(d, "name");
        var at = d.TryGetProperty("receivedAt", out var ra) && ra.ValueKind == JsonValueKind.String
                 && DateTimeOffset.TryParse(ra.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
            ? t
            : root.TryGetProperty("t", out var te) && DateTimeOffset.TryParse(te.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t2) ? t2 : default;
        JsonElement payload;
        if (d.TryGetProperty("payload", out var p)) payload = p.Clone();
        else { using var empty = JsonDocument.Parse("{}"); payload = empty.RootElement.Clone(); }
        events.Add(new GhostEvent(name, at, payload));
    }

    private static void ReadControl(JsonElement d, List<GhostReply> controls)
    {
        if (Str(d, "phase") != "reply") return;
        var outcome = Enum.TryParse<GhostOutcome>(Str(d, "outcome"), out var oc) ? oc : GhostOutcome.Unknown;
        var ms = d.TryGetProperty("ms", out var m) && m.TryGetDouble(out var msv) ? msv : 0;
        GhostError? error = d.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? new GhostError(Str(e, "code"), Str(e, "message"), Str(e, "raw")) : null;
        controls.Add(new GhostReply(outcome, null, error, TimeSpan.FromMilliseconds(ms)));
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string Key(string command, string args) => command + "\n" + args;

    // Calls whose call/result lines overlap form a group; inside a group the order does not matter.
    private static List<List<Recorded>> BuildGroups(List<Recorded> calls)
    {
        var groups = new List<List<Recorded>>();
        long end = -1;
        foreach (var c in calls.OrderBy(c => c.CallSeq))
        {
            if (groups.Count > 0 && c.CallSeq < end) { groups[^1].Add(c); end = Math.Max(end, c.EndSeq); }
            else { groups.Add(new List<Recorded> { c }); end = c.EndSeq; }
        }
        return groups;
    }

    public Task<GhostReply> CallAsync(GhostRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var args = CanonicalJson.Of(request.Arguments);
        return Task.FromResult(_mode == ReplayMode.Strict ? Strict(request.Command, args) : Lookup(request.Command, args));
    }

    private GhostReply Strict(string command, string args)
    {
        lock (_lock)
        {
            while (_group < _groups.Count && _groups[_group].All(_used.Contains)) _group++;
            if (_group >= _groups.Count)
                return Fail("replay_mismatch", $"replay: no recorded call left, but the run called {command} {args}");
            var members = _groups[_group];
            var hit = members.FirstOrDefault(m => !_used.Contains(m) && m.Command == command && m.CanonicalArgs == args);
            if (hit is null)
            {
                var expected = string.Join(" or ", members.Where(m => !_used.Contains(m)).Select(m => $"{m.Command} {m.CanonicalArgs}"));
                return Fail("replay_mismatch", $"replay: expected {expected}, but the run called {command} {args}");
            }
            _used.Add(hit);
            return hit.Reply ?? Fail("replay_missing", $"replay: the recorded call {command} has no recorded result");
        }
    }

    private GhostReply Lookup(string command, string args)
    {
        var key = Key(command, args);
        lock (_lock)
        {
            if (!_byKey.TryGetValue(key, out var list)) return Fail("replay_missing", $"replay: nothing recorded for {command} {args}");
            var pos = _lookupPos.GetValueOrDefault(key);
            _lookupPos[key] = pos + 1;
            var rec = list[Math.Min(pos, list.Count - 1)];
            return rec.Reply ?? Fail("replay_missing", $"replay: the recorded call {command} has no recorded result");
        }
    }

    private static GhostReply Fail(string code, string message) => new(GhostOutcome.Unknown, null, new GhostError(code, message, ""), TimeSpan.Zero);

    public Task<GhostReply> ControlAsync(ControlVerb verb, string controllerId, CancellationToken ct)
    {
        lock (_lock)
        {
            var reply = _controlPos < _controlReplies.Count ? _controlReplies[_controlPos++] : new GhostReply(GhostOutcome.Ok, null, null, TimeSpan.Zero);
            return Task.FromResult(reply);
        }
    }

    public Task<GhostReply> CatalogAsync(CancellationToken ct) =>
        Task.FromResult(Fail("replay_missing", "replay: catalog replies are logged as length and SHA-256 only"));

    public async IAsyncEnumerable<GhostEvent> EventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        DateTimeOffset? previous = null;
        foreach (var ev in _events)
        {
            ct.ThrowIfCancellationRequested();
            if (_eventSpeed > 0 && previous is { } p && ev.ReceivedAt > p)
                await Task.Delay((ev.ReceivedAt - p) / _eventSpeed, _time, ct).ConfigureAwait(false);
            previous = ev.ReceivedAt;
            yield return ev;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
