using System.Globalization;

namespace FaceHR.Core;

/// <summary>Jedna zmierzona próbka koloru skóry.</summary>
public readonly record struct RgbSample(double Time, double R, double G, double B);

/// <summary>Wynik estymacji w danej chwili odtwarzanego pomiaru.</summary>
/// <param name="Time">Czas estymacji w sekundach.</param>
/// <param name="Result">Surowa estymacja.</param>
/// <param name="Accepted">Czy odczyt został przyjęty przez <see cref="PulseTracker"/>.</param>
/// <param name="ShownBpm">Tętno, które w tej chwili pokazałaby aplikacja.</param>
public sealed record ReplayPoint(double Time, PulseResult Result, bool Accepted, double? ShownBpm);

/// <summary>
/// Odczyt zapisanych pomiarów i odtwarzanie ich z innymi ustawieniami estymatora —
/// pozwala stroić parametry bez ponownego siadania przed kamerą.
/// </summary>
public static class SessionLog
{
    /// <summary>Wczytuje próbki z pliku „*_samples.csv”; klatki bez pomiaru są pomijane.</summary>
    public static List<RgbSample> ReadSamples(string path)
    {
        var samples = new List<RgbSample>();
        // FileShare.ReadWrite: plik można czytać także wtedy, gdy aplikacja wciąż do niego pisze.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);

        CheckHeader(reader.ReadLine());
        while (reader.ReadLine() is { } line)
        {
            string[] parts = line.Split(',');
            if (TryReadColor(parts, 1, out RgbSample sample)) samples.Add(sample);
        }
        return samples;
    }

    /// <summary>
    /// Wczytuje osobne próbki każdej strefy twarzy (kolejność jak w <see cref="FaceZones.Names"/>).
    /// Dla plików sprzed dodania stref wszystkie listy są puste.
    /// </summary>
    public static List<RgbSample>[] ReadZoneSamples(string path)
    {
        var zones = new List<RgbSample>[FaceZones.Count];
        for (int i = 0; i < zones.Length; i++) zones[i] = new List<RgbSample>();

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);

        CheckHeader(reader.ReadLine());
        int firstZoneColumn = SessionRecorder.SamplesBaseHeader.Split(',').Length;
        while (reader.ReadLine() is { } line)
        {
            string[] parts = line.Split(',');
            for (int i = 0; i < zones.Length; i++)
            {
                if (TryReadColor(parts, firstZoneColumn + 3 * i, out RgbSample sample)) zones[i].Add(sample);
            }
        }
        return zones;
    }

    /// <summary>
    /// Wczytuje próbki z pliku „*_screen_samples.csv” (tryb „Ekran”), osobno dla każdej twarzy;
    /// kluczem jest numer twarzy. Każdą listę można odtworzyć przez <see cref="Replay"/>.
    /// </summary>
    public static SortedDictionary<int, List<RgbSample>> ReadFaceSamples(string path)
    {
        var faces = new SortedDictionary<int, List<RgbSample>>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);

        string? header = reader.ReadLine();
        if (header is null || !header.StartsWith(FaceSetRecorder.SamplesHeader, StringComparison.Ordinal))
            throw new InvalidDataException($"Nieoczekiwany nagłówek pliku próbek z ekranu: {header}");

        while (reader.ReadLine() is { } line)
        {
            string[] parts = line.Split(',');
            if (parts.Length < 5 ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int face) ||
                !TryReadColor(parts, 2, out RgbSample sample))
            {
                continue;
            }
            if (!faces.TryGetValue(face, out List<RgbSample>? list)) faces[face] = list = new List<RgbSample>();
            list.Add(sample);
        }
        return faces;
    }

    private static void CheckHeader(string? header)
    {
        // Nowsze pliki mają dodatkowe kolumny na końcu; kolumny podstawowe się nie zmieniają.
        if (header is null || !header.StartsWith(SessionRecorder.SamplesBaseHeader, StringComparison.Ordinal))
            throw new InvalidDataException($"Nieoczekiwany nagłówek pliku próbek: {header}");
    }

    /// <summary>Czyta czas (kolumna 0) i kolor z trzech kolejnych kolumn; false, gdy kolor jest pusty.</summary>
    private static bool TryReadColor(string[] parts, int column, out RgbSample sample)
    {
        sample = default;
        if (parts.Length < column + 3 || parts[column].Length == 0) return false;
        if (!TryParse(parts[0], out double time) || !TryParse(parts[column], out double r) ||
            !TryParse(parts[column + 1], out double g) || !TryParse(parts[column + 2], out double b))
        {
            return false;
        }
        sample = new RgbSample(time, r, g, b);
        return true;
    }

    /// <summary>
    /// Przepuszcza próbki przez estymator tak, jak robi to aplikacja:
    /// estymacja co <paramref name="intervalSeconds"/> sekundy.
    /// </summary>
    public static List<ReplayPoint> Replay(
        IEnumerable<RgbSample> samples,
        PulseEstimatorOptions? options = null,
        double intervalSeconds = 0.5,
        PulseTrackerOptions? trackerOptions = null)
    {
        var estimator = new PulseEstimator(options);
        var tracker = new PulseTracker(trackerOptions);
        var points = new List<ReplayPoint>();
        double lastEstimate = double.NegativeInfinity;

        foreach (RgbSample sample in samples)
        {
            estimator.Add(sample.Time, sample.R, sample.G, sample.B);
            if (sample.Time - lastEstimate < intervalSeconds) continue;

            lastEstimate = sample.Time;
            PulseResult? result = estimator.Estimate();
            bool accepted = tracker.Update(sample.Time, result);
            if (result is not null) points.Add(new ReplayPoint(sample.Time, result, accepted, tracker.Bpm));
        }
        return points;
    }

    private static bool TryParse(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
