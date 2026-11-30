using System.Numerics;
using MathNet.Numerics.IntegralTransforms;

namespace FaceHR.Core;

/// <summary>Skąd pochodzi sygnał pulsu.</summary>
public enum PulseSignalSource
{
    /// <summary>Twarz widziana z odległości: algorytm POS na trzech kanałach koloru.</summary>
    Pos,

    /// <summary>Palec przyłożony do obiektywu: jasność jednego kanału (zwykle czerwonego).</summary>
    Contact,
}

/// <summary>Ustawienia estymatora tętna.</summary>
public sealed class PulseEstimatorOptions
{
    /// <summary>Sposób wydobycia sygnału pulsu z koloru.</summary>
    public PulseSignalSource Source { get; init; } = PulseSignalSource.Pos;

    /// <summary>Długość okna analizy w sekundach.</summary>
    public double WindowSeconds { get; init; } = 12;

    /// <summary>Minimalna ilość danych, od której podawany jest wynik.</summary>
    public double MinWindowSeconds { get; init; } = 6;

    /// <summary>Częstotliwość, do której sygnał jest przepróbkowywany (Hz).</summary>
    public double SampleRate { get; init; } = 30;

    public double MinBpm { get; init; } = 42;

    public double MaxBpm { get; init; } = 180;

    /// <summary>Przerwa między próbkami, po której bufor jest czyszczony.</summary>
    public double MaxGapSeconds { get; init; } = 1.0;

    /// <summary>
    /// Próg SNR (dB) dla okna 12 s, od którego wynik uznawany jest za wiarygodny.
    /// Dla krótszych okien próg jest automatycznie podnoszony, dla dłuższych obniżany.
    /// Wartość 0,8 dB to kompromis dobrany na nagranych pomiarach: przy 1,8 dB odrzucanych było
    /// wiele poprawnych odczytów w trudnych warunkach (ruch, słabe światło), a liczba błędnych
    /// wskazań na nagraniach nie rosła przy obniżaniu progu. Kosztem niższego progu jest częstsze
    /// pokazywanie liczby tam, gdzie pulsu w ogóle nie ma (sam szum): ok. 4% czasu zamiast 1,5%.
    /// </summary>
    public double ReliableSnrDb { get; init; } = 0.8;
}

/// <summary>Wynik pojedynczej estymacji.</summary>
/// <param name="Bpm">Tętno w uderzeniach na minutę.</param>
/// <param name="SnrDb">Stosunek mocy wokół piku do reszty pasma, w dB.</param>
/// <param name="Quality">Jakość sygnału w skali 0..1.</param>
/// <param name="IsReliable">Czy SNR przekracza próg wiarygodności.</param>
/// <param name="SampleRate">Częstotliwość próbkowania przebiegu.</param>
/// <param name="Waveform">Przefiltrowany, znormalizowany przebieg pulsu.</param>
/// <param name="WindowSeconds">Faktyczna długość przeanalizowanego okna.</param>
/// <param name="ThresholdDb">Próg SNR, z którym porównano wynik (zależy od długości okna).</param>
/// <param name="Autocorrelation">
/// Na ile przebieg powtarza się z okresem znalezionego tętna (−1..1); wartość pomocnicza do diagnostyki.
/// </param>
public sealed record PulseResult(
    double Bpm,
    double SnrDb,
    double Quality,
    bool IsReliable,
    double SampleRate,
    double[] Waveform,
    double WindowSeconds,
    double ThresholdDb,
    double Autocorrelation = double.NaN)
{
    /// <summary>
    /// Widmo mocy w paśmie tętna, unormowane tak, że średnia wartość prążka to 1 (pik pulsu
    /// ma wtedy kilkanaście i więcej, sam szum rzadko przekracza 4). Dla <see cref="PulseRidgeTracker"/>.
    /// </summary>
    public double[]? BandSpectrum { get; init; }

    /// <summary>Tętno odpowiadające pierwszemu prążkowi <see cref="BandSpectrum"/>.</summary>
    public double BandStartBpm { get; init; }

    /// <summary>Odstęp między kolejnymi prążkami <see cref="BandSpectrum"/>, w uderzeniach/min.</summary>
    public double BandStepBpm { get; init; }
}

