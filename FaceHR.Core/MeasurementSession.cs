namespace FaceHR.Core;

public enum MeasurementState
{
    /// <summary>W kadrze nie ma twarzy (albo skóry w ramce).</summary>
    NoFace,

    /// <summary>Za mało danych na pierwszy odczyt.</summary>
    Collecting,

    /// <summary>Dane są, ale sygnał pulsu jest zbyt słaby.</summary>
    WeakSignal,

    /// <summary>Bieżący odczyt jest wiarygodny.</summary>
    Measuring,
}

/// <param name="State">Stan pomiaru.</param>
/// <param name="Bpm">Pokazywane tętno albo null, gdy brak wiarygodnego odczytu.</param>
/// <param name="Pulse">Ostatnia surowa estymacja (przebieg, SNR).</param>
/// <param name="SecondsToFirstReading">Ile sekund danych brakuje do pierwszego odczytu.</param>
/// <param name="Fps">Zmierzona liczba klatek na sekundę.</param>
/// <param name="Time">Znacznik czasu klatki w sekundach.</param>
/// <param name="EstimateUpdated">Czy przy tej klatce wykonano nową próbę estymacji.</param>
/// <param name="EstimateAccepted">Czy ostatnia estymacja została przyjęta do pokazywanego wyniku.</param>
/// <param name="BreathsPerMinute">Wygładzona częstość oddechu (eksperymentalna) albo null.</param>
/// <param name="Respiration">Ostatnia surowa estymacja oddechu.</param>
/// <param name="ReadingSpread">Rozrzut pięciu ostatnich surowych odczytów tętna (odchylenie standardowe, /min).</param>
/// <param name="RecentRange">
/// O ile zmieniło się surowe tętno w ciągu ostatnich 12 s (największe minus najmniejsze, /min).
/// Duża wartość tłumaczy niższy SNR: pik w widmie rozmywa się, gdy tętno nie stoi w miejscu.
/// </param>
/// <param name="Ridge">
/// Ostatni odczyt ze śledzenia tętna przez kolejne widma; null, gdy śledzenie jest wyłączone
/// albo jeszcze zbiera ścieżkę. Gdy nie jest null, to z niego pochodzi <paramref name="Bpm"/>.
/// </param>
public sealed record SessionStatus(
    MeasurementState State,
    double? Bpm,
    PulseResult? Pulse,
    double SecondsToFirstReading,
    double Fps,
    double Time,
    bool EstimateUpdated,
    bool EstimateAccepted,
    double? BreathsPerMinute,
    RespirationResult? Respiration,
    double? ReadingSpread = null,
    double? RecentRange = null,
    RidgeReading? Ridge = null);

/// <summary>Podsumowanie jednego pomiaru.</summary>
/// <param name="DurationSeconds">Czas od pierwszej do ostatniej klatki.</param>
/// <param name="ReadingSeconds">Łączny czas z pewnym odczytem tętna.</param>
/// <param name="MeanBpm">Średnie tętno z pewnych odczytów albo null, gdy ich nie było.</param>
/// <param name="MinBpm">Najniższe pokazane tętno.</param>
/// <param name="MaxBpm">Najwyższe pokazane tętno.</param>
public sealed record SessionSummary(
    double DurationSeconds, double ReadingSeconds, double? MeanBpm, double? MinBpm, double? MaxBpm)
{
    /// <summary>Jaką część pomiaru (0..1) odczyt był pewny.</summary>
    public double ReadingShare => DurationSeconds > 0 ? Math.Clamp(ReadingSeconds / DurationSeconds, 0, 1) : 0;

    /// <summary>Jedno zdanie do pokazania po zakończeniu pomiaru.</summary>
    public string Describe()
    {
        int total = (int)Math.Round(DurationSeconds);
        string length = total >= 60 ? $"{total / 60} min {total % 60} s" : $"{total} s";
        if (MeanBpm is not { } mean || MinBpm is not { } min || MaxBpm is not { } max)
            return $"Pomiar {length}, bez pewnego odczytu tętna.";
        return $"Pomiar {length}: tętno średnio {Math.Round(mean):0}/min (od {Math.Round(min):0} do {Math.Round(max):0}), " +
               $"pewny odczyt przez {Math.Round(100 * ReadingShare):0}% czasu.";
    }
}

