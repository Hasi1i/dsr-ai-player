using System.Runtime.InteropServices;

namespace DsrAi.Brain;

/// <summary>
/// Captured top-down 24-bit BGR frame buffer (matching Win32 DIB / GDI+ PixelFormat24bppRGB byte order).
/// </summary>
public sealed record CapturedFrame(
    byte[] Bgr24Bytes,
    int Width,
    int Height,
    int Stride,
    int SourceWidth,
    int SourceHeight);

public interface IScreenCapturer : IDisposable
{
    bool TryCaptureClientArea(nint windowHandle, int targetWidth, int targetHeight, out CapturedFrame frame);
}

/// <summary>
/// Fast, zero-dependency Win32 GDI client-area capturer + native GDI+ JPEG encoder.
/// Captures ONLY the game client canvas (excluding window title bar & borders) using a reusable
/// top-down 24-bit DIB section and HALFTONE StretchBlt (~1.5-2.5 ms at 320x180).
/// </summary>
public sealed class GdiScreenCapturer : IScreenCapturer
{
    private nint _memDc;
    private nint _dibBitmap;
    private nint _oldBitmap;
    private nint _dibBits;
    private int _dibWidth;
    private int _dibHeight;
    private int _dibStride;
    private bool _disposed;

    public bool TryCaptureClientArea(nint windowHandle, int targetWidth, int targetHeight, out CapturedFrame frame)
    {
        frame = null!;
        if (_disposed || windowHandle == nint.Zero || targetWidth <= 0 || targetHeight <= 0)
            return false;

        if (!GetClientRect(windowHandle, out var clientRect))
            return false;

        var srcW = clientRect.Right - clientRect.Left;
        var srcH = clientRect.Bottom - clientRect.Top;
        if (srcW < 64 || srcH < 64)
            return false;

        var origin = new POINT { X = 0, Y = 0 };
        if (!ClientToScreen(windowHandle, ref origin))
            return false;

        var screenDc = GetDC(nint.Zero);
        if (screenDc == nint.Zero)
            return false;

        try
        {
            if (!EnsureDibSection(screenDc, targetWidth, targetHeight))
                return false;

            SetStretchBltMode(_memDc, HalftoneStretchMode);
            SetBrushOrgEx(_memDc, 0, 0, nint.Zero);

            var ok = StretchBlt(
                _memDc,
                0,
                0,
                targetWidth,
                targetHeight,
                screenDc,
                origin.X,
                origin.Y,
                srcW,
                srcH,
                SrcCopy);

            if (!ok)
                return false;

            var byteCount = _dibStride * _dibHeight;
            var pixels = new byte[byteCount];
            Marshal.Copy(_dibBits, pixels, 0, byteCount);
            frame = new CapturedFrame(pixels, _dibWidth, _dibHeight, _dibStride, srcW, srcH);
            return true;
        }
        finally
        {
            ReleaseDC(nint.Zero, screenDc);
        }
    }

    private bool EnsureDibSection(nint screenDc, int width, int height)
    {
        if (_memDc != nint.Zero && _dibBitmap != nint.Zero && _dibWidth == width && _dibHeight == height)
            return true;

        ReleaseDibResources();

        _memDc = CreateCompatibleDC(screenDc);
        if (_memDc == nint.Zero)
            return false;

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // negative => top-down scanline order matching GDI+ scan0
                biPlanes = 1,
                biBitCount = 24,
                biCompression = BiRgb,
            },
        };

        _dibBitmap = CreateDIBSection(_memDc, ref bmi, DibRgbColors, out _dibBits, nint.Zero, 0);
        if (_dibBitmap == nint.Zero || _dibBits == nint.Zero)
        {
            ReleaseDibResources();
            return false;
        }

        _oldBitmap = SelectObject(_memDc, _dibBitmap);
        _dibWidth = width;
        _dibHeight = height;
        _dibStride = ((width * 3 + 3) & ~3);
        return true;
    }

    private void ReleaseDibResources()
    {
        if (_memDc != nint.Zero)
        {
            if (_oldBitmap != nint.Zero)
            {
                SelectObject(_memDc, _oldBitmap);
                _oldBitmap = nint.Zero;
            }
            if (_dibBitmap != nint.Zero)
            {
                DeleteObject(_dibBitmap);
                _dibBitmap = nint.Zero;
            }
            DeleteDC(_memDc);
            _memDc = nint.Zero;
        }
        _dibBits = nint.Zero;
        _dibWidth = 0;
        _dibHeight = 0;
        _dibStride = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseDibResources();
    }

    private const int HalftoneStretchMode = 4;
    private const uint SrcCopy = 0x00CC0020;
    private const uint BiRgb = 0;
    private const uint DibRgbColors = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(nint hdc, int x, int y, nint lppt);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(
        nint hdcDest, int xDest, int yDest, int wDest, int hDest,
        nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);
}