/// <summary>
/// Wyznacza tętno ze średnich wartości RGB skóry: przepróbkowanie do stałej
/// częstotliwości, algorytm POS, filtr pasmowy i pik widma mocy.
/// Klasa nie jest bezpieczna wątkowo — używaj jej z jednego wątku.
/// </summary>
public sealed class PulseEstimator
{
    private const int FftSize = 8192;

    private readonly PulseEstimatorOptions _options;
    private readonly List<(double Time, double R, double G, double B)> _samples = new();
    private readonly Complex[] _fft = new Complex[FftSize];

    public PulseEstimator(PulseEstimatorOptions? options = null)
    {
        _options = options ?? new PulseEstimatorOptions();
        if (_options.SampleRate / 2 <= _options.MaxBpm / 60.0)
            throw new ArgumentException("SampleRate jest za niski dla podanego MaxBpm.");
    }

    /// <summary>Ile sekund danych jest obecnie w buforze.</summary>
    public double BufferedSeconds =>
        _samples.Count < 2 ? 0 : _samples[^1].Time - _samples[0].Time;

    public PulseEstimatorOptions Options => _options;

    /// <summary>Czas ostatniej dodanej próbki albo minus nieskończoność, gdy bufor jest pusty.</summary>
    public double LastSampleTime => _samples.Count == 0 ? double.NegativeInfinity : _samples[^1].Time;

    public void Reset() => _samples.Clear();

    /// <summary>Dodaje średni kolor skóry z jednej klatki.</summary>
    /// <param name="timeSeconds">Rosnący znacznik czasu klatki w sekundach.</param>
    public void Add(double timeSeconds, double r, double g, double b)
    {
        if (_samples.Count > 0)
        {
            double delta = timeSeconds - _samples[^1].Time;
            if (delta <= 0) return;
            if (delta > _options.MaxGapSeconds) _samples.Clear();
        }

        _samples.Add((timeSeconds, r, g, b));

        double cutoff = timeSeconds - _options.WindowSeconds;
        int remove = 0;
        while (remove < _samples.Count && _samples[remove].Time < cutoff) remove++;
        if (remove > 0) _samples.RemoveRange(0, remove);
    }

    /// <summary>Zwraca bieżącą estymację albo null, gdy danych jest za mało.</summary>
    public PulseResult? Estimate()
    {
        double span = BufferedSeconds;
        if (span < _options.MinWindowSeconds) return null;

        double fs = _options.SampleRate;
        Resample(fs, out double[] r, out double[] g, out double[] b);
        int n = r.Length;
        if (n > FftSize) return null;

        double[] pulse = _options.Source == PulseSignalSource.Contact
            ? SignalMath.ContactSignal(r, g, b, fs)
            : SignalMath.Pos(r, g, b, fs);

        double lowHz = _options.MinBpm / 60.0;
        double highHz = _options.MaxBpm / 60.0;
        pulse = SignalMath.BandPass(pulse, fs, lowHz, highHz);
        SignalMath.NormalizeInPlace(pulse);

        // Widmo mocy z oknem Hanna i dopełnieniem zerami (gęstsza siatka częstotliwości).
        Array.Clear(_fft);
        for (int i = 0; i < n; i++)
        {
            double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
            _fft[i] = new Complex(pulse[i] * w, 0);
        }
        Fourier.Forward(_fft, FourierOptions.NoScaling);

        double binHz = fs / FftSize;
        int kLow = (int)Math.Ceiling(lowHz / binHz);
        int kHigh = (int)Math.Floor(highHz / binHz);

        int kPeak = kLow;
        double peakPower = -1;
        double bandPower = 0;
        for (int k = kLow; k <= kHigh; k++)
        {
            double p = Power(k);
            bandPower += p;
            if (p > peakPower)
            {
                peakPower = p;
                kPeak = k;
            }
        }

        if (bandPower <= 0 || peakPower <= 0) return null;

        // Interpolacja paraboliczna wokół piku.
        double offset = 0;
        if (kPeak > kLow && kPeak < kHigh)
        {
            double a = Power(kPeak - 1), c = Power(kPeak + 1);
            double denom = a - 2 * peakPower + c;
            if (Math.Abs(denom) > 1e-12) offset = Math.Clamp(0.5 * (a - c) / denom, -0.5, 0.5);
        }
        double peakHz = (kPeak + offset) * binHz;

        // Moc w listku głównym okna Hanna (połowa szerokości = 2/T) kontra reszta pasma.
        double halfWidthHz = Math.Max(0.1, 2.0 / span);
        int kHalf = (int)Math.Round(halfWidthHz / binHz);
        double signalPower = 0;
        for (int k = Math.Max(kLow, kPeak - kHalf); k <= Math.Min(kHigh, kPeak + kHalf); k++)
            signalPower += Power(k);
        double noisePower = Math.Max(bandPower - signalPower, 1e-12);
        double snrDb = 10 * Math.Log10(signalPower / noisePower);

        double threshold = ReliableThresholdDb(span);
        double quality = Math.Clamp(0.4 + (snrDb - threshold) / 10, 0, 1);

        int bins = kHigh - kLow + 1;
        var band = new double[bins];
        for (int k = 0; k < bins; k++) band[k] = Power(kLow + k) * bins / bandPower;

        return new PulseResult(
            peakHz * 60,
            snrDb,
            quality,
            snrDb >= threshold,
            fs,
            pulse,
            span,
            threshold,
            PeriodAutocorrelation(pulse, fs / peakHz))
        {
            BandSpectrum = band,
            BandStartBpm = kLow * binHz * 60,
            BandStepBpm = binHz * 60,
        };
    }

