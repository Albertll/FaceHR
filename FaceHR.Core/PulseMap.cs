namespace FaceHR.Core;

/// <summary>
/// Mapa pulsu: pokazuje, które części mierzonego obszaru twarzy niosą sygnał tętna.
/// Obszar jest podzielony na siatkę pól; dla każdego pola liczony jest ten sam sygnał co dla
/// całości (POS), a potem jego zgodność z pulsem z całego obszaru. Pojedynczy piksel ma za dużo
/// szumu, żeby cokolwiek z niego odczytać — pole kilkuset pikseli już nie.
/// Mapa służy wyłącznie do podglądu i nie wpływa na wynik pomiaru. Nie jest bezpieczna wątkowo.
/// </summary>
public sealed class PulseMap
{
    /// <summary>Połowa szerokości pasma wokół tętna, z którego składa się wzorzec pulsu (Hz).</summary>
    private const double ReferenceHalfBandHz = 0.3;

    /// <summary>Początek okna pomijany przy porównaniu: filtry jeszcze się w nim ustalają.</summary>
    private const double SettleSeconds = 1.0;

    private readonly double _windowSeconds;
    private readonly double _minSeconds;
    private readonly double _sampleRate;
    private readonly double _maxGapSeconds;
    private readonly List<(double Time, float[] Colors)> _frames = [];

    /// <param name="columns">Liczba pól w poziomie.</param>
    /// <param name="rows">Liczba pól w pionie.</param>
    /// <param name="windowSeconds">Z ilu ostatnich sekund liczona jest mapa.</param>
    /// <param name="minSeconds">Ile sekund danych trzeba zebrać, żeby mapa była podawana.</param>
    /// <param name="sampleRate">Częstotliwość, do której przepróbkowywane są pola (Hz).</param>
    /// <param name="maxGapSeconds">Przerwa między klatkami, po której mapa zaczyna od nowa.</param>
    public PulseMap(
        int columns, int rows, double windowSeconds = 10, double minSeconds = 6, double sampleRate = 30,
        double maxGapSeconds = 1.0)
    {
        if (columns < 1 || rows < 1) throw new ArgumentOutOfRangeException(nameof(columns));
        Columns = columns;
        Rows = rows;
        _windowSeconds = windowSeconds;
        _minSeconds = minSeconds;
        _sampleRate = sampleRate;
        _maxGapSeconds = maxGapSeconds;
    }

    public int Columns { get; }

    public int Rows { get; }

    /// <summary>Liczba pól siatki.</summary>
    public int CellCount => Columns * Rows;

    public void Reset() => _frames.Clear();

    /// <summary>Dodaje średnie kolory pól z jednej klatki.</summary>
    /// <param name="timeSeconds">Rosnący znacznik czasu klatki w sekundach.</param>
    /// <param name="colors">
    /// Średni kolor każdego pola, wierszami od lewego górnego: R, G, B kolejnych pól
    /// (3 × <see cref="CellCount"/> wartości). Tablica jest kopiowana.
    /// </param>
    public void Add(double timeSeconds, ReadOnlySpan<float> colors)
    {
        if (colors.Length != 3 * CellCount)
            throw new ArgumentException("Oczekiwano trzech wartości na każde pole siatki.", nameof(colors));
        if (_frames.Count > 0)
        {
            double delta = timeSeconds - _frames[^1].Time;
            if (delta <= 0) return;
            if (delta > _maxGapSeconds) _frames.Clear();
        }

        _frames.Add((timeSeconds, colors.ToArray()));
        double cutoff = timeSeconds - _windowSeconds;
        int remove = 0;
        while (remove < _frames.Count && _frames[remove].Time < cutoff) remove++;
        if (remove > 0) _frames.RemoveRange(0, remove);
    }

