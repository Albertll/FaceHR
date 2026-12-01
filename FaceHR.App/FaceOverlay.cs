using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using FaceHR.App.Vision;
using FaceHR.Core;

namespace FaceHR.App;

/// <summary>
/// Ramki wokół twarzy na ekranie i tętno przy każdej z nich. Każda twarz ma własne małe,
/// przezroczyste okienko zawsze na wierzchu: przepuszcza kliknięcia do okien pod spodem i jest
/// wyłączone z przechwytywania ekranu, więc ramki nie trafiają do mierzonego obrazu.
/// (Jedno okno na cały ekran byłoby prostsze, ale każde jego odrysowanie kosztuje tyle,
/// co przesłanie całego obrazu ekranu.)
/// </summary>
public sealed class FaceOverlay
{
    private readonly ScreenInfo _screen;
    private readonly bool _excludeFromCapture;
    private readonly List<Marker> _markers = [];
    private bool _closed;

    /// <param name="screen">Monitor, na którym leżą twarze.</param>
    /// <param name="excludeFromCapture">
    /// Czy ukryć ramki przed przechwytywaniem ekranu. Wyłączane tylko przy sprawdzaniu,
    /// czy są rysowane we właściwym miejscu.
    /// </param>
    public FaceOverlay(ScreenInfo screen, bool excludeFromCapture = true)
    {
        _screen = screen;
        _excludeFromCapture = excludeFromCapture;
    }

    /// <summary>Pokazuje ramki i tętno dla podanych twarzy; współrzędne w pikselach monitora.</summary>
    public void Update(IReadOnlyList<FaceReading> faces)
    {
        if (_closed) return;
        // Twarz chwilowo niewykrywana jest dalej mierzona, ale ramki nie pokazujemy: nie wiadomo, czy tam jeszcze jest.
        faces = faces.Where(face => face.IsVisible).ToArray();
        while (_markers.Count < faces.Count) _markers.Add(new Marker(_screen, _excludeFromCapture));
        for (int i = 0; i < _markers.Count; i++)
        {
            if (i < faces.Count) _markers[i].Present(faces[i]);
            else _markers[i].Conceal();
        }
    }

    /// <summary>Zamyka wszystkie okienka; po tym wywołaniu obiekt jest nieużywalny.</summary>
    public void Close()
    {
        _closed = true;
        foreach (Marker marker in _markers) marker.Close();
        _markers.Clear();
    }

    /// <summary>Podpis przy ramce albo null, gdy przy tej twarzy nie ma czego podpisywać.</summary>
    public static string? LabelText(FaceReading face)
    {
        if (!face.IsMeasured) return null;
        string Number(double bpm) => Math.Round(bpm).ToString("0", CultureInfo.InvariantCulture);
        return face.State switch
        {
            MeasurementState.Measuring when face.Bpm is { } bpm => $"♥ {Number(bpm)}/min",
            MeasurementState.Collecting => $"pomiar… {Math.Ceiling(face.SecondsToFirstReading):0} s",
            // Słaby sygnał: wartość ze znakiem zapytania — pomarańczowa (niepewna) albo czerwona
            // (bardzo słaba), o czym decyduje kolor — albo sama informacja.
            _ => face.DisplayBpm is { } uncertain ? $"♥ {Number(uncertain)}?" : "słaby sygnał",
        };
    }

    /// <summary>Okienko jednej twarzy: ramka i pasek na podpis nad nią (albo pod, przy górnej krawędzi ekranu).</summary>
    private sealed class Marker : Window
    {
        private static readonly Brush MeasuringBrush = Frozen(Color.FromRgb(0x5B, 0xD6, 0x7A));
        private static readonly Brush UncertainBrush = Frozen(Color.FromRgb(0xFA, 0xAA, 0x3C));
        private static readonly Brush VeryWeakBrush = Frozen(Color.FromRgb(0xFF, 0x5A, 0x5A));
        private static readonly Brush WaitingBrush = Frozen(Color.FromRgb(0xC8, 0xD0, 0xDC));
        private static readonly Brush StillBrush = Frozen(Color.FromArgb(0x90, 0xB4, 0xBC, 0xC8));
        private static readonly Brush LabelBackground = Frozen(Color.FromArgb(0xD0, 0x14, 0x17, 0x1C));

