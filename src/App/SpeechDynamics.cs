// Tells speech from a flat floor (silence, hum, a fan) before the take goes to the model.
// The model invents words ("Okay.") when fed steady noise, and absolute level is a poor test:
// a line-level receiver on a mic jack sits 50 dB down.

namespace GigaPisar.App;

internal static class SpeechDynamics
{
    // Short enough to fall between syllables: over 100 ms windows an even phrase without pauses
    // looks as flat as noise, and the take was dropped as silence (#31).
    private const int WindowsPerSecond = 50;

    // Steady noise measures 1.0-1.7 here, speech from 2.1 up even with a noisy room behind it.
    private const double MinRatio = 2;

    /// <summary>How far the loud moments of a take stand above its quiet ones; null when it is too short to judge.</summary>
    public static double? Ratio(float[] samples, int sampleRate)
    {
        int window = sampleRate / WindowsPerSecond;
        int n = samples.Length / window;
        if (n < 15) return null;   // under 0.3 s
        var rms = new double[n];
        for (int w = 0; w < n; w++)
        {
            double sum = 0;
            for (int i = w * window; i < (w + 1) * window; i++) sum += (double)samples[i] * samples[i];
            rms[w] = Math.Sqrt(sum / window);
        }
        Array.Sort(rms);
        double quiet = rms[n / 10] + 1e-7;
        double loud = rms[n * 95 / 100];   // near the top, ignoring one-off clicks
        return loud / quiet;
    }

    /// <summary>A take too short to judge counts as speech: a wrong "silence" verdict loses what the person said.</summary>
    public static bool IsSpeech(double? ratio) => ratio is not { } r || r > MinRatio;
}
