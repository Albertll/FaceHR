namespace FaceHR.Core;

/// <summary>Prostokąt w pikselach; prawa i dolna krawędź są wyłączone.</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public PixelRect ClampTo(int width, int height) => new(
        Math.Clamp(Left, 0, width),
        Math.Clamp(Top, 0, height),
        Math.Clamp(Right, 0, width),
        Math.Clamp(Bottom, 0, height));
}

/// <summary>
/// Odcień skóry mierzonej osoby w bieżącym świetle (składowe barwy Cr i Cb). Sztywne progi skóry
/// zawodzą, gdy światło ma inną barwę: w nagraniach przy niebieskawym oświetleniu maska obejmowała
/// tylko 42–49% twarzy, jej brzeg przecinał środek rozkładu kolorów i zestaw pikseli migotał —
/// mediana SNR spadała z ok. 2,6 dB do −0,9 dB. Tutaj zakres skóry jest wyśrodkowany na tym,
/// co faktycznie widać, i powoli podąża za zmianami światła. Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class SkinTone
{
    // Progi stałe: używane, dopóki odcień nie jest znany (pierwsza klatka).
    public const int FixedCrLow = 133, FixedCrHigh = 173, FixedCbLow = 77, FixedCbHigh = 127;
    public const int LumaLow = 40, LumaHigh = 250;

    /// <summary>Połowa szerokości zakresu wokół bieżącego odcienia.</summary>
    public const double DefaultRange = 15;
    private const double Range = DefaultRange;

    /// <summary>
    /// Zakres barwy uznawanej za skórę przy podanej połowie szerokości. Węższy zakres zostawia
    /// tylko piksele najbliższe typowemu odcieniowi (bez oczu, brwi, zarostu, cieni).
    /// </summary>
    public (double CrLow, double CrHigh, double CbLow, double CbHigh) Limits(double range = DefaultRange) => IsKnown
        ? (Math.Max(CrFloor, Cr - range), Cr + range, Cb - range, Math.Min(CbCeiling, Cb + range))
        : (FixedCrLow, FixedCrHigh, FixedCbLow, FixedCbHigh);

    /// <summary>Skóra jest zawsze wyraźnie czerwieńsza od szarości (Cr = 128), a nie bardziej niebieska.</summary>
    private const double CrFloor = 130, CbCeiling = 135;

    /// <summary>Jak szybko odcień podąża za nowymi klatkami (ok. 0,7 s przy 30 kl./s).</summary>
    private const double Adaptation = 0.05;

    public bool IsKnown { get; private set; }

    public double Cr { get; private set; }

    public double Cb { get; private set; }

    public double CrLow => IsKnown ? Math.Max(CrFloor, Cr - Range) : FixedCrLow;

    public double CrHigh => IsKnown ? Cr + Range : FixedCrHigh;

    public double CbLow => IsKnown ? Cb - Range : FixedCbLow;

    public double CbHigh => IsKnown ? Math.Min(CbCeiling, Cb + Range) : FixedCbHigh;

    public void Reset() => IsKnown = false;

    /// <summary>Uwzględnia średnią barwę pikseli uznanych za skórę w bieżącej klatce.</summary>
    public void Observe(double meanCr, double meanCb)
    {
        // Granice trzymają odcień w obszarze, w którym może leżeć ludzka skóra.
        meanCr = Math.Clamp(meanCr, 135, 180);
        meanCb = Math.Clamp(meanCb, 80, 128);
        if (!IsKnown)
        {
            (Cr, Cb) = (meanCr, meanCb);
            IsKnown = true;
        }
        else
        {
            Cr += Adaptation * (meanCr - Cr);
            Cb += Adaptation * (meanCb - Cb);
        }
    }
}

/// <summary>
/// Liczy średni kolor skóry bezpośrednio z klatki YUV 4:2:0 (format kamer w telefonach).
/// Progi skóry są te same co w wersji na komputer — tam obraz jest przeliczany do YCrCb,
/// tutaj kamera podaje go w tej przestrzeni od razu.
/// </summary>
public static class YuvSkinSampler
{
    /// <summary>Domyślny najmniejszy udział skóry w obszarze, przy którym liczy się średnia z samej skóry.</summary>
    public const double DefaultMinSkinFraction = 0.3;
    private const double MinSkinFraction = DefaultMinSkinFraction;

