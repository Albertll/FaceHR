namespace FaceHR.Core;

/// <summary>Wynik próby wyznaczenia tętna z dźwięku serca.</summary>
/// <param name="Bpm">Tętno w uderzeniach na minutę.</param>
/// <param name="Strength">Siła okresowości (autokorelacja przy znalezionym okresie, 0..1).</param>
/// <param name="IsReliable">Czy okresowość jest wystarczająco wyraźna.</param>
/// <param name="Envelope">Obwiednia dźwięku z analizowanego okna (do rysowania).</param>
/// <param name="EnvelopeRate">Częstotliwość próbkowania obwiedni.</param>
/// <param name="WindowSeconds">Długość przeanalizowanego okna.</param>
public sealed record SoundPulseResult(
    double Bpm,
    double Strength,
    bool IsReliable,
    double[] Envelope,
    double EnvelopeRate,
    double WindowSeconds);

/// <summary>
/// EKSPERYMENTALNE wyznaczanie tętna z dźwięku serca nagranego mikrofonem przyłożonym do klatki
/// piersiowej lub szyi. Tony serca to krótkie, niskie stuknięcia (ok. 25–150 Hz) powtarzające się
/// z każdym uderzeniem. Dźwięk jest filtrowany do tego pasma, zamieniany na obwiednię głośności
/// (100 próbek na sekundę), a okres uderzeń wyznacza najsilniejszy pik autokorelacji obwiedni.
/// Sprawdzone tylko na dźwięku syntetycznym. Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class SoundPulseEstimator
{
    public const double EnvelopeRate = 100;
    public const double WindowSeconds = 10;
    public const double MinWindowSeconds = 5;

    private const double MinBpm = 42;
    private const double MaxBpm = 180;

    /// <summary>Sam szum daje autokorelację rzędu 0,1; wyraźne tony serca zwykle powyżej 0,4.</summary>
    private const double ReliableStrength = 0.3;

    /// <summary>Powyżej tej wartości sprawdzamy, czy nie policzono każdego tonu jako osobnego uderzenia.</summary>
    private const double HalvingAboveBpm = 120;

    /// <summary>Jak silny (względem najlepszego) musi być rytm o podwójnym okresie, żeby go wybrać.</summary>
    private const double DoubledPeriodRatio = 0.5;

    private readonly int _blockSize;
    private readonly Biquad _highPass;
    private readonly Biquad _lowPass;
    private readonly List<double> _envelope = new();
    private double _blockEnergy;
    private int _blockCount;

    /// <param name="sampleRate">Częstotliwość próbkowania dźwięku wejściowego (Hz), np. 44100.</param>
    public SoundPulseEstimator(int sampleRate)
    {
        if (sampleRate < 2000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _blockSize = Math.Max(1, (int)Math.Round(sampleRate / EnvelopeRate));
        _highPass = Biquad.HighPass(25, sampleRate);
        _lowPass = Biquad.LowPass(150, sampleRate);
    }

    public double BufferedSeconds => _envelope.Count / EnvelopeRate;

    /// <summary>
    /// Pomiar po wysiłku: tętno może przekraczać 120/min, więc wyniku nie wolno dzielić przez dwa.
    /// Wraca wtedy ryzyko pokazania podwójnej wartości przy spokojnym tętnie.
    /// </summary>
    public bool AllowHighRates { get; set; }

    /// <summary>
    /// Jeśli ustawione, trafia tu każda nowa próbka obwiedni — do zapisu pomiaru na dysk.
    /// Odbiorca sam opróżnia listę.
    /// </summary>
    public List<double>? EnvelopeLog { get; set; }

    /// <summary>Głośność ostatniej sekundy w paśmie tonów serca (wartość skuteczna, skala 0..1).</summary>
    public double RecentLevel
    {
        get
        {
            int count = Math.Min(_envelope.Count, (int)EnvelopeRate);
            if (count == 0) return 0;
            double sum = 0;
            for (int i = _envelope.Count - count; i < _envelope.Count; i++) sum += _envelope[i] * _envelope[i];
            return Math.Sqrt(sum / count);
        }
    }

    public void Reset()
    {
        _envelope.Clear();
        _blockEnergy = 0;
        _blockCount = 0;
        _highPass.Reset();
        _lowPass.Reset();
    }

    /// <summary>Dodaje kolejne próbki dźwięku (mono, 16 bitów).</summary>
    public void Add(ReadOnlySpan<short> samples)
    {
        foreach (short sample in samples)
        {
            double filtered = _lowPass.Step(_highPass.Step(sample / 32768.0));
            _blockEnergy += filtered * filtered;
            if (++_blockCount < _blockSize) continue;

            double value = Math.Sqrt(_blockEnergy / _blockCount);
            _envelope.Add(value);
            EnvelopeLog?.Add(value);
            _blockEnergy = 0;
            _blockCount = 0;
        }

        Trim();
    }

    /// <summary>
    /// Dodaje gotowe próbki obwiedni (100 na sekundę) — do odtwarzania zapisanych pomiarów,
    /// w których sam dźwięk nie jest przechowywany.
    /// </summary>
    public void AddEnvelope(ReadOnlySpan<double> values)
    {
        foreach (double value in values) _envelope.Add(value);
        Trim();
    }

    private void Trim()
    {
        int max = (int)(WindowSeconds * EnvelopeRate);
        if (_envelope.Count > max) _envelope.RemoveRange(0, _envelope.Count - max);
    }

    /// <summary>Zwraca bieżącą estymację albo null, gdy danych jest za mało lub panuje cisza.</summary>
    public SoundPulseResult? Estimate()
    {
        int n = _envelope.Count;
        if (n < MinWindowSeconds * EnvelopeRate) return null;

        // Pierwiastek spłaszcza pojedyncze głośne trzaski (np. dotknięcie obudowy),
        // żeby nie zdominowały okresowości.
        var x = new double[n];
        double mean = 0;
        for (int i = 0; i < n; i++)
        {
            x[i] = Math.Sqrt(_envelope[i]);
            mean += x[i];
        }
        mean /= n;
        double energy = 0;
        for (int i = 0; i < n; i++)
        {
            x[i] -= mean;
            energy += x[i] * x[i];
        }
        if (energy < 1e-12) return null;

        int minLag = (int)Math.Floor(60 / MaxBpm * EnvelopeRate);
        int maxLag = Math.Min(n / 2, (int)Math.Ceiling(60 / MinBpm * EnvelopeRate));
        var correlation = new double[maxLag + 2];
        for (int lag = minLag - 1; lag <= maxLag + 1; lag++)
        {
            double sum = 0;
            for (int i = lag; i < n; i++) sum += x[i] * x[i - lag];
            // Dzielenie przez pełną energię (nie przez liczbę par) sprawia, że piki przy
            // wielokrotnościach okresu są coraz niższe i wygrywa okres podstawowy.
            correlation[lag] = sum / energy;
        }

        int best = -1;
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            bool isPeak = correlation[lag] > correlation[lag - 1] && correlation[lag] >= correlation[lag + 1];
            if (isPeak && (best < 0 || correlation[lag] > correlation[best])) best = lag;
        }
        if (best < 0) return null;

        // Każde uderzenie serca to dwa tony. Gdy wypadają w zbliżonych odstępach, najsilniejsza
        // bywa okresowość „co pół uderzenia” i tętno wychodzi podwójne (np. 165 zamiast 82).
        // W zapisach nie znalazła się cecha, która pewnie odróżnia ten przypadek od prawdziwie
        // szybkiego tętna, więc stosujemy założenie właściwe dla pomiaru w spoczynku: wynik
        // powyżej 120/min jest zastępowany rytmem o podwójnym okresie, jeśli taki rytm też widać.
        // Skutek uboczny: prawdziwe tętno powyżej 120/min będzie w tym trybie pokazane jako połowa.
        if (!AllowHighRates && 60 / (best / EnvelopeRate) > HalvingAboveBpm)
        {
            int from = (int)Math.Floor(1.76 * best), to = Math.Min(maxLag, (int)Math.Ceiling(2.24 * best));
            int doubled = -1;
            for (int lag = from; lag <= to; lag++)
            {
                bool isPeak = correlation[lag] > correlation[lag - 1] && correlation[lag] >= correlation[lag + 1];
                if (isPeak && (doubled < 0 || correlation[lag] > correlation[doubled])) doubled = lag;
            }
            // Porównanie po zniesieniu naturalnego spadku autokorelacji z opóźnieniem.
            if (doubled > 0 &&
                correlation[doubled] / (n - doubled) >= DoubledPeriodRatio * correlation[best] / (n - best))
            {
                best = doubled;
            }
        }

        // Interpolacja paraboliczna wokół piku.
        double a = correlation[best - 1], c = correlation[best + 1], peak = correlation[best];
        double denominator = a - 2 * peak + c;
        double offset = Math.Abs(denominator) > 1e-12 ? Math.Clamp(0.5 * (a - c) / denominator, -0.5, 0.5) : 0;
        double period = (best + offset) / EnvelopeRate;

        return new SoundPulseResult(
            60 / period,
            Math.Clamp(peak, 0, 1),
            peak >= ReliableStrength,
            _envelope.ToArray(),
            EnvelopeRate,
            n / EnvelopeRate);
    }

    /// <summary>Sekcja IIR 2. rzędu pracująca próbka po próbce (Q = 1/√2).</summary>
    private sealed class Biquad
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        private Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            _b0 = b0 / a0;
            _b1 = b1 / a0;
            _b2 = b2 / a0;
            _a1 = a1 / a0;
            _a2 = a2 / a0;
        }

        public static Biquad LowPass(double cutoffHz, double sampleRate)
        {
            double w = 2 * Math.PI * cutoffHz / sampleRate;
            double cos = Math.Cos(w), alpha = Math.Sin(w) / Math.Sqrt(2);
            return new Biquad((1 - cos) / 2, 1 - cos, (1 - cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
        }

        public static Biquad HighPass(double cutoffHz, double sampleRate)
        {
            double w = 2 * Math.PI * cutoffHz / sampleRate;
            double cos = Math.Cos(w), alpha = Math.Sin(w) / Math.Sqrt(2);
            return new Biquad((1 + cos) / 2, -(1 + cos), (1 + cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
        }

        public void Reset() => _x1 = _x2 = _y1 = _y2 = 0;

        public double Step(double x0)
        {
            double y0 = _b0 * x0 + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1;
            _x1 = x0;
            _y2 = _y1;
            _y1 = y0;
            return y0;
        }
    }
}

/// <summary>Stan pomiaru z dźwięku pokazywany użytkownikowi.</summary>
/// <param name="State">NoFace oznacza tu ciszę (mikrofon nie styka się z ciałem).</param>
/// <param name="Bpm">Wygładzone tętno albo null.</param>
/// <param name="Result">Ostatnia surowa estymacja.</param>
/// <param name="Level">Głośność w paśmie tonów serca (0..1).</param>
/// <param name="SecondsToFirstReading">Ile sekund danych brakuje do pierwszego odczytu.</param>
public sealed record SoundStatus(
    MeasurementState State,
    double? Bpm,
    SoundPulseResult? Result,
    double Level,
    double SecondsToFirstReading);

/// <summary>
/// Prowadzi pomiar tętna z dźwięku: estymacja co pół sekundy, wygładzanie medianą
/// i stan dla użytkownika. Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class SoundMeasurement
{
    private const double EstimateInterval = 0.5;
    private const double StaleSeconds = 5;
    private const double ConsistencyToleranceBpm = 8;

    /// <summary>
    /// Poniżej tej głośności uznajemy, że mikrofon niczego nie słyszy. Próg jest celowo bardzo
    /// niski (praktycznie cyfrowa cisza), bo poziom szumu mikrofonów w paśmie 25–150 Hz jest
    /// nieznany; o tym, czy słychać serce, decyduje siła okresowości, nie głośność.
    /// </summary>
    private const double SilenceLevel = 0.00002;

    private readonly SoundPulseEstimator _estimator;
    private readonly BpmSmoother _smoother = new(capacity: 5, minCount: 3);
    private readonly double _secondsPerSample;
    private double _time;
    private double _lastEstimateTime = double.NegativeInfinity;
    private double _lastAcceptedTime = double.NegativeInfinity;
    private SoundPulseResult? _latest;
    private bool _latestAccepted;

    private readonly bool _correctOctaves;

    /// <param name="sampleRate">Częstotliwość próbkowania dźwięku wejściowego (Hz).</param>
    /// <param name="allowHighRates">
    /// Pomiar po wysiłku: wyłącza wszystkie poprawki „podwójnego tętna”, bo przy tętnie
    /// powyżej 120/min dawałyby połowę prawdziwej wartości.
    /// </param>
    public SoundMeasurement(int sampleRate, bool allowHighRates = false)
    {
        _estimator = new SoundPulseEstimator(sampleRate) { AllowHighRates = allowHighRates };
        _secondsPerSample = 1.0 / sampleRate;
        _correctOctaves = !allowHighRates;
    }

    /// <summary>Czas pomiaru w sekundach, liczony z liczby dostarczonych próbek.</summary>
    public double Time => _time;

    /// <summary>Lista, do której trafiają nowe próbki obwiedni (patrz <see cref="SoundPulseEstimator.EnvelopeLog"/>).</summary>
    public List<double>? EnvelopeLog
    {
        get => _estimator.EnvelopeLog;
        set => _estimator.EnvelopeLog = value;
    }

    /// <summary>Dodaje porcję dźwięku; zwraca nowy stan, gdy wykonano estymację, w przeciwnym razie null.</summary>
    public SoundStatus? Add(ReadOnlySpan<short> samples)
    {
        _estimator.Add(samples);
        _time += samples.Length * _secondsPerSample;
        return Step();
    }

    /// <summary>To samo dla gotowej obwiedni (100 próbek na sekundę) — do odtwarzania zapisów.</summary>
    public SoundStatus? AddEnvelope(ReadOnlySpan<double> values)
    {
        _estimator.AddEnvelope(values);
        _time += values.Length / SoundPulseEstimator.EnvelopeRate;
        return Step();
    }

    private SoundStatus? Step()
    {
        if (_time - _lastEstimateTime < EstimateInterval) return null;
        _lastEstimateTime = _time;

        double level = _estimator.RecentLevel;
        _latest = level < SilenceLevel ? null : _estimator.Estimate();

        // Każde uderzenie serca to dwa tony. Gdy wypadają mniej więcej w równych odstępach,
        // okresowość „co pół uderzenia” bywa silniejsza od właściwej i odczyt wychodzi podwójny.
        // Jeśli więc nowy odczyt jest ok. 2 razy większy od pokazywanego, traktujemy go jako
        // ten sam rytm policzony podwójnie.
        double? bpm = _latest?.Bpm;
        if (_correctOctaves && bpm is { } raw && _smoother.Current is { } current &&
            Math.Abs(raw / 2 - current) <= 0.1 * current)
        {
            bpm = raw / 2;
        }

        // Jak przy twarzy: wyraźny odczyt przechodzi zawsze, a nieco słabszy — gdy zgadza się z pokazywanym.
        _latestAccepted = _latest is not null && bpm is not null &&
            (_latest.IsReliable ||
             (_smoother.Current is { } shown && Math.Abs(bpm.Value - shown) <= ConsistencyToleranceBpm && _latest.Strength >= 0.2));
        if (_latestAccepted)
        {
            // Odczyt ok. 2 razy mniejszy od pokazywanego oznacza, że dotąd liczyliśmy podwójnie:
            // zaczynamy od nowa od niższej wartości.
            if (_correctOctaves && _smoother.Current is { } previous &&
                Math.Abs(bpm!.Value * 2 - previous) <= 0.1 * previous)
            {
                _smoother.Reset();
            }
            _smoother.Add(bpm!.Value);
            _lastAcceptedTime = _time;
        }
        else if (_time - _lastAcceptedTime > StaleSeconds)
        {
            _smoother.Reset();
        }

        MeasurementState state;
        if (level < SilenceLevel) state = MeasurementState.NoFace;
        else if (_latest is null) state = MeasurementState.Collecting;
        else if (_latestAccepted && _smoother.Current is not null) state = MeasurementState.Measuring;
        else state = MeasurementState.WeakSignal;

        double missing = Math.Max(0, SoundPulseEstimator.MinWindowSeconds - _estimator.BufferedSeconds);
        return new SoundStatus(state, _smoother.Current, _latest, level, missing);
    }
}
