using System.Globalization;
using Android.Media;
using Android.Util;
using FaceHR.Core;

namespace FaceHR.Mobile;

/// <summary>
/// Nagrywa dźwięk z mikrofonu w osobnym wątku i przekazuje go do pomiaru tętna z tonów serca.
/// Dźwięk nie jest nigdzie zapisywany; na dysk (opcjonalnie) trafia tylko obwiednia głośności
/// w paśmie 25–150 Hz, z której nie da się odtworzyć mowy.
/// </summary>
internal sealed class SoundCapture
{
    private const string Tag = "FaceHR";
    private const int SampleRate = 44100;

    private readonly string _logDirectory;
    private readonly Action<SoundStatus> _onStatus;
    private readonly Action<string> _onError;
    private Thread? _thread;
    private volatile bool _running;

    public SoundCapture(string logDirectory, Action<SoundStatus> onStatus, Action<string> onError)
    {
        _logDirectory = logDirectory;
        _onStatus = onStatus;
        _onError = onError;
    }

    /// <summary>Czy obwiednia i odczyty mają być zapisywane do pliku (ustawiane przed startem).</summary>
    public bool Recording { get; set; } = true;

    /// <summary>Pomiar po wysiłku: tętno może przekraczać 120/min (ustawiane przed startem).</summary>
    public bool AllowHighRates { get; set; }

    public bool IsRunning => _running;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "FaceHR sound" };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(1500);
        _thread = null;
    }

    private void Run()
    {
        AudioRecord? record = null;
        StreamWriter? envelopeLog = null, estimateLog = null;
        try
        {
            int minBuffer = AudioRecord.GetMinBufferSize(SampleRate, ChannelIn.Mono, Android.Media.Encoding.Pcm16bit);
            record = Open(Math.Max(minBuffer, SampleRate / 2 * 2));
            if (record is null)
            {
                _onError("Nie udało się uruchomić mikrofonu.");
                return;
            }

            var measurement = new SoundMeasurement(SampleRate, AllowHighRates);
            var pending = new List<double>();
            if (Recording)
            {
                Directory.CreateDirectory(_logDirectory);
                string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
                envelopeLog = new StreamWriter(System.IO.Path.Combine(_logDirectory, $"{stamp}_sound_envelope.csv"));
                envelopeLog.WriteLine("index,envelope");
                estimateLog = new StreamWriter(System.IO.Path.Combine(_logDirectory, $"{stamp}_sound_estimates.csv"));
                estimateLog.WriteLine("time_s,state,bpm_raw,strength,reliable,bpm_shown,level");
                measurement.EnvelopeLog = pending;
            }

            record.StartRecording();
            var buffer = new short[SampleRate / 10];
            long envelopeIndex = 0;
            while (_running)
            {
                int read = record.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    if (read < 0) { _onError("Mikrofon przestał dostarczać dźwięk."); return; }
                    continue;
                }

                SoundStatus? status = measurement.Add(buffer.AsSpan(0, read));
                if (envelopeLog is not null)
                {
                    foreach (double value in pending)
                        envelopeLog.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{envelopeIndex++},{value:E4}"));
                    pending.Clear();
                }
                if (status is null) continue;

                if (estimateLog is not null)
                {
                    estimateLog.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{measurement.Time:F2},{status.State},{status.Result?.Bpm:F2},{status.Result?.Strength:F3},{(status.Result is null ? "" : status.Result.IsReliable ? "1" : "0")},{status.Bpm:F2},{status.Level:E3}"));
                    estimateLog.Flush();
                    envelopeLog!.Flush();
                }
                _onStatus(status);
            }
        }
        catch (Exception ex)
        {
            Log.Error(Tag, "Błąd nagrywania dźwięku: " + ex);
            _onError("Błąd mikrofonu: " + ex.Message);
        }
        finally
        {
            _running = false;
            try
            {
                if (record is not null)
                {
                    if (record.RecordingState == RecordState.Recording) record.Stop();
                    record.Release();
                }
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "Zamykanie mikrofonu: " + ex.Message);
            }
            envelopeLog?.Dispose();
            estimateLog?.Dispose();
        }
    }

    /// <summary>
    /// Otwiera mikrofon możliwie bez obróbki: systemowe odszumianie i automatyka głośności
    /// wycinają właśnie te niskie częstotliwości, w których słychać serce.
    /// </summary>
    private static AudioRecord? Open(int bufferSize)
    {
        foreach (AudioSource source in new[] { AudioSource.Unprocessed, AudioSource.VoiceRecognition, AudioSource.Mic })
        {
            try
            {
                var record = new AudioRecord(source, SampleRate, ChannelIn.Mono, Android.Media.Encoding.Pcm16bit, bufferSize);
                if (record.State == State.Initialized)
                {
                    Log.Info(Tag, "Mikrofon otwarty, źródło: " + source);
                    return record;
                }
                record.Release();
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"Źródło dźwięku {source} niedostępne: {ex.Message}");
            }
        }
        return null;
    }
}
