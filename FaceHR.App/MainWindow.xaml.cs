using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FaceHR.App.Vision;
using FaceHR.Core;
using OpenCvSharp.WpfExtensions;
using Mat = OpenCvSharp.Mat;

namespace FaceHR.App;

public partial class MainWindow : Window
{
    private const string IdleMessage = "Kliknij Start, aby włączyć kamerę.";
    private const double WaveSeconds = 8;

    private static readonly string FaceModelPath =
        System.IO.Path.Combine(AppContext.BaseDirectory, "Models", "face_detection_yunet_2023mar.onnx");

    private static readonly string LogDirectory = FindLogDirectory();

    private readonly CaptureWorker _worker;
    private WriteableBitmap? _bitmap;
    private PulseResult? _shownPulse;
    private int _framePending;

    public MainWindow()
    {
        InitializeComponent();

        CameraBox.ItemsSource = Enumerable.Range(0, 4).Select(i => $"Kamera {i}").ToArray();
        CameraBox.SelectedIndex = 0;
        ResetReadings();

        _worker = new CaptureWorker(System.IO.File.Exists(FaceModelPath) ? FaceModelPath : null);
        _worker.FrameProcessed += OnFrameProcessed;
        _worker.Stopped += error => Dispatcher.BeginInvoke(() => OnWorkerStopped(error));
    }

    private void OnStartClicked(object sender, RoutedEventArgs e)
    {
        if (_worker.IsRunning)
        {
            StartButton.IsEnabled = false;
            _worker.Stop();
            return;
        }

        ResetReadings();
        StatusText.Text = "Uruchamiam kamerę…";
        VideoPlaceholder.Text = "Uruchamiam kamerę…";
        StartButton.Content = "Stop";
        CameraBox.IsEnabled = false;
        RecordBox.IsEnabled = false;
        _worker.Start(CameraBox.SelectedIndex, RecordBox.IsChecked == true ? LogDirectory : null);
    }

