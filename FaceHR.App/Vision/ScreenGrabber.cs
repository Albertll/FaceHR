using System.Runtime.InteropServices;
using OpenCvSharp;

namespace FaceHR.App.Vision;

/// <summary>Jeden monitor: nazwa urządzenia w systemie i położenie na pulpicie w pikselach fizycznych.</summary>
public sealed record ScreenInfo(string DeviceName, int X, int Y, int Width, int Height, bool IsPrimary);

/// <summary>Źródło obrazu ekranu.</summary>
public interface IScreenGrabber : IDisposable
{
    /// <summary>Krótka nazwa metody przechwytywania, do pokazania w szczegółach.</summary>
    string Method { get; }

    /// <summary>
    /// Wpisuje bieżący obraz ekranu (BGR) do <paramref name="destination"/>. Gdy od poprzedniego
    /// wywołania nic się na ekranie nie zmieniło, zostawia w nim poprzedni obraz — dlatego trzeba
    /// podawać za każdym razem ten sam obiekt i niczego na nim nie rysować.
    /// Zwraca false, dopóki nie ma żadnego obrazu.
    /// </summary>
    bool Grab(Mat destination);
}

public static class ScreenGrabber
{
    /// <summary>Monitory podłączone do pulpitu; pierwszy jest główny.</summary>
    public static IReadOnlyList<ScreenInfo> ListScreens()
    {
        var screens = new List<ScreenInfo>();
        Native.MonitorEnumProc callback = (IntPtr monitor, IntPtr _, ref Native.Rect _, IntPtr _) =>
        {
            var info = new Native.MonitorInfoEx { Size = Marshal.SizeOf<Native.MonitorInfoEx>() };
            if (Native.GetMonitorInfo(monitor, ref info))
            {
                Native.Rect r = info.Monitor;
                screens.Add(new ScreenInfo(
                    info.DeviceName, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
                    (info.Flags & Native.MonitorInfoPrimary) != 0));
            }
            return true;
        };
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return screens.OrderByDescending(s => s.IsPrimary).ThenBy(s => s.X).ThenBy(s => s.Y).ToArray();
    }

    /// <summary>
    /// Otwiera przechwytywanie wskazanego monitora: przez Desktop Duplication (karta graficzna
    /// oddaje gotowy obraz pulpitu), a gdy to niemożliwe — wolniejszą metodą GDI.
    /// </summary>
    public static IScreenGrabber Open(ScreenInfo screen)
    {
        DuplicationGrabber? fast = DuplicationGrabber.TryOpen(screen.DeviceName);
        return fast is not null ? fast : new GdiGrabber(screen);
    }

    internal static class Native
    {
        public const int MonitorInfoPrimary = 1;

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MonitorInfoEx
        {
            public int Size;
            public Rect Monitor;
            public Rect Work;
            public int Flags;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
        }

        public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, ref Rect rect, IntPtr data);

        [DllImport("user32.dll")]
        public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
    }
}

/// <summary>
/// Przechwytywanie przez DXGI Desktop Duplication: system oddaje teksturę z gotowym obrazem
/// pulpitu, a jej skopiowanie do pamięci trwa 1–2 ms. Okna wyłączone z przechwytywania
/// (nakładka z ramkami) nie trafiają do obrazu.
/// </summary>
internal sealed unsafe class DuplicationGrabber : IScreenGrabber
{
    private const int WaitTimeout = unchecked((int)0x887A0027);
    private const int AccessLost = unchecked((int)0x887A0026);
    private const double RetrySeconds = 0.5;

    private static readonly Guid Factory1Id = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid Output1Id = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid Texture2DId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private readonly string _deviceName;
    private IntPtr _device, _context, _duplication, _staging;
    private uint _stagingWidth, _stagingHeight;
    private bool _hasFrame;
    private long _lastAttempt;

    private DuplicationGrabber(string deviceName)
    {
        _deviceName = deviceName;
    }

    public string Method => "Desktop Duplication";

    /// <summary>Null, gdy tego monitora nie da się powielać (np. obrócony ekran albo brak wsparcia sterownika).</summary>
    public static DuplicationGrabber? TryOpen(string deviceName)
    {
        var grabber = new DuplicationGrabber(deviceName);
        try
        {
            if (grabber.Create()) return grabber;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Brak DXGI/D3D11 w systemie: zostaje metoda GDI.
        }
        grabber.Dispose();
        return null;
    }

