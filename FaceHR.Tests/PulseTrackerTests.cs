using FaceHR.Core;

namespace FaceHR.Tests;

public class PulseTrackerTests
{
    private const double Threshold = 1.8;

    private static PulseResult Reading(double bpm, double snrDb) =>
        new(bpm, snrDb, 0.5, snrDb >= Threshold, 30, [], 12, Threshold);

    /// <summary>Tracker po trzech wyraźnych odczytach 72/min, czas kończy się na 1,0 s.</summary>
    private static PulseTracker Locked()
    {
        var tracker = new PulseTracker();
        for (int i = 0; i < 3; i++) Assert.True(tracker.Update(i * 0.5, Reading(72, 5)));
        Assert.Equal(72, tracker.Bpm);
        return tracker;
    }

    [Fact]
    public void Wynik_pojawia_sie_po_trzech_wyraznych_odczytach()
    {
        var tracker = new PulseTracker();

        tracker.Update(0.0, Reading(71, 5));
        tracker.Update(0.5, Reading(73, 5));
        Assert.Null(tracker.Bpm);

        tracker.Update(1.0, Reading(72, 5));
        Assert.Equal(72, tracker.Bpm);
    }

    [Fact]
    public void Slaby_odczyt_bez_zlapanego_pulsu_jest_odrzucany()
    {
        var tracker = new PulseTracker();

        Assert.False(tracker.Update(0, Reading(72, Threshold - 1)));
        Assert.Null(tracker.Bpm);
    }

    [Fact]
    public void Slabszy_odczyt_zgodny_z_pokazywanym_tetnem_jest_przyjmowany()
    {
        PulseTracker tracker = Locked();

        Assert.True(tracker.Update(1.5, Reading(76, Threshold - 2.5)));
    }

    [Fact]
    public void Slabszy_odczyt_daleko_od_pokazywanego_tetna_jest_odrzucany()
    {
        PulseTracker tracker = Locked();

        Assert.False(tracker.Update(1.5, Reading(95, Threshold - 2.5)));
        Assert.Equal(72, tracker.Bpm);
    }

    [Fact]
    public void Bardzo_slaby_odczyt_jest_odrzucany_nawet_gdy_zgodny()
    {
        PulseTracker tracker = Locked();

        Assert.False(tracker.Update(1.5, Reading(72, Threshold - 3.5)));
    }

    [Fact]
    public void Wyrazny_odczyt_jest_przyjmowany_nawet_daleko_od_pokazywanego_tetna()
    {
        // Tętno może się naprawdę zmienić — wyraźny sygnał zawsze wygrywa.
        PulseTracker tracker = Locked();

        Assert.True(tracker.Update(1.5, Reading(110, 6)));
    }

    [Fact]
    public void Wynik_znika_po_pieciu_sekundach_bez_przyjetego_odczytu()
    {
        PulseTracker tracker = Locked();

        tracker.Update(5.5, Reading(120, -3));
        Assert.Equal(72, tracker.Bpm);

        tracker.Update(6.5, null);
        Assert.Null(tracker.Bpm);
    }

    [Fact]
    public void Reset_usuwa_zlapany_puls()
    {
        PulseTracker tracker = Locked();

        tracker.Reset();

        Assert.Null(tracker.Bpm);
        Assert.False(tracker.Update(2, Reading(72, Threshold - 1)));
    }
}
