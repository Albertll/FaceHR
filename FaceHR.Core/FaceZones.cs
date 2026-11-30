namespace FaceHR.Core;

/// <summary>
/// Podział twarzy na strefy mierzone osobno (czoło i dwa policzki). Na razie strefy są
/// tylko zapisywane obok głównego pomiaru — służą do sprawdzenia na nagraniach, czy
/// łączenie stref daje lepszy wynik przy ruchu i bocznym świetle.
/// </summary>
public static class FaceZones
{
    /// <summary>Nazwy stref w kolejności zwracanej przez <see cref="Split"/>; „l” i „r” to lewa i prawa strona obrazu.</summary>
    public static readonly IReadOnlyList<string> Names = ["forehead", "cheek_l", "cheek_r"];

    public static int Count => Names.Count;

    /// <summary>Wyznacza strefy z prostokąta twarzy (współrzędne obrazu ustawionego pionowo).</summary>
    public static PixelRect[] Split(PixelRect face)
    {
        return
        [
            Part(0.25, 0.03, 0.75, 0.22),
            Part(0.12, 0.48, 0.40, 0.72),
            Part(0.60, 0.48, 0.88, 0.72),
        ];

        PixelRect Part(double x0, double y0, double x1, double y1) => new(
            face.Left + (int)(face.Width * x0),
            face.Top + (int)(face.Height * y0),
            face.Left + (int)(face.Width * x1),
            face.Top + (int)(face.Height * y1));
    }
}
