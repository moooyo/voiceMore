using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.InteropServices;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.SystemServices;

/// <summary>
/// Extracts 32x32 RGBA PNG bytes from Windows executable (<c>.exe</c>) icons via
/// <c>ExtractIconExW</c> / <c>SHGetFileInfoW</c> with bounded caching so WinUI pages can
/// render real application icons and gracefully fall back to colored tiles when unavailable.
/// </summary>
public sealed partial class AppIconExtractor
{
    public const int DefaultIconSizePx = 32;
    private const int MaxCacheEntries = 256;

    private const uint ShgfiIcon = 0x000000100u;
    private const uint ShgfiLargeIcon = 0x000000000u;
    private const uint DiMask = 0x0001u;
    private const uint DiNormal = 0x0003u;
    private const uint BiRgb = 0u;
    private const uint DibRgbColors = 0u;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private readonly ConcurrentDictionary<string, byte[]?> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Extracts a 32x32 RGBA PNG for <paramref name="exePath"/>, returning <c>null</c> when the
    /// path does not exist or contains no extractable icon.
    /// </summary>
    public byte[]? ExtractPngBytes(string? exePath, int sizePx = DefaultIconSizePx)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return null;
        }

        int size = Math.Clamp(sizePx, 16, 128);
        string cacheKey = $"{size}|{exePath.Trim()}";
        if (_cache.TryGetValue(cacheKey, out byte[]? cached))
        {
            return cached;
        }

        byte[]? png = ExtractUncachedPngBytes(exePath.Trim(), size);

        if (_cache.Count >= MaxCacheEntries)
        {
            _cache.Clear();
        }

        _cache[cacheKey] = png;
        return png;
    }

    public void ClearCache() => _cache.Clear();

    /// <summary>
    /// Encodes straight RGBA pixels (<c>width * height * 4</c> bytes) into a standard 8-bit RGBA PNG.
    /// </summary>
    public static byte[] EncodeRgbaToPng(ReadOnlySpan<byte> rgbaPixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgbaPixels.Length < width * height * 4)
        {
            throw new ArgumentException("Invalid RGBA pixel buffer dimensions.", nameof(rgbaPixels));
        }

        using MemoryStream output = new(width * height + 128);
        output.Write(PngSignature);

        // IHDR chunk (13 bytes)
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
        ihdr[8] = 8; // Bit depth
        ihdr[9] = 6; // Color type: Truecolor with alpha (RGBA)
        ihdr[10] = 0; // Compression: deflate
        ihdr[11] = 0; // Filter: adaptive
        ihdr[12] = 0; // Interlace: none
        WritePngChunk(output, "IHDR"u8, ihdr);

        // IDAT chunk (zlib-compressed scanlines with filter byte 0 per row)
        int rowBytes = width * 4;
        using MemoryStream compressed = new(width * height);
        using (ZLibStream zlib = new(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            byte[] scanline = new byte[1 + rowBytes];
            scanline[0] = 0; // Filter type 0 (None)
            for (int y = 0; y < height; y++)
            {
                rgbaPixels.Slice(y * rowBytes, rowBytes).CopyTo(scanline.AsSpan(1, rowBytes));
                zlib.Write(scanline, 0, scanline.Length);
            }
        }

        WritePngChunk(output, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));

        // IEND chunk (0 bytes)
        WritePngChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);

        return output.ToArray();
    }

    private static byte[]? ExtractUncachedPngBytes(string exePath, int size)
    {
        if (!File.Exists(exePath))
        {
            return null;
        }

        nint hIcon = ExtractIconHandle(exePath);
        if (hIcon == 0)
        {
            return null;
        }

        try
        {
            byte[]? rgba = RenderIconToRgba(hIcon, size);
            return rgba is not null ? EncodeRgbaToPng(rgba, size, size) : null;
        }
        finally
        {
            Win32Native.DestroyIcon(hIcon);
        }
    }

    private static unsafe nint ExtractIconHandle(string exePath)
    {
        nint largeIcon = 0;
        nint smallIcon = 0;
        uint count = ExtractIconExW(exePath, 0, &largeIcon, &smallIcon, 1u);
        if (count > 0 && count != uint.MaxValue)
        {
            if (largeIcon != 0)
            {
                if (smallIcon != 0)
                {
                    Win32Native.DestroyIcon(smallIcon);
                }

                return largeIcon;
            }

            if (smallIcon != 0)
            {
                return smallIcon;
            }
        }
        else
        {
            if (largeIcon != 0) Win32Native.DestroyIcon(largeIcon);
            if (smallIcon != 0) Win32Native.DestroyIcon(smallIcon);
        }

        SHFILEINFOW shfi = default;
        nint shResult = SHGetFileInfoW(
            exePath,
            0u,
            ref shfi,
            (uint)Marshal.SizeOf<SHFILEINFOW>(),
            ShgfiIcon | ShgfiLargeIcon);

        return shResult != 0 ? shfi.HIcon : 0;
    }

    private static unsafe byte[]? RenderIconToRgba(nint hIcon, int size)
    {
        nint memDc = CreateCompatibleDC(0);
        if (memDc == 0)
        {
            return null;
        }

        nint hColorBitmap = 0;
        nint hMaskBitmap = 0;
        nint oldBitmap = 0;

        try
        {
            BITMAPINFO bmi = new()
            {
                BmiHeader = new BITMAPINFOHEADER
                {
                    BiSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    BiWidth = size,
                    BiHeight = -size, // Top-down
                    BiPlanes = 1,
                    BiBitCount = 32,
                    BiCompression = BiRgb,
                },
            };

            hColorBitmap = CreateDIBSection(memDc, ref bmi, DibRgbColors, out nint colorBits, 0, 0);
            if (hColorBitmap == 0 || colorBits == 0)
            {
                return null;
            }

            int pixelCount = size * size;
            int totalBytes = pixelCount * 4;
            new Span<byte>((void*)colorBits, totalBytes).Clear();

            oldBitmap = SelectObject(memDc, hColorBitmap);
            if (!DrawIconEx(memDc, 0, 0, hIcon, size, size, 0u, 0, DiNormal))
            {
                return null;
            }

            byte* src = (byte*)colorBits;
            bool hasAlphaChannel = false;
            for (int i = 3; i < totalBytes; i += 4)
            {
                if (src[i] != 0)
                {
                    hasAlphaChannel = true;
                    break;
                }
            }

            byte[] rgba = new byte[totalBytes];

            if (hasAlphaChannel)
            {
                // DrawIconEx blends 32-bit ARGB icons onto our zero-filled black DIB,
                // yielding premultiplied BGRA. Un-premultiply back to straight RGBA for PNG.
                for (int i = 0; i < totalBytes; i += 4)
                {
                    byte b = src[i + 0];
                    byte g = src[i + 1];
                    byte r = src[i + 2];
                    byte a = src[i + 3];

                    if (a == 0)
                    {
                        rgba[i + 0] = 0;
                        rgba[i + 1] = 0;
                        rgba[i + 2] = 0;
                        rgba[i + 3] = 0;
                    }
                    else if (a == 255)
                    {
                        rgba[i + 0] = r;
                        rgba[i + 1] = g;
                        rgba[i + 2] = b;
                        rgba[i + 3] = 255;
                    }
                    else
                    {
                        int half = a / 2;
                        rgba[i + 0] = (byte)Math.Min(255, ((r * 255) + half) / a);
                        rgba[i + 1] = (byte)Math.Min(255, ((g * 255) + half) / a);
                        rgba[i + 2] = (byte)Math.Min(255, ((b * 255) + half) / a);
                        rgba[i + 3] = a;
                    }
                }
            }
            else
            {
                // Legacy non-alpha icon using a 1-bit AND mask: render DI_MASK onto white DIB.
                hMaskBitmap = CreateDIBSection(memDc, ref bmi, DibRgbColors, out nint maskBits, 0, 0);
                if (hMaskBitmap == 0 || maskBits == 0)
                {
                    return null;
                }

                new Span<byte>((void*)maskBits, totalBytes).Fill(0xFF);
                SelectObject(memDc, hMaskBitmap);
                DrawIconEx(memDc, 0, 0, hIcon, size, size, 0u, 0, DiMask);

                byte* mask = (byte*)maskBits;
                for (int i = 0; i < totalBytes; i += 4)
                {
                    bool transparent = mask[i] != 0;
                    rgba[i + 0] = transparent ? (byte)0 : src[i + 2];
                    rgba[i + 1] = transparent ? (byte)0 : src[i + 1];
                    rgba[i + 2] = transparent ? (byte)0 : src[i + 0];
                    rgba[i + 3] = transparent ? (byte)0 : (byte)255;
                }
            }

            return rgba;
        }
        finally
        {
            if (oldBitmap != 0)
            {
                SelectObject(memDc, oldBitmap);
            }

            if (hMaskBitmap != 0)
            {
                DeleteObject(hMaskBitmap);
            }

            if (hColorBitmap != 0)
            {
                DeleteObject(hColorBitmap);
            }

            DeleteDC(memDc);
        }
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBytes, (uint)data.Length);
        stream.Write(lenBytes);
        stream.Write(chunkType);
        if (!data.IsEmpty)
        {
            stream.Write(data);
        }

        uint crc = ComputeCrc32(chunkType, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> part1, ReadOnlySpan<byte> part2)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in part1)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ b) & 0xFFu];
        }

        foreach (byte b in part2)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ b) & 0xFFu];
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256u; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1u) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }

            table[n] = c;
        }

        return table;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER BmiHeader;
        public uint BmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct SHFILEINFOW
    {
        public nint HIcon;
        public int IIcon;
        public uint DwAttributes;
        public fixed char SzDisplayName[260];
        public fixed char SzTypeName[80];
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint ExtractIconExW(
        string lpszFile,
        int nIconIndex,
        nint* phiconLarge,
        nint* phiconSmall,
        uint nIcons);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFOW psfi,
        uint cbFileInfo,
        uint uFlags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DrawIconEx(
        nint hdc,
        int xLeft,
        int yTop,
        nint hIcon,
        int cxWidth,
        int cyWidth,
        uint istepIfAniCur,
        nint hbrFlickerFreeDraw,
        uint diFlags);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint hdc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint SelectObject(nint hdc, nint h);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint ho);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint CreateDIBSection(
        nint hdc,
        ref BITMAPINFO pbmi,
        uint usage,
        out nint ppvBits,
        nint hSection,
        uint offset);
}
