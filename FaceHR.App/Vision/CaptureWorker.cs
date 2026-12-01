using System.Diagnostics;
using System.IO;
using FaceHR.Core;
using OpenCvSharp;

namespace FaceHR.App.Vision;

/// <summary>Tryb pracy kamery, o który prosi aplikacja.</summary>
/// <param name="Width">Szerokość obrazu w pikselach.</param>
/// <param name="Height">Wysokość obrazu w pikselach.</param>
/// <param name="Compressed">
/// Czy prosić o obraz skompresowany (MJPG). Wiele kamer oddaje wyższe rozdzielczości przy
/// 30 kl./s tylko w tej postaci; kompresja może jednak osłabiać sygnał pulsu.
/// </param>
public sealed record CameraFormat(int Width, int Height, bool Compressed)
{
    /// <summary>Tryb domyślny: większość kamer oddaje go bez kompresji przy 30 kl./s, co sprzyja pomiarowi.</summary>
    public static readonly CameraFormat Default = new(640, 480, Compressed: false);

    /// <summary>
    /// Wyższa rozdzielczość do porównań. Na kamerze testowej (wbudowana w laptopa) 1280×720
    /// bez kompresji to tylko 10 kl./s, a 30 kl./s jest dostępne wyłącznie jako MJPG.
    /// </summary>
    public static readonly CameraFormat Hd = new(1280, 720, Compressed: true);

    public string Describe() => $"{Width}×{Height} ({(Compressed ? "kompresja MJPG" : "bez kompresji")})";
}

/// <summary>Czyta klatki z kamery w osobnym wątku i przepuszcza je przez tor pomiaru.</summary>
public sealed class CaptureWorker : IDisposable
{
    private readonly string? _faceModelPath;
    private Thread? _thread;
    private CancellationTokenSource? _cancellation;
    private volatile string? _recordingPath;

    public CaptureWorker(string? faceModelPath)
    {
        _faceModelPath = faceModelPath;
    }

    /// <summary>
    /// Wywoływane w wątku kamery po każdej klatce. Klatka jest ważna tylko
    /// na czas wywołania — odbiorca musi ją skopiować, jeśli chce ją zachować.
    /// </summary>
    public event Action<Mat, FrameStatus>? FrameProcessed;

    /// <summary>Wywoływane w wątku kamery po zakończeniu pracy; argument to opis błędu albo null.</summary>
    public event Action<string?>? Stopped;

    public bool IsRunning => _thread is { IsAlive: true };

    /// <summary>Czy podświetlać w podglądzie piksele wchodzące do pomiaru; można zmieniać w trakcie.</summary>
    public bool ShowMask
    {
        get => _showMask;
        set => _showMask = value;
    }

    private volatile bool _showMask;

    /// <summary>
    /// Czy liczyć i pokazywać mapę pulsu (które pola twarzy niosą sygnał tętna); można zmieniać
    /// w trakcie. Mapa pojawia się po ok. 6 s od włączenia.
    /// </summary>
    public bool ShowPulseMap
    {
        get => _showPulseMap;
        set => _showPulseMap = value;
    }

    private volatile bool _showPulseMap;

    /// <summary>
    /// Czy zamrozić ekspozycję kamery na bieżącej wartości; można zmieniać w trakcie. Automatyka
    /// kamery poprawia jasność obrazu małymi skokami, które trafiają do mierzonego koloru skóry. Po zakończeniu pomiaru automatyka jest zawsze przywracana,
    /// żeby inne programy nie dostały kamery w trybie ręcznym.
    /// </summary>
    public bool LockExposure
    {
        get => _lockExposure;
        set => _lockExposure = value;
    }

    private volatile bool _lockExposure;

    /// <summary>
    /// Stan blokady w bieżącym pomiarze: true — ekspozycja zamrożona, false — kamera nie pozwoliła
    /// jej zamrozić, null — blokada nie jest włączona (albo jeszcze czeka na ustalenie się obrazu).
    /// </summary>
    public bool? ExposureLocked => _exposureLocked switch { 1 => true, 2 => false, _ => null };

    private volatile int _exposureLocked;

