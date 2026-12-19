using System.Globalization;

namespace HBRAK.Frontier.Automation.Trees;

public enum NodeStatus { Running, Success, Failure }

public sealed class TreeContext
{
    public TimeProvider Time { get; set; } = TimeProvider.System;
    public IServiceProvider Services { get; set; } = EmptyServices.Instance;
    public IDictionary<string, object?> Blackboard { get; set; } = new Dictionary<string, object?>();
    public Action<TreeTrace>? Trace { get; set; }

    private sealed class EmptyServices : IServiceProvider
    {
        public static readonly EmptyServices Instance = new();
        public object? GetService(Type serviceType) => null;
    }
}

public sealed record TreeTrace(string TreeId, string NodeId, NodeStatus Status, string? Note);

public enum ParamType { Text, Number, Integer, Boolean, Duration }

public sealed record ParamSpec(string Name, ParamType Type, bool Required, object? Default, string Description);

public sealed record BlockSpec(string Name, bool IsCondition, string Description, IReadOnlyList<ParamSpec> Parameters);

public sealed record ActionResult(bool Ok, string? Note = null);

public interface ITreeBlocks
{
    void Condition(string name, string description, Func<TreeContext, BlockArgs, bool> test, params ParamSpec[] parameters);
    void Action(string name, string description, Func<TreeContext, BlockArgs, CancellationToken, Task<ActionResult>> run, params ParamSpec[] parameters);
    IReadOnlyList<BlockSpec> Describe();
}

/// <summary>Parameter values of one block node. Text is string, Number double, Integer long, Boolean bool, Duration TimeSpan; <c>Get</c> converts between them.</summary>
public sealed class BlockArgs
{
    public static readonly BlockArgs Empty = new(new Dictionary<string, object?>());

    private readonly IReadOnlyDictionary<string, object?> _values;

    public BlockArgs(IReadOnlyDictionary<string, object?> values) => _values = values;

    public T Get<T>(string name)
    {
        if (!_values.TryGetValue(name, out var v)) throw new KeyNotFoundException($"no parameter '{name}'");
        return (T)ConvertTo(typeof(T), v)!;
    }

    private static object? ConvertTo(Type t, object? v)
    {
        var u = Nullable.GetUnderlyingType(t) ?? t;
        if (v == null) return t.IsValueType && Nullable.GetUnderlyingType(t) == null ? Activator.CreateInstance(t) : null;
        if (u.IsInstanceOfType(v)) return v;
        if (u == typeof(TimeSpan)) return TimeSpan.FromSeconds(Convert.ToDouble(v, CultureInfo.InvariantCulture));
        if (v is TimeSpan ts) v = ts.TotalSeconds;
        if (u == typeof(string)) return Convert.ToString(v, CultureInfo.InvariantCulture);
        return Convert.ChangeType(v, u, CultureInfo.InvariantCulture);
    }
}
