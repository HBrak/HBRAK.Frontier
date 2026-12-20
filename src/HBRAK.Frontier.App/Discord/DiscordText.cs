using System.Text;
using System.Text.RegularExpressions;

namespace HBRAK.Frontier.App.Discord;

/// <summary>Everything from the game is data: plain text, no mentions, no links, no Markdown, short.</summary>
public static partial class DiscordText
{
    [GeneratedRegex(@"(https?://|www\.|discord\.gg/|discord\.com/)\S*", RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"[A-Za-z0-9_\-]{20,32}\.[A-Za-z0-9_\-]{5,8}\.[A-Za-z0-9_\-]{25,}")]
    private static partial Regex TokenShape();

    /// <summary>Discord itself counts this down, in the reader's own time zone: "in 5 minutes (20:15)".</summary>
    public static string Countdown(DateTimeOffset at)
    {
        var t = at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"<t:{t}:R> (<t:{t}:t>)";
    }

    /// <summary>For a name or other value from the game: control characters out, links out, cut to <paramref name="max"/>, then escaped.</summary>
    public static string Plain(string? s, int max = 100)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(char.IsControl(ch) || ch is '\u200b' or '\u202e' or '\u202d' ? ' ' : ch);
        var t = Link().Replace(sb.ToString(), "[link removed]").Trim();
        if (t.Length > max) t = t[..max].TrimEnd() + "...";
        return Escape(t);
    }

    /// <summary>Markdown becomes literal characters and '@' can never start a mention.</summary>
    public static string Escape(string t)
    {
        var sb = new StringBuilder(t.Length + 8);
        foreach (var ch in t)
        {
            if (ch is '\\' or '*' or '_' or '~' or '`' or '|' or '>' or '#' or '[' or ']' or '(' or ')' or '<' or '!') sb.Append('\\');
            sb.Append(ch);
            if (ch == '@') sb.Append('\u200b');
        }
        return sb.ToString();
    }

    /// <summary>Removes the token and anything shaped like one from a text (library errors).</summary>
    public static string Scrub(string text, string? token)
    {
        if (!string.IsNullOrEmpty(token)) text = text.Replace(token, "[token removed]", StringComparison.Ordinal);
        return TokenShape().Replace(text, "[token removed]");
    }
}
