using GigaPisar.App;
using Xunit;

namespace GigaPisar.Tests;

/// <summary>Dashes: a long dash never reaches the text field.</summary>
public class DashesTests
{
    [Theory]
    [InlineData("если я ничего не говорю — тишина да", "если я ничего не говорю, тишина да")]
    [InlineData("Он пришёл, — сказала она.", "Он пришёл, сказала она.")]
    [InlineData("— Привет, как дела?", "Привет, как дела?")]
    [InlineData("Да. — Нет.", "Да. Нет.")]
    [InlineData("с 5—10 часов", "с 5-10 часов")]
    [InlineData("слово —", "слово")]
    [InlineData("А – Б", "А, Б")]
    public void LongDashGoes(string said, string expected) =>
        Assert.Equal(expected, Dashes.Removed(said));

    [Theory]
    [InlineData("что-то - дефис")]
    [InlineData("Привет, как дела?")]
    [InlineData("")]
    public void HyphensAndPlainTextStay(string said) =>
        Assert.Equal(said, Dashes.Removed(said));
}
