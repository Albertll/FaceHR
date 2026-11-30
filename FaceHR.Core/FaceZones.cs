namespace FaceHR.Core;

/// <summary>
/// Dodatkowe obszary twarzy mierzone osobno, obok głównego pomiaru. Służą do porównań na
/// nagraniach i do diagnostyki; pokazywany wynik liczy się wyłącznie z głównego obszaru.
/// </summary>
public static class FaceZones
{
    /// <summary>Numery obszarów porównawczych (pierwsze trzy to czoło i policzki).</summary>
    public const int Wide = 3, Around = 4, Tight = 5, Coarse = 6, Anchored = 7;

    /// <summary>
    /// Nazwy obszarów; „l” i „r” to lewa i prawa strona obrazu. Od czwartego w górę są to warianty
    /// głównego obszaru pomiaru (70% szerokości twarzy), zapisywane, żeby sprawdzić, który daje
    /// najlepszy sygnał:
    /// „wide” — cała twarz niemal od krawędzi do krawędzi;
    /// „around” — także otoczenie twarzy (uszy, szyja), tylko piksele w odcieniu mierzonej skóry;
    /// „tight” — główny obszar ze ściślejszą maską, która zostawia tylko piksele najbliższe
    /// typowemu odcieniowi i jasności skóry (bez oczu, brwi, zarostu, cieni i odblasków);
    /// „coarse” — to samo co „tight”, ale maska liczona na obrazie pomniejszonym czterokrotnie,
    /// żeby szum pojedynczych pikseli nie przerzucał ich co klatkę przez próg maski;
    /// „anchored” — obszar wyznaczony z punktów twarzy (oczy, usta) zamiast z ramki detektora.
    /// Ostatniego nie zwraca <see cref="Split"/>: wymaga punktów twarzy, które zna tylko detektor.
    /// </summary>
    public static readonly IReadOnlyList<string> Names =
        ["forehead", "cheek_l", "cheek_r", "wide", "around", "tight", "coarse", "anchored"];

    public static int Count => Names.Count;

    /// <summary>Ile obszarów zwraca <see cref="Split"/> (wszystkie poza „anchored”).</summary>
    public const int SplitCount = 7;

    /// <summary>
    /// Ile pierwszych obszarów to małe, rozłączne strefy (czoło i policzki), z których liczona
    /// jest „zgodność stref”. Większe obszary do nich nie należą, bo zawierają pozostałe.
    /// </summary>
    public const int SeparateZoneCount = 3;

    /// <summary>
    /// Najmniejszy udział pikseli w odcieniu skóry, przy którym obszar „tylko skóra” daje pomiar.
    /// Niski, bo taki obszar celowo odrzuca dużą część pikseli.
    /// </summary>
    public const double SkinOnlyMinFraction = 0.05;

    /// <summary>Połowa szerokości zakresu barwy dla ścisłej maski (zwykła maska: 15).</summary>
    public const double TightToneRange = 7;

    /// <summary>
    /// Dopuszczalne odchylenie jasności piksela od średniej jasności skóry w ścisłej masce (±25%).
    /// Sama barwa nie wystarcza: brwi, rzęsy, źrenice i zarost mają barwę zbliżoną do skóry
    /// (w nagraniach zakres ±7 przyjmował 98% obszaru), ale są od niej wyraźnie ciemniejsze.
    /// </summary>
    public const double TightLumaBand = 0.25;

    /// <summary>Ile razy pomniejszany jest obraz przed wyznaczeniem maski w obszarze „coarse”.</summary>
    public const int CoarseMaskScale = 4;

    /// <summary>
    /// Czy z obszaru wolno brać tylko piksele w odcieniu skóry — bez awaryjnej średniej z całości,
    /// która objęłaby tło (otoczenie twarzy) albo zniweczyła sens ścisłej maski.
    /// </summary>
    public static bool IsSkinOnly(int index) => index is Around or Tight or Coarse;

    /// <summary>Połowa szerokości zakresu barwy uznawanej w danym obszarze za skórę.</summary>
    public static double ToneRange(int index) => index is Tight or Coarse ? TightToneRange : SkinTone.DefaultRange;

    /// <summary>Dopuszczalne odchylenie jasności od średniej skóry w danym obszarze; 0 = bez ograniczenia.</summary>
    public static double LumaBand(int index) => index is Tight or Coarse ? TightLumaBand : 0;

    /// <summary>Ile razy pomniejszyć obraz przed wyznaczeniem maski w danym obszarze; 1 = pełna rozdzielczość.</summary>
    public static int MaskScale(int index) => index == Coarse ? CoarseMaskScale : 1;

    /// <summary>
    /// Wyznacza obszary z prostokąta twarzy (współrzędne obrazu ustawionego pionowo) —
    /// pierwsze <see cref="SplitCount"/> pozycji z <see cref="Names"/>.
    /// </summary>
    public static PixelRect[] Split(PixelRect face)
    {
        return
        [
            Part(0.25, 0.03, 0.75, 0.22),
            Part(0.12, 0.48, 0.40, 0.72),
            Part(0.60, 0.48, 0.88, 0.72),
            Part(0.04, 0.03, 0.96, 0.80),
            Part(-0.15, -0.10, 1.15, 1.30),
            // Ten sam prostokąt co główny obszar pomiaru (dwie wersje maski).
            Part(0.15, 0.05, 0.85, 0.75),
            Part(0.15, 0.05, 0.85, 0.75),
        ];

        PixelRect Part(double x0, double y0, double x1, double y1) => new(
            face.Left + (int)(face.Width * x0),
            face.Top + (int)(face.Height * y0),
            face.Left + (int)(face.Width * x1),
            face.Top + (int)(face.Height * y1));
    }
}
