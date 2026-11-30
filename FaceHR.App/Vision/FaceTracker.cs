using System.IO;
using OpenCvSharp;

namespace FaceHR.App.Vision;

/// <summary>
/// Znajduje największą twarz w kadrze modelem YuNet i wygładza jej położenie,
/// żeby drgania ramki nie przenosiły się na mierzony kolor skóry.
/// </summary>
public sealed class FaceTracker : IDisposable
{
    private const int DetectionWidth = 320;
    private const int MaxMissedFrames = 5;
    private const double Smoothing = 0.35;

    private readonly string _modelPath;
    private readonly Mat _small = new();
    private readonly Mat _faces = new();
    private FaceDetectorYN? _detector;
    private Size _inputSize;
    private double _cx, _cy, _w, _h;
    private bool _hasBox;
    private int _missed;

    public FaceTracker(string modelPath)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("Brak pliku modelu wykrywania twarzy.", modelPath);
        _modelPath = modelPath;
    }

    /// <summary>Zwraca prostokąt twarzy we współrzędnych klatki albo null.</summary>
    public Rect? Locate(Mat frame)
    {
        double scale = (double)DetectionWidth / frame.Width;
        var size = new Size(DetectionWidth, Math.Max(1, (int)Math.Round(frame.Height * scale)));
        if (_detector is null || size != _inputSize)
        {
            _detector?.Dispose();
            _detector = FaceDetectorYN.Create(_modelPath, "", size, 0.7f, 0.3f, 50);
            _inputSize = size;
        }

        Cv2.Resize(frame, _small, size, 0, 0, InterpolationFlags.Area);
        _detector.Detect(_small, _faces);

        // Wiersz wyniku: x, y, szerokość, wysokość, 5 punktów twarzy, pewność.
        int best = -1;
        float bestArea = 0;
        int rows = _faces.Rows;
        for (int i = 0; i < rows; i++)
        {
            float area = _faces.At<float>(i, 2) * _faces.At<float>(i, 3);
            if (area > bestArea)
            {
                bestArea = area;
                best = i;
            }
        }

        if (best < 0)
        {
            if (++_missed > MaxMissedFrames) _hasBox = false;
            return CurrentBox(frame);
        }

        _missed = 0;
        double w = _faces.At<float>(best, 2) / scale;
        double h = _faces.At<float>(best, 3) / scale;
        double cx = _faces.At<float>(best, 0) / scale + w / 2;
        double cy = _faces.At<float>(best, 1) / scale + h / 2;

        bool jumped = _hasBox && (Math.Abs(cx - _cx) > 0.4 * _w || Math.Abs(cy - _cy) > 0.4 * _h);
        if (!_hasBox || jumped)
        {
            (_cx, _cy, _w, _h) = (cx, cy, w, h);
            _hasBox = true;
        }
        else
        {
            _cx += Smoothing * (cx - _cx);
            _cy += Smoothing * (cy - _cy);
            _w += Smoothing * (w - _w);
            _h += Smoothing * (h - _h);
        }

        return CurrentBox(frame);
    }

    private Rect? CurrentBox(Mat frame)
    {
        if (!_hasBox) return null;
        var box = new Rect(
            (int)Math.Round(_cx - _w / 2),
            (int)Math.Round(_cy - _h / 2),
            (int)Math.Round(_w),
            (int)Math.Round(_h));
        box &= new Rect(0, 0, frame.Width, frame.Height);
        return box.Width > 0 && box.Height > 0 ? box : null;
    }

    public void Dispose()
    {
        _detector?.Dispose();
        _small.Dispose();
        _faces.Dispose();
    }
}