    private void OnOpenLogsClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(LogDirectory);
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "Nie można otworzyć folderu zapisów: " + ex.Message;
        }
    }

    /// <summary>
    /// Folder „logs” obok pliku rozwiązania (przy uruchamianiu z repozytorium),
    /// a gdy go nie ma — obok pliku programu.
    /// </summary>
    private static string FindLogDirectory()
    {
        for (var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "FaceHR.sln")))
                return System.IO.Path.Combine(dir.FullName, "logs");
        }
        return System.IO.Path.Combine(AppContext.BaseDirectory, "logs");
    }

    /// <summary>Wątek kamery: kopiuje klatkę i przekazuje ją do wątku interfejsu.</summary>
    private void OnFrameProcessed(Mat frame, FrameStatus status)
    {
        // Jeśli interfejs nie nadąża, klatka jest pomijana na ekranie (pomiar jej nie traci).
        if (Interlocked.CompareExchange(ref _framePending, 1, 0) != 0) return;

        Mat copy = frame.Clone();
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (_worker.IsRunning)
                {
                    ShowFrame(copy);
                    ShowStatus(status);
                }
            }
            finally
            {
                copy.Dispose();
                Volatile.Write(ref _framePending, 0);
            }
        });
    }

    private void ShowFrame(Mat frame)
    {
        if (_bitmap is null || _bitmap.PixelWidth != frame.Width || _bitmap.PixelHeight != frame.Height)
        {
            _bitmap = frame.ToWriteableBitmap();
            VideoImage.Source = _bitmap;
        }
        else
        {
            WriteableBitmapConverter.ToWriteableBitmap(frame, _bitmap);
        }
        VideoPlaceholder.Visibility = Visibility.Collapsed;
    }

    private void ShowStatus(FrameStatus status)
    {
        BpmText.Text = status.Bpm is { } bpm
            ? Math.Round(bpm).ToString("0", CultureInfo.InvariantCulture)
            : "--";
        BpmText.Opacity = status.State == MeasurementState.Measuring ? 1 : 0.45;
        BreathText.Text = status.BreathsPerMinute is { } breaths
            ? $"Oddech: {Math.Round(breaths).ToString("0", CultureInfo.InvariantCulture)} /min (eksperymentalnie)"
            : "Oddech: --";
        QualityBar.Value = status.State == MeasurementState.NoFace ? 0 : status.Pulse?.Quality ?? 0;

        StatusText.Text = status.State switch
        {
            MeasurementState.NoFace => status.TracksFace
                ? "Nie widzę twarzy. Usiądź przodem do kamery."
                : "Ustaw twarz w ramce na środku obrazu.",
            MeasurementState.Collecting =>
                $"Zbieram dane… jeszcze ok. {Math.Ceiling(status.SecondsToFirstReading):0} s. Nie ruszaj się.",
            MeasurementState.WeakSignal =>
                "Sygnał jest za słaby. Siedź nieruchomo i zadbaj o równe, jasne światło na twarzy.",
            _ => "Pomiar stabilny.",
        };

        var details = new List<string> { $"{status.Fps:0} kl./s" };
        if (status.Pulse is { } pulse) details.Add($"okno {pulse.WindowSeconds:0} s");
        ShowDiagnostics(status);
        if (!status.TracksFace) details.Add("bez modelu twarzy");
        if (_worker.RecordingPath is not null) details.Add("zapis włączony");
        if (status.Fps is > 0 and < 20) details.Add("mało klatek — pomiar może być niedokładny");
        DetailsText.Text = string.Join(" · ", details);

        if (!ReferenceEquals(status.Pulse, _shownPulse))
        {
            _shownPulse = status.Pulse;
            DrawWaveform();
        }
    }

    /// <summary>Wypełnia panel diagnostyki; kolejność wierszy odpowiada etykietom w XAML.</summary>
    private void ShowDiagnostics(FrameStatus status)
    {
        const string none = "—";
        var culture = CultureInfo.GetCultureInfo("pl-PL");
        FrameDiagnostics? d = status.Diagnostics;
        bool measuring = status.State != MeasurementState.NoFace;
        PulseResult? pulse = measuring ? status.Pulse : null;

        string[] lines =
        [
            pulse is null ? none : string.Format(culture, "{0:+0.0;-0.0} / {1:0.0} dB", pulse.SnrDb, pulse.ThresholdDb),
            pulse is null || d?.ReadingSpread is not { } spread ? none : string.Format(culture, "±{0:0.0} /min", spread),
            pulse is null || d?.RecentRange is not { } range ? none : string.Format(culture, "{0:0} /min", range),
            pulse is null || d is null || d.ZonesMeasured == 0 ? none : $"{d.ZonesAgreeing} z {d.ZonesMeasured}",
            pulse is null || double.IsNaN(pulse.Autocorrelation) ? none : string.Format(culture, "{0:0.00}", pulse.Autocorrelation),
            measuring ? string.Format(culture, "{0:0}%", 100 * status.SkinFraction) : none,
            measuring && d?.Motion is { } motion ? string.Format(culture, "{0:0.0}%", 100 * motion) : none,
        ];
        DiagnosticsText.Text = string.Join(Environment.NewLine, lines);
    }

    private void DrawWaveform()
    {
        double width = WaveCanvas.ActualWidth, height = WaveCanvas.ActualHeight;
        if (_shownPulse is not { } pulse || width < 2 || height < 2)
        {
            WaveLine.Points = new PointCollection();
            return;
        }

        double[] wave = pulse.Waveform;
        int count = Math.Min(wave.Length, (int)(WaveSeconds * pulse.SampleRate));
        if (count < 2)
        {
            WaveLine.Points = new PointCollection();
            return;
        }

        // Przebieg jest znormalizowany (odchylenie 1), więc ±3 mieści niemal całość.
        int start = wave.Length - count;
        var points = new PointCollection(count);
        for (int i = 0; i < count; i++)
        {
            double x = i * width / (count - 1);
            double y = height / 2 - Math.Clamp(wave[start + i] / 3, -1, 1) * (height / 2 - 2);
            points.Add(new System.Windows.Point(x, y));
        }
        WaveLine.Points = points;
    }

    private void OnWaveCanvasSizeChanged(object sender, SizeChangedEventArgs e) => DrawWaveform();

    private void OnWorkerStopped(string? error)
    {
        ResetReadings();
        VideoImage.Source = null;
        _bitmap = null;
        VideoPlaceholder.Text = "Kamera wyłączona";
        VideoPlaceholder.Visibility = Visibility.Visible;
        StatusText.Text = error
            ?? (_worker.RecordingPath is { } path
                ? $"Pomiar zapisany: {System.IO.Path.GetFileName(path)}"
                : IdleMessage);
        StartButton.Content = "Start";
        StartButton.IsEnabled = true;
        CameraBox.IsEnabled = true;
        RecordBox.IsEnabled = true;
    }

    private void ResetReadings()
    {
        BpmText.Text = "--";
        BpmText.Opacity = 0.45;
        BreathText.Text = "Oddech: --";
        QualityBar.Value = 0;
        DetailsText.Text = "";
        DiagnosticsText.Text = string.Join(Environment.NewLine, Enumerable.Repeat("—", 7));
        _shownPulse = null;
        DrawWaveform();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _worker.FrameProcessed -= OnFrameProcessed;
        _worker.Dispose();
    }
}