/// <summary>
/// Przebieg pomiaru niezależny od źródła obrazu: przyjmuje średni kolor skóry z kolejnych
/// klatek (albo informację, że skóry nie było) i prowadzi estymację, śledzenie tętna
/// oraz stan pokazywany użytkownikowi. Wspólny dla komputera i telefonu.
/// Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class MeasurementSession
{
    private const double EstimateInterval = 0.5;
    private const double NoFaceDelay = 0.5;
    private const double RespirationInterval = 2.0;

    /// <summary>Jak długo po ostatnim pewnym odczycie ze śledzenia jego wartość zostaje na ekranie.</summary>
    private const double RidgeHoldSeconds = 5.0;

    private readonly PulseEstimator _estimator;
    private readonly PulseTracker _tracker;
    private readonly PulseRidgeTracker? _ridge;
    private readonly RespirationEstimator _respiration = new();
    private readonly RespirationTracker _breathTracker = new();
    private readonly bool _measureRespiration;
    private readonly bool _ridgeOnly;
    private readonly int _ridgeWarmupSteps;
    private int _ridgeSteps;

    private RespirationResult? _latestRespiration;
    private double _lastRespirationTime = double.NegativeInfinity;

    /// <summary>Surowe odczyty tętna z ostatnich 12 s (24 estymacje) — do wskaźników diagnostycznych.</summary>
    private readonly Queue<double> _recentRaw = new();
    private const int RecentRawCapacity = 24;

    private PulseResult? _latest;
    private bool _latestAccepted;
    private RidgeReading? _ridgeReading;
    private double? _ridgeBpm;
    private double _ridgeConfidentTime = double.NegativeInfinity;
    private double _lastSampleTime = double.NegativeInfinity;
    private double _lastEstimateTime = double.NegativeInfinity;
    private double _lastFrameTime = double.NaN;
    private double _fps;

    // Podsumowanie pomiaru.
    private double _firstFrameTime = double.NaN;
    private double _readingSeconds, _bpmSum, _bpmMin = double.PositiveInfinity, _bpmMax = double.NegativeInfinity;
    private int _bpmCount;

    /// <param name="measureRespiration">
    /// Czy liczyć też częstość oddechu. Ma to sens tylko dla twarzy; przy palcu na obiektywie
    /// metoda oddechowa (oparta na odcieniu skóry i ruchu głowy) nie ma zastosowania.
    /// </param>
    /// <param name="trackRidge">
    /// Czy pokazywane tętno ma pochodzić ze śledzenia przez kolejne widma (<see cref="PulseRidgeTracker"/>).
    /// Śledzenie potrzebuje ok. 10 s od pierwszej estymacji; do tego czasu, i zawsze gdy jest wyłączone,
    /// wynik wyznacza <see cref="PulseTracker"/> (każde okno oceniane osobno).
    /// </param>
    /// <param name="ridgeOptions">Ustawienia śledzenia tętna; null oznacza domyślne.</param>
    /// <param name="ridgeOnly">
    /// Czy wynik ma pochodzić wyłącznie ze śledzenia: zanim zbierze ono ścieżkę, pomiar pozostaje
    /// w stanie zbierania danych zamiast oceniać pojedyncze okna. Dla źródeł ze słabym sygnałem
    /// (obraz po kompresji wideo), gdzie pojedyncze okno zbyt łatwo uznać za wiarygodne.
    /// </param>
    public MeasurementSession(
        PulseEstimatorOptions? estimatorOptions = null,
        PulseTrackerOptions? trackerOptions = null,
        bool measureRespiration = true,
        bool trackRidge = true,
        PulseRidgeOptions? ridgeOptions = null,
        bool ridgeOnly = false)
    {
        _estimator = new PulseEstimator(estimatorOptions);
        _tracker = new PulseTracker(trackerOptions);
        _ridge = trackRidge ? new PulseRidgeTracker(ridgeOptions) : null;
        _measureRespiration = measureRespiration;
        _ridgeOnly = ridgeOnly && trackRidge;
        _ridgeWarmupSteps = (ridgeOptions ?? new PulseRidgeOptions()).StrengthSteps;
    }

    /// <summary>Podsumowanie dotychczasowego pomiaru.</summary>
    public SessionSummary Summary => new(
        double.IsNaN(_firstFrameTime) || double.IsNaN(_lastFrameTime) ? 0 : _lastFrameTime - _firstFrameTime,
        _readingSeconds,
        _bpmCount > 0 ? _bpmSum / _bpmCount : null,
        _bpmCount > 0 ? _bpmMin : null,
        _bpmCount > 0 ? _bpmMax : null);

    /// <summary>Przetwarza jedną klatkę.</summary>
    /// <param name="time">Rosnący znacznik czasu klatki w sekundach.</param>
    /// <param name="sample">Średni kolor skóry albo null, gdy nie udało się go zmierzyć.</param>
    /// <param name="face">
    /// Położenie twarzy w kadrze (środek w pionie i szerokość, w pikselach) albo null.
    /// Używane tylko przez pomiar oddechu, który korzysta z drobnego ruchu głowy.
    /// </param>
    public SessionStatus Process(
        double time,
        (double R, double G, double B)? sample,
        (double CenterY, double Width)? face = null)
    {
        if (double.IsNaN(_firstFrameTime)) _firstFrameTime = time;
        UpdateFps(time);

        if (sample is { } color)
        {
            _estimator.Add(time, color.R, color.G, color.B);
            if (_measureRespiration)
            {
                _respiration.Add(
                    time, color.R, color.G, color.B,
                    face?.CenterY ?? double.NaN, face?.Width ?? double.NaN);
            }
            _lastSampleTime = time;
        }
        else if (time - _lastSampleTime > _estimator.Options.MaxGapSeconds)
        {
            _estimator.Reset();
            _tracker.Reset();
            _ridge?.Reset();
            _ridgeReading = null;
            _ridgeBpm = null;
            _ridgeSteps = 0;
            _latest = null;
            _latestAccepted = false;
            _respiration.Reset();
            _breathTracker.Reset();
            _latestRespiration = null;
            _recentRaw.Clear();
        }

        // Oddech zmienia się wolno i potrzebuje 30 s danych, więc wystarczy liczyć go co 2 s.
        if (_measureRespiration && time - _lastRespirationTime >= RespirationInterval)
        {
            _lastRespirationTime = time;
            _latestRespiration = _respiration.Estimate();
            _breathTracker.Update(time, _latestRespiration);
        }

        bool estimateUpdated = false;
        if (time - _lastEstimateTime >= EstimateInterval)
        {
            estimateUpdated = true;
            _lastEstimateTime = time;
            _latest = _estimator.Estimate();
            _latestAccepted = _tracker.Update(time, _latest);
            if (_ridge is not null)
            {
                _ridgeReading = _ridge.Update(time, _latest);
                // Ile estymacji śledzenie już zebrało — do oszacowania, kiedy poda pierwszy odczyt.
                _ridgeSteps = _latest is null ? 0 : Math.Min(_ridgeSteps + 1, _ridgeWarmupSteps);
                if (_ridgeReading is { IsConfident: true } confident)
                {
                    _ridgeBpm = confident.Bpm;
                    _ridgeConfidentTime = time;
                }
                else if (_ridgeReading is null || time - _ridgeConfidentTime > RidgeHoldSeconds)
                {
                    _ridgeBpm = null;
                }
            }
            if (_latest is null)
            {
                _recentRaw.Clear();
            }
            else
            {
                _recentRaw.Enqueue(_latest.Bpm);
                while (_recentRaw.Count > RecentRawCapacity) _recentRaw.Dequeue();
            }
        }

        // Gdy śledzenie ma już ścieżkę, to ono decyduje o wyniku; wcześniej — ocena pojedynczych okien.
        bool tracked = _ridgeReading is not null;
        bool warmingUp = _ridgeOnly && !tracked;
        double? bpm = tracked ? _ridgeBpm : warmingUp ? null : _tracker.Bpm;
        bool accepted = tracked ? _ridgeReading!.IsConfident : !warmingUp && _latestAccepted;

        MeasurementState state;
        if (sample is null && time - _lastSampleTime > NoFaceDelay) state = MeasurementState.NoFace;
        else if (_latest is null || warmingUp) state = MeasurementState.Collecting;
        else if (accepted && bpm is not null) state = MeasurementState.Measuring;
        else state = MeasurementState.WeakSignal;

        if (estimateUpdated && state == MeasurementState.Measuring && bpm is { } shown)
        {
            _readingSeconds += EstimateInterval;
            _bpmSum += shown;
            _bpmCount++;
            _bpmMin = Math.Min(_bpmMin, shown);
            _bpmMax = Math.Max(_bpmMax, shown);
        }

        double missing = Math.Max(0, _estimator.Options.MinWindowSeconds - _estimator.BufferedSeconds);
        if (warmingUp) missing += (_ridgeWarmupSteps - (_latest is null ? 0 : _ridgeSteps)) * EstimateInterval;
        double? spread = null, range = null;
        if (_recentRaw.Count >= 5)
        {
            double[] raw = _recentRaw.ToArray();
            spread = SignalMath.StdDev(raw[^5..]);
            range = raw.Max() - raw.Min();
        }

        return new SessionStatus(
            state, bpm, _latest, missing, _fps, time, estimateUpdated, accepted,
            state == MeasurementState.NoFace ? null : _breathTracker.Current, _latestRespiration,
            spread, range, _ridgeReading);
    }

    private void UpdateFps(double time)
    {
        if (!double.IsNaN(_lastFrameTime))
        {
            double delta = time - _lastFrameTime;
            if (delta > 0)
            {
                double instant = 1 / delta;
                _fps = _fps <= 0 ? instant : _fps + 0.1 * (instant - _fps);
            }
        }
        _lastFrameTime = time;
    }
}
