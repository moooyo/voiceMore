using System.Runtime.InteropServices;
using VoiceMore.App.Helpers;
using VoiceMore.Core.Models;
using static VoiceMore.App.VoiceBar.VoiceBarD2DInterop;

namespace VoiceMore.App.VoiceBar;

public enum VoiceBarHitTarget
{
    None,
    Cancel,
    Continue,
    Undo,
    Copy,
    Replace,
    ActionButton,
}

public readonly record struct VoiceBarHitRegion(
    VoiceBarHitTarget Target,
    float Left,
    float Top,
    float Right,
    float Bottom)
{
    public bool Contains(float x, float y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
}

public sealed record VoiceBarRenderResult(
    byte[] BgraPixels,
    int WidthPx,
    int HeightPx,
    int Stride,
    float WidthDip,
    float HeightDip,
    float DpiScale,
    float CapsuleLeftDip,
    float CapsuleTopDip,
    float CapsuleWidthDip,
    float CapsuleHeightDip,
    float MaxScrollOffsetDip,
    float AppliedScrollOffsetDip,
    IReadOnlyList<VoiceBarHitRegion> HitRegions)
{
    public bool IsInsideCapsule(float dipX, float dipY) =>
        dipX >= CapsuleLeftDip
        && dipX <= CapsuleLeftDip + CapsuleWidthDip
        && dipY >= CapsuleTopDip
        && dipY <= CapsuleTopDip + CapsuleHeightDip;

    public VoiceBarHitTarget HitTest(float dipX, float dipY)
    {
        for (int i = HitRegions.Count - 1; i >= 0; i--)
        {
            if (HitRegions[i].Contains(dipX, dipY))
            {
                return HitRegions[i].Target;
            }
        }

        return VoiceBarHitTarget.None;
    }
}

/// <summary>
/// Pure Direct2D1 + DirectWrite + WIC renderer for all 17 VoiceBar capsule states and the
/// 400/460 px Selection-Edit preview card. Produces premultiplied 32bpp PBGRA buffers usable
/// both by Win32 <c>UpdateLayeredWindow</c> and headless <see cref="ExportPng"/> verification.
/// </summary>
public sealed unsafe class VoiceBarRenderer : IDisposable
{
    public const float CapsuleHeightDip = 36.0f;
    public const float CapsuleCornerRadiusDip = 18.0f;
    public const float ButtonHeightDip = 28.0f;
    public const float ButtonCornerRadiusDip = 14.0f;
    public const float KeycapHeightDip = 18.0f;
    public const float KeycapCornerRadiusDip = 4.0f;
    public const float IconSizeDip = 16.0f;

    public const float ShadowPadXDip = 20.0f;
    public const float ShadowPadTopDip = 16.0f;
    public const float ShadowPadBottomDip = 24.0f;
    public const float ShadowOffsetYDip = 4.0f;
    public const float ShadowBlurRadiusDip = 14.0f;

    private const float WaveformBarWidthDip = 2.0f;
    private const float WaveformBarGapDip = 3.0f;
    private const float WaveformBarRadiusDip = 1.0f;
    private const float WaveformMaxBarHeightDip = 16.0f;
    private const float WaveformMinBarHeightDip = 3.0f;
    private const float WhisperBarScale = 0.45f;
    private const int WaveformBarCount = 9;
    private const float WaveformTotalWidthDip = WaveformBarCount * WaveformBarWidthDip + (WaveformBarCount - 1) * WaveformBarGapDip; // 42 DIP

    private const float CardWidthNormalDip = 400.0f;
    private const float CardWidthWideDip = 460.0f;
    private const float CardPadLeftDip = 16.0f;
    private const float CardPadRightDip = 12.0f;
    private const float CardPadTopDip = 12.0f;
    private const float CardPadBottomDip = 12.0f;
    private const float CardRowGapDip = 6.0f;
    private const float CardBodyMaxHeightDip = 132.0f;
    private const float CardBodyLineHeightDip = 22.0f;

    private const string PrimaryFontFamily = "Segoe UI Variable Text";

    private static readonly float[] RestingBarHeights = [4f, 8f, 13f, 9f, 16f, 11f, 14f, 7f, 4f];

    private readonly object _renderLock = new();
    private nint _d2dFactory;
    private nint _dwriteFactory;
    private nint _wicFactory;

    // Cached DirectWrite text formats
    private nint _format13Single;
    private nint _format13Ellipsis;
    private nint _format11Keycap;
    private nint _format14BodyWrap;
    private nint _ellipsisTrimmingSign;

    // Cached Fluent SVG path geometries (20x20 native coordinate space)
    private nint _geomCopy;
    private nint _geomShield;
    private nint _geomInfoFilled;
    private nint _geomWarningFilled;
    private nint _geomArrowUndo;

    private bool _disposed;

    public VoiceBarRenderer()
    {
        EnsureInitialized();
    }

    private void EnsureInitialized()
    {
        if (_d2dFactory != 0)
        {
            return;
        }

        // Best-effort STA/MTA COM init (safe if thread already initialized with either apartment).
        _ = CoInitializeEx(0, 0x2u);

        int hr = D2D1CreateFactory(0, IID_ID2D1Factory, 0, out _d2dFactory);
        ThrowIfFailed(hr, "D2D1CreateFactory");

        hr = DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, IID_IDWriteFactory, out _dwriteFactory);
        ThrowIfFailed(hr, "DWriteCreateFactory");

        _wicFactory = CreateWicFactory();

        // 13 DIP regular single-line format
        _format13Single = DWrite_CreateTextFormat(_dwriteFactory, PrimaryFontFamily, DWRITE_FONT_WEIGHT_REGULAR, 13.0f);
        TextFormat_SetWordWrapping(_format13Single, DWRITE_WORD_WRAPPING_NO_WRAP);
        TextFormat_SetParagraphAlignment(_format13Single, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        TextFormat_SetTextAlignment(_format13Single, DWRITE_TEXT_ALIGNMENT_LEADING);

        // 13 DIP single-line with trailing character ellipsis (for edit-card instructions header)
        _format13Ellipsis = DWrite_CreateTextFormat(_dwriteFactory, PrimaryFontFamily, DWRITE_FONT_WEIGHT_REGULAR, 13.0f);
        TextFormat_SetWordWrapping(_format13Ellipsis, DWRITE_WORD_WRAPPING_NO_WRAP);
        TextFormat_SetParagraphAlignment(_format13Ellipsis, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        TextFormat_SetTextAlignment(_format13Ellipsis, DWRITE_TEXT_ALIGNMENT_LEADING);
        _ellipsisTrimmingSign = DWrite_CreateEllipsisTrimmingSign(_dwriteFactory, _format13Ellipsis);
        TextFormat_SetTrimming(
            _format13Ellipsis,
            new DWRITE_TRIMMING { Granularity = DWRITE_TRIMMING_GRANULARITY_CHARACTER },
            _ellipsisTrimmingSign);

        // 11 DIP keycap label format
        _format11Keycap = DWrite_CreateTextFormat(_dwriteFactory, PrimaryFontFamily, DWRITE_FONT_WEIGHT_REGULAR, 11.0f);
        TextFormat_SetWordWrapping(_format11Keycap, DWRITE_WORD_WRAPPING_NO_WRAP);
        TextFormat_SetParagraphAlignment(_format11Keycap, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        TextFormat_SetTextAlignment(_format11Keycap, DWRITE_TEXT_ALIGNMENT_CENTER);

        // 14 DIP / 22 DIP line-height wrapped body format for Selection-Edit preview card
        _format14BodyWrap = DWrite_CreateTextFormat(_dwriteFactory, PrimaryFontFamily, DWRITE_FONT_WEIGHT_REGULAR, 14.0f);
        TextFormat_SetWordWrapping(_format14BodyWrap, DWRITE_WORD_WRAPPING_WRAP);
        TextFormat_SetParagraphAlignment(_format14BodyWrap, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
        TextFormat_SetTextAlignment(_format14BodyWrap, DWRITE_TEXT_ALIGNMENT_LEADING);
        TextFormat_SetLineSpacing(_format14BodyWrap, CardBodyLineHeightDip, 17.2f);

        // Pre-parse all 5 Fluent System Icons used by VoiceBar
        _geomCopy = CreatePathGeometryFromSvg(_d2dFactory, FluentIcons.Copy20Regular);
        _geomShield = CreatePathGeometryFromSvg(_d2dFactory, FluentIcons.Shield20Regular);
        _geomInfoFilled = CreatePathGeometryFromSvg(_d2dFactory, FluentIcons.Info20Filled);
        _geomWarningFilled = CreatePathGeometryFromSvg(_d2dFactory, FluentIcons.Warning20Filled);
        _geomArrowUndo = CreatePathGeometryFromSvg(_d2dFactory, FluentIcons.ArrowUndo20Regular);
    }

    /// <summary>
    /// Renders <paramref name="state"/> into a premultiplied 32bpp PBGRA bitmap and returns
    /// exact hit-test rects for all interactive buttons.
    /// </summary>
    public VoiceBarRenderResult Render(
        VoiceBarState state,
        VoiceBarThemeColors theme,
        float dpiScale = 1.0f,
        VoiceBarHitTarget hoveredTarget = VoiceBarHitTarget.None,
        double animationTimeSeconds = 0.0,
        double languageFlashAgeSeconds = 99.0,
        float scrollOffsetDip = 0.0f,
        float contentScale = 1.0f,
        float contentOpacity = 1.0f,
        float? overrideCapsuleWidthDip = null,
        float? overrideCapsuleHeightDip = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(theme);

        lock (_renderLock)
        {
            return RenderCore(
                state,
                theme,
                Math.Clamp(dpiScale, 1.0f, 4.0f),
                hoveredTarget,
                animationTimeSeconds,
                languageFlashAgeSeconds,
                scrollOffsetDip,
                Math.Clamp(contentScale, 0.5f, 1.2f),
                Math.Clamp(contentOpacity, 0.0f, 1.0f),
                overrideCapsuleWidthDip,
                overrideCapsuleHeightDip,
                pngExportPath: null,
                backdropColor: null);
        }
    }

    /// <summary>
    /// Headless PNG export helper for automated off-screen UI walkthrough &amp; visual verification.
    /// </summary>
    public VoiceBarRenderResult ExportPng(
        string filePath,
        VoiceBarState state,
        VoiceBarThemeMode themeMode = VoiceBarThemeMode.Light,
        float dpiScale = 2.0f,
        VoiceBarHitTarget hoveredTarget = VoiceBarHitTarget.None,
        double animationTimeSeconds = 0.0,
        double languageFlashAgeSeconds = 99.0,
        float scrollOffsetDip = 0.0f,
        uint? backdropArgb = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(state);

        VoiceBarThemeColors theme = VoiceBarThemeColors.ForMode(themeMode);
        D2D1ColorF? backdrop = backdropArgb.HasValue ? D2D1ColorF.FromArgb(backdropArgb.Value) : null;

        lock (_renderLock)
        {
            return RenderCore(
                state,
                theme,
                Math.Clamp(dpiScale, 1.0f, 4.0f),
                hoveredTarget,
                animationTimeSeconds,
                languageFlashAgeSeconds,
                scrollOffsetDip,
                contentScale: 1.0f,
                contentOpacity: 1.0f,
                overrideCapsuleWidthDip: null,
                overrideCapsuleHeightDip: null,
                pngExportPath: filePath,
                backdropColor: backdrop);
        }
    }

    private VoiceBarRenderResult RenderCore(
        VoiceBarState state,
        VoiceBarThemeColors theme,
        float dpiScale,
        VoiceBarHitTarget hoveredTarget,
        double animationTimeSeconds,
        double languageFlashAgeSeconds,
        float scrollOffsetDip,
        float contentScale,
        float contentOpacity,
        float? overrideCapsuleWidthDip,
        float? overrideCapsuleHeightDip,
        string? pngExportPath,
        D2D1ColorF? backdropColor)
    {
        float dpi = 96.0f * dpiScale;
        List<VoiceBarHitRegion> hitRegions = [];

        if (state.Kind == VoiceBarStateKind.SelectionEditPreview)
        {
            return RenderSelectionEditCard(
                state,
                theme,
                dpiScale,
                dpi,
                hoveredTarget,
                scrollOffsetDip,
                contentScale,
                contentOpacity,
                overrideCapsuleWidthDip,
                overrideCapsuleHeightDip,
                pngExportPath,
                backdropColor,
                hitRegions);
        }

        return RenderCapsule(
            state,
            theme,
            dpiScale,
            dpi,
            hoveredTarget,
            animationTimeSeconds,
            languageFlashAgeSeconds,
            contentScale,
            contentOpacity,
            overrideCapsuleWidthDip,
            overrideCapsuleHeightDip,
            pngExportPath,
            backdropColor,
            hitRegions);
    }

    private VoiceBarRenderResult RenderCapsule(
        VoiceBarState state,
        VoiceBarThemeColors theme,
        float dpiScale,
        float dpi,
        VoiceBarHitTarget hoveredTarget,
        double animationTimeSeconds,
        double languageFlashAgeSeconds,
        float contentScale,
        float contentOpacity,
        float? overrideCapsuleWidthDip,
        float? overrideCapsuleHeightDip,
        string? pngExportPath,
        D2D1ColorF? backdropColor,
        List<VoiceBarHitRegion> hitRegions)
    {
        ResolvedCapsuleModel model = ResolveCapsuleModel(state);

        // Measure every horizontal element to compute exact content-hugging width.
        float noteW = string.IsNullOrEmpty(model.Note) ? 0f : MeasureSingleLineWidth(model.Note, _format13Single);
        float textW = string.IsNullOrEmpty(model.Text) ? 0f : MeasureSingleLineWidth(model.Text, _format13Single);
        float langW = model.ShowLanguageBadge ? MeasureSingleLineWidth(model.LanguageBadge, _format13Single) : 0f;

        float shiftKeyW = 0f;
        float shiftLabelW = 0f;
        float shiftTipW = 0f;
        if (model.ShowShiftTip)
        {
            shiftKeyW = MeasureKeycapWidth("Shift");
            shiftLabelW = MeasureSingleLineWidth("换语言", _format13Single);
            shiftTipW = shiftKeyW + 4.0f + shiftLabelW;
        }

        float actionBtnW = 0f;
        if (!string.IsNullOrEmpty(model.ActionButtonLabel))
        {
            float labelW = MeasureSingleLineWidth(model.ActionButtonLabel, _format13Single);
            actionBtnW = Math.Max(ButtonHeightDip, MathF.Ceiling(labelW) + 24.0f);
        }

        List<(CapsuleSlotKind Kind, float Width)> slots = [];
        if (model.ShowWaveformOrDots) slots.Add((CapsuleSlotKind.Wave, WaveformTotalWidthDip));
        if (model.Icon != CapsuleIconKind.None) slots.Add((CapsuleSlotKind.Icon, IconSizeDip));
        if (noteW > 0f) slots.Add((CapsuleSlotKind.Note, noteW));
        if (textW > 0f) slots.Add((CapsuleSlotKind.Text, textW));
        if (langW > 0f) slots.Add((CapsuleSlotKind.LanguageBadge, langW));
        if (shiftTipW > 0f) slots.Add((CapsuleSlotKind.ShiftTip, shiftTipW));
        if (actionBtnW > 0f) slots.Add((CapsuleSlotKind.ActionButton, actionBtnW));

        const float padLeft = 16.0f;
        float padRight = actionBtnW > 0f ? 4.0f : 16.0f;
        const float itemGap = 10.0f;

        float contentW = 0f;
        for (int i = 0; i < slots.Count; i++)
        {
            if (i > 0) contentW += itemGap;
            contentW += slots[i].Width;
        }

        float naturalCapsuleW = MathF.Ceiling(Math.Max(CapsuleHeightDip, padLeft + contentW + padRight));
        float capsuleW = overrideCapsuleWidthDip.HasValue
            ? MathF.Ceiling(Math.Max(CapsuleHeightDip, overrideCapsuleWidthDip.Value))
            : naturalCapsuleW;
        float capsuleH = overrideCapsuleHeightDip.HasValue
            ? MathF.Ceiling(Math.Max(CapsuleHeightDip, overrideCapsuleHeightDip.Value))
            : CapsuleHeightDip;

        float totalW = capsuleW + ShadowPadXDip * 2.0f;
        float totalH = capsuleH + ShadowPadTopDip + ShadowPadBottomDip;
        int widthPx = Math.Max(1, (int)Math.Ceiling(totalW * dpiScale));
        int heightPx = Math.Max(1, (int)Math.Ceiling(totalH * dpiScale));

        float capsuleLeft = ShadowPadXDip;
        float capsuleTop = ShadowPadTopDip;
        D2D1_RECT_F capsuleRect = new(capsuleLeft, capsuleTop, capsuleLeft + capsuleW, capsuleTop + capsuleH);

        nint wicBitmap = 0;
        nint rt = 0;
        nint brush = 0;
        nint shadowBitmap = 0;
        try
        {
            wicBitmap = Wic_CreateBitmap(_wicFactory, (uint)widthPx, (uint)heightPx);
            rt = D2DFactory_CreateWicBitmapRenderTarget(_d2dFactory, wicBitmap, dpi);
            RT_SetAntialiasMode(rt, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            RT_SetTextAntialiasMode(rt, D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            brush = RT_CreateSolidColorBrush(rt, theme.Background);

            if (theme.ShadowOpacity > 0.001f)
            {
                byte[] shadowPixels = GenerateRoundedRectShadow(
                    widthPx,
                    heightPx,
                    capsuleLeft * dpiScale,
                    (capsuleTop + ShadowOffsetYDip) * dpiScale,
                    capsuleW * dpiScale,
                    capsuleH * dpiScale,
                    CapsuleCornerRadiusDip * dpiScale,
                    ShadowBlurRadiusDip * dpiScale,
                    theme.ShadowOpacity * contentOpacity);
                shadowBitmap = RT_CreateBitmap(rt, (uint)widthPx, (uint)heightPx, shadowPixels, (uint)(widthPx * 4), dpi);
            }

            RT_BeginDraw(rt);
            RT_Clear(rt, backdropColor ?? new D2D1ColorF(0, 0, 0, 0));

            ApplyCenteredScaleTransform(rt, capsuleRect, contentScale);

            if (shadowBitmap != 0)
            {
                RT_DrawBitmap(rt, shadowBitmap, new D2D1_RECT_F(0, 0, totalW, totalH));
            }

            // Pill fill
            Brush_SetColor(brush, ScaleAlpha(theme.Background, contentOpacity));
            RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(capsuleRect, CapsuleCornerRadiusDip, CapsuleCornerRadiusDip), brush);

            // Inner 1px border (inset by 0.5 DIP so it stays crisp inside the capsule)
            D2D1_RECT_F strokeRect = new(
                capsuleRect.Left + 0.5f,
                capsuleRect.Top + 0.5f,
                capsuleRect.Right - 0.5f,
                capsuleRect.Bottom - 0.5f);
            Brush_SetColor(brush, ScaleAlpha(theme.Stroke, contentOpacity));
            RT_DrawRoundedRectangle(
                rt,
                new D2D1_ROUNDED_RECT(strokeRect, CapsuleCornerRadiusDip - 0.5f, CapsuleCornerRadiusDip - 0.5f),
                brush,
                theme.StrokeWidth);

            // Clip content cleanly to capsule bounds during smooth resize transitions
            RT_PushAxisAlignedClip(rt, capsuleRect);

            float curX = capsuleLeft + padLeft;
            float centerY = capsuleTop + capsuleH * 0.5f;

            for (int i = 0; i < slots.Count; i++)
            {
                if (i > 0) curX += itemGap;
                (CapsuleSlotKind kind, float width) = slots[i];

                switch (kind)
                {
                    case CapsuleSlotKind.Wave:
                        DrawWaveformOrDots(
                            rt,
                            brush,
                            curX,
                            centerY,
                            model.IsLiveWave,
                            model.IsWhisper,
                            state.WaveformLevels,
                            animationTimeSeconds,
                            theme,
                            contentOpacity);
                        break;

                    case CapsuleSlotKind.Icon:
                        DrawCapsuleIcon(
                            rt,
                            brush,
                            model.Icon,
                            curX,
                            centerY - IconSizeDip * 0.5f,
                            theme,
                            contentOpacity);
                        break;

                    case CapsuleSlotKind.Note:
                        DrawSingleLineText(
                            rt,
                            brush,
                            model.Note,
                            _format13Single,
                            curX,
                            capsuleTop,
                            width + 2f,
                            capsuleH,
                            ScaleAlpha(theme.SecondaryText, contentOpacity));
                        break;

                    case CapsuleSlotKind.Text:
                        DrawSingleLineText(
                            rt,
                            brush,
                            model.Text,
                            _format13Single,
                            curX,
                            capsuleTop,
                            width + 2f,
                            capsuleH,
                            ScaleAlpha(theme.Text, contentOpacity));
                        break;

                    case CapsuleSlotKind.LanguageBadge:
                    {
                        // 1.2 s white flash (0..0.6s pure white, 0.6..1.2s ease-out back to SecondaryText)
                        D2D1ColorF langColor = ComputeLanguageBadgeColor(theme, languageFlashAgeSeconds);
                        DrawSingleLineText(
                            rt,
                            brush,
                            model.LanguageBadge,
                            _format13Single,
                            curX,
                            capsuleTop,
                            width + 2f,
                            capsuleH,
                            ScaleAlpha(langColor, contentOpacity));
                        break;
                    }

                    case CapsuleSlotKind.ShiftTip:
                    {
                        float keyTop = centerY - KeycapHeightDip * 0.5f;
                        DrawKeycap(
                            rt,
                            brush,
                            "Shift",
                            curX,
                            keyTop,
                            shiftKeyW,
                            ScaleAlpha(theme.KeycapBackground, contentOpacity),
                            ScaleAlpha(theme.SecondaryText, contentOpacity));
                        DrawSingleLineText(
                            rt,
                            brush,
                            "换语言",
                            _format13Single,
                            curX + shiftKeyW + 4.0f,
                            capsuleTop,
                            shiftLabelW + 2f,
                            capsuleH,
                            ScaleAlpha(theme.SecondaryText, contentOpacity));
                        break;
                    }

                    case CapsuleSlotKind.ActionButton:
                    {
                        float btnTop = centerY - ButtonHeightDip * 0.5f;
                        D2D1_RECT_F btnRect = new(curX, btnTop, curX + width, btnTop + ButtonHeightDip);
                        bool hovered = hoveredTarget == VoiceBarHitTarget.ActionButton;
                        D2D1ColorF bg = hovered ? theme.ButtonHoverBackground : theme.ButtonBackground;
                        D2D1ColorF fg = hovered ? theme.ButtonHoverText : theme.Text;

                        Brush_SetColor(brush, ScaleAlpha(bg, contentOpacity));
                        RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(btnRect, ButtonCornerRadiusDip, ButtonCornerRadiusDip), brush);

                        DrawCenteredText(
                            rt,
                            brush,
                            model.ActionButtonLabel,
                            _format13Single,
                            btnRect,
                            ScaleAlpha(fg, contentOpacity));

                        hitRegions.Add(new VoiceBarHitRegion(
                            VoiceBarHitTarget.ActionButton,
                            btnRect.Left,
                            btnRect.Top,
                            btnRect.Right,
                            btnRect.Bottom));
                        break;
                    }
                }

                curX += width;
            }

            RT_PopAxisAlignedClip(rt);
            RT_SetTransform(rt, D2D1_MATRIX_3X2_F.Identity);
            RT_EndDraw(rt);

            if (!string.IsNullOrEmpty(pngExportPath))
            {
                Wic_SaveBitmapAsPng(_wicFactory, wicBitmap, (uint)widthPx, (uint)heightPx, pngExportPath);
            }

            int stride = widthPx * 4;
            byte[] pixels = new byte[stride * heightPx];
            fixed (byte* pDst = pixels)
            {
                WicBitmap_CopyPixels(wicBitmap, (uint)stride, (uint)pixels.Length, pDst);
            }

            return new VoiceBarRenderResult(
                BgraPixels: pixels,
                WidthPx: widthPx,
                HeightPx: heightPx,
                Stride: stride,
                WidthDip: totalW,
                HeightDip: totalH,
                DpiScale: dpiScale,
                CapsuleLeftDip: capsuleLeft,
                CapsuleTopDip: capsuleTop,
                CapsuleWidthDip: capsuleW,
                CapsuleHeightDip: capsuleH,
                MaxScrollOffsetDip: 0f,
                AppliedScrollOffsetDip: 0f,
                HitRegions: hitRegions);
        }
        finally
        {
            SafeRelease(ref shadowBitmap);
            SafeRelease(ref brush);
            SafeRelease(ref rt);
            SafeRelease(ref wicBitmap);
        }
    }

    private VoiceBarRenderResult RenderSelectionEditCard(
        VoiceBarState state,
        VoiceBarThemeColors theme,
        float dpiScale,
        float dpi,
        VoiceBarHitTarget hoveredTarget,
        float scrollOffsetDip,
        float contentScale,
        float contentOpacity,
        float? overrideCapsuleWidthDip,
        float? overrideCapsuleHeightDip,
        string? pngExportPath,
        D2D1ColorF? backdropColor,
        List<VoiceBarHitRegion> hitRegions)
    {
        string hotkey = string.IsNullOrWhiteSpace(state.HotkeyDisplay) ? "右 Fn" : state.HotkeyDisplay;
        float naturalCardW = hotkey.Length > 6 ? CardWidthWideDip : CardWidthNormalDip;
        float cardW = overrideCapsuleWidthDip.HasValue ? MathF.Ceiling(overrideCapsuleWidthDip.Value) : naturalCardW;
        float innerW = cardW - CardPadLeftDip - CardPadRightDip;

        string instructions = string.IsNullOrWhiteSpace(state.SelectionEditInstructions)
            ? "改简短一点"
            : state.SelectionEditInstructions;
        string bodyText = state.SelectionEditResult ?? string.Empty;

        // Measure wrapped body height (14 DIP / 22 DIP line height, max-height 132 DIP, padding-right 4 DIP).
        float bodyMeasureW = Math.Max(40f, innerW - 4.0f);
        nint bodyLayout = DWrite_CreateTextLayout(_dwriteFactory, bodyText, _format14BodyWrap, bodyMeasureW, 10000f);
        DWRITE_TEXT_METRICS bodyMetrics = TextLayout_GetMetrics(bodyLayout);
        float fullBodyH = Math.Max(CardBodyLineHeightDip, MathF.Ceiling(bodyMetrics.Height));
        float visibleBodyH = Math.Min(CardBodyMaxHeightDip, fullBodyH);
        float maxScroll = Math.Max(0f, fullBodyH - visibleBodyH);
        float appliedScroll = Math.Clamp(scrollOffsetDip, 0f, maxScroll);

        // Total card height = top pad (12) + top row (28) + gap (6) + body (visibleBodyH) + gap (6) + bottom row padTop (6) + bottom row (28) + bottom pad (12)
        float naturalCardH = MathF.Ceiling(
            CardPadTopDip
            + ButtonHeightDip
            + CardRowGapDip
            + visibleBodyH
            + CardRowGapDip
            + 6.0f
            + ButtonHeightDip
            + CardPadBottomDip);
        float cardH = overrideCapsuleHeightDip.HasValue ? MathF.Ceiling(overrideCapsuleHeightDip.Value) : naturalCardH;

        float totalW = cardW + ShadowPadXDip * 2.0f;
        float totalH = cardH + ShadowPadTopDip + ShadowPadBottomDip;
        int widthPx = Math.Max(1, (int)Math.Ceiling(totalW * dpiScale));
        int heightPx = Math.Max(1, (int)Math.Ceiling(totalH * dpiScale));

        float cardLeft = ShadowPadXDip;
        float cardTop = ShadowPadTopDip;
        D2D1_RECT_F cardRect = new(cardLeft, cardTop, cardLeft + cardW, cardTop + cardH);

        nint wicBitmap = 0;
        nint rt = 0;
        nint brush = 0;
        nint shadowBitmap = 0;
        try
        {
            wicBitmap = Wic_CreateBitmap(_wicFactory, (uint)widthPx, (uint)heightPx);
            rt = D2DFactory_CreateWicBitmapRenderTarget(_d2dFactory, wicBitmap, dpi);
            RT_SetAntialiasMode(rt, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            RT_SetTextAntialiasMode(rt, D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            brush = RT_CreateSolidColorBrush(rt, theme.Background);

            if (theme.ShadowOpacity > 0.001f)
            {
                byte[] shadowPixels = GenerateRoundedRectShadow(
                    widthPx,
                    heightPx,
                    cardLeft * dpiScale,
                    (cardTop + ShadowOffsetYDip) * dpiScale,
                    cardW * dpiScale,
                    cardH * dpiScale,
                    CapsuleCornerRadiusDip * dpiScale,
                    ShadowBlurRadiusDip * dpiScale,
                    theme.ShadowOpacity * contentOpacity);
                shadowBitmap = RT_CreateBitmap(rt, (uint)widthPx, (uint)heightPx, shadowPixels, (uint)(widthPx * 4), dpi);
            }

            RT_BeginDraw(rt);
            RT_Clear(rt, backdropColor ?? new D2D1ColorF(0, 0, 0, 0));

            ApplyCenteredScaleTransform(rt, cardRect, contentScale);

            if (shadowBitmap != 0)
            {
                RT_DrawBitmap(rt, shadowBitmap, new D2D1_RECT_F(0, 0, totalW, totalH));
            }

            // Card background fill + inner 1px stroke
            Brush_SetColor(brush, ScaleAlpha(theme.Background, contentOpacity));
            RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(cardRect, CapsuleCornerRadiusDip, CapsuleCornerRadiusDip), brush);

            D2D1_RECT_F strokeRect = new(
                cardRect.Left + 0.5f,
                cardRect.Top + 0.5f,
                cardRect.Right - 0.5f,
                cardRect.Bottom - 0.5f);
            Brush_SetColor(brush, ScaleAlpha(theme.Stroke, contentOpacity));
            RT_DrawRoundedRectangle(
                rt,
                new D2D1_ROUNDED_RECT(strokeRect, CapsuleCornerRadiusDip - 0.5f, CapsuleCornerRadiusDip - 0.5f),
                brush,
                theme.StrokeWidth);

            RT_PushAxisAlignedClip(rt, cardRect);

            float contentLeft = cardLeft + CardPadLeftDip;
            float contentRight = cardRect.Right - CardPadRightDip;

            // --- ROW 1: Instructions + Ghost [Esc 放弃] ---
            float row1Top = cardTop + CardPadTopDip;
            float escKeyW = MeasureKeycapWidth("Esc");
            float cancelTextW = MeasureSingleLineWidth("放弃", _format13Single);
            float cancelBtnW = MathF.Ceiling(8.0f + escKeyW + 6.0f + cancelTextW + 8.0f);
            D2D1_RECT_F cancelRect = new(contentRight - cancelBtnW, row1Top, contentRight, row1Top + ButtonHeightDip);

            float instrMaxW = Math.Max(20f, cancelRect.Left - 8.0f - contentLeft);
            DrawSingleLineText(
                rt,
                brush,
                instructions,
                _format13Ellipsis,
                contentLeft,
                row1Top,
                instrMaxW,
                ButtonHeightDip,
                ScaleAlpha(theme.SecondaryText, contentOpacity));

            bool cancelHover = hoveredTarget == VoiceBarHitTarget.Cancel;
            if (cancelHover)
            {
                Brush_SetColor(brush, ScaleAlpha(theme.ButtonHoverBackground, contentOpacity));
                RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(cancelRect, ButtonCornerRadiusDip, ButtonCornerRadiusDip), brush);
            }

            D2D1ColorF cancelFg = cancelHover ? theme.ButtonHoverText : theme.SecondaryText;
            D2D1ColorF cancelKeycapBg = cancelHover ? theme.PrimaryButtonKeycapBackground : theme.KeycapBackground;
            float cancelX = cancelRect.Left + 8.0f;
            float row1CenterY = row1Top + ButtonHeightDip * 0.5f;
            DrawKeycap(
                rt,
                brush,
                "Esc",
                cancelX,
                row1CenterY - KeycapHeightDip * 0.5f,
                escKeyW,
                ScaleAlpha(cancelKeycapBg, contentOpacity),
                ScaleAlpha(cancelFg, contentOpacity));
            DrawSingleLineText(
                rt,
                brush,
                "放弃",
                _format13Single,
                cancelX + escKeyW + 6.0f,
                row1Top,
                cancelTextW + 2f,
                ButtonHeightDip,
                ScaleAlpha(cancelFg, contentOpacity));

            hitRegions.Add(new VoiceBarHitRegion(
                VoiceBarHitTarget.Cancel,
                cancelRect.Left,
                cancelRect.Top,
                cancelRect.Right,
                cancelRect.Bottom));

            // --- ROW 2: Scrollable Rewrite Result Body (14/22px, max-height 132px) ---
            float bodyTop = row1Top + ButtonHeightDip + CardRowGapDip;
            D2D1_RECT_F bodyClipRect = new(contentLeft, bodyTop, contentRight, bodyTop + visibleBodyH);
            RT_PushAxisAlignedClip(rt, bodyClipRect);
            Brush_SetColor(brush, ScaleAlpha(theme.Text, contentOpacity));
            RT_DrawTextLayout(rt, contentLeft, bodyTop - appliedScroll, bodyLayout, brush);
            RT_PopAxisAlignedClip(rt);

            if (maxScroll > 0.5f)
            {
                float trackH = visibleBodyH;
                float thumbH = Math.Max(20f, trackH * (visibleBodyH / fullBodyH));
                float thumbTop = bodyTop + (appliedScroll / maxScroll) * (trackH - thumbH);
                D2D1_RECT_F thumbRect = new(contentRight - 3.0f, thumbTop, contentRight, thumbTop + thumbH);
                Brush_SetColor(brush, ScaleAlpha(theme.ScrollbarThumb, contentOpacity));
                RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(thumbRect, 1.5f, 1.5f), brush);
            }

            // --- ROW 3: Bottom Actions ---
            float row3Top = bodyTop + visibleBodyH + CardRowGapDip + 6.0f;
            float row3CenterY = row3Top + ButtonHeightDip * 0.5f;

            // Left: Ghost button [按住/按 <hotkey> 继续说] (margin-left: -8px, padding: 0 8px)
            string verb = state.ActivationMode == HotkeyActivationMode.SingleTapToggle ? "按" : "按住";
            float verbW = MeasureSingleLineWidth(verb, _format13Single);
            float hotKeyW = MeasureKeycapWidth(hotkey);
            float contTextW = MeasureSingleLineWidth("继续说", _format13Single);
            float contBtnW = MathF.Ceiling(8.0f + verbW + 6.0f + hotKeyW + 6.0f + contTextW + 8.0f);
            D2D1_RECT_F contRect = new(contentLeft - 8.0f, row3Top, contentLeft - 8.0f + contBtnW, row3Top + ButtonHeightDip);

            bool contHover = hoveredTarget == VoiceBarHitTarget.Continue;
            if (contHover)
            {
                Brush_SetColor(brush, ScaleAlpha(theme.ButtonHoverBackground, contentOpacity));
                RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(contRect, ButtonCornerRadiusDip, ButtonCornerRadiusDip), brush);
            }

            D2D1ColorF contFg = contHover ? theme.ButtonHoverText : theme.SecondaryText;
            D2D1ColorF contKeycapBg = contHover ? theme.PrimaryButtonKeycapBackground : theme.KeycapBackground;
            float cx = contRect.Left + 8.0f;
            DrawSingleLineText(rt, brush, verb, _format13Single, cx, row3Top, verbW + 2f, ButtonHeightDip, ScaleAlpha(contFg, contentOpacity));
            cx += verbW + 6.0f;
            DrawKeycap(
                rt,
                brush,
                hotkey,
                cx,
                row3CenterY - KeycapHeightDip * 0.5f,
                hotKeyW,
                ScaleAlpha(contKeycapBg, contentOpacity),
                ScaleAlpha(contFg, contentOpacity));
            cx += hotKeyW + 6.0f;
            DrawSingleLineText(rt, brush, "继续说", _format13Single, cx, row3Top, contTextW + 2f, ButtonHeightDip, ScaleAlpha(contFg, contentOpacity));

            hitRegions.Add(new VoiceBarHitRegion(
                VoiceBarHitTarget.Continue,
                contRect.Left,
                contRect.Top,
                contRect.Right,
                contRect.Bottom));

            // Optional Undo button (28x28) when CanUndoSelectionEdit == true
            if (state.CanUndoSelectionEdit)
            {
                float undoLeft = contRect.Right + 4.0f;
                D2D1_RECT_F undoRect = new(undoLeft, row3Top, undoLeft + ButtonHeightDip, row3Top + ButtonHeightDip);
                bool undoHover = hoveredTarget == VoiceBarHitTarget.Undo;
                if (undoHover)
                {
                    Brush_SetColor(brush, ScaleAlpha(theme.ButtonHoverBackground, contentOpacity));
                    RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(undoRect, ButtonCornerRadiusDip, ButtonCornerRadiusDip), brush);
                }

                D2D1ColorF undoFg = undoHover ? theme.ButtonHoverText : theme.SecondaryText;
                DrawScaledGeometry(
                    rt,
                    brush,
                    _geomArrowUndo,
                    undoRect.Left + (ButtonHeightDip - IconSizeDip) * 0.5f,
                    undoRect.Top + (ButtonHeightDip - IconSizeDip) * 0.5f,
                    IconSizeDip,
                    ScaleAlpha(undoFg, contentOpacity));

                hitRegions.Add(new VoiceBarHitRegion(
                    VoiceBarHitTarget.Undo,
                    undoRect.Left,
                    undoRect.Top,
                    undoRect.Right,
                    undoRect.Bottom));
            }

            // Right: Primary White Button [替换 Enter] (padding: 0 8px 0 14px)
            float replaceLabelW = MeasureSingleLineWidth("替换", _format13Single);
            float enterKeyW = MeasureKeycapWidth("Enter");
            float replaceBtnW = MathF.Ceiling(14.0f + replaceLabelW + 6.0f + enterKeyW + 8.0f);
            D2D1_RECT_F replaceRect = new(contentRight - replaceBtnW, row3Top, contentRight, row3Top + ButtonHeightDip);

            bool replaceHover = hoveredTarget == VoiceBarHitTarget.Replace;
            D2D1ColorF replaceBg = replaceHover ? theme.PrimaryButtonHoverBackground : theme.PrimaryButtonBackground;
            Brush_SetColor(brush, ScaleAlpha(replaceBg, contentOpacity));
            RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(replaceRect, ButtonCornerRadiusDip, ButtonCornerRadiusDip), brush);

            float rx = replaceRect.Left + 14.0f;
            DrawSingleLineText(
                rt,
                brush,
                "替换",
                _format13Single,
                rx,
                row3Top,
                replaceLabelW + 2f,
                ButtonHeightDip,
                ScaleAlpha(theme.PrimaryButtonText, contentOpacity));
            DrawKeycap(
                rt,
                brush,
                "Enter",
                rx + replaceLabelW + 6.0f,
                row3CenterY - KeycapHeightDip * 0.5f,
                enterKeyW,
                ScaleAlpha(theme.PrimaryButtonKeycapBackground, contentOpacity),
                ScaleAlpha(theme.PrimaryButtonText, contentOpacity));

            hitRegions.Add(new VoiceBarHitRegion(
                VoiceBarHitTarget.Replace,
                replaceRect.Left,
                replaceRect.Top,
                replaceRect.Right,
                replaceRect.Bottom));

            // Ghost Copy button [复制] (left of Replace by 4px gap, padding 0 12px)
            float copyLabelW = MeasureSingleLineWidth("复制", _format13Single);
            float copyBtnW = Math.Max(ButtonHeightDip, MathF.Ceiling(copyLabelW) + 24.0f);
            D2D1_RECT_F copyRect = new(replaceRect.Left - 4.0f - copyBtnW, row3Top, replaceRect.Left - 4.0f, row3Top + ButtonHeightDip);

            bool copyHover = hoveredTarget == VoiceBarHitTarget.Copy;
            if (copyHover)
            {
                Brush_SetColor(brush, ScaleAlpha(theme.ButtonHoverBackground, contentOpacity));
                RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(copyRect, ButtonCornerRadiusDip, ButtonCornerRadiusDip), brush);
            }

            D2D1ColorF copyFg = copyHover ? theme.ButtonHoverText : theme.Text;
            DrawCenteredText(rt, brush, "复制", _format13Single, copyRect, ScaleAlpha(copyFg, contentOpacity));

            hitRegions.Add(new VoiceBarHitRegion(
                VoiceBarHitTarget.Copy,
                copyRect.Left,
                copyRect.Top,
                copyRect.Right,
                copyRect.Bottom));

            RT_PopAxisAlignedClip(rt);
            RT_SetTransform(rt, D2D1_MATRIX_3X2_F.Identity);
            RT_EndDraw(rt);

            if (!string.IsNullOrEmpty(pngExportPath))
            {
                Wic_SaveBitmapAsPng(_wicFactory, wicBitmap, (uint)widthPx, (uint)heightPx, pngExportPath);
            }

            int stride = widthPx * 4;
            byte[] pixels = new byte[stride * heightPx];
            fixed (byte* pDst = pixels)
            {
                WicBitmap_CopyPixels(wicBitmap, (uint)stride, (uint)pixels.Length, pDst);
            }

            return new VoiceBarRenderResult(
                BgraPixels: pixels,
                WidthPx: widthPx,
                HeightPx: heightPx,
                Stride: stride,
                WidthDip: totalW,
                HeightDip: totalH,
                DpiScale: dpiScale,
                CapsuleLeftDip: cardLeft,
                CapsuleTopDip: cardTop,
                CapsuleWidthDip: cardW,
                CapsuleHeightDip: cardH,
                MaxScrollOffsetDip: maxScroll,
                AppliedScrollOffsetDip: appliedScroll,
                HitRegions: hitRegions);
        }
        finally
        {
            SafeRelease(ref bodyLayout);
            SafeRelease(ref shadowBitmap);
            SafeRelease(ref brush);
            SafeRelease(ref rt);
            SafeRelease(ref wicBitmap);
        }
    }

    private static ResolvedCapsuleModel ResolveCapsuleModel(VoiceBarState state)
    {
        VoiceBarStateKind kind = state.Kind;
        bool isLive = kind is VoiceBarStateKind.Recording
            or VoiceBarStateKind.LockedRecording
            or VoiceBarStateKind.WhisperRecording
            or VoiceBarStateKind.TranslationRecording
            or VoiceBarStateKind.FallbackDraftRecording
            or VoiceBarStateKind.SelectionEditRecording;

        bool isProcessingOrLoading = kind is VoiceBarStateKind.Processing
            or VoiceBarStateKind.PreparingModels
            or VoiceBarStateKind.ModelsDownloading
            or VoiceBarStateKind.Done;

        bool showWave = isLive || isProcessingOrLoading;
        bool isWhisper = state.IsWhisper || kind == VoiceBarStateKind.WhisperRecording;
        bool isEdit = state.Mode == DictationMode.SelectionEdit || kind == VoiceBarStateKind.SelectionEditRecording;
        bool isTrans = (state.Mode == DictationMode.Translation || kind == VoiceBarStateKind.TranslationRecording)
            && (isLive || kind == VoiceBarStateKind.Processing);

        string hotkey = string.IsNullOrWhiteSpace(state.HotkeyDisplay) ? "右 Fn" : state.HotkeyDisplay;

        CapsuleIconKind icon = kind switch
        {
            VoiceBarStateKind.Copied => CapsuleIconKind.Copy,
            VoiceBarStateKind.AdminWindowCopied => CapsuleIconKind.Shield,
            VoiceBarStateKind.KeptRaw => CapsuleIconKind.Info,
            VoiceBarStateKind.ErrorNoMicPermission
                or VoiceBarStateKind.ErrorNoModels
                or VoiceBarStateKind.ErrorDownloadIncomplete
                or VoiceBarStateKind.ErrorServerUnreachable => CapsuleIconKind.Warning,
            _ => CapsuleIconKind.None,
        };

        string note = string.Empty;
        string text = string.Empty;
        string actionLabel = string.Empty;

        if (isLive)
        {
            bool lockedWithHint = (kind == VoiceBarStateKind.LockedRecording || state.IsLocked) && state.ShowLockHint;
            if (lockedWithHint)
            {
                bool startsAscii = hotkey.Length > 0 && char.IsAsciiLetter(hotkey[0]);
                text = $"再按{(startsAscii ? " " : string.Empty)}{hotkey} 结束";
            }
            else
            {
                if (isEdit && isWhisper) note = "改写 · 轻声";
                else if (isEdit) note = "改写";
                else if (isWhisper) note = "轻声";

                text = VoiceBarState.TruncateDraftTail(state.DraftText);
            }
        }
        else if (kind == VoiceBarStateKind.Processing)
        {
            if (state.ShowSlowProcessingLabel)
            {
                note = !string.IsNullOrWhiteSpace(state.StatusText)
                    ? state.StatusText
                    : (!state.IsPolishingStage
                        ? "识别中"
                        : state.Mode switch
                        {
                            DictationMode.Translation => "翻译中",
                            DictationMode.SelectionEdit => "改写中",
                            _ => "润色中",
                        });
            }
        }
        else if (kind == VoiceBarStateKind.PreparingModels)
        {
            note = !string.IsNullOrWhiteSpace(state.StatusText) ? state.StatusText : "正在准备模型";
        }
        else if (kind == VoiceBarStateKind.ModelsDownloading)
        {
            note = !string.IsNullOrWhiteSpace(state.StatusText)
                ? state.StatusText
                : $"模型还在下载，{Math.Clamp(state.DownloadPercent ?? 0, 0, 100)}%";
        }
        else if (kind == VoiceBarStateKind.Done)
        {
            // Spec Section 7.2: Done fades out immediately, NEVER shows "完成".
        }
        else if (kind == VoiceBarStateKind.Copied)
        {
            text = !string.IsNullOrWhiteSpace(state.StatusText) ? state.StatusText : "已复制，按 Ctrl+V 粘贴";
        }
        else if (kind == VoiceBarStateKind.AdminWindowCopied)
        {
            text = !string.IsNullOrWhiteSpace(state.StatusText) ? state.StatusText : "管理员窗口不能直接写入，已复制";
        }
        else if (kind == VoiceBarStateKind.KeptRaw)
        {
            text = !string.IsNullOrWhiteSpace(state.StatusText) ? state.StatusText : "已保留原话";
            actionLabel = !string.IsNullOrWhiteSpace(state.ActionButtonText) ? state.ActionButtonText : "复制成稿";
        }
        else if (kind is VoiceBarStateKind.ErrorNoMicPermission
            or VoiceBarStateKind.ErrorNoModels
            or VoiceBarStateKind.ErrorDownloadIncomplete
            or VoiceBarStateKind.ErrorServerUnreachable)
        {
            text = !string.IsNullOrWhiteSpace(state.StatusText)
                ? state.StatusText
                : kind switch
                {
                    VoiceBarStateKind.ErrorNoMicPermission => "需要麦克风权限",
                    VoiceBarStateKind.ErrorNoModels => "还没有模型",
                    VoiceBarStateKind.ErrorDownloadIncomplete => "模型没下载完",
                    _ => "连不上 llama.cpp",
                };

            bool wantsAction = !string.IsNullOrWhiteSpace(state.ActionButtonText)
                || kind != VoiceBarStateKind.ErrorServerUnreachable
                || state.ActionTargetSettingsPane is not null;
            actionLabel = wantsAction
                ? (!string.IsNullOrWhiteSpace(state.ActionButtonText) ? state.ActionButtonText : "打开设置")
                : string.Empty;
        }

        string langBadge = isTrans
            ? (!string.IsNullOrWhiteSpace(state.TargetLanguageBadge) ? state.TargetLanguageBadge : "EN")
            : string.Empty;

        return new ResolvedCapsuleModel(
            ShowWaveformOrDots: showWave,
            IsLiveWave: isLive,
            IsWhisper: isWhisper,
            Icon: icon,
            Note: note,
            Text: text,
            ShowLanguageBadge: isTrans && !string.IsNullOrEmpty(langBadge),
            LanguageBadge: langBadge,
            ShowShiftTip: isTrans && isLive && state.ShowShiftLanguageTip,
            ActionButtonLabel: actionLabel);
    }

    private void DrawWaveformOrDots(
        nint rt,
        nint brush,
        float startX,
        float centerY,
        bool isLiveWave,
        bool isWhisper,
        IReadOnlyList<float> waveformLevels,
        double animTimeSeconds,
        VoiceBarThemeColors theme,
        float contentOpacity)
    {
        if (isLiveWave)
        {
            bool hasLiveVariation = false;
            if (waveformLevels.Count >= WaveformBarCount)
            {
                float first = waveformLevels[0];
                for (int i = 1; i < WaveformBarCount; i++)
                {
                    if (MathF.Abs(waveformLevels[i] - first) > 0.01f)
                    {
                        hasLiveVariation = true;
                        break;
                    }
                }
            }

            float k = isWhisper ? WhisperBarScale : 1.0f;
            Brush_SetColor(brush, ScaleAlpha(theme.Text, contentOpacity));

            for (int i = 0; i < WaveformBarCount; i++)
            {
                float barH;
                if (hasLiveVariation)
                {
                    float norm = Math.Clamp(waveformLevels[i], 0.0f, 1.0f);
                    barH = Math.Max(WaveformMinBarHeightDip, norm * WaveformMaxBarHeightDip * k);
                }
                else
                {
                    // Resting / animated fallback silhouette matching VoiceBar.dc.html
                    float baseH = Math.Max(WaveformMinBarHeightDip, MathF.Round(RestingBarHeights[i] * k));
                    if (animTimeSeconds > 0.0)
                    {
                        double period = 0.42 + ((i * 37) % 11) / 24.0;
                        double phaseOffset = ((i * 53) % 17) / 20.0;
                        double wave = 0.5 + 0.5 * Math.Sin(((animTimeSeconds + phaseOffset) / period) * Math.PI);
                        float scale = (float)(0.45 + 0.55 * wave);
                        barH = Math.Max(WaveformMinBarHeightDip, baseH * scale);
                    }
                    else
                    {
                        barH = baseH;
                    }
                }

                float x = startX + i * (WaveformBarWidthDip + WaveformBarGapDip);
                float y = centerY - barH * 0.5f;
                D2D1_RECT_F rect = new(x, y, x + WaveformBarWidthDip, y + barH);
                RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(rect, WaveformBarRadiusDip, WaveformBarRadiusDip), brush);
            }
        }
        else
        {
            // 9 processing dots (2x2), 1.1s cycle, 0.07s left-to-right stagger, 0.35 -> 1.0 -> 0.35
            const double cycle = 1.1;
            const double stagger = 0.07;

            for (int i = 0; i < WaveformBarCount; i++)
            {
                double t = (animTimeSeconds - i * stagger) % cycle;
                if (t < 0.0) t += cycle;
                double frac = t / cycle; // 0..1

                float dotOpacity;
                if (frac <= 0.30)
                {
                    double p = frac / 0.30;
                    double eased = 0.5 - 0.5 * Math.Cos(p * Math.PI);
                    dotOpacity = (float)(0.35 + 0.65 * eased);
                }
                else if (frac <= 0.60)
                {
                    double p = (frac - 0.30) / 0.30;
                    double eased = 0.5 - 0.5 * Math.Cos(p * Math.PI);
                    dotOpacity = (float)(1.0 - 0.65 * eased);
                }
                else
                {
                    dotOpacity = 0.35f;
                }

                Brush_SetColor(brush, ScaleAlpha(theme.Text, contentOpacity * dotOpacity));
                float x = startX + i * (WaveformBarWidthDip + WaveformBarGapDip);
                float y = centerY - 1.0f;
                D2D1_RECT_F rect = new(x, y, x + 2.0f, y + 2.0f);
                RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(rect, 1.0f, 1.0f), brush);
            }
        }
    }

    private void DrawCapsuleIcon(
        nint rt,
        nint brush,
        CapsuleIconKind icon,
        float x,
        float y,
        VoiceBarThemeColors theme,
        float contentOpacity)
    {
        nint geom = icon switch
        {
            CapsuleIconKind.Copy => _geomCopy,
            CapsuleIconKind.Shield => _geomShield,
            CapsuleIconKind.Info => _geomInfoFilled,
            CapsuleIconKind.Warning => _geomWarningFilled,
            _ => 0,
        };

        if (geom == 0)
        {
            return;
        }

        D2D1ColorF color = icon == CapsuleIconKind.Warning ? theme.WarningIcon : theme.Text;
        DrawScaledGeometry(rt, brush, geom, x, y, IconSizeDip, ScaleAlpha(color, contentOpacity));
    }

    private static void DrawScaledGeometry(
        nint rt,
        nint brush,
        nint pathGeometry,
        float x,
        float y,
        float targetSizeDip,
        D2D1ColorF color)
    {
        float scale = targetSizeDip / 20.0f;
        D2D1_MATRIX_3X2_F iconTransform = D2D1_MATRIX_3X2_F.ScaleAndTranslate(scale, scale, x, y);

        // Save current transform (identity or scale) by querying slot [31] GetTransform
        void** vtbl = *(void***)rt;
        D2D1_MATRIX_3X2_F prevTransform = default;
        ((delegate* unmanaged[Stdcall]<nint, D2D1_MATRIX_3X2_F*, void>)vtbl[31])(rt, &prevTransform);

        D2D1_MATRIX_3X2_F combined = Multiply(iconTransform, prevTransform);
        RT_SetTransform(rt, combined);
        Brush_SetColor(brush, color);
        RT_FillGeometry(rt, pathGeometry, brush);
        RT_SetTransform(rt, prevTransform);
    }

    private float MeasureSingleLineWidth(string text, nint format)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        nint layout = DWrite_CreateTextLayout(_dwriteFactory, text, format, 4000f, 100f);
        try
        {
            DWRITE_TEXT_METRICS m = TextLayout_GetMetrics(layout);
            return MathF.Ceiling(m.WidthIncludingTrailingWhitespace);
        }
        finally
        {
            Release(layout);
        }
    }

    private float MeasureKeycapWidth(string text)
    {
        float textW = MeasureSingleLineWidth(text, _format11Keycap);
        return MathF.Ceiling(textW) + 10.0f; // 5px left + 5px right padding
    }

    private void DrawKeycap(
        nint rt,
        nint brush,
        string label,
        float x,
        float y,
        float width,
        D2D1ColorF bgColor,
        D2D1ColorF textColor)
    {
        D2D1_RECT_F rect = new(x, y, x + width, y + KeycapHeightDip);
        Brush_SetColor(brush, bgColor);
        RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(rect, KeycapCornerRadiusDip, KeycapCornerRadiusDip), brush);

        nint layout = DWrite_CreateTextLayout(_dwriteFactory, label, _format11Keycap, width, KeycapHeightDip);
        try
        {
            Brush_SetColor(brush, textColor);
            RT_DrawTextLayout(rt, x, y - 0.5f, layout, brush);
        }
        finally
        {
            Release(layout);
        }
    }

    private void DrawSingleLineText(
        nint rt,
        nint brush,
        string text,
        nint format,
        float x,
        float y,
        float maxWidth,
        float height,
        D2D1ColorF color)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        nint layout = DWrite_CreateTextLayout(_dwriteFactory, text, format, Math.Max(1f, maxWidth), Math.Max(1f, height));
        try
        {
            Brush_SetColor(brush, color);
            RT_DrawTextLayout(rt, x, y, layout, brush, D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
        finally
        {
            Release(layout);
        }
    }

    private void DrawCenteredText(
        nint rt,
        nint brush,
        string text,
        nint format,
        D2D1_RECT_F rect,
        D2D1ColorF color)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        nint layout = DWrite_CreateTextLayout(_dwriteFactory, text, format, rect.Width, rect.Height);
        try
        {
            DWRITE_TEXT_METRICS m = TextLayout_GetMetrics(layout);
            float tx = rect.Left + Math.Max(0f, (rect.Width - m.WidthIncludingTrailingWhitespace) * 0.5f);
            Brush_SetColor(brush, color);
            RT_DrawTextLayout(rt, tx, rect.Top, layout, brush);
        }
        finally
        {
            Release(layout);
        }
    }

    private static D2D1ColorF ComputeLanguageBadgeColor(VoiceBarThemeColors theme, double flashAgeSeconds)
    {
        // @keyframes vblang { 0%, 50% { color: #fff } 100% { color: SecondaryText } } over 1.2s ease-out
        if (flashAgeSeconds < 0.0 || flashAgeSeconds >= 1.2)
        {
            return theme.SecondaryText;
        }

        if (flashAgeSeconds <= 0.6)
        {
            return theme.Text;
        }

        float p = (float)((flashAgeSeconds - 0.6) / 0.6);
        float eased = 1.0f - (1.0f - p) * (1.0f - p); // ease-out quadratic
        return D2D1ColorF.Lerp(theme.Text, theme.SecondaryText, eased);
    }

    private static void ApplyCenteredScaleTransform(nint rt, D2D1_RECT_F capsuleRect, float scale)
    {
        if (MathF.Abs(scale - 1.0f) < 0.0005f)
        {
            RT_SetTransform(rt, D2D1_MATRIX_3X2_F.Identity);
            return;
        }

        float cx = (capsuleRect.Left + capsuleRect.Right) * 0.5f;
        float cy = (capsuleRect.Top + capsuleRect.Bottom) * 0.5f;
        D2D1_MATRIX_3X2_F m = new()
        {
            M11 = scale,
            M22 = scale,
            M31 = cx * (1.0f - scale),
            M32 = cy * (1.0f - scale),
        };
        RT_SetTransform(rt, m);
    }

    private static D2D1_MATRIX_3X2_F Multiply(D2D1_MATRIX_3X2_F a, D2D1_MATRIX_3X2_F b) => new()
    {
        M11 = a.M11 * b.M11 + a.M12 * b.M21,
        M12 = a.M11 * b.M12 + a.M12 * b.M22,
        M21 = a.M21 * b.M11 + a.M22 * b.M21,
        M22 = a.M21 * b.M12 + a.M22 * b.M22,
        M31 = a.M31 * b.M11 + a.M32 * b.M21 + b.M31,
        M32 = a.M31 * b.M12 + a.M32 * b.M22 + b.M32,
    };

    private static D2D1ColorF ScaleAlpha(D2D1ColorF c, float opacity) =>
        opacity >= 0.999f ? c : c.WithAlpha(c.A * opacity);

    /// <summary>
    /// Computes an analytical antialiased rounded-rectangle alpha mask and applies a fast 2-pass
    /// separable Gaussian blur matching CSS <c>box-shadow: 0 4px 14px rgba(0,0,0,opacity)</c>.
    /// </summary>
    private static byte[] GenerateRoundedRectShadow(
        int widthPx,
        int heightPx,
        float rectLeftPx,
        float rectTopPx,
        float rectWidthPx,
        float rectHeightPx,
        float cornerRadiusPx,
        float blurRadiusPx,
        float shadowOpacity)
    {
        float[] src = new float[widthPx * heightPx];
        float halfW = rectWidthPx * 0.5f;
        float halfH = rectHeightPx * 0.5f;
        float centerX = rectLeftPx + halfW;
        float centerY = rectTopPx + halfH;
        float r = Math.Min(cornerRadiusPx, Math.Min(halfW, halfH));
        float innerHalfW = Math.Max(0f, halfW - r);
        float innerHalfH = Math.Max(0f, halfH - r);

        for (int y = 0; y < heightPx; y++)
        {
            float dy = MathF.Abs((y + 0.5f) - centerY) - innerHalfH;
            float qy = Math.Max(dy, 0f);
            int rowOffset = y * widthPx;
            for (int x = 0; x < widthPx; x++)
            {
                float dx = MathF.Abs((x + 0.5f) - centerX) - innerHalfW;
                float qx = Math.Max(dx, 0f);
                float sdf = MathF.Sqrt(qx * qx + qy * qy) + Math.Min(Math.Max(dx, dy), 0f) - r;
                float cov = Math.Clamp(0.5f - sdf, 0f, 1f);
                src[rowOffset + x] = cov;
            }
        }

        // CSS blur radius ~= 2 * sigma
        float sigma = Math.Max(1.0f, blurRadiusPx * 0.5f);
        int kernelRadius = Math.Clamp((int)MathF.Ceiling(sigma * 2.2f), 1, 48);
        float[] kernel = new float[kernelRadius * 2 + 1];
        float invTwoSigmaSq = 1.0f / (2.0f * sigma * sigma);
        float sum = 0f;
        for (int k = -kernelRadius; k <= kernelRadius; k++)
        {
            float w = MathF.Exp(-(k * k) * invTwoSigmaSq);
            kernel[k + kernelRadius] = w;
            sum += w;
        }

        float invSum = 1.0f / sum;
        for (int k = 0; k < kernel.Length; k++)
        {
            kernel[k] *= invSum;
        }

        // Horizontal pass
        float[] tmp = new float[widthPx * heightPx];
        for (int y = 0; y < heightPx; y++)
        {
            int rowOffset = y * widthPx;
            for (int x = 0; x < widthPx; x++)
            {
                float acc = 0f;
                int kMin = Math.Max(-kernelRadius, -x);
                int kMax = Math.Min(kernelRadius, widthPx - 1 - x);
                for (int k = kMin; k <= kMax; k++)
                {
                    acc += src[rowOffset + x + k] * kernel[k + kernelRadius];
                }

                tmp[rowOffset + x] = acc;
            }
        }

        // Vertical pass directly into premultiplied black PBGRA buffer (R=G=B=0, A=alpha)
        byte[] bgra = new byte[widthPx * heightPx * 4];
        float scale = Math.Clamp(shadowOpacity, 0f, 1f) * 255.0f;
        for (int y = 0; y < heightPx; y++)
        {
            int kMin = Math.Max(-kernelRadius, -y);
            int kMax = Math.Min(kernelRadius, heightPx - 1 - y);
            int dstRow = y * widthPx * 4;
            for (int x = 0; x < widthPx; x++)
            {
                float acc = 0f;
                for (int k = kMin; k <= kMax; k++)
                {
                    acc += tmp[(y + k) * widthPx + x] * kernel[k + kernelRadius];
                }

                int alpha = (int)MathF.Round(acc * scale);
                if (alpha > 0)
                {
                    bgra[dstRow + x * 4 + 3] = (byte)Math.Min(255, alpha);
                }
            }
        }

        return bgra;
    }

    public void Dispose()
    {
        lock (_renderLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            SafeRelease(ref _geomArrowUndo);
            SafeRelease(ref _geomWarningFilled);
            SafeRelease(ref _geomInfoFilled);
            SafeRelease(ref _geomShield);
            SafeRelease(ref _geomCopy);
            SafeRelease(ref _ellipsisTrimmingSign);
            SafeRelease(ref _format14BodyWrap);
            SafeRelease(ref _format11Keycap);
            SafeRelease(ref _format13Ellipsis);
            SafeRelease(ref _format13Single);
            SafeRelease(ref _wicFactory);
            SafeRelease(ref _dwriteFactory);
            SafeRelease(ref _d2dFactory);
        }
    }

    private enum CapsuleIconKind
    {
        None,
        Copy,
        Shield,
        Info,
        Warning,
    }

    private enum CapsuleSlotKind
    {
        Wave,
        Icon,
        Note,
        Text,
        LanguageBadge,
        ShiftTip,
        ActionButton,
    }

    private readonly record struct ResolvedCapsuleModel(
        bool ShowWaveformOrDots,
        bool IsLiveWave,
        bool IsWhisper,
        CapsuleIconKind Icon,
        string Note,
        string Text,
        bool ShowLanguageBadge,
        string LanguageBadge,
        bool ShowShiftTip,
        string ActionButtonLabel);
}
