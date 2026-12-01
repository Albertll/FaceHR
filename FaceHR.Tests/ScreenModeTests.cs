using FaceHR.App;
using FaceHR.App.Vision;
using FaceHR.Core;
using OpenCvSharp;

namespace FaceHR.Tests;

/// <summary>Testy trybu „Ekran”: śledzenie wielu twarzy i osobny pomiar dla każdej.</summary>
public class ScreenModeTests
{
    [Fact]
    public void Twarz_zachowuje_numer_gdy_przesuwa_sie_powoli()
    {
        var tracks = new FaceTrackSet();
        FaceBox[] start = [new FaceBox(100, 100, 80, 100), new FaceBox(400, 120, 90, 110)];
        // Pojedyncze wykrycie to jeszcze nie twarz; numer pojawia się po drugim.
        tracks.Update(0.0, start);
        Assert.Empty(tracks.Tracks);
        tracks.Update(0.1, start);
        int left = tracks.Tracks.Single(t => t.Box.X < 200).Id, right = tracks.Tracks.Single(t => t.Box.X > 200).Id;
        Assert.NotEqual(left, right);

        // Kolejność wykryć się odwraca, a obie twarze przesuwają się o kilka pikseli.
        for (int i = 1; i <= 20; i++)
            tracks.Update(0.1 + 0.15 * i, [new FaceBox(400 + 2 * i, 120, 90, 110), new FaceBox(100 + 3 * i, 100 + i, 80, 100)]);

        Assert.Equal(2, tracks.Tracks.Count);
        // Ramka idzie za twarzą, wygładzona — jest blisko ostatniego wykrycia (160 i 440).
        Assert.InRange(tracks.Tracks.Single(t => t.Id == left).Box.X, 150, 160);
        Assert.InRange(tracks.Tracks.Single(t => t.Id == right).Box.X, 432, 440);
        Assert.Equal(2, tracks.TotalSeen);
    }

    [Fact]
    public void Twarz_chwilowo_niewykrywana_zachowuje_numer_a_po_dluzszej_przerwie_znika()
    {
        var tracks = new FaceTrackSet(lostAfterSeconds: 4.0);
        var a = new FaceBox(100, 100, 80, 100);
        var b = new FaceBox(340, 100, 80, 100);
        tracks.Update(0.0, [a]);
        tracks.Update(0.25, [a]);
        int first = Assert.Single(tracks.Tracks).Id;

        // Wykrycie o trzy szerokości twarzy dalej to ktoś inny (po potwierdzeniu).
        tracks.Update(0.5, [a, b]);
        Assert.Single(tracks.Tracks);
        tracks.Update(0.75, [a, b]);
        Assert.Equal(2, tracks.Tracks.Count);
        int second = tracks.Tracks.Single(t => t.Id != first).Id;

        // Pierwsza twarz znika na ponad 2 s (ktoś się odwrócił): jest podtrzymywana w miejscu...
        for (double t = 1.0; t < 2.9; t += 0.25)
        {
            tracks.Update(t, [b]);
            Assert.Equal(2, tracks.Tracks.Count);
        }
        // ...a gdy wraca, lekko przesunięta, ma ten sam numer i ramka od razu trafia na nią.
        tracks.Update(3.0, [new FaceBox(112, 106, 80, 100), b]);
        FaceTrack back = tracks.Tracks.Single(t => t.Id == first);
        Assert.Equal((112.0, 106.0), (back.Box.X, back.Box.Y));
        Assert.Equal(3.0, back.LastSeen);

        // Po ponad 4 s bez wykrycia przestaje być śledzona.
        for (double t = 3.25; t < 7.3; t += 0.25) tracks.Update(t, [b]);
        Assert.Equal(second, Assert.Single(tracks.Tracks).Id);
        Assert.Equal(2, tracks.TotalSeen);
    }

