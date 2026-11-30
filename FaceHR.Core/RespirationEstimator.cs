using System.Numerics;
using MathNet.Numerics.IntegralTransforms;

namespace FaceHR.Core;

/// <summary>Wynik jednej próby wyznaczenia częstości oddechu.</summary>
/// <param name="BreathsPerMinute">Odczyt z połączonych sygnałów albo null, gdy w oknie był ruch lub brak wyraźnego piku.</param>
/// <param name="Chrominance">Odczyt z samych powolnych zmian odcienia skóry.</param>
/// <param name="Amplitude">Odczyt z samych zmian siły pulsu.</param>
/// <param name="Frequency">Odczyt z samych zmian chwilowej częstotliwości pulsu.</param>
/// <param name="Motion">Odczyt z samego pionowego ruchu twarzy (null, gdy położenie twarzy nie było podawane).</param>
/// <param name="Quality">Udział mocy piku w paśmie oddechowym połączonego widma (0..1).</param>
/// <param name="Calm">Czy w oknie nie było gwałtownych zmian koloru (ruchu).</param>
/// <param name="WindowSeconds">Długość przeanalizowanego okna.</param>
/// <param name="Agreeing">Ile sygnałów z osobna wskazuje to samo tempo co wynik połączony.</param>
public sealed record RespirationResult(
    double? BreathsPerMinute,
    double? Chrominance,
    double? Amplitude,
    double? Frequency,
    double? Motion,
    double Quality,
    bool Calm,
    double WindowSeconds,
    int Agreeing = 0);

