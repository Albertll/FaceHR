using System.Globalization;
using System.Text;

namespace FaceHR.Core;

/// <summary>
/// Zapisuje pomiar wielu twarzy naraz (tryb „Ekran”) do dwóch plików CSV: próbki koloru każdej
/// twarzy z każdej klatki oraz kolejne estymacje tętna. Każdy wiersz ma numer twarzy.
/// Zapisywane są wyłącznie liczby, bez obrazu. Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class FaceSetRecorder : IDisposable
{
    public const string SamplesHeader =
        "time_s,face,r,g,b,skin_fraction,region_x,region_y,region_w,region_h";

    public const string EstimatesHeader =
        "time_s,face,state,bpm_raw,snr_db,threshold_db,reliable,accepted,bpm_shown,window_s,fps,ridge_bpm,ridge_strength";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly StreamWriter _samples;
    private readonly StreamWriter _estimates;

    public FaceSetRecorder(string directory, DateTime startedAt)
    {
        Directory.CreateDirectory(directory);
        string stamp = startedAt.ToString("yyyy-MM-dd_HH-mm-ss", Inv);
        SamplesPath = Path.Combine(directory, $"{stamp}_screen_samples.csv");
        EstimatesPath = Path.Combine(directory, $"{stamp}_screen_estimates.csv");

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        _samples = new StreamWriter(SamplesPath, append: false, encoding);
        _estimates = new StreamWriter(EstimatesPath, append: false, encoding);
        _samples.WriteLine(SamplesHeader);
        _estimates.WriteLine(EstimatesHeader);
    }

    public string SamplesPath { get; }

    public string EstimatesPath { get; }

    /// <summary>Zapisuje średni kolor jednej twarzy z jednej klatki.</summary>
    public void WriteSample(
        double time, int face, (double R, double G, double B) color, double skinFraction,
        (int X, int Y, int Width, int Height) region)
    {
        var line = new StringBuilder(80);
        line.Append(time.ToString("F4", Inv)).Append(',').Append(face).Append(',')
            .Append(color.R.ToString("F4", Inv)).Append(',')
            .Append(color.G.ToString("F4", Inv)).Append(',')
            .Append(color.B.ToString("F4", Inv)).Append(',')
            .Append(skinFraction.ToString("F3", Inv)).Append(',')
            .Append(region.X).Append(',').Append(region.Y).Append(',')
            .Append(region.Width).Append(',').Append(region.Height);
        _samples.WriteLine(line.ToString());
    }

    /// <summary>Zapisuje wynik jednej próby estymacji dla jednej twarzy.</summary>
    public void WriteEstimate(
        double time, int face, string state, PulseResult? result, bool accepted, double? shownBpm, double fps,
        RidgeReading? ridge)
    {
        var line = new StringBuilder(96);
        line.Append(time.ToString("F3", Inv)).Append(',').Append(face).Append(',').Append(state).Append(',');
        if (result is not null)
        {
            line.Append(result.Bpm.ToString("F2", Inv)).Append(',')
                .Append(result.SnrDb.ToString("F2", Inv)).Append(',')
                .Append(result.ThresholdDb.ToString("F2", Inv)).Append(',')
                .Append(result.IsReliable ? '1' : '0').Append(',')
                .Append(accepted ? '1' : '0').Append(',');
        }
        else
        {
            line.Append(",,,,,");
        }
        line.Append(shownBpm?.ToString("F2", Inv)).Append(',')
            .Append(result?.WindowSeconds.ToString("F2", Inv)).Append(',')
            .Append(fps.ToString("F1", Inv)).Append(',')
            .Append(ridge?.Bpm.ToString("F2", Inv)).Append(',')
            .Append(ridge?.Strength.ToString("F2", Inv));
        _estimates.WriteLine(line.ToString());
    }

    /// <summary>Zrzuca bufory na dysk, żeby nagłe zamknięcie programu nie gubiło danych.</summary>
    public void Flush()
    {
        _samples.Flush();
        _estimates.Flush();
    }

    /// <summary>Zapisuje jedno zdanie podsumowania do pliku tekstowego obok plików CSV.</summary>
    public void WriteSummary(string summary)
    {
        string path = SamplesPath[..^"_samples.csv".Length] + "_summary.txt";
        File.WriteAllText(path, summary + Environment.NewLine, new UTF8Encoding(false));
    }

    public void Dispose()
    {
        _samples.Dispose();
        _estimates.Dispose();
    }
}
