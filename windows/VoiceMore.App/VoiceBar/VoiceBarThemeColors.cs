using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.Win32;

namespace VoiceMore.App.VoiceBar;

public enum VoiceBarThemeMode
{
    Light,
    Dark,
    HighContrast,
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct D2D1ColorF(float r, float g, float b, float a)
{
    public readonly float R = r;
    public readonly float G = g;
    public readonly float B = b;
    public readonly float A = a;

    public static D2D1ColorF FromArgb(uint argb)
    {
        float a = ((argb >> 24) & 0xFF) / 255.0f;
        float r = ((argb >> 16) & 0xFF) / 255.0f;
        float g = ((argb >> 8) & 0xFF) / 255.0f;
        float b = (argb & 0xFF) / 255.0f;
        return new D2D1ColorF(r, g, b, a);
    }

    public static D2D1ColorF FromColorRef(uint colorRef, float alpha = 1.0f)
    {
        float r = (colorRef & 0xFF) / 255.0f;
        float g = ((colorRef >> 8) & 0xFF) / 255.0f;
        float b = ((colorRef >> 16) & 0xFF) / 255.0f;
        return new D2D1ColorF(r, g, b, alpha);
    }

    public D2D1ColorF WithAlpha(float alpha) => new(R, G, B, Math.Clamp(alpha, 0f, 1f));

    public static D2D1ColorF Lerp(D2D1ColorF from, D2D1ColorF to, float t)
    {
        float clamped = Math.Clamp(t, 0f, 1f);
        return new D2D1ColorF(
            from.R + (to.R - from.R) * clamped,
            from.G + (to.G - from.G) * clamped,
            from.B + (to.B - from.B) * clamped,
            from.A + (to.A - from.A) * clamped);
    }
}

/// <summary>
/// Resolved VoiceBar palette matching <c>Themes/VoiceBarTheme.xaml</c> verbatim across
/// Light, Dark, and Windows High Contrast modes.
/// </summary>
public sealed record VoiceBarThemeColors
{
    public required VoiceBarThemeMode Mode { get; init; }
    public required D2D1ColorF Background { get; init; }
    public required D2D1ColorF Stroke { get; init; }
    public required float StrokeWidth { get; init; }
    public required float ShadowOpacity { get; init; }
    public required D2D1ColorF Text { get; init; }
    public required D2D1ColorF SecondaryText { get; init; }
    public required D2D1ColorF ButtonBackground { get; init; }
    public required D2D1ColorF ButtonHoverBackground { get; init; }
    public required D2D1ColorF ButtonHoverText { get; init; }
    public required D2D1ColorF KeycapBackground { get; init; }
    public required D2D1ColorF PrimaryButtonBackground { get; init; }
    public required D2D1ColorF PrimaryButtonHoverBackground { get; init; }
    public required D2D1ColorF PrimaryButtonText { get; init; }
    public required D2D1ColorF PrimaryButtonKeycapBackground { get; init; }
    public required D2D1ColorF WarningIcon { get; init; }
    public required D2D1ColorF ScrollbarThumb { get; init; }

    public static VoiceBarThemeColors Light { get; } = new()
    {
        Mode = VoiceBarThemeMode.Light,
        Background = D2D1ColorF.FromArgb(0xF2181A1Du),
        Stroke = D2D1ColorF.FromArgb(0x17FFFFFFu),
        StrokeWidth = 1.0f,
        ShadowOpacity = 0.20f,
        Text = D2D1ColorF.FromArgb(0xFFFFFFFFu),
        SecondaryText = D2D1ColorF.FromArgb(0xA8FFFFFFu),
        ButtonBackground = D2D1ColorF.FromArgb(0x24FFFFFFu),
        ButtonHoverBackground = D2D1ColorF.FromArgb(0x38FFFFFFu),
        ButtonHoverText = D2D1ColorF.FromArgb(0xFFFFFFFFu),
        KeycapBackground = D2D1ColorF.FromArgb(0x24FFFFFFu),
        PrimaryButtonBackground = D2D1ColorF.FromArgb(0xFFFFFFFFu),
        PrimaryButtonHoverBackground = D2D1ColorF.FromArgb(0xFFDFE3E7u),
        PrimaryButtonText = D2D1ColorF.FromArgb(0xFF15171Au),
        PrimaryButtonKeycapBackground = D2D1ColorF.FromArgb(0x1A15171Au),
        WarningIcon = D2D1ColorF.FromArgb(0xFFFFC83Du),
        ScrollbarThumb = D2D1ColorF.FromArgb(0x66FFFFFFu),
    };

