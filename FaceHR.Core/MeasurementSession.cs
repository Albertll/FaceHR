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
/// <param name="Bpm">Wygładzone tętno albo null, gdy brak wiarygodnego odczytu.</param>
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
    double? RecentRange = null);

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

    private readonly PulseEstimator _estimator;
    private readonly PulseTracker _tracker;
    private readonly RespirationEstimator _respiration = new();
    private readonly RespirationTracker _breathTracker = new();
    private readonly bool _measureRespiration;

    private RespirationResult? _latestRespiration;
    private double _lastRespirationTime = double.NegativeInfinity;

    /// <summary>Surowe odczyty tętna z ostatnich 12 s (24 estymacje) — do wskaźników diagnostycznych.</summary>
    private readonly Queue<double> _recentRaw = new();
    private const int RecentRawCapacity = 24;

    private PulseResult? _latest;
    private bool _latestAccepted;
    private double _lastSampleTime = double.NegativeInfinity;
    private double _lastEstimateTime = double.NegativeInfinity;
    private double _lastFrameTime = double.NaN;
    private double _fps;

    /// <param name="measureRespiration">
    /// Czy liczyć też częstość oddechu. Ma to sens tylko dla twarzy; przy palcu na obiektywie
    /// metoda oddechowa (oparta na odcieniu skóry i ruchu głowy) nie ma zastosowania.
    /// </param>
    public MeasurementSession(
        PulseEstimatorOptions? estimatorOptions = null,
        PulseTrackerOptions? trackerOptions = null,
        bool measureRespiration = true)
    {
        _estimator = new PulseEstimator(estimatorOptions);
        _tracker = new PulseTracker(trackerOptions);
        _measureRespiration = measureRespiration;
    }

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

        MeasurementState state;
        if (sample is null && time - _lastSampleTime > NoFaceDelay) state = MeasurementState.NoFace;
        else if (_latest is null) state = MeasurementState.Collecting;
        else if (_latestAccepted && _tracker.Bpm is not null) state = MeasurementState.Measuring;
        else state = MeasurementState.WeakSignal;

        double missing = Math.Max(0, _estimator.Options.MinWindowSeconds - _estimator.BufferedSeconds);
        double? spread = null, range = null;
        if (_recentRaw.Count >= 5)
        {
            double[] raw = _recentRaw.ToArray();
            spread = SignalMath.StdDev(raw[^5..]);
            range = raw.Max() - raw.Min();
        }

        return new SessionStatus(
            state, _tracker.Bpm, _latest, missing, _fps, time, estimateUpdated, _latestAccepted,
            state == MeasurementState.NoFace ? null : _breathTracker.Current, _latestRespiration,
            spread, range);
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
