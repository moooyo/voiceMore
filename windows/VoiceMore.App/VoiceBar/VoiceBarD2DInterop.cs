using System.Globalization;
using System.Runtime.InteropServices;

namespace VoiceMore.App.VoiceBar;

/// <summary>
/// Direct2D1, DirectWrite, WIC, and SVG path geometry COM interop helpers with vtable slot indices
/// verified directly against Windows 10.0.26100.0 SDK headers (<c>d2d1.h</c>, <c>dwrite.h</c>, <c>wincodec.h</c>).
/// </summary>
internal static unsafe class VoiceBarD2DInterop
{
    public static readonly Guid IID_ID2D1Factory = new("06152247-6f50-465a-9245-118bfd3b6007");
    public static readonly Guid IID_IDWriteFactory = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
    public static readonly Guid CLSID_WICImagingFactory2 = new("317d06e8-5f24-433d-bdf7-79ce68d8abc2");
    public static readonly Guid CLSID_WICImagingFactory1 = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    public static readonly Guid IID_IWICImagingFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    public static readonly Guid GUID_WICPixelFormat32bppPBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc910");
    public static readonly Guid GUID_ContainerFormatPng = new("1b7cfaf4-713f-473c-bbcd-6137425faeaf");

    public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87u;
    public const uint D2D1_ALPHA_MODE_PREMULTIPLIED = 1u;
    public const uint D2D1_RENDER_TARGET_TYPE_DEFAULT = 0u;
    public const uint D2D1_RENDER_TARGET_TYPE_SOFTWARE = 1u;
    public const uint D2D1_FEATURE_LEVEL_DEFAULT = 0u;
    public const uint D2D1_ANTIALIAS_MODE_PER_PRIMITIVE = 0u;
    public const uint D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE = 2u;
    public const uint D2D1_BITMAP_INTERPOLATION_MODE_LINEAR = 1u;
    public const uint D2D1_DRAW_TEXT_OPTIONS_CLIP = 2u;
    public const uint D2D1_FILL_MODE_WINDING = 1u;
    public const uint D2D1_FIGURE_BEGIN_FILLED = 0u;
    public const uint D2D1_FIGURE_END_OPEN = 0u;
    public const uint D2D1_FIGURE_END_CLOSED = 1u;
    public const uint D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE = 0u;
    public const uint D2D1_SWEEP_DIRECTION_CLOCKWISE = 1u;
    public const uint D2D1_ARC_SIZE_SMALL = 0u;
    public const uint D2D1_ARC_SIZE_LARGE = 1u;

    public const uint DWRITE_FACTORY_TYPE_SHARED = 0u;
    public const uint DWRITE_FONT_WEIGHT_REGULAR = 400u;
    public const uint DWRITE_FONT_WEIGHT_SEMIBOLD = 600u;
    public const uint DWRITE_FONT_STYLE_NORMAL = 0u;
    public const uint DWRITE_FONT_STRETCH_NORMAL = 5u;
    public const uint DWRITE_TEXT_ALIGNMENT_LEADING = 0u;
    public const uint DWRITE_TEXT_ALIGNMENT_CENTER = 2u;
    public const uint DWRITE_PARAGRAPH_ALIGNMENT_NEAR = 0u;
    public const uint DWRITE_PARAGRAPH_ALIGNMENT_CENTER = 2u;
    public const uint DWRITE_WORD_WRAPPING_WRAP = 0u;
    public const uint DWRITE_WORD_WRAPPING_NO_WRAP = 1u;
    public const uint DWRITE_WORD_WRAPPING_CHARACTER = 4u;
    public const uint DWRITE_TRIMMING_GRANULARITY_CHARACTER = 1u;
    public const uint DWRITE_LINE_SPACING_METHOD_UNIFORM = 1u;