/// <summary>
/// Native Windows GDI+ (gdiplus.dll) JPEG encoder — zero NuGet dependencies, ~0.8 ms per 320x180 JPEG.
/// </summary>
public sealed class GdiPlusJpegEncoder : IDisposable
{
    private nint _token;
    private bool _disposed;

    // Standard Windows GDI+ built-in JPEG Encoder CLSID & Quality parameter GUID
    private static readonly Guid JpegEncoderClsid = new("557CF401-1A04-11D3-9A73-0000F81EF32E");
    private static readonly Guid EncoderQualityGuid = new("1D5BE4B5-FA4A-452D-9CDD-5DB35105E7EB");
    private const int PixelFormat24bppRgb = 0x00021808;
    private const uint EncoderParamTypeLong = 4;

    public GdiPlusJpegEncoder()
    {
        var input = new GdiplusStartupInput { GdiplusVersion = 1 };
        var status = GdiplusStartup(out _token, ref input, nint.Zero);
        if (status != 0)
            throw new InvalidOperationException($"GdiplusStartup failed with status {status}.");
    }

    public bool SaveBgr24AsJpeg(CapturedFrame frame, string filePath, int quality = 90)
    {
        if (_disposed) return false;
        quality = Math.Clamp(quality, 40, 100);

        var pinPixels = GCHandle.Alloc(frame.Bgr24Bytes, GCHandleType.Pinned);
        var qualityVal = (uint)quality;
        var pinQuality = GCHandle.Alloc(qualityVal, GCHandleType.Pinned);
        nint bitmap = nint.Zero;
        try
        {
            var status = GdipCreateBitmapFromScan0(
                frame.Width,
                frame.Height,
                frame.Stride,
                PixelFormat24bppRgb,
                pinPixels.AddrOfPinnedObject(),
                out bitmap);

            if (status != 0 || bitmap == nint.Zero)
                return false;

            var clsid = JpegEncoderClsid;
            var encParams = new EncoderParameters1
            {
                Count = 1,
                Parameter = new EncoderParameter
                {
                    Guid = EncoderQualityGuid,
                    NumberOfValues = 1,
                    Type = EncoderParamTypeLong,
                    Value = pinQuality.AddrOfPinnedObject(),
                },
            };

            return GdipSaveImageToFile(bitmap, filePath, ref clsid, ref encParams) == 0;
        }
        finally
        {
            if (bitmap != nint.Zero)
                GdipDisposeImage(bitmap);
            pinQuality.Free();
            pinPixels.Free();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_token != nint.Zero)
        {
            GdiplusShutdown(_token);
            _token = nint.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public nint DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderParameter
    {
        public Guid Guid;
        public uint NumberOfValues;
        public uint Type;
        public nint Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EncoderParameters1
    {
        public uint Count;
        public EncoderParameter Parameter;
    }

    [DllImport("gdiplus.dll")]
    private static extern int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);

    [DllImport("gdiplus.dll")]
    private static extern void GdiplusShutdown(nint token);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, nint scan0, out nint bitmap);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    private static extern int GdipSaveImageToFile(nint image, string filename, ref Guid clsidEncoder, ref EncoderParameters1 encoderParams);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDisposeImage(nint image);
}