/// <summary>
/// EKSPERYMENTALNE wyznaczanie częstości oddechu. Oddech zostawia ślad w kilku miejscach naraz:
/// powoli zmienia odcień skóry, siłę i chwilową częstotliwość pulsu, a także lekko porusza głową.
/// Żaden z tych śladów osobno nie jest wiarygodny (każdy bywa zdominowany przez coś innego,
/// np. powolne wahania krążenia ok. 0,1–0,15 Hz), więc ich widma są mnożone: zostaje to,
/// co powtarza się we wszystkich. Pasmo: 6–30 oddechów/min, okno 30 s.
/// Na jednym teście z oddechem w znanym tempie (15 i 6 na minutę) mediana wyniku różniła się
/// od wzorca o mniej niż 1 oddech/min, ale ok. 30% pojedynczych odczytów było błędnych
/// i nie ma wskaźnika, który by je pewnie odróżniał. Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class RespirationEstimator
{
    public const double WindowSeconds = 30;
    public const double MinWindowSeconds = 24;

    private const double SampleRate = 30;
    private const int FftSize = 8192;
    private const double LowHz = 0.1;
    private const double HighHz = 0.5;
    private const double DriftHz = 0.08;
    private const double MaxGapSeconds = 1.0;

    /// <summary>Największa dopuszczalna względna zmiana koloru między sąsiednimi odcinkami 0,3 s.</summary>
    private const double CalmThreshold = 0.02;

    /// <summary>
    /// Ile sygnałów musi z osobna wskazywać to samo tempo (do 2 oddechów/min) co wynik połączony.
    /// UWAGA: to słaba ochrona. Na samym szumie (bez oddechu) liczba i tak pojawia się przez
    /// ok. 46% czasu, bo połączone widmo zawsze ma jakiś pik, a sąsiednie okna są do siebie
    /// podobne. Wymaganie trzech sygnałów obniża to do 20%, ale odcina prawdziwy oddech 15/min
    /// z testu, więc zostają dwa. Pomiar ma sens tylko wtedy, gdy przed kamerą jest oddychająca osoba.
    /// </summary>
    private const int MinAgreeingSources = 2;
    private const double AgreementTolerance = 2.0;

    private static readonly double BinHz = SampleRate / FftSize;
    private static readonly int KLow = (int)Math.Ceiling(LowHz / BinHz);
    private static readonly int KHigh = (int)Math.Floor(HighHz / BinHz);
    private static readonly int BandBins = KHigh - KLow + 1;

    private readonly List<Sample> _samples = new();
    private readonly Complex[] _fft = new Complex[FftSize];

    private readonly record struct Sample(double Time, double R, double G, double B, double FaceY, double FaceWidth);

    public double BufferedSeconds => _samples.Count < 2 ? 0 : _samples[^1].Time - _samples[0].Time;

    public void Reset() => _samples.Clear();

    /// <param name="timeSeconds">Rosnący znacznik czasu klatki.</param>
    /// <param name="faceCenterY">Pionowe położenie środka twarzy w pikselach (NaN, gdy nieznane).</param>
    /// <param name="faceWidth">Szerokość twarzy w pikselach (NaN, gdy nieznana).</param>
    public void Add(
        double timeSeconds, double r, double g, double b,
        double faceCenterY = double.NaN, double faceWidth = double.NaN)
    {
        if (_samples.Count > 0)
        {
            double delta = timeSeconds - _samples[^1].Time;
            if (delta <= 0) return;
            if (delta > MaxGapSeconds) _samples.Clear();
        }

        _samples.Add(new Sample(timeSeconds, r, g, b, faceCenterY, faceWidth));

        double cutoff = timeSeconds - WindowSeconds;
        int remove = 0;
        while (remove < _samples.Count && _samples[remove].Time < cutoff) remove++;
        if (remove > 0) _samples.RemoveRange(0, remove);
    }

    /// <summary>Zwraca bieżącą estymację albo null, gdy danych jest za mało.</summary>
    public RespirationResult? Estimate()
    {
        double span = BufferedSeconds;
        if (span < MinWindowSeconds) return null;

        bool hasFace = _samples.TrueForAll(s => !double.IsNaN(s.FaceY) && s.FaceWidth > 0);
        Resample(hasFace, out double[] r, out double[] g, out double[] b, out double[] faceY, out double[] faceSize);
        int n = r.Length;
        double meanR = r.Average(), meanG = g.Average(), meanB = b.Average();
        if (meanR <= 0 || meanG <= 0 || meanB <= 0) return null;

        bool calm = IsCalm(r, g, b);

        // 1. Powolne zmiany odcienia: rzut jak w POS, ale na całym oknie, więc wspólne
        //    zmiany jasności (światło, drobny ruch) się znoszą.
        var s1 = new double[n];
        var s2 = new double[n];
        for (int i = 0; i < n; i++)
        {
            double rn = r[i] / meanR, gn = g[i] / meanG, bn = b[i] / meanB;
            s1[i] = gn - bn;
            s2[i] = -2 * rn + gn + bn;
        }
        double[] slow1 = BandLimit(s1, LowHz, HighHz);
        double[] slow2 = BandLimit(s2, LowHz, HighHz);
        double deviation2 = SignalMath.StdDev(slow2);
        double alpha = deviation2 > 1e-12 ? SignalMath.StdDev(slow1) / deviation2 : 0;
        var chrominance = new double[n];
        for (int i = 0; i < n; i++) chrominance[i] = slow1[i] + alpha * slow2[i];

        // 2 i 3. Siła i chwilowa częstotliwość pulsu.
        PulseModulation(r, g, b, out double[] amplitude, out double[] frequency);

        var spectra = new List<double[]>
        {
            BandSpectrum(chrominance),
            BandSpectrum(amplitude),
            BandSpectrum(frequency),
        };

        // 4 i 5. Ruch głowy w rytm oddechu: położenie w pionie i rozmiar (zbliżanie/oddalanie).
        double[]? motionSpectrum = null;
        if (hasFace)
        {
            motionSpectrum = BandSpectrum(faceY);
            spectra.Add(motionSpectrum);
            spectra.Add(BandSpectrum(faceSize));
        }

        double[] fused = Fuse(spectra);
        double? fusedRate = PeakRate(fused);
        double quality = fusedRate is null ? 0 : PeakQuality(fused, span);

        int agreeing = 0;
        if (fusedRate is { } rate)
        {
            foreach (double[] spectrum in spectra)
            {
                if (PeakRate(spectrum) is { } own && Math.Abs(own - rate) <= AgreementTolerance) agreeing++;
            }
        }

        bool accepted = calm && agreeing >= MinAgreeingSources;
        return new RespirationResult(
            accepted ? fusedRate : null,
            PeakRate(spectra[0]),
            PeakRate(spectra[1]),
            PeakRate(spectra[2]),
            motionSpectrum is null ? null : PeakRate(motionSpectrum),
            quality,
            calm,
            span,
            agreeing);
    }

    /// <summary>Średnia geometryczna widm: pik musi być obecny we wszystkich, żeby przetrwać.</summary>
    private static double[] Fuse(List<double[]> spectra)
    {
        var fused = new double[BandBins + 2];
        for (int k = 0; k < fused.Length; k++)
        {
            double log = 0;
            foreach (double[] spectrum in spectra) log += Math.Log(spectrum[k] + 1e-9);
            fused[k] = Math.Exp(log / spectra.Count);
        }
        return fused;
    }

    /// <summary>
    /// Obwiednia i chwilowa częstotliwość pulsu z sygnału analitycznego w paśmie wokół tętna.
    /// </summary>
    private void PulseModulation(double[] r, double[] g, double[] b, out double[] amplitude, out double[] frequency)
    {
        double[] pulse = SignalMath.BandPass(
            SignalMath.Pos(r, g, b, SampleRate, equalizeSegments: false), SampleRate, 0.7, 3.0);
        int n = pulse.Length;

        // Częstość tętna w tym oknie.
        Array.Clear(_fft);
        for (int i = 0; i < n; i++) _fft[i] = new Complex(pulse[i] * Hann(i, n), 0);
        Fourier.Forward(_fft, FourierOptions.NoScaling);
        int peak = 0;
        double best = -1;
        for (int k = (int)Math.Ceiling(0.7 / BinHz); k <= (int)Math.Floor(3.0 / BinHz); k++)
        {
            double p = Power(k);
            if (p > best)
            {
                best = p;
                peak = k;
            }
        }
        double pulseHz = peak * BinHz;

        // Sygnał analityczny: zostają tylko dodatnie częstotliwości z pasma wokół tętna.
        // Szerokość pasma musi objąć najszybszy mierzony oddech (0,5 Hz) z zapasem.
        const double halfBandHz = HighHz + 0.05;
        var spectrum = new Complex[n];
        for (int i = 0; i < n; i++) spectrum[i] = new Complex(pulse[i], 0);
        Fourier.Forward(spectrum, FourierOptions.AsymmetricScaling);
        double step = SampleRate / n;
        for (int k = 0; k < n; k++)
        {
            double hz = k * step;
            bool keep = k <= n / 2 && hz >= pulseHz - halfBandHz && hz <= pulseHz + halfBandHz;
            spectrum[k] = keep ? spectrum[k] * 2 : Complex.Zero;
        }
        Fourier.Inverse(spectrum, FourierOptions.AsymmetricScaling);

        amplitude = new double[n];
        frequency = new double[n];
        for (int i = 0; i < n; i++) amplitude[i] = spectrum[i].Magnitude;
        for (int i = 1; i < n; i++)
        {
            double phaseStep = (spectrum[i] * Complex.Conjugate(spectrum[i - 1])).Phase;
            // Przy zaniku amplitudy faza skacze; obcięcie trzyma częstotliwość w sensownych granicach.
            frequency[i] = Math.Clamp(phaseStep * SampleRate / (2 * Math.PI), pulseHz - 0.6, pulseHz + 0.6);
        }
        if (n > 1) frequency[0] = frequency[1];
    }

    /// <summary>
    /// Widmo mocy sygnału w paśmie oddechowym, unormowane do sumy 1, z jednym prążkiem
    /// zapasu z każdej strony (potrzebnym do sprawdzania, czy pik jest lokalnym maksimum).
    /// </summary>
    private double[] BandSpectrum(double[] signal)
    {
        int n = signal.Length;
        double[] clean = BandLimit(signal, DriftHz, 1.0);
        Array.Clear(_fft);
        for (int i = 0; i < n; i++) _fft[i] = new Complex(clean[i] * Hann(i, n), 0);
        Fourier.Forward(_fft, FourierOptions.NoScaling);

        var spectrum = new double[BandBins + 2];
        double sum = 0;
        for (int k = 0; k < spectrum.Length; k++)
        {
            spectrum[k] = Power(KLow - 1 + k);
            if (k >= 1 && k <= BandBins) sum += spectrum[k];
        }
        if (sum > 0)
        {
            for (int k = 0; k < spectrum.Length; k++) spectrum[k] /= sum;
        }
        return spectrum;
    }

    /// <summary>
    /// Najwyższy pik w paśmie, w oddechach na minutę. Liczy się tylko prawdziwe lokalne maksimum —
    /// „pik” przyklejony do granicy pasma to ogon powolnego dryfu, a nie oddech.
    /// </summary>
    private static double? PeakRate(double[] spectrum)
    {
        int peak = PeakIndex(spectrum);
        return peak < 0 ? null : (KLow + peak - 1) * BinHz * 60;
    }

    private static int PeakIndex(double[] spectrum)
    {
        int peak = -1;
        double best = -1;
        for (int k = 1; k <= BandBins; k++)
        {
            if (spectrum[k] > best && spectrum[k] > spectrum[k - 1] && spectrum[k] >= spectrum[k + 1])
            {
                best = spectrum[k];
                peak = k;
            }
        }
        return peak;
    }

    /// <summary>Udział mocy w listku głównym piku (połowa szerokości 2/T) względem całego pasma.</summary>
    private static double PeakQuality(double[] spectrum, double spanSeconds)
    {
        int peak = PeakIndex(spectrum);
        if (peak < 0) return 0;
        double band = 0;
        for (int k = 1; k <= BandBins; k++) band += spectrum[k];
        if (band <= 0) return 0;

        int half = (int)Math.Round(2.0 / spanSeconds / BinHz);
        double inPeak = 0;
        for (int k = Math.Max(1, peak - half); k <= Math.Min(BandBins, peak + half); k++) inPeak += spectrum[k];
        return inPeak / band;
    }

    /// <summary>Czy w oknie nie ma skoków koloru typowych dla ruchu głowy.</summary>
    private static bool IsCalm(double[] r, double[] g, double[] b)
    {
        const int block = 9; // 0,3 s
        foreach (double[] channel in new[] { r, g, b })
        {
            for (int end = 2 * block; end <= channel.Length; end += 3)
            {
                double before = 0, after = 0;
                for (int i = 0; i < block; i++)
                {
                    before += channel[end - 2 * block + i];
                    after += channel[end - block + i];
                }
                if (Math.Abs(after - before) > CalmThreshold * before) return false;
            }
        }
        return true;
    }

    /// <summary>Filtr pasmowy przez wyzerowanie prążków widma poza pasmem.</summary>
    private static double[] BandLimit(double[] signal, double lowHz, double highHz)
    {
        int n = signal.Length;
        double mean = signal.Average();
        var spectrum = new Complex[n];
        for (int i = 0; i < n; i++) spectrum[i] = new Complex(signal[i] - mean, 0);
        Fourier.Forward(spectrum, FourierOptions.AsymmetricScaling);
        double step = SampleRate / n;
        for (int k = 0; k < n; k++)
        {
            double hz = Math.Min(k, n - k) * step;
            if (hz < lowHz || hz > highHz) spectrum[k] = Complex.Zero;
        }
        Fourier.Inverse(spectrum, FourierOptions.AsymmetricScaling);

        var result = new double[n];
        for (int i = 0; i < n; i++) result[i] = spectrum[i].Real;
        return result;
    }

    private void Resample(bool withFace, out double[] r, out double[] g, out double[] b, out double[] faceY, out double[] faceSize)
    {
        double t0 = _samples[0].Time;
        int n = (int)Math.Floor((_samples[^1].Time - t0) * SampleRate) + 1;
        r = new double[n];
        g = new double[n];
        b = new double[n];
        faceY = withFace ? new double[n] : [];
        faceSize = withFace ? new double[n] : [];

        int j = 0;
        for (int i = 0; i < n; i++)
        {
            double t = t0 + i / SampleRate;
            while (j < _samples.Count - 2 && _samples[j + 1].Time < t) j++;
            Sample a = _samples[j];
            Sample z = _samples[j + 1];
            double u = Math.Clamp((t - a.Time) / (z.Time - a.Time), 0, 1);
            r[i] = a.R + u * (z.R - a.R);
            g[i] = a.G + u * (z.G - a.G);
            b[i] = a.B + u * (z.B - a.B);
            if (withFace)
            {
                faceY[i] = a.FaceY + u * (z.FaceY - a.FaceY);
                // Logarytm rozmiaru: zbliżenie o 1% daje tę samą zmianę niezależnie od odległości.
                faceSize[i] = Math.Log(a.FaceWidth + u * (z.FaceWidth - a.FaceWidth));
            }
        }
    }

    private double Power(int k)
    {
        Complex v = _fft[k];
        return v.Real * v.Real + v.Imaginary * v.Imaginary;
    }

    private static double Hann(int i, int n) => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
}

