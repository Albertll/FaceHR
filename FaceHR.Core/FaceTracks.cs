namespace FaceHR.Core;

/// <summary>Prostokąt twarzy w pikselach obrazu (lewy górny róg i rozmiar) i pewność wykrycia (0..1).</summary>
public readonly record struct FaceBox(double X, double Y, double Width, double Height, double Score = 1)
{
    public double CenterX => X + Width / 2;

    public double CenterY => Y + Height / 2;

    public bool Contains(double x, double y) => x >= X && x <= X + Width && y >= Y && y <= Y + Height;
}

/// <summary>Jedna śledzona twarz: stały numer i wygładzone położenie.</summary>
public sealed class FaceTrack
{
    internal FaceTrack(FaceBox box, double time)
    {
        Box = box;
        FirstSeen = time;
        LastSeen = time;
        Hits = 1;
    }

    /// <summary>Numer nadany po potwierdzeniu twarzy; nie zmienia się, dopóki jest śledzona.</summary>
    public int Id { get; internal set; }

    /// <summary>Wygładzone położenie twarzy.</summary>
    public FaceBox Box { get; internal set; }

    public double FirstSeen { get; }

    /// <summary>Czas ostatniego wykrycia przypisanego do tej twarzy.</summary>
    public double LastSeen { get; internal set; }

    /// <summary>Ile wykryć przypisano dotąd do tej twarzy.</summary>
    internal int Hits { get; set; }
}

