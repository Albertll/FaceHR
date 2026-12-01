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
/// <param name="PulseMap">
/// Mapa pulsu (gdy włączona i gotowa): zgodność każdego pola mierzonego obszaru z pulsem, 0..1,
/// wierszami od lewego górnego; siatka <see cref="PulsePipeline.MapColumns"/> × <see cref="PulsePipeline.MapRows"/>.
/// </param>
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
    FrameDiagnostics? Diagnostics = null,
    IReadOnlyList<VariantReading>? Variants = null,
    RidgeReading? Ridge = null,
    MeasurementHint Hint = MeasurementHint.None,
    double[]? PulseMap = null);

/// <summary>
/// Tętno policzone tym samym algorytmem z innego wariantu obszaru pomiaru — do porównania
/// na żywo, który wariant radzi sobie najlepiej. Nie wpływa na pokazywany wynik.
/// </summary>
/// <param name="Name">Nazwa wariantu.</param>
/// <param name="State">Stan pomiaru tego wariantu.</param>
/// <param name="Bpm">Tętno, które pokazałaby aplikacja, gdyby mierzyła tym wariantem.</param>
/// <param name="Pulse">Ostatnia surowa estymacja wariantu.</param>
/// <param name="StableShare">Przez jaką część dotychczasowego pomiaru wariant miał stabilny odczyt (0..1).</param>
/// <param name="MeanSnrDb">Średni SNR wariantu od początku pomiaru.</param>
/// <param name="Coverage">Jaka część obszaru weszła do średniej (dla wariantów z własną maską skóry).</param>
/// <param name="RidgeStrength">Siła ścieżki tętna (tylko pierwszy wariant, z którego pochodzi wynik); próg pokazywania to 5,5.</param>
public sealed record VariantReading(
    string Name,
    MeasurementState State,
    double? Bpm,
    PulseResult? Pulse,
    double StableShare,
    double? MeanSnrDb,
    double? Coverage = null,
    double? RidgeStrength = null);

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
    private const double TintStrength = 0.35;

    private readonly Mat _measuredMask = new();
    private readonly Mat _tinted = new();

    // Mapa pulsu: mierzony obszar podzielony na pola, każde z własnym sygnałem. Tylko podgląd.
    public const int MapColumns = 10;
    public const int MapRows = 12;

    /// <summary>Zgodność z pulsem, od której pole zaczyna być podświetlane (sam szum daje do ok. 0,3).</summary>
    public const double MapFloor = 0.3;

    /// <summary>Zgodność, przy której podświetlenie pola jest pełne.</summary>
    public const double MapFull = 0.8;

    private static readonly Scalar MapColor = new(255, 220, 40);
    private const double MapStrength = 0.65;
    private readonly PulseMap _pulseMap = new(MapColumns, MapRows);
    private readonly Mat _mapPixels = new();
    private readonly Mat _mapCells = new();
    private readonly float[] _mapColors = new float[3 * MapColumns * MapRows];
    private double[]? _mapWeights;

    private readonly FaceTracker? _tracker;
    private readonly SkinSampler _sampler = new();
    private readonly SkinTone _skinTone = new();
    private readonly MeasurementSession _session = new();

    // Diagnostyka: osobne estymatory dla czoła i policzków oraz historia położenia twarzy z ostatniej sekundy.
    private readonly PulseEstimator[] _zoneEstimators =
        Enumerable.Range(0, FaceZones.SeparateZoneCount).Select(_ => new PulseEstimator()).ToArray();
    private readonly Queue<(double Time, double X, double Y, double Width)> _positions = new();
    private int _zonesAgreeing, _zonesMeasured;

    // Warianty obszaru pomiaru liczone równolegle, każdy pełnym torem (estymacja + śledzenie tętna).
    private static readonly (string Name, int Zone)[] ZoneVariants =
    [
        ("Szeroki", FaceZones.Wide),
        ("Otoczenie", FaceZones.Around),
        ("Ścisła maska", FaceZones.Tight),
        ("Ścisła maska 1/4", FaceZones.Coarse),
        ("Punkty twarzy", FaceZones.Anchored),
    ];

    /// <summary>Nazwy wariantów w kolejności, w jakiej trafiają do <see cref="FrameStatus.Variants"/>.</summary>
    public static readonly IReadOnlyList<string> VariantNames =
        ["Obecny", .. ZoneVariants.Select(v => v.Name), "Bez śledzenia"];

    private readonly MeasurementSession[] _variantSessions =
        ZoneVariants.Select(_ => new MeasurementSession(measureRespiration: false)).ToArray();
    private readonly SessionStatus?[] _variantStatus = new SessionStatus?[ZoneVariants.Length];
    private readonly double?[] _zoneCoverage = new double?[FaceZones.Count];

    // „Bez śledzenia”: ten sam obszar co „Obecny”, ale każde okno oceniane osobno, jak przed
    // wprowadzeniem śledzenia tętna — żeby było widać, co ono zmienia.
    private readonly MeasurementSession _plainSession = new(measureRespiration: false, trackRidge: false);
    private SessionStatus? _plainStatus;

    private readonly int[] _variantStable = new int[VariantNames.Count];
    private readonly int[] _variantSnrCount = new int[VariantNames.Count];
    private readonly double[] _variantSnrSum = new double[VariantNames.Count];
    private int _variantTicks;
    private IReadOnlyList<VariantReading>? _variants;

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
    /// <param name="drawOverlay">Czy narysować ramkę mierzonego obszaru.</param>
    /// <param name="showMask">Czy podświetlić piksele, które weszły do średniego koloru.</param>
    /// <param name="showPulseMap">
    /// Czy liczyć mapę pulsu i podświetlać pola, które niosą puls (zastępuje podświetlenie
    /// mierzonych pikseli, gdy mapa jest już gotowa — po ok. 6 s od włączenia).
    /// </param>
    public FrameStatus Process(
        Mat frame, double time, bool drawOverlay = true, bool showMask = false, bool showPulseMap = false)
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

        // Maskę trzeba zapamiętać teraz: pomiar stref poniżej korzysta z tego samego próbnika i ją nadpisze.
        bool maskUsed = sample is not null && _sampler.LastUsedMask;
        if (showMask && maskUsed) _sampler.CopyLastMask(_measuredMask);

        // Obszar zaczepiony o punkty twarzy; bez modelu twarzy punktów nie ma, więc pokrywa się z głównym.
        Rect? anchored = _tracker is null ? region : _tracker.AnchoredRegion();
        (double R, double G, double B)?[]? zones = face is { } box ? SampleZones(frame, box, anchored) : null;
        if (showPulseMap && sample is not null && region is { } mapped)
        {
            SamplePulseMap(frame, mapped, time);
        }
        else if (!showPulseMap || region is null)
        {
            _pulseMap.Reset();
            _mapWeights = null;
        }

        // Położenie twarzy przydaje się pomiarowi oddechu (głowa lekko porusza się w jego rytm).
        (double CenterY, double Width)? position = region is { } placed
            ? (placed.Y + placed.Height / 2.0, placed.Width)
            : null;
        SessionStatus status = _session.Process(time, sample, position);

        // Mapa odświeża się razem z estymacją; wzorcem jest tętno pokazywane, a gdy go nie ma — surowe.
        if (showPulseMap && status.EstimateUpdated)
            _mapWeights = status.Pulse is { } latest ? _pulseMap.Compute(status.Bpm ?? latest.Bpm) : null;

        // Rysowanie dopiero po wszystkich pomiarach, żeby nie wpływało na średni kolor.
        if (showPulseMap && _mapWeights is { } weights && sample is not null && region is { } heated)
            DrawPulseMap(frame, heated, weights);
        else if (showMask && sample is not null && region is { } measured)
            TintMeasuredPixels(frame, measured, maskUsed);
        if (drawOverlay && region is { } shown)
            Cv2.Rectangle(frame, shown, sample is not null ? ActiveColor : IdleColor, 2, LineTypes.AntiAlias);

        var diagnostics = new FrameDiagnostics(
            status.ReadingSpread, status.RecentRange,
            UpdateZoneAgreement(time, zones, status), _zonesMeasured,
            UpdateMotion(time, region));
        IReadOnlyList<VariantReading>? variants = UpdateVariants(time, sample, zones, status);

        // Podpowiedź, co poprawić: ze stałej ramki (bez modelu twarzy) wielkości twarzy nie znamy.
        MeasurementHint hint = sample is { } measuredColor
            ? MeasurementHints.Pick(
                status.Fps,
                MeasurementHints.Brightness(measuredColor),
                _tracker is not null && face is { } faceBox ? faceBox.Width / (double)frame.Width : null,
                diagnostics.Motion)
            : MeasurementHint.None;

        return new FrameStatus(
            status.State, status.Bpm, status.Pulse, status.SecondsToFirstReading, status.Fps,
            skinFraction, TracksFace, time, sample, region, status.EstimateUpdated, status.EstimateAccepted, zones,
            status.BreathsPerMinute, status.Respiration, diagnostics, variants, status.Ridge, hint,
            showPulseMap ? _mapWeights : null);
    }

    /// <summary>Średni kolor każdego pola siatki rozpiętej na mierzonym obszarze — przed rysowaniem na klatce.</summary>
    private void SamplePulseMap(Mat frame, Rect region, double time)
    {
        region &= new Rect(0, 0, frame.Width, frame.Height);
        if (region.Width < 2 * MapColumns || region.Height < 2 * MapRows)
        {
            // Pola mniejsze niż 2×2 piksele to już sam szum.
            _pulseMap.Reset();
            _mapWeights = null;
            return;
        }

        // Średnie liczone na liczbach zmiennoprzecinkowych: puls zmienia kolor o ułamek poziomu
        // jasności, więc zaokrąglenie średniej pola do liczby całkowitej by go zgubiło.
        using (var view = new Mat(frame, region))
            view.ConvertTo(_mapPixels, MatType.CV_32FC3);
        Cv2.Resize(_mapPixels, _mapCells, new Size(MapColumns, MapRows), 0, 0, InterpolationFlags.Area);
        if (!_mapCells.GetArray(out Vec3f[] cells) || cells.Length != MapColumns * MapRows) return;
        for (int i = 0; i < cells.Length; i++)
        {
            _mapColors[3 * i] = cells[i].Item2;
            _mapColors[3 * i + 1] = cells[i].Item1;
            _mapColors[3 * i + 2] = cells[i].Item0;
        }
        _pulseMap.Add(time, _mapColors);
    }

    /// <summary>Podświetla pola mierzonego obszaru tym mocniej, im lepiej ich sygnał zgadza się z pulsem.</summary>
    private static void DrawPulseMap(Mat frame, Rect region, double[] weights)
    {
        region &= new Rect(0, 0, frame.Width, frame.Height);
        if (region.Width < MapColumns || region.Height < MapRows) return;

        for (int row = 0; row < MapRows; row++)
        {
            for (int column = 0; column < MapColumns; column++)
            {
                double level = (weights[row * MapColumns + column] - MapFloor) / (MapFull - MapFloor);
                double strength = MapStrength * Math.Clamp(level, 0, 1);
                if (strength < 0.03) continue;

                int x0 = region.X + column * region.Width / MapColumns;
                int x1 = region.X + (column + 1) * region.Width / MapColumns;
                int y0 = region.Y + row * region.Height / MapRows;
                int y1 = region.Y + (row + 1) * region.Height / MapRows;
                using var cell = new Mat(frame, new Rect(x0, y0, x1 - x0, y1 - y0));
                cell.ConvertTo(cell, -1, 1 - strength);
                Cv2.Add(
                    cell,
                    new Scalar(MapColor.Val0 * strength, MapColor.Val1 * strength, MapColor.Val2 * strength),
                    cell);
            }
        }
    }

    /// <summary>Podsumowanie dotychczasowego pomiaru (czas, tętno średnie i skrajne, udział pewnych odczytów).</summary>
    public SessionSummary Summary => _session.Summary;

    /// <summary>
    /// Prowadzi pomiar każdym wariantem obszaru i — razem z główną estymacją, co pół sekundy —
    /// odświeża ich zestawienie.
    /// </summary>
    private IReadOnlyList<VariantReading>? UpdateVariants(
        double time, (double R, double G, double B)? sample, (double R, double G, double B)?[]? zones,
        SessionStatus status)
    {
        _plainStatus = _plainSession.Process(time, sample);
        for (int i = 0; i < ZoneVariants.Length; i++)
        {
            int zone = ZoneVariants[i].Zone;
            _variantStatus[i] = _variantSessions[i].Process(time, zones is not null && zone < zones.Length ? zones[zone] : null);
        }

        if (!status.EstimateUpdated) return _variants;

        var readings = new (MeasurementState State, double? Bpm, PulseResult? Pulse, double? Coverage)[VariantNames.Count];
        readings[0] = (status.State, status.Bpm, status.Pulse, null);
        for (int i = 0; i < ZoneVariants.Length; i++)
        {
            SessionStatus variant = _variantStatus[i]!;
            double? coverage = FaceZones.IsSkinOnly(ZoneVariants[i].Zone) ? _zoneCoverage[ZoneVariants[i].Zone] : null;
            readings[i + 1] = (variant.State, variant.Bpm, variant.Pulse, zones is null ? null : coverage);
        }

        SessionStatus plain = _plainStatus!;
        readings[^1] = (plain.State, plain.Bpm, plain.Pulse, null);

        // Zestawienie liczy się od chwili, gdy główny pomiar ma pierwszą estymację — wszystkie
        // warianty dostają klatki z tych samych chwil, więc startują równo.
        bool counted = status.State != MeasurementState.NoFace && status.Pulse is not null;
        if (counted) _variantTicks++;

        var result = new VariantReading[readings.Length];
        for (int i = 0; i < readings.Length; i++)
        {
            var r = readings[i];
            if (counted)
            {
                if (r.State == MeasurementState.Measuring) _variantStable[i]++;
                if (r.State != MeasurementState.NoFace && r.Pulse is { } pulse)
                {
                    _variantSnrSum[i] += pulse.SnrDb;
                    _variantSnrCount[i]++;
                }
            }
            result[i] = new VariantReading(
                VariantNames[i], r.State, r.Bpm, r.Pulse,
                _variantTicks == 0 ? 0 : _variantStable[i] / (double)_variantTicks,
                _variantSnrCount[i] == 0 ? null : _variantSnrSum[i] / _variantSnrCount[i],
                r.Coverage,
                i == 0 && status.State != MeasurementState.NoFace ? status.Ridge?.Strength : null);
        }
        return _variants = result;
    }

    /// <summary>
    /// Podświetla na zielono piksele, z których policzono średni kolor: te z maski skóry,
    /// a gdy maska nie była użyta (za mało skóry) — cały obszar.
    /// </summary>
    private void TintMeasuredPixels(Mat frame, Rect region, bool maskUsed)
    {
        region &= new Rect(0, 0, frame.Width, frame.Height);
        if (region.Width <= 0 || region.Height <= 0) return;

        using var view = new Mat(frame, region);
        using var color = new Mat(view.Size(), view.Type(), ActiveColor);
        Cv2.AddWeighted(view, 1 - TintStrength, color, TintStrength, 0, _tinted);
        if (maskUsed && _measuredMask.Size() == view.Size())
            _tinted.CopyTo(view, _measuredMask);
        else
            _tinted.CopyTo(view);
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

    /// <summary>
    /// Średni kolor czoła, policzków i dwóch większych obszarów porównawczych — do zapisu
    /// i diagnostyki, nie wpływa na pokazywany wynik.
    /// </summary>
    private (double R, double G, double B)?[] SampleZones(Mat frame, Rect face, Rect? anchored)
    {
        PixelRect[] parts = FaceZones.Split(new PixelRect(face.X, face.Y, face.X + face.Width, face.Y + face.Height));
        var zones = new (double R, double G, double B)?[FaceZones.Count];
        for (int i = 0; i < zones.Length; i++)
        {
            Rect zone;
            if (i < parts.Length) zone = new Rect(parts[i].Left, parts[i].Top, parts[i].Width, parts[i].Height);
            else if (i == FaceZones.Anchored && anchored is { } fromLandmarks) zone = fromLandmarks;
            else continue;
            // Obszar wychodzący poza twarz liczy się tylko z pikseli w odcieniu skóry — nigdy z tła.
            bool skinOnly = FaceZones.IsSkinOnly(i);
            _zoneCoverage[i] = null;
            if (_sampler.TrySample(frame, zone, requireSkin: skinOnly, out Scalar mean, out double fraction, _skinTone,
                    adapt: false,
                    minSkinFraction: skinOnly ? FaceZones.SkinOnlyMinFraction : SkinSampler.DefaultMinSkinFraction,
                    toneRange: FaceZones.ToneRange(i), lumaBand: FaceZones.LumaBand(i),
                    maskScale: FaceZones.MaskScale(i)))
            {
                zones[i] = (mean.Val2, mean.Val1, mean.Val0);
                _zoneCoverage[i] = fraction;
            }
        }
        return zones;
    }

    /// <summary>Obszar czoła i policzków wewnątrz prostokąta twarzy.</summary>
    public static Rect SkinRegion(Rect face) => new(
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
        _mapPixels.Dispose();
        _mapCells.Dispose();
        _sampler.Dispose();
        _measuredMask.Dispose();
        _tinted.Dispose();
    }
}
