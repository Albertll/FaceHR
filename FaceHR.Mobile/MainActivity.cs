using System.Globalization;
using Android.Content.PM;
using Android.Hardware.Camera2;
using Android.Runtime;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.Activity;
using AndroidX.Camera.Camera2.InterOp;
using AndroidX.Camera.Core;
using AndroidX.Camera.Lifecycle;
using AndroidX.Camera.View;
using AndroidX.Core.Content;
using FaceHR.Core;
using Java.Util.Concurrent;
using SessionStatus = FaceHR.Core.SessionStatus;

namespace FaceHR.Mobile;

[Activity(
    Label = "@string/app_name",
    MainLauncher = true,
    Theme = "@android:style/Theme.Material.NoActionBar",
    ScreenOrientation = ScreenOrientation.Portrait)]
public class MainActivity : ComponentActivity
{
    /// <summary>Sposób pomiaru; tryby działają osobno, nigdy naraz.</summary>
    private enum Mode
    {
        Face,
        Finger,
        Sound,
    }

    private const string Tag = "FaceHR";
    private const int CameraRequestCode = 1;
    private const int MicrophoneRequestCode = 2;

    private PreviewView _preview = null!;
    private TextView _modeHint = null!;
    private TextView _bpm = null!;
    private TextView _breath = null!;
    private TextView _status = null!;
    private TextView _details = null!;
    private ProgressBar _quality = null!;
    private WaveformView _waveform = null!;
    private TrendView _trend = null!;
    private FrameLayout _trendContainer = null!;
    private CheckBox _record = null!;
    private CheckBox _highRate = null!;
    private Button _switchCamera = null!;
    private Button _torch = null!;
    private Button _modeFace = null!, _modeFinger = null!, _modeSound = null!;