    [Fact]
    public void Przypadkowe_i_niepewne_wykrycia_nie_zakladaja_twarzy_ale_niepewne_ja_podtrzymuja()
    {
        var tracks = new FaceTrackSet(newTrackScore: 0.8);

        // Jedno wykrycie bez powtórzenia przepada i nie zużywa numeru.
        tracks.Update(0.0, [new FaceBox(600, 300, 70, 90)]);
        for (double t = 0.25; t < 1.6; t += 0.25) tracks.Update(t, []);
        Assert.Empty(tracks.Tracks);
        Assert.Equal(0, tracks.TotalSeen);

        // Wykrycie o niskiej pewności nie założy twarzy, choćby się powtarzało.
        var weak = new FaceBox(100, 100, 80, 100, Score: 0.6);
        for (double t = 2.0; t < 3.1; t += 0.25) tracks.Update(t, [weak]);
        Assert.Empty(tracks.Tracks);

        // Pewne — założy; a potem do podtrzymania wystarczają już niepewne.
        var strong = weak with { Score = 0.9 };
        tracks.Update(3.25, [strong]);
        tracks.Update(3.5, [strong]);
        int id = Assert.Single(tracks.Tracks).Id;
        for (double t = 3.75; t < 12; t += 0.25) tracks.Update(t, [weak]);
        Assert.Equal(id, Assert.Single(tracks.Tracks).Id);
        Assert.Equal(1, tracks.TotalSeen);
    }

    [Fact]
    public void Wykrycie_nachodzace_na_twarz_nalezy_do_niej_mimo_duzej_zmiany_rozmiaru()
    {
        var tracks = new FaceTrackSet();
        var box = new FaceBox(100, 100, 80, 100);
        tracks.Update(0.0, [box]);
        tracks.Update(0.25, [box]);
        int id = Assert.Single(tracks.Tracks).Id;

        // Nagłe przybliżenie: twarz ponad dwa razy większa, ale w tym samym miejscu.
        var zoomed = new FaceBox(60, 50, 170, 210);
        tracks.Update(0.5, [zoomed]);
        tracks.Update(0.75, [zoomed]);

        FaceTrack only = Assert.Single(tracks.Tracks);
        Assert.Equal(id, only.Id);
        Assert.Equal(170, only.Box.Width, 3);
        Assert.Equal(1, tracks.TotalSeen);
    }

    [Fact]
    public void Przy_nadmiarze_twarzy_sledzone_sa_najwieksze()
    {
        var tracks = new FaceTrackSet(maxFaces: 2);
        FaceBox[] faces = [new FaceBox(0, 0, 50, 60), new FaceBox(200, 0, 120, 150), new FaceBox(400, 0, 90, 110)];
        tracks.Update(0, faces);
        tracks.Update(0.25, faces);

        Assert.Equal(2, tracks.Tracks.Count);
        Assert.Equal([120.0, 90.0], tracks.Tracks.Select(t => t.Box.Width).OrderDescending());
    }

    [Fact]
    public void Staly_kolor_to_nieruchomy_obraz_a_zmienny_zywy()
    {
        var still = new StillImageGuard();
        var live = new StillImageGuard();
        var random = new Random(3);
        ImageMotion stillResult = ImageMotion.Unknown, liveResult = ImageMotion.Unknown;
        for (int i = 0; i < 75; i++)
        {
            double t = i / 30.0;
            stillResult = still.Add(t, 180, 130, 110);
            liveResult = live.Add(t, 180 + 0.2 * random.NextDouble(), 130 + 0.2 * random.NextDouble(), 110);
            // Przez pierwsze półtorej sekundy nie da się jeszcze nic powiedzieć.
            if (t < 1.4) Assert.Equal(ImageMotion.Unknown, stillResult);
        }

        Assert.Equal(ImageMotion.Still, stillResult);
        Assert.Equal(ImageMotion.Live, liveResult);

        // Film ruszył: wystarczy jedna zmieniona klatka w ostatnich 2 s.
        Assert.Equal(ImageMotion.Live, still.Add(2.5, 180.4, 130, 110));
    }

