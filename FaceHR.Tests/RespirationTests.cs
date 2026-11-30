using FaceHR.Core;

namespace FaceHR.Tests;

public class RespirationTests
{
    /// <summary>
    /// Jedna klatka z pulsem 72/min i oddechem w zadanym tempie. Oddech zmienia odcień skóry,
    /// siłę i częstotliwość pulsu oraz lekko porusza twarzą — tak jak w prawdziwym pomiarze.
    /// </summary>
    private static (double R, double G, double B, double FaceY, double FaceWidth) Frame(
        double t, double? breathsPerMinute, Random random, double noise = 0.02)
    {
        double breathHz = (breathsPerMinute ?? 0) / 60;
        double breath = breathsPerMinute is null ? 0 : Math.Sin(2 * Math.PI * breathHz * t);
        // Faza pulsu z modulacją częstotliwości (arytmia oddechowa).
        double phase = 2 * Math.PI * 1.2 * t - (breathsPerMinute is null ? 0 : 0.05 / breathHz * Math.Cos(2 * Math.PI * breathHz * t));
        double pulse = 0.004 * Math.Sin(phase) * (1 + 0.3 * breath);
        return (
            180 * (1 + 0.33 * pulse + 0.0010 * breath) + noise * Gaussian(random),
            130 * (1 + 0.77 * pulse + 0.0030 * breath) + noise * Gaussian(random),
            110 * (1 + 0.53 * pulse + 0.0015 * breath) + noise * Gaussian(random),
            200 + 1.5 * breath + 0.1 * Gaussian(random),
            120 * (1 + 0.004 * breath) + 0.05 * Gaussian(random));
    }

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    private static RespirationEstimator Fed(double seconds, double? breathsPerMinute, bool withFace = true, int seed = 1)
    {
        var estimator = new RespirationEstimator();
        var random = new Random(seed);
        for (double t = 0; t < seconds; t += 1 / 30.0)
        {
            var f = Frame(t, breathsPerMinute, random);
            if (withFace) estimator.Add(t, f.R, f.G, f.B, f.FaceY, f.FaceWidth);
            else estimator.Add(t, f.R, f.G, f.B);
        }
        return estimator;
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(15)]
    [InlineData(20)]
    [InlineData(26)]
    public void Odczytuje_oddech_z_polaczonych_sygnalow(double breathsPerMinute)
    {
        RespirationResult? result = Fed(35, breathsPerMinute).Estimate();

        Assert.NotNull(result);
        Assert.True(result.Calm);
        Assert.NotNull(result.BreathsPerMinute);
        Assert.InRange(result.BreathsPerMinute.Value, breathsPerMinute - 1, breathsPerMinute + 1);
        Assert.InRange(result.Motion!.Value, breathsPerMinute - 1, breathsPerMinute + 1);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(18)]
    public void Dziala_takze_bez_polozenia_twarzy(double breathsPerMinute)
    {
        RespirationResult? result = Fed(35, breathsPerMinute, withFace: false).Estimate();

        Assert.NotNull(result);
        Assert.Null(result.Motion);
        Assert.NotNull(result.BreathsPerMinute);
        Assert.InRange(result.BreathsPerMinute.Value, breathsPerMinute - 1, breathsPerMinute + 1);
    }

    [Fact]
    public void Za_malo_danych_nie_daje_wyniku()
    {
        Assert.Null(Fed(20, 15).Estimate());
    }

    [Fact]
    public void Skok_koloru_od_ruchu_blokuje_odczyt()
    {
        var estimator = new RespirationEstimator();
        var random = new Random(3);
        for (double t = 0; t < 35; t += 1 / 30.0)
        {
            var f = Frame(t, 15, random);
            double jump = t > 20 ? 0.92 : 1; // głowa zmieniła położenie: kolor spada o 8%
            estimator.Add(t, f.R * jump, f.G * jump, f.B * jump, f.FaceY, f.FaceWidth);
        }

        RespirationResult? result = estimator.Estimate();

        Assert.NotNull(result);
        Assert.False(result.Calm);
        Assert.Null(result.BreathsPerMinute);
    }

    [Fact]
    public void Przerwa_w_danych_czysci_bufor()
    {
        RespirationEstimator estimator = Fed(35, 15);
        estimator.Add(40, 180, 130, 110);

        Assert.Equal(0, estimator.BufferedSeconds);
        Assert.Null(estimator.Estimate());
    }

    [Fact]
    public void Sesja_pokazuje_oddech_po_okolo_pol_minuty()
    {
        var session = new MeasurementSession();
        var random = new Random(5);
        SessionStatus? at20 = null, at45 = null;
        for (double t = 0; t < 45; t += 1 / 30.0)
        {
            var f = Frame(t, 12, random);
            SessionStatus status = session.Process(t, (f.R, f.G, f.B), (f.FaceY, f.FaceWidth));
            if (t < 20) at20 = status;
            at45 = status;
        }

        Assert.Null(at20!.BreathsPerMinute);
        Assert.NotNull(at45!.BreathsPerMinute);
        Assert.InRange(at45.BreathsPerMinute.Value, 11, 13);
        Assert.InRange(at45.Bpm!.Value, 70.5, 73.5);
    }
}

public class RespirationTrackerTests
{
    private static RespirationResult Reading(double? rate) => new(rate, rate, rate, rate, rate, 0.5, rate is not null, 30);

    [Fact]
    public void Wynik_pojawia_sie_gdy_cztery_z_pieciu_odczytow_sa_zgodne()
    {
        var tracker = new RespirationTracker();
        double[] rates = [15, 16, 24, 15, 14];

        for (int i = 0; i < 3; i++) tracker.Update(i * 2, Reading(rates[i]));
        Assert.Null(tracker.Current);

        tracker.Update(6, Reading(rates[3]));
        tracker.Update(8, Reading(rates[4]));
        Assert.Equal(15, tracker.Current);
    }

    [Fact]
    public void Rozrzucone_odczyty_nie_daja_wyniku()
    {
        var tracker = new RespirationTracker();
        double[] rates = [8, 15, 24, 11, 19, 7, 27];

        for (int i = 0; i < rates.Length; i++)
        {
            tracker.Update(i * 2, Reading(rates[i]));
            Assert.Null(tracker.Current);
        }
    }

    [Fact]
    public void Wynik_znika_po_kwadransie_sekund_bez_odczytu()
    {
        var tracker = new RespirationTracker();
        for (int i = 0; i < 5; i++) tracker.Update(i * 2, Reading(12));
        Assert.Equal(12, tracker.Current);

        tracker.Update(20, Reading(null));
        Assert.Equal(12, tracker.Current);

        tracker.Update(26, Reading(null));
        Assert.Null(tracker.Current);
    }

    [Fact]
    public void Reset_usuwa_wynik()
    {
        var tracker = new RespirationTracker();
        for (int i = 0; i < 5; i++) tracker.Update(i * 2, Reading(12));

        tracker.Reset();

        Assert.Null(tracker.Current);
    }
}
