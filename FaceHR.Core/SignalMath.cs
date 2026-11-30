namespace FaceHR.Core;

/// <summary>Operacje na sygnałach używane przez estymator tętna.</summary>
public static class SignalMath
{
    /// <summary>
    /// Algorytm POS (Plane-Orthogonal-to-Skin, Wang i in. 2017). Rzutuje znormalizowany
    /// kolor na płaszczyznę prostopadłą do odcienia skóry, dzięki czemu wspólne dla
    /// wszystkich kanałów zmiany jasności (ruch, światło) znoszą się, a puls zostaje.
    /// Każdy krótki odcinek jest przed złożeniem sprowadzany do tej samej siły: ruch głowy
    /// daje zakłócenie wielokrotnie silniejsze od pulsu i bez tego jedna sekunda ruchu
    /// zagłuszałaby całe okno analizy aż do chwili, gdy z niego wypadnie.
    /// </summary>
    /// <param name="equalizeSegments">
    /// Czy wyrównywać siłę odcinków (domyślnie tak). Pomiar oddechu wyłącza to,
    /// bo potrzebuje prawdziwej amplitudy pulsu, która zmienia się w rytm oddechu.
    /// </param>
    public static double[] Pos(double[] r, double[] g, double[] b, double sampleRate, bool equalizeSegments = true)
    {
        int n = r.Length;
        int len = Math.Min(n, (int)Math.Ceiling(1.6 * sampleRate));
        var output = new double[n];
        var segment = new double[len];
        var s1 = new double[len];
        var s2 = new double[len];

        for (int start = 0; start + len <= n; start++)
        {
            double meanR = 0, meanG = 0, meanB = 0;
            for (int i = start; i < start + len; i++)
            {
                meanR += r[i];
                meanG += g[i];
                meanB += b[i];
            }
            meanR /= len;
            meanG /= len;
            meanB /= len;
            if (meanR <= 0 || meanG <= 0 || meanB <= 0) continue;

            for (int i = 0; i < len; i++)
            {
                double rn = r[start + i] / meanR;
                double gn = g[start + i] / meanG;
                double bn = b[start + i] / meanB;
                s1[i] = gn - bn;
                s2[i] = -2 * rn + gn + bn;
            }

            double std1 = StdDev(s1), std2 = StdDev(s2);
            double alpha = std2 > 1e-12 ? std1 / std2 : 0;

            double mean = 0;
            for (int i = 0; i < len; i++)
            {
                segment[i] = s1[i] + alpha * s2[i];
                mean += segment[i];
            }
            mean /= len;

            double scale = 1;
            if (equalizeSegments)
            {
                double deviation = StdDev(segment);
                if (deviation < 1e-12) continue;
                scale = 1 / deviation;
            }
            for (int i = 0; i < len; i++) output[start + i] += (segment[i] - mean) * scale;
        }

        return output;
    }

    /// <summary>
    /// Sygnał pulsu przy palcu przyłożonym do obiektywu. Krew pochłania światło, więc z każdym
    /// uderzeniem serca obraz lekko ciemnieje; wystarczy sama jasność obrazu.
    /// </summary>
    public static double[] ContactSignal(double[] r, double[] g, double[] b, double sampleRate = 30)
    {
        // Jasność (luma) zamiast samej czerwieni: przy latarce czerwień i barwa obrazu z kamery
        // są prześwietlone, a jasność nadal niesie puls. Tak jak w POS, krótkie odcinki są
        // normowane do własnej średniej i wyrównywane — skoki od zmiany nacisku palca czy
        // regulacji kamery nie zagłuszają wtedy reszty okna.
        int n = r.Length;
        var luma = new double[n];
        for (int i = 0; i < n; i++) luma[i] = 0.299 * r[i] + 0.587 * g[i] + 0.114 * b[i];

        int len = Math.Min(n, (int)Math.Ceiling(1.6 * sampleRate));
        var output = new double[n];
        var segment = new double[len];
        for (int start = 0; start + len <= n; start++)
        {
            double mean = 0;
            for (int i = 0; i < len; i++) mean += luma[start + i];
            mean /= len;
            if (mean <= 0) continue;

            for (int i = 0; i < len; i++) segment[i] = luma[start + i] / mean - 1;
            double deviation = StdDev(segment);
            if (deviation < 1e-12) continue;
            for (int i = 0; i < len; i++) output[start + i] += segment[i] / deviation;
        }
        return output;
    }

