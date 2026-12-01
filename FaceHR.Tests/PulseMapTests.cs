using FaceHR.App.Vision;
using FaceHR.Core;
using OpenCvSharp;

namespace FaceHR.Tests;

/// <summary>Mapa pulsu: które pola mierzonego obszaru niosą sygnał tętna.</summary>
public class PulseMapTests
{
    [Fact]
    public void Pola_z_pulsem_maja_wysoka_zgodnosc_a_pola_z_samym_szumem_niska()
    {
        const double bpm = 72;
        var map = new PulseMap(columns: 4, rows: 3);
        var random = new Random(7);
        var colors = new float[3 * map.CellCount];
        double Noise() => 0.3 * (random.NextDouble() + random.NextDouble() + random.NextDouble() - 1.5);

        for (int i = 0; i < 12 * 30; i++)
        {
            double t = i / 30.0;
            // Wspólna dla wszystkich pól powolna zmiana światła nie może udawać pulsu.
            double light = 1 + 0.04 * Math.Sin(2 * Math.PI * 0.1 * t);
            double pulse = 0.004 * Math.Sin(2 * Math.PI * bpm / 60 * t);
            for (int cell = 0; cell < map.CellCount; cell++)
            {
                double p = cell < 6 ? pulse : 0;
                colors[3 * cell] = (float)(180 * light * (1 + 0.33 * p) + Noise());
                colors[3 * cell + 1] = (float)(130 * light * (1 + 0.77 * p) + Noise());
                colors[3 * cell + 2] = (float)(110 * light * (1 + 0.53 * p) + Noise());
            }
            map.Add(t, colors);

            // Przed zebraniem 6 s danych mapy jeszcze nie ma.
            if (t < 5.9) Assert.Null(map.Compute(bpm));
        }

        double[]? result = map.Compute(bpm);
        Assert.NotNull(result);
        Assert.Equal(12, result.Length);
        Assert.All(result.Take(6), value => Assert.InRange(value, 0.5, 1.0));
        Assert.All(result.Skip(6), value => Assert.InRange(value, 0.0, 0.35));

        // Po przerwie w danych mapa zaczyna od nowa.
        map.Add(20, colors);
        Assert.Null(map.Compute(bpm));
    }

    [Fact]
    public void Pole_bez_obrazu_ma_zgodnosc_zero_a_zla_liczba_pol_jest_odrzucana()
    {
        var map = new PulseMap(columns: 2, rows: 1);
        Assert.Throws<ArgumentException>(() => map.Add(0, new float[5]));

        for (int i = 0; i < 8 * 30; i++)
        {
            double t = i / 30.0;
            float g = (float)(130 * (1 + 0.004 * Math.Sin(2 * Math.PI * 1.2 * t)));
            // Drugie pole jest czarne (poza kadrem).
            map.Add(t, [180, g, 110, 0, 0, 0]);
        }

        double[]? result = map.Compute(72);
        Assert.NotNull(result);
        Assert.True(result[0] > 0.8, $"pole z pulsem: {result[0]}");
        Assert.Equal(0, result[1]);
    }

    [Fact]
    public void Mapa_w_torze_kamery_wyroznia_te_czesc_twarzy_ktora_pulsuje_i_nie_zmienia_pomiaru()
    {
        // Lewa połowa „twarzy” pulsuje, prawa ma ten sam kolor, ale bez pulsu (jak zdjęcie albo opatrunek).
        const double bpm = 72;
        using var withMap = new PulsePipeline(faceModelPath: null);
        using var withoutMap = new PulsePipeline(faceModelPath: null);
        using var clean = new Mat(480, 640, MatType.CV_32FC3);
        using var noise = new Mat(480, 640, MatType.CV_32FC3);
        using var frame = new Mat();
        using var copy = new Mat();
        var left = new Rect(170, 60, 150, 360);
        var right = new Rect(320, 60, 150, 360);

        FrameStatus? mapped = null, plain = null;
        Vec3b before = default, after = default;
        for (int i = 0; i < 16 * 30; i++)
        {
            double t = i / 30.0;
            double pulse = 0.004 * Math.Sin(2 * Math.PI * bpm / 60 * t);
            clean.SetTo(new Scalar(60, 60, 60));
            using (var area = new Mat(clean, left))
                area.SetTo(new Scalar(110 * (1 + 0.53 * pulse), 130 * (1 + 0.77 * pulse), 180 * (1 + 0.33 * pulse)));
            using (var area = new Mat(clean, right))
                area.SetTo(new Scalar(110, 130, 180));
            Cv2.Randn(noise, Scalar.All(0), Scalar.All(2));
            Cv2.Add(clean, noise, clean);
            clean.ConvertTo(frame, MatType.CV_8UC3);
            frame.CopyTo(copy);

            before = frame.At<Vec3b>(240, 250);
            plain = withoutMap.Process(copy, t, drawOverlay: false);
            mapped = withMap.Process(frame, t, drawOverlay: false, showPulseMap: true);
            after = frame.At<Vec3b>(240, 250);

            // Mapa to tylko podgląd: średni kolor idący do pomiaru jest co do bitu ten sam.
            Assert.Equal(plain.Sample, mapped.Sample);
        }

        Assert.NotNull(mapped);
        Assert.Null(plain!.PulseMap);
        double[]? map = mapped.PulseMap;
        Assert.NotNull(map);
        Assert.Equal(PulsePipeline.MapColumns * PulsePipeline.MapRows, map.Length);
        Assert.Equal(MeasurementState.Measuring, mapped.State);
        Assert.InRange(mapped.Bpm!.Value, bpm - 2, bpm + 2);

        // Stała ramka pomiaru (198 px) leży symetrycznie wokół granicy połówek: kolumny 0–4 pulsują, 5–9 nie.
        double Mean(Func<int, bool> column) => Enumerable.Range(0, map.Length)
            .Where(i => column(i % PulsePipeline.MapColumns)).Average(i => map[i]);
        double pulsing = Mean(c => c < 4), still = Mean(c => c > 5);
        Assert.True(pulsing > 0.6, $"pulsująca połowa: {pulsing:F2}");
        Assert.True(still < 0.3, $"połowa bez pulsu: {still:F2}");

        // Na podglądzie pulsujące pole jest podświetlone na niebiesko.
        Assert.True(after.Item0 > before.Item0 + 40, $"niebieski przed {before.Item0}, po {after.Item0}");
    }
}
