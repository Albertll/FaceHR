using FaceHR.Core;

namespace FaceHR.Tests;

public class PulseRidgeTrackerTests
{
    /// <summary>Sztuczny kolor skóry z tętnem zmiennym w czasie (null = bez pulsu) i szumem na każdym kanale.</summary>
    private static List<RgbSample> Samples(double seconds, Func<double, double>? bpmAt, double noise, int seed)
    {
        var random = new Random(seed);
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

        var samples = new List<RgbSample>();
        double phase = 0;
        for (int i = 0; i < seconds * 30; i++)
        {
            double t = i / 30.0;
            double pulse = 0;
            if (bpmAt is not null)
            {
                phase += 2 * Math.PI * bpmAt(t) / 60 / 30;
                pulse = 0.004 * Math.Sin(phase);
            }
            double light = 1 + 0.03 * Math.Sin(2 * Math.PI * 0.1 * t);
            samples.Add(new RgbSample(
                t,
                180 * light * (1 + 0.33 * pulse) + noise * Gauss(),
                130 * light * (1 + 0.77 * pulse) + noise * Gauss(),
                110 * light * (1 + 0.53 * pulse) + noise * Gauss()));
        }
        return samples;
    }

    private static List<(ReplayPoint Point, RidgeReading? Reading)> Track(List<RgbSample> samples)
    {
        var tracker = new PulseRidgeTracker();
        return SessionLog.Replay(samples).Select(p => (p, tracker.Update(p.Time, p.Result))).ToList();
    }

    [Fact]
    public void Estymacja_podaje_widmo_pasma_unormowane_do_sredniej_jeden()
    {
        PulseResult result = SessionLog.Replay(Samples(15, _ => 72, 0.1, 1))[^1].Result;

        Assert.NotNull(result.BandSpectrum);
        Assert.Equal(1.0, result.BandSpectrum.Average(), 6);
        // Najwyższy prążek leży przy znalezionym tętnie i wyraźnie wystaje ponad średnią.
        int peak = Array.IndexOf(result.BandSpectrum, result.BandSpectrum.Max());
        Assert.InRange(result.BandStartBpm + peak * result.BandStepBpm, result.Bpm - 0.5, result.Bpm + 0.5);
        Assert.True(result.BandSpectrum[peak] > 10);
        Assert.InRange(result.BandStartBpm, 42, 42.3);
    }

    [Fact]
    public void Staly_puls_jest_sledzony_pewnie_i_z_trzysekundowym_opoznieniem()
    {
        var tracked = Track(Samples(40, _ => 72, 0.1, 2));

        // Pierwsze 19 kroków to zbieranie ścieżki.
        Assert.All(tracked.Take(19), t => Assert.Null(t.Reading));
        Assert.All(tracked.Skip(19), t =>
        {
            Assert.NotNull(t.Reading);
            Assert.True(t.Reading.IsConfident, $"siła {t.Reading.Strength:F1}");
            Assert.InRange(t.Reading.Bpm, 70.5, 73.5);
            Assert.InRange(t.Reading.DelaySeconds, 2.9, 3.2);
        });
    }

    [Fact]
    public void Sciezka_podaza_za_powoli_zmieniajacym_sie_tetnem()
    {
        // Tętno rośnie z 66 do 84 w ciągu minuty.
        static double Truth(double t) => 66 + 18 * Math.Clamp(t / 60, 0, 1);
        var tracked = Track(Samples(60, Truth, 0.1, 3));

        var readings = tracked.Where(t => t.Reading is not null).ToList();
        Assert.True(readings.Count > 60);
        Assert.All(readings, t =>
        {
            // Odczyt dotyczy środka okna sprzed opóźnienia.
            double moment = t.Point.Time - t.Reading!.DelaySeconds - t.Point.Result.WindowSeconds / 2;
            Assert.InRange(t.Reading.Bpm, Truth(moment) - 3, Truth(moment) + 3);
            Assert.True(t.Reading.IsConfident);
        });
    }

    [Fact]
    public void Na_samym_szumie_sciezka_rzadko_jest_pewna()
    {
        int confident = 0, all = 0;
        for (int seed = 0; seed < 6; seed++)
        {
            foreach (var (_, reading) in Track(Samples(120, null, 0.5, 100 + seed)))
            {
                if (reading is null) continue;
                all++;
                if (reading.IsConfident) confident++;
            }
        }

        Assert.True(all > 1000);
        Assert.True(confident < 0.15 * all, $"pewnych {confident} z {all}");
    }

    [Fact]
    public void Brak_estymacji_i_przerwa_w_danych_zaczynaja_sledzenie_od_nowa()
    {
        List<ReplayPoint> points = SessionLog.Replay(Samples(30, _ => 72, 0.1, 4));
        var tracker = new PulseRidgeTracker();
        RidgeReading? last = null;
        foreach (ReplayPoint p in points) last = tracker.Update(p.Time, p.Result);
        Assert.NotNull(last);

        // Brak twarzy (null) kasuje ścieżkę.
        Assert.Null(tracker.Update(points[^1].Time + 0.5, null));
        Assert.Null(tracker.Update(points[^1].Time + 1.0, points[^1].Result));

        // Długa przerwa między krokami też.
        var second = new PulseRidgeTracker();
        foreach (ReplayPoint p in points) last = second.Update(p.Time, p.Result);
        Assert.NotNull(last);
        Assert.Null(second.Update(points[^1].Time + 5, points[^1].Result));
    }
}
