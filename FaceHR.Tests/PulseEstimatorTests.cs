using FaceHR.Core;

namespace FaceHR.Tests;

public class PulseEstimatorTests
{
    [Theory]
    [InlineData(48)]
    [InlineData(63)]
    [InlineData(72)]
    [InlineData(95)]
    [InlineData(130)]
    [InlineData(165)]
    public void Odczytuje_tetno_z_sygnalu_syntetycznego(double bpm)
    {
        var estimator = new PulseEstimator();
        new SyntheticSkin { Bpm = bpm }.Feed(estimator, seconds: 20);

        PulseResult? result = estimator.Estimate();

        Assert.NotNull(result);
        Assert.InRange(result.Bpm, bpm - 1.5, bpm + 1.5);
        Assert.True(result.IsReliable, $"SNR = {result.SnrDb:F1} dB");
    }

    [Fact]
    public void Odczytuje_tetno_juz_po_minimalnym_oknie()
    {
        var estimator = new PulseEstimator();
        new SyntheticSkin { Bpm = 72 }.Feed(estimator, seconds: 6.5);

        PulseResult? result = estimator.Estimate();

        Assert.NotNull(result);
        Assert.InRange(result.Bpm, 69, 75);
    }

    [Fact]
    public void Migotanie_swiatla_w_pasmie_tetna_nie_myli_estymatora()
    {
        // Zakłócenie jasności 90/min jest 5 razy silniejsze od pulsu 66/min.
        var estimator = new PulseEstimator();
        new SyntheticSkin { Bpm = 66, Flicker = (90, 0.02) }.Feed(estimator, seconds: 20);

        PulseResult? result = estimator.Estimate();

        Assert.NotNull(result);
        Assert.InRange(result.Bpm, 64.5, 67.5);
    }

    [Theory]
    [InlineData(6.2)]
    [InlineData(8.0)]
    [InlineData(10.0)]
    [InlineData(12.5)]
    public void Sam_szum_rzadko_jest_uznawany_za_wiarygodny(double seconds)
    {
        const int runs = 400;
        int falsePositives = 0;
        for (int seed = 1; seed <= runs; seed++)
        {
            var estimator = new PulseEstimator();
            new SyntheticSkin { Bpm = null, Seed = seed }.Feed(estimator, seconds);
            if (estimator.Estimate()!.IsReliable) falsePositives++;
        }

        Assert.True(falsePositives <= runs * 0.02, $"Fałszywe odczyty: {falsePositives}/{runs}");
    }

    [Fact]
    public void Slaby_puls_jest_wykrywany_w_pelnym_oknie()
    {
        // Amplituda 0,2% jasności — o połowę słabsza od typowej.
        const int runs = 100;
        int detected = 0;
        for (int seed = 1; seed <= runs; seed++)
        {
            var estimator = new PulseEstimator();
            new SyntheticSkin { Bpm = 72, PulseAmplitude = 0.002, Seed = seed }.Feed(estimator, seconds: 13);
            PulseResult result = estimator.Estimate()!;
            if (result.IsReliable && Math.Abs(result.Bpm - 72) < 2) detected++;
        }

        Assert.True(detected >= runs * 0.9, $"Wykryto: {detected}/{runs}");
    }

    [Fact]
    public void Za_malo_danych_nie_daje_wyniku()
    {
        var estimator = new PulseEstimator();
        new SyntheticSkin { Bpm = 72 }.Feed(estimator, seconds: 3);

        Assert.Null(estimator.Estimate());
    }

    [Fact]
    public void Przerwa_w_danych_czysci_bufor()
    {
        var estimator = new PulseEstimator();
        var skin = new SyntheticSkin { Bpm = 72 };
        skin.Feed(estimator, seconds: 10);
        Assert.NotNull(estimator.Estimate());

        skin.Feed(estimator, seconds: 2, startTime: 15);

        Assert.InRange(estimator.BufferedSeconds, 1.5, 2.5);
        Assert.Null(estimator.Estimate());
    }

    [Fact]
    public void Bufor_nie_rosnie_ponad_okno_analizy()
    {
        var estimator = new PulseEstimator();
        new SyntheticSkin { Bpm = 72 }.Feed(estimator, seconds: 60);

        Assert.InRange(estimator.BufferedSeconds, 11.5, 12.1);
    }
}

public class BpmSmootherTests
{
    [Fact]
    public void Mediana_odrzuca_pojedynczy_blad()
    {
        var smoother = new BpmSmoother(5);
        smoother.Add(70);
        smoother.Add(71);
        smoother.Add(140);
        smoother.Add(72);

        Assert.Equal(72, smoother.Add(72));
        Assert.Equal(72, smoother.Current);
    }

    [Fact]
    public void Wynik_pojawia_sie_dopiero_po_kilku_odczytach()
    {
        var smoother = new BpmSmoother(capacity: 7, minCount: 3);

        smoother.Add(70);
        smoother.Add(72);
        Assert.Null(smoother.Current);

        smoother.Add(71);
        Assert.Equal(71, smoother.Current);
    }

    [Fact]
    public void Reset_usuwa_historie()
    {
        var smoother = new BpmSmoother(minCount: 1);
        smoother.Add(80);
        smoother.Reset();

        Assert.Null(smoother.Current);
        Assert.Equal(60, smoother.Add(60));
        Assert.Equal(60, smoother.Current);
    }
}