    /// <summary>Autokorelacja znormalizowanego przebiegu przy okresie tętna (najlepsza z ±2 próbek).</summary>
    private static double PeriodAutocorrelation(double[] pulse, double periodSamples)
    {
        int n = pulse.Length;
        int center = (int)Math.Round(periodSamples);
        double best = double.NaN;
        for (int lag = center - 2; lag <= center + 2; lag++)
        {
            if (lag < 2 || lag >= n / 2) continue;
            double sum = 0;
            for (int i = lag; i < n; i++) sum += pulse[i] * pulse[i - lag];
            double value = sum / (n - lag);
            if (double.IsNaN(best) || value > best) best = value;
        }
        return best;
    }

    /// <summary>
    /// Próg wiarygodności dla okna o danej długości. W krótkim oknie widmo ma mało
    /// niezależnych prążków, więc sam szum daje wyższy SNR — próg musi rosnąć.
    /// Współczynnik 255 dobrano doświadczalnie tak, by szum biały przekraczał próg mniej więcej
    /// równie rzadko przy każdej długości okna — przy domyślnym ReliableSnrDb w ok. 1% okien
    /// (pasmo 0,7–3 Hz, okno Hanna). Próg zależy od faktycznej
    /// długości okna, a nie od ustawienia WindowSeconds, więc pozostaje poprawny po jego zmianie.
    /// </summary>
    private double ReliableThresholdDb(double spanSeconds)
    {
        const double referenceWindow = 12;
        return _options.ReliableSnrDb +
               255 * (1 / (spanSeconds * spanSeconds) - 1 / (referenceWindow * referenceWindow));
    }

    private double Power(int k)
    {
        Complex v = _fft[k];
        return v.Real * v.Real + v.Imaginary * v.Imaginary;
    }

    /// <summary>Interpolacja liniowa próbek o nierównych odstępach do stałej siatki.</summary>
    private void Resample(double fs, out double[] r, out double[] g, out double[] b)
    {
        double t0 = _samples[0].Time;
        double t1 = _samples[^1].Time;
        int n = (int)Math.Floor((t1 - t0) * fs) + 1;
        r = new double[n];
        g = new double[n];
        b = new double[n];

        int j = 0;
        for (int i = 0; i < n; i++)
        {
            double t = t0 + i / fs;
            while (j < _samples.Count - 2 && _samples[j + 1].Time < t) j++;
            var s0 = _samples[j];
            var s1 = _samples[j + 1];
            double u = Math.Clamp((t - s0.Time) / (s1.Time - s0.Time), 0, 1);
            r[i] = s0.R + u * (s1.R - s0.R);
            g[i] = s0.G + u * (s1.G - s0.G);
            b[i] = s0.B + u * (s1.B - s0.B);
        }
    }
}
