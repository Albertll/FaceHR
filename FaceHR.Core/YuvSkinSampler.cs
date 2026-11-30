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
/// Liczy średni kolor skóry bezpośrednio z klatki YUV 4:2:0 (format kamer w telefonach).
/// Progi skóry są te same co w wersji na komputer — tam obraz jest przeliczany do YCrCb,
/// tutaj kamera podaje go w tej przestrzeni od razu.
/// </summary>
public static class YuvSkinSampler
{
    private const double MinSkinFraction = 0.3;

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
        out double skinFraction)
    {
        color = default;
        skinFraction = 0;

        region = region.ClampTo(width, height);
        int cxStart = (region.Left + 1) / 2, cxEnd = region.Right / 2;
        int cyStart = (region.Top + 1) / 2, cyEnd = region.Bottom / 2;
        if (cxEnd - cxStart < 4 || cyEnd - cyStart < 4) return false;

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

                if (y4 >= 4 * 40 && y4 <= 4 * 250 && v >= 133 && v <= 173 && u >= 77 && u <= 127)
                {
                    skinY += y4;
                    skinU += u;
                    skinV += v;
                    skin++;
                }
            }
        }

        skinFraction = (double)skin / all;
        if (skinFraction >= MinSkinFraction)
        {
            color = ToRgb(skinY / (4.0 * skin), (double)skinU / skin, (double)skinV / skin);
            return true;
        }

        if (requireSkin) return false;
        color = ToRgb(allY / (4.0 * all), (double)allU / all, (double)allV / all);
        return true;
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
