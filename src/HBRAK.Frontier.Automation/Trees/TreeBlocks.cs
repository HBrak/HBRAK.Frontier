using System.Globalization;

namespace HBRAK.Frontier.Automation.Trees;

internal sealed record ConditionBlock(string Name, string Description, Func<TreeContext, BlockArgs, bool> Test, ParamSpec[] Params);
internal sealed record ActionBlock(string Name, string Description, Func<TreeContext, BlockArgs, CancellationToken, Task<ActionResult>> Run, ParamSpec[] Params);

/// <summary>The registry of C# blocks that tree files refer to by name.</summary>
public sealed class TreeBlocks : ITreeBlocks
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ConditionBlock> _conditions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActionBlock> _actions = new(StringComparer.Ordinal);
    private readonly List<BlockSpec> _specs = new();

    public void Condition(string name, string description, Func<TreeContext, BlockArgs, bool> test, params ParamSpec[] parameters)
    {
        ArgumentNullException.ThrowIfNull(test);
        var ps = CheckParams(name, parameters);
        lock (_gate)
        {
            if (_conditions.ContainsKey(name)) throw new ArgumentException($"condition '{name}' is already registered", nameof(name));
            _conditions[name] = new ConditionBlock(name, description, test, ps);
            _specs.Add(new BlockSpec(name, true, description, ps));
        }
    }

    public void Action(string name, string description, Func<TreeContext, BlockArgs, CancellationToken, Task<ActionResult>> run, params ParamSpec[] parameters)
    {
        ArgumentNullException.ThrowIfNull(run);
        var ps = CheckParams(name, parameters);
        lock (_gate)
        {
            if (_actions.ContainsKey(name)) throw new ArgumentException($"action '{name}' is already registered", nameof(name));
            _actions[name] = new ActionBlock(name, description, run, ps);
            _specs.Add(new BlockSpec(name, false, description, ps));
        }
    }

    public IReadOnlyList<BlockSpec> Describe()
    {
        lock (_gate) return _specs.ToArray();
    }

    internal ConditionBlock? FindCondition(string name) { lock (_gate) return _conditions.GetValueOrDefault(name); }
    internal ActionBlock? FindAction(string name) { lock (_gate) return _actions.GetValueOrDefault(name); }
    internal IReadOnlyList<string> ConditionNames() { lock (_gate) return _conditions.Keys.ToArray(); }
    internal IReadOnlyList<string> ActionNames() { lock (_gate) return _actions.Keys.ToArray(); }

    private static ParamSpec[] CheckParams(string name, ParamSpec[]? parameters)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("a block needs a name", nameof(name));
        parameters ??= [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var res = new ParamSpec[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i] ?? throw new ArgumentException($"block '{name}' has a null parameter", nameof(parameters));
            if (!seen.Add(p.Name)) throw new ArgumentException($"block '{name}' declares parameter '{p.Name}' twice", nameof(parameters));
            res[i] = p.Default == null ? p : p with { Default = Normalize(name, p, p.Default) };
        }
        return res;
    }

    /// <summary>Converts a default value to the runtime type of its parameter type.</summary>
    internal static object? Normalize(string block, ParamSpec spec, object value)
    {
        try
        {
            switch (spec.Type)
            {
                case ParamType.Text: return Convert.ToString(value, CultureInfo.InvariantCulture);
                case ParamType.Number: return Convert.ToDouble(value, CultureInfo.InvariantCulture);
                case ParamType.Integer:
                    if (value is double or float && Math.Floor(Convert.ToDouble(value, CultureInfo.InvariantCulture)) != Convert.ToDouble(value, CultureInfo.InvariantCulture)) throw new FormatException("not a whole number");
                    return Convert.ToInt64(value, CultureInfo.InvariantCulture);
                case ParamType.Boolean: return value is bool b ? b : bool.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!);
                default:
                    if (value is TimeSpan ts) return ts;
                    if (value is string s) return DurationText.TryParse(s, out var d) ? d : throw new FormatException("not a duration");
                    return TimeSpan.FromSeconds(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            }
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            throw new ArgumentException($"block '{block}': default of parameter '{spec.Name}' does not fit type {spec.Type}", nameof(spec), e);
        }
    }
}
