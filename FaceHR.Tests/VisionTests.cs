using FaceHR.App.Vision;
using FaceHR.Core;
using OpenCvSharp;

namespace FaceHR.Tests;

/// <summary>Testy części obrazowej na sztucznych klatkach — bez użycia kamery.</summary>
public class VisionTests
{
    private static string FaceModelPath =>
        Path.Combine(AppContext.BaseDirectory, "Models", "face_detection_yunet_2023mar.onnx");

    [Fact]
    public void Model_twarzy_laduje_sie_i_nie_znajduje_twarzy_w_pustym_kadrze()
    {
        Assert.True(File.Exists(FaceModelPath), "Model YuNet nie został skopiowany do katalogu wyjściowego.");

        using var tracker = new FaceTracker(FaceModelPath);
        using var frame = new Mat(480, 640, MatType.CV_8UC3, new Scalar(90, 90, 90));

        Assert.Null(tracker.Locate(frame));
    }

    [Fact]
    public void Probnik_usrednia_tylko_piksele_skory()
    {
        // Lewa połowa obszaru w kolorze skóry, prawa niebieska.
        using var frame = new Mat(200, 200, MatType.CV_8UC3, new Scalar(200, 60, 30));
        using (var left = new Mat(frame, new Rect(0, 0, 100, 200)))
            left.SetTo(new Scalar(110, 130, 180));
        using var sampler = new SkinSampler();

        bool ok = sampler.TrySample(frame, new Rect(0, 0, 200, 200), requireSkin: true,
            out Scalar mean, out double fraction);

        Assert.True(ok);
        Assert.InRange(fraction, 0.49, 0.51);
        Assert.Equal(110, mean.Val0, 3);
        Assert.Equal(130, mean.Val1, 3);
        Assert.Equal(180, mean.Val2, 3);
    }

    [Fact]
    public void Probnik_odrzuca_obszar_bez_skory()
    {
        using var frame = new Mat(200, 200, MatType.CV_8UC3, new Scalar(200, 60, 30));
        using var sampler = new SkinSampler();

        Assert.False(sampler.TrySample(frame, new Rect(0, 0, 200, 200), requireSkin: true, out _, out _));
        Assert.True(sampler.TrySample(frame, new Rect(0, 0, 200, 200), requireSkin: false, out _, out _));
    }

    [Fact]
    public void Probnik_z_dopasowanym_odcieniem_widzi_skore_w_niebieskawym_swietle()
    {
        // Kolor B, G, R = 158, 145, 170 daje Cb ok. 130 — poza progami stałymi (do 127).
        using var frame = new Mat(200, 200, MatType.CV_8UC3, new Scalar(158, 145, 170));
        using var sampler = new SkinSampler();
        var region = new Rect(0, 0, 200, 200);

        Assert.False(sampler.TrySample(frame, region, requireSkin: true, out _, out double fixedFraction));
        Assert.True(fixedFraction < 0.05);

        var tone = new SkinTone();
        Assert.True(sampler.TrySample(frame, region, requireSkin: true, out Scalar mean, out double adapted, tone));
        Assert.True(adapted > 0.95);
        Assert.Equal(170, mean.Val2, 3);
    }

