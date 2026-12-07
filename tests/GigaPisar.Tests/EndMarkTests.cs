using GigaPisar.App;
using Xunit;

namespace GigaPisar.Tests;

/// <summary>EndMark: the person's own mark at the end of every dictation (#20).</summary>
public class EndMarkTests
{
    [Theory]
    [InlineData("проверь тесты", ";", "проверь тесты;")]
    [InlineData("Проверь тесты.", ";", "Проверь тесты;")]
    [InlineData("Проверь тесты?", ";", "Проверь тесты?;")]
    [InlineData("и так далее...", ";", "и так далее...;")]
    [InlineData("проверь тесты; ", ";", "проверь тесты;")]
    [InlineData("готово", " ; ", "готово;")]
    [InlineData("готово", "abcd", "готовоabc")]
    public void TheMarkEndsTheText(string text, string mark, string expected) =>
        Assert.Equal(expected, EndMark.Apply(text, mark));

    [Theory]
    [InlineData("Проверь тесты.", "")]
    [InlineData("Проверь тесты.", "  ")]
    [InlineData("Проверь тесты.", null)]
    public void NoMarkLeavesTheTextAlone(string text, string? mark) =>
        Assert.Equal(text, EndMark.Apply(text, mark));
}
