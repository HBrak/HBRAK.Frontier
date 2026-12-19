using System.Text.Json.Nodes;
using HBRAK.Frontier.App.Host;
using HBRAK.Frontier.Automation.Orchestration;
using HBRAK.Frontier.Ghost;

namespace HBRAK.Frontier.App.Discord;

public sealed class FileTierMemory(string path) : ITierMemory
{
    public string? Get()
    {
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))?["tier"]?.GetValue<string>() : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    public void Set(string tierId)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, new JsonObject { ["tier"] = tierId }.ToJsonString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Starts Discord for a run when it is configured. Nothing here may stop the app: without the variables Discord is simply off.</summary>
public static class DiscordHost
{
    public const string TokenVariable = "HBRAK_DISCORD_TOKEN";
    public const string UserVariable = "HBRAK_DISCORD_USER";

    /// <summary>Reads the user variables (the process first, then the user level on Windows). The token never leaves this method except into the link.</summary>
    private static string? Read(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(v) && OperatingSystem.IsWindows()) v = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    /// <summary>Returns the running service, or null (one line says why). With <paramref name="dry"/> nothing goes to Discord: the messages are printed.</summary>
    public static DiscordService? Start(CliEnvironment env, HostContext ctx, bool dry, DiscordCommands commands, UserEventBus events, ChoiceRace? choices)
    {
        var cfg = ctx.Config.Discord;
        if (!cfg.Enabled) { env.Out.WriteLine("Discord is off (discord.enabled is false)."); return null; }
        string? token = null;
        ulong user = 0;
        if (!dry)
        {
            token = Read(TokenVariable);
            var userText = Read(UserVariable);
            if (token is null || userText is null) { env.Out.WriteLine($"Discord is off: the user variables {TokenVariable} and {UserVariable} are not both set."); return null; }
            if (!ulong.TryParse(userText, out user)) { env.Out.WriteLine($"Discord is off: {UserVariable} is not a number."); return null; }
        }
        bool told = false;
        void Log(string text)
        {
            if (!told) { told = true; lock (env.Error) env.Error.WriteLine(Host.Text.Clean(text, 300)); }
            try { ctx.Log.Write("discord", new JsonObject { ["text"] = Host.Text.Clean(text, 300) }); } catch (Exception) { }
        }
        IDiscordLink link = dry ? new ConsoleDiscordLink(env.Out) : new NetDiscordLink(token!, user, t => Log(DiscordText.Scrub(t, token)));
        var service = new DiscordService(link, env.Time, user, cfg.QuietHours, new FileTierMemory(Path.Combine(ctx.Paths.DataDir, "discord.json")), commands, Log, t => DiscordText.Scrub(t, token));
        events.Subscribe(service.OnEvent);
        choices?.Add(service.Choices);
        return service;
    }
}

/// <summary>`discord test`: sends one message with one button and says whether the click came back. Needs no game.</summary>
public static class DiscordCommand
{
    public static async Task<int> RunAsync(CliEnvironment env, Options o, CancellationToken ct)
    {
        if (o.Args.Count != 1 || o.Args[0] != "test") { env.Error.WriteLine("Usage: hbrak-frontier discord test"); return ExitCodes.Usage; }
        string? token = Environment.GetEnvironmentVariable(DiscordHost.TokenVariable);
        string? userText = Environment.GetEnvironmentVariable(DiscordHost.UserVariable);
        if (OperatingSystem.IsWindows())
        {
            token = string.IsNullOrWhiteSpace(token) ? Environment.GetEnvironmentVariable(DiscordHost.TokenVariable, EnvironmentVariableTarget.User) : token;
            userText = string.IsNullOrWhiteSpace(userText) ? Environment.GetEnvironmentVariable(DiscordHost.UserVariable, EnvironmentVariableTarget.User) : userText;
        }
        if (string.IsNullOrWhiteSpace(token) || !ulong.TryParse(userText?.Trim(), out var user))
        {
            env.Error.WriteLine($"Set the user variables {DiscordHost.TokenVariable} (bot token) and {DiscordHost.UserVariable} (your numeric Discord id) first.");
            return ExitCodes.Usage;
        }
        token = token.Trim();
        var tok = token;
        void Log(string t) { lock (env.Error) env.Error.WriteLine(Host.Text.Clean(DiscordText.Scrub(t, tok), 300)); }
        await using var service = new DiscordService(new NetDiscordLink(tok, user, Log), env.Time, user, null, new NoTierMemory(), new DiscordCommands(() => { }, () => Task.CompletedTask, () => { }, () => { }), Log, t => DiscordText.Scrub(t, tok));
        env.Out.WriteLine("Sending a test message to your Discord DMs; press the button within 2 minutes.");
        bool ok = await service.TestAsync(TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        env.Out.WriteLine(ok ? "The click came back: Discord works." : "No click came back (the message may not have been delivered; see the lines above).");
        return ok ? ExitCodes.Ok : ExitCodes.Failure;
    }

    private sealed class NoTierMemory : ITierMemory { public string? Get() => null; public void Set(string tierId) { } }
}
