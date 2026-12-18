// Replacement dictionary: what speech recognition hears → how it should be written.
// The Windows port of the macOS ReplacementDictionary (swift/Dictionary.swift):
// - variants are matched whole-word, case-insensitively (ё is not е);
// - a space or hyphen inside a variant matches any run of spaces/hyphens or nothing;
// - the longest matching variant wins, the replacement is literal and never rescanned;
// - the replacement is applied to the raw transcript before the Brain sees it (#18, #24).

using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GigaPisar.App;

/// <summary>One dictionary entry: any of the heard variants becomes Replacement.</summary>
public sealed class DictionaryRule
{
    public List<string> Variants { get; set; } = new();
    public string Replacement { get; set; } = "";
    public string? Note { get; set; }
}

/// <summary>Editable row of the Settings → Dictionary table (variants are comma-separated for people).</summary>
public sealed class DictionaryRow : INotifyPropertyChanged
{
    private string _heard = "";
    private string _write = "";
    private string? _note;

    public string Heard
    {
        get => _heard;
        set { if (_heard == value) return; _heard = value ?? ""; PropertyChanged?.Invoke(this, new(nameof(Heard))); }
    }

    public string Write
    {
        get => _write;
        set { if (_write == value) return; _write = value ?? ""; PropertyChanged?.Invoke(this, new(nameof(Write))); }
    }

