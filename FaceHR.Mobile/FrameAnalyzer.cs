using Android.Gms.Tasks;
using Android.Runtime;
using Android.Util;
using AndroidX.Camera.Core;
using FaceHR.Core;
using Xamarin.Google.MLKit.Vision.Common;
using Xamarin.Google.MLKit.Vision.Face;

namespace FaceHR.Mobile;

/// <summary>Co analizuje kamera.</summary>
internal enum AnalysisMode
{
    /// <summary>Twarz widziana z odległości (przednia albo tylna kamera).</summary>
    Face,

    /// <summary>Palec przyłożony do obiektywu tylnej kamery, z latarką lub bez.</summary>
    Finger,
}

/// <param name="Status">Stan pomiaru po tej klatce.</param>
/// <param name="SkinFraction">Udział skóry w mierzonym obszarze.</param>
/// <param name="RecordingFile">Nazwa pliku bieżącego zapisu albo null.</param>
/// <param name="FrameColor">Średni kolor środka kadru w trybie „Palec” (także gdy palca nie ma).</param>
/// <param name="Hint">Podpowiedź, co poprawić w pomiarze z twarzy.</param>
internal sealed record FrameReport(
    SessionStatus Status,
    double SkinFraction,
    string? RecordingFile,
    (double R, double G, double B)? FrameColor = null,
    MeasurementHint Hint = MeasurementHint.None);

/// <summary>
/// Odbiera klatki z kamery (YUV 4:2:0), mierzy średni kolor skóry i przekazuje go do wspólnej
/// logiki pomiaru. Kolor jest mierzony na każdej klatce w wątku analizy obrazu. Wyszukiwanie
/// twarzy trwa mniej więcej tyle, co odstęp między klatkami, więc działa w osobnym wątku na
/// kopii obrazu i nie wstrzymuje pomiaru: gdy skończy jedną klatkę, bierze najnowszą dostępną.
/// </summary>
internal sealed class FrameAnalyzer : Java.Lang.Object, ImageAnalysis.IAnalyzer
{
    private const string Tag = "FaceHR";
    private const int MaxMissedDetections = 6;
    private const double Smoothing = 0.35;

    /// <summary>
    /// Najkrótszy odstęp między wyszukiwaniami twarzy (15 razy na sekundę). Każde wyszukiwanie
    /// kopiuje całą klatkę do Javy; bez ograniczenia odśmiecanie pamięci zatrzymywało pomiar
    /// na ok. 0,3 s co kilka sekund.
    /// </summary>
    private const double MinDetectionIntervalSeconds = 1.0 / 15;

    private readonly IFaceDetector _detector;
    private readonly string _logDirectory;
    private readonly Action<FrameReport> _onReport;

    // --- stan wątku analizy obrazu
    private MeasurementSession _session = new();
    private readonly SkinTone _skinTone = new();
    private byte[] _y = [], _u = [], _v = [];
    private long _firstTimestamp = -1;
    private double _lastTime = double.NegativeInfinity;
    private MeasurementState? _lastState;
    private SessionRecorder? _recorder;
    private volatile bool _recording = true;
    private volatile bool _resetRequested;
    private volatile AnalysisMode _requestedMode = AnalysisMode.Face;
    private AnalysisMode _mode = AnalysisMode.Face;

    // --- wyszukiwanie twarzy (osobny wątek)
    private byte[] _nv21 = [];          // kopia klatki; zapisywana tylko wtedy, gdy wyszukiwanie nie trwa
    private int _detecting;             // 0 = wolne, 1 = trwa wyszukiwanie
    private double _lastDetectionStart = double.NegativeInfinity;
    private volatile bool _closed;

    // --- położenie twarzy wspólne dla obu wątków (obraz obrócony do pionu)
    private readonly object _faceLock = new();
    private double _cx, _cy, _w, _h;
    private bool _hasFace;
    private int _missed;
    private int _generation;            // rośnie przy każdym „zacznij od nowa”; stare wyniki są odrzucane

    public FrameAnalyzer(string logDirectory, Action<FrameReport> onReport)
    {
        _logDirectory = logDirectory;
        _onReport = onReport;
        FaceDetectorOptions options = new FaceDetectorOptions.Builder()
            .SetPerformanceMode(FaceDetectorOptions.PerformanceModeFast)
            .SetMinFaceSize(0.2f)
            .Build();
        _detector = FaceDetection.GetClient(options);
    }

    /// <summary>Czy pomiar ma być zapisywany do pliku; można zmieniać w trakcie.</summary>
    public bool Recording
    {
        get => _recording;
        set => _recording = value;
    }

