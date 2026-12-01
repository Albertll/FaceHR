using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using FaceHR.Core;
using OpenCvSharp;

namespace FaceHR.App.Vision;

/// <summary>
/// Przechwytuje obraz ekranu w osobnym wątku, ok. 30 razy na sekundę, i mierzy tętno
/// każdej twarzy, którą na nim widać.
/// </summary>
public sealed class ScreenWorker : IDisposable
{
    private const double FramePeriod = 1.0 / 30;

    private readonly string _faceModelPath;
    private Thread? _thread;
    private CancellationTokenSource? _cancellation;
    private volatile string? _recordingPath;
    private volatile string? _lastSummary;
    private volatile string? _method;

    public ScreenWorker(string faceModelPath)
    {
        _faceModelPath = faceModelPath;
    }

    /// <summary>Wywoływane w wątku przechwytywania po każdej klatce.</summary>
    public event Action<MultiFaceStatus>? FrameProcessed;

    /// <summary>Wywoływane w wątku przechwytywania po zakończeniu pracy; argument to opis błędu albo null.</summary>
    public event Action<string?>? Stopped;

    public bool IsRunning => _thread is { IsAlive: true };

    /// <summary>Plik próbek bieżącego lub ostatniego pomiaru; null, gdy zapis był wyłączony.</summary>
    public string? RecordingPath => _recordingPath;

    /// <summary>Podsumowanie ostatniego zakończonego pomiaru; null, zanim jakikolwiek się skończył.</summary>
    public string? LastSummary => _lastSummary;

    /// <summary>Metoda przechwytywania używana w bieżącym pomiarze.</summary>
    public string? Method => _method;

    /// <param name="screen">Monitor, z którego brany jest obraz.</param>
    /// <param name="logDirectory">Folder na zapis pomiaru albo null, żeby nie zapisywać.</param>
    public void Start(ScreenInfo screen, string? logDirectory)
    {
        if (IsRunning) return;

        _recordingPath = null;
        _lastSummary = null;
        _method = null;
        _cancellation?.Dispose();
        _cancellation = new CancellationTokenSource();
        CancellationToken token = _cancellation.Token;
        _thread = new Thread(() => Run(screen, logDirectory, token))
        {
            IsBackground = true,
            Name = "FaceHR screen",
        };
        _thread.Start();
    }

    public void Stop() => _cancellation?.Cancel();

    private void Run(ScreenInfo screen, string? logDirectory, CancellationToken token)
    {
        string? error = null;
        // Zegar systemowy z dokładnością 1 ms, żeby krótkie uśpienia między klatkami trwały tyle, ile mają.
        timeBeginPeriod(1);
        // Wykrywanie twarzy rozłożone na wszystkie rdzenie trwa tyle samo co na jednym (ok. 50 ms),
        // a zużywa kilka razy więcej procesora — na czas pomiaru z ekranu OpenCV dostaje jeden wątek.
        int openCvThreads = Cv2.GetNumThreads();
        Cv2.SetNumThreads(1);
        try
        {
            using var pipeline = new MultiFacePipeline(_faceModelPath);
            using IScreenGrabber grabber = ScreenGrabber.Open(screen);
            _method = grabber.Method;

            FaceSetRecorder? recorder = null;
            if (logDirectory is not null)
            {
                try
                {
                    recorder = new FaceSetRecorder(logDirectory, DateTime.Now);
                    _recordingPath = recorder.SamplesPath;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    error = "Nie można utworzyć pliku zapisu pomiaru: " + ex.Message;
                    return;
                }
            }

            using (recorder)
            {
                using var frame = new Mat();
                var clock = Stopwatch.StartNew();
                double next = 0, lastFlush = 0, lastImage = 0;
                while (!token.IsCancellationRequested)
                {
                    double now = clock.Elapsed.TotalSeconds;
                    if (now < next)
                    {
                        Thread.Sleep(Math.Max(1, (int)((next - now) * 1000)));
                        continue;
                    }
                    // Po zacięciu nie nadrabiamy zaległych klatek, tylko wracamy do równego rytmu.
                    next = Math.Max(next + FramePeriod, now - FramePeriod);

                    if (!grabber.Grab(frame) || frame.Empty())
                    {
                        if (now - lastImage > 5)
                        {
                            error = "Nie udało się przechwycić obrazu ekranu.";
                            return;
                        }
                        continue;
                    }
                    lastImage = now;

                    MultiFaceStatus status = pipeline.Process(frame, now);
                    if (recorder is not null)
                    {
                        Record(recorder, status);
                        if (now - lastFlush >= 0.5)
                        {
                            lastFlush = now;
                            recorder.Flush();
                        }
                    }
                    FrameProcessed?.Invoke(status);
                }

                if (pipeline.DurationSeconds >= 1)
                {
                    string summary = pipeline.Describe();
                    _lastSummary = summary;
                    try
                    {
                        recorder?.WriteSummary(summary);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Brak pliku podsumowania nie może zepsuć zakończenia pomiaru.
                    }
                }
            }
        }
        catch (Exception ex)
        {
            error = "Błąd podczas przechwytywania ekranu: " + ex.Message;
        }
        finally
        {
            Cv2.SetNumThreads(openCvThreads);
            timeEndPeriod(1);
            Stopped?.Invoke(error);
        }
    }

    private static void Record(FaceSetRecorder recorder, MultiFaceStatus status)
    {
        foreach (FaceReading face in status.Faces)
        {
            // Nieruchome obrazy (zdjęcia, awatary) pulsu nie niosą, więc nie zaśmiecają zapisu.
            if (face.Motion == ImageMotion.Still) continue;
            if (face.Sample is { } color)
            {
                Rect r = face.Region;
                recorder.WriteSample(status.Time, face.Id, color, face.SkinFraction, (r.X, r.Y, r.Width, r.Height));
            }
            if (face.EstimateUpdated)
            {
                recorder.WriteEstimate(
                    status.Time, face.Id, face.State.ToString(), face.Pulse, face.EstimateAccepted, face.Bpm,
                    status.Fps, face.Ridge);
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _thread?.Join(3000);
        _cancellation?.Dispose();
        _cancellation = null;
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint milliseconds);
}
