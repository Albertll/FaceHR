using Android.Content;
using Android.Graphics;
using Android.Runtime;
using Android.Views;
using FaceHR.Core;

namespace FaceHR.Mobile;

/// <summary>
/// Wykres tętna z ostatnich 5 minut (prawa krawędź = teraz) ze słabo widoczną linią jakości
/// sygnału w tle — odpowiednik wykresu z wersji na komputer.
/// </summary>
internal sealed class TrendView : View
{
    private const double Seconds = 300;
    private const double Interval = 0.5;

    private readonly List<(double Time, double? Bpm, bool Stable, double Quality)> _points = [];
    private readonly Paint _stable = new(PaintFlags.AntiAlias);
    private readonly Paint _held = new(PaintFlags.AntiAlias);
    private readonly Paint _quality = new(PaintFlags.AntiAlias);
    private readonly Paint _grid = new(PaintFlags.AntiAlias);
    private readonly Paint _label = new(PaintFlags.AntiAlias);
    private readonly global::Android.Graphics.Path _path = new();
    private readonly float _density;

    public TrendView(Context context) : base(context)
    {
        _density = context.Resources?.DisplayMetrics?.Density ?? 2;
        Color accent = Color.ParseColor("#FF5A6E");

        _stable.Color = accent;
        _stable.SetStyle(Paint.Style.Stroke);
        _stable.StrokeWidth = 2 * _density;
        _stable.StrokeCap = Paint.Cap.Round;

        _held.Color = accent;
        _held.Alpha = 140;
        _held.SetStyle(Paint.Style.Stroke);
        _held.StrokeWidth = 1 * _density;

        _quality.Color = Color.ParseColor("#5BD67A");
        _quality.Alpha = 90;
        _quality.SetStyle(Paint.Style.Stroke);
        _quality.StrokeWidth = 1.5f * _density;
        _quality.StrokeJoin = Paint.Join.Round;

        _grid.Color = Color.ParseColor("#9AA3AF");
        _grid.Alpha = 45;
        _grid.StrokeWidth = 1;

        _label.Color = Color.ParseColor("#9AA3AF");
        _label.TextSize = 10 * _density;
    }

    private TrendView(IntPtr handle, JniHandleOwnership ownership) : base(handle, ownership)
    {
    }

    /// <summary>Dopisuje punkt (najwyżej co pół sekundy); cofnięcie czasu oznacza nowy pomiar.</summary>
    /// <param name="bpm">Pokazywane tętno albo null, gdy nie ma odczytu.</param>
    /// <param name="stable">Czy odczyt jest w tej chwili pewny (false = podtrzymana ostatnia wartość).</param>
    /// <param name="quality">Jakość sygnału 0..1.</param>
    public void Add(double time, double? bpm, bool stable, double quality)
    {
        if (_points.Count > 0 && time < _points[^1].Time) _points.Clear();
        if (_points.Count > 0 && time - _points[^1].Time < Interval) return;

        _points.Add((time, bpm, stable, quality));
        _points.RemoveAll(p => p.Time < time - Seconds);
        Invalidate();
    }

    public void Clear()
    {
        if (_points.Count == 0) return;
        _points.Clear();
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        float width = Width, height = Height;
        if (_points.Count == 0 || width < 80 || height < 30) return;

        float labelWidth = 22 * _density;
        float plotWidth = width - labelWidth;
        double end = _points[^1].Time;
        float X(double time) => labelWidth + (float)(1 - (end - time) / Seconds) * plotWidth;

        (double low, double high) = TrendAxis.Range(_points.Where(p => p.Bpm is not null).Select(p => p.Bpm!.Value));
        float Y(double bpm) => height - 2 - (float)((bpm - low) / (high - low)) * (height - 4);

        double step = high - low > 60 ? 20 : 10;
        for (double bpm = low; bpm <= high + 0.01; bpm += step)
        {
            float y = Y(bpm);
            canvas.DrawLine(labelWidth, y, width, y, _grid);
            canvas.DrawText(
                bpm.ToString("0", System.Globalization.CultureInfo.InvariantCulture),
                0, Math.Clamp(y + 4 * _density, 10 * _density, height - 1), _label);
        }

        // Jakość sygnału: pod spodem i słabo widoczna.
        _path.Reset();
        for (int i = 0; i < _points.Count; i++)
        {
            float x = X(_points[i].Time);
            float y = height - 1 - (float)Math.Clamp(_points[i].Quality, 0, 1) * (height - 2);
            if (i == 0) _path.MoveTo(x, y);
            else _path.LineTo(x, y);
        }
        canvas.DrawPath(_path, _quality);

        // Tętno: pewne odczyty grubszą linią, podtrzymana wartość cieńszą; brak odczytu przerywa linię.
        for (int i = 1; i < _points.Count; i++)
        {
            var a = _points[i - 1];
            var b = _points[i];
            if (a.Bpm is not { } from || b.Bpm is not { } to || b.Time - a.Time > 3 * Interval) continue;
            canvas.DrawLine(X(a.Time), Y(from), X(b.Time), Y(to), a.Stable && b.Stable ? _stable : _held);
        }
    }
}