    private IExecutorService? _analysisExecutor;
    private FrameAnalyzer? _analyzer;
    private SoundCapture? _sound;
    private ProcessCameraProvider? _cameraProvider;
    private ICamera? _camera;
    private Mode _mode = Mode.Face;
    private bool _useFrontCamera = true;
    private bool _torchOn = true;
    private bool _exposureLocked;
    private double _fingerSince = double.NaN;
    private string _logDirectory = "";

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_main);
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);

        _preview = FindViewById<PreviewView>(Resource.Id.preview)!;
        _modeHint = FindViewById<TextView>(Resource.Id.mode_hint)!;
        _bpm = FindViewById<TextView>(Resource.Id.bpm)!;
        _breath = FindViewById<TextView>(Resource.Id.breath)!;
        _status = FindViewById<TextView>(Resource.Id.status)!;
        _details = FindViewById<TextView>(Resource.Id.details)!;
        _quality = FindViewById<ProgressBar>(Resource.Id.quality)!;
        _waveform = new WaveformView(this);
        FindViewById<FrameLayout>(Resource.Id.wave_container)!.AddView(_waveform);
        _trend = new TrendView(this);
        _trendContainer = FindViewById<FrameLayout>(Resource.Id.trend_container)!;
        _trendContainer.AddView(_trend);

        _logDirectory = System.IO.Path.Combine(
            GetExternalFilesDir(null)?.AbsolutePath ?? FilesDir!.AbsolutePath, "logs");
        _analyzer = new FrameAnalyzer(_logDirectory, report => RunOnUiThread(() => Show(report)));
        _analysisExecutor = Executors.NewSingleThreadExecutor();
        _sound = new SoundCapture(
            _logDirectory,
            status => RunOnUiThread(() => Show(status)),
            error => RunOnUiThread(() => { if (_mode == Mode.Sound) _status.Text = error; }));

        _record = FindViewById<CheckBox>(Resource.Id.record)!;
        _record.CheckedChange += (_, e) => _analyzer.Recording = e.IsChecked;

        _highRate = FindViewById<CheckBox>(Resource.Id.high_rate)!;
        _highRate.CheckedChange += (_, _) =>
        {
            // Ustawienie działa od początku nagrywania, więc pomiar z dźwięku zaczyna się od nowa.
            if (_mode != Mode.Sound || _sound is not { IsRunning: true }) return;
            _sound.Stop();
            ResetReadings();
            StartSound();
        };

        _switchCamera = FindViewById<Button>(Resource.Id.switch_camera)!;
        _switchCamera.Click += (_, _) => SwitchCamera();
        _torch = FindViewById<Button>(Resource.Id.torch)!;
        _torch.Click += (_, _) => ToggleTorch();

        _modeFace = FindViewById<Button>(Resource.Id.mode_face)!;
        _modeFinger = FindViewById<Button>(Resource.Id.mode_finger)!;
        _modeSound = FindViewById<Button>(Resource.Id.mode_sound)!;
        _modeFace.Click += (_, _) => SetMode(Mode.Face);
        _modeFinger.Click += (_, _) => SetMode(Mode.Finger);
        _modeSound.Click += (_, _) => SetMode(Mode.Sound);
        UpdateControls();

        if (CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted)
            StartCamera();
        else
            RequestPermissions([Android.Manifest.Permission.Camera], CameraRequestCode);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        bool granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;

        if (requestCode == CameraRequestCode)
        {
            if (granted) StartCamera();
            else _status.Text = "Bez dostępu do kamery pomiar z twarzy i z palca nie jest możliwy. Zezwól na kamerę w ustawieniach aplikacji.";
        }
        else if (requestCode == MicrophoneRequestCode && _mode == Mode.Sound)
        {
            if (granted) StartSound();
            else _status.Text = "Bez dostępu do mikrofonu pomiar z dźwięku nie jest możliwy. Zezwól na mikrofon w ustawieniach aplikacji.";
        }
    }

    // ---------------------------------------------------------------- tryby

    private void SetMode(Mode mode)
    {
        if (mode == _mode) return;

        _sound?.Stop();
        _mode = mode;
        ResetReadings();
        UpdateControls();

        if (mode == Mode.Sound)
        {
            // Kamera nie jest potrzebna: zwalniamy ją razem z latarką.
            _cameraProvider?.UnbindAll();
            _camera = null;
            if (CheckSelfPermission(Android.Manifest.Permission.RecordAudio) == Permission.Granted)
                StartSound();
            else
                RequestPermissions([Android.Manifest.Permission.RecordAudio], MicrophoneRequestCode);
            return;
        }

        if (_cameraProvider is null)
        {
            if (CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted) StartCamera();
            else RequestPermissions([Android.Manifest.Permission.Camera], CameraRequestCode);
        }
        else
        {
            BindCamera();
        }
    }

    /// <summary>Pokazuje przyciski i wskazówki właściwe dla bieżącego trybu.</summary>
    private void UpdateControls()
    {
        _modeFace.Alpha = _mode == Mode.Face ? 1f : 0.55f;
        _modeFinger.Alpha = _mode == Mode.Finger ? 1f : 0.55f;
        _modeSound.Alpha = _mode == Mode.Sound ? 1f : 0.55f;

        _switchCamera.Visibility = _mode == Mode.Face ? ViewStates.Visible : ViewStates.Gone;
        _torch.Visibility = _mode == Mode.Finger ? ViewStates.Visible : ViewStates.Gone;
        _torch.Text = _torchOn ? "Latarka: wł." : "Latarka: wył.";
        _breath.Visibility = _mode == Mode.Face ? ViewStates.Visible : ViewStates.Gone;
        _highRate.Visibility = _mode == Mode.Sound ? ViewStates.Visible : ViewStates.Gone;
        // Wykres tętna jest zasilany pomiarem z kamery; w trybie „Dźwięk” go nie ma.
        _trendContainer.Visibility = _mode == Mode.Sound ? ViewStates.Gone : ViewStates.Visible;

        _modeHint.Visibility = _mode == Mode.Sound ? ViewStates.Visible : ViewStates.Gone;
        _modeHint.Text =
            "Przyłóż dolną krawędź telefonu (tam jest mikrofon) do gołej skóry: po lewej stronie " +
            "klatki piersiowej albo z boku szyi.\n\nTrzymaj telefon nieruchomo, w cichym miejscu, i nie mów.";

        // Zapis dźwięku ustala się przy starcie nagrywania, więc w tym trybie pole jest tylko informacją.
        _record.Enabled = _mode != Mode.Sound || _sound?.IsRunning != true;
    }

    // --------------------------------------------------------------- kamera

    private void StartCamera()
    {
        var future = ProcessCameraProvider.GetInstance(this);
        future.AddListener(
            new Java.Lang.Runnable(() =>
            {
                try
                {
                    _cameraProvider = future.Get()!.JavaCast<ProcessCameraProvider>()!;
                    if (_mode != Mode.Sound) BindCamera();
                }
                catch (Exception ex)
                {
                    Log.Error(Tag, "Nie udało się uruchomić kamery: " + ex);
                    _status.Text = "Nie udało się uruchomić kamery: " + ex.Message;
                }
            }),
            ContextCompat.GetMainExecutor(this));
    }

    /// <summary>Podłącza podgląd i analizę obrazu do kamery właściwej dla trybu.</summary>
    private bool BindCamera()
    {
        if (_cameraProvider is not { } provider || _mode == Mode.Sound) return false;

        bool front = _mode == Mode.Face && _useFrontCamera;
        CameraSelector selector = front ? CameraSelector.DefaultFrontCamera! : CameraSelector.DefaultBackCamera!;
        try
        {
            Preview preview = new Preview.Builder().Build()!;
            preview.SurfaceProvider = _preview.SurfaceProvider;

            // Domyślna rozdzielczość analizy (640×480) wystarcza i odpowiada wersji na komputer.
            ImageAnalysis analysis = new ImageAnalysis.Builder()
                .SetBackpressureStrategy(ImageAnalysis.StrategyKeepOnlyLatest)!
                .Build()!;
            analysis.SetAnalyzer(_analysisExecutor!, _analyzer!);

            provider.UnbindAll();
            // Pomiar zaczyna się od nowa: dane z różnych kamer i trybów nie mogą trafić do jednego okna ani pliku.
            _analyzer!.RequestReset(_mode == Mode.Finger ? AnalysisMode.Finger : AnalysisMode.Face);
            _camera = provider.BindToLifecycle(this, selector, preview, analysis);
            _exposureLocked = false;
            _fingerSince = double.NaN;
            ApplyTorch();

            _switchCamera.Text = _useFrontCamera ? "Tylna kamera" : "Przednia kamera";
            _status.Text = _mode == Mode.Finger
                ? "Przyłóż palec do tylnego aparatu tak, żeby zakrył obiektyw."
                : _useFrontCamera
                    ? "Ustaw twarz w kadrze i oprzyj telefon, żeby się nie ruszał."
                    : "Skieruj tylną kamerę na twarz i oprzyj telefon, żeby się nie ruszał.";
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Tag, "Nie udało się uruchomić kamery: " + ex);
            _status.Text = (front ? "Nie udało się uruchomić przedniej kamery: " : "Nie udało się uruchomić tylnej kamery: ") + ex.Message;
            return false;
        }
    }

    private void SwitchCamera()
    {
        if (_mode != Mode.Face) return;

        _useFrontCamera = !_useFrontCamera;
        ResetReadings();
        if (!BindCamera())
        {
            // Wybrana kamera nie działa — wracamy do poprzedniej, żeby pomiar nie został bez obrazu.
            _useFrontCamera = !_useFrontCamera;
            string problem = _status.Text ?? "";
            if (BindCamera()) _status.Text = problem;
        }
    }

    private void ToggleTorch()
    {
        _torchOn = !_torchOn;
        _torch.Text = _torchOn ? "Latarka: wł." : "Latarka: wył.";
        ApplyTorch();
    }

    /// <summary>Latarka świeci tylko w trybie „Palec” i tylko gdy jest włączona przyciskiem.</summary>
    private void ApplyTorch()
    {
        try
        {
            _camera?.CameraControl?.EnableTorch(_mode == Mode.Finger && _torchOn);
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "Latarka: " + ex.Message);
        }
    }

    /// <summary>
    /// Blokuje automatyczną ekspozycję i balans bieli, gdy palec leży na obiektywie od 1,5 s,
    /// i zwalnia blokadę po jego zdjęciu. Bez blokady kamera sama wyrównuje jasność obrazu
    /// i w ten sposób wygładza puls: w zapisach wahania jasności wynosiły ok. 0,13% zamiast 1–5%.
    /// </summary>
    private void UpdateExposureLock(bool fingerPresent, double time)
    {
        if (!fingerPresent)
        {
            _fingerSince = double.NaN;
            SetExposureLock(false);
            return;
        }

        if (double.IsNaN(_fingerSince)) _fingerSince = time;
        if (time - _fingerSince >= 1.5) SetExposureLock(true);
    }

    private void SetExposureLock(bool locked)
    {
        if (_camera is null || locked == _exposureLocked) return;
        try
        {
            Camera2CameraControl control = Camera2CameraControl.From(_camera.CameraControl!);
            var builder = new CaptureRequestOptions.Builder();
            builder.SetCaptureRequestOption(CaptureRequest.ControlAeLock!, Java.Lang.Boolean.ValueOf(locked)!);
            builder.SetCaptureRequestOption(CaptureRequest.ControlAwbLock!, Java.Lang.Boolean.ValueOf(locked)!);
            control.SetCaptureRequestOptions(builder.Build()!);
            _exposureLocked = locked;
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "Blokada ekspozycji: " + ex.Message);
        }
    }

    // --------------------------------------------------------------- dźwięk

    private void StartSound()
    {
        if (_sound is not { } sound) return;
        sound.Recording = _record.Checked;
        sound.AllowHighRates = _highRate.Checked;
        _status.Text = "Słucham… przyłóż mikrofon do klatki piersiowej albo szyi.";
        sound.Start();
        UpdateControls();
    }

    // ------------------------------------------------------------ wskazania

    private void Show(FrameReport report)
    {
        if (_mode == Mode.Sound) return; // spóźniony raport z kamery po zmianie trybu

        SessionStatus status = report.Status;
        if (_mode == Mode.Finger) UpdateExposureLock(status.State != MeasurementState.NoFace, status.Time);
        ShowBpm(status.Bpm, status.State);
        _breath.Text = status.BreathsPerMinute is { } breaths
            ? $"Oddech: {Math.Round(breaths).ToString("0", CultureInfo.InvariantCulture)} /min (eksperymentalnie)"
            : "Oddech: --";
        _quality.Progress = status.State == MeasurementState.NoFace
            ? 0
            : (int)Math.Round(100 * (status.Pulse?.Quality ?? 0));

        _status.Text = _mode == Mode.Finger
            ? FingerMessage(status, report.FrameColor)
            : FaceMessage(status, report.Hint);

        bool present = status.State != MeasurementState.NoFace;
        _trend.Add(
            status.Time,
            present ? status.Bpm : null,
            status.State == MeasurementState.Measuring,
            present ? status.Pulse?.Quality ?? 0 : 0);

        var details = new List<string> { string.Create(CultureInfo.InvariantCulture, $"{status.Fps:0} kl./s") };
        if (status.Pulse is { } pulse)
        {
            details.Add(string.Create(CultureInfo.InvariantCulture, $"SNR {pulse.SnrDb:+0.0;-0.0;0.0} dB"));
            details.Add(string.Create(CultureInfo.InvariantCulture, $"okno {pulse.WindowSeconds:0} s"));
        }
        if (present && status.Ridge is { } ridge)
            details.Add(string.Create(CultureInfo.InvariantCulture, $"śledzenie {ridge.Strength:0.0}"));
        if (_mode == Mode.Face && status.State != MeasurementState.NoFace)
            details.Add(string.Create(CultureInfo.InvariantCulture, $"skóra {100 * report.SkinFraction:0}%"));
        if (_mode == Mode.Finger && report.FrameColor is { } color)
            details.Add(string.Create(CultureInfo.InvariantCulture, $"kolor {color.R:0}/{color.G:0}/{color.B:0}"));
        if (_mode == Mode.Finger && _exposureLocked) details.Add("ekspozycja zablokowana");
        if (report.RecordingFile is not null) details.Add("zapis włączony");
        _details.Text = string.Join(" · ", details);

        _waveform.Show(status.State == MeasurementState.NoFace ? null : status.Pulse);
    }

    private string FaceMessage(SessionStatus status, MeasurementHint hint) => status.State switch
    {
        MeasurementState.NoFace => _useFrontCamera
            ? "Nie widzę twarzy. Ustaw telefon tak, żeby była w kadrze."
            : "Nie widzę twarzy. Skieruj tylną kamerę na twarz.",
        MeasurementState.Collecting =>
            $"Zbieram dane… jeszcze ok. {Math.Ceiling(status.SecondsToFirstReading):0} s. Nie ruszaj się.",
        // Przy słabym sygnale konkretna przyczyna, jeśli da się ją wskazać; inaczej rada ogólna.
        MeasurementState.WeakSignal => hint == MeasurementHint.None
            ? "Sygnał jest za słaby. Oprzyj telefon i zadbaj o równe, jasne światło na twarzy."
            : "Sygnał jest za słaby. " + MeasurementHints.Text(hint),
        _ => hint == MeasurementHint.None
            ? "Pomiar stabilny."
            : "Pomiar stabilny. " + MeasurementHints.Text(hint),
    };

    private string FingerMessage(SessionStatus status, (double R, double G, double B)? color) => status.State switch
    {
        MeasurementState.NoFace when color is { } c && c.R < 25 && !_torchOn =>
            "Za ciemno. Włącz latarkę albo przejdź do jaśniejszego miejsca.",
        MeasurementState.NoFace => "Przyłóż palec do tylnego aparatu tak, żeby zakrył obiektyw.",
        MeasurementState.Collecting =>
            $"Zbieram dane… jeszcze ok. {Math.Ceiling(status.SecondsToFirstReading):0} s. Trzymaj palec nieruchomo.",
        MeasurementState.WeakSignal =>
            "Sygnał jest za słaby. Trzymaj palec nieruchomo i nie dociskaj go mocno.",
        _ => "Pomiar stabilny.",
    };

    private void Show(SoundStatus status)
    {
        if (_mode != Mode.Sound) return; // spóźniony raport z mikrofonu po zmianie trybu

        ShowBpm(status.Bpm, status.State);
        _quality.Progress = (int)Math.Round(100 * (status.Result?.Strength ?? 0));
        _status.Text = status.State switch
        {
            MeasurementState.NoFace => "Nic nie słyszę. Przyłóż mikrofon (dolna krawędź telefonu) do klatki piersiowej albo szyi.",
            MeasurementState.Collecting =>
                $"Słucham… jeszcze ok. {Math.Ceiling(status.SecondsToFirstReading):0} s. Nie ruszaj telefonem i nie mów.",
            MeasurementState.WeakSignal =>
                "Nie słyszę wyraźnego rytmu. Dociśnij mikrofon do gołej skóry w cichym miejscu.",
            _ => "Pomiar stabilny.",
        };

        var details = new List<string>();
        if (status.Result is { } result)
            details.Add(string.Create(CultureInfo.InvariantCulture, $"siła rytmu {result.Strength:0.00}"));
        details.Add(string.Create(CultureInfo.InvariantCulture, $"głośność {status.Level:0.0000}"));
        if (_sound?.Recording == true) details.Add("zapis włączony");
        _details.Text = string.Join(" · ", details);

        _waveform.ShowEnvelope(status.Result?.Envelope, status.Result?.EnvelopeRate ?? 0);
    }

    private void ShowBpm(double? bpm, MeasurementState state)
    {
        _bpm.Text = bpm is { } value
            ? Math.Round(value).ToString("0", CultureInfo.InvariantCulture)
            : "--";
        _bpm.Alpha = state == MeasurementState.Measuring ? 1f : 0.45f;
    }

    private void ResetReadings()
    {
        _bpm.Text = "--";
        _bpm.Alpha = 0.45f;
        _breath.Text = "Oddech: --";
        _quality.Progress = 0;
        _details.Text = "";
        _waveform.Show(null);
        _trend.Clear();
    }

    // ---------------------------------------------------------- cykl życia

    protected override void OnStop()
    {
        // Mikrofon nie jest związany z cyklem życia kamery, więc zatrzymujemy go sami.
        _sound?.Stop();
        base.OnStop();
    }

    protected override void OnStart()
    {
        base.OnStart();
        if (_mode == Mode.Sound && _sound is { IsRunning: false } &&
            CheckSelfPermission(Android.Manifest.Permission.RecordAudio) == Permission.Granted)
        {
            StartSound();
        }
    }

    protected override void OnDestroy()
    {
        _sound?.Stop();
        // Zamknięcie zapisu w wątku analizy, po ostatniej klatce.
        if (_analysisExecutor is { } executor && _analyzer is { } analyzer)
        {
            executor.Execute(new Java.Lang.Runnable(analyzer.Shutdown));
            executor.Shutdown();
        }
        base.OnDestroy();
    }
}
