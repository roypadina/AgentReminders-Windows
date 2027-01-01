using System.Text;
using System.Text.RegularExpressions;

namespace AgentReminders;

/// <summary>`{name}` placeholders in custom launch lines, and cleaning of text an agent wrote.</summary>
internal static partial class PromptTemplate
{
    /// <summary>One pass, so an inserted value is never expanded again; unknown tokens (and a stray `{}`) stay as typed.</summary>
    internal static string Render(string template, IReadOnlyDictionary<string, string> values) =>
        Token().Replace(template, m => values.GetValueOrDefault(m.Groups[1].Value) ?? m.Value);

    /// <summary>
    /// Text written by an agent: C0/C1 control characters (newlines too) become spaces, invisible ones go (`Text.IsInvisible`), trimmed, at
    /// most `max` characters.
    /// </summary>
    internal static string Clean(string text, int max)
    {
        var kept = new StringBuilder(text.Length);
        foreach (var c in text.EnumerateRunes())
            if (!Text.IsInvisible(c)) kept.Append(c.Value is < 0x20 or (>= 0x7F and <= 0x9F) ? new Rune(' ') : c);
        return Text.Prefix(Text.TrimSpaces(kept.ToString()), max);
    }

    // Swift matches whole characters: a brace with a combining mark on it is no brace.
    [GeneratedRegex(@"\{([a-z_]+)\}(?!\p{M})", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}
