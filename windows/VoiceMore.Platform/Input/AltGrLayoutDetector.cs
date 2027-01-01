using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Input;

/// <summary>
/// Inspects the active foreground (or current thread) Windows keyboard layout (<c>HKL</c>)
/// via <see cref="Win32Native.VkKeyScanExW"/> and <see cref="Win32Native.ToUnicodeEx"/> to determine
/// whether Right Alt acts as <c>AltGr</c> (<c>Ctrl+Alt</c> producing printable characters or dead keys,
/// such as on German, French, Spanish, UK, Polish, and US-International layouts).
/// Used by <see cref="VoiceMore.Core.Input.FnFallbackPolicy"/> to recommend <c>右 Ctrl</c> instead of <c>右 Alt</c>.
/// </summary>
public static class AltGrLayoutDetector
{
    // VkKeyScanExW shift-state bitmask: bit 1 (0x02) = Ctrl, bit 2 (0x04) = Alt -> 0x06 = AltGr.
    private const int VkKeyScanCtrlAltMask = 0x06;

    // Windows 10 1607+ ToUnicodeEx flag: do not modify internal dead-key keyboard state.
    private const uint ToUnicodeDoNotChangeState = 0x04u;

    private static ReadOnlySpan<char> AltGrProbeCharacters =>
    [
        '@', '€', '²', '³', '{', '[', ']', '}', '\\', '|',
        '~', 'µ', '£', '§', 'á', 'é', 'ß', 'ł', 'ą', '#',
        '^', '`', '¬', '¦', '¤', '°', 'ø', 'æ', 'đ', 'þ',
    ];

    private static ReadOnlySpan<uint> OemProbeVirtualKeys =>
    [
        0xBAu, 0xBBu, 0xBCu, 0xBDu, 0xBEu, 0xBFu, 0xC0u,
        0xDBu, 0xDCu, 0xDDu, 0xDEu, 0xDFu, 0xE2u,
    ];

    /// <summary>
    /// Returns the keyboard layout handle (<c>HKL</c>) of the current foreground window's thread,
    /// falling back to the calling thread's active layout if no foreground window is available.
    /// </summary>
    public static nint GetActiveKeyboardLayout()
    {
        nint foregroundHwnd = Win32Native.GetForegroundWindow();
        if (foregroundHwnd != 0)
        {
            uint foregroundThreadId = Win32Native.GetWindowThreadProcessId(foregroundHwnd, out _);
            if (foregroundThreadId != 0)
            {
                nint foregroundHkl = Win32Native.GetKeyboardLayout(foregroundThreadId);
                if (foregroundHkl != 0)
                {
                    return foregroundHkl;
                }
            }
        }

        return Win32Native.GetKeyboardLayout(0);
    }

    /// <summary>
    /// Returns <see langword="true"/> if the current foreground or system keyboard layout maps
    /// Right Alt to <c>AltGr</c>.
    /// </summary>
    public static bool IsAltGrLayout() => IsAltGrLayout(GetActiveKeyboardLayout());

    /// <summary>
    /// Returns <see langword="true"/> if the specified keyboard layout handle (<paramref name="hkl"/>)
    /// maps Right Alt to <c>AltGr</c> (<c>Ctrl+Alt</c> producing printable characters or dead keys).
    /// </summary>
    public static unsafe bool IsAltGrLayout(nint hkl)
    {
        if (hkl == 0)
        {
            hkl = Win32Native.GetKeyboardLayout(0);
            if (hkl == 0)
            {
                return false;
            }
        }

        // Fast path: check common European/international AltGr characters via VkKeyScanExW.
        foreach (char ch in AltGrProbeCharacters)
        {
            short scan = Win32Native.VkKeyScanExW(ch, hkl);
            if (scan != -1)
            {
                int shiftState = (scan >> 8) & 0xFF;
                if ((shiftState & VkKeyScanCtrlAltMask) == VkKeyScanCtrlAltMask)
                {
                    return true;
                }
            }
        }

        // Exhaustive check via ToUnicodeEx with simulated AltGr (Ctrl + Right Alt) state,
        // passing flag 0x04 so the calling thread's dead-key state is never mutated.
        byte* keyState = stackalloc byte[256];
        new Span<byte>(keyState, 256).Clear();
        keyState[ShortcutBinding.VkControl] = 0x80;
        keyState[ShortcutBinding.VkLControl] = 0x80;
        keyState[ShortcutBinding.VkMenu] = 0x80;
        keyState[ShortcutBinding.VkRMenu] = 0x80;

        char* charBuffer = stackalloc char[8];

        for (uint vk = '0'; vk <= '9'; vk++)
        {
            if (ProducesAltGrOutput(vk, keyState, charBuffer, 8, hkl))
            {
                return true;
            }
        }

        for (uint vk = 'A'; vk <= 'Z'; vk++)
        {
            if (ProducesAltGrOutput(vk, keyState, charBuffer, 8, hkl))
            {
                return true;
            }
        }

        foreach (uint vk in OemProbeVirtualKeys)
        {
            if (ProducesAltGrOutput(vk, keyState, charBuffer, 8, hkl))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> if any keyboard layout installed in the current session
    /// uses <c>AltGr</c>.
    /// </summary>
    public static unsafe bool HasAnyInstalledAltGrLayout()
    {
        int count = Win32Native.GetKeyboardLayoutList(0, null);
        if (count <= 0)
        {
            return false;
        }

        nint[] layouts = new nint[count];
        fixed (nint* ptr = layouts)
        {
            int fetched = Win32Native.GetKeyboardLayoutList(count, ptr);
            for (int i = 0; i < fetched; i++)
            {
                if (IsAltGrLayout(layouts[i]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static unsafe bool ProducesAltGrOutput(
        uint virtualKey,
        byte* keyState,
        char* charBuffer,
        int charBufferCapacity,
        nint hkl)
    {
        uint scanCode = Win32Native.MapVirtualKeyExW(virtualKey, Win32Native.MAPVK_VK_TO_VSC, hkl);
        int written = Win32Native.ToUnicodeEx(
            virtualKey,
            scanCode,
            keyState,
            charBuffer,
            charBufferCapacity,
            ToUnicodeDoNotChangeState,
            hkl);

        if (written > 0)
        {
            int len = Math.Min(written, charBufferCapacity);
            for (int i = 0; i < len; i++)
            {
                char c = charBuffer[i];
                if (c != '\0' && !char.IsControl(c))
                {
                    return true;
                }
            }
        }
        else if (written < 0)
        {
            // Negative return indicates a dead key produced under Ctrl+Alt (AltGr diacritic).
            char deadChar = charBuffer[0];
            if (deadChar != '\0' && !char.IsControl(deadChar))
            {
                return true;
            }
        }

        return false;
    }
}
