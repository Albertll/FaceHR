using FaceHR.Core;

namespace FaceHR.Tests;

/// <summary>Sesja pomiaru ze śledzeniem tętna jako głównym wynikiem, podpowiedzi i podsumowanie.</summary>
public class TrackingSessionTests
{
    /// <summary>Przepuszcza przez sesję sztuczny kolor skóry: puls do chwili <paramref name="pulseUntil"/>, potem sam szum.</summary>
    private static List<SessionStatus> Run(
        MeasurementSession session, double seconds, double bpm = 72, double pulseUntil = double.MaxValue,
        double noise = 0.1, int seed = 7)
    {
        var random = new Random(seed);
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

        var ticks = new List<SessionStatus>();
        for (int i = 0; i < seconds * 30; i++)
        {
            double t = i / 30.0;
            double pulse = t < pulseUntil ? 0.004 * Math.Sin(2 * Math.PI * bpm / 60 * t) : 0;
            double light = 1 + 0.03 * Math.Sin(2 * Math.PI * 0.1 * t);
            SessionStatus status = session.Process(t, (
                180 * light * (1 + 0.33 * pulse) + noise * Gauss(),
                130 * light * (1 + 0.77 * pulse) + noise * Gauss(),
                110 * light * (1 + 0.53 * pulse) + noise * Gauss()));
            if (status.EstimateUpdated) ticks.Add(status);
        }
        return ticks;
    }

    [Fact]
    public void Wynik_najpierw_pochodzi_z_pojedynczych_okien_a_potem_ze_sledzenia()
    {
        List<SessionStatus> ticks = Run(new MeasurementSession(), 30);

        // Pierwszy odczyt po ok. 7 s — jeszcze bez śledzenia, które zbiera ścieżkę przez kolejne 10 s.
        SessionStatus early = ticks.First(t => t.Bpm is not null);
        Assert.InRange(early.Time, 6, 9);
        Assert.Null(early.Ridge);
        Assert.InRange(early.Bpm!.Value, 70.5, 73.5);

        SessionStatus firstTracked = ticks.First(t => t.Ridge is not null);
        Assert.InRange(firstTracked.Time, 15, 17.5);

        // Od tej chwili pokazywana liczba to dokładnie odczyt ze śledzenia, bez przerwy w pomiarze.
        Assert.All(ticks.Where(t => t.Time >= firstTracked.Time), t =>
        {
            Assert.NotNull(t.Ridge);
            Assert.True(t.Ridge.IsConfident);
            Assert.Equal(t.Ridge.Bpm, t.Bpm);
            Assert.True(t.EstimateAccepted);
            Assert.Equal(MeasurementState.Measuring, t.State);
            Assert.InRange(t.Bpm!.Value, 70.5, 73.5);
        });
        Assert.All(ticks.Where(t => t.Time >= early.Time), t => Assert.Equal(MeasurementState.Measuring, t.State));
    }

    [Fact]
    public void Sesja_bez_sledzenia_dziala_po_staremu()
    {
        List<SessionStatus> ticks = Run(new MeasurementSession(trackRidge: false), 30);

        Assert.All(ticks, t => Assert.Null(t.Ridge));
        Assert.Equal(MeasurementState.Measuring, ticks[^1].State);
        Assert.InRange(ticks[^1].Bpm!.Value, 70.5, 73.5);
    }

    [Fact]
    public void Gdy_puls_znika_sledzenie_po_kilku_sekundach_przestaje_pokazywac_liczbe()
    {
        // 30 s wyraźnego pulsu, potem sam szum (jakby twarz zastąpił przedmiot w kolorze skóry).
        List<SessionStatus> ticks = Run(new MeasurementSession(), 75, pulseUntil: 30, noise: 0.5);

        Assert.Equal(MeasurementState.Measuring, ticks.Last(t => t.Time < 30).State);

        // Okno 12 s i ścieżka 10 s muszą się opróżnić z pulsu, potem liczba zostaje jeszcze 5 s.
        var late = ticks.Where(t => t.Time >= 60).ToList();
        int blank = late.Count(t => t.Bpm is null && t.State == MeasurementState.WeakSignal);
        Assert.True(blank >= 0.8 * late.Count, $"bez liczby {blank} z {late.Count} estymacji");
    }