/// <summary>
/// Wygładza pokazywaną częstość oddechu. Pojedyncze odczyty bywają błędne, więc wynik pojawia się
/// dopiero, gdy większość z ostatnich pięciu (10 s) zgadza się ze sobą, i jest ich medianą.
/// </summary>
public sealed class RespirationTracker
{
    private const int Capacity = 5;
    private const int MinAgreeing = 4;
    private const double Tolerance = 2.5;
    private const double StaleSeconds = 15;

    private readonly Queue<double> _values = new();
    private double _lastTime = double.NegativeInfinity;

    /// <summary>Pokazywana częstość oddechu albo null.</summary>
    public double? Current { get; private set; }

    public void Reset()
    {
        _values.Clear();
        Current = null;
        _lastTime = double.NegativeInfinity;
    }

    public void Update(double timeSeconds, RespirationResult? result)
    {
        if (result?.BreathsPerMinute is { } rate)
        {
            _values.Enqueue(rate);
            while (_values.Count > Capacity) _values.Dequeue();
            _lastTime = timeSeconds;
        }
        else if (timeSeconds - _lastTime > StaleSeconds)
        {
            _values.Clear();
        }

        Current = null;
        if (_values.Count < MinAgreeing) return;

        double[] sorted = _values.ToArray();
        Array.Sort(sorted);
        double median = sorted[sorted.Length / 2];
        int agreeing = sorted.Count(v => Math.Abs(v - median) <= Tolerance);
        if (agreeing >= MinAgreeing) Current = median;
    }
}
