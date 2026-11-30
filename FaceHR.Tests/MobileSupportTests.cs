using FaceHR.Core;

namespace FaceHR.Tests;

/// <summary>Testy części wspólnej używanej przez wersję na telefon.</summary>
public class MeasurementSessionTests
{
    [Fact]
    public void Sesja_dochodzi_do_stabilnego_pomiaru()
    {
        var session = new MeasurementSession();
        SessionStatus? status = null;
        for (int i = 0; i < 15 * 30; i++)
        {
            double t = i / 30.0;
            double pulse = 0.004 * Math.Sin(2 * Math.PI * 1.2 * t);
            status = session.Process(t, (180 * (1 + 0.33 * pulse), 130 * (1 + 0.77 * pulse), 110 * (1 + 0.53 * pulse)));
        }

        Assert.NotNull(status);
        Assert.Equal(MeasurementState.Measuring, status.State);
        Assert.InRange(status.Bpm!.Value, 70.5, 73.5);
        Assert.InRange(status.Fps, 29, 31);
    }

    [Fact]
    public void Sesja_przechodzi_przez_zbieranie_danych()
    {
        var session = new MeasurementSession();

        SessionStatus status = session.Process(0, (180, 130, 110));
        status = session.Process(1.0, (180, 130, 110));

        Assert.Equal(MeasurementState.Collecting, status.State);
        Assert.InRange(status.SecondsToFirstReading, 4.9, 5.1);
    }

    [Fact]
    public void Brak_skory_kasuje_pomiar()
    {
        var session = new MeasurementSession();
        for (int i = 0; i < 12 * 30; i++)
        {
            double t = i / 30.0;
            double pulse = 0.004 * Math.Sin(2 * Math.PI * 1.2 * t);
            session.Process(t, (180 * (1 + 0.33 * pulse), 130 * (1 + 0.77 * pulse), 110 * (1 + 0.53 * pulse)));
        }

        SessionStatus status = session.Process(12.2, null);
        Assert.NotEqual(MeasurementState.NoFace, status.State);

        status = session.Process(13.5, null);
        Assert.Equal(MeasurementState.NoFace, status.State);
        Assert.Null(status.Bpm);
    }
}

public class YuvSkinSamplerTests
{
    private const int Width = 64, Height = 48;

    /// <summary>Buduje klatkę YUV 4:2:0 o jednolitym kolorze, z opcjonalnym drugim kolorem w prawej połowie.</summary>
    private static (byte[] Y, byte[] U, byte[] V, int YStride, int UvStride, int PixelStride) Frame(
        (byte Y, byte Cb, byte Cr) left, (byte Y, byte Cb, byte Cr) right, int pixelStride)
    {
        int yStride = Width + 8;                       // celowo większy niż szerokość, jak w prawdziwych kamerach
        int uvStride = (Width / 2) * pixelStride + 4;
        var y = new byte[yStride * Height];
        var u = new byte[uvStride * (Height / 2)];
        var v = new byte[uvStride * (Height / 2)];
        for (int row = 0; row < Height; row++)
            for (int col = 0; col < Width; col++)
                y[row * yStride + col] = col < Width / 2 ? left.Y : right.Y;
        for (int row = 0; row < Height / 2; row++)
        {
            for (int col = 0; col < Width / 2; col++)
            {
                var c = col < Width / 4 ? left : right;
                u[row * uvStride + col * pixelStride] = c.Cb;
                v[row * uvStride + col * pixelStride] = c.Cr;
            }
        }
        return (y, u, v, yStride, uvStride, pixelStride);
    }

