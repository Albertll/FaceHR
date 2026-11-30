using System.Diagnostics;
using System.IO;
using FaceHR.Core;
using OpenCvSharp;

namespace FaceHR.App.Vision;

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

    /// <summary>Plik próbek bieżącego lub ostatniego pomiaru; null, gdy zapis był wyłączony.</summary>
    public string? RecordingPath => _recordingPath;

    /// <param name="cameraIndex">Numer kamery w systemie.</param>
    /// <param name="logDirectory">Folder na zapis pomiaru albo null, żeby nie zapisywać.</param>
    public void Start(int cameraIndex, string? logDirectory)
    {
        if (IsRunning) return;

        _recordingPath = null;
        _cancellation?.Dispose();
        _cancellation = new CancellationTokenSource();
        CancellationToken token = _cancellation.Token;
        _thread = new Thread(() => Run(cameraIndex, logDirectory, token))
        {
            IsBackground = true,
            Name = "FaceHR capture",
        };
        _thread.Start();
    }

    public void Stop() => _cancellation?.Cancel();

    private void Run(int cameraIndex, string? logDirectory, CancellationToken token)
    {
        string? error = null;
        try
        {
            using var pipeline = new PulsePipeline(_faceModelPath);
            using VideoCapture? capture = Open(cameraIndex);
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

            using (recorder)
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

                    // Odbicie lustrzane: obraz zachowuje się jak lustro, pomiar na tym nie traci.
                    Cv2.Flip(frame, frame, FlipMode.Y);
                    FrameStatus status = pipeline.Process(frame, time);
                    if (recorder is not null) Record(recorder, status);
                    FrameProcessed?.Invoke(frame, status);
                }
            }
        }
        catch (Exception ex)
        {
            error = "Błąd podczas pracy z kamerą: " + ex.Message;
        }
        finally
        {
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
                status.BreathsPerMinute, status.Respiration);
        }
    }

    private static VideoCapture? Open(int cameraIndex)
    {
        foreach (VideoCaptureAPIs api in new[] { VideoCaptureAPIs.DSHOW, VideoCaptureAPIs.MSMF })
        {
            var capture = new VideoCapture(cameraIndex, api);
            if (capture.IsOpened())
            {
                // 640×480 przy 30 kl./s większość kamer oddaje bez kompresji, co sprzyja pomiarowi.
                capture.Set(VideoCaptureProperties.FrameWidth, 640);
                capture.Set(VideoCaptureProperties.FrameHeight, 480);
                capture.Set(VideoCaptureProperties.Fps, 30);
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
