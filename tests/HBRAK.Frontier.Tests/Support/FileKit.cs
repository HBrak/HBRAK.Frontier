using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.Tests.Support;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hbrak-tests-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { /* best effort */ } }
}

public static class FileKit
{
    /// <summary>Reads a file another writer may still have open.</summary>
    public static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd();
    }

    public static List<JsonObject> ReadLog(string path)
    {
        var lines = new List<JsonObject>();
        foreach (var line in ReadShared(path).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0))
            lines.Add(JsonNode.Parse(line)!.AsObject());
        return lines;
    }

    public static string Kind(this JsonObject line) => (string)line["kind"]!;
    public static JsonNode Data(this JsonObject line) => line["data"]!;
    public static long Seq(this JsonObject line) => (long)line["seq"]!;

    public static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
}

/// <summary>An inner transport whose replies the test scripts.</summary>
public sealed class ScriptedTransport : IGhostTransport
{
    public Func<GhostRequest, Task<GhostReply>> Handler { get; set; } = r => Task.FromResult(Ok("{}"));
    public List<GhostEvent> Events { get; } = new();
    public Func<GhostReply> Catalog { get; set; } = () => Ok("{\"commands\":[]}");
    public int CallCount;

    public static GhostReply Ok(string json) => new(GhostOutcome.Ok, FileKit.Json(json), null, TimeSpan.FromMilliseconds(5));
    public static GhostReply Fail(GhostOutcome outcome, string code, string message, string raw) => new(outcome, null, new GhostError(code, message, raw), TimeSpan.FromMilliseconds(5));

    public Task<GhostReply> CallAsync(GhostRequest request, CancellationToken ct) { Interlocked.Increment(ref CallCount); return Handler(request); }

    public Task<GhostReply> ControlAsync(ControlVerb verb, string controllerId, CancellationToken ct) => Task.FromResult(Ok("{\"held\":true}"));

    public Task<GhostReply> CatalogAsync(CancellationToken ct) => Task.FromResult(Catalog());

    public async IAsyncEnumerable<GhostEvent> EventsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var e in Events) yield return e;
        await Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