    public const uint WICBitmapCacheOnLoad = 2u;
    public const uint WICBitmapEncoderNoCache = 2u;
    public const uint GENERIC_WRITE = 0x40000000u;

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_POINT_2F(float x, float y)
    {
        public float X = x;
        public float Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_SIZE_F(float width, float height)
    {
        public float Width = width;
        public float Height = height;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_SIZE_U(uint width, uint height)
    {
        public uint Width = width;
        public uint Height = height;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_RECT_F(float left, float top, float right, float bottom)
    {
        public float Left = left;
        public float Top = top;
        public float Right = right;
        public float Bottom = bottom;

        public readonly float Width => Right - Left;
        public readonly float Height => Bottom - Top;

        public readonly bool Contains(float x, float y) =>
            x >= Left && x <= Right && y >= Top && y <= Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_ROUNDED_RECT(D2D1_RECT_F rect, float radiusX, float radiusY)
    {
        public D2D1_RECT_F Rect = rect;
        public float RadiusX = radiusX;
        public float RadiusY = radiusY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_PIXEL_FORMAT
    {
        public uint Format;
        public uint AlphaMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_RENDER_TARGET_PROPERTIES
    {
        public uint Type;
        public D2D1_PIXEL_FORMAT PixelFormat;
        public float DpiX;
        public float DpiY;
        public uint Usage;
        public uint MinLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_BITMAP_PROPERTIES
    {
        public D2D1_PIXEL_FORMAT PixelFormat;
        public float DpiX;
        public float DpiY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_MATRIX_3X2_F
    {
        public float M11;
        public float M12;
        public float M21;
        public float M22;
        public float M31;
        public float M32;

        public static D2D1_MATRIX_3X2_F Identity => new() { M11 = 1f, M22 = 1f };

        public static D2D1_MATRIX_3X2_F ScaleAndTranslate(float scaleX, float scaleY, float tx, float ty) => new()
        {
            M11 = scaleX,
            M12 = 0f,
            M21 = 0f,
            M22 = scaleY,
            M31 = tx,
            M32 = ty,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_BEZIER_SEGMENT
    {
        public D2D1_POINT_2F Point1;
        public D2D1_POINT_2F Point2;
        public D2D1_POINT_2F Point3;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_QUADRATIC_BEZIER_SEGMENT
    {
        public D2D1_POINT_2F Point1;
        public D2D1_POINT_2F Point2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_ARC_SEGMENT
    {
        public D2D1_POINT_2F Point;
        public D2D1_SIZE_F Size;
        public float RotationAngle;
        public uint SweepDirection;
        public uint ArcSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DWRITE_TRIMMING
    {
        public uint Granularity;
        public uint Delimiter;
        public uint DelimiterCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DWRITE_TEXT_METRICS
    {
        public float Left;
        public float Top;
        public float Width;
        public float WidthIncludingTrailingWhitespace;
        public float Height;
        public float LayoutWidth;
        public float LayoutHeight;
        public uint MaxBidiReorderingDepth;
        public uint LineCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WICRect
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    [DllImport("d2d1.dll")]
    public static extern int D2D1CreateFactory(
        uint factoryType,
        in Guid riid,
        nint pFactoryOptions,
        out nint ppIFactory);

    [DllImport("dwrite.dll")]
    public static extern int DWriteCreateFactory(
        uint factoryType,
        in Guid iid,
        out nint factory);

    [DllImport("ole32.dll")]
    public static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    public static extern int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    public static void SafeRelease(ref nint ptr)
    {
        nint p = ptr;
        ptr = 0;
        if (p != 0)
        {
            void** vtbl = *(void***)p;
            ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(p);
        }
    }

    public static void Release(nint ptr)
    {
        if (ptr != 0)
        {
            void** vtbl = *(void***)ptr;
            ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(ptr);
        }
    }

    public static void ThrowIfFailed(int hr, string operation)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
            throw new COMException($"{operation} failed with HRESULT 0x{hr:X8}", hr);
        }
    }

    #region ID2D1Factory (17 slots)

    // [10] CreatePathGeometry
    public static nint D2DFactory_CreatePathGeometry(nint factory)
    {
        void** vtbl = *(void***)factory;
        int hr = ((delegate* unmanaged[Stdcall]<nint, out nint, int>)vtbl[10])(factory, out nint geom);
        ThrowIfFailed(hr, "ID2D1Factory::CreatePathGeometry");
        return geom;
    }

    // [13] CreateWicBitmapRenderTarget
    public static nint D2DFactory_CreateWicBitmapRenderTarget(nint factory, nint wicBitmap, float dpi)
    {
        D2D1_RENDER_TARGET_PROPERTIES props = new()
        {
            Type = D2D1_RENDER_TARGET_TYPE_SOFTWARE,
            PixelFormat = new D2D1_PIXEL_FORMAT
            {
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                AlphaMode = D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            DpiX = dpi,
            DpiY = dpi,
            Usage = 0,
            MinLevel = D2D1_FEATURE_LEVEL_DEFAULT,
        };

        void** vtbl = *(void***)factory;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, D2D1_RENDER_TARGET_PROPERTIES*, out nint, int>)vtbl[13])(
            factory, wicBitmap, &props, out nint rt);
        ThrowIfFailed(hr, "ID2D1Factory::CreateWicBitmapRenderTarget");
        return rt;
    }

    #endregion

    #region ID2D1RenderTarget (57 slots)

    // [4] CreateBitmap
    public static nint RT_CreateBitmap(nint rt, uint widthPx, uint heightPx, byte[] bgraPixels, uint pitch, float dpi)
    {
        D2D1_BITMAP_PROPERTIES props = new()
        {
            PixelFormat = new D2D1_PIXEL_FORMAT
            {
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                AlphaMode = D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            DpiX = dpi,
            DpiY = dpi,
        };

        void** vtbl = *(void***)rt;
        fixed (byte* pData = bgraPixels)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, D2D1_SIZE_U, void*, uint, D2D1_BITMAP_PROPERTIES*, out nint, int>)vtbl[4])(
                rt, new D2D1_SIZE_U(widthPx, heightPx), pData, pitch, &props, out nint bmp);
            ThrowIfFailed(hr, "ID2D1RenderTarget::CreateBitmap");
            return bmp;
        }
    }

    // [8] CreateSolidColorBrush
    public static nint RT_CreateSolidColorBrush(nint rt, D2D1ColorF color)
    {
        void** vtbl = *(void***)rt;
        int hr = ((delegate* unmanaged[Stdcall]<nint, D2D1ColorF*, nint, out nint, int>)vtbl[8])(
            rt, &color, 0, out nint brush);
        ThrowIfFailed(hr, "ID2D1RenderTarget::CreateSolidColorBrush");
        return brush;
    }

    // [8] ID2D1SolidColorBrush::SetColor
    public static void Brush_SetColor(nint brush, D2D1ColorF color)
    {
        void** vtbl = *(void***)brush;
        ((delegate* unmanaged[Stdcall]<nint, D2D1ColorF*, void>)vtbl[8])(brush, &color);
    }

    // [17] FillRectangle
    public static void RT_FillRectangle(nint rt, D2D1_RECT_F rect, nint brush)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, nint, void>)vtbl[17])(rt, &rect, brush);
    }

    // [18] DrawRoundedRectangle
    public static void RT_DrawRoundedRectangle(nint rt, D2D1_ROUNDED_RECT roundedRect, nint brush, float strokeWidth)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, D2D1_ROUNDED_RECT*, nint, float, nint, void>)vtbl[18])(
            rt, &roundedRect, brush, strokeWidth, 0);
    }

    // [19] FillRoundedRectangle
    public static void RT_FillRoundedRectangle(nint rt, D2D1_ROUNDED_RECT roundedRect, nint brush)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, D2D1_ROUNDED_RECT*, nint, void>)vtbl[19])(rt, &roundedRect, brush);
    }

    // [23] FillGeometry
    public static void RT_FillGeometry(nint rt, nint geometry, nint brush)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)vtbl[23])(rt, geometry, brush, 0);
    }

    // [26] DrawBitmap
    public static void RT_DrawBitmap(nint rt, nint bitmap, D2D1_RECT_F destRect, float opacity = 1.0f)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, nint, D2D1_RECT_F*, float, uint, D2D1_RECT_F*, void>)vtbl[26])(
            rt, bitmap, &destRect, opacity, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, null);
    }

    // [28] DrawTextLayout
    public static void RT_DrawTextLayout(nint rt, float originX, float originY, nint textLayout, nint brush, uint options = 0)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, nint, nint, uint, void>)vtbl[28])(
            rt, new D2D1_POINT_2F(originX, originY), textLayout, brush, options);
    }

    // [30] SetTransform
    public static void RT_SetTransform(nint rt, D2D1_MATRIX_3X2_F matrix)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, D2D1_MATRIX_3X2_F*, void>)vtbl[30])(rt, &matrix);
    }

    // [32] SetAntialiasMode
    public static void RT_SetAntialiasMode(nint rt, uint mode)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)vtbl[32])(rt, mode);
    }

    // [34] SetTextAntialiasMode
    public static void RT_SetTextAntialiasMode(nint rt, uint mode)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)vtbl[34])(rt, mode);
    }

    // [45] PushAxisAlignedClip
    public static void RT_PushAxisAlignedClip(nint rt, D2D1_RECT_F rect)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, uint, void>)vtbl[45])(rt, &rect, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
    }

    // [46] PopAxisAlignedClip
    public static void RT_PopAxisAlignedClip(nint rt)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, void>)vtbl[46])(rt);
    }

    // [47] Clear
    public static void RT_Clear(nint rt, D2D1ColorF color)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, D2D1ColorF*, void>)vtbl[47])(rt, &color);
    }

    // [48] BeginDraw
    public static void RT_BeginDraw(nint rt)
    {
        void** vtbl = *(void***)rt;
        ((delegate* unmanaged[Stdcall]<nint, void>)vtbl[48])(rt);
    }

    // [49] EndDraw
    public static void RT_EndDraw(nint rt)
    {
        void** vtbl = *(void***)rt;
        ulong tag1 = 0, tag2 = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)vtbl[49])(rt, &tag1, &tag2);
        ThrowIfFailed(hr, "ID2D1RenderTarget::EndDraw");
    }

    #endregion

    #region IDWriteFactory, IDWriteTextFormat & IDWriteTextLayout

    // IDWriteFactory [15] CreateTextFormat
    public static nint DWrite_CreateTextFormat(
        nint dwFactory,
        string fontFamily,
        uint fontWeight,
        float fontSize,
        string locale = "zh-CN")
    {
        void** vtbl = *(void***)dwFactory;
        fixed (char* pFamily = fontFamily)
        fixed (char* pLocale = locale)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, char*, nint, uint, uint, uint, float, char*, out nint, int>)vtbl[15])(
                dwFactory,
                pFamily,
                0,
                fontWeight,
                DWRITE_FONT_STYLE_NORMAL,
                DWRITE_FONT_STRETCH_NORMAL,
                fontSize,
                pLocale,
                out nint format);
            ThrowIfFailed(hr, "IDWriteFactory::CreateTextFormat");
            return format;
        }
    }

    // IDWriteFactory [18] CreateTextLayout
    public static nint DWrite_CreateTextLayout(nint dwFactory, string text, nint textFormat, float maxWidth, float maxHeight)
    {
        void** vtbl = *(void***)dwFactory;
        fixed (char* pText = text)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, char*, uint, nint, float, float, out nint, int>)vtbl[18])(
                dwFactory, pText, (uint)text.Length, textFormat, maxWidth, maxHeight, out nint layout);
            ThrowIfFailed(hr, "IDWriteFactory::CreateTextLayout");
            return layout;
        }
    }

    // IDWriteFactory [20] CreateEllipsisTrimmingSign
    public static nint DWrite_CreateEllipsisTrimmingSign(nint dwFactory, nint textFormat)
    {
        void** vtbl = *(void***)dwFactory;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, out nint, int>)vtbl[20])(dwFactory, textFormat, out nint sign);
        ThrowIfFailed(hr, "IDWriteFactory::CreateEllipsisTrimmingSign");
        return sign;
    }

    // IDWriteTextFormat [3] SetTextAlignment
    public static void TextFormat_SetTextAlignment(nint format, uint alignment)
    {
        void** vtbl = *(void***)format;
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)vtbl[3])(format, alignment);
    }

    // IDWriteTextFormat [4] SetParagraphAlignment
    public static void TextFormat_SetParagraphAlignment(nint format, uint alignment)
    {
        void** vtbl = *(void***)format;
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)vtbl[4])(format, alignment);
    }

    // IDWriteTextFormat [5] SetWordWrapping
    public static void TextFormat_SetWordWrapping(nint format, uint wrapping)
    {
        void** vtbl = *(void***)format;
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)vtbl[5])(format, wrapping);
    }

    // IDWriteTextFormat [9] SetTrimming
    public static void TextFormat_SetTrimming(nint format, DWRITE_TRIMMING trimming, nint trimmingSign)
    {
        void** vtbl = *(void***)format;
        ((delegate* unmanaged[Stdcall]<nint, DWRITE_TRIMMING*, nint, int>)vtbl[9])(format, &trimming, trimmingSign);
    }

    // IDWriteTextFormat [10] SetLineSpacing
    public static void TextFormat_SetLineSpacing(nint format, float lineSpacing, float baseline)
    {
        void** vtbl = *(void***)format;
        ((delegate* unmanaged[Stdcall]<nint, uint, float, float, int>)vtbl[10])(
            format, DWRITE_LINE_SPACING_METHOD_UNIFORM, lineSpacing, baseline);
    }

    // IDWriteTextLayout [60] GetMetrics
    public static DWRITE_TEXT_METRICS TextLayout_GetMetrics(nint layout)
    {
        void** vtbl = *(void***)layout;
        DWRITE_TEXT_METRICS metrics = default;
        int hr = ((delegate* unmanaged[Stdcall]<nint, DWRITE_TEXT_METRICS*, int>)vtbl[60])(layout, &metrics);
        ThrowIfFailed(hr, "IDWriteTextLayout::GetMetrics");
        return metrics;
    }

    #endregion

    #region IWICImagingFactory, IWICBitmap & PNG Encoding

    public static nint CreateWicFactory()
    {
        const uint CLSCTX_INPROC_SERVER = 1u;
        Guid clsid2 = CLSID_WICImagingFactory2;
        Guid iid = IID_IWICImagingFactory;
        int hr = CoCreateInstance(clsid2, 0, CLSCTX_INPROC_SERVER, iid, out nint factory);
        if (hr < 0)
        {
            Guid clsid1 = CLSID_WICImagingFactory1;
            hr = CoCreateInstance(clsid1, 0, CLSCTX_INPROC_SERVER, iid, out factory);
        }

        ThrowIfFailed(hr, "CoCreateInstance(CLSID_WICImagingFactory)");
        return factory;
    }

    // IWICImagingFactory [17] CreateBitmap
    public static nint Wic_CreateBitmap(nint wicFactory, uint widthPx, uint heightPx)
    {
        Guid format = GUID_WICPixelFormat32bppPBGRA;
        void** vtbl = *(void***)wicFactory;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, Guid*, uint, out nint, int>)vtbl[17])(
            wicFactory, widthPx, heightPx, &format, WICBitmapCacheOnLoad, out nint bmp);
        ThrowIfFailed(hr, "IWICImagingFactory::CreateBitmap");
        return bmp;
    }

    // IWICBitmap [7] CopyPixels
    public static void WicBitmap_CopyPixels(nint wicBitmap, uint stride, uint bufferSize, byte* destination)
    {
        void** vtbl = *(void***)wicBitmap;
        int hr = ((delegate* unmanaged[Stdcall]<nint, WICRect*, uint, uint, byte*, int>)vtbl[7])(
            wicBitmap, null, stride, bufferSize, destination);
        ThrowIfFailed(hr, "IWICBitmap::CopyPixels");
    }

    public static void Wic_SaveBitmapAsPng(nint wicFactory, nint wicBitmap, uint widthPx, uint heightPx, string filePath)
    {
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        nint stream = 0;
        nint encoder = 0;
        nint frame = 0;
        try
        {
            void** facVtbl = *(void***)wicFactory;

            // [14] CreateStream
            int hr = ((delegate* unmanaged[Stdcall]<nint, out nint, int>)facVtbl[14])(wicFactory, out stream);
            ThrowIfFailed(hr, "IWICImagingFactory::CreateStream");

            // IWICStream [15] InitializeFromFilename
            void** streamVtbl = *(void***)stream;
            fixed (char* pPath = filePath)
            {
                hr = ((delegate* unmanaged[Stdcall]<nint, char*, uint, int>)streamVtbl[15])(stream, pPath, GENERIC_WRITE);
                ThrowIfFailed(hr, "IWICStream::InitializeFromFilename");
            }

            // [8] CreateEncoder(GUID_ContainerFormatPng, NULL)
            Guid pngGuid = GUID_ContainerFormatPng;
            hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, out nint, int>)facVtbl[8])(
                wicFactory, &pngGuid, null, out encoder);
            ThrowIfFailed(hr, "IWICImagingFactory::CreateEncoder");

            // IWICBitmapEncoder [3] Initialize
            void** encVtbl = *(void***)encoder;
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)encVtbl[3])(encoder, stream, WICBitmapEncoderNoCache);
            ThrowIfFailed(hr, "IWICBitmapEncoder::Initialize");

            // IWICBitmapEncoder [10] CreateNewFrame
            hr = ((delegate* unmanaged[Stdcall]<nint, out nint, nint, int>)encVtbl[10])(encoder, out frame, 0);
            ThrowIfFailed(hr, "IWICBitmapEncoder::CreateNewFrame");

            // IWICBitmapFrameEncode [3] Initialize
            void** frameVtbl = *(void***)frame;
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)frameVtbl[3])(frame, 0);
            ThrowIfFailed(hr, "IWICBitmapFrameEncode::Initialize");

            // [4] SetSize
            hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)frameVtbl[4])(frame, widthPx, heightPx);
            ThrowIfFailed(hr, "IWICBitmapFrameEncode::SetSize");

            // [6] SetPixelFormat
            Guid format = GUID_WICPixelFormat32bppPBGRA;
            hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, int>)frameVtbl[6])(frame, &format);
            ThrowIfFailed(hr, "IWICBitmapFrameEncode::SetPixelFormat");

            // [11] WriteSource
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, WICRect*, int>)frameVtbl[11])(frame, wicBitmap, null);
            ThrowIfFailed(hr, "IWICBitmapFrameEncode::WriteSource");

            // [12] Commit frame
            hr = ((delegate* unmanaged[Stdcall]<nint, int>)frameVtbl[12])(frame);
            ThrowIfFailed(hr, "IWICBitmapFrameEncode::Commit");

            // [11] Commit encoder
            hr = ((delegate* unmanaged[Stdcall]<nint, int>)encVtbl[11])(encoder);
            ThrowIfFailed(hr, "IWICBitmapEncoder::Commit");
        }
        finally
        {
            SafeRelease(ref frame);
            SafeRelease(ref encoder);
            SafeRelease(ref stream);
        }
    }

    #endregion

    #region SVG Path -> ID2D1PathGeometry Parser (Fluent Icons)

    /// <summary>
    /// Parses standard SVG 1.1 path data (supporting M/m, L/l, H/h, V/v, C/c, Q/q, A/a, Z/z)
    /// into a native Direct2D <c>ID2D1PathGeometry</c>.
    /// </summary>
    public static nint CreatePathGeometryFromSvg(nint d2dFactory, string svgPathData)
    {
        nint pathGeom = D2DFactory_CreatePathGeometry(d2dFactory);
        nint sink = 0;
        try
        {
            // ID2D1PathGeometry [17] Open
            void** geomVtbl = *(void***)pathGeom;
            int hr = ((delegate* unmanaged[Stdcall]<nint, out nint, int>)geomVtbl[17])(pathGeom, out sink);
            ThrowIfFailed(hr, "ID2D1PathGeometry::Open");

            string normalizedSvg = (svgPathData ?? string.Empty).TrimStart();
            uint fillMode = D2D1_FILL_MODE_WINDING;
            if (normalizedSvg.Length >= 2 && (normalizedSvg[0] == 'F' || normalizedSvg[0] == 'f') && (normalizedSvg[1] == '0' || normalizedSvg[1] == '1'))
            {
                fillMode = normalizedSvg[1] == '0' ? 0u : D2D1_FILL_MODE_WINDING;
                normalizedSvg = normalizedSvg[2..].TrimStart();
            }

            void** sinkVtbl = *(void***)sink;
            // [3] SetFillMode
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)sinkVtbl[3])(sink, fillMode);

            var beginFigure = (delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, uint, void>)sinkVtbl[5];
            var endFigure = (delegate* unmanaged[Stdcall]<nint, uint, void>)sinkVtbl[8];
            var closeSink = (delegate* unmanaged[Stdcall]<nint, int>)sinkVtbl[9];
            var addLine = (delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, void>)sinkVtbl[10];
            var addBezier = (delegate* unmanaged[Stdcall]<nint, D2D1_BEZIER_SEGMENT*, void>)sinkVtbl[11];
            var addQuadBezier = (delegate* unmanaged[Stdcall]<nint, D2D1_QUADRATIC_BEZIER_SEGMENT*, void>)sinkVtbl[12];
            var addArc = (delegate* unmanaged[Stdcall]<nint, D2D1_ARC_SEGMENT*, void>)sinkVtbl[14];

            SvgTokenReader reader = new(normalizedSvg);
            float curX = 0f, curY = 0f;
            float startX = 0f, startY = 0f;
            bool figureOpen = false;
            char cmd = '\0';

            while (reader.SkipSeparators())
            {
                if (reader.PeekIsCommand())
                {
                    cmd = reader.ReadCommand();
                }

                if (cmd == '\0')
                {
                    break;
                }

                switch (cmd)
                {
                    case 'M':
                    case 'm':
                    {
                        bool rel = cmd == 'm';
                        if (figureOpen)
                        {
                            endFigure(sink, D2D1_FIGURE_END_OPEN);
                            figureOpen = false;
                        }

                        float x = reader.ReadFloat();
                        float y = reader.ReadFloat();
                        if (rel)
                        {
                            x += curX;
                            y += curY;
                        }

                        curX = startX = x;
                        curY = startY = y;
                        beginFigure(sink, new D2D1_POINT_2F(curX, curY), D2D1_FIGURE_BEGIN_FILLED);
                        figureOpen = true;
                        // Subsequent implicit pairs act as L/l
                        cmd = rel ? 'l' : 'L';
                        break;
                    }

                    case 'L':
                    case 'l':
                    {
                        bool rel = cmd == 'l';
                        float x = reader.ReadFloat();
                        float y = reader.ReadFloat();
                        if (rel)
                        {
                            x += curX;
                            y += curY;
                        }

                        curX = x;
                        curY = y;
                        addLine(sink, new D2D1_POINT_2F(curX, curY));
                        break;
                    }

                    case 'H':
                    case 'h':
                    {
                        bool rel = cmd == 'h';
                        float x = reader.ReadFloat();
                        curX = rel ? curX + x : x;
                        addLine(sink, new D2D1_POINT_2F(curX, curY));
                        break;
                    }

                    case 'V':
                    case 'v':
                    {
                        bool rel = cmd == 'v';
                        float y = reader.ReadFloat();
                        curY = rel ? curY + y : y;
                        addLine(sink, new D2D1_POINT_2F(curX, curY));
                        break;
                    }

                    case 'C':
                    case 'c':
                    {
                        bool rel = cmd == 'c';
                        float x1 = reader.ReadFloat();
                        float y1 = reader.ReadFloat();
                        float x2 = reader.ReadFloat();
                        float y2 = reader.ReadFloat();
                        float x = reader.ReadFloat();
                        float y = reader.ReadFloat();
                        if (rel)
                        {
                            x1 += curX; y1 += curY;
                            x2 += curX; y2 += curY;
                            x += curX; y += curY;
                        }

                        D2D1_BEZIER_SEGMENT seg = new()
                        {
                            Point1 = new D2D1_POINT_2F(x1, y1),
                            Point2 = new D2D1_POINT_2F(x2, y2),
                            Point3 = new D2D1_POINT_2F(x, y),
                        };
                        addBezier(sink, &seg);
                        curX = x;
                        curY = y;
                        break;
                    }

                    case 'Q':
                    case 'q':
                    {
                        bool rel = cmd == 'q';
                        float x1 = reader.ReadFloat();
                        float y1 = reader.ReadFloat();
                        float x = reader.ReadFloat();
                        float y = reader.ReadFloat();
                        if (rel)
                        {
                            x1 += curX; y1 += curY;
                            x += curX; y += curY;
                        }

                        D2D1_QUADRATIC_BEZIER_SEGMENT seg = new()
                        {
                            Point1 = new D2D1_POINT_2F(x1, y1),
                            Point2 = new D2D1_POINT_2F(x, y),
                        };
                        addQuadBezier(sink, &seg);
                        curX = x;
                        curY = y;
                        break;
                    }

                    case 'A':
                    case 'a':
                    {
                        bool rel = cmd == 'a';
                        float rx = Math.Abs(reader.ReadFloat());
                        float ry = Math.Abs(reader.ReadFloat());
                        float angle = reader.ReadFloat();
                        int largeArc = reader.ReadFlag();
                        int sweep = reader.ReadFlag();
                        float x = reader.ReadFloat();
                        float y = reader.ReadFloat();
                        if (rel)
                        {
                            x += curX;
                            y += curY;
                        }

                        D2D1_ARC_SEGMENT arc = new()
                        {
                            Point = new D2D1_POINT_2F(x, y),
                            Size = new D2D1_SIZE_F(rx, ry),
                            RotationAngle = angle,
                            SweepDirection = sweep != 0 ? D2D1_SWEEP_DIRECTION_CLOCKWISE : D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE,
                            ArcSize = largeArc != 0 ? D2D1_ARC_SIZE_LARGE : D2D1_ARC_SIZE_SMALL,
                        };
                        addArc(sink, &arc);
                        curX = x;
                        curY = y;
                        break;
                    }

                    case 'Z':
                    case 'z':
                    {
                        if (figureOpen)
                        {
                            endFigure(sink, D2D1_FIGURE_END_CLOSED);
                            figureOpen = false;
                        }

                        curX = startX;
                        curY = startY;
                        cmd = '\0';
                        break;
                    }

                    default:
                        cmd = '\0';
                        break;
                }
            }

            if (figureOpen)
            {
                endFigure(sink, D2D1_FIGURE_END_CLOSED);
            }

            ThrowIfFailed(closeSink(sink), "ID2D1GeometrySink::Close");
            return pathGeom;
        }
        catch
        {
            SafeRelease(ref pathGeom);
            throw;
        }
        finally
        {
            SafeRelease(ref sink);
        }
    }

    private struct SvgTokenReader(string data)
    {
        private readonly string _data = data ?? string.Empty;
        private int _pos;

        public bool SkipSeparators()
        {
            while (_pos < _data.Length)
            {
                char c = _data[_pos];
                if (c is ' ' or '\t' or '\r' or '\n' or ',')
                {
                    _pos++;
                }
                else
                {
                    return true;
                }
            }

            return false;
        }

        public readonly bool PeekIsCommand() =>
            _pos < _data.Length && char.IsAsciiLetter(_data[_pos]);

        public char ReadCommand() => _data[_pos++];

        public int ReadFlag()
        {
            SkipSeparators();
            if (_pos < _data.Length && _data[_pos] is '0' or '1')
            {
                return _data[_pos++] - '0';
            }

            return (int)Math.Round(ReadFloat());
        }

        public float ReadFloat()
        {
            SkipSeparators();
            int start = _pos;
            if (_pos < _data.Length && _data[_pos] is '+' or '-')
            {
                _pos++;
            }

            bool hasDot = false;
            while (_pos < _data.Length)
            {
                char c = _data[_pos];
                if (char.IsAsciiDigit(c))
                {
                    _pos++;
                }
                else if (c == '.' && !hasDot)
                {
                    hasDot = true;
                    _pos++;
                }
                else
                {
                    break;
                }
            }

            if (_pos < _data.Length && _data[_pos] is 'e' or 'E')
            {
                _pos++;
                if (_pos < _data.Length && _data[_pos] is '+' or '-')
                {
                    _pos++;
                }

                while (_pos < _data.Length && char.IsAsciiDigit(_data[_pos]))
                {
                    _pos++;
                }
            }

            ReadOnlySpan<char> token = _data.AsSpan(start, _pos - start);
            return float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
        }
    }

    #endregion
}
