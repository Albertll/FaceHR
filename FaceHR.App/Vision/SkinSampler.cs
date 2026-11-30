using FaceHR.Core;
using OpenCvSharp;

namespace FaceHR.App.Vision;

/// <summary>
/// Liczy średni kolor skóry w zadanym obszarze. Piksele niebędące skórą (oczy, brwi, włosy, tło)
/// są odrzucane zakresem w przestrzeni YCrCb — stałym albo dopasowanym do bieżącego odcienia
/// skóry (<see cref="SkinTone"/>), jeśli został podany.
/// </summary>
public sealed class SkinSampler : IDisposable
{
    /// <summary>Domyślny najmniejszy udział skóry w obszarze, przy którym liczy się średnia z samej skóry.</summary>
    public const double DefaultMinSkinFraction = 0.3;
    private const double MinSkinFraction = DefaultMinSkinFraction;

    private readonly Mat _ycrcb = new();
    private readonly Mat _mask = new();
    private readonly Mat _small = new();

    /// <summary>
    /// Czy ostatni udany pomiar uśredniał tylko piksele z maski skóry (true),
    /// czy cały obszar, bo skóry było za mało (false).
    /// </summary>
    public bool LastUsedMask { get; private set; }

    /// <summary>
    /// Kopiuje maskę z ostatniego pomiaru (ma rozmiar mierzonego obszaru po przycięciu do klatki).
    /// Trzeba wywołać przed kolejnym <see cref="TrySample"/>, który ją nadpisze.
    /// </summary>
    public void CopyLastMask(Mat destination) => _mask.CopyTo(destination);

    /// <param name="frame">Klatka BGR.</param>
    /// <param name="region">Obszar, z którego liczona jest średnia.</param>
    /// <param name="requireSkin">
    /// Gdy true, obszar bez wystarczającej ilości skóry jest odrzucany. Gdy false,
    /// w takim przypadku używana jest średnia z całego obszaru (np. nietypowe światło).
    /// </param>
    /// <param name="meanBgr">Średni kolor w kolejności B, G, R.</param>
    /// <param name="skinFraction">Udział pikseli uznanych za skórę (0..1).</param>
    /// <param name="tone">Bieżący odcień skóry; null oznacza progi stałe.</param>
    /// <param name="adapt">Czy ta klatka ma aktualizować odcień (tak dla głównego obszaru, nie dla stref).</param>
    /// <param name="minSkinFraction">Najmniejszy udział skóry, przy którym liczy się średnia z samej skóry.</param>
    /// <param name="toneRange">Połowa szerokości zakresu barwy wokół bieżącego odcienia skóry.</param>
    /// <param name="lumaBand">
    /// Dopuszczalne odchylenie jasności piksela od średniej jasności skóry w obszarze (0,25 = ±25%);
    /// 0 wyłącza to ograniczenie.
    /// </param>
    /// <param name="maskScale">Ile razy pomniejszyć obszar przed wyznaczeniem maski; 1 = pełna rozdzielczość.</param>
    public bool TrySample(
        Mat frame, Rect region, bool requireSkin, out Scalar meanBgr, out double skinFraction,
        SkinTone? tone = null, bool adapt = true, double minSkinFraction = MinSkinFraction,
        double toneRange = SkinTone.DefaultRange, double lumaBand = 0, int maskScale = 1)
    {
        meanBgr = default;
        skinFraction = 0;

        region &= new Rect(0, 0, frame.Width, frame.Height);
        if (region.Width < 8 || region.Height < 8) return false;

        using var full = new Mat(frame, region);
        Mat view = full;
        if (maskScale > 1 && region.Width >= 4 * maskScale && region.Height >= 4 * maskScale)
        {
            // Każdy piksel pomniejszonego obrazu to średnia z bloku maskScale × maskScale, więc jego
            // szum jest maskScale razy mniejszy i rzadziej przeskakuje przez próg maski. Średni kolor
            // liczony z pomniejszonego obrazu to średnia po blokach, które przeszły maskę.
            Cv2.Resize(full, _small, new Size(region.Width / maskScale, region.Height / maskScale), 0, 0,
                InterpolationFlags.Area);
            view = _small;
            region = new Rect(0, 0, _small.Width, _small.Height);
        }
        Cv2.CvtColor(view, _ycrcb, ColorConversionCodes.BGR2YCrCb);
        int pixels = region.Width * region.Height;

        if (tone is { IsKnown: false })
        {
            // Pierwsza klatka: odcień ustalany z pikseli mieszczących się w progach stałych,
            // a gdy jest ich mało (nietypowe światło) — ze środka obszaru, gdzie prawie na pewno jest skóra.
            Cv2.InRange(_ycrcb, FixedLow, FixedHigh, _mask);
            if (Cv2.CountNonZero(_mask) >= MinSkinFraction * pixels)
            {
                Scalar m = Cv2.Mean(_ycrcb, _mask);
                tone.Observe(m.Val1, m.Val2);
            }
            else
            {
                var center = new Rect(region.Width / 4, region.Height / 4, region.Width / 2, region.Height / 2);
                using var middle = new Mat(_ycrcb, center);
                Scalar m = Cv2.Mean(middle);
                tone.Observe(m.Val1, m.Val2);
            }
        }

        Scalar low = FixedLow, high = FixedHigh;
        if (tone is not null)
        {
            var limits = tone.Limits(toneRange);
            low = new Scalar(SkinTone.LumaLow, limits.CrLow, limits.CbLow);
            high = new Scalar(SkinTone.LumaHigh, limits.CrHigh, limits.CbHigh);
        }
        Cv2.InRange(_ycrcb, low, high, _mask);
        if (lumaBand > 0 && Cv2.CountNonZero(_mask) > 0)
        {
            // Drugi przebieg: z pikseli w barwie skóry zostają te o jasności zbliżonej do ich średniej.
            double meanLuma = Cv2.Mean(_ycrcb, _mask).Val0;
            low = new Scalar(Math.Max(low.Val0, meanLuma * (1 - lumaBand)), low.Val1, low.Val2);
            high = new Scalar(Math.Min(high.Val0, meanLuma * (1 + lumaBand)), high.Val1, high.Val2);
            Cv2.InRange(_ycrcb, low, high, _mask);
        }
        int skin = Cv2.CountNonZero(_mask);
        skinFraction = skin / (double)pixels;

        // Odcień podąża za światłem tylko wtedy, gdy jest na czym go oprzeć. Gdy do bieżącego
        // odcienia nie pasuje prawie nic (nagła zmiana światła), ustalamy go od nowa.
        if (tone is not null && adapt)
        {
            if (skin >= 0.1 * pixels)
            {
                Scalar m = Cv2.Mean(_ycrcb, _mask);
                tone.Observe(m.Val1, m.Val2);
            }
            else
            {
                tone.Reset();
            }
        }

        if (skin > 0 && skinFraction >= minSkinFraction)
        {
            meanBgr = Cv2.Mean(view, _mask);
            LastUsedMask = true;
            return true;
        }

        if (requireSkin) return false;
        meanBgr = Cv2.Mean(view);
        LastUsedMask = false;
        return true;
    }

    private static readonly Scalar FixedLow = new(SkinTone.LumaLow, SkinTone.FixedCrLow, SkinTone.FixedCbLow);
    private static readonly Scalar FixedHigh = new(SkinTone.LumaHigh, SkinTone.FixedCrHigh, SkinTone.FixedCbHigh);

    public void Dispose()
    {
        _ycrcb.Dispose();
        _mask.Dispose();
        _small.Dispose();
    }
}
