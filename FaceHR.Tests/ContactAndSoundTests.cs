using FaceHR.Core;

namespace FaceHR.Tests;

/// <summary>Pomiar z palca przyłożonego do obiektywu.</summary>
public class ContactPulseTests
{
    private static PulseEstimator Fed(Func<double, (double R, double G, double B)> color, double seconds = 15)
    {
        var estimator = new PulseEstimator(new PulseEstimatorOptions { Source = PulseSignalSource.Contact });
        var random = new Random(4);
        for (double t = 0; t < seconds; t += 1 / 30.0 + (random.NextDouble() - 0.5) * 0.004)
        {
            var (r, g, b) = color(t);
            estimator.Add(t, r + 0.2 * (random.NextDouble() - 0.5), g + 0.2 * (random.NextDouble() - 0.5), b + 0.2 * (random.NextDouble() - 0.5));
        }
        return estimator;
    }

    [Theory]
    [InlineData(55)]
    [InlineData(72)]
    [InlineData(120)]
    public void Odczytuje_tetno_z_jasnosci_czerwonego_kanalu(double bpm)
    {
        // Typowy obraz palca z latarką: jasna czerwień pulsująca o ok. 1%.
        PulseResult? result = Fed(t => (200 * (1 - 0.01 * Math.Sin(2 * Math.PI * bpm / 60 * t)), 20, 10)).Estimate();

        Assert.NotNull(result);
        Assert.InRange(result.Bpm, bpm - 1.5, bpm + 1.5);
        Assert.True(result.IsReliable, $"SNR = {result.SnrDb:F1} dB");
    }

    [Fact]
    public void Przy_przeswietlonej_czerwieni_korzysta_z_zielonego()
    {
        PulseResult? result = Fed(t => (255, 40 * (1 - 0.02 * Math.Sin(2 * Math.PI * 1.2 * t)), 5)).Estimate();

        Assert.NotNull(result);
        Assert.InRange(result.Bpm, 70.5, 73.5);
        Assert.True(result.IsReliable);
    }

    [Theory]
    [InlineData(200, 30, 20, true)]    // palec z latarką
    [InlineData(60, 12, 10, true)]     // palec bez latarki, jasny pokój
    [InlineData(160, 130, 110, false)] // twarz albo ściana
    [InlineData(10, 3, 3, false)]      // za ciemno
    public void Rozpoznaje_palec_po_kolorze(double r, double g, double b, bool expected)
    {
        Assert.Equal(expected, YuvSkinSampler.LooksLikeFinger((r, g, b)));
    }

    [Fact]
    public void Sesja_dla_palca_nie_liczy_oddechu()
    {
        var session = new MeasurementSession(
            new PulseEstimatorOptions { Source = PulseSignalSource.Contact }, measureRespiration: false);
        SessionStatus? status = null;
        for (double t = 0; t < 40; t += 1 / 30.0)
            status = session.Process(t, (200 * (1 - 0.01 * Math.Sin(2 * Math.PI * 1.2 * t)), 20, 10));

        Assert.Equal(MeasurementState.Measuring, status!.State);
        Assert.InRange(status.Bpm!.Value, 70.5, 73.5);
        Assert.Null(status.Respiration);
        Assert.Null(status.BreathsPerMinute);
    }

    [Fact]
    public void Srednia_z_calego_obszaru_nie_pomija_pikseli_spoza_progow_skory()
    {
        // Mocna czerwień palca z latarką (Cr = 230) leży poza progami skóry dobranymi dla twarzy.
        const int width = 32, height = 32;
        var y = Enumerable.Repeat((byte)90, width * height).ToArray();
        var u = Enumerable.Repeat((byte)100, width * height / 4).ToArray();
        var v = Enumerable.Repeat((byte)230, width * height / 4).ToArray();

        bool ok = YuvSkinSampler.TryMean(y, width, u, v, width / 2, 1, width, height,
            new PixelRect(0, 0, width, height), out var color);

        Assert.True(ok);
        var expected = YuvSkinSampler.ToRgb(90, 100, 230);
        Assert.Equal(expected.R, color.R, 6);
        Assert.Equal(expected.G, color.G, 6);
        Assert.True(YuvSkinSampler.LooksLikeFinger(color));
    }
}

/// <summary>Pomiar z dźwięku serca.</summary>
public class SoundPulseTests
{
    private const int SampleRate = 8000;

