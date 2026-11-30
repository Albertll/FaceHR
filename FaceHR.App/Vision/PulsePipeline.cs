using FaceHR.Core;
using OpenCvSharp;

namespace FaceHR.App.Vision;

/// <param name="State">Stan pomiaru.</param>
/// <param name="Bpm">Wygładzone tętno albo null, gdy brak wiarygodnego odczytu.</param>
/// <param name="Pulse">Ostatnia surowa estymacja (przebieg, SNR).</param>
/// <param name="SecondsToFirstReading">Ile sekund danych brakuje do pierwszego odczytu.</param>
/// <param name="Fps">Zmierzona liczba klatek na sekundę.</param>
/// <param name="SkinFraction">Udział skóry w mierzonym obszarze.</param>
/// <param name="TracksFace">Czy twarz jest śledzona modelem (false = stała ramka).</param>
/// <param name="Time">Znacznik czasu klatki w sekundach.</param>
/// <param name="Sample">Średni kolor skóry z tej klatki albo null, gdy nie udało się go zmierzyć.</param>
/// <param name="Region">Obszar, z którego liczono kolor.</param>
/// <param name="EstimateUpdated">Czy przy tej klatce wykonano nową próbę estymacji.</param>
/// <param name="EstimateAccepted">Czy ostatnia estymacja została przyjęta do pokazywanego wyniku.</param>
/// <param name="Zones">Średni kolor stref twarzy (czoło, policzki) albo null, gdy twarzy nie znaleziono.</param>
public sealed record FrameStatus(
    MeasurementState State,
    double? Bpm,
    PulseResult? Pulse,
    double SecondsToFirstReading,
    double Fps,
    double SkinFraction,
    bool TracksFace,
    double Time,
    (double R, double G, double B)? Sample,
    Rect? Region,
    bool EstimateUpdated,
    bool EstimateAccepted,
    (double R, double G, double B)?[]? Zones,
    double? BreathsPerMinute = null,
    RespirationResult? Respiration = null,
    FrameDiagnostics? Diagnostics = null);

/// <summary>Parametry pomocnicze pokazywane w panelu diagnostyki; nie wpływają na wynik.</summary>
/// <param name="ReadingSpread">Rozrzut pięciu ostatnich surowych odczytów (/min).</param>
/// <param name="RecentRange">Zmiana surowego tętna w ostatnich 12 s (/min).</param>
/// <param name="ZonesAgreeing">Ile stref twarzy z osobna wskazuje to samo tętno (do 4/min różnicy).</param>
/// <param name="ZonesMeasured">Ile stref dało własny odczyt.</param>
/// <param name="Motion">Największe przesunięcie lub zmiana rozmiaru twarzy w ostatniej sekundzie, jako ułamek jej szerokości.</param>
public sealed record FrameDiagnostics(
    double? ReadingSpread,
    double? RecentRange,
    int ZonesAgreeing,
    int ZonesMeasured,
    double? Motion);