    private static readonly (byte Y, byte Cb, byte Cr) Skin = (143, 110, 155);
    private static readonly (byte Y, byte Cb, byte Cr) Blue = (70, 200, 100);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Usrednia_tylko_skore_niezaleznie_od_ukladu_bufora(int pixelStride)
    {
        var f = Frame(Skin, Blue, pixelStride);

        bool ok = YuvSkinSampler.TrySample(
            f.Y, f.YStride, f.U, f.V, f.UvStride, f.PixelStride, Width, Height,
            new PixelRect(0, 0, Width, Height), requireSkin: true, out var color, out double fraction);

        Assert.True(ok);
        Assert.InRange(fraction, 0.49, 0.51);
        var expected = YuvSkinSampler.ToRgb(Skin.Y, Skin.Cb, Skin.Cr);
        Assert.Equal(expected.R, color.R, 6);
        Assert.Equal(expected.G, color.G, 6);
        Assert.Equal(expected.B, color.B, 6);
    }

    [Fact]
    public void Kolor_skory_po_przeliczeniu_ma_sensowne_skladowe()
    {
        var (r, g, b) = YuvSkinSampler.ToRgb(Skin.Y, Skin.Cb, Skin.Cr);

        Assert.InRange(r, 175, 185);
        Assert.InRange(g, 125, 135);
        Assert.InRange(b, 105, 115);
    }

    [Fact]
    public void Odrzuca_obszar_bez_skory_gdy_skora_jest_wymagana()
    {
        var f = Frame(Blue, Blue, 2);
        var region = new PixelRect(0, 0, Width, Height);

        Assert.False(YuvSkinSampler.TrySample(
            f.Y, f.YStride, f.U, f.V, f.UvStride, f.PixelStride, Width, Height, region, true, out _, out _));
        Assert.True(YuvSkinSampler.TrySample(
            f.Y, f.YStride, f.U, f.V, f.UvStride, f.PixelStride, Width, Height, region, false, out _, out _));
    }

    [Fact]
    public void Obszar_wystajacy_poza_klatke_jest_przycinany()
    {
        var f = Frame(Skin, Skin, 2);

        bool ok = YuvSkinSampler.TrySample(
            f.Y, f.YStride, f.U, f.V, f.UvStride, f.PixelStride, Width, Height,
            new PixelRect(-20, -20, Width + 50, Height + 50), requireSkin: true, out _, out double fraction);

        Assert.True(ok);
        Assert.Equal(1.0, fraction, 6);
    }
}

/// <summary>Maska skóry dopasowująca się do barwy światła.</summary>
public class SkinToneTests
{
    private const int Width = 64, Height = 48;

    // Skóra w niebieskawym świetle: Cb = 131 leży poza progami stałymi (77–127).
    private static readonly (byte Y, byte Cb, byte Cr) BluishSkin = (150, 131, 141);
    private static readonly (byte Y, byte Cb, byte Cr) Gray = (120, 128, 128);

    private static (byte[] Y, byte[] U, byte[] V) Frame((byte Y, byte Cb, byte Cr) left, (byte Y, byte Cb, byte Cr) right)
    {
        var y = new byte[Width * Height];
        var u = new byte[Width * Height / 4];
        var v = new byte[Width * Height / 4];
        for (int row = 0; row < Height; row++)
            for (int col = 0; col < Width; col++)
                y[row * Width + col] = col < Width / 2 ? left.Y : right.Y;
        for (int row = 0; row < Height / 2; row++)
        {
            for (int col = 0; col < Width / 2; col++)
            {
                var c = col < Width / 4 ? left : right;
                u[row * (Width / 2) + col] = c.Cb;
                v[row * (Width / 2) + col] = c.Cr;
            }
        }
        return (y, u, v);
    }

    private static bool Sample((byte[] Y, byte[] U, byte[] V) f, SkinTone? tone, out double fraction) =>
        YuvSkinSampler.TrySample(
            f.Y, Width, f.U, f.V, Width / 2, 1, Width, Height,
            new PixelRect(0, 0, Width, Height), requireSkin: true, out _, out fraction, tone);

