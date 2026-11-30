namespace FaceHR.Core;

/// <summary>Ustawienia śledzenia tętna między kolejnymi estymacjami.</summary>
public sealed class PulseTrackerOptions
{
    /// <summary>Z ilu ostatnich przyjętych odczytów liczona jest pokazywana mediana.</summary>
    public int SmoothingCount { get; init; } = 5;

    /// <summary>Ile odczytów trzeba przyjąć, zanim wynik zostanie pokazany.</summary>
    public int MinReadings { get; init; } = 3;

    /// <summary>
    /// O ile uderzeń/min słabszy odczyt może odbiegać od pokazywanego tętna,
    /// żeby mimo to został przyjęty.
    /// </summary>
    public double ConsistencyToleranceBpm { get; init; } = 8;

    /// <summary>O ile dB poniżej progu może być SNR odczytu zgodnego z pokazywanym tętnem.</summary>
    public double ConsistencyMarginDb { get; init; } = 3;

    /// <summary>Po ilu sekundach bez przyjętego odczytu wynik znika.</summary>
    public double StaleSeconds { get; init; } = 5;
}

/// <summary>
/// Decyduje, które estymacje przyjąć, i wygładza pokazywane tętno.
/// Odczyt przechodzi, gdy sam jest wyraźny (SNR powyżej progu) albo gdy jest nieco
/// słabszy, ale zgodny z już pokazywanym tętnem. Ta druga droga działa dopiero po
/// „złapaniu” pulsu wyraźnymi odczytami: szum rzadko trafia akurat w pobliże
/// bieżącej wartości, więc czułość rośnie bez wyraźnego wzrostu fałszywych wskazań.
/// Wartości domyślne dobrano na nagranych pomiarach z kamery.
/// </summary>
public sealed class PulseTracker
{
    private readonly PulseTrackerOptions _options;
    private readonly BpmSmoother _smoother;
    private double _lastAcceptedTime = double.NegativeInfinity;

    public PulseTracker(PulseTrackerOptions? options = null)
    {
        _options = options ?? new PulseTrackerOptions();
        _smoother = new BpmSmoother(_options.SmoothingCount, _options.MinReadings);
    }

    /// <summary>Pokazywane tętno albo null, gdy brak wystarczająco pewnych odczytów.</summary>
    public double? Bpm => _smoother.Current;

    public void Reset()
    {
        _smoother.Reset();
        _lastAcceptedTime = double.NegativeInfinity;
    }

    /// <summary>Przetwarza wynik kolejnej próby estymacji (null = estymacja się nie udała).</summary>
    /// <returns>True, gdy odczyt został przyjęty.</returns>
    public bool Update(double timeSeconds, PulseResult? result)
    {
        bool accepted = result is not null && IsAcceptable(result);
        if (accepted)
        {
            _smoother.Add(result!.Bpm);
            _lastAcceptedTime = timeSeconds;
        }
        else if (timeSeconds - _lastAcceptedTime > _options.StaleSeconds)
        {
            _smoother.Reset();
        }
        return accepted;
    }

    private bool IsAcceptable(PulseResult result)
    {
        if (result.IsReliable) return true;

        return _smoother.Current is { } shown
            && Math.Abs(result.Bpm - shown) <= _options.ConsistencyToleranceBpm
            && result.SnrDb >= result.ThresholdDb - _options.ConsistencyMarginDb;
    }
}