    /// <summary>
    /// Zaczyna pomiar od nowa przy następnej klatce (np. po zmianie kamery): nowe okno analizy,
    /// nowe śledzenie twarzy i nowy plik zapisu. Można wywołać z dowolnego wątku.
    /// </summary>
    public void RequestReset(AnalysisMode mode)
    {
        _requestedMode = mode;
        _resetRequested = true;
    }

    public void Analyze(IImageProxy? image)
    {
        if (image is null) return;
        try
        {
            Process(image);
        }
        catch (Exception ex)
        {
            Log.Error(Tag, "Błąd analizy klatki: " + ex);
        }
        finally
        {
            image.Close();
        }
    }

    private void Process(IImageProxy image)
    {
        if (_resetRequested)
        {
            _resetRequested = false;
            _mode = _requestedMode;
            // Palec: sygnałem jest jasność jednego kanału, a pomiar oddechu nie ma zastosowania.
            // Śledzenie tętna było strojone i sprawdzane tylko na twarzy, więc palec zostaje przy
            // ocenie pojedynczych okien.
            _session = _mode == AnalysisMode.Finger
                ? new MeasurementSession(
                    new PulseEstimatorOptions { Source = PulseSignalSource.Contact },
                    measureRespiration: false, trackRidge: false)
                : new MeasurementSession();
            lock (_faceLock)
            {
                _hasFace = false;
                _missed = 0;
                _generation++;
            }
            _skinTone.Reset();
            _firstTimestamp = -1;
            _lastTime = double.NegativeInfinity;
            _lastDetectionStart = double.NegativeInfinity;
            _lastState = null;
            CloseRecorder();
        }

        // Obiekty opisujące klatkę powstają 30 razy na sekundę. Zwalniamy je od razu po użyciu,
        // zamiast zostawiać odśmiecaniu — inaczej jego przebiegi zatrzymują pomiar.
        long timestamp;
        int rotation;
        using (IImageInfo info = image.ImageInfo!)
        {
            timestamp = info.Timestamp;
            rotation = info.RotationDegrees;
        }
        if (_firstTimestamp < 0) _firstTimestamp = timestamp;
        double time = (timestamp - _firstTimestamp) / 1e9;
        if (time <= _lastTime) return;
        _lastTime = time;

        int width = image.Width, height = image.Height;

        IImageProxyPlaneProxy[] planes = image.GetPlanes()!;
        Copy(planes[0], ref _y);
        Copy(planes[1], ref _u);
        Copy(planes[2], ref _v);
        int yStride = planes[0].RowStride, uvStride = planes[1].RowStride, uvPixelStride = planes[1].PixelStride;
        foreach (IImageProxyPlaneProxy plane in planes) plane.Dispose();

        if (_mode == AnalysisMode.Finger)
        {
            ProcessFinger(time, width, height, yStride, uvStride, uvPixelStride);
            return;
        }

        if (time - _lastDetectionStart >= MinDetectionIntervalSeconds &&
            StartDetectionIfIdle(width, height, yStride, uvStride, uvPixelStride, rotation))
        {
            _lastDetectionStart = time;
        }

        PixelRect? region = null;
        (double R, double G, double B)? sample = null;
        (double R, double G, double B)?[]? zones = null;
        (double CenterY, double Width)? position = null;
        double skinFraction = 0;
        if (CurrentFace(out double faceCenterY, out double faceWidth) is { } face)
        {
            // Położenie twarzy (w obrazie obróconym do pionu) przydaje się pomiarowi oddechu.
            position = (faceCenterY, faceWidth);
            // Czoło i policzki wewnątrz prostokąta twarzy — te same proporcje co na komputerze.
            var skinArea = new PixelRect(
                face.Left + (int)(face.Width * 0.15),
                face.Top + (int)(face.Height * 0.05),
                face.Left + (int)(face.Width * 0.85),
                face.Top + (int)(face.Height * 0.75));
            PixelRect area = ImageGeometry.UprightToBuffer(skinArea, rotation, width, height);
            region = area;
            if (YuvSkinSampler.TrySample(
                    _y, yStride, _u, _v, uvStride, uvPixelStride,
                    width, height, area, requireSkin: false, out var color, out skinFraction, _skinTone))
            {
                sample = color;
            }

            // Osobne strefy trafiają tylko do zapisu; pokazywany wynik liczy się z całego obszaru.
            PixelRect[] parts = FaceZones.Split(face);
            zones = new (double R, double G, double B)?[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                // Maska na pomniejszonym obrazie jest na razie tylko w wersji na komputer — kolumna zostaje pusta.
                if (FaceZones.MaskScale(i) > 1) continue;
                PixelRect zone = ImageGeometry.UprightToBuffer(parts[i], rotation, width, height);
                // Obszar wychodzący poza twarz liczy się tylko z pikseli w odcieniu skóry — nigdy z tła.
                bool skinOnly = FaceZones.IsSkinOnly(i);
                if (YuvSkinSampler.TrySample(
                        _y, yStride, _u, _v, uvStride, uvPixelStride,
                        width, height, zone, requireSkin: skinOnly, out var zoneColor, out _, _skinTone, adapt: false,
                        minSkinFraction: skinOnly ? FaceZones.SkinOnlyMinFraction : YuvSkinSampler.DefaultMinSkinFraction,
                        toneRange: FaceZones.ToneRange(i), lumaBand: FaceZones.LumaBand(i)))
                {
                    zones[i] = zoneColor;
                }
            }
        }

        SessionStatus status = _session.Process(time, sample, position);
        Record(status, sample, skinFraction, region, zones);

        if (status.EstimateUpdated || status.State != _lastState)
        {
            _lastState = status.State;
            string? file = _recorder is null ? null : Path.GetFileName(_recorder.SamplesPath);

            // Podpowiedź, co poprawić; szerokość twarzy odnosimy do szerokości obrazu ustawionego pionowo.
            int uprightWidth = rotation % 180 == 0 ? width : height;
            MeasurementHint hint = sample is { } measured && position is { } placed
                ? MeasurementHints.Pick(
                    status.Fps, MeasurementHints.Brightness(measured), placed.Width / uprightWidth, motion: null)
                : MeasurementHint.None;
            _onReport(new FrameReport(status, skinFraction, file, Hint: hint));
        }
    }