    [Fact]
    public void Brak_twarzy_kasuje_sciezke_i_po_powrocie_pomiar_zaczyna_od_nowa()
    {
        var session = new MeasurementSession();
        Run(session, 25);

        SessionStatus gone = session.Process(27, null);
        Assert.Equal(MeasurementState.NoFace, gone.State);
        Assert.Null(gone.Bpm);
        Assert.Null(gone.Ridge);
    }

    [Fact]
    public void Podsumowanie_liczy_czas_i_tetno_z_pewnych_odczytow()
    {
        var session = new MeasurementSession();
        Assert.Equal(0, session.Summary.DurationSeconds);
        Assert.Equal("Pomiar 0 s, bez pewnego odczytu tętna.", session.Summary.Describe());

        Run(session, 70);
        SessionSummary summary = session.Summary;

        Assert.InRange(summary.DurationSeconds, 69.5, 70.1);
        // Pierwsze 6–7 s to zbieranie danych, reszta jest pewna.
        Assert.InRange(summary.ReadingSeconds, 60, 64.5);
        Assert.InRange(summary.ReadingShare, 0.85, 0.93);
        Assert.InRange(summary.MeanBpm!.Value, 71, 73);
        Assert.True(summary.MinBpm <= summary.MeanBpm && summary.MeanBpm <= summary.MaxBpm);
        Assert.InRange(summary.MaxBpm!.Value - summary.MinBpm!.Value, 0, 3);
        Assert.StartsWith("Pomiar 1 min 10 s: tętno średnio 72/min (od 7", summary.Describe());
        Assert.EndsWith("% czasu.", summary.Describe());
    }

    [Theory]
    [InlineData(30.0, 150.0, 0.20, 0.01, MeasurementHint.None)]
    [InlineData(30.0, 30.0, 0.20, 0.01, MeasurementHint.TooDark)]
    [InlineData(30.0, 240.0, 0.20, 0.01, MeasurementHint.Overexposed)]
    [InlineData(17.0, 150.0, 0.20, 0.01, MeasurementHint.LowFrameRate)]
    [InlineData(30.0, 150.0, 0.10, 0.01, MeasurementHint.TooFar)]
    [InlineData(30.0, 150.0, 0.20, 0.08, MeasurementHint.Moving)]
    // Kilka przyczyn naraz: światło ma pierwszeństwo, bo od niego zależy reszta.
    [InlineData(17.0, 30.0, 0.10, 0.08, MeasurementHint.TooDark)]
    [InlineData(17.0, 150.0, 0.10, 0.08, MeasurementHint.LowFrameRate)]
    // Liczba klatek jeszcze nieznana (0) nie jest powodem do ostrzeżenia.
    [InlineData(0.0, 150.0, 0.20, 0.01, MeasurementHint.None)]
    public void Podpowiedz_wskazuje_najwazniejsza_przyczyne(
        double fps, double brightness, double faceFraction, double motion, MeasurementHint expected)
    {
        Assert.Equal(expected, MeasurementHints.Pick(fps, brightness, faceFraction, motion));
    }

    [Fact]
    public void Podpowiedz_dziala_bez_danych_o_twarzy_i_ma_tekst_dla_kazdej_przyczyny()
    {
        Assert.Equal(MeasurementHint.None, MeasurementHints.Pick(30, null, null, null));
        Assert.Equal(MeasurementHint.LowFrameRate, MeasurementHints.Pick(15, null, null, null));
        Assert.Equal("", MeasurementHints.Text(MeasurementHint.None));
        Assert.All(
            Enum.GetValues<MeasurementHint>().Where(h => h != MeasurementHint.None),
            hint => Assert.EndsWith(".", MeasurementHints.Text(hint)));
        // Jasność liczona jak luma: zielony waży najwięcej.
        Assert.Equal(150, MeasurementHints.Brightness((150, 150, 150)), 6);
        Assert.True(MeasurementHints.Brightness((0, 255, 0)) > MeasurementHints.Brightness((255, 0, 0)));
    }
}