    [Fact]
    public void Zapis_wielu_twarzy_da_sie_wczytac_osobno_dla_kazdej()
    {
        string directory = Path.Combine(Path.GetTempPath(), "facehr-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path;
            using (var recorder = new FaceSetRecorder(directory, new DateTime(2026, 12, 1, 10, 0, 0)))
            {
                path = recorder.SamplesPath;
                recorder.WriteSample(0.0, 1, (180, 130, 110), 0.9, (10, 20, 30, 40));
                recorder.WriteSample(0.0, 4, (170, 120, 100), 0.8, (200, 20, 30, 40));
                recorder.WriteSample(0.033, 1, (180.5, 130.25, 110), 0.9, (10, 20, 30, 40));
                recorder.WriteEstimate(0.5, 1, "Collecting", null, false, null, 30, null);
                recorder.WriteSummary("Podsumowanie.");
            }

            Assert.EndsWith("2026-12-01_10-00-00_screen_samples.csv", path);
            SortedDictionary<int, List<RgbSample>> faces = SessionLog.ReadFaceSamples(path);
            Assert.Equal([1, 4], faces.Keys);
            Assert.Equal(2, faces[1].Count);
            Assert.Equal(new RgbSample(0.033, 180.5, 130.25, 110), faces[1][1]);
            Assert.Equal(new RgbSample(0.0, 170, 120, 100), faces[4][0]);

            string[] estimates = File.ReadAllLines(path.Replace("_samples.csv", "_estimates.csv"));
            Assert.Equal(FaceSetRecorder.EstimatesHeader, estimates[0]);
            Assert.Equal(FaceSetRecorder.EstimatesHeader.Split(',').Length, estimates[1].Split(',').Length);
            Assert.True(File.Exists(path.Replace("_samples.csv", "_summary.txt")));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Kazda_twarz_ma_wlasne_tetno_a_nieruchomy_obraz_zadnego()
    {
        // Dwie „twarze” z różnym pulsem i trzecia, która jest zdjęciem: jej piksele się nie zmieniają.
        var boxes = new[] { new Rect(60, 80, 240, 300), new Rect(400, 100, 240, 300), new Rect(720, 250, 180, 220) };
        double[] bpm = [66, 84];
        using var pipeline = new MultiFacePipeline(
            _ => boxes.Select(b => new FaceBox(b.X, b.Y, b.Width, b.Height)).ToArray());
        using var clean = new Mat(540, 960, MatType.CV_32FC3);
        using var noise = new Mat(540, 960, MatType.CV_32FC3);
        using var frame = new Mat();

        MultiFaceStatus? status = null;
        for (int i = 0; i < 24 * 30; i++)
        {
            double t = i / 30.0;
            double light = 1 + 0.04 * Math.Sin(2 * Math.PI * 0.1 * t);
            clean.SetTo(new Scalar(60, 60, 60));
            for (int f = 0; f < bpm.Length; f++)
            {
                double pulse = 0.004 * Math.Sin(2 * Math.PI * bpm[f] / 60 * t);
                using var area = new Mat(clean, boxes[f]);
                area.SetTo(new Scalar(
                    110 * light * (1 + 0.53 * pulse),
                    130 * light * (1 + 0.77 * pulse),
                    180 * light * (1 + 0.33 * pulse)));
            }
            Cv2.Randn(noise, Scalar.All(0), Scalar.All(2));
            Cv2.Add(clean, noise, clean);
            clean.ConvertTo(frame, MatType.CV_8UC3);
            using (var photo = new Mat(frame, boxes[2]))
                photo.SetTo(new Scalar(110, 130, 180));

            status = pipeline.Process(frame, t);
        }

        Assert.NotNull(status);
        Assert.Equal(3, status.Faces.Count);
        Assert.Equal((960, 540), (status.Width, status.Height));
        Assert.InRange(status.Fps, 29, 31);

        for (int f = 0; f < bpm.Length; f++)
        {
            FaceReading face = status.Faces[f];
            Assert.Equal(boxes[f], face.Box);
            Assert.Equal(ImageMotion.Live, face.Motion);
            Assert.Equal(MeasurementState.Measuring, face.State);
            Assert.NotNull(face.Bpm);
            Assert.InRange(face.Bpm.Value, bpm[f] - 2, bpm[f] + 2);
            Assert.Equal($"♥ {bpm[f]:0}/min", FaceOverlay.LabelText(face));
        }

        FaceReading still = status.Faces[2];
        Assert.Equal(ImageMotion.Still, still.Motion);
        Assert.False(still.IsMeasured);
        Assert.Null(still.Bpm);
        Assert.Null(FaceOverlay.LabelText(still));

        Assert.Equal(
            "Pomiar z ekranu 24 s. Wykryte twarze: 3, z pewnym odczytem tętna: 2.", pipeline.Describe());
    }

    [Fact]
    public void Pomiar_tylko_ze_sledzenia_nie_pokazuje_liczby_przed_zebraniem_sciezki()
    {
        var plain = new MeasurementSession(measureRespiration: false);
        var strict = new MeasurementSession(
            measureRespiration: false,
            ridgeOptions: new PulseRidgeOptions { ConfidentStrength = MultiFacePipeline.ConfidentStrength },
            ridgeOnly: true);
        var random = new Random(11);
        double? plainFirst = null, strictFirst = null;
        double previousMissing = double.MaxValue;
        SessionStatus? last = null;

        for (int i = 0; i < 26 * 30; i++)
        {
            double t = i / 30.0;
            double pulse = 0.004 * Math.Sin(2 * Math.PI * 72 / 60 * t);
            var color = (
                180 * (1 + 0.33 * pulse) + 0.02 * (random.NextDouble() - 0.5),
                130 * (1 + 0.77 * pulse) + 0.02 * (random.NextDouble() - 0.5),
                110 * (1 + 0.53 * pulse) + 0.02 * (random.NextDouble() - 0.5));
            SessionStatus a = plain.Process(t, color);
            last = strict.Process(t, color);
            if (a.State == MeasurementState.Measuring) plainFirst ??= t;
            if (last.State == MeasurementState.Measuring) strictFirst ??= t;

            if (strictFirst is null)
            {
                // Do pierwszego odczytu: zbieranie danych, bez liczby, a czas do odczytu tylko maleje.
                Assert.Equal(MeasurementState.Collecting, last.State);
                Assert.Null(last.Bpm);
                Assert.True(last.SecondsToFirstReading <= previousMissing + 1e-9);
                previousMissing = last.SecondsToFirstReading;
            }
        }

        Assert.NotNull(plainFirst);
        Assert.NotNull(strictFirst);
        // Zwykły pomiar pokazuje liczbę z pojedynczych okien; ostrzejszy czeka ok. 10 s na ścieżkę.
        Assert.InRange(strictFirst.Value - plainFirst.Value, 8, 12);
        Assert.Equal(MeasurementState.Measuring, last!.State);
        Assert.InRange(last.Bpm!.Value, 70, 74);
        Assert.True(last.Ridge!.Strength >= MultiFacePipeline.ConfidentStrength);
    }

    [Fact]
    public void Za_male_twarze_sa_pomijane_a_pomiar_znika_razem_z_twarza()
    {
        IReadOnlyList<FaceBox> detections =
            [new FaceBox(100, 100, 200, 240), new FaceBox(500, 100, MultiFacePipeline.MinFaceWidth - 8, 50)];
        using var pipeline = new MultiFacePipeline(_ => detections);
        using var frame = new Mat(540, 960, MatType.CV_8UC3, new Scalar(110, 130, 180));

        // Pierwsze wykrycie to jeszcze nie twarz; po drugim (ćwierć sekundy później) już tak.
        MultiFaceStatus status = pipeline.Process(frame, 0);
        Assert.Empty(status.Faces);
        for (int i = 1; i <= 12; i++) status = pipeline.Process(frame, i / 30.0);
        FaceReading only = Assert.Single(status.Faces);
        Assert.Equal(200, only.Box.Width);
        Assert.Equal(ImageMotion.Unknown, only.Motion);
        Assert.True(only.IsVisible);
        Assert.Null(FaceOverlay.LabelText(only));

        // Twarz przestaje być wykrywana: przez kilka sekund pomiar jest podtrzymywany
        // w ostatnim położeniu, ale ramka znika już po sekundzie.
        detections = [];
        for (int i = 13; i <= 75; i++) status = pipeline.Process(frame, i / 30.0);
        only = Assert.Single(status.Faces);
        Assert.False(only.IsVisible);
        Assert.InRange(only.SecondsUnseen, 1.9, 2.4);
        Assert.NotNull(only.Sample);

        // Po ponad 4 s bez wykrycia nie ma już czego mierzyć.
        for (int i = 76; i <= 150; i++) status = pipeline.Process(frame, i / 30.0);
        Assert.Empty(status.Faces);
        Assert.Equal("Pomiar z ekranu 5 s. Wykryte twarze: 1, z pewnym odczytem tętna: 0.", pipeline.Describe());
    }

    [Fact]
    public void Podpis_przy_ramce_zalezy_od_stanu_pomiaru()
    {
        FaceReading Reading(MeasurementState state, double? bpm, double missing = 0, ImageMotion motion = ImageMotion.Live) =>
            new(1, new Rect(0, 0, 100, 120), motion, state, bpm, missing, null, null, (180, 130, 110),
                new Rect(15, 6, 70, 84), 0.9, false, false);

        Assert.Equal("♥ 72/min", FaceOverlay.LabelText(Reading(MeasurementState.Measuring, 71.6)));
        Assert.Equal("pomiar… 8 s", FaceOverlay.LabelText(Reading(MeasurementState.Collecting, null, 7.3)));
        Assert.Equal("♥ 65?", FaceOverlay.LabelText(Reading(MeasurementState.WeakSignal, 65.2)));
        Assert.Equal("słaby sygnał", FaceOverlay.LabelText(Reading(MeasurementState.WeakSignal, null)));

        // Słaby sygnał, ale śledzenie coś wskazuje: wartość niepewna, ze znakiem zapytania.
        FaceReading uncertain = Reading(MeasurementState.WeakSignal, null) with { Ridge = new RidgeReading(77.4, 6.1, false, 3) };
        Assert.Null(uncertain.Bpm);
        Assert.Equal(77.4, uncertain.DisplayBpm);
        Assert.Equal("♥ 77?", FaceOverlay.LabelText(uncertain));

        // Trzy poziomy zaufania, od których zależy kolor: pewny, niepewny (ścieżka wystarczyłaby
        // przy kamerze albo podtrzymana ostatnia pewna wartość) i bardzo słaby.
        Assert.Equal(ReadingTrust.Confident, Reading(MeasurementState.Measuring, 72).Trust);
        Assert.Equal(ReadingTrust.Uncertain, uncertain.Trust);
        Assert.Equal(ReadingTrust.Uncertain, Reading(MeasurementState.WeakSignal, 65.2).Trust);
        Assert.Equal(
            ReadingTrust.VeryWeak,
            (uncertain with { Ridge = new RidgeReading(77.4, MultiFacePipeline.UncertainStrength - 0.1, false, 3) }).Trust);
        Assert.Equal(ReadingTrust.None, Reading(MeasurementState.Collecting, null, 7).Trust);
        Assert.Equal(ReadingTrust.None, Reading(MeasurementState.WeakSignal, null).Trust);
        // Pewny odczyt ma pierwszeństwo, a nieruchomy obraz nie pokazuje niczego.
        Assert.Equal(72, (Reading(MeasurementState.Measuring, 72) with { Ridge = new RidgeReading(80, 12, true, 3) }).DisplayBpm);
        Assert.Null((uncertain with { Motion = ImageMotion.Still }).DisplayBpm);
        Assert.Null(FaceOverlay.LabelText(Reading(MeasurementState.NoFace, null)));
        Assert.Null(FaceOverlay.LabelText(Reading(MeasurementState.Measuring, 72, motion: ImageMotion.Still)));
    }
}