    /// <summary>Ile sekund od startu kamera ma na samodzielne dobranie ekspozycji, zanim zostanie zamrożona.</summary>
    private const double ExposureSettleSeconds = 3.0;

    /// <summary>Plik próbek bieżącego lub ostatniego pomiaru; null, gdy zapis był wyłączony.</summary>
    public string? RecordingPath => _recordingPath;

    /// <summary>Podsumowanie ostatniego zakończonego pomiaru; null, zanim jakikolwiek się skończył.</summary>
    public SessionSummary? LastSummary => _lastSummary;

    private volatile SessionSummary? _lastSummary;

    /// <param name="cameraIndex">Numer kamery w systemie.</param>
    /// <param name="logDirectory">Folder na zapis pomiaru albo null, żeby nie zapisywać.</param>
    /// <param name="format">Tryb pracy kamery; null oznacza domyślny (640×480 bez kompresji).</param>
    public void Start(int cameraIndex, string? logDirectory, CameraFormat? format = null)
    {
        if (IsRunning) return;
        format ??= CameraFormat.Default;

        _recordingPath = null;
        _lastSummary = null;
        _cancellation?.Dispose();
        _cancellation = new CancellationTokenSource();
        CancellationToken token = _cancellation.Token;
        _thread = new Thread(() => Run(cameraIndex, logDirectory, format, token))
        {
            IsBackground = true,
            Name = "FaceHR capture",
        };
        _thread.Start();
    }

    public void Stop() => _cancellation?.Cancel();

    private void Run(int cameraIndex, string? logDirectory, CameraFormat format, CancellationToken token)
    {
        string? error = null;
        // Wykrywanie twarzy rozłożone na wszystkie rdzenie trwa tyle samo co na jednym (ok. 8 ms na
        // klatkę), a zużywa dziesięć razy więcej procesora (82 ms zamiast 8 na laptopie z 16 wątkami)
        // — na czas pomiaru OpenCV dostaje jeden wątek.
        int openCvThreads = Cv2.GetNumThreads();
        Cv2.SetNumThreads(1);
        try
        {
            using var pipeline = new PulsePipeline(_faceModelPath);
            using VideoCapture? capture = Open(cameraIndex, format);
            if (capture is null)
            {
                error = $"Nie można otworzyć kamery nr {cameraIndex}. Sprawdź, czy jest podłączona, " +
                        "czy nie używa jej inny program i czy system zezwala aplikacjom na dostęp do kamery.";
                return;
            }

            // Plik powstaje dopiero po otwarciu kamery, żeby nieudany start nie zostawiał pustych zapisów.
            SessionRecorder? recorder = null;
            if (logDirectory is not null)
            {
                try
                {
                    recorder = new SessionRecorder(logDirectory, DateTime.Now);
                    _recordingPath = recorder.SamplesPath;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    error = "Nie można utworzyć pliku zapisu pomiaru: " + ex.Message;
                    return;
                }
            }

            bool manualExposure = false;
            using (recorder)
            try
            {
                using var frame = new Mat();
                var clock = Stopwatch.StartNew();
                int failures = 0;
                while (!token.IsCancellationRequested)
                {
                    if (!capture.Read(frame) || frame.Empty())
                    {
                        if (++failures > 50)
                        {
                            error = "Kamera przestała dostarczać obraz.";
                            return;
                        }
                        Thread.Sleep(20);
                        continue;
                    }

                    failures = 0;
                    double time = clock.Elapsed.TotalSeconds;

                    // Blokada ekspozycji: włączana, gdy kamera miała chwilę na dobranie jasności,
                    // i zdejmowana od razu po odznaczeniu.
                    bool wanted = _lockExposure && time >= ExposureSettleSeconds;
                    if (wanted != manualExposure)
                    {
                        if (wanted)
                        {
                            manualExposure = FreezeExposure(capture);
                            _exposureLocked = manualExposure ? 1 : 2;
                        }
                        else
                        {
                            RestoreAutoExposure(capture);
                            manualExposure = false;
                            _exposureLocked = 0;
                        }
                    }
                    else if (!_lockExposure)
                    {
                        _exposureLocked = 0;
                    }

                    // Odbicie lustrzane: obraz zachowuje się jak lustro, pomiar na tym nie traci.
                    Cv2.Flip(frame, frame, FlipMode.Y);
                    FrameStatus status = pipeline.Process(
                        frame, time, drawOverlay: true, showMask: _showMask, showPulseMap: _showPulseMap);
                    if (recorder is not null) Record(recorder, status);
                    FrameProcessed?.Invoke(frame, status);
                }

                // Pomiar zakończony przyciskiem Stop: podsumowanie dla okna i do pliku obok zapisu.
                SessionSummary summary = pipeline.Summary;
                _lastSummary = summary;
                if (recorder is not null && summary.DurationSeconds > 0)
                {
                    try
                    {
                        recorder.WriteSummary(summary);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Brak pliku podsumowania nie może zepsuć zakończenia pomiaru.
                    }
                }
            }
            finally
            {
                // Ustawienia kamery zostają w niej po zamknięciu programu: automatykę trzeba oddać.
                if (manualExposure) RestoreAutoExposure(capture);
                _exposureLocked = 0;
            }
        }
        catch (Exception ex)
        {
            error = "Błąd podczas pracy z kamerą: " + ex.Message;
        }
        finally
        {
            Cv2.SetNumThreads(openCvThreads);
            Stopped?.Invoke(error);
        }
    }

