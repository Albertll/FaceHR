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
        Assert.Equal("0.0330,,,,0.050,,,," + new string(',', 9), lines[2]);
        Assert.All(lines, line => Assert.Equal(18, line.Split(',').Length));

        Assert.Equal(2, SessionLog.ReadSamples(samplesPath).Count);
    }

    [Fact]
    public void Strefy_twarzy_sa_zapisywane_i_wczytywane_osobno()
    {
        string samplesPath;
        using (var recorder = new SessionRecorder(_directory, DateTime.Now))
        {
            samplesPath = recorder.SamplesPath;
            recorder.WriteSample(0.0, (180, 130, 110), 0.8, (1, 2, 3, 4),
                [(181, 131, 111), null, (183, 133, 113)]);
            recorder.WriteSample(0.033, (180, 130, 110), 0.8, (1, 2, 3, 4),
                [(184, 134, 114), (185, 135, 115), (186, 136, 116)]);
            recorder.WriteSample(0.066, null, 0, null);
        }

        string[] lines = File.ReadAllLines(samplesPath);
        Assert.EndsWith(",forehead_r,forehead_g,forehead_b,cheek_l_r,cheek_l_g,cheek_l_b,cheek_r_r,cheek_r_g,cheek_r_b", lines[0]);
        Assert.EndsWith(",181.0000,131.0000,111.0000,,,,183.0000,133.0000,113.0000", lines[1]);

        List<RgbSample>[] zones = SessionLog.ReadZoneSamples(samplesPath);
        Assert.Equal(3, zones.Length);
        Assert.Equal(2, zones[0].Count);
        Assert.Single(zones[1]);
        Assert.Equal(2, zones[2].Count);
        Assert.Equal(new RgbSample(0.033, 185, 135, 115), zones[1][0]);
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

        Assert.Equal(FaceZones.Count, zones.Length);
        Assert.All(zones, zone =>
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
            recorder.WriteEstimate(40.0, "Measuring", result, true, 72.0, 30.1, 12.4, respiration);
        }

        string[] lines = File.ReadAllLines(estimatesPath);
        Assert.Equal(SessionRecorder.EstimatesHeader, lines[0]);
        Assert.Equal("3.000,Collecting,,,,,,,,29.7,,,,,,,,,", lines[1]);
        Assert.Equal("12.500,Measuring,72.40,6.10,1.80,1,1,72.00,12.00,30.1,,,,,,,,,", lines[2]);
        Assert.Equal("40.000,Measuring,72.40,6.10,1.80,1,1,72.00,12.00,30.1,12.4,12.3,9.1,12.5,,12.2,0.55,1,2", lines[3]);
        Assert.All(lines, line => Assert.Equal(19, line.Split(',').Length));
    }
}
