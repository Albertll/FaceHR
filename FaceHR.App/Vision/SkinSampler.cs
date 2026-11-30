using OpenCvSharp;

namespace FaceHR.App.Vision;

/// <summary>
/// Liczy średni kolor skóry w zadanym obszarze. Piksele niebędące skórą
/// (oczy, brwi, włosy, tło) są odrzucane progami w przestrzeni YCrCb.
/// </summary>
public sealed class SkinSampler : IDisposable
{
    private const double MinSkinFraction = 0.3;

    private static readonly Scalar SkinLow = new(40, 133, 77);
    private static readonly Scalar SkinHigh = new(250, 173, 127);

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
    public bool TrySample(Mat frame, Rect region, bool requireSkin, out Scalar meanBgr, out double skinFraction)
    {
        meanBgr = default;
        skinFraction = 0;

        region &= new Rect(0, 0, frame.Width, frame.Height);
        if (region.Width < 8 || region.Height < 8) return false;

        using var view = new Mat(frame, region);
        Cv2.CvtColor(view, _ycrcb, ColorConversionCodes.BGR2YCrCb);
        Cv2.InRange(_ycrcb, SkinLow, SkinHigh, _mask);
        skinFraction = Cv2.CountNonZero(_mask) / (double)(region.Width * region.Height);

        if (skinFraction >= MinSkinFraction)
        {
            meanBgr = Cv2.Mean(view, _mask);
            return true;
        }

        if (requireSkin) return false;
        meanBgr = Cv2.Mean(view);
        return true;
    }

    public void Dispose()
    {
        _ycrcb.Dispose();
        _mask.Dispose();
    }
}
