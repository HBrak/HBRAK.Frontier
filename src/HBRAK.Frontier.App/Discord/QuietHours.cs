using System.Globalization;

namespace HBRAK.Frontier.App.Discord;

/// <summary>"23:00-08:00" in local time. Null or empty: never quiet.</summary>
public sealed class QuietHours
{
    private readonly TimeSpan _from, _to;
    private QuietHours(TimeSpan from, TimeSpan to) { _from = from; _to = to; }

    public static QuietHours? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var p = text.Split('-');
        if (p.Length != 2 || !TimeSpan.TryParseExact(p[0].Trim(), "hh\\:mm", CultureInfo.InvariantCulture, out var a) || !TimeSpan.TryParseExact(p[1].Trim(), "hh\\:mm", CultureInfo.InvariantCulture, out var b) || a == b) return null;
        return new QuietHours(a, b);
    }

    public bool IsQuiet(DateTimeOffset local)
    {
        var t = local.TimeOfDay;
        return _from < _to ? t >= _from && t < _to : t >= _from || t < _to;
    }

    /// <summary>Time from <paramref name="local"/> until the quiet period ends (zero when not quiet).</summary>
    public TimeSpan UntilEnd(DateTimeOffset local)
    {
        if (!IsQuiet(local)) return TimeSpan.Zero;
        var d = _to - local.TimeOfDay;
        return d <= TimeSpan.Zero ? d + TimeSpan.FromDays(1) : d;
    }
}