    public string? Note
    {
        get => _note;
        set { if (_note == value) return; _note = value; PropertyChanged?.Invoke(this, new(nameof(Note))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public static partial class WordDictionary
{
    public const int MaxRules = 5000;
    public const int MaxVariants = 20000;
    public const int MaxVariantLength = 200;
    public const int MaxReplacementLength = 1000;
    public const int MaxNoteLength = 1000;

    /// <summary>"Писарь" calls the Brain; the dictionary must neither create nor eat the address.</summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])п[еиэ]сар", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedWord();

    /// <summary>Comma-separated variants from a table cell; blanks are dropped.</summary>
    public static List<string> SplitVariants(string? cell) =>
        (cell ?? "").Split(',').Select(v => v.Trim()).Where(v => v.Length > 0).ToList();

    public static string FormatVariants(IEnumerable<string> variants) => string.Join(", ", variants);

    /// <summary>Null when the rules are valid, otherwise a human-readable problem for Settings.</summary>
    public static string? Validate(IReadOnlyList<DictionaryRule> rules)
    {
        if (rules.Count > MaxRules)
            return L.T($"правил больше {MaxRules}", $"more than {MaxRules} rules");
        if (rules.Sum(r => r.Variants?.Count ?? 0) > MaxVariants)
            return L.T($"вариантов больше {MaxVariants}", $"more than {MaxVariants} variants");

        var seen = new Dictionary<string, (string replacement, int rule)>(StringComparer.Ordinal);
        for (int i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            var variants = rule.Variants ?? new();
            var replacement = rule.Replacement ?? "";
            var at = L.T($"правило {i + 1}", $"rule {i + 1}");
            if (variants.Count == 0) return L.T($"{at}: нет ни одного варианта", $"{at}: no variants");
            if ((rule.Note?.Length ?? 0) > MaxNoteLength)
                return L.T($"{at}: заметка длиннее {MaxNoteLength} знаков", $"{at}: note is longer than {MaxNoteLength} characters");
            if (replacement.Trim().Length == 0) return L.T($"{at}: пустая замена", $"{at}: empty replacement");
            if (HasControl(replacement)) return ControlProblem(at);
            if (MentionsReserved(replacement)) return ReservedProblem(at);
            if (replacement.Length > MaxReplacementLength)
                return L.T($"{at}: замена длиннее {MaxReplacementLength} знаков", $"{at}: replacement is longer than {MaxReplacementLength} characters");

            foreach (var raw in variants)
            {
                var normalized = NormalizeVariant(raw);
                if (normalized.Length == 0) return L.T($"{at}: пустой вариант", $"{at}: empty variant");
                if (normalized.Length > MaxVariantLength)
                    return L.T($"{at}: вариант длиннее {MaxVariantLength} знаков", $"{at}: variant is longer than {MaxVariantLength} characters");
                if (HasControl(normalized)) return ControlProblem(at);
                if (MentionsReserved(normalized)) return ReservedProblem(at);
                var key = Key(normalized);
                if (seen.TryGetValue(key, out var other) && other.replacement != replacement)
                {
                    var otherAt = L.T($"правило {other.rule + 1}", $"rule {other.rule + 1}");
                    return L.T($"вариант «{normalized}» заменяется и на «{other.replacement}» ({otherAt}), и на «{replacement}» ({at})",
                               $"variant “{normalized}” is mapped to both “{other.replacement}” ({otherAt}) and “{replacement}” ({at})");
                }
                seen[key] = (replacement, i);
            }
        }
        return null;
    }

    /// <summary>Compiled snapshot. Invalid rules are skipped, so a hand-edited broken entry never breaks dictation.</summary>
    public static Compiled Compile(IReadOnlyList<DictionaryRule> rules)
    {
        var byFirst = new Dictionary<char, List<Entry>>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        int order = 0;
        foreach (var rule in rules)
        {
            var replacement = rule.Replacement ?? "";
            if (replacement.Trim().Length == 0 || replacement.Length > MaxReplacementLength
                || HasControl(replacement) || MentionsReserved(replacement)) continue;
            foreach (var raw in rule.Variants ?? new())
            {
                var normalized = NormalizeVariant(raw);
                if (normalized.Length == 0 || normalized.Length > MaxVariantLength
                    || HasControl(normalized) || MentionsReserved(normalized)) continue;
                if (!used.Add(Key(normalized))) continue;
                var pattern = Pattern(normalized);
                if (pattern.Length == 0) continue;
                if (!byFirst.TryGetValue(pattern[0].Literal, out var list)) byFirst[pattern[0].Literal] = list = new();
                list.Add(new Entry(pattern, replacement, order++));
            }
        }
        foreach (var list in byFirst.Values)
            list.Sort((a, b) => a.Tokens.Length != b.Tokens.Length ? b.Tokens.Length.CompareTo(a.Tokens.Length) : a.Order.CompareTo(b.Order));
        return new Compiled(byFirst);
    }

    private static string ControlProblem(string at) =>
        L.T($"{at}: переносы строк и служебные символы в словаре нельзя", $"{at}: line breaks and control characters are not allowed in the dictionary");

    private static string ReservedProblem(string at) =>
        L.T($"{at}: слово «Писарь» занято, им вызывают Мозг. Словарь его не меняет", $"{at}: “Pisar” is reserved to call the Brain; the dictionary never changes it");

    private static string NormalizeVariant(string? variant) =>
        (variant ?? "").Normalize(NormalizationForm.FormC).Trim();

    private static bool MentionsReserved(string value) => ReservedWord().IsMatch(value);

    private static bool HasControl(string value)
    {
        foreach (var c in value)
        {
            if (char.IsControl(c)) return true;
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format) return true;
        }
        return false;
    }

    private static char Fold(char c) => char.ToUpperInvariant(c);

    private static bool IsGapChar(char c) => char.IsWhiteSpace(c) || c is '-' or '\u2010' or '\u2011';

    private static bool IsWordChar(char c)
    {
        if (char.IsLetterOrDigit(c)) return true;
        var cat = CharUnicodeInfo.GetUnicodeCategory(c);
        return cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
    }

    private static string Key(string normalized)
    {
        var pattern = Pattern(normalized);
        var sb = new StringBuilder(pattern.Length * 2);
        foreach (var token in pattern) sb.Append(token.Gap ? "\u001Fgap" : Fold(token.Literal).ToString());
        return sb.ToString();
    }

    internal readonly record struct Token(char Literal, bool Gap);

    /// <summary>A run of spaces/hyphens inside a variant is one gap; edge gaps are dropped.</summary>
    private static Token[] Pattern(string normalized)
    {
        var tokens = new List<Token>();
        foreach (var c in normalized)
        {
            if (IsGapChar(c))
            {
                if (tokens.Count > 0 && !tokens[^1].Gap) tokens.Add(new Token('\0', true));
            }
            else tokens.Add(new Token(Fold(c), false));
        }
        if (tokens.Count > 0 && tokens[^1].Gap) tokens.RemoveAt(tokens.Count - 1);
        return tokens.ToArray();
    }

    internal readonly record struct Entry(Token[] Tokens, string Replacement, int Order);

    public sealed class Compiled
    {
        private readonly Dictionary<char, List<Entry>> _byFirst;

        internal Compiled(Dictionary<char, List<Entry>> byFirst) => _byFirst = byFirst;

        public bool IsEmpty => _byFirst.Count == 0;

        /// <summary>One left-to-right pass: the longest variant whose word boundaries fit wins;
        /// replacement text is inserted literally and never matched again.</summary>
        public string Apply(string text)
        {
            if (_byFirst.Count == 0 || string.IsNullOrEmpty(text)) return text;
            var normalized = text.Normalize(NormalizationForm.FormC);
            var folded = new char[normalized.Length];
            for (int k = 0; k < folded.Length; k++) folded[k] = Fold(normalized[k]);

            var output = new StringBuilder(normalized.Length + 16);
            int i = 0;
            while (i < normalized.Length)
            {
                if (_byFirst.TryGetValue(folded[i], out var candidates))
                {
                    Entry? hit = null;
                    int hitEnd = 0;
                    foreach (var entry in candidates)
                    {
                        if (!Match(entry.Tokens, i, normalized, folded, out int end)) continue;
                        if (i > 0 && IsWordChar(normalized[i - 1])) continue;
                        if (end < normalized.Length && IsWordChar(normalized[end])) continue;
                        hit = entry;
                        hitEnd = end;
                        break;
                    }
                    if (hit != null)
                    {
                        output.Append(hit.Value.Replacement);
                        i = hitEnd;
                        continue;
                    }
                }
                output.Append(normalized[i]);
                i++;
            }
            return output.ToString();
        }

        private static bool Match(Token[] tokens, int start, string text, char[] folded, out int end)
        {
            int j = start;
            foreach (var token in tokens)
            {
                if (token.Gap)
                {
                    while (j < text.Length && IsGapChar(text[j])) j++;
                }
                else
                {
                    if (j >= text.Length || folded[j] != token.Literal) { end = start; return false; }
                    j++;
                }
            }
            end = j;
            return true;
        }
    }
}