    [Fact]
    public void Caly_tor_odczytuje_tetno_z_syntetycznego_wideo()
    {
        // Puls zmienia kolor o ułamek poziomu jasności (mniej niż 1/255); dopiero
        // uśrednienie wielu zaszumionych pikseli pozwala go odzyskać — jak w prawdziwej kamerze.
        const double bpm = 72;
        using var pipeline = new PulsePipeline(faceModelPath: null);
        using var clean = new Mat(480, 640, MatType.CV_32FC3);
        using var noise = new Mat(480, 640, MatType.CV_32FC3);
        using var frame = new Mat();
        var face = new Rect(170, 60, 300, 360);

        FrameStatus? status = null;
        for (int i = 0; i < 22 * 30; i++)
        {
            double t = i / 30.0;
            double light = 1 + 0.04 * Math.Sin(2 * Math.PI * 0.1 * t);
            double pulse = 0.004 * Math.Sin(2 * Math.PI * bpm / 60 * t);

            clean.SetTo(new Scalar(60, 60, 60));
            using (var area = new Mat(clean, face))
            {
                area.SetTo(new Scalar(
                    110 * light * (1 + 0.53 * pulse),
                    130 * light * (1 + 0.77 * pulse),
                    180 * light * (1 + 0.33 * pulse)));
            }
            Cv2.Randn(noise, Scalar.All(0), Scalar.All(2));
            Cv2.Add(clean, noise, clean);
            clean.ConvertTo(frame, MatType.CV_8UC3);

            status = pipeline.Process(frame, t, drawOverlay: false);
        }

        Assert.NotNull(status);
        Assert.Equal(MeasurementState.Measuring, status.State);
        Assert.NotNull(status.Bpm);
        Assert.InRange(status.Bpm.Value, bpm - 2, bpm + 2);

        // Strefy twarzy są mierzone osobno i mają kolor zbliżony do całego obszaru.
        Assert.NotNull(status.Zones);
        Assert.Equal(FaceZones.Count, status.Zones.Length);
        Assert.All(status.Zones, zone =>
        {
            Assert.NotNull(zone);
            Assert.InRange(zone.Value.G, status.Sample!.Value.G - 3, status.Sample.Value.G + 3);
        });

        // Każdy wariant obszaru mierzy to samo tętno własnym torem; pierwszy to wynik główny.
        Assert.NotNull(status.Variants);
        Assert.Equal(PulsePipeline.VariantNames, status.Variants.Select(v => v.Name));
        Assert.Equal(status.Bpm, status.Variants[0].Bpm);
        Assert.Same(status.Pulse, status.Variants[0].Pulse);
        Assert.All(status.Variants, variant =>
        {
            Assert.Equal(MeasurementState.Measuring, variant.State);
            Assert.NotNull(variant.Bpm);
            Assert.InRange(variant.Bpm.Value, bpm - 2, bpm + 2);
        });
        // Każdy wariant ma własny SNR i jest stabilny od pierwszych odczytów.
        Assert.All(status.Variants, variant =>
        {
            Assert.InRange(variant.StableShare, 0.5, 1.0);
            Assert.NotNull(variant.MeanSnrDb);
        });
        // Duży wynik pochodzi ze śledzenia tętna; siłę ścieżki podaje tylko pierwszy wiersz.
        Assert.NotNull(status.Ridge);
        Assert.Equal(status.Ridge.Bpm, status.Bpm);
        Assert.True(status.Variants[0].RidgeStrength > 5.5, $"siła ścieżki {status.Variants[0].RidgeStrength}");
        Assert.All(status.Variants.Skip(1), variant => Assert.Null(variant.RidgeStrength));
        Assert.Equal("Bez śledzenia", status.Variants[^1].Name);
        Assert.Equal(MeasurementHint.None, status.Hint);
        // Pokrycie podają tylko warianty z własną maską skóry: otoczenie (z tłem) i obie ścisłe maski.
        Assert.Null(status.Variants[0].Coverage);
        Assert.Null(status.Variants[1].Coverage);
        Assert.InRange(status.Variants[2].Coverage!.Value, 0.3, 0.97);
        Assert.InRange(status.Variants[3].Coverage!.Value, 0.5, 1.0);
        Assert.InRange(status.Variants[4].Coverage!.Value, 0.5, 1.0);
        Assert.Null(status.Variants[5].Coverage);
        Assert.Null(status.Variants[6].Coverage);
    }

    [Fact]
    public void Maska_na_pomniejszonym_obrazie_nie_migocze_od_szumu_pikseli()
    {
        // Skóra o barwie tuż przy granicy ścisłej maski, z szumem pojedynczych pikseli:
        // w pełnej rozdzielczości część pikseli wypada za próg, po uśrednieniu bloków 4×4 — prawie żaden.
        using var clean = new Mat(160, 160, MatType.CV_32FC3, new Scalar(105, 124, 183));
        using var noise = new Mat(160, 160, MatType.CV_32FC3);
        using var frame = new Mat();
        Cv2.Randn(noise, Scalar.All(0), Scalar.All(6));
        Cv2.Add(clean, noise, clean);
        clean.ConvertTo(frame, MatType.CV_8UC3);
        using var reference = new Mat(160, 160, MatType.CV_8UC3, new Scalar(110, 130, 180));
        using var sampler = new SkinSampler();
        var tone = new SkinTone();
        var region = new Rect(0, 0, 160, 160);
        Assert.True(sampler.TrySample(reference, region, requireSkin: true, out _, out _, tone));

        Assert.True(sampler.TrySample(frame, region, requireSkin: true, out _, out double full, tone, adapt: false,
            minSkinFraction: FaceZones.SkinOnlyMinFraction, toneRange: FaceZones.TightToneRange));
        Assert.True(sampler.TrySample(frame, region, requireSkin: true, out Scalar mean, out double coarse, tone, adapt: false,
            minSkinFraction: FaceZones.SkinOnlyMinFraction, toneRange: FaceZones.TightToneRange,
            maskScale: FaceZones.CoarseMaskScale));

        Assert.InRange(full, 0.3, 0.9);
        Assert.True(coarse > 0.97, $"pokrycie maski 1/4: {coarse:F2}, pełnej: {full:F2}");
        Assert.InRange(mean.Val2, 182, 184);
    }