/// <summary>
/// Przypisuje wykrycia twarzy z kolejnych klatek do tych samych osób, żeby każda miała własny,
/// ciągły pomiar. Trzy zasady trzymają numery w miejscu mimo niedoskonałego wykrywania:
/// <list type="bullet">
/// <item>twarz, której chwilowo nie wykryto (ktoś się odwrócił, zasłonił), jest podtrzymywana
/// przez kilka sekund w ostatnim położeniu i po powrocie zachowuje numer;</item>
/// <item>do podtrzymania śledzonej twarzy wystarcza wykrycie o niskiej pewności, ale nową twarz
/// zakłada tylko wykrycie pewne, i to powtórzone — pojedyncze przypadkowe wykrycia przepadają;</item>
/// <item>wykrycie nachodzące na śledzoną twarz zawsze należy do niej, nawet gdy przesunęła się
/// albo zmieniła rozmiar bardziej niż zwykle.</item>
/// </list>
/// Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class FaceTrackSet
{
    /// <summary>Największe przesunięcie środka między wykryciami, jako ułamek rozmiaru twarzy.</summary>
    private const double MaxShift = 0.5;

    /// <summary>O ile rośnie dopuszczalne przesunięcie z każdą sekundą bez wykrycia (do 1,0).</summary>
    private const double ShiftPerUnseenSecond = 0.15;

    /// <summary>Największa zmiana szerokości między wykryciami (w górę; w dół — odwrotność).</summary>
    private const double MaxResize = 1.6;

    /// <summary>Jak długo niepotwierdzona twarz czeka na drugie wykrycie.</summary>
    private const double TentativeSeconds = 0.8;

    /// <summary>Po dłuższej przerwie ramka przeskakuje do wykrycia zamiast dochodzić do niego stopniowo.</summary>
    private const double SnapAfterUnseenSeconds = 1.0;

    private readonly int _maxFaces;
    private readonly double _lostAfterSeconds;
    private readonly double _smoothing;
    private readonly int _confirmHits;
    private readonly double _newTrackScore;
    private readonly double _minNewWidth;
    private readonly List<FaceTrack> _all = [];
    private List<FaceTrack> _confirmed = [];
    private int _nextId = 1;

    /// <param name="maxFaces">Ile twarzy śledzić jednocześnie; nadmiarowe (najmniejsze) są pomijane.</param>
    /// <param name="lostAfterSeconds">Po jakim czasie bez wykrycia twarz przestaje być śledzona.</param>
    /// <param name="smoothing">Jaką część drogi do nowego wykrycia ramka pokonuje za jednym razem (0..1].</param>
    /// <param name="confirmHits">Ile wykryć potrzeba, żeby twarz dostała numer i trafiła na listę.</param>
    /// <param name="newTrackScore">Najniższa pewność wykrycia, które może założyć nową twarz.</param>
    /// <param name="minNewWidth">Najmniejsza szerokość wykrycia, które może założyć nową twarz.</param>
    public FaceTrackSet(
        int maxFaces = 10, double lostAfterSeconds = 4.0, double smoothing = 0.5, int confirmHits = 2,
        double newTrackScore = 0.8, double minNewWidth = 0)
    {
        _maxFaces = Math.Max(1, maxFaces);
        _lostAfterSeconds = lostAfterSeconds;
        _smoothing = Math.Clamp(smoothing, 0.01, 1);
        _confirmHits = Math.Max(1, confirmHits);
        _newTrackScore = newTrackScore;
        _minNewWidth = minNewWidth;
    }

    /// <summary>Potwierdzone twarze śledzone w tej chwili, w kolejności numerów.</summary>
    public IReadOnlyList<FaceTrack> Tracks => _confirmed;

    /// <summary>Ile różnych twarzy dostało numer od początku.</summary>
    public int TotalSeen => _nextId - 1;

    /// <summary>Uwzględnia wykrycia z jednej klatki i zwraca aktualną listę twarzy.</summary>
    public IReadOnlyList<FaceTrack> Update(double time, IReadOnlyList<FaceBox> detections)
    {
        // Pary (twarz, wykrycie) od najbliższych: zachłanne przypisanie wystarcza, bo twarze
        // na obrazie rzadko leżą bliżej siebie niż pół własnej szerokości.
        var pairs = new List<(double Distance, int Track, int Detection)>();
        for (int t = 0; t < _all.Count; t++)
        {
            FaceBox box = _all[t].Box;
            double limit = Math.Min(1.0, MaxShift + ShiftPerUnseenSecond * (time - _all[t].LastSeen));
            for (int d = 0; d < detections.Count; d++)
            {
                FaceBox found = detections[d];
                if (found.Width <= 0 || found.Height <= 0) continue;
                double ratio = found.Width / box.Width;
                if (ratio > MaxResize || ratio < 1 / MaxResize) continue;
                double distance = Math.Max(
                    Math.Abs(found.CenterX - box.CenterX) / box.Width,
                    Math.Abs(found.CenterY - box.CenterY) / box.Height);
                if (distance <= limit) pairs.Add((distance, t, d));
            }
        }
        pairs.Sort((a, b) => a.Distance.CompareTo(b.Distance));

        var trackTaken = new bool[_all.Count];
        var detectionTaken = new bool[detections.Count];
        foreach ((_, int t, int d) in pairs)
        {
            if (trackTaken[t] || detectionTaken[d]) continue;
            trackTaken[t] = true;
            detectionTaken[d] = true;
            Assign(_all[t], detections[d], time, snap: false);
        }

        // Druga tura: wykrycie nachodzące na twarz, która w tej klatce nie dostała żadnego, to wciąż
        // ta sama twarz (nagłe przybliżenie, większy ruch) — bez tego powstałaby druga ramka na tej samej osobie.
        for (int d = 0; d < detections.Count; d++)
        {
            FaceBox found = detections[d];
            if (detectionTaken[d] || found.Width <= 0 || found.Height <= 0) continue;
            for (int t = 0; t < trackTaken.Length; t++)
            {
                FaceBox box = _all[t].Box;
                if (trackTaken[t]) continue;
                if (!box.Contains(found.CenterX, found.CenterY) && !found.Contains(box.CenterX, box.CenterY)) continue;
                trackTaken[t] = true;
                detectionTaken[d] = true;
                Assign(_all[t], found, time, snap: true);
                break;
            }
        }

        _all.RemoveAll(track => time - track.LastSeen > (track.Id > 0 ? _lostAfterSeconds : TentativeSeconds));

        // Nowe twarze od największych, dopóki jest miejsce — tylko z pewnych i dość dużych wykryć,
        // które nie nachodzą na żadną śledzoną twarz.
        var fresh = new List<FaceBox>();
        for (int d = 0; d < detections.Count; d++)
        {
            FaceBox found = detections[d];
            if (detectionTaken[d] || found.Width <= 0 || found.Height <= 0) continue;
            if (found.Score < _newTrackScore || found.Width < _minNewWidth) continue;
            if (_all.Any(track => track.Box.Contains(found.CenterX, found.CenterY))) continue;
            fresh.Add(found);
        }
        fresh.Sort((a, b) => (b.Width * b.Height).CompareTo(a.Width * a.Height));
        foreach (FaceBox box in fresh)
        {
            if (_all.Count >= _maxFaces) break;
            var track = new FaceTrack(box, time);
            if (_confirmHits <= 1) track.Id = _nextId++;
            _all.Add(track);
        }

        _confirmed = _all.Where(track => track.Id > 0).OrderBy(track => track.Id).ToList();
        return _confirmed;
    }

    private void Assign(FaceTrack track, FaceBox to, double time, bool snap)
    {
        FaceBox from = track.Box;
        double step = snap || time - track.LastSeen > SnapAfterUnseenSeconds ? 1 : _smoothing;
        track.Box = new FaceBox(
            from.X + step * (to.X - from.X),
            from.Y + step * (to.Y - from.Y),
            from.Width + step * (to.Width - from.Width),
            from.Height + step * (to.Height - from.Height),
            to.Score);
        track.LastSeen = time;
        track.Hits++;
        // Numer dopiero po potwierdzeniu: przypadkowe pojedyncze wykrycia nie zużywają numerów.
        if (track.Id == 0 && track.Hits >= _confirmHits) track.Id = _nextId++;
    }

    public void Reset()
    {
        _all.Clear();
        _confirmed = [];
    }
}