    public bool Grab(Mat destination)
    {
        if (_duplication == IntPtr.Zero)
        {
            // Powielanie przepadło (zmiana trybu ekranu, ekran logowania, okno UAC): ponawiamy co pół sekundy.
            long now = Environment.TickCount64;
            if (now - _lastAttempt < RetrySeconds * 1000) return _hasFrame;
            _lastAttempt = now;
            ReleaseAll();
            if (!Create()) return _hasFrame;
        }

        FrameInfo info;
        IntPtr resource;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, FrameInfo*, IntPtr*, int>)Slot(_duplication, 8))(
            _duplication, 0, &info, &resource);
        if (hr == WaitTimeout) return _hasFrame;
        if (hr < 0)
        {
            // Najczęściej AccessLost; każdy inny błąd też leczymy otwarciem powielania od nowa.
            Marshal.Release(_duplication);
            _duplication = IntPtr.Zero;
            _lastAttempt = Environment.TickCount64;
            return _hasFrame;
        }

        try
        {
            // Zerowy czas prezentacji: zmienił się tylko kursor, obraz pulpitu jest ten sam.
            if (info.LastPresentTime == 0) return _hasFrame;

            Guid textureId = Texture2DId;
            if (Marshal.QueryInterface(resource, in textureId, out IntPtr texture) < 0) return _hasFrame;
            try
            {
                Texture2DDesc desc;
                ((delegate* unmanaged[Stdcall]<IntPtr, Texture2DDesc*, void>)Slot(texture, 10))(texture, &desc);
                if (!EnsureStaging(desc)) return _hasFrame;

                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)Slot(_context, 47))(_context, _staging, texture);
            }
            finally
            {
                Marshal.Release(texture);
            }

            Mapped mapped;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, uint, Mapped*, int>)Slot(_context, 14))(
                _context, _staging, 0, 1 /* D3D11_MAP_READ */, 0, &mapped);
            if (hr < 0) return _hasFrame;
            try
            {
                using Mat view = Mat.FromPixelData(
                    (int)_stagingHeight, (int)_stagingWidth, MatType.CV_8UC4, (IntPtr)mapped.Data, mapped.RowPitch);
                Cv2.CvtColor(view, destination, ColorConversionCodes.BGRA2BGR);
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Slot(_context, 15))(_context, _staging, 0);
            }
            _hasFrame = true;
            return true;
        }
        finally
        {
            Marshal.Release(resource);
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(_duplication, 14))(_duplication);
        }
    }

    /// <summary>Szuka wyjścia karty graficznej o nazwie monitora i otwiera jego powielanie.</summary>
    private bool Create()
    {
        Guid factoryId = Factory1Id;
        if (CreateDXGIFactory1(in factoryId, out IntPtr factory) < 0) return false;
        try
        {
            for (uint a = 0; ; a++)
            {
                IntPtr adapter;
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(factory, 12))(factory, a, &adapter) < 0)
                    return false;
                try
                {
                    for (uint o = 0; ; o++)
                    {
                        IntPtr output;
                        if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(adapter, 7))(adapter, o, &output) < 0)
                            break;
                        try
                        {
                            OutputDesc desc;
                            if (((delegate* unmanaged[Stdcall]<IntPtr, OutputDesc*, int>)Slot(output, 7))(output, &desc) < 0)
                                continue;
                            if (new string(desc.DeviceName) != _deviceName) continue;

                            // Obrócony ekran oddaje obraz nieobrócony; tym przypadkiem zajmuje się metoda GDI.
                            if (desc.Rotation > 1) return false;
                            return Duplicate(adapter, output);
                        }
                        finally
                        {
                            Marshal.Release(output);
                        }
                    }
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
        }
        finally
        {
            Marshal.Release(factory);
        }
    }

    private bool Duplicate(IntPtr adapter, IntPtr output)
    {
        // Urządzenie musi powstać na tej karcie, do której podłączony jest monitor.
        if (D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out _device, out _, out _context) < 0)
            return false;

        Guid output1Id = Output1Id;
        if (Marshal.QueryInterface(output, in output1Id, out IntPtr output1) < 0) return false;
        try
        {
            IntPtr duplication;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(output1, 22))(output1, _device, &duplication);
            if (hr < 0) return false;
            _duplication = duplication;
            return true;
        }
        finally
        {
            Marshal.Release(output1);
        }
    }

    /// <summary>Tekstura w pamięci dostępnej dla procesora, o rozmiarze i formacie obrazu pulpitu.</summary>
    private bool EnsureStaging(Texture2DDesc source)
    {
        if (_staging != IntPtr.Zero && _stagingWidth == source.Width && _stagingHeight == source.Height) return true;
        if (_staging != IntPtr.Zero)
        {
            Marshal.Release(_staging);
            _staging = IntPtr.Zero;
        }

        var desc = new Texture2DDesc
        {
            Width = source.Width,
            Height = source.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = source.Format,
            SampleCount = 1,
            SampleQuality = 0,
            Usage = 3, // D3D11_USAGE_STAGING
            BindFlags = 0,
            CpuAccessFlags = 0x20000, // D3D11_CPU_ACCESS_READ
            MiscFlags = 0,
        };
        IntPtr staging;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Texture2DDesc*, void*, IntPtr*, int>)Slot(_device, 5))(
            _device, &desc, null, &staging);
        if (hr < 0) return false;
        _staging = staging;
        _stagingWidth = source.Width;
        _stagingHeight = source.Height;
        return true;
    }

    /// <summary>Wskaźnik metody o podanym numerze w tablicy metod obiektu COM.</summary>
    private static void* Slot(IntPtr instance, int index) => (*(void***)instance)[index];

    private void ReleaseAll()
    {
        foreach (IntPtr pointer in new[] { _staging, _duplication, _context, _device })
        {
            if (pointer != IntPtr.Zero) Marshal.Release(pointer);
        }
        _staging = _duplication = _context = _device = IntPtr.Zero;
    }

    public void Dispose() => ReleaseAll();

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDesc
    {
        public fixed char DeviceName[32];
        public int Left, Top, Right, Bottom;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameInfo
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public int PointerX, PointerY, PointerVisible;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize;
        public int Format;
        public uint SampleCount, SampleQuality;
        public int Usage;
        public uint BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mapped
    {
        public void* Data;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid id, out IntPtr factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr featureLevels, uint featureLevelCount,
        uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr context);
}

