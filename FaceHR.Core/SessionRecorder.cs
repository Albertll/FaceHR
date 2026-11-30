using System.Globalization;
using System.Text;

namespace FaceHR.Core;

/// <summary>
/// Zapisuje przebieg jednego pomiaru do dwóch plików CSV: surowe próbki koloru
/// z każdej klatki oraz kolejne estymacje tętna. Zapisywane są wyłącznie liczby,
/// bez obrazu z kamery. Nie jest bezpieczny wątkowo.
/// </summary>
public sealed class SessionRecorder : IDisposable
{
    /// <summary>Kolumny obecne od pierwszej wersji zapisu; starsze pliki mają tylko je.</summary>
    public const string SamplesBaseHeader =
        "time_s,r,g,b,skin_fraction,region_x,region_y,region_w,region_h";

    /// <summary>Pełny nagłówek: kolumny podstawowe i średni kolor każdej strefy twarzy.</summary>
    public static readonly string SamplesHeader =
        SamplesBaseHeader + string.Concat(FaceZones.Names.Select(name => $",{name}_r,{name}_g,{name}_b"));

    public const string EstimatesHeader =
        "time_s,state,bpm_raw,snr_db,threshold_db,reliable,accepted,bpm_shown,window_s,fps," +
        "resp_shown,resp_fused,resp_chroma,resp_amp,resp_freq,resp_motion,resp_quality,resp_calm,resp_agree," +
        "ridge_bpm,ridge_strength";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly StreamWriter _samples;
    private readonly StreamWriter _estimates;

    public SessionRecorder(string directory, DateTime startedAt)
    {
        Directory.CreateDirectory(directory);
        string stamp = startedAt.ToString("yyyy-MM-dd_HH-mm-ss", Inv);
        SamplesPath = Path.Combine(directory, $"{stamp}_samples.csv");
        EstimatesPath = Path.Combine(directory, $"{stamp}_estimates.csv");

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        _samples = new StreamWriter(SamplesPath, append: false, encoding);
        _estimates = new StreamWriter(EstimatesPath, append: false, encoding);
        _samples.WriteLine(SamplesHeader);
        _estimates.WriteLine(EstimatesHeader);
    }

    public string SamplesPath { get; }

    public string EstimatesPath { get; }

    /// <summary>Zapisuje jedną klatkę; kolor jest pusty, gdy skóry nie udało się zmierzyć.</summary>
    /// <param name="zones">
    /// Średni kolor kolejnych stref twarzy (kolejność jak w <see cref="FaceZones.Names"/>);
    /// null albo brakujące pozycje dają puste kolumny.
    /// </param>
    public void WriteSample(
        double time,
        (double R, double G, double B)? color,
        double skinFraction,
        (int X, int Y, int Width, int Height)? region,
        IReadOnlyList<(double R, double G, double B)?>? zones = null)
    {
        var line = new StringBuilder(96);
        line.Append(time.ToString("F4", Inv)).Append(',');
        if (color is { } c)
        {
            line.Append(c.R.ToString("F4", Inv)).Append(',')
                .Append(c.G.ToString("F4", Inv)).Append(',')
                .Append(c.B.ToString("F4", Inv)).Append(',');
        }
        else
        {
            line.Append(",,,");
        }
        line.Append(skinFraction.ToString("F3", Inv)).Append(',');
        if (region is { } r)
            line.Append(r.X).Append(',').Append(r.Y).Append(',').Append(r.Width).Append(',').Append(r.Height);
        else
            line.Append(",,,");

        for (int i = 0; i < FaceZones.Count; i++)
        {
            if (zones is not null && i < zones.Count && zones[i] is { } zone)
            {
                line.Append(',').Append(zone.R.ToString("F4", Inv))
                    .Append(',').Append(zone.G.ToString("F4", Inv))
                    .Append(',').Append(zone.B.ToString("F4", Inv));
            }
            else
            {
                line.Append(",,,");
            }
        }
        _samples.WriteLine(line.ToString());
    }

    /// <summary>Zapisuje wynik jednej próby estymacji (także nieudanej — wtedy pola wyniku są puste).</summary>
    /// <param name="shownBreaths">Pokazywana częstość oddechu albo null.</param>
    /// <param name="respiration">Ostatnia surowa estymacja oddechu (wszystkie metody) albo null.</param>
    /// <param name="ridge">Ostatni odczyt ze śledzenia tętna albo null.</param>
    public void WriteEstimate(
        double time,
        string state,
        PulseResult? result,
        bool accepted,
        double? shownBpm,
        double fps,
        double? shownBreaths = null,
        RespirationResult? respiration = null,
        RidgeReading? ridge = null)
    {
        var line = new StringBuilder(96);
        line.Append(time.ToString("F3", Inv)).Append(',').Append(state).Append(',');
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
            .Append(shownBreaths?.ToString("F1", Inv)).Append(',')
            .Append(respiration?.BreathsPerMinute?.ToString("F1", Inv)).Append(',')
            .Append(respiration?.Chrominance?.ToString("F1", Inv)).Append(',')
            .Append(respiration?.Amplitude?.ToString("F1", Inv)).Append(',')
            .Append(respiration?.Frequency?.ToString("F1", Inv)).Append(',')
            .Append(respiration?.Motion?.ToString("F1", Inv)).Append(',')
            .Append(respiration?.Quality.ToString("F2", Inv)).Append(',')
            .Append(respiration is null ? "" : respiration.Calm ? "1" : "0").Append(',')
            .Append(respiration?.Agreeing.ToString(Inv)).Append(',')
            .Append(ridge?.Bpm.ToString("F2", Inv)).Append(',')
            .Append(ridge?.Strength.ToString("F2", Inv));
        _estimates.WriteLine(line.ToString());

        // Estymacje są rzadkie (2 na sekundę), więc zapis na dysk przy każdej nic nie kosztuje,
        // a nagłe zamknięcie programu nie gubi danych.
        _samples.Flush();
        _estimates.Flush();
    }

    /// <summary>Zapisuje podsumowanie pomiaru do osobnego pliku tekstowego obok plików CSV.</summary>
    public void WriteSummary(SessionSummary summary)
    {
        string path = SamplesPath[..^"_samples.csv".Length] + "_summary.txt";
        File.WriteAllText(path, summary.Describe() + Environment.NewLine, new UTF8Encoding(false));
    }

    public void Dispose()
    {
        _samples.Dispose();
        _estimates.Dispose();
    }
}