    /// <summary>
    /// Tryb „Palec”: średni kolor środka kadru. Twarzy się nie szuka; pomiar trwa,
    /// dopóki obraz wygląda jak palec zakrywający obiektyw (wyraźnie czerwony).
    /// </summary>
    private void ProcessFinger(double time, int width, int height, int yStride, int uvStride, int uvPixelStride)
    {
        var center = new PixelRect(width / 4, height / 4, width * 3 / 4, height * 3 / 4);
        (double R, double G, double B)? frameColor = null;
        (double R, double G, double B)? sample = null;
        if (YuvSkinSampler.TryMean(_y, yStride, _u, _v, uvStride, uvPixelStride, width, height, center, out var color))
        {
            frameColor = color;
            if (YuvSkinSampler.LooksLikeFinger(color)) sample = color;
        }

        SessionStatus status = _session.Process(time, sample);
        Record(status, sample, sample is null ? 0 : 1, center, zones: null);

        if (status.EstimateUpdated || status.State != _lastState)
        {
            _lastState = status.State;
            string? file = _recorder is null ? null : Path.GetFileName(_recorder.SamplesPath);
            _onReport(new FrameReport(status, sample is null ? 0 : 1, file, frameColor));
        }
    }

    /// <summary>Ostatnie znane, wygładzone położenie twarzy albo null.</summary>
    private PixelRect? CurrentFace(out double centerY, out double width)
    {
        lock (_faceLock)
        {
            centerY = _cy;
            width = _w;
            if (!_hasFace) return null;
            return new PixelRect(
                (int)Math.Round(_cx - _w / 2),
                (int)Math.Round(_cy - _h / 2),
                (int)Math.Round(_cx + _w / 2),
                (int)Math.Round(_cy + _h / 2));
        }
    }

    /// <summary>
    /// Jeśli wyszukiwanie twarzy jest wolne, kopiuje bieżącą klatkę i uruchamia je w tle.
    /// Gdy jeszcze trwa, klatka jest pomijana przez wyszukiwanie (ale nie przez pomiar koloru).
    /// </summary>
    private bool StartDetectionIfIdle(int width, int height, int yStride, int uvStride, int uvPixelStride, int rotation)
    {
        if (_closed || Interlocked.CompareExchange(ref _detecting, 1, 0) != 0) return false;

        try
        {
            FillNv21(width, height, yStride, uvStride, uvPixelStride);
        }
        catch
        {
            Volatile.Write(ref _detecting, 0);
            throw;
        }

        int generation;
        lock (_faceLock) generation = _generation;
        byte[] buffer = _nv21;
        System.Threading.Tasks.Task.Run(() => Detect(buffer, width, height, rotation, generation));
        return true;
    }

    /// <summary>Składa kopię klatki w układzie NV21: jasność bez dopełnień, potem pary V, U.</summary>
    private void FillNv21(int width, int height, int yStride, int uvStride, int uvPixelStride)
    {
        int size = width * height * 3 / 2;
        if (_nv21.Length != size) _nv21 = new byte[size];

        if (yStride == width)
        {
            Buffer.BlockCopy(_y, 0, _nv21, 0, width * height);
        }
        else
        {
            for (int row = 0; row < height; row++)
                Buffer.BlockCopy(_y, row * yStride, _nv21, row * width, width);
        }

        int index = width * height;
        for (int row = 0; row < height / 2; row++)
        {
            int offset = row * uvStride;
            for (int col = 0; col < width / 2; col++)
            {
                int source = offset + col * uvPixelStride;
                _nv21[index++] = _v[source];
                _nv21[index++] = _u[source];
            }
        }
    }

