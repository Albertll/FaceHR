namespace FaceHR.Core;

/// <summary>Najbardziej prawdopodobna przyczyna słabego pomiaru z twarzy.</summary>
public enum MeasurementHint
{
    None,

    /// <summary>Twarz jest bardzo ciemna.</summary>
    TooDark,

    /// <summary>Twarz jest prześwietlona — jasne miejsca tracą szczegóły koloru.</summary>
    Overexposed,

    /// <summary>Kamera zwolniła, bo wydłużyła czas naświetlania (za mało światła).</summary>
    LowFrameRate,

    /// <summary>Twarz zajmuje mały kawałek kadru.</summary>
    TooFar,

    /// <summary>Głowa się porusza.</summary>
    Moving,
}

/// <summary>
/// Zamienia liczby z diagnostyki na jedną podpowiedź, co poprawić. Progi wynikają z nagrań:
/// po ściemnieniu kamerka spadała z 30 do ok. 17 klatek/s i pomiar wyraźnie się pogarszał,
/// a przy twarzy szerokości ok. 20% kadru pomiar jeszcze działał dobrze.
/// </summary>
public static class MeasurementHints
{
    public const double DarkBelow = 50;
    public const double OverexposedAbove = 232;
    public const double LowFrameRateBelow = 18.5;
    public const double FarBelowFraction = 0.14;
    public const double MovingAbove = 0.04;

    /// <param name="fps">Zmierzona liczba klatek na sekundę (0 = jeszcze nieznana).</param>
    /// <param name="brightness">Średnia jasność mierzonej skóry (0–255) albo null.</param>
    /// <param name="faceWidthFraction">Szerokość twarzy jako ułamek szerokości kadru albo null.</param>
    /// <param name="motion">Przesunięcie twarzy w ostatniej sekundzie jako ułamek jej szerokości albo null.</param>
    public static MeasurementHint Pick(double fps, double? brightness, double? faceWidthFraction, double? motion)
    {
        if (brightness < DarkBelow) return MeasurementHint.TooDark;
        if (brightness > OverexposedAbove) return MeasurementHint.Overexposed;
        if (fps > 0 && fps < LowFrameRateBelow) return MeasurementHint.LowFrameRate;
        if (faceWidthFraction < FarBelowFraction) return MeasurementHint.TooFar;
        if (motion > MovingAbove) return MeasurementHint.Moving;
        return MeasurementHint.None;
    }

    /// <summary>Jasność (luma) średniego koloru skóry.</summary>
    public static double Brightness((double R, double G, double B) color) =>
        0.299 * color.R + 0.587 * color.G + 0.114 * color.B;

    /// <summary>Podpowiedź jako zdanie dla użytkownika; pusty tekst dla <see cref="MeasurementHint.None"/>.</summary>
    public static string Text(MeasurementHint hint) => hint switch
    {
        MeasurementHint.TooDark => "Za ciemno — doświetl twarz od przodu.",
        MeasurementHint.Overexposed => "Twarz jest prześwietlona — przygaś światło albo odsuń je od twarzy.",
        MeasurementHint.LowFrameRate => "Kamera zwolniła z braku światła — doświetl twarz od przodu.",
        MeasurementHint.TooFar => "Twarz jest mała w kadrze — przysuń się do kamery.",
        MeasurementHint.Moving => "Ruch zakłóca pomiar — postaraj się nie ruszać głową.",
        _ => "",
    };
}

/// <summary>Skala pionowa wykresu tętna, wspólna dla komputera i telefonu.</summary>
public static class TrendAxis
{
    /// <summary>Zakres osi tętna: pełne dziesiątki z zapasem wokół odczytów, co najmniej 30/min.</summary>
    public static (double Low, double High) Range(IEnumerable<double> readings)
    {
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (double value in readings)
        {
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }
        if (double.IsInfinity(min)) return (60, 90);

        double low = Math.Floor((min - 3) / 10) * 10;
        double high = Math.Ceiling((max + 3) / 10) * 10;
        while (high - low < 30)
        {
            // Rozszerzanie po stronie z mniejszym zapasem utrzymuje odczyty mniej więcej na środku.
            if ((min - low) <= (high - max)) low -= 10; else high += 10;
        }
        return (low, high);
    }
}
