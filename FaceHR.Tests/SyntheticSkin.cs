using FaceHR.Core;

namespace FaceHR.Tests;

/// <summary>Generator sztucznego sygnału „koloru skóry” z kamerki.</summary>
internal sealed class SyntheticSkin
{
    /// <summary>Tętno do zasymulowania; null oznacza brak pulsu.</summary>
    public double? Bpm { get; init; }

    /// <summary>Względna amplituda pulsu (0,004 = 0,4% jasności).</summary>
    public double PulseAmplitude { get; init; } = 0.004;

    /// <summary>Odchylenie szumu dodawanego do każdego kanału.</summary>
    public double Noise { get; init; } = 0.1;

    /// <summary>Migotanie światła wspólne dla wszystkich kanałów: (BPM, względna amplituda).</summary>
    public (double Bpm, double Amplitude)? Flicker { get; init; }

    public double Fps { get; init; } = 30;

    public int Seed { get; init; } = 1234;

    /// <summary>Dodaje do estymatora klatki z podanego przedziału czasu.</summary>
    public void Feed(PulseEstimator estimator, double seconds, double startTime = 0)
    {
        var random = new Random(Seed);
        double t = startTime;
        while (t < startTime + seconds)
        {
            // Powolny dryf oświetlenia, jak przy automatycznej ekspozycji kamerki.
            double light = 1 + 0.05 * Math.Sin(2 * Math.PI * 0.1 * t) + 0.02 * Math.Sin(2 * Math.PI * 0.33 * t);
            if (Flicker is { } flicker)
                light += flicker.Amplitude * Math.Sin(2 * Math.PI * flicker.Bpm / 60 * t);

            double pulse = 0;
            if (Bpm is { } bpm)
            {
                double f = bpm / 60;
                pulse = PulseAmplitude * (Math.Sin(2 * Math.PI * f * t) + 0.3 * Math.Sin(4 * Math.PI * f * t));
            }

            // Proporcje pulsu w kanałach R:G:B typowe dla skóry — najsilniej w zielonym.
            double r = 180 * light * (1 + 0.33 * pulse) + Gaussian(random) * Noise;
            double g = 130 * light * (1 + 0.77 * pulse) + Gaussian(random) * Noise;
            double b = 110 * light * (1 + 0.53 * pulse) + Gaussian(random) * Noise;
            estimator.Add(t, r, g, b);

            // Kamerki nie dostarczają klatek idealnie równo.
            t += 1 / Fps + (random.NextDouble() - 0.5) * 0.006;
        }
    }

    private static double Gaussian(Random random)
    {
        double u1 = 1 - random.NextDouble();
        double u2 = random.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }
}