/// <summary>
/// Przechwytywanie przez GDI (BitBlt): działa wszędzie, ale system synchronizuje je z odświeżaniem
/// ekranu, więc pełny ekran zajmuje ok. 30 ms i liczba klatek jest niższa.
/// </summary>
internal sealed class GdiGrabber : IScreenGrabber
{
    private const int SrcCopy = 0x00CC0020;

    private readonly ScreenInfo _screen;
    private readonly IntPtr _screenDc, _memoryDc, _bitmap, _previous, _pixels;

    public GdiGrabber(ScreenInfo screen)
    {
        _screen = screen;
        _screenDc = GetDC(IntPtr.Zero);
        _memoryDc = CreateCompatibleDC(_screenDc);

        // Ujemna wysokość: wiersze od góry do dołu, jak w obrazie OpenCV.
        var header = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = screen.Width,
            Height = -screen.Height,
            Planes = 1,
            BitCount = 32,
        };
        _bitmap = CreateDIBSection(_memoryDc, ref header, 0, out _pixels, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero || _pixels == IntPtr.Zero)
        {
            Dispose();
            throw new InvalidOperationException("Nie można przygotować bufora na obraz ekranu.");
        }
        _previous = SelectObject(_memoryDc, _bitmap);
    }

    public string Method => "GDI";

    public bool Grab(Mat destination)
    {
        if (!BitBlt(_memoryDc, 0, 0, _screen.Width, _screen.Height, _screenDc, _screen.X, _screen.Y, SrcCopy))
            return false;
        using Mat view = Mat.FromPixelData(_screen.Height, _screen.Width, MatType.CV_8UC4, _pixels);
        Cv2.CvtColor(view, destination, ColorConversionCodes.BGRA2BGR);
        return true;
    }

    public void Dispose()
    {
        if (_previous != IntPtr.Zero) SelectObject(_memoryDc, _previous);
        if (_bitmap != IntPtr.Zero) DeleteObject(_bitmap);
        if (_memoryDc != IntPtr.Zero) DeleteDC(_memoryDc);
        if (_screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, _screenDc);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr dc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr source, int sx, int sy, int rop);
}
