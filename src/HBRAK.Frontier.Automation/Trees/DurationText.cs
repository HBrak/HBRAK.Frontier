using System.Globalization;
using System.Text.RegularExpressions;

namespace HBRAK.Frontier.Automation.Trees;

/// <summary>Durations in tree files: plain seconds (<c>30</c>, <c>0.5</c>) or text like <c>2m</c>, <c>1m30s</c>, <c>500ms</c>.</summary>
internal static class DurationText
{
    private const double MaxSeconds = 31 * 24 * 3600;
    private static readonly Regex Part = new(@"(\d+(?:\.\d+)?)(ms|s|m|h|d)", RegexOptions.CultureInvariant);
    private static readonly Regex Whole = new(@"^(?:\d+(?:\.\d+)?(?:ms|s|m|h|d))+$", RegexOptions.CultureInvariant);

    public static bool TryParse(string? text, out TimeSpan value)
    {
        value = default;
        if (text == null) return false;
        text = text.Trim();
        double seconds;
        if (text.Length > 0 && char.IsDigit(text[0]) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain))
            seconds = plain;
        else if (Whole.IsMatch(text))
        {
            seconds = 0;
            foreach (Match m in Part.Matches(text))
            {
                double n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                seconds += m.Groups[2].Value switch { "ms" => n / 1000, "s" => n, "m" => n * 60, "h" => n * 3600, _ => n * 86400 };
            }
        }
        else if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double any))
            seconds = any;
        else return false;
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > MaxSeconds) return false;
        value = TimeSpan.FromSeconds(seconds);
        return true;
    }
}
