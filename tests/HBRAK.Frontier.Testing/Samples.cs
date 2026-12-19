using System.Text.Json;

namespace HBRAK.Frontier.Testing;

/// <summary>Loads the captured game replies from <c>samples/</c> (copied next to the test assembly).</summary>
public static class Samples
{
    /// <summary>Name with or without ".json", for example "get_vitals" or "list_recipes.printer".</summary>
    public static JsonElement Load(string name)
    {
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) name += ".json";
        var path = Path.Combine(AppContext.BaseDirectory, "samples", name);
        if (!File.Exists(path)) path = Path.Combine(FindRepoRoot(), "docs", "samples", name);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }

    public static bool Exists(string name)
    {
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) name += ".json";
        return File.Exists(Path.Combine(AppContext.BaseDirectory, "samples", name));
    }

    public static IEnumerable<string> Names()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "samples");
        return Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!)
            : Enumerable.Empty<string>();
    }

    /// <summary>The folder holding HBRAK.Frontier.Automation.sln. Works from bin folders and, through the caller's source path, when build output was redirected elsewhere.</summary>
    public static string FindRepoRoot([System.Runtime.CompilerServices.CallerFilePath] string? callerFile = null)
    {
        foreach (var start in new[] { AppContext.BaseDirectory, callerFile != null ? Path.GetDirectoryName(callerFile) : null, Directory.GetCurrentDirectory() })
        {
            if (start == null) continue;
            var dir = new DirectoryInfo(start);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "HBRAK.Frontier.Automation.sln"))) dir = dir.Parent;
            if (dir != null) return dir.FullName;
        }
        throw new DirectoryNotFoundException("repository root not found");
    }
}
