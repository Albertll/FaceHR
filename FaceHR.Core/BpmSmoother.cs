namespace FaceHR.Core;

/// <summary>
/// Wygładza kolejne odczyty tętna medianą z ostatnich wiarygodnych estymacji,
/// żeby pojedynczy błędny pik nie przeskakiwał na ekranie.
/// </summary>
public sealed class BpmSmoother
{
    private readonly int _capacity;
    private readonly int _minCount;
    private readonly Queue<double> _values = new();
    private double _median;

    /// <param name="capacity">Z ilu ostatnich odczytów liczona jest mediana.</param>
    /// <param name="minCount">
    /// Ile odczytów trzeba zebrać, zanim wynik zostanie pokazany. Chroni przed
    /// wyświetleniem tętna po jednym przypadkowym piku w szumie.
    /// </param>
    public BpmSmoother(int capacity = 7, int minCount = 3)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (minCount < 1 || minCount > capacity) throw new ArgumentOutOfRangeException(nameof(minCount));
        _capacity = capacity;
        _minCount = minCount;
    }

    /// <summary>Wygładzona wartość albo null, gdy odczytów jest jeszcze za mało.</summary>
    public double? Current => _values.Count >= _minCount ? _median : null;

    public void Reset() => _values.Clear();

    /// <summary>Dodaje wiarygodny odczyt i zwraca medianę z ostatnich.</summary>
    public double Add(double bpm)
    {
        _values.Enqueue(bpm);
        while (_values.Count > _capacity) _values.Dequeue();

        double[] sorted = _values.ToArray();
        Array.Sort(sorted);
        int mid = sorted.Length / 2;
        _median = sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        return _median;
    }
}
