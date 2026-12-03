// Long dashes leave a take. GigaAM v3 never writes them, v4 does; the rule is the same on every
// platform. A dash between words becomes a comma, a dash next to other punctuation or at an edge
// of the text just goes, "5—10" becomes "5-10".

using System.Text.RegularExpressions;

namespace GigaPisar.App;

public static class Dashes
{
    private static readonly (Regex Rule, string With)[] Rules =
    [
        (new Regex(@"(?<=\d)[—–](?=\d)", RegexOptions.Compiled), "-"),
        (new Regex(@"^\s*[—–]\s*", RegexOptions.Compiled), ""),
        (new Regex(@"\s*[—–]\s*$", RegexOptions.Compiled), ""),
        (new Regex(@"(?<=[,.!?…:;])\s*[—–]\s*", RegexOptions.Compiled), " "),
        (new Regex(@"\s*[—–]\s*", RegexOptions.Compiled), ", "),
    ];

    public static string Removed(string text)
    {
        if (!text.Contains('—') && !text.Contains('–')) return text;
        foreach (var (rule, with) in Rules) text = rule.Replace(text, with);
        return text;
    }
}
