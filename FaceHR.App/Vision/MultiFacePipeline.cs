using System.IO;
using FaceHR.Core;
using OpenCvSharp;

namespace FaceHR.App.Vision;

/// <summary>Wykrywa wszystkie twarze w obrazie modelem YuNet.</summary>
public sealed class MultiFaceDetector : IDisposable
{
    /// <summary>
    /// Obraz szerszy niż tyle jest przed wykrywaniem pomniejszany: na ekranie Full HD twarz
    /// o szerokości 60 pikseli ma wtedy jeszcze 20, co modelowi wystarcza, a wykrywanie
    /// kosztuje ok. 50 ms pracy jednego rdzenia zamiast ponad 100.
    /// </summary>
    public const int DefaultMaxDetectionWidth = 640;

    /// <summary>Najniższa pewność wykrycia, które detektor w ogóle zwraca.</summary>
    public const float MinScore = 0.5f;

    /// <summary>
    /// Pewność, od której wykrycie może założyć nową twarz — wyższa niż dla kamery (0,7),
    /// bo na ekranie jest dużo rzeczy, które twarzą nie są.
    /// </summary>
    public const double NewFaceScore = 0.8;

    private readonly string _modelPath;
    private readonly int _maxDetectionWidth;
    private readonly Mat _small = new();
    private readonly Mat _faces = new();
    private FaceDetectorYN? _detector;
    private Size _inputSize;

    public MultiFaceDetector(string modelPath, int maxDetectionWidth = DefaultMaxDetectionWidth)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("Brak pliku modelu wykrywania twarzy.", modelPath);
        _modelPath = modelPath;
        _maxDetectionWidth = maxDetectionWidth;
    }

    /// <summary>Zwraca prostokąty twarzy we współrzędnych podanego obrazu BGR.</summary>
    public IReadOnlyList<FaceBox> Detect(Mat frame)
    {
        double scale = Math.Min(1.0, (double)_maxDetectionWidth / frame.Width);
        var size = new Size(
            Math.Max(1, (int)Math.Round(frame.Width * scale)), Math.Max(1, (int)Math.Round(frame.Height * scale)));
        if (_detector is null || size != _inputSize)
        {
            _detector?.Dispose();
            // Niski próg: słabe wykrycia służą tylko do podtrzymania twarzy już śledzonych. O tym,
            // czy wykrycie może założyć nową twarz, decyduje jego pewność (FaceTrackSet).
            _detector = FaceDetectorYN.Create(_modelPath, "", size, MinScore, 0.3f, 50);
            _inputSize = size;
        }

        Mat input = frame;
        if (scale < 1)
        {
            Cv2.Resize(frame, _small, size, 0, 0, InterpolationFlags.Area);
            input = _small;
        }
        _detector.Detect(input, _faces);

        // Wiersz wyniku: x, y, szerokość, wysokość, 5 punktów twarzy, pewność.
        int rows = _faces.Rows;
        var boxes = new List<FaceBox>(rows);
        for (int i = 0; i < rows; i++)
        {
            boxes.Add(new FaceBox(
                _faces.At<float>(i, 0) / scale, _faces.At<float>(i, 1) / scale,
                _faces.At<float>(i, 2) / scale, _faces.At<float>(i, 3) / scale,
                _faces.At<float>(i, 14)));
        }
        return boxes;
    }

    public void Dispose()
    {
        _detector?.Dispose();
        _small.Dispose();
        _faces.Dispose();
    }
}