    /// <param name="yPlane">Płaszczyzna jasności.</param>
    /// <param name="yRowStride">Liczba bajtów na wiersz płaszczyzny jasności.</param>
    /// <param name="uPlane">Płaszczyzna Cb (próbkowana co drugi piksel w obu kierunkach).</param>
    /// <param name="vPlane">Płaszczyzna Cr.</param>
    /// <param name="uvRowStride">Liczba bajtów na wiersz płaszczyzn koloru.</param>
    /// <param name="uvPixelStride">Odstęp między kolejnymi próbkami koloru w wierszu (1 lub 2).</param>
    /// <param name="width">Szerokość klatki w pikselach.</param>
    /// <param name="height">Wysokość klatki w pikselach.</param>
    /// <param name="region">Obszar pomiaru we współrzędnych klatki.</param>
    /// <param name="requireSkin">
    /// Gdy true, obszar bez wystarczającej ilości skóry jest odrzucany; gdy false,
    /// używana jest wtedy średnia z całego obszaru.
    /// </param>
    /// <param name="color">Średni kolor przeliczony na RGB.</param>
    /// <param name="skinFraction">Udział próbek uznanych za skórę (0..1).</param>
    /// <param name="minSkinFraction">Najmniejszy udział skóry, przy którym liczy się średnia z samej skóry.</param>
    /// <param name="toneRange">Połowa szerokości zakresu barwy wokół bieżącego odcienia skóry.</param>
    /// <param name="lumaBand">
    /// Dopuszczalne odchylenie jasności próbki od średniej jasności skóry w obszarze (0,25 = ±25%);
    /// 0 wyłącza to ograniczenie.
    /// </param>
    public static bool TrySample(
        ReadOnlySpan<byte> yPlane,
        int yRowStride,
        ReadOnlySpan<byte> uPlane,
        ReadOnlySpan<byte> vPlane,
        int uvRowStride,
        int uvPixelStride,
        int width,
        int height,
        PixelRect region,
        bool requireSkin,
        out (double R, double G, double B) color,
        out double skinFraction,
        SkinTone? tone = null,
        bool adapt = true,
        double minSkinFraction = MinSkinFraction,
        double toneRange = SkinTone.DefaultRange,
        double lumaBand = 0)
    {
        color = default;
        skinFraction = 0;

        region = region.ClampTo(width, height);
        if ((region.Right / 2) - ((region.Left + 1) / 2) < 4 || (region.Bottom / 2) - ((region.Top + 1) / 2) < 4)
            return false;

        if (tone is { IsKnown: false })
        {
            // Pierwsza klatka: odcień ustalany z pikseli mieszczących się w progach stałych,
            // a gdy jest ich mało (nietypowe światło) — ze środka obszaru, gdzie prawie na pewno jest skóra.
            Sums first = Accumulate(
                yPlane, yRowStride, uPlane, vPlane, uvRowStride, uvPixelStride, region,
                SkinTone.FixedCrLow, SkinTone.FixedCrHigh, SkinTone.FixedCbLow, SkinTone.FixedCbHigh);
            if (first.Skin >= MinSkinFraction * first.All)
            {
                tone.Observe((double)first.SkinV / first.Skin, (double)first.SkinU / first.Skin);
            }
            else
            {
                var center = new PixelRect(
                    region.Left + region.Width / 4, region.Top + region.Height / 4,
                    region.Right - region.Width / 4, region.Bottom - region.Height / 4);
                Sums middle = Accumulate(
                    yPlane, yRowStride, uPlane, vPlane, uvRowStride, uvPixelStride, center, 0, 255, 0, 255);
                if (middle.All > 0) tone.Observe((double)middle.AllV / middle.All, (double)middle.AllU / middle.All);
            }
        }

        var limits = tone?.Limits(toneRange)
            ?? (SkinTone.FixedCrLow, SkinTone.FixedCrHigh, SkinTone.FixedCbLow, SkinTone.FixedCbHigh);
        Sums sums = Accumulate(
            yPlane, yRowStride, uPlane, vPlane, uvRowStride, uvPixelStride, region,
            limits.CrLow, limits.CrHigh, limits.CbLow, limits.CbHigh);
        if (lumaBand > 0 && sums.Skin > 0)
        {
            // Drugi przebieg: z pikseli w barwie skóry zostają te o jasności zbliżonej do ich średniej.
            double meanLuma4 = (double)sums.SkinY / sums.Skin;
            sums = Accumulate(
                yPlane, yRowStride, uPlane, vPlane, uvRowStride, uvPixelStride, region,
                limits.CrLow, limits.CrHigh, limits.CbLow, limits.CbHigh,
                Math.Max(4 * SkinTone.LumaLow, meanLuma4 * (1 - lumaBand)),
                Math.Min(4 * SkinTone.LumaHigh, meanLuma4 * (1 + lumaBand)));
        }
        if (sums.All == 0) return false;

        skinFraction = (double)sums.Skin / sums.All;
        // Odcień podąża za światłem tylko wtedy, gdy jest na czym go oprzeć. Gdy do bieżącego
        // odcienia nie pasuje prawie nic (nagła zmiana światła), ustalamy go od nowa.
        if (tone is not null && adapt)
        {
            if (sums.Skin >= 0.1 * sums.All)
                tone.Observe((double)sums.SkinV / sums.Skin, (double)sums.SkinU / sums.Skin);
            else
                tone.Reset();
        }

        if (sums.Skin > 0 && skinFraction >= minSkinFraction)
        {
            color = ToRgb(sums.SkinY / (4.0 * sums.Skin), (double)sums.SkinU / sums.Skin, (double)sums.SkinV / sums.Skin);
            return true;
        }

        if (requireSkin) return false;
        color = ToRgb(sums.AllY / (4.0 * sums.All), (double)sums.AllU / sums.All, (double)sums.AllV / sums.All);
        return true;
    }

