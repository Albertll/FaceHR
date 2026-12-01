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

    private const int CameraCount = 4;

    /// <summary>Tryby pracy kamery do wyboru w oknie; pierwszy jest domyślny.</summary>
    private static readonly CameraFormat[] CameraFormats = [CameraFormat.Default, CameraFormat.Hd];

    // Rozmiar ostatnio pokazanej klatki z kamery — do szczegółów pod stanem pomiaru.
    private int _frameWidth, _frameHeight;

    private readonly CaptureWorker _worker;

    // Tryb „Ekran”: twarze z wybranego monitora, ramki i tętno rysowane na nim przez nakładkę.
    private readonly ScreenWorker? _screenWorker;
    private readonly IReadOnlyList<ScreenInfo> _screens = [];
    private FaceOverlay? _overlay;
    private int _screenFramePending;
    private double _lastOverlayTime;
    private int? _followedFace;

    private WriteableBitmap? _bitmap;
    private PulseResult? _shownPulse;
    private int _framePending;

    // Historia do wykresu tętna: punkt co pół sekundy, ostatnie 5 minut.
    private const double TrendSeconds = 300;
    private const double TrendInterval = 0.5;
    private readonly List<TrendPoint> _trend = [];

    /// <param name="Bpm">Pokazywane tętno albo null, gdy nie było odczytu.</param>
    /// <param name="Stable">Czy odczyt był w tej chwili pewny (false = podtrzymana ostatnia wartość).</param>
    /// <param name="Quality">Jakość sygnału 0..1.</param>
    private readonly record struct TrendPoint(double Time, double? Bpm, bool Stable, double Quality);

    public MainWindow()
    {
        InitializeComponent();

        bool hasFaceModel = System.IO.File.Exists(FaceModelPath);
        // Pomiar z ekranu wymaga modelu twarzy: bez niego nie wiadomo, gdzie na ekranie mierzyć.
        if (hasFaceModel)
        {
            try
            {
                _screens = ScreenGrabber.ListScreens();
            }
            catch (Exception)
            {
                // Bez listy monitorów zostają same kamery.
            }
        }

        var sources = Enumerable.Range(0, CameraCount).Select(i => $"Kamera {i}").ToList();
        for (int i = 0; i < _screens.Count; i++)
            sources.Add($"Ekran {i + 1} ({_screens[i].Width}×{_screens[i].Height})");
        CameraBox.ItemsSource = sources;
        CameraBox.SelectedIndex = 0;
        ResolutionBox.ItemsSource = CameraFormats.Select(format => "Kamera: " + format.Describe()).ToArray();
        ResolutionBox.SelectedIndex = 0;
        ResetReadings();

        _worker = new CaptureWorker(hasFaceModel ? FaceModelPath : null);
        _worker.ShowMask = MaskBox.IsChecked == true;
        _worker.ShowPulseMap = MapBox.IsChecked == true;
        _worker.LockExposure = ExposureBox.IsChecked == true;
        _worker.FrameProcessed += OnFrameProcessed;
        _worker.Stopped += error => Dispatcher.BeginInvoke(() => OnWorkerStopped(error));

        if (_screens.Count > 0)
        {
            _screenWorker = new ScreenWorker(FaceModelPath);
            _screenWorker.FrameProcessed += OnScreenFrameProcessed;
            _screenWorker.Stopped += error => Dispatcher.BeginInvoke(() => OnScreenWorkerStopped(error));
        }
    }

    private void OnStartClicked(object sender, RoutedEventArgs e)
    {
        if (_worker.IsRunning || _screenWorker is { IsRunning: true })
        {
            StartButton.IsEnabled = false;
            _worker.Stop();
            _screenWorker?.Stop();
            return;
        }

        ResetReadings();
        // Wykres z poprzedniego pomiaru zostaje na ekranie po Stop; znika dopiero przy nowym Start.
        _trend.Clear();
        DrawTrend();
        StartButton.Content = "Stop";
        CameraBox.IsEnabled = false;
        ResolutionBox.IsEnabled = false;
        RecordBox.IsEnabled = false;
        string? logDirectory = RecordBox.IsChecked == true ? LogDirectory : null;

        int screenIndex = CameraBox.SelectedIndex - CameraCount;
        if (screenIndex >= 0 && screenIndex < _screens.Count && _screenWorker is not null)
        {
            ScreenInfo screen = _screens[screenIndex];
            StatusText.Text = "Szukam twarzy na ekranie…";
            VideoPlaceholder.Visibility = Visibility.Collapsed;
            FacesPanel.Visibility = Visibility.Visible;
            MaskBox.IsEnabled = false;
            ShowFaceList([]);
            _followedFace = null;
            _lastOverlayTime = double.NegativeInfinity;
            _overlay = new FaceOverlay(screen);
            _screenWorker.Start(screen, logDirectory);
            return;
        }

        StatusText.Text = "Uruchamiam kamerę…";
        VideoPlaceholder.Text = "Uruchamiam kamerę…";
        _frameWidth = _frameHeight = 0;
        _worker.Start(
            CameraBox.SelectedIndex, logDirectory, CameraFormats[Math.Max(0, ResolutionBox.SelectedIndex)]);
    }

    private void OnMaskToggled(object sender, RoutedEventArgs e)
    {
        // Zdarzenie przychodzi też podczas tworzenia okna, zanim powstanie wątek kamery.
        if (_worker is not null) _worker.ShowMask = MaskBox.IsChecked == true;
    }

    private void OnExposureToggled(object sender, RoutedEventArgs e)
    {
        // Zdarzenie przychodzi też podczas tworzenia okna, zanim powstanie wątek kamery.
        if (_worker is not null) _worker.LockExposure = ExposureBox.IsChecked == true;
    }

    private void OnMapToggled(object sender, RoutedEventArgs e)
    {
        // Zdarzenie przychodzi też podczas tworzenia okna, zanim powstanie wątek kamery.
        if (_worker is not null) _worker.ShowPulseMap = MapBox.IsChecked == true;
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
        (_frameWidth, _frameHeight) = (frame.Width, frame.Height);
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
            // Przy słabym sygnale konkretna przyczyna, jeśli da się ją wskazać; inaczej rada ogólna.
            MeasurementState.WeakSignal => status.Hint == MeasurementHint.None
                ? "Sygnał jest za słaby. Siedź nieruchomo i zadbaj o równe, jasne światło na twarzy."
                : "Sygnał jest za słaby. " + MeasurementHints.Text(status.Hint),
            // Przy stabilnym pomiarze ostrzegamy tylko o trwałych warunkach, nie o chwilowym ruchu.
            _ => status.Hint is MeasurementHint.None or MeasurementHint.Moving
                ? "Pomiar stabilny."
                : "Pomiar stabilny. " + MeasurementHints.Text(status.Hint),
        };

        var details = new List<string> { $"{status.Fps:0} kl./s" };
        // Rozmiar, który kamera faktycznie oddaje — może być inny niż ten, o który poproszono.
        if (_frameWidth > 0) details.Add($"obraz {_frameWidth}×{_frameHeight}");
        if (status.Pulse is { } pulse) details.Add($"okno {pulse.WindowSeconds:0} s");
        ShowDiagnostics(status);
        ShowVariants(status.Variants);
        bool present = status.State != MeasurementState.NoFace;
        AddTrendPoint(
            status.Time, present ? status.Bpm : null, status.State == MeasurementState.Measuring,
            present ? status.Pulse?.Quality ?? 0 : 0);
        if (ExposureBox.IsChecked == true)
        {
            details.Add(_worker.ExposureLocked switch
            {
                true => "ekspozycja zablokowana",
                false => "kamera nie pozwala zablokować ekspozycji",
                _ => "ekspozycja: czekam na ustalenie obrazu",
            });
        }
        if (MapBox.IsChecked == true)
        {
            // Ile pól mierzonego obszaru wyraźnie niesie puls (zgodność co najmniej 0,5).
            details.Add(status.PulseMap is { } map
                ? $"mapa pulsu: {100.0 * map.Count(w => w >= 0.5) / map.Length:0}% pól z wyraźnym pulsem"
                : "mapa pulsu: zbieram dane");
        }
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
            pulse is null ? none : string.Format(culture, "{0:+0.0;-0.0;0.0} / {1:0.0} dB", pulse.SnrDb, pulse.ThresholdDb),
            pulse is null || d?.ReadingSpread is not { } spread ? none : string.Format(culture, "±{0:0.0} /min", spread),
            pulse is null || d?.RecentRange is not { } range ? none : string.Format(culture, "{0:0} /min", range),
            pulse is null || d is null || d.ZonesMeasured == 0 ? none : $"{d.ZonesAgreeing} z {d.ZonesMeasured}",
            pulse is null || double.IsNaN(pulse.Autocorrelation) ? none : string.Format(culture, "{0:0.00}", pulse.Autocorrelation),
            measuring ? string.Format(culture, "{0:0}%", 100 * status.SkinFraction) : none,
            measuring && d?.Motion is { } motion ? string.Format(culture, "{0:0.0}%", 100 * motion) : none,
        ];
        DiagnosticsText.Text = string.Join(Environment.NewLine, lines);
    }

    /// <summary>Wypełnia tabelę wariantów obszaru; null czyści ją do stanu sprzed pomiaru.</summary>
    private void ShowVariants(IReadOnlyList<VariantReading>? variants)
    {
        const string none = "—";
        var culture = CultureInfo.GetCultureInfo("pl-PL");
        int count = PulsePipeline.VariantNames.Count;
        var names = new string[count];
        var bpm = new string[count];
        var snr = new string[count];
        var stable = new string[count];
        var mean = new string[count];

        for (int i = 0; i < count; i++)
        {
            VariantReading? v = variants is not null && i < variants.Count ? variants[i] : null;
            names[i] = v?.Coverage is { } coverage
                ? string.Format(culture, "{0} ({1:0}%)", PulsePipeline.VariantNames[i], 100 * coverage)
                : v?.RidgeStrength is { } strength
                    ? string.Format(culture, "{0} (siła {1:0.0})", PulsePipeline.VariantNames[i], strength)
                    : PulsePipeline.VariantNames[i];

            bool present = v is not null && v.State != MeasurementState.NoFace;
            // Tętno w nawiasie: ostatnia pewna wartość, gdy bieżący odczyt wariantu nie jest pewny.
            bpm[i] = !present || v!.Bpm is not { } value ? none
                : v.State == MeasurementState.Measuring ? Math.Round(value).ToString("0", culture)
                : $"({Math.Round(value).ToString("0", culture)})";
            snr[i] = present && v!.Pulse is { } pulse ? string.Format(culture, "{0:+0.0;-0.0;0.0}", pulse.SnrDb) : none;
            stable[i] = v is null ? none : string.Format(culture, "{0:0}%", 100 * v.StableShare);
            mean[i] = v?.MeanSnrDb is { } average ? string.Format(culture, "{0:+0.0;-0.0;0.0}", average) : none;
        }

        VariantNamesText.Text = string.Join(Environment.NewLine, names);
        VariantBpmText.Text = string.Join(Environment.NewLine, bpm);
        VariantSnrText.Text = string.Join(Environment.NewLine, snr);
        VariantStableText.Text = string.Join(Environment.NewLine, stable);
        VariantMeanText.Text = string.Join(Environment.NewLine, mean);
    }

    /// <summary>Dopisuje do historii punkt co pół sekundy i odświeża wykres tętna.</summary>
    private void AddTrendPoint(double time, double? bpm, bool stable, double quality)
    {
        if (_trend.Count > 0 && time - _trend[^1].Time < TrendInterval) return;

        _trend.Add(new TrendPoint(time, bpm, stable, quality));
        _trend.RemoveAll(p => p.Time < time - TrendSeconds);
        DrawTrend();
    }

    /// <summary>Wątek przechwytywania ekranu: przekazuje stan twarzy do wątku interfejsu.</summary>
    private void OnScreenFrameProcessed(MultiFaceStatus status)
    {
        // Jeśli interfejs nie nadąża, ta klatka nie jest pokazywana (pomiar jej nie traci).
        if (Interlocked.CompareExchange(ref _screenFramePending, 1, 0) != 0) return;

        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (_screenWorker is { IsRunning: true }) ShowScreenStatus(status);
            }
            finally
            {
                Volatile.Write(ref _screenFramePending, 0);
            }
        });
    }

    private void ShowScreenStatus(MultiFaceStatus status)
    {
        // Ramki na ekranie wystarczy poprawiać 10 razy na sekundę: twarze w oknie rozmowy stoją prawie w miejscu.
        if (_overlay is not null && status.Time - _lastOverlayTime >= 0.1)
        {
            _lastOverlayTime = status.Time;
            _overlay.Update(status.Faces);
        }

        var culture = CultureInfo.GetCultureInfo("pl-PL");
        FaceReading? followed = PickFollowedFace(status.Faces);
        bool stable = followed?.State == MeasurementState.Measuring;

        // Duży wynik, wykres i przebieg pulsu dotyczą jednej twarzy: największej z mierzonych.
        // Przy słabym sygnale przygaszona liczba to wartość niepewna, którą akurat wskazuje śledzenie.
        BpmText.Text = followed?.DisplayBpm is { } bpm ? Math.Round(bpm).ToString("0", CultureInfo.InvariantCulture) : "--";
        BpmText.Opacity = stable ? 1 : 0.45;
        BreathText.Text = followed is null
            ? "Oddech nie jest mierzony z ekranu"
            : $"Duży wynik i wykresy: twarz {followed.Id}";
        QualityBar.Value = followed?.Pulse?.Quality ?? 0;

        int measured = status.Faces.Count(f => f.IsMeasured);
        int reading = status.Faces.Count(f => f.IsMeasured && f.State == MeasurementState.Measuring);
        StatusText.Text = status.Faces.Count == 0
            ? "Nie widzę twarzy na ekranie."
            : measured == 0
                ? "Widzę tylko nieruchome obrazy twarzy — w nich pulsu nie ma."
                : $"Twarze w żywym obrazie: {measured}, z pewnym odczytem tętna: {reading}.";

        var details = new List<string> { $"{status.Fps:0} kl./s", $"ekran {status.Width}×{status.Height}" };
        if (_screenWorker?.Method is { } method) details.Add(method);
        if (_screenWorker?.RecordingPath is not null) details.Add("zapis włączony");
        if (status.Fps is > 0 and < 20) details.Add("mało klatek — pomiar może być niedokładny");
        DetailsText.Text = string.Join(" · ", details);

        ShowFaceList(status.Faces);

        const string none = "—";
        PulseResult? pulse = followed?.Pulse;
        DiagnosticsText.Text = string.Join(Environment.NewLine,
        [
            pulse is null ? none : string.Format(culture, "{0:+0.0;-0.0;0.0} / {1:0.0} dB", pulse.SnrDb, pulse.ThresholdDb),
            none,
            none,
            none,
            pulse is null || double.IsNaN(pulse.Autocorrelation) ? none : string.Format(culture, "{0:0.00}", pulse.Autocorrelation),
            followed is null ? none : string.Format(culture, "{0:0}%", 100 * followed.SkinFraction),
            none,
        ]);

        AddTrendPoint(status.Time, followed?.DisplayBpm, stable, followed?.Pulse?.Quality ?? 0);
        if (!ReferenceEquals(pulse, _shownPulse))
        {
            _shownPulse = pulse;
            DrawWaveform();
        }
    }

    /// <summary>
    /// Wybiera twarz, której dotyczy duży wynik: dotychczasową, dopóki jest mierzona,
    /// a potem największą z mierzonych. Null, gdy żadna nie jest żywym obrazem.
    /// </summary>
    private FaceReading? PickFollowedFace(IReadOnlyList<FaceReading> faces)
    {
        FaceReading? current = faces.FirstOrDefault(f => f.Id == _followedFace && f.IsMeasured);
        current ??= faces.Where(f => f.IsMeasured).MaxBy(f => f.Box.Width * f.Box.Height);
        _followedFace = current?.Id;
        return current;
    }

    /// <summary>Wypełnia listę twarzy pokazywaną w miejscu podglądu.</summary>
    private void ShowFaceList(IReadOnlyList<FaceReading> faces)
    {
        if (faces.Count == 0)
        {
            FaceNamesText.Text = "Brak twarzy";
            FaceBpmText.Text = "";
            FaceStateText.Text = "";
            return;
        }

        var names = new List<string>();
        var bpm = new List<string>();
        var states = new List<string>();
        foreach (FaceReading face in faces)
        {
            names.Add($"Twarz {face.Id}");
            // W nawiasie: wartość niepewna (słaby sygnał).
            string value = face.DisplayBpm is { } shown
                ? Math.Round(shown).ToString("0", CultureInfo.InvariantCulture)
                : "";
            bpm.Add(value.Length == 0 ? "—"
                : face.State == MeasurementState.Measuring ? $"{value} /min"
                : $"({value}) /min");
            states.Add(!face.IsVisible ? "chwilowo niewidoczna — pomiar podtrzymany" : face.Motion switch
            {
                ImageMotion.Still => "nieruchomy obraz",
                ImageMotion.Unknown => "sprawdzam…",
                _ => face.State switch
                {
                    MeasurementState.Measuring => "pewny odczyt",
                    MeasurementState.Collecting =>
                        $"zbieram dane, jeszcze ok. {Math.Ceiling(face.SecondsToFirstReading):0} s",
                    MeasurementState.WeakSignal => face.Trust switch
                    {
                        ReadingTrust.Uncertain => "sygnał słaby — wartość niepewna",
                        ReadingTrust.VeryWeak => "sygnał bardzo słaby — wartość przypadkowa",
                        _ => "sygnał za słaby",
                    },
                    _ => "nie widać skóry",
                },
            });
        }
        FaceNamesText.Text = string.Join(Environment.NewLine, names);
        FaceBpmText.Text = string.Join(Environment.NewLine, bpm);
        FaceStateText.Text = string.Join(Environment.NewLine, states);
    }

    private void OnScreenWorkerStopped(string? error)
    {
        _overlay?.Close();
        _overlay = null;
        FacesPanel.Visibility = Visibility.Collapsed;
        MaskBox.IsEnabled = true;
        FinishMeasurement(error, _screenWorker?.LastSummary, _screenWorker?.RecordingPath);
    }

    /// <summary>
    /// Rysuje tętno z ostatnich 5 minut (prawa krawędź = teraz) i, słabo widoczną,
    /// jakość sygnału w skali od dołu do góry wykresu.
    /// </summary>
    private void DrawTrend()
    {
        TrendCanvas.Children.Clear();
        double width = TrendCanvas.ActualWidth, height = TrendCanvas.ActualHeight;
        if (_trend.Count == 0 || width < 80 || height < 30) return;

        const double labelWidth = 28;
        double plotWidth = width - labelWidth;
        double end = _trend[^1].Time;
        double X(double time) => labelWidth + (1 - (end - time) / TrendSeconds) * plotWidth;

        // Skala pionowa dopasowana do widocznych odczytów, w pełnych dziesiątkach i nie węższa niż 30/min.
        (double low, double high) = TrendAxis.Range(_trend.Where(p => p.Bpm is not null).Select(p => p.Bpm!.Value));
        double Y(double bpm) => height - 2 - (bpm - low) / (high - low) * (height - 4);

        var muted = (Brush)FindResource("MutedBrush");
        var accent = (Brush)FindResource("AccentBrush");
        double step = high - low > 60 ? 20 : 10;
        for (double bpm = low; bpm <= high + 0.01; bpm += step)
        {
            double y = Y(bpm);
            TrendCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = labelWidth, X2 = width, Y1 = y, Y2 = y, Stroke = muted, StrokeThickness = 1, Opacity = 0.18,
            });
            var label = new System.Windows.Controls.TextBlock
            {
                Text = bpm.ToString("0", CultureInfo.InvariantCulture), FontSize = 10, Foreground = muted,
            };
            System.Windows.Controls.Canvas.SetLeft(label, 0);
            System.Windows.Controls.Canvas.SetTop(label, Math.Clamp(y - 7, 0, height - 13));
            TrendCanvas.Children.Add(label);
        }

        // Jakość sygnału: pod spodem i słabo widoczna, żeby nie konkurowała z tętnem.
        var quality = new PointCollection(_trend.Count);
        foreach (TrendPoint p in _trend)
            quality.Add(new System.Windows.Point(X(p.Time), height - 1 - Math.Clamp(p.Quality, 0, 1) * (height - 2)));
        TrendCanvas.Children.Add(new System.Windows.Shapes.Polyline
        {
            Points = quality, Stroke = new SolidColorBrush(Color.FromRgb(0x5B, 0xD6, 0x7A)),
            StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round, Opacity = 0.35,
        });

        // Tętno: pewne odczyty grubszą linią, podtrzymana wartość cieńszą; brak odczytu przerywa linię.
        var stable = new StreamGeometry();
        var held = new StreamGeometry();
        using (StreamGeometryContext stableContext = stable.Open())
        using (StreamGeometryContext heldContext = held.Open())
        {
            for (int i = 1; i < _trend.Count; i++)
            {
                TrendPoint a = _trend[i - 1], b = _trend[i];
                if (a.Bpm is not { } from || b.Bpm is not { } to || b.Time - a.Time > 3 * TrendInterval) continue;
                StreamGeometryContext context = a.Stable && b.Stable ? stableContext : heldContext;
                context.BeginFigure(new System.Windows.Point(X(a.Time), Y(from)), isFilled: false, isClosed: false);
                context.LineTo(new System.Windows.Point(X(b.Time), Y(to)), isStroked: true, isSmoothJoin: true);
            }
        }
        TrendCanvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = held, Stroke = accent, StrokeThickness = 1, Opacity = 0.55,
        });
        TrendCanvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = stable, Stroke = accent, StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        });
    }

    private void OnTrendCanvasSizeChanged(object sender, SizeChangedEventArgs e) => DrawTrend();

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
        VideoImage.Source = null;
        _bitmap = null;
        FinishMeasurement(
            error, _worker.LastSummary is { DurationSeconds: >= 1 } done ? done.Describe() : null, _worker.RecordingPath);
    }

    /// <summary>Przywraca okno do stanu sprzed pomiaru i pokazuje błąd albo podsumowanie.</summary>
    private void FinishMeasurement(string? error, string? summary, string? recordingPath)
    {
        ResetReadings();
        VideoPlaceholder.Text = "Kamera wyłączona";
        VideoPlaceholder.Visibility = Visibility.Visible;
        // Po zwykłym zakończeniu: podsumowanie pomiaru i, jeśli był zapis, nazwa pliku.
        string? saved = recordingPath is { } path ? $"Zapisano: {System.IO.Path.GetFileName(path)}" : null;
        StatusText.Text = error
            ?? (summary is null && saved is null
                ? IdleMessage
                : string.Join(" ", new[] { summary, saved }.Where(part => part is not null)));
        StartButton.Content = "Start";
        StartButton.IsEnabled = true;
        CameraBox.IsEnabled = true;
        ResolutionBox.IsEnabled = true;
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
        ShowVariants(null);
        _shownPulse = null;
        DrawWaveform();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _worker.FrameProcessed -= OnFrameProcessed;
        _worker.Dispose();
        if (_screenWorker is not null)
        {
            _screenWorker.FrameProcessed -= OnScreenFrameProcessed;
            _screenWorker.Dispose();
        }
        _overlay?.Close();
        _overlay = null;
    }
}
