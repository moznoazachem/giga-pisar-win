using GigaPisar.App;
using Xunit;

namespace GigaPisar.Tests;

/// <summary>Replacement dictionary: matching semantics and validation (ported from the macOS test-dictionary.swift).</summary>
public class WordDictionaryTests
{
    private static WordDictionary.Compiled Dict(params (string[] variants, string replacement)[] rules) =>
        WordDictionary.Compile(rules.Select(r => new DictionaryRule { Variants = r.variants.ToList(), Replacement = r.replacement }).ToList());

    private static List<DictionaryRule> Rules(params (string[] variants, string replacement)[] rules) =>
        rules.Select(r => new DictionaryRule { Variants = r.variants.ToList(), Replacement = r.replacement }).ToList();

    [Fact]
    public void MatchesWholeWordsCaseInsensitively()
    {
        var d = Dict((["опен эй ай", "open ai"], "OpenAI"), (["кодекс"], "Codex"));

        Assert.Equal("Спроси OpenAI и Codex.", d.Apply("Спроси Опен Эй Ай и кодекс."));
        Assert.Equal("OpenAI", d.Apply("OPEN AI"));
        Assert.Equal("кодексы и Codex", d.Apply("кодексы и кодекс"));
        Assert.Equal("перекодекс", d.Apply("перекодекс"));
    }

    [Fact]
    public void NormalizesDecomposedInputAndKeepsYoDistinct()
    {
        Assert.Equal("Iodine есть", Dict((["йод"], "Iodine")).Apply("и\u0306од есть"));
        Assert.Equal("елка", Dict((["ёлка"], "Tree")).Apply("елка"));
        Assert.Equal("й Cat", Dict((["кот"], "Cat")).Apply("и\u0306 кот"));
    }

    [Fact]
    public void PicksLongestMatchAndNeverRescansReplacements()
    {
        var longest = Dict((["гига"], "Giga"), (["гига чат"], "GigaChat"));
        Assert.Equal("GigaChat и Giga", longest.Apply("гига чат и гига"));

        var cascade = Dict((["кот"], "собака"), (["собака"], "волк"));
        Assert.Equal("собака и волк", cascade.Apply("кот и собака"));

        var swap = Dict((["а1"], "б1"), (["б1"], "а1"));
        Assert.Equal("б1 а1", swap.Apply("а1 б1"));
    }

    [Fact]
    public void ReplacementIsLiteralAndSymbolsAtTheEdgesAreBoundaries()
    {
        var literal = Dict((["доллар один"], "$1 \\0"));
        Assert.Equal("$1 \\0", literal.Apply("доллар один"));

        var cpp = Dict((["си плюс плюс"], "C++"), (["C#"], "C♯"));
        Assert.Equal("на C++ и C♯.", cpp.Apply("на си плюс плюс и C#."));

        var snake = Dict((["foo"], "bar"));
        Assert.Equal("bar_bar bar-bar foobar", snake.Apply("foo_bar foo-bar foobar"));

        var src = Dict((["C++"], "Си++"));
        Assert.Equal("Си++ C++17 XC++ (Си++) Си++/C#", src.Apply("C++ C++17 XC++ (C++) C++/C#"));

        var sharp = Dict((["C#"], "X"));
        Assert.Equal("C#developer X X.", sharp.Apply("C#developer C# C#."));
    }

    [Fact]
    public void FallsBackToShorterVariantWhenLongerFailsTheWordBoundary()
    {
        var d = Dict((["нью йорк"], "New York"), (["нью"], "New"));
        Assert.Equal("New йоркский", d.Apply("нью йоркский"));
        Assert.Equal("ничего общего", d.Apply("ничего общего"));
    }

    [Fact]
    public void FoldsCasePerCharacter()
    {
        var d = Dict((["Straße"], "Street"));
        Assert.Equal("Street strasse STRASSE", d.Apply("straße strasse STRASSE"));
    }

    [Fact]
    public void GapInsideVariantMatchesSpaceHyphenOrNothing()
    {
        var d = Dict((["гит хаб"], "GitHub"), (["кот"], "Cat"));
        Assert.Equal("GitHub GitHub GitHub", d.Apply("гитхаб гит-хаб гит хаб"));
        Assert.Equal("к от", d.Apply("к от"));
    }

    [Fact]
    public void SplitVariantsTrimsAndDropsBlanks()
    {
        Assert.Equal(["опен эй ай", "open ai"], WordDictionary.SplitVariants(" опен эй ай, open ai ,, "));
        Assert.Equal("a, b", WordDictionary.FormatVariants(["a", "b"]));
        Assert.Empty(WordDictionary.SplitVariants(null));
    }

    [Fact]
    public void ValidateRejectsBrokenRules()
    {
        Assert.Null(WordDictionary.Validate(Rules((["опен эй ай", "open ai"], "OpenAI"))));
        Assert.NotNull(WordDictionary.Validate(Rules(([], "X"))));
        Assert.NotNull(WordDictionary.Validate(Rules((["  "], "X"))));
        Assert.NotNull(WordDictionary.Validate(Rules((["a"], ""))));
        Assert.NotNull(WordDictionary.Validate(Rules((["a"], "b\nc"))));
        Assert.NotNull(WordDictionary.Validate(Rules((["a"], new string('x', WordDictionary.MaxReplacementLength + 1)))));
        Assert.NotNull(WordDictionary.Validate(Rules((["a"], "Писарь"))));
        Assert.NotNull(WordDictionary.Validate(Rules((["писарь"], "X"))));
        Assert.NotNull(WordDictionary.Validate(Rules((["кот"], "A"), (["КОТ"], "B"))));
        Assert.Null(WordDictionary.Validate(Rules((["кот"], "A"), (["КОТ"], "A"))));
    }

    [Fact]
    public void CompileSkipsBrokenRulesAndDropsDuplicates()
    {
        var rules = Rules((["кот"], "Cat"), (["КОТ"], "Dog"), (["пёс"], ""), (["пёс"], "Писарь"), (["пёс"], "Dog"));
        var d = WordDictionary.Compile(rules);
        Assert.Equal("Cat Dog", d.Apply("кот пёс"));
        Assert.True(WordDictionary.Compile(Array.Empty<DictionaryRule>()).IsEmpty);
    }
}