        private readonly ScreenInfo _screen;
        private readonly bool _excludeFromCapture;
        private readonly ScaleTransform _toPixels = new(1, 1);
        private readonly Rectangle _frame = new() { Fill = null, RadiusX = 4, RadiusY = 4 };
        private readonly TextBlock _text = new() { FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI") };
        private readonly Border _label;
        private IntPtr _handle;
        private string _shown = "";
        private OpenCvSharp.Rect _box;
        private int _faceId = -1;

        public Marker(ScreenInfo screen, bool excludeFromCapture)
        {
            _screen = screen;
            _excludeFromCapture = excludeFromCapture;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            IsHitTestVisible = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Title = "FaceHR — ramka";

            // Rysujemy w pikselach ekranu; przekształcenie odwraca skalowanie interfejsu (np. 125%).
            _label = new Border { Background = LabelBackground, Child = _text };
            var canvas = new Canvas { RenderTransform = _toPixels };
            canvas.Children.Add(_frame);
            canvas.Children.Add(_label);
            Content = canvas;

            _handle = new WindowInteropHelper(this).EnsureHandle();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            IntPtr handle = new WindowInteropHelper(this).Handle;
            long style = GetWindowLongPtr(handle, ExStyleIndex).ToInt64();
            style |= ExTransparent | ExToolWindow | ExNoActivate | ExLayered;
            SetWindowLongPtr(handle, ExStyleIndex, new IntPtr(style));
            if (_excludeFromCapture) SetWindowDisplayAffinity(handle, ExcludeFromCapture);
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            _shown = "";
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            _handle = IntPtr.Zero;
        }

        public void Present(FaceReading face)
        {
            if (_handle == IntPtr.Zero) return;
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            string? caption = LabelText(face);
            bool stable = face.State == MeasurementState.Measuring;

            // Wykrywanie przesuwa ramkę o piksel czy dwa nawet przy nieruchomej twarzy, a każde
            // odrysowanie okienka kosztuje. Pokazywana ramka rusza się więc dopiero wtedy, gdy twarz
            // przesunie się albo zmieni rozmiar o więcej niż kilka procent (pomiar korzysta z dokładnej).
            OpenCvSharp.Rect box = face.Box;
            int slack = Math.Max(3, _box.Width / 25);
            bool same = face.Id == _faceId && IsVisible &&
                        Math.Abs(box.X - _box.X) <= slack && Math.Abs(box.Y - _box.Y) <= slack &&
                        Math.Abs(box.Width - _box.Width) <= 2 * slack && Math.Abs(box.Height - _box.Height) <= 2 * slack;
            if (same) box = _box;
            _box = box;
            _faceId = face.Id;

            // Okienko: ramka z marginesem na grubość linii i pasek na podpis. Pasek jest zarezerwowany
            // zawsze, żeby rozmiar okienka nie skakał, gdy podpis pojawia się i znika.
            int pad = (int)Math.Ceiling(3 * scale);
            int strip = (int)Math.Ceiling(30 * scale);
            // Rozmiar okienka w krokach po 32 piksele: samo przesunięcie jest tanie, a zmiana rozmiaru
            // zmusza system do przydzielenia okienku nowej powierzchni.
            int width = RoundUp(Math.Max(box.Width, (int)Math.Ceiling(150 * scale)) + 2 * pad);
            int height = RoundUp(box.Height + 2 * pad + strip);
            bool below = box.Y - pad - strip < 0;
            int x = _screen.X + box.X - pad;
            int y = _screen.Y + box.Y - pad - (below ? 0 : strip);

            string signature = $"{x},{y},{width},{height},{scale},{face.IsMeasured},{face.State},{face.Trust},{caption}";
            if (signature == _shown && IsVisible) return;
            _shown = signature;

            // Zielony: pewny odczyt; pomarańczowy: wartość niepewna; czerwony: sygnał bardzo słaby;
            // jasnoszary: pomiar dopiero zbiera dane; przygaszony szary: nieruchomy obraz.
            Brush brush = !face.IsMeasured ? StillBrush : face.Trust switch
            {
                ReadingTrust.Confident => MeasuringBrush,
                ReadingTrust.Uncertain => UncertainBrush,
                ReadingTrust.VeryWeak => VeryWeakBrush,
                _ => face.State == MeasurementState.WeakSignal ? VeryWeakBrush : WaitingBrush,
            };
            _toPixels.ScaleX = _toPixels.ScaleY = 1 / scale;
            _frame.Stroke = brush;
            _frame.StrokeThickness = Math.Round((face.IsMeasured ? 2 : 1) * scale);
            _frame.Width = Math.Max(1, box.Width);
            _frame.Height = Math.Max(1, box.Height);
            Canvas.SetLeft(_frame, pad);
            Canvas.SetTop(_frame, pad + (below ? 0 : strip));

            if (caption is null)
            {
                _label.Visibility = Visibility.Collapsed;
            }
            else
            {
                _label.Visibility = Visibility.Visible;
                _text.Text = caption;
                _text.Foreground = brush;
                _text.FontSize = (stable ? 17 : 13) * scale;
                _label.Padding = new Thickness(6 * scale, 1 * scale, 6 * scale, 2 * scale);
                _label.CornerRadius = new CornerRadius(4 * scale);
                Canvas.SetLeft(_label, pad);
                Canvas.SetTop(_label, below ? pad + box.Height + 3 * scale : stable ? 0 : 4 * scale);
            }

            SetWindowPos(_handle, TopMost, x, y, width, height, NoActivate);
            if (!IsVisible) Show();
        }

        private static int RoundUp(int pixels) => (pixels + 31) / 32 * 32;

        public void Conceal()
        {
            if (IsVisible) Hide();
        }

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private const int ExStyleIndex = -20;
        private const long ExTransparent = 0x20, ExToolWindow = 0x80, ExLayered = 0x80000, ExNoActivate = 0x08000000;
        private const uint ExcludeFromCapture = 0x11;
        private const uint NoActivate = 0x0010;
        private static readonly IntPtr TopMost = new(-1);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    }
}
