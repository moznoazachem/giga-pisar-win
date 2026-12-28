using GigaPisar.App;
using Xunit;

namespace GigaPisar.Tests;

public class SpeechDynamicsTests
{
    private const int Rate = 16000;

    private static float[] Take(double seconds, Func<double, double> level, bool hum = false)
    {
        var random = new Random(1);
        var samples = new float[(int)(seconds * Rate)];
        for (int i = 0; i < samples.Length; i++)
        {
            double t = i / (double)Rate;
            double wave = hum ? Math.Sin(2 * Math.PI * 50 * t) : random.NextDouble() * 2 - 1;
            samples[i] = (float)(level(t) * wave);
        }
        return samples;
    }

    private static bool IsSpeech(float[] samples) => SpeechDynamics.IsSpeech(SpeechDynamics.Ratio(samples, Rate));

    // Five syllables a second and not a single pause: every 100 ms window holds much the same energy (#31).
    [Theory]
    [InlineData(1.5)]
    [InlineData(3)]
    public void EvenSpeechWithoutPausesIsNotSilence(double seconds) =>
        Assert.True(IsSpeech(Take(seconds, t => 0.06 * (0.15 + 0.85 * Math.Pow(Math.Sin(Math.PI * 5 * t), 2)))));

    [Fact]
    public void QuietSpeechIsJudgedByShapeNotLevel() =>
        Assert.True(IsSpeech(Take(2, t => 0.0005 * (0.15 + 0.85 * Math.Pow(Math.Sin(Math.PI * 5 * t), 2)))));

    [Theory]
    [InlineData(0.001)]
    [InlineData(0.08)]
    [InlineData(0.5)]
    public void SteadyNoiseIsSilenceAtAnyLevel(double level) => Assert.False(IsSpeech(Take(3, _ => level)));

    [Fact]
    public void HumIsSilence() => Assert.False(IsSpeech(Take(3, _ => 0.1, hum: true)));

    [Fact]
    public void DigitalSilenceIsSilence() => Assert.False(IsSpeech(new float[Rate * 2]));

    [Fact]
    public void ShortTakeIsLeftToTheModel() => Assert.True(IsSpeech(Take(0.25, _ => 0.1)));
}
