using FaceHR.Core;

namespace FaceHR.Tests;

public sealed class SessionLogTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "FaceHR.Tests." + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void Zapisany_pomiar_da_sie_wczytac_i_odtworzyc()
    {
        string samplesPath;
        using (var recorder = new SessionRecorder(_directory, new DateTime(2026, 11, 30, 14, 5, 9)))
        {
            samplesPath = recorder.SamplesPath;
            for (int i = 0; i < 15 * 30; i++)
            {
                double t = i / 30.0;
                double pulse = 0.004 * Math.Sin(2 * Math.PI * 1.2 * t);
                recorder.WriteSample(
                    t,
                    (180 * (1 + 0.33 * pulse), 130 * (1 + 0.77 * pulse), 110 * (1 + 0.53 * pulse)),
                    skinFraction: 0.8,
                    region: (200, 100, 180, 200));
            }
        }

        Assert.Equal("2026-11-30_14-05-09_samples.csv", Path.GetFileName(samplesPath));

        List<RgbSample> samples = SessionLog.ReadSamples(samplesPath);
        Assert.Equal(15 * 30, samples.Count);

        List<ReplayPoint> points = SessionLog.Replay(samples);
        Assert.NotEmpty(points);
        Assert.InRange(points[^1].Result.Bpm, 70.5, 73.5);
        Assert.True(points[^1].Result.IsReliable);
    }

    [Fact]
    public void Klatki_bez_pomiaru_sa_zapisywane_ale_pomijane_przy_odczycie()
    {
        string samplesPath;
        using (var recorder = new SessionRecorder(_directory, DateTime.Now))
        {
            samplesPath = recorder.SamplesPath;
            recorder.WriteSample(0.0, (180, 130, 110), 0.8, (1, 2, 3, 4));
            recorder.WriteSample(0.033, null, 0.05, null);
            recorder.WriteSample(0.066, (181, 131, 111), 0.8, (1, 2, 3, 4));
        }

        string[] lines = File.ReadAllLines(samplesPath);
        Assert.Equal(SessionRecorder.SamplesHeader, lines[0]);
        Assert.Equal(4, lines.Length);
        Assert.Equal("0.0330,,,,0.050,,,," + new string(',', 3 * FaceZones.Count), lines[2]);
        Assert.All(lines, line => Assert.Equal(9 + 3 * FaceZones.Count, line.Split(',').Length));

        Assert.Equal(2, SessionLog.ReadSamples(samplesPath).Count);
    }

    [Fact]
    public void Strefy_twarzy_sa_zapisywane_i_wczytywane_osobno()
    {
        string samplesPath;
        using (var recorder = new SessionRecorder(_directory, DateTime.Now))
        {
            samplesPath = recorder.SamplesPath;
            // Pierwsza klatka: brak lewego policzka i obu większych obszarów (krótsza lista też jest dozwolona).
            recorder.WriteSample(0.0, (180, 130, 110), 0.8, (1, 2, 3, 4),
                [(181, 131, 111), null, (183, 133, 113)]);
            recorder.WriteSample(0.033, (180, 130, 110), 0.8, (1, 2, 3, 4),
                [(184, 134, 114), (185, 135, 115), (186, 136, 116), (187, 137, 117), (188, 138, 118), (189, 139, 119)]);
            recorder.WriteSample(0.066, null, 0, null);
        }

        string[] lines = File.ReadAllLines(samplesPath);
        Assert.EndsWith(
            ",forehead_r,forehead_g,forehead_b,cheek_l_r,cheek_l_g,cheek_l_b,cheek_r_r,cheek_r_g,cheek_r_b" +
            ",wide_r,wide_g,wide_b,around_r,around_g,around_b,tight_r,tight_g,tight_b" +
            ",coarse_r,coarse_g,coarse_b,anchored_r,anchored_g,anchored_b", lines[0]);
        Assert.EndsWith(",181.0000,131.0000,111.0000,,,,183.0000,133.0000,113.0000" + new string(',', 15), lines[1]);
        Assert.EndsWith(
            ",187.0000,137.0000,117.0000,188.0000,138.0000,118.0000,189.0000,139.0000,119.0000" + new string(',', 6),
            lines[2]);

        List<RgbSample>[] zones = SessionLog.ReadZoneSamples(samplesPath);
        Assert.Equal(FaceZones.Count, zones.Length);
        Assert.Equal(2, zones[0].Count);
        Assert.Single(zones[1]);
        Assert.Equal(2, zones[2].Count);
        Assert.Single(zones[3]);
        Assert.Single(zones[4]);
        Assert.Equal(new RgbSample(0.033, 185, 135, 115), zones[1][0]);
        Assert.Equal(new RgbSample(0.033, 187, 137, 117), zones[3][0]);
        Assert.Equal(new RgbSample(0.033, 188, 138, 118), zones[4][0]);
        Assert.Equal(new RgbSample(0.033, 189, 139, 119), zones[FaceZones.Tight][0]);
        Assert.Equal(2, SessionLog.ReadSamples(samplesPath).Count);
    }

    [Fact]
    public void Starsze_pliki_bez_stref_nadal_sie_wczytuja()
    {
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, "stary_samples.csv");
        File.WriteAllLines(path,
        [
            SessionRecorder.SamplesBaseHeader,
            "0.0000,180.0000,130.0000,110.0000,0.800,1,2,3,4",
            "0.0330,,,,0.050,,,,",
        ]);

        Assert.Single(SessionLog.ReadSamples(path));
        Assert.All(SessionLog.ReadZoneSamples(path), zone => Assert.Empty(zone));
    }

    [Fact]
    public void Strefy_leza_wewnatrz_twarzy_i_nie_nachodza_na_siebie()
    {
        var face = new PixelRect(100, 50, 300, 330);

        PixelRect[] zones = FaceZones.Split(face);

        // Wszystkie obszary poza zaczepionym o punkty twarzy, którego prostokąt zna tylko detektor.
        Assert.Equal(FaceZones.SplitCount, zones.Length);
        Assert.Equal(FaceZones.SplitCount, FaceZones.Count - 1);
        Assert.Equal("anchored", FaceZones.Names[^1]);
        // Poza twarz wychodzi tylko obszar liczony wyłącznie z pikseli w odcieniu skóry.
        Assert.All(zones.Where((_, i) => !FaceZones.IsSkinOnly(i)), zone =>
        {
            Assert.True(zone.Width > 0 && zone.Height > 0);
            Assert.True(zone.Left >= face.Left && zone.Right <= face.Right);
            Assert.True(zone.Top >= face.Top && zone.Bottom <= face.Bottom);
        });
        // Czoło nad policzkami, policzki po przeciwnych stronach.
        Assert.True(zones[0].Bottom <= zones[1].Top && zones[0].Bottom <= zones[2].Top);
        Assert.True(zones[1].Right <= zones[2].Left);
    }

    [Fact]
    public void Szeroki_obszar_obejmuje_strefy_i_jest_szerszy_od_glownego()
    {
        var face = new PixelRect(100, 50, 300, 330);

        PixelRect[] zones = FaceZones.Split(face);
        PixelRect wide = zones[3];

        Assert.Equal("wide", FaceZones.Names[3]);
        Assert.False(FaceZones.IsSkinOnly(3));
        for (int i = 0; i < FaceZones.SeparateZoneCount; i++)
        {
            Assert.True(zones[i].Left >= wide.Left && zones[i].Right <= wide.Right);
            Assert.True(zones[i].Top >= wide.Top && zones[i].Bottom <= wide.Bottom);
        }
        // Główny obszar pomiaru to 70% szerokości twarzy; szeroki ma być wyraźnie większy.
        Assert.True(wide.Width > 0.9 * face.Width);
    }

    [Fact]
    public void Otoczenie_twarzy_wychodzi_poza_nia_z_kazdej_strony()
    {
        var face = new PixelRect(100, 50, 300, 330);

        PixelRect around = FaceZones.Split(face)[4];

        Assert.Equal("around", FaceZones.Names[FaceZones.Around]);
        Assert.True(FaceZones.IsSkinOnly(FaceZones.Around));
        Assert.True(around.Left < face.Left && around.Right > face.Right);
        Assert.True(around.Top < face.Top);
        // W dół najdalej, żeby objąć szyję.
        Assert.True(around.Bottom - face.Bottom > face.Top - around.Top);
    }

    [Fact]
    public void Scisla_maska_to_glowny_obszar_z_wezszym_zakresem_barwy()
    {
        var face = new PixelRect(100, 50, 300, 330);

        PixelRect tight = FaceZones.Split(face)[FaceZones.Tight];

        Assert.Equal("tight", FaceZones.Names[FaceZones.Tight]);
        // Ten sam prostokąt co główny obszar: 15–85% szerokości, 5–75% wysokości twarzy.
        Assert.Equal(new PixelRect(130, 64, 270, 260), tight);
        Assert.True(FaceZones.IsSkinOnly(FaceZones.Tight));
        Assert.True(FaceZones.ToneRange(FaceZones.Tight) < SkinTone.DefaultRange);
        Assert.True(FaceZones.LumaBand(FaceZones.Tight) > 0);
        Assert.All(Enumerable.Range(0, FaceZones.Tight), i => Assert.Equal(0, FaceZones.LumaBand(i)));
        // Pozostałe obszary używają zwykłej maski, a „tylko skóra” dotyczy dwóch ostatnich.
        Assert.All(Enumerable.Range(0, FaceZones.Tight), i => Assert.Equal(SkinTone.DefaultRange, FaceZones.ToneRange(i)));
        Assert.Equal(3, Enumerable.Range(0, FaceZones.Count).Count(FaceZones.IsSkinOnly));
    }

    [Fact]
    public void Maska_o_nizszej_rozdzielczosci_rozni_sie_od_scislej_tylko_skala()
    {
        PixelRect[] zones = FaceZones.Split(new PixelRect(100, 50, 300, 330));

        Assert.Equal("coarse", FaceZones.Names[FaceZones.Coarse]);
        Assert.Equal(zones[FaceZones.Tight], zones[FaceZones.Coarse]);
        Assert.Equal(FaceZones.ToneRange(FaceZones.Tight), FaceZones.ToneRange(FaceZones.Coarse));
        Assert.Equal(FaceZones.LumaBand(FaceZones.Tight), FaceZones.LumaBand(FaceZones.Coarse));
        Assert.True(FaceZones.IsSkinOnly(FaceZones.Coarse));
        Assert.True(FaceZones.MaskScale(FaceZones.Coarse) > 1);
        Assert.All(Enumerable.Range(0, FaceZones.Count).Where(i => i != FaceZones.Coarse),
            i => Assert.Equal(1, FaceZones.MaskScale(i)));
    }

    [Fact]
    public void Wezszy_zakres_odcienia_miesci_sie_w_zwyklym()
    {
        var tone = new SkinTone();
        Assert.Equal((SkinTone.FixedCrLow, SkinTone.FixedCrHigh, SkinTone.FixedCbLow, SkinTone.FixedCbHigh), tone.Limits(7));

        tone.Observe(150, 110);

        Assert.Equal((tone.CrLow, tone.CrHigh, tone.CbLow, tone.CbHigh), tone.Limits());
        Assert.Equal((143.0, 157.0, 103.0, 117.0), tone.Limits(7));
    }

    [Fact]
    public void Estymacje_maja_stala_liczbe_kolumn()
    {
        string estimatesPath;
        using (var recorder = new SessionRecorder(_directory, DateTime.Now))
        {
            estimatesPath = recorder.EstimatesPath;
            var result = new PulseResult(72.4, 6.1, 0.8, true, 30, [], 12, 1.8);
            var respiration = new RespirationResult(12.3, 9.1, 12.5, null, 12.2, 0.55, true, 30, 2);
            recorder.WriteEstimate(3.0, "Collecting", null, false, null, 29.7);
            recorder.WriteEstimate(12.5, "Measuring", result, true, 72.0, 30.1);
            recorder.WriteEstimate(40.0, "Measuring", result, true, 72.0, 30.1, 12.4, respiration,
                new RidgeReading(71.85, 9.337, true, 3));
        }

        string[] lines = File.ReadAllLines(estimatesPath);
        Assert.Equal(SessionRecorder.EstimatesHeader, lines[0]);
        Assert.EndsWith(",resp_agree,ridge_bpm,ridge_strength", lines[0]);
        Assert.Equal("3.000,Collecting,,,,,,,,29.7,,,,,,,,,,,", lines[1]);
        Assert.Equal("12.500,Measuring,72.40,6.10,1.80,1,1,72.00,12.00,30.1,,,,,,,,,,,", lines[2]);
        Assert.Equal(
            "40.000,Measuring,72.40,6.10,1.80,1,1,72.00,12.00,30.1,12.4,12.3,9.1,12.5,,12.2,0.55,1,2,71.85,9.34",
            lines[3]);
        Assert.All(lines, line => Assert.Equal(21, line.Split(',').Length));
    }

    [Fact]
    public void Podsumowanie_trafia_do_pliku_obok_zapisu()
    {
        string samplesPath;
        using (var recorder = new SessionRecorder(_directory, new DateTime(2026, 11, 30, 16, 6, 3)))
        {
            samplesPath = recorder.SamplesPath;
            recorder.WriteSummary(new SessionSummary(352, 331, 69.4, 60.2, 86.1));
        }

        string path = Path.Combine(_directory, "2026-11-30_16-06-03_summary.txt");
        Assert.True(File.Exists(path));
        Assert.Equal(
            "Pomiar 5 min 52 s: tętno średnio 69/min (od 60 do 86), pewny odczyt przez 94% czasu.",
            File.ReadAllText(path).Trim());
        Assert.Equal(Path.GetDirectoryName(samplesPath), Path.GetDirectoryName(path));
    }
}
