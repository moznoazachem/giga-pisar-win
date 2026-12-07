// A mark of the person's own at the end of every dictation (issue #20): "проверь тесты; обнови документацию;"
// lets a run of short commands for an AI agent be dictated with commas inside each one.

namespace GigaPisar.App;

public static class EndMark
{
    /// <summary>Longer marks are cut: this is a separator, not a signature.</summary>
    public const int MaxLength = 3;

    /// <summary>The mark as stored: no spaces around it, at most <see cref="MaxLength"/> characters.</summary>
    public static string Clean(string? mark)
    {
        var m = (mark ?? "").Trim();
        return m.Length > MaxLength ? m[..MaxLength] : m;
    }

    /// <summary>
    /// Puts <paramref name="mark"/> at the end of <paramref name="text"/>. A closing period gives way to it
    /// ("Проверь тесты." becomes "Проверь тесты;"); "?", "!" and "…" stay and the mark goes after them.
    /// A text that already ends with the mark is left as it is.
    /// </summary>
    public static string Apply(string text, string? mark)
    {
        var m = Clean(mark);
        var t = text.TrimEnd();
        if (m.Length == 0 || t.Length == 0) return text;
        if (t.EndsWith(m, StringComparison.Ordinal)) return t;
        if (t[^1] == '.' && !t.EndsWith("..", StringComparison.Ordinal)) t = t[..^1].TrimEnd();
        return t + m;
    }
}