    private readonly record struct Sums(
        int All, int Skin, long AllY, long AllU, long AllV, long SkinY, long SkinU, long SkinV);

    /// <summary>Sumuje jasność i barwę wszystkich próbek obszaru oraz tych, które mieszczą się w zakresie skóry.</summary>
    private static Sums Accumulate(
        ReadOnlySpan<byte> yPlane, int yRowStride,
        ReadOnlySpan<byte> uPlane, ReadOnlySpan<byte> vPlane, int uvRowStride, int uvPixelStride,
        PixelRect region,
        double crLow, double crHigh, double cbLow, double cbHigh,
        double lumaLow4 = 4 * SkinTone.LumaLow, double lumaHigh4 = 4 * SkinTone.LumaHigh)
    {
        int cxStart = (region.Left + 1) / 2, cxEnd = region.Right / 2;
        int cyStart = (region.Top + 1) / 2, cyEnd = region.Bottom / 2;

        long allY = 0, allU = 0, allV = 0, skinY = 0, skinU = 0, skinV = 0;
        int all = 0, skin = 0;
        for (int cy = cyStart; cy < cyEnd; cy++)
        {
            int uvRow = cy * uvRowStride;
            int yRow0 = cy * 2 * yRowStride;
            int yRow1 = yRow0 + yRowStride;
            for (int cx = cxStart; cx < cxEnd; cx++)
            {
                int uvIndex = uvRow + cx * uvPixelStride;
                int u = uPlane[uvIndex];
                int v = vPlane[uvIndex];
                int x = cx * 2;
                // Jasność uśredniona z czterech pikseli przypadających na jedną próbkę koloru.
                int y4 = yPlane[yRow0 + x] + yPlane[yRow0 + x + 1] + yPlane[yRow1 + x] + yPlane[yRow1 + x + 1];

                allY += y4;
                allU += u;
                allV += v;
                all++;

                if (y4 >= lumaLow4 && y4 <= lumaHigh4 &&
                    v >= crLow && v <= crHigh && u >= cbLow && u <= cbHigh)
                {
                    skinY += y4;
                    skinU += u;
                    skinV += v;
                    skin++;
                }
            }
        }
        return new Sums(all, skin, allY, allU, allV, skinY, skinU, skinV);
    }

