namespace FaceHR.Core;

/// <summary>Ustawienia śledzenia tętna przez kolejne widma.</summary>
public sealed class PulseRidgeOptions
{
    /// <summary>Jaka część dotychczasowej oceny ścieżki zostaje po każdym kroku (starsze widma liczą się coraz mniej).</summary>
    public double Decay { get; init; } = 0.95;

    /// <summary>
    /// O ile kroków wstecz podawany jest wynik. Tętno sprzed kilku kroków jest pewniejsze niż bieżące,
    /// bo potwierdzają je także widma, które przyszły po nim; kosztem jest opóźnienie (6 kroków = 3 s).
    /// </summary>
    public int LagSteps { get; init; } = 6;

    /// <summary>O ile prążków widma tętno może się zmienić między krokami (14 prążków to ok. 3/min na 0,5 s).</summary>
    public int MaxJumpBins { get; init; } = 14;

    /// <summary>Kara za każdy prążek zmiany między krokami — ścieżka ma być gładka.</summary>
    public double JumpPenalty { get; init; } = 0.05;

    /// <summary>Z ilu ostatnich kroków liczona jest siła ścieżki (20 kroków = 10 s).</summary>
    public int StrengthSteps { get; init; } = 20;

    /// <summary>
    /// Siła ścieżki, od której wynik jest pokazywany. Na 91 minutach nagrań z kamery próg 5,5 dawał
    /// liczbę przez ok. 80% czasu przy błędnych wskazaniach rzędu 0,3%, a na samym szumie (bez pulsu)
    /// ścieżka przekraczała go przez ok. 3% czasu.
    /// </summary>
    public double ConfidentStrength { get; init; } = 5.5;

    /// <summary>Przerwa między krokami (s), po której śledzenie zaczyna od nowa.</summary>
    public double MaxGapSeconds { get; init; } = 2.0;
}

/// <param name="Bpm">Tętno na ścieżce — sprzed <see cref="DelaySeconds"/> sekund.</param>
/// <param name="Strength">
/// Średnia wartość widma wzdłuż ścieżki w ostatnich krokach, w jednostkach średniej mocy pasma.
/// </param>
/// <param name="IsConfident">Czy siła ścieżki przekracza próg pokazywania.</param>
/// <param name="DelaySeconds">O ile sekund wynik jest opóźniony względem ostatniego widma.</param>
public sealed record RidgeReading(double Bpm, double Strength, bool IsConfident, double DelaySeconds);

/// <summary>
/// Śledzi tętno jako gładką ścieżkę przez kolejne widma, zamiast oceniać każde okno osobno.
/// Pojedyncze widmo bywa zaszumione i jego najwyższy pik nie zawsze jest pulsem, ale puls zmienia
/// się powoli, więc prawdziwy pik układa się w ciągłą linię, a przypadkowe — nie. W każdym kroku
/// każdy prążek dostaje ocenę: własna moc plus najlepsza ocena z sąsiednich prążków poprzedniego
/// kroku (algorytm Viterbiego z zapominaniem). Wynikiem jest ścieżka prowadząca do prążka z najwyższą
/// oceną, odczytana kilka kroków wstecz. Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class PulseRidgeTracker
{
    private readonly PulseRidgeOptions _options;
    private readonly int _history;

    // Ostatnie kroki: widmo i wskaźniki „skąd przyszła najlepsza ścieżka” (null dla pierwszego kroku).
    private readonly LinkedList<(double Time, double[] Spectrum, int[]? Back)> _steps = new();
    private double[]? _score;
    private double _startBpm, _stepBpm;

    public PulseRidgeTracker(PulseRidgeOptions? options = null)
    {
        _options = options ?? new PulseRidgeOptions();
        _history = Math.Max(_options.StrengthSteps, _options.LagSteps + 1);
    }

    public void Reset()
    {
        _steps.Clear();
        _score = null;
    }

    /// <summary>Uwzględnia kolejną estymację; null (brak danych) zaczyna śledzenie od nowa.</summary>
    /// <returns>Odczyt ze ścieżki albo null, dopóki nie zebrało się dość kroków.</returns>
    public RidgeReading? Update(double timeSeconds, PulseResult? result)
    {
        if (result?.BandSpectrum is not { Length: > 0 } spectrum)
        {
            Reset();
            return null;
        }

        bool restart = _score is null
            || _score.Length != spectrum.Length
            || timeSeconds - _steps.Last!.Value.Time > _options.MaxGapSeconds;
        if (restart)
        {
            Reset();
            _score = (double[])spectrum.Clone();
            (_startBpm, _stepBpm) = (result.BandStartBpm, result.BandStepBpm);
            _steps.AddLast((timeSeconds, spectrum, null));
        }
        else
        {
            int bins = spectrum.Length;
            var next = new double[bins];
            var back = new int[bins];
            for (int k = 0; k < bins; k++)
            {
                double best = double.NegativeInfinity;
                int from = k;
                int low = Math.Max(0, k - _options.MaxJumpBins), high = Math.Min(bins - 1, k + _options.MaxJumpBins);
                for (int q = low; q <= high; q++)
                {
                    double candidate = _options.Decay * _score![q] - _options.JumpPenalty * Math.Abs(q - k);
                    if (candidate > best)
                    {
                        best = candidate;
                        from = q;
                    }
                }
                next[k] = best + spectrum[k];
                back[k] = from;
            }
            _score = next;
            _steps.AddLast((timeSeconds, spectrum, back));
            while (_steps.Count > _history) _steps.RemoveFirst();
        }

        if (_steps.Count < _history) return null;

        // Cofamy się po ścieżce od najlepszego bieżącego prążka.
        int at = 0;
        for (int k = 1; k < _score!.Length; k++)
        {
            if (_score[k] > _score[at]) at = k;
        }

        double strength = 0;
        int reported = at;
        double reportedTime = timeSeconds;
        int age = 0;
        for (LinkedListNode<(double Time, double[] Spectrum, int[]? Back)>? node = _steps.Last;
             node is not null;
             node = node.Previous, age++)
        {
            if (age < _options.StrengthSteps) strength += node.Value.Spectrum[at];
            if (age == _options.LagSteps)
            {
                reported = at;
                reportedTime = node.Value.Time;
            }
            if (node.Value.Back is { } back) at = back[at];
        }
        strength /= _options.StrengthSteps;

        return new RidgeReading(
            _startBpm + reported * _stepBpm,
            strength,
            strength >= _options.ConfidentStrength,
            timeSeconds - reportedTime);
    }
}