    [Fact]
    public void Obszar_z_punktow_twarzy_obejmuje_czolo_i_policzki_i_nie_zalezy_od_obrotu_glowy()
    {
        // Oczy w odległości 60 px, usta 62 px poniżej linii oczu.
        Rect frontal = FaceTracker.AnchoredRegion((270, 200), (330, 200), (278, 262), (322, 262), 640, 480)!.Value;

        Assert.InRange(frontal.Width, 88, 92);
        Assert.InRange(frontal.Height, 110, 113);
        Assert.InRange(frontal.X + frontal.Width / 2, 299, 301);
        Assert.True(frontal.Top < 200 - 45, "obszar ma sięgać na czoło");
        Assert.True(frontal.Bottom > 250 && frontal.Bottom < 262 + 5, "obszar ma kończyć się przy ustach");

        // Głowa obrócona w bok: oczy bliżej siebie, ale wysokość twarzy ta sama — obszar nie maleje o więcej niż 10%.
        Rect turned = FaceTracker.AnchoredRegion((280, 200), (320, 200), (285, 262), (315, 262), 640, 480)!.Value;
        Assert.InRange(turned.Width, 0.9 * 0.9 * 62 * 1.5, frontal.Width);
        Assert.Equal(frontal.Height, turned.Height);

        // Punkty zlane w jedno miejsce nie dają obszaru; obszar jest przycinany do kadru.
        Assert.Null(FaceTracker.AnchoredRegion((100, 100), (101, 100), (100, 101), (101, 101), 640, 480));
        Rect edge = FaceTracker.AnchoredRegion((10, 30), (70, 30), (18, 92), (62, 92), 640, 480)!.Value;
        Assert.True(edge.X >= 0 && edge.Y >= 0);
    }

    [Fact]
    public void Scisla_maska_odrzuca_piksele_dalsze_od_typowego_odcienia()
    {
        // Dwa odcienie skóry: typowy (lewa połowa) i wyraźnie czerwieńszy (prawa), np. zarumieniony brzeg.
        using var frame = new Mat(200, 200, MatType.CV_8UC3, new Scalar(110, 130, 180));
        using (var right = new Mat(frame, new Rect(100, 0, 100, 200)))
            right.SetTo(new Scalar(100, 118, 190));
        using var sampler = new SkinSampler();
        var tone = new SkinTone();
        Assert.True(sampler.TrySample(frame, new Rect(0, 0, 100, 200), requireSkin: true, out _, out _, tone));
        var region = new Rect(0, 0, 200, 200);

        // Zwykła maska przyjmuje oba odcienie...
        Assert.True(sampler.TrySample(frame, region, requireSkin: true, out _, out double usual, tone, adapt: false));
        Assert.True(usual > 0.95);

        // ...ścisła tylko typowy, więc średnia to dokładnie jego kolor.
        Assert.True(sampler.TrySample(frame, region, requireSkin: true, out Scalar mean, out double tight, tone, adapt: false,
            toneRange: FaceZones.TightToneRange));
        Assert.InRange(tight, 0.49, 0.51);
        Assert.Equal(180, mean.Val2, 3);
    }

    [Fact]
    public void Scisla_maska_odrzuca_piksele_duzo_ciemniejsze_od_skory()
    {
        // Jedna piąta obszaru to ten sam kolor o połowie jasności — jak brwi, rzęsy czy zarost,
        // które barwą mieszczą się w zwykłej masce skóry.
        using var frame = new Mat(200, 200, MatType.CV_8UC3, new Scalar(110, 130, 180));
        using (var dark = new Mat(frame, new Rect(0, 160, 200, 40)))
            dark.SetTo(new Scalar(55, 65, 90));
        using var sampler = new SkinSampler();
        var tone = new SkinTone();
        Assert.True(sampler.TrySample(frame, new Rect(0, 0, 200, 160), requireSkin: true, out _, out _, tone));
        var region = new Rect(0, 0, 200, 200);

        // Zwykła maska bierze wszystko, więc średnia jest przyciemniona...
        Assert.True(sampler.TrySample(frame, region, requireSkin: true, out Scalar usualMean, out double usual, tone, adapt: false));
        Assert.True(usual > 0.95);
        Assert.InRange(usualMean.Val2, 160, 164);

        // ...a z ograniczeniem jasności zostaje sama skóra.
        Assert.True(sampler.TrySample(frame, region, requireSkin: true, out Scalar mean, out double tight, tone, adapt: false,
            lumaBand: FaceZones.TightLumaBand));
        Assert.InRange(tight, 0.79, 0.81);
        Assert.Equal(180, mean.Val2, 3);
        Assert.Equal(130, mean.Val1, 3);
    }

