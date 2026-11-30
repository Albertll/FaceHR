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
    private const double MinSkinFraction = 0.3;

    private readonly Mat _ycrcb = new();
    private readonly Mat _mask = new();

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
    public bool TrySample(
        Mat frame, Rect region, bool requireSkin, out Scalar meanBgr, out double skinFraction,
        SkinTone? tone = null, bool adapt = true)
    {
        meanBgr = default;
        skinFraction = 0;

        region &= new Rect(0, 0, frame.Width, frame.Height);
        if (region.Width < 8 || region.Height < 8) return false;

        using var view = new Mat(frame, region);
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

        Scalar low = tone is null ? FixedLow : new Scalar(SkinTone.LumaLow, tone.CrLow, tone.CbLow);
        Scalar high = tone is null ? FixedHigh : new Scalar(SkinTone.LumaHigh, tone.CrHigh, tone.CbHigh);
        Cv2.InRange(_ycrcb, low, high, _mask);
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

        if (skinFraction >= MinSkinFraction)
        {
            meanBgr = Cv2.Mean(view, _mask);
            return true;
        }

        if (requireSkin) return false;
        meanBgr = Cv2.Mean(view);
        return true;
    }

    private static readonly Scalar FixedLow = new(SkinTone.LumaLow, SkinTone.FixedCrLow, SkinTone.FixedCbLow);
    private static readonly Scalar FixedHigh = new(SkinTone.LumaHigh, SkinTone.FixedCrHigh, SkinTone.FixedCbHigh);

    public void Dispose()
    {
        _ycrcb.Dispose();
        _mask.Dispose();
    }
}
