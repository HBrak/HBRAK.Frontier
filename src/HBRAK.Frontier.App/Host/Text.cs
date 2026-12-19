using System.Globalization;
using System.Text;

namespace HBRAK.Frontier.App.Host;

internal static class Text
{
    /// <summary>Player-written text: control characters removed, cut to 80 characters.</summary>
    public static string Clean(string? s, int max = 80)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (!char.IsControl(c) && c != '\u2028' && c != '\u2029') sb.Append(c);
        string r = sb.ToString();
        return r.Length <= max ? r : r[..(max - 1)] + "…";
    }

    public static string N(double v, int decimals = 2)
    {
        v = Math.Round(v, decimals, MidpointRounding.AwayFromZero);
        if (v == 0) v = 0;
        return v.ToString("0." + new string('#', decimals), CultureInfo.InvariantCulture);
    }

    public static string One(double v) => Math.Round(v, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>Metres below 10 km, kilometres above.</summary>
    public static string Dist(double? m)
    {
        if (m is not double d) return "unknown distance";
        if (d < 10_000) return Math.Round(d, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + " m";
        double km = d / 1000.0;
        return (km < 100 ? Math.Round(km, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture)
                         : Math.Round(km, MidpointRounding.AwayFromZero).ToString("#,##0", CultureInfo.InvariantCulture)) + " km";
    }

    public static string Truth(HBRAK.Frontier.Domain.Truth t) => t switch { HBRAK.Frontier.Domain.Truth.True => "YES", HBRAK.Frontier.Domain.Truth.False => "NO", _ => "?" };
}