    /// <summary>
    /// Średni kolor całego obszaru, bez odróżniania skóry — dla palca przyłożonego do obiektywu,
    /// gdzie cały kadr jest palcem, a progi skóry (dobrane dla twarzy) nie mają zastosowania.
    /// </summary>
    public static bool TryMean(
        ReadOnlySpan<byte> yPlane,
        int yRowStride,
        ReadOnlySpan<byte> uPlane,
        ReadOnlySpan<byte> vPlane,
        int uvRowStride,
        int uvPixelStride,
        int width,
        int height,
        PixelRect region,
        out (double R, double G, double B) color)
    {
        color = default;
        region = region.ClampTo(width, height);
        int cxStart = (region.Left + 1) / 2, cxEnd = region.Right / 2;
        int cyStart = (region.Top + 1) / 2, cyEnd = region.Bottom / 2;
        if (cxEnd - cxStart < 4 || cyEnd - cyStart < 4) return false;

        long sumY = 0, sumU = 0, sumV = 0;
        int count = 0;
        for (int cy = cyStart; cy < cyEnd; cy++)
        {
            int uvRow = cy * uvRowStride;
            int yRow0 = cy * 2 * yRowStride;
            int yRow1 = yRow0 + yRowStride;
            for (int cx = cxStart; cx < cxEnd; cx++)
            {
                int uvIndex = uvRow + cx * uvPixelStride;
                int x = cx * 2;
                sumY += yPlane[yRow0 + x] + yPlane[yRow0 + x + 1] + yPlane[yRow1 + x] + yPlane[yRow1 + x + 1];
                sumU += uPlane[uvIndex];
                sumV += vPlane[uvIndex];
                count++;
            }
        }

        color = ToRgb(sumY / (4.0 * count), (double)sumU / count, (double)sumV / count);
        return true;
    }

    /// <summary>
    /// Czy kolor wygląda jak palec zakrywający obiektyw: obraz wyraźnie czerwony
    /// (światło przechodzi przez tkankę) i nie całkiem ciemny.
    /// </summary>
    public static bool LooksLikeFinger((double R, double G, double B) color) =>
        color.R >= 25 && color.R > 1.4 * color.G && color.R > 1.4 * color.B;

    /// <summary>Przeliczenie YCbCr → RGB (BT.601, pełny zakres).</summary>
    public static (double R, double G, double B) ToRgb(double y, double cb, double cr) => (
        y + 1.402 * (cr - 128),
        y - 0.344136 * (cb - 128) - 0.714136 * (cr - 128),
        y + 1.772 * (cb - 128));
}

/// <summary>Przeliczenia współrzędnych między obrazem „na wprost” a klatką z matrycy.</summary>
public static class ImageGeometry
{
    /// <summary>
    /// Przenosi prostokąt z obrazu obróconego do pionu (tak widzi go wykrywanie twarzy)
    /// do współrzędnych nieobróconej klatki z matrycy.
    /// </summary>
    /// <param name="upright">Prostokąt w obrazie obróconym do pionu.</param>
    /// <param name="rotationDegrees">O ile stopni zgodnie z ruchem wskazówek trzeba obrócić klatkę, by stała pionowo (0, 90, 180, 270).</param>
    /// <param name="bufferWidth">Szerokość klatki z matrycy.</param>
    /// <param name="bufferHeight">Wysokość klatki z matrycy.</param>
    public static PixelRect UprightToBuffer(PixelRect upright, int rotationDegrees, int bufferWidth, int bufferHeight)
    {
        (int x0, int y0) = Map(upright.Left, upright.Top);
        (int x1, int y1) = Map(upright.Right, upright.Bottom);
        return new PixelRect(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1))
            .ClampTo(bufferWidth, bufferHeight);

        (int X, int Y) Map(int x, int y) => ((rotationDegrees % 360 + 360) % 360) switch
        {
            90 => (y, bufferHeight - x),
            180 => (bufferWidth - x, bufferHeight - y),
            270 => (bufferWidth - y, x),
            _ => (x, y),
        };
    }
}