/// <summary>Czy kolor mierzonego obszaru w ogóle się zmienia.</summary>
public enum ImageMotion
{
    /// <summary>Za mało danych, żeby to ocenić.</summary>
    Unknown,

    /// <summary>Kolor stoi w miejscu: zdjęcie albo zatrzymany film — pulsu w nim nie ma.</summary>
    Still,

    /// <summary>Kolor zmienia się z klatki na klatkę, jak w żywym obrazie.</summary>
    Live,
}

/// <summary>
/// Odróżnia żywy obraz twarzy od nieruchomego (zdjęcie na stronie, awatar, zatrzymany film).
/// Na ekranie nieruchomy obraz daje co do bitu ten sam kolor w każdej klatce, a żywy — nigdy,
/// bo szum kamery i kompresja zmieniają średnią choćby o ułamek poziomu jasności.
/// </summary>
public sealed class StillImageGuard
{
    private const double WindowSeconds = 2.0;
    private const double MinSpanSeconds = 1.5;

    /// <summary>Największa zmiana średniego koloru (w poziomach 0–255) uznawana jeszcze za bezruch.</summary>
    private const double StillRange = 0.01;

    private readonly Queue<(double Time, double R, double G, double B)> _samples = new();

    /// <summary>Dopisuje średni kolor z klatki i ocenia ostatnie 2 s.</summary>
    public ImageMotion Add(double time, double r, double g, double b)
    {
        _samples.Enqueue((time, r, g, b));
        while (_samples.Count > 1 && _samples.Peek().Time < time - WindowSeconds) _samples.Dequeue();
        if (time - _samples.Peek().Time < MinSpanSeconds) return ImageMotion.Unknown;

        double minR = double.MaxValue, maxR = double.MinValue;
        double minG = double.MaxValue, maxG = double.MinValue;
        double minB = double.MaxValue, maxB = double.MinValue;
        foreach (var s in _samples)
        {
            minR = Math.Min(minR, s.R); maxR = Math.Max(maxR, s.R);
            minG = Math.Min(minG, s.G); maxG = Math.Max(maxG, s.G);
            minB = Math.Min(minB, s.B); maxB = Math.Max(maxB, s.B);
        }
        bool still = maxR - minR <= StillRange && maxG - minG <= StillRange && maxB - minB <= StillRange;
        return still ? ImageMotion.Still : ImageMotion.Live;
    }

    public void Reset() => _samples.Clear();
}