/// <summary>Stan pomiaru jednej twarzy w jednej klatce.</summary>
/// <param name="Id">Numer twarzy, stały dopóki jest śledzona.</param>
/// <param name="Box">Prostokąt twarzy we współrzędnych obrazu.</param>
/// <param name="Motion">Czy obraz twarzy jest żywy, czy nieruchomy (zdjęcie, zatrzymany film).</param>
/// <param name="State">Stan pomiaru tętna.</param>
/// <param name="Bpm">Pokazywane tętno albo null.</param>
/// <param name="SecondsToFirstReading">Ile sekund danych brakuje do pierwszego odczytu.</param>
/// <param name="Pulse">Ostatnia surowa estymacja.</param>
/// <param name="Ridge">Ostatni odczyt ze śledzenia tętna.</param>
/// <param name="Sample">Średni kolor skóry z tej klatki albo null.</param>
/// <param name="Region">Obszar, z którego liczono kolor.</param>
/// <param name="SkinFraction">Udział skóry w mierzonym obszarze.</param>
/// <param name="EstimateUpdated">Czy przy tej klatce wykonano nową próbę estymacji.</param>
/// <param name="EstimateAccepted">Czy ostatnia estymacja została przyjęta do pokazywanego wyniku.</param>
public sealed record FaceReading(
    int Id,
    Rect Box,
    ImageMotion Motion,
    MeasurementState State,
    double? Bpm,
    double SecondsToFirstReading,
    PulseResult? Pulse,
    RidgeReading? Ridge,
    (double R, double G, double B)? Sample,
    Rect Region,
    double SkinFraction,
    bool EstimateUpdated,
    bool EstimateAccepted)
{
    /// <summary>Czy przy tej twarzy jest co pokazać poza samą ramką.</summary>
    public bool IsMeasured => Motion == ImageMotion.Live && State != MeasurementState.NoFace;

    /// <summary>Ile sekund temu twarz była ostatnio wykryta; w tym czasie pomiar trwa z ostatniego położenia.</summary>
    public double SecondsUnseen { get; init; }

    /// <summary>Czy ramka tej twarzy powinna być widoczna: nie, gdy twarzy od dłuższej chwili nie wykryto.</summary>
    public bool IsVisible => SecondsUnseen <= MultiFacePipeline.HideAfterSeconds;

    /// <summary>
    /// Wartość do pokazania przy twarzy: pewne tętno, a przy słabym sygnale — wartość, którą w tej
    /// chwili wskazuje śledzenie, choć nie spełnia warunku wiarygodności. Tę drugą trzeba pokazywać
    /// jako niepewną (inny kolor, znak zapytania); do zapisu trafia tylko <see cref="Bpm"/>.
    /// </summary>
    public double? DisplayBpm =>
        !IsMeasured ? null : Bpm ?? (State == MeasurementState.WeakSignal ? Ridge?.Bpm : null);

    /// <summary>Na ile można ufać wartości z <see cref="DisplayBpm"/>; od tego zależy jej kolor.</summary>
    public ReadingTrust Trust
    {
        get
        {
            if (DisplayBpm is null) return ReadingTrust.None;
            if (State == MeasurementState.Measuring) return ReadingTrust.Confident;
            // Podtrzymana ostatnia pewna wartość albo ścieżka tak wyraźna, że przy kamerze by wystarczyła.
            bool held = Bpm is not null;
            return held || Ridge is { Strength: >= MultiFacePipeline.UncertainStrength }
                ? ReadingTrust.Uncertain
                : ReadingTrust.VeryWeak;
        }
    }
}

/// <summary>Poziom zaufania do wartości pokazywanej przy twarzy.</summary>
public enum ReadingTrust
{
    /// <summary>Nie ma czego pokazać.</summary>
    None,

    /// <summary>Ścieżka tętna jest ledwo widoczna: wartość jest najpewniej przypadkowa (czerwona).</summary>
    VeryWeak,

    /// <summary>Ścieżka jest widoczna, ale nie spełnia warunku dla obrazu z ekranu (pomarańczowa).</summary>
    Uncertain,

    /// <summary>Odczyt spełnia warunek wiarygodności (zielony).</summary>
    Confident,
}

/// <summary>Wynik przetworzenia jednej klatki z wieloma twarzami.</summary>
/// <param name="Time">Znacznik czasu klatki w sekundach.</param>
/// <param name="Fps">Zmierzona liczba klatek na sekundę.</param>
/// <param name="Width">Szerokość obrazu w pikselach.</param>
/// <param name="Height">Wysokość obrazu w pikselach.</param>
/// <param name="Faces">Twarze śledzone w tej klatce, w kolejności numerów.</param>
public sealed record MultiFaceStatus(double Time, double Fps, int Width, int Height, IReadOnlyList<FaceReading> Faces);