    private static void Record(SessionRecorder recorder, FrameStatus status)
    {
        recorder.WriteSample(
            status.Time,
            status.Sample,
            status.SkinFraction,
            status.Region is { } r ? (r.X, r.Y, r.Width, r.Height) : null,
            status.Zones);

        if (status.EstimateUpdated)
        {
            recorder.WriteEstimate(
                status.Time, status.State.ToString(), status.Pulse, status.EstimateAccepted, status.Bpm, status.Fps,
                status.BreathsPerMinute, status.Respiration, status.Ridge);
        }
    }

    /// <summary>
    /// Zamraża ekspozycję na bieżącej wartości. Zwraca false, gdy kamera (albo sposób dostępu
    /// do niej) nie pozwala wyłączyć automatycznej ekspozycji.
    /// Balansu bieli celowo nie ruszamy: na kamerze testowej jego wyłączenie nie zamraża bieżącej
    /// barwy, tylko przestawia kamerę na zapisane 4600 K — obraz robi się wyraźnie zimniejszy
    /// (R/G z 1,8 na 1,2), a skóra wypada poza zakres maski, która przestaje cokolwiek wybierać.
    /// </summary>
    private static bool FreezeExposure(VideoCapture capture) =>
        capture.Set(VideoCaptureProperties.AutoExposure, 0);

    private static void RestoreAutoExposure(VideoCapture capture) =>
        capture.Set(VideoCaptureProperties.AutoExposure, 1);

    private static VideoCapture? Open(int cameraIndex, CameraFormat format)
    {
        foreach (VideoCaptureAPIs api in new[] { VideoCaptureAPIs.DSHOW, VideoCaptureAPIs.MSMF })
        {
            var capture = new VideoCapture(cameraIndex, api);
            if (capture.IsOpened())
            {
                capture.Set(VideoCaptureProperties.FrameWidth, format.Width);
                capture.Set(VideoCaptureProperties.FrameHeight, format.Height);
                capture.Set(VideoCaptureProperties.Fps, 30);
                // Kolejność ma znaczenie: przez DirectShow kamera testowa przechodzi na 30 kl./s w 1280×720
                // tylko wtedy, gdy o MJPG poprosi się na końcu (sprawdzone pięcioma kolejnościami).
                // Media Foundation sama wybiera format dający żądaną liczbę klatek.
                if (format.Compressed && api == VideoCaptureAPIs.DSHOW)
                    capture.Set(VideoCaptureProperties.FourCC, VideoWriter.FourCC('M', 'J', 'P', 'G'));
                return capture;
            }
            capture.Dispose();
        }
        return null;
    }

    public void Dispose()
    {
        Stop();
        _thread?.Join(3000);
        _cancellation?.Dispose();
    }
}