    [Fact]
    public void Otoczenie_twarzy_liczy_sie_tylko_z_pikseli_w_odcieniu_skory()
    {
        // Wąski pas skóry na środku kadru (ok. 20% szerokości otoczenia), reszta to niebieskie tło.
        using var frame = new Mat(480, 640, MatType.CV_8UC3, new Scalar(200, 60, 30));
        using (var skin = new Mat(frame, new Rect(295, 0, 50, 480)))
            skin.SetTo(new Scalar(110, 130, 180));
        using var sampler = new SkinSampler();
        var tone = new SkinTone();
        Assert.True(sampler.TrySample(frame, new Rect(300, 100, 40, 200), requireSkin: true, out _, out _, tone));
        var around = new Rect(190, 60, 260, 380);

        // Przy zwykłym progu skóry jest za mało...
        Assert.False(sampler.TrySample(frame, around, requireSkin: true, out _, out double fraction, tone, adapt: false));
        Assert.InRange(fraction, 0.15, 0.25);

        // ...a z obniżonym średnia to sam kolor skóry, bez domieszki tła.
        Assert.True(sampler.TrySample(frame, around, requireSkin: true, out Scalar mean, out _, tone, adapt: false,
            minSkinFraction: FaceZones.SkinOnlyMinFraction));
        Assert.Equal(110, mean.Val0, 3);
        Assert.Equal(130, mean.Val1, 3);
        Assert.Equal(180, mean.Val2, 3);

        // Bez skóry w otoczeniu pomiaru nie ma wcale.
        using var empty = new Mat(480, 640, MatType.CV_8UC3, new Scalar(200, 60, 30));
        Assert.False(sampler.TrySample(empty, around, requireSkin: true, out _, out _, tone, adapt: false,
            minSkinFraction: FaceZones.SkinOnlyMinFraction));
    }

    [Fact]
    public void Podswietlenie_mierzonych_pikseli_nie_zmienia_pomiaru()
    {
        // Lewa połowa kadru to skóra, prawa — niebieskie tło; ramka pomiaru obejmuje oba.
        Mat Scene()
        {
            var scene = new Mat(480, 640, MatType.CV_8UC3, new Scalar(200, 60, 30));
            using var skin = new Mat(scene, new Rect(0, 0, 320, 480));
            skin.SetTo(new Scalar(110, 130, 180));
            return scene;
        }

        using var plain = Scene();
        using var tinted = Scene();
        using var pipelineA = new PulsePipeline(faceModelPath: null);
        using var pipelineB = new PulsePipeline(faceModelPath: null);

        FrameStatus without = pipelineA.Process(plain, 0, drawOverlay: false, showMask: false);
        FrameStatus with = pipelineB.Process(tinted, 0, drawOverlay: false, showMask: true);

        // Pomiar jest identyczny...
        Assert.NotNull(without.Sample);
        Assert.Equal(without.Sample, with.Sample);
        Assert.Equal(without.SkinFraction, with.SkinFraction, 6);

        // ...a w podglądzie skóra wewnątrz ramki jest zazieleniona, tło i reszta kadru — nie.
        Rect region = with.Region!.Value;
        Vec3b skinInside = tinted.At<Vec3b>(region.Y + 10, region.X + 5);
        Vec3b backgroundInside = tinted.At<Vec3b>(region.Y + 10, region.Right - 5);
        Vec3b skinOutside = tinted.At<Vec3b>(5, 5);
        Assert.True(skinInside.Item1 > 150, $"zielony w skórze: {skinInside.Item1}");
        Assert.Equal(new Vec3b(200, 60, 30), backgroundInside);
        Assert.Equal(new Vec3b(110, 130, 180), skinOutside);
    }

    [Theory]
    [InlineData(new double[0], 60, 90)]
    [InlineData(new[] { 72.0 }, 60, 90)]
    [InlineData(new[] { 68.0, 71.0, 74.0 }, 60, 90)]
    [InlineData(new[] { 58.0, 62.0 }, 40, 70)]
    [InlineData(new[] { 66.0, 103.0 }, 60, 110)]
    public void Os_wykresu_tetna_obejmuje_odczyty_z_zapasem(double[] readings, double low, double high)
    {
        (double Low, double High) range = TrendAxis.Range(readings);

        Assert.Equal((low, high), range);
        Assert.All(readings, value => Assert.InRange(value, range.Low + 2, range.High - 2));
    }

    [Fact]
    public void Tor_zglasza_brak_twarzy_gdy_w_ramce_nie_ma_skory()
    {
        using var pipeline = new PulsePipeline(faceModelPath: null);
        using var frame = new Mat(480, 640, MatType.CV_8UC3, new Scalar(60, 60, 60));

        FrameStatus status = pipeline.Process(frame, 0);
        status = pipeline.Process(frame, 1);

        Assert.Equal(MeasurementState.NoFace, status.State);
        Assert.Null(status.Bpm);
    }
}