    /// <summary>
    /// Filtr pasmowy o zerowym przesunięciu fazy: górno- i dolnoprzepustowy
    /// Butterwortha 2. rzędu, przepuszczone w przód i w tył.
    /// </summary>
    public static double[] BandPass(double[] x, double sampleRate, double lowHz, double highHz)
    {
        int n = x.Length;
        if (n < 4) return (double[])x.Clone();

        // Nieparzyste odbicie na brzegach ogranicza stany przejściowe filtru.
        int pad = Math.Min(n - 1, (int)(3 * sampleRate));
        var ext = new double[n + 2 * pad];
        for (int i = 0; i < pad; i++)
        {
            ext[i] = 2 * x[0] - x[pad - i];
            ext[pad + n + i] = 2 * x[n - 1] - x[n - 2 - i];
        }
        Array.Copy(x, 0, ext, pad, n);

        var highPass = Biquad.HighPass(lowHz, sampleRate);
        var lowPass = Biquad.LowPass(highHz, sampleRate);
        for (int pass = 0; pass < 2; pass++)
        {
            highPass.Apply(ext);
            lowPass.Apply(ext);
            Array.Reverse(ext);
        }

        var result = new double[n];
        Array.Copy(ext, pad, result, 0, n);
        return result;
    }

    /// <summary>Sprowadza sygnał do zerowej średniej i jednostkowego odchylenia.</summary>
    public static void NormalizeInPlace(double[] x)
    {
        if (x.Length == 0) return;
        double mean = x.Average();
        double std = StdDev(x);
        if (std < 1e-12) std = 1;
        for (int i = 0; i < x.Length; i++) x[i] = (x[i] - mean) / std;
    }

    public static double StdDev(double[] x)
    {
        if (x.Length == 0) return 0;
        double mean = 0;
        foreach (double v in x) mean += v;
        mean /= x.Length;
        double sum = 0;
        foreach (double v in x) sum += (v - mean) * (v - mean);
        return Math.Sqrt(sum / x.Length);
    }

    /// <summary>Sekcja IIR 2. rzędu (wzory z „Audio EQ Cookbook”, Q = 1/√2).</summary>
    private readonly struct Biquad
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;

        private Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            _b0 = b0 / a0;
            _b1 = b1 / a0;
            _b2 = b2 / a0;
            _a1 = a1 / a0;
            _a2 = a2 / a0;
        }

        public static Biquad LowPass(double cutoffHz, double sampleRate)
        {
            double w = 2 * Math.PI * cutoffHz / sampleRate;
            double cos = Math.Cos(w), alpha = Math.Sin(w) / Math.Sqrt(2);
            return new Biquad((1 - cos) / 2, 1 - cos, (1 - cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
        }

        public static Biquad HighPass(double cutoffHz, double sampleRate)
        {
            double w = 2 * Math.PI * cutoffHz / sampleRate;
            double cos = Math.Cos(w), alpha = Math.Sin(w) / Math.Sqrt(2);
            return new Biquad((1 + cos) / 2, -(1 + cos), (1 + cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
        }

        public void Apply(double[] x)
        {
            double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
            for (int i = 0; i < x.Length; i++)
            {
                double x0 = x[i];
                double y0 = _b0 * x0 + _b1 * x1 + _b2 * x2 - _a1 * y1 - _a2 * y2;
                x2 = x1;
                x1 = x0;
                y2 = y1;
                y1 = y0;
                x[i] = y0;
            }
        }
    }
}