/// <summary>
/// Cały tor pomiaru dla jednej klatki: twarz → obszar skóry → średni kolor → tętno.
/// Część obrazowa jest tutaj, a sam pomiar prowadzi wspólna <see cref="MeasurementSession"/>.
/// Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class PulsePipeline : IDisposable
{
    private static readonly Scalar ActiveColor = new(110, 220, 80);
    private static readonly Scalar IdleColor = new(60, 170, 250);

    private readonly FaceTracker? _tracker;
    private readonly SkinSampler _sampler = new();
    private readonly SkinTone _skinTone = new();
    private readonly MeasurementSession _session = new();

    // Diagnostyka: osobne estymatory dla czoła i policzków oraz historia położenia twarzy z ostatniej sekundy.
    private readonly PulseEstimator[] _zoneEstimators =
        Enumerable.Range(0, FaceZones.Count).Select(_ => new PulseEstimator()).ToArray();
    private readonly Queue<(double Time, double X, double Y, double Width)> _positions = new();
    private int _zonesAgreeing, _zonesMeasured;

    /// <param name="faceModelPath">
    /// Ścieżka do modelu YuNet. Null włącza tryb bez wykrywania twarzy:
    /// pomiar ze stałej ramki na środku kadru.
    /// </param>
    public PulsePipeline(string? faceModelPath)
    {
        _tracker = faceModelPath is null ? null : new FaceTracker(faceModelPath);
    }

    public bool TracksFace => _tracker is not null;

    /// <summary>Przetwarza klatkę BGR; opcjonalnie rysuje na niej mierzony obszar.</summary>
    /// <param name="time">Rosnący znacznik czasu klatki w sekundach.</param>
    public FrameStatus Process(Mat frame, double time, bool drawOverlay = true)
    {
        // Bez modelu twarzy rolę prostokąta twarzy pełni stała ramka na środku kadru.
        Rect? face = _tracker is null ? GuideRegion(frame.Width, frame.Height) : _tracker.Locate(frame);
        Rect? region = _tracker is null ? face : face is { } found ? SkinRegion(found) : null;

        (double R, double G, double B)? sample = null;
        double skinFraction = 0;
        if (region is { } area &&
            _sampler.TrySample(frame, area, requireSkin: _tracker is null, out Scalar mean, out skinFraction, _skinTone))
        {
            sample = (mean.Val2, mean.Val1, mean.Val0);
        }
        else
        {
            // Twarzy albo skóry nie ma: następna osoba albo inne światło zaczynają od nowego odcienia.
            _skinTone.Reset();
        }

        (double R, double G, double B)?[]? zones = face is { } box ? SampleZones(frame, box) : null;

        // Położenie twarzy przydaje się pomiarowi oddechu (głowa lekko porusza się w jego rytm).
        (double CenterY, double Width)? position = region is { } placed
            ? (placed.Y + placed.Height / 2.0, placed.Width)
            : null;
        SessionStatus status = _session.Process(time, sample, position);

        // Rysowanie dopiero po pomiarze, żeby ramka nie wpływała na średni kolor.
        if (drawOverlay && region is { } shown)
            Cv2.Rectangle(frame, shown, sample is not null ? ActiveColor : IdleColor, 2, LineTypes.AntiAlias);

        var diagnostics = new FrameDiagnostics(
            status.ReadingSpread, status.RecentRange,
            UpdateZoneAgreement(time, zones, status), _zonesMeasured,
            UpdateMotion(time, region));

        return new FrameStatus(
            status.State, status.Bpm, status.Pulse, status.SecondsToFirstReading, status.Fps,
            skinFraction, TracksFace, time, sample, region, status.EstimateUpdated, status.EstimateAccepted, zones,
            status.BreathsPerMinute, status.Respiration, diagnostics);
    }

    /// <summary>
    /// Liczy tętno osobno z czoła i z każdego policzka i sprawdza, ile stref zgadza się
    /// z wynikiem z całego obszaru. Przeliczane razem z główną estymacją (co pół sekundy).
    /// </summary>
    private int UpdateZoneAgreement(double time, (double R, double G, double B)?[]? zones, SessionStatus status)
    {
        for (int i = 0; i < _zoneEstimators.Length; i++)
        {
            if (zones is not null && i < zones.Length && zones[i] is { } color)
                _zoneEstimators[i].Add(time, color.R, color.G, color.B);
        }

        if (!status.EstimateUpdated) return _zonesAgreeing;

        _zonesAgreeing = 0;
        _zonesMeasured = 0;
        if (status.Pulse is not { } main) return 0;
        foreach (PulseEstimator estimator in _zoneEstimators)
        {
            // Estymator sam czyści bufor po przerwie w danych, więc stare próbki nie zafałszują wyniku.
            if (time - estimator.LastSampleTime > 1 || estimator.Estimate() is not { } zone) continue;
            _zonesMeasured++;
            if (Math.Abs(zone.Bpm - main.Bpm) <= 4) _zonesAgreeing++;
        }
        return _zonesAgreeing;
    }

    /// <summary>Największa zmiana położenia lub rozmiaru twarzy względem stanu sprzed sekundy.</summary>
    private double? UpdateMotion(double time, Rect? region)
    {
        if (region is not { } r)
        {
            _positions.Clear();
            return null;
        }

        _positions.Enqueue((time, r.X + r.Width / 2.0, r.Y + r.Height / 2.0, r.Width));
        while (_positions.Count > 1 && _positions.Peek().Time < time - 1.0) _positions.Dequeue();

        var past = _positions.Peek();
        if (time - past.Time < 0.5 || past.Width <= 0) return null;
        double shiftX = Math.Abs(r.X + r.Width / 2.0 - past.X) / past.Width;
        double shiftY = Math.Abs(r.Y + r.Height / 2.0 - past.Y) / past.Width;
        double resize = Math.Abs(r.Width - past.Width) / past.Width;
        return Math.Max(resize, Math.Max(shiftX, shiftY));
    }

    /// <summary>Średni kolor czoła i policzków — tylko do zapisu, nie wpływa na pokazywany wynik.</summary>
    private (double R, double G, double B)?[] SampleZones(Mat frame, Rect face)
    {
        PixelRect[] parts = FaceZones.Split(new PixelRect(face.X, face.Y, face.X + face.Width, face.Y + face.Height));
        var zones = new (double R, double G, double B)?[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            var zone = new Rect(parts[i].Left, parts[i].Top, parts[i].Width, parts[i].Height);
            if (_sampler.TrySample(frame, zone, requireSkin: false, out Scalar mean, out _, _skinTone, adapt: false))
                zones[i] = (mean.Val2, mean.Val1, mean.Val0);
        }
        return zones;
    }

    /// <summary>Obszar czoła i policzków wewnątrz prostokąta twarzy.</summary>
    private static Rect SkinRegion(Rect face) => new(
        face.X + (int)(face.Width * 0.15),
        face.Y + (int)(face.Height * 0.05),
        (int)(face.Width * 0.70),
        (int)(face.Height * 0.70));

    /// <summary>Stała ramka na środku kadru dla trybu bez wykrywania twarzy.</summary>
    private static Rect GuideRegion(int width, int height)
    {
        int h = (int)(height * 0.55);
        int w = Math.Min(width, (int)(h * 0.75));
        return new Rect((width - w) / 2, (height - h) / 2, w, h);
    }

    public void Dispose()
    {
        _tracker?.Dispose();
        _sampler.Dispose();
    }
}