    /// <summary>
    /// Sztuczne tony serca: dwa krótkie niskie stuknięcia na uderzenie (pierwszy ton głośniejszy)
    /// plus szum. bpm = null daje sam szum.
    /// </summary>
    private static short[] HeartSound(double? bpm, double seconds, int seed = 1, double noise = 0.01)
    {
        var random = new Random(seed);
        int n = (int)(seconds * SampleRate);
        var samples = new short[n];
        double period = bpm is { } rate ? 60 / rate : double.PositiveInfinity;
        double secondTone = Math.Min(0.30, 0.4 * period);
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double value = noise * Gaussian(random);
            if (bpm is not null)
            {
                double phase = t % period;
                value += 0.20 * Burst(phase, 50, 0.020) + 0.20 * Burst(phase - period, 50, 0.020);
                value += 0.12 * Burst(phase - secondTone, 70, 0.015);
            }
            samples[i] = (short)Math.Clamp(value * 32767, short.MinValue, short.MaxValue);
        }
        return samples;
    }

    private static double Burst(double t, double hz, double width) =>
        Math.Exp(-t * t / (width * width)) * Math.Sin(2 * Math.PI * hz * t);

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    [Theory]
    [InlineData(48)]
    [InlineData(60)]
    [InlineData(75)]
    [InlineData(100)]
    [InlineData(115)]
    public void Odczytuje_tetno_z_tonow_serca(double bpm)
    {
        var estimator = new SoundPulseEstimator(SampleRate);
        estimator.Add(HeartSound(bpm, 12));

        SoundPulseResult? result = estimator.Estimate();

        Assert.NotNull(result);
        Assert.InRange(result.Bpm, bpm - 2, bpm + 2);
        Assert.True(result.IsReliable, $"siła okresowości = {result.Strength:F2}");
    }

    [Fact]
    public void Dwa_rownie_glosne_tony_w_rownych_odstepach_nie_podwajaja_tetna()
    {
        // Tętno 80/min, ale oba tony są jednakowo głośne i wypadają dokładnie co pół uderzenia —
        // najsilniejsza okresowość odpowiada wtedy 160/min.
        const double period = 0.75;
        var random = new Random(2);
        var samples = new short[SampleRate * 12];
        for (int i = 0; i < samples.Length; i++)
        {
            double phase = ((double)i / SampleRate) % period;
            double value = 0.01 * Gaussian(random)
                + 0.2 * Burst(phase, 50, 0.02) + 0.2 * Burst(phase - period, 50, 0.02)
                + 0.19 * Burst(phase - period / 2, 60, 0.02);
            samples[i] = (short)(value * 32767);
        }
        var estimator = new SoundPulseEstimator(SampleRate);
        estimator.Add(samples);

        SoundPulseResult? result = estimator.Estimate();

        Assert.NotNull(result);
        Assert.InRange(result.Bpm, 78, 82);
    }

    [Fact]
    public void Znane_ograniczenie_tetno_powyzej_120_jest_pokazywane_jako_polowa()
    {
        // Przy pomiarze w spoczynku to rzadki przypadek; ceną za brak podwajania
        // jest to, że prawdziwe 140/min wychodzi jako 70/min.
        var estimator = new SoundPulseEstimator(SampleRate);
        estimator.Add(HeartSound(140, 12));

        SoundPulseResult? result = estimator.Estimate();

        Assert.NotNull(result);
        Assert.InRange(result.Bpm, 68, 72);
    }

    [Fact]
    public void W_trybie_po_wysilku_szybkie_tetno_nie_jest_dzielone()
    {
        var estimator = new SoundPulseEstimator(SampleRate) { AllowHighRates = true };
        estimator.Add(HeartSound(140, 12));

        SoundPulseResult? result = estimator.Estimate();

        Assert.NotNull(result);
        Assert.InRange(result.Bpm, 138, 142);
    }

    [Fact]
    public void Dziala_takze_przy_typowej_czestotliwosci_mikrofonu()
    {
        // 44,1 kHz zamiast 8 kHz: ten sam dźwięk, gęściej próbkowany.
        const int rate = 44100;
        var samples = new short[rate * 12];
        for (int i = 0; i < samples.Length; i++)
        {
            double phase = ((double)i / rate) % 0.8;
            double value = 0.2 * Burst(phase, 50, 0.02) + 0.2 * Burst(phase - 0.8, 50, 0.02) + 0.12 * Burst(phase - 0.3, 70, 0.015);
            samples[i] = (short)(value * 32767);
        }
        var estimator = new SoundPulseEstimator(rate);
        estimator.Add(samples);

        SoundPulseResult? result = estimator.Estimate();

        Assert.NotNull(result);
        Assert.InRange(result.Bpm, 73, 77);
    }

    [Fact]
    public void Sam_szum_nie_jest_uznawany_za_tetno()
    {
        int reliable = 0;
        for (int seed = 1; seed <= 40; seed++)
        {
            var estimator = new SoundPulseEstimator(SampleRate);
            estimator.Add(HeartSound(null, 12, seed, noise: 0.05));
            if (estimator.Estimate() is { IsReliable: true }) reliable++;
        }

        Assert.Equal(0, reliable);
    }

    [Fact]
    public void Cisza_nie_daje_wyniku()
    {
        var estimator = new SoundPulseEstimator(SampleRate);
        estimator.Add(new short[SampleRate * 12]);

        Assert.Null(estimator.Estimate());
    }

    [Fact]
    public void Za_malo_dzwieku_nie_daje_wyniku()
    {
        var estimator = new SoundPulseEstimator(SampleRate);
        estimator.Add(HeartSound(72, 3));

        Assert.Null(estimator.Estimate());
    }

    [Fact]
    public void Pomiar_dochodzi_do_stabilnego_odczytu_z_porcji_dzwieku()
    {
        var measurement = new SoundMeasurement(SampleRate);
        short[] sound = HeartSound(72, 14);
        SoundStatus? last = null;
        for (int offset = 0; offset + 800 <= sound.Length; offset += 800)
        {
            if (measurement.Add(sound.AsSpan(offset, 800)) is { } status) last = status;
        }

        Assert.NotNull(last);
        Assert.Equal(MeasurementState.Measuring, last.State);
        Assert.InRange(last.Bpm!.Value, 70, 74);
        Assert.InRange(measurement.Time, 13.9, 14.1);
    }

    [Fact]
    public void Cyfrowa_cisza_jest_zglaszana_jako_brak_sygnalu()
    {
        var measurement = new SoundMeasurement(SampleRate);
        SoundStatus? last = null;
        for (int i = 0; i < 20; i++)
        {
            if (measurement.Add(new short[4000]) is { } status) last = status;
        }

        Assert.NotNull(last);
        Assert.Equal(MeasurementState.NoFace, last.State);
        Assert.Null(last.Bpm);
    }
}