    public static VoiceBarThemeColors Dark { get; } = new()
    {
        Mode = VoiceBarThemeMode.Dark,
        Background = D2D1ColorF.FromArgb(0xF726292Du),
        Stroke = D2D1ColorF.FromArgb(0x21FFFFFFu),
        StrokeWidth = 1.0f,
        ShadowOpacity = 0.36f,
        Text = D2D1ColorF.FromArgb(0xFFFFFFFFu),
        SecondaryText = D2D1ColorF.FromArgb(0xA8FFFFFFu),
        ButtonBackground = D2D1ColorF.FromArgb(0x24FFFFFFu),
        ButtonHoverBackground = D2D1ColorF.FromArgb(0x38FFFFFFu),
        ButtonHoverText = D2D1ColorF.FromArgb(0xFFFFFFFFu),
        KeycapBackground = D2D1ColorF.FromArgb(0x24FFFFFFu),
        PrimaryButtonBackground = D2D1ColorF.FromArgb(0xFFFFFFFFu),
        PrimaryButtonHoverBackground = D2D1ColorF.FromArgb(0xFFDFE3E7u),
        PrimaryButtonText = D2D1ColorF.FromArgb(0xFF15171Au),
        PrimaryButtonKeycapBackground = D2D1ColorF.FromArgb(0x1A15171Au),
        WarningIcon = D2D1ColorF.FromArgb(0xFFFFC83Du),
        ScrollbarThumb = D2D1ColorF.FromArgb(0x66FFFFFFu),
    };

    public static VoiceBarThemeColors ForMode(VoiceBarThemeMode mode) => mode switch
    {
        VoiceBarThemeMode.Dark => Dark,
        VoiceBarThemeMode.HighContrast => CreateHighContrastFromSystem(),
        _ => Light,
    };

    public static VoiceBarThemeColors Resolve(ElementTheme requestedTheme)
    {
        if (IsHighContrastEnabled())
        {
            return CreateHighContrastFromSystem();
        }

        return requestedTheme switch
        {
            ElementTheme.Dark => Dark,
            ElementTheme.Light => Light,
            _ => IsSystemDarkTheme() ? Dark : Light,
        };
    }

    public static VoiceBarThemeColors CreateHighContrastFromSystem()
    {
        const int COLOR_WINDOW = 5;
        const int COLOR_WINDOWTEXT = 8;
        const int COLOR_HIGHLIGHT = 13;
        const int COLOR_HIGHLIGHTTEXT = 14;
        const int COLOR_BTNFACE = 15;
        const int COLOR_GRAYTEXT = 17;

        D2D1ColorF windowBg = D2D1ColorF.FromColorRef(GetSysColor(COLOR_WINDOW));
        D2D1ColorF windowText = D2D1ColorF.FromColorRef(GetSysColor(COLOR_WINDOWTEXT));
        D2D1ColorF grayText = D2D1ColorF.FromColorRef(GetSysColor(COLOR_GRAYTEXT));
        D2D1ColorF btnFace = D2D1ColorF.FromColorRef(GetSysColor(COLOR_BTNFACE));
        D2D1ColorF highlight = D2D1ColorF.FromColorRef(GetSysColor(COLOR_HIGHLIGHT));
        D2D1ColorF highlightText = D2D1ColorF.FromColorRef(GetSysColor(COLOR_HIGHLIGHTTEXT));

        return new VoiceBarThemeColors
        {
            Mode = VoiceBarThemeMode.HighContrast,
            Background = windowBg,
            Stroke = windowText,
            StrokeWidth = 1.0f,
            ShadowOpacity = 0.0f,
            Text = windowText,
            SecondaryText = grayText,
            ButtonBackground = btnFace,
            ButtonHoverBackground = highlight,
            ButtonHoverText = highlightText,
            KeycapBackground = btnFace,
            PrimaryButtonBackground = highlight,
            PrimaryButtonHoverBackground = highlight,
            PrimaryButtonText = highlightText,
            PrimaryButtonKeycapBackground = highlightText.WithAlpha(0.18f),
            WarningIcon = windowText,
            ScrollbarThumb = windowText,
        };
    }

    public static bool IsHighContrastEnabled()
    {
        const uint SPI_GETHIGHCONTRAST = 0x0042u;
        const uint HCF_HIGHCONTRASTON = 0x00000001u;

        HIGHCONTRASTW hc = new()
        {
            CbSize = (uint)Marshal.SizeOf<HIGHCONTRASTW>(),
        };

        return SystemParametersInfoW(SPI_GETHIGHCONTRAST, hc.CbSize, ref hc, 0)
            && (hc.DwFlags & HCF_HIGHCONTRASTON) != 0;
    }

    public static bool AreClientAnimationsEnabled()
    {
        const uint SPI_GETCLIENTAREAANIMATION = 0x1042u;
        int enabled = 1;
        return !SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, ref enabled, 0) || enabled != 0;
    }

    public static bool IsSystemDarkTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int value)
            {
                return value == 0;
            }
        }
        catch
        {
            // Fall back to Light theme when registry query fails.
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIGHCONTRASTW
    {
        public uint CbSize;
        public uint DwFlags;
        public nint LpszDefaultScheme;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref HIGHCONTRASTW pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref int pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int nIndex);
}
