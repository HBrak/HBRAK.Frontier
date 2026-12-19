using Xunit;
using System.Text.Json;
using System.Text.Json.Nodes;
using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Ghost;
using HBRAK.Frontier.Testing;
using Microsoft.Extensions.Time.Testing;

namespace HBRAK.Frontier.Tests.Support;

public static class GhostTestKit
{
    public static GhostRequest Req(string command, JsonObject? args = null, CallPriority priority = CallPriority.Normal, string? controller = null) =>
        new(command, args ?? new JsonObject(), TimeSpan.FromSeconds(10), controller, priority);

    public static JsonObject Args(params (string Name, object? Value)[] values)
    {
        var o = new JsonObject();
        foreach (var (n, v) in values) o[n] = v switch { null => null, JsonNode node => node, _ => JsonValue.Create(v) };
        return o;
    }

    public static Task<GhostReply> Call(this FakeGhost g, string command, params (string Name, object? Value)[] args) =>
        g.CallAsync(Req(command, Args(args)), CancellationToken.None);

    public static async Task<JsonElement> Ok(this FakeGhost g, string command, params (string Name, object? Value)[] args)
    {
        var r = await g.Call(command, args);
        Assert.True(r.Outcome == GhostOutcome.Ok, $"{command} -> {r.Outcome} {r.Error?.Code} {r.Error?.Message}");
        return r.Result!.Value;
    }

    public static async Task<GhostError> Refused(this FakeGhost g, string command, params (string Name, object? Value)[] args)
    {
        var r = await g.Call(command, args);
        Assert.Equal(GhostOutcome.GameRefused, r.Outcome);
        return r.Error!;
    }

    public static (FakeGhost Ghost, FakeTimeProvider Time) Fake()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        return (FakeGhost.FromSamples(time), time);
    }

    /// <summary>Main power on and both facilities (and the laser) online.</summary>
    public static void PowerUp(this FakeGhost g)
    {
        g.World.Power = true;
        foreach (var m in g.World.Modules.Where(m => m.ModuleId is FakeWorld.ProcessorId or FakeWorld.PrinterId or FakeWorld.LaserId)) m.Online = true;
    }

    public static double CargoOf(this JsonElement listCargo, int typeId) =>
        listCargo.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("type_id").GetInt32() == typeId).Sum(i => i.GetProperty("quantity").GetDouble());
}