/// <summary>
/// Tor pomiaru dla wielu twarzy naraz: wykrycie twarzy → przypisanie do śledzonych osób →
/// osobny pomiar tętna dla każdej, tym samym algorytmem co przy kamerze. Niczego nie rysuje
/// na klatce. Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class MultiFacePipeline : IDisposable
{
    /// <summary>Jak często szukać twarzy; między wykryciami ramki stoją w miejscu.</summary>
    public const double DetectionInterval = 0.25;

    /// <summary>Najmniejsza szerokość twarzy (w pikselach), przy której pomiar ma jeszcze z czego liczyć średnią.</summary>
    public const int MinFaceWidth = 48;

    /// <summary>
    /// Jak długo twarz bez wykrycia jest podtrzymywana w ostatnim położeniu (pomiar trwa dalej),
    /// zanim przestanie być śledzona. W nagraniach okna rozmowy większość „nowych” twarzy pojawiała
    /// się w miejscu, w którym do 2,5 s wcześniej zniknęła inna — to była ta sama osoba.
    /// </summary>
    public const double LostAfterSeconds = 4.0;

    /// <summary>Po jakim czasie bez wykrycia ramka twarzy znika z ekranu (pomiar jeszcze trwa).</summary>
    public const double HideAfterSeconds = 1.0;

    /// <summary>Ile twarzy mierzyć jednocześnie; gdy na ekranie jest ich więcej, wybierane są największe.</summary>
    public const int MaxFaces = 10;

    private readonly Func<Mat, IReadOnlyList<FaceBox>> _detect;
    private readonly IDisposable? _owned;

    // Wykrywanie twarzy na całym ekranie trwa kilka klatek, więc biegnie w tle na kopii obrazu;
    // pomiar koloru w tym czasie idzie dalej, z ramek z poprzedniego wykrycia.
    private readonly bool _detectInBackground;
    private readonly Mat _detectionFrame = new();
    private Task<IReadOnlyList<FaceBox>>? _pendingDetection;
    private readonly SkinSampler _sampler = new();
    private readonly FaceTrackSet _tracks = new(
        MaxFaces, lostAfterSeconds: LostAfterSeconds, newTrackScore: MultiFaceDetector.NewFaceScore,
        minNewWidth: MinFaceWidth);
    private readonly Dictionary<int, FaceState> _states = [];
    private readonly HashSet<int> _measuredIds = [];
    private double _lastDetection = double.NegativeInfinity;
    private double _firstTime = double.NaN, _lastTime = double.NaN;
    private double _fps;

    /// <summary>
    /// Próg siły ścieżki tętna dla obrazu z ekranu — prawie dwa razy wyższy niż przy kamerze (5,5).
    /// W nagraniu okna rozmowy z kilkunastoma twarzami zwykły próg przepuszczał odczyty, które
    /// skakały o kilkanaście uderzeń (szum po kompresji wideo); od 10 wzwyż zostały tylko twarze
    /// z wyraźnym sygnałem (średni SNR powyżej 2,5 dB), a ich odczyty były spójne.
    /// </summary>
    public const double ConfidentStrength = 10;

    /// <summary>
    /// Siła ścieżki, od której wartość przy słabym sygnale jest „niepewna”, a nie „bardzo słaba”:
    /// próg, który przy kamerze wystarcza do pewnego odczytu.
    /// </summary>
    public const double UncertainStrength = 5.5;

    private static readonly PulseRidgeOptions RidgeOptions = new() { ConfidentStrength = ConfidentStrength };

    private sealed class FaceState
    {
        public readonly SkinTone Tone = new();
        // Wynik tylko ze śledzenia: ocena pojedynczych okien na skompresowanym obrazie myli się zbyt często.
        public readonly MeasurementSession Session = new(
            measureRespiration: false, ridgeOptions: RidgeOptions, ridgeOnly: true);
        public readonly StillImageGuard Guard = new();
    }

    /// <param name="faceModelPath">Ścieżka do modelu YuNet.</param>
    public MultiFacePipeline(string faceModelPath)
    {
        var detector = new MultiFaceDetector(faceModelPath);
        _detect = detector.Detect;
        _owned = detector;
        _detectInBackground = true;
    }

    /// <summary>
    /// Wersja z własnym wykrywaniem twarzy, wołanym w tym samym wątku — do testów na sztucznych klatkach.
    /// </summary>
    public MultiFacePipeline(Func<Mat, IReadOnlyList<FaceBox>> detect)
    {
        _detect = detect;
    }

    /// <summary>Przetwarza klatkę BGR.</summary>
    /// <param name="time">Rosnący znacznik czasu klatki w sekundach.</param>
    public MultiFaceStatus Process(Mat frame, double time)
    {
        UpdateFps(time);

        if (_detectInBackground)
        {
            if (_pendingDetection is { IsCompleted: true } done)
            {
                _pendingDetection = null;
                // Błąd wykrywania (np. uszkodzony model) ma zatrzymać pomiar, a nie zostać przemilczany.
                ApplyDetections(time, done.GetAwaiter().GetResult());
            }
            if (_pendingDetection is null && time - _lastDetection >= DetectionInterval)
            {
                _lastDetection = time;
                frame.CopyTo(_detectionFrame);
                _pendingDetection = Task.Run(() => _detect(_detectionFrame));
            }
        }
        else if (time - _lastDetection >= DetectionInterval)
        {
            _lastDetection = time;
            ApplyDetections(time, _detect(frame));
        }

        var bounds = new Rect(0, 0, frame.Width, frame.Height);
        var faces = new List<FaceReading>(_tracks.Tracks.Count);
        foreach (FaceTrack track in _tracks.Tracks)
        {
            if (!_states.TryGetValue(track.Id, out FaceState? state)) _states[track.Id] = state = new FaceState();

            var box = new Rect(
                (int)Math.Round(track.Box.X), (int)Math.Round(track.Box.Y),
                (int)Math.Round(track.Box.Width), (int)Math.Round(track.Box.Height)) & bounds;
            Rect region = PulsePipeline.SkinRegion(box) & bounds;

            (double R, double G, double B)? sample = null;
            double skinFraction = 0;
            if (_sampler.TrySample(frame, region, requireSkin: false, out Scalar mean, out skinFraction, state.Tone))
                sample = (mean.Val2, mean.Val1, mean.Val0);
            else
                state.Tone.Reset();

            ImageMotion motion = ImageMotion.Unknown;
            if (sample is { } color) motion = state.Guard.Add(time, color.R, color.G, color.B);
            else state.Guard.Reset();

            // Nieruchomy obraz nie niesie pulsu: bez próbek pomiar tej twarzy sam się wyzeruje,
            // a po wznowieniu filmu zacznie od nowa.
            SessionStatus status = state.Session.Process(time, motion == ImageMotion.Still ? null : sample);
            if (motion == ImageMotion.Live && status.State == MeasurementState.Measuring) _measuredIds.Add(track.Id);

            faces.Add(new FaceReading(
                track.Id, box, motion, status.State, status.Bpm, status.SecondsToFirstReading, status.Pulse,
                status.Ridge, sample, region, skinFraction, status.EstimateUpdated, status.EstimateAccepted)
            {
                SecondsUnseen = Math.Max(0, time - track.LastSeen),
            });
        }

        return new MultiFaceStatus(time, _fps, frame.Width, frame.Height, faces);
    }

    private void ApplyDetections(double time, IReadOnlyList<FaceBox> detections)
    {
        // Do podtrzymania śledzonej twarzy wystarcza wykrycie nieco mniejsze niż próg dla nowych:
        // twarz o szerokości tuż przy progu nie może co chwilę znikać i wracać.
        var found = new List<FaceBox>();
        foreach (FaceBox box in detections)
        {
            if (box.Width >= 0.75 * MinFaceWidth) found.Add(box);
        }
        _tracks.Update(time, found);

        // Pomiar twarzy, która zniknęła, przepada razem z nią.
        foreach (int id in _states.Keys.Where(id => _tracks.Tracks.All(t => t.Id != id)).ToArray())
            _states.Remove(id);
    }

    /// <summary>Jedno zdanie podsumowania dotychczasowego pomiaru.</summary>
    public string Describe()
    {
        int total = double.IsNaN(_firstTime) ? 0 : (int)Math.Round(_lastTime - _firstTime);
        string length = total >= 60 ? $"{total / 60} min {total % 60} s" : $"{total} s";
        return _tracks.TotalSeen == 0
            ? $"Pomiar z ekranu {length}: nie wykryto żadnej twarzy."
            : $"Pomiar z ekranu {length}. Wykryte twarze: {_tracks.TotalSeen}, z pewnym odczytem tętna: {_measuredIds.Count}.";
    }

    /// <summary>Czas od pierwszej do ostatniej klatki.</summary>
    public double DurationSeconds => double.IsNaN(_firstTime) ? 0 : _lastTime - _firstTime;

    private void UpdateFps(double time)
    {
        if (double.IsNaN(_firstTime)) _firstTime = time;
        if (!double.IsNaN(_lastTime) && time > _lastTime)
        {
            double instant = 1 / (time - _lastTime);
            _fps = _fps <= 0 ? instant : _fps + 0.1 * (instant - _fps);
        }
        _lastTime = time;
    }

    public void Dispose()
    {
        // Wykrywanie w tle korzysta z modelu i z kopii obrazu: najpierw musi się skończyć.
        try
        {
            _pendingDetection?.Wait();
        }
        catch (AggregateException)
        {
            // Przy zamykaniu wynik wykrywania nie jest już potrzebny.
        }
        _owned?.Dispose();
        _detectionFrame.Dispose();
        _sampler.Dispose();
    }
}