    /// <summary>
    /// Liczy mapę dla podanego tętna: dla każdego pola (wierszami od lewego górnego) zgodność jego
    /// sygnału z pulsem całego obszaru, od 0 (brak) do 1 (pole niesie czysty puls). Samo zaszumione
    /// pole daje przypadkowo do ok. 0,3. Null, gdy danych jest jeszcze za mało.
    /// </summary>
    public double[]? Compute(double bpm)
    {
        if (_frames.Count < 2 || _frames[^1].Time - _frames[0].Time < _minSeconds) return null;

        double fs = _sampleRate;
        double t0 = _frames[0].Time;
        int n = (int)Math.Floor((_frames[^1].Time - t0) * fs) + 1;
        int cells = CellCount;

        // Przepróbkowanie do stałej siatki czasu: położenie każdej próbki między klatkami jest
        // wspólne dla wszystkich pól, więc wyznaczamy je raz.
        var index = new int[n];
        var blend = new double[n];
        int j = 0;
        for (int i = 0; i < n; i++)
        {
            double t = t0 + i / fs;
            while (j < _frames.Count - 2 && _frames[j + 1].Time < t) j++;
            index[i] = j;
            blend[i] = Math.Clamp((t - _frames[j].Time) / (_frames[j + 1].Time - _frames[j].Time), 0, 1);
        }

        var signals = new double[cells][];
        var sumR = new double[n];
        var sumG = new double[n];
        var sumB = new double[n];
        var r = new double[n];
        var g = new double[n];
        var b = new double[n];
        for (int cell = 0; cell < cells; cell++)
        {
            bool usable = true;
            for (int i = 0; i < n; i++)
            {
                float[] from = _frames[index[i]].Colors, to = _frames[index[i] + 1].Colors;
                double u = blend[i];
                r[i] = from[3 * cell] + u * (to[3 * cell] - from[3 * cell]);
                g[i] = from[3 * cell + 1] + u * (to[3 * cell + 1] - from[3 * cell + 1]);
                b[i] = from[3 * cell + 2] + u * (to[3 * cell + 2] - from[3 * cell + 2]);
                // Pole czarne albo bez danych (poza kadrem) nie ma czego mierzyć.
                if (!(r[i] > 1 && g[i] > 1 && b[i] > 1)) usable = false;
            }
            if (!usable) continue;

            for (int i = 0; i < n; i++)
            {
                sumR[i] += r[i];
                sumG[i] += g[i];
                sumB[i] += b[i];
            }
            signals[cell] = SignalMath.BandPass(SignalMath.Pos(r, g, b, fs), fs, 0.7, 3.0);
        }

        // Wzorzec pulsu: sygnał ze średniego koloru wszystkich pól, zawężony do okolicy tętna,
        // żeby wspólne dla całej twarzy zakłócenia (światło, ruch) nie udawały pulsu.
        double hz = bpm / 60.0;
        double low = Math.Max(0.5, hz - ReferenceHalfBandHz), high = hz + ReferenceHalfBandHz;
        double[] reference = SignalMath.BandPass(SignalMath.Pos(sumR, sumG, sumB, fs), fs, low, high);
        reference = SignalMath.BandPass(reference, fs, low, high);

        int skip = Math.Min(n / 4, (int)(SettleSeconds * fs));
        double referencePower = 0;
        for (int i = skip; i < n; i++) referencePower += reference[i] * reference[i];

        var map = new double[cells];
        if (referencePower <= 0) return map;
        for (int cell = 0; cell < cells; cell++)
        {
            if (signals[cell] is not { } signal) continue;
            double cross = 0, power = 0;
            for (int i = skip; i < n; i++)
            {
                cross += signal[i] * reference[i];
                power += signal[i] * signal[i];
            }
            if (power <= 0) continue;
            // Ujemna zgodność (przebieg w przeciwfazie) to nie puls, tylko zakłócenie.
            map[cell] = Math.Clamp(cross / Math.Sqrt(power * referencePower), 0, 1);
        }
        return map;
    }
}