    /// <summary>Wyszukuje twarz na kopii klatki (wątek z puli) i aktualizuje wspólne położenie.</summary>
    private void Detect(byte[] nv21, int width, int height, int rotation, int generation)
    {
        try
        {
            if (_closed) return;

            // Największa twarz; obiekty Javy zwalniane od razu (patrz uwaga w Process).
            bool found = false;
            double w = 0, h = 0, cx = 0, cy = 0;
            using (InputImage input = InputImage.FromByteArray(nv21, width, height, rotation, InputImage.ImageFormatNv21))
            using (Android.Gms.Tasks.Task task = _detector.Process(input))
            using (Java.Lang.Object? result = TasksClass.Await(task))
            {
                if (result is not null)
                {
                    using Java.Util.IList faces = result.JavaCast<Java.Util.IList>()!;
                    long bestArea = 0;
                    int count = faces.Size();
                    for (int i = 0; i < count; i++)
                    {
                        using Java.Lang.Object item = faces.Get(i)!;
                        using Face face = item.JavaCast<Face>()!;
                        using Android.Graphics.Rect box = face.BoundingBox;
                        long faceArea = (long)box.Width() * box.Height();
                        if (faceArea > bestArea)
                        {
                            bestArea = faceArea;
                            found = true;
                            (w, h, cx, cy) = (box.Width(), box.Height(), box.ExactCenterX(), box.ExactCenterY());
                        }
                    }
                }
            }

            lock (_faceLock)
            {
                // Wynik sprzed „zacznij od nowa” (np. z poprzedniej kamery) nie może nadpisać nowego stanu.
                if (generation != _generation) return;

                if (!found)
                {
                    if (++_missed > MaxMissedDetections) _hasFace = false;
                    return;
                }

                _missed = 0;
                bool jumped = _hasFace && (Math.Abs(cx - _cx) > 0.4 * _w || Math.Abs(cy - _cy) > 0.4 * _h);
                if (!_hasFace || jumped)
                {
                    (_cx, _cy, _w, _h) = (cx, cy, w, h);
                    _hasFace = true;
                }
                else
                {
                    _cx += Smoothing * (cx - _cx);
                    _cy += Smoothing * (cy - _cy);
                    _w += Smoothing * (w - _w);
                    _h += Smoothing * (h - _h);
                }
            }
        }
        catch (Exception ex)
        {
            if (!_closed) Log.Error(Tag, "Błąd wyszukiwania twarzy: " + ex);
        }
        finally
        {
            Volatile.Write(ref _detecting, 0);
        }
    }

    private void Record(
        SessionStatus status,
        (double R, double G, double B)? sample,
        double skinFraction,
        PixelRect? region,
        (double R, double G, double B)?[]? zones)
    {
        if (!_recording)
        {
            CloseRecorder();
            return;
        }

        try
        {
            _recorder ??= new SessionRecorder(_logDirectory, DateTime.Now);
            _recorder.WriteSample(
                status.Time,
                sample,
                skinFraction,
                region is { } r ? (r.Left, r.Top, r.Width, r.Height) : null,
                zones);
            if (status.EstimateUpdated)
            {
                _recorder.WriteEstimate(
                    status.Time, status.State.ToString(), status.Pulse, status.EstimateAccepted, status.Bpm, status.Fps,
                    status.BreathsPerMinute, status.Respiration, status.Ridge);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(Tag, "Zapis pomiaru nie powiódł się: " + ex.Message);
            CloseRecorder();
            _recording = false;
        }
    }

    private void CloseRecorder()
    {
        _recorder?.Dispose();
        _recorder = null;
    }

    /// <summary>Zamyka zapis i wykrywanie twarzy; wywoływać w wątku analizy.</summary>
    public void Shutdown()
    {
        CloseRecorder();
        _closed = true;

        // Trwające wyszukiwanie musi się skończyć, zanim wykrywacz zostanie zamknięty.
        SpinWait.SpinUntil(() => Volatile.Read(ref _detecting) == 0, TimeSpan.FromMilliseconds(500));
        _detector.Close();
    }

    private static void Copy(IImageProxyPlaneProxy plane, ref byte[] target)
    {
        using Java.Nio.ByteBuffer buffer = plane.Buffer!;
        buffer.Rewind();
        int length = buffer.Remaining();
        if (target.Length < length) target = new byte[length];
        buffer.Get(target, 0, length);
    }
}