    [Fact]
    public void Progi_stale_gubia_skore_w_niebieskawym_swietle_a_dopasowane_nie()
    {
        var frame = Frame(BluishSkin, BluishSkin);

        Assert.False(Sample(frame, tone: null, out double fixedFraction));
        Assert.Equal(0, fixedFraction);

        var tone = new SkinTone();
        Assert.True(Sample(frame, tone, out double adaptedFraction));
        Assert.Equal(1.0, adaptedFraction, 6);
        Assert.True(tone.IsKnown);
    }

    [Fact]
    public void Dopasowana_maska_nadal_odrzuca_szare_tlo()
    {
        var tone = new SkinTone();
        Sample(Frame(BluishSkin, BluishSkin), tone, out _);

        Assert.True(Sample(Frame(BluishSkin, Gray), tone, out double fraction));
        Assert.InRange(fraction, 0.49, 0.51);
    }

    [Fact]
    public void Odcien_podaza_za_powolna_zmiana_swiatla()
    {
        var tone = new SkinTone();
        // Barwa skóry przesuwa się stopniowo (zachód słońca, chmura): Cb od 110 do 131.
        for (int cb = 110; cb <= 131; cb++)
        {
            var frame = Frame((150, (byte)cb, 150), (150, (byte)cb, 150));
            for (int repeat = 0; repeat < 30; repeat++)
                Assert.True(Sample(frame, tone, out double fraction) && fraction > 0.99, $"Cb = {cb}");
        }
    }

    [Fact]
    public void Nagla_zmiana_swiatla_ustala_odcien_od_nowa()
    {
        var tone = new SkinTone();
        Sample(Frame((150, 100, 165), (150, 100, 165)), tone, out _);

        // Zupełnie inna barwa: pierwsza klatka nie pasuje, kolejna już tak.
        var changed = Frame(BluishSkin, BluishSkin);
        Sample(changed, tone, out _);

        Assert.True(Sample(changed, tone, out double fraction));
        Assert.Equal(1.0, fraction, 6);
    }

    [Fact]
    public void Odcien_nie_dopasowuje_sie_do_nie_skory()
    {
        var tone = new SkinTone();
        var blue = Frame((70, 200, 100), (70, 200, 100));

        Assert.False(Sample(blue, tone, out double fraction));
        Assert.Equal(0, fraction);
    }
}

public class ImageGeometryTests
{
    // Klatka z matrycy 640×480; obraz obrócony do pionu ma wtedy 480×640 (dla 90 i 270 stopni).

    [Fact]
    public void Bez_obrotu_prostokat_sie_nie_zmienia()
    {
        var rect = new PixelRect(10, 20, 110, 220);

        Assert.Equal(rect, ImageGeometry.UprightToBuffer(rect, 0, 640, 480));
    }

    [Fact]
    public void Obrot_90_lewy_gorny_rog_pionu_trafia_w_lewy_dolny_rog_klatki()
    {
        var mapped = ImageGeometry.UprightToBuffer(new PixelRect(0, 0, 100, 50), 90, 640, 480);

        Assert.Equal(new PixelRect(0, 380, 50, 480), mapped);
    }

    [Fact]
    public void Obrot_270_lewy_gorny_rog_pionu_trafia_w_prawy_gorny_rog_klatki()
    {
        var mapped = ImageGeometry.UprightToBuffer(new PixelRect(0, 0, 100, 50), 270, 640, 480);

        Assert.Equal(new PixelRect(590, 0, 640, 100), mapped);
    }

    [Fact]
    public void Obrot_180_odbija_prostokat_wzgledem_srodka()
    {
        var mapped = ImageGeometry.UprightToBuffer(new PixelRect(0, 0, 100, 50), 180, 640, 480);

        Assert.Equal(new PixelRect(540, 430, 640, 480), mapped);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void Obrot_zachowuje_pole_prostokata(int rotation)
    {
        var mapped = ImageGeometry.UprightToBuffer(new PixelRect(40, 60, 140, 260), rotation, 640, 480);

        Assert.Equal(100 * 200, mapped.Width * mapped.Height);
    }
}
