using Android.Content;
using Android.Graphics;
using Android.Runtime;
using Android.Views;
using FaceHR.Core;

namespace FaceHR.Mobile;

/// <summary>Rysuje ostatnie sekundy przebiegu: pulsu z kamery albo obwiedni dźwięku serca.</summary>
internal sealed class WaveformView : View
{
    private const double Seconds = 8;

    private readonly Paint _paint = new(PaintFlags.AntiAlias);
    private readonly global::Android.Graphics.Path _path = new();
    private double[]? _values;
    private double _rate;
    private bool _fromZero;

    public WaveformView(Context context) : base(context)
    {
        _paint.Color = Color.ParseColor("#FF5A6E");
        _paint.SetStyle(Paint.Style.Stroke);
        _paint.StrokeWidth = 2 * (context.Resources?.DisplayMetrics?.Density ?? 2);
        _paint.StrokeJoin = Paint.Join.Round;
    }

    private WaveformView(IntPtr handle, JniHandleOwnership ownership) : base(handle, ownership)
    {
    }

    /// <summary>Przebieg pulsu (znormalizowany, oscyluje wokół zera) albo null, żeby wyczyścić.</summary>
    public void Show(PulseResult? pulse)
    {
        if (ReferenceEquals(pulse?.Waveform, _values)) return;
        _values = pulse?.Waveform;
        _rate = pulse?.SampleRate ?? 0;
        _fromZero = false;
        Invalidate();
    }

    /// <summary>Obwiednia głośności (wartości nieujemne), rysowana od dołu.</summary>
    public void ShowEnvelope(double[]? envelope, double rate)
    {
        _values = envelope;
        _rate = rate;
        _fromZero = true;
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (_values is not { } values || _rate <= 0) return;

        int count = Math.Min(values.Length, (int)(Seconds * _rate));
        float width = Width, height = Height;
        if (count < 2 || width < 2 || height < 2) return;

        int start = values.Length - count;
        double peak = 0;
        if (_fromZero)
        {
            for (int i = start; i < values.Length; i++) peak = Math.Max(peak, values[i]);
            if (peak <= 0) return;
        }

        _path.Reset();
        for (int i = 0; i < count; i++)
        {
            float x = i * width / (count - 1);
            // Puls ma odchylenie 1, więc ±3 mieści niemal całość; obwiednia skalowana do własnego maksimum.
            float y = _fromZero
                ? height - 2 - (float)(values[start + i] / peak) * (height - 6)
                : height / 2 - (float)Math.Clamp(values[start + i] / 3, -1, 1) * (height / 2 - 4);
            if (i == 0) _path.MoveTo(x, y);
            else _path.LineTo(x, y);
        }
        canvas.DrawPath(_path, _paint);
    }
}
