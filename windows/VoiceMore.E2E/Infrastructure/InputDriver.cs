using System.Runtime.InteropServices;
using VoiceMore.Platform.Interop;

namespace VoiceMore.E2E.Infrastructure;

/// <summary>
/// Real foreground Win32 <c>SendInput</c> keyboard and mouse driver using <c>dwExtraInfo = 0</c>
/// so VoiceMore's production <c>WH_KEYBOARD_LL</c> hook processes every keystroke as genuine user input.
/// </summary>
public static partial class InputDriver
{
    public const ushort VkBack = 0x08;
    public const ushort VkTab = 0x09;
    public const ushort VkReturn = 0x0D;
    public const ushort VkEscape = 0x1B;
    public const ushort VkSpace = 0x20;
    public const ushort VkLeft = 0x25;
    public const ushort VkUp = 0x26;
    public const ushort VkRight = 0x27;
    public const ushort VkDown = 0x28;
    public const ushort VkDelete = 0x2E;
    public const ushort VkF4 = 0x73;
    public const ushort VkF8 = 0x77;
    public const ushort VkLShift = 0xA0;
    public const ushort VkRShift = 0xA1;
    public const ushort VkLControl = 0xA2;
    public const ushort VkRControl = 0xA3;
    public const ushort VkLMenu = 0xA4;
    public const ushort VkRMenu = 0xA5;

    private const uint MOUSEEVENTF_MOVE = 0x0001u;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002u;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004u;
    private const uint MOUSEEVENTF_WHEEL = 0x0800u;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000u;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000u;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    public static void KeyDown(ushort vk, ushort scanCode = 0, bool extended = false)
    {
        ushort scan = scanCode != 0 ? scanCode : ResolveScanCode(vk);
        uint flags = extended ? Win32Native.KEYEVENTF_EXTENDEDKEY : 0u;
        SendSingleKeyboard(vk, scan, flags);
    }

    public static void KeyUp(ushort vk, ushort scanCode = 0, bool extended = false)
    {
        ushort scan = scanCode != 0 ? scanCode : ResolveScanCode(vk);
        uint flags = Win32Native.KEYEVENTF_KEYUP | (extended ? Win32Native.KEYEVENTF_EXTENDEDKEY : 0u);
        SendSingleKeyboard(vk, scan, flags);
    }

    public static async Task KeyTapAsync(ushort vk, int holdMs = 35, ushort scanCode = 0, bool extended = false)
    {
        KeyDown(vk, scanCode, extended);
        if (holdMs > 0)
        {
            await Task.Delay(holdMs).ConfigureAwait(false);
        }

        KeyUp(vk, scanCode, extended);
    }

    public static void RightAltDown() => KeyDown(VkRMenu, scanCode: 0x38, extended: true);
    public static void RightAltUp() => KeyUp(VkRMenu, scanCode: 0x38, extended: true);
    public static void LeftShiftDown() => KeyDown(VkLShift, scanCode: 0x2A, extended: false);
    public static void LeftShiftUp() => KeyUp(VkLShift, scanCode: 0x2A, extended: false);
    public static void LeftCtrlDown() => KeyDown(VkLControl, scanCode: 0x1D, extended: false);
    public static void LeftCtrlUp() => KeyUp(VkLControl, scanCode: 0x1D, extended: false);
    public static void LeftAltDown() => KeyDown(VkLMenu, scanCode: 0x38, extended: false);
    public static void LeftAltUp() => KeyUp(VkLMenu, scanCode: 0x38, extended: false);

    public static async Task SendCtrlKeyAsync(char asciiUpper, int holdMs = 35)
    {
        ushort vk = char.ToUpperInvariant(asciiUpper);
        LeftCtrlDown();
        await Task.Delay(25).ConfigureAwait(false);
        try
        {
            await KeyTapAsync(vk, holdMs).ConfigureAwait(false);
        }
        finally
        {
            await Task.Delay(20).ConfigureAwait(false);
            LeftCtrlUp();
        }
    }

    public static async Task SendAltKeyAsync(ushort vk, bool extendedKey = false, int holdMs = 35)
    {
        LeftAltDown();
        await Task.Delay(25).ConfigureAwait(false);
        try
        {
            await KeyTapAsync(vk, holdMs, extended: extendedKey).ConfigureAwait(false);
        }
        finally
        {
            await Task.Delay(20).ConfigureAwait(false);
            LeftAltUp();
        }
    }

    public static async Task TypeUnicodeTextAsync(string text, int charDelayMs = 8)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (char ch in text)
        {
            SendUnicodeChar(ch);
            if (charDelayMs > 0)
            {
                await Task.Delay(charDelayMs).ConfigureAwait(false);
            }
        }
    }

    private static unsafe void SendUnicodeChar(char ch)
    {
        Win32Native.INPUT* pair = stackalloc Win32Native.INPUT[2];
        pair[0] = Win32Native.INPUT.CreateKeyboard(0, ch, Win32Native.KEYEVENTF_UNICODE, extraInfo: 0);
        pair[1] = Win32Native.INPUT.CreateKeyboard(0, ch, Win32Native.KEYEVENTF_UNICODE | Win32Native.KEYEVENTF_KEYUP, extraInfo: 0);
        _ = Win32Native.SendInput(2u, pair, sizeof(Win32Native.INPUT));
    }

    public static async Task ClearAndTypeTextAsync(string text)
    {
        await SendCtrlKeyAsync('A').ConfigureAwait(false);
        await Task.Delay(40).ConfigureAwait(false);
        await KeyTapAsync(VkBack, 25).ConfigureAwait(false);
        await Task.Delay(40).ConfigureAwait(false);
        await TypeUnicodeTextAsync(text).ConfigureAwait(false);
    }

    public static async Task MoveMouseScreenAsync(int screenX, int screenY)
    {
        (int absX, int absY) = ToAbsoluteVirtualCoords(screenX, screenY);
        SendSingleMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        await Task.Delay(35).ConfigureAwait(false);
    }

    public static async Task ClickScreenAsync(int screenX, int screenY, int holdMs = 35)
    {
        (int absX, int absY) = ToAbsoluteVirtualCoords(screenX, screenY);
        SendSingleMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        await Task.Delay(35).ConfigureAwait(false);

        SendSingleMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        await Task.Delay(holdMs).ConfigureAwait(false);

        SendSingleMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_LEFTUP | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        await Task.Delay(40).ConfigureAwait(false);
    }

    public static async Task ScrollWheelAtScreenAsync(int screenX, int screenY, int wheelDelta)
    {
        (int absX, int absY) = ToAbsoluteVirtualCoords(screenX, screenY);
        SendSingleMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        await Task.Delay(30).ConfigureAwait(false);
        SendSingleMouse(absX, absY, MOUSEEVENTF_WHEEL | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, unchecked((uint)wheelDelta));
        await Task.Delay(180).ConfigureAwait(false);
    }

    private static unsafe void SendSingleMouse(int absX, int absY, uint flags, uint mouseData = 0)
    {
        Win32Native.INPUT input = CreateMouse(absX, absY, flags, mouseData);
        _ = Win32Native.SendInput(1u, &input, sizeof(Win32Native.INPUT));
    }

    /// <summary>
    /// Guarantees no modifier keys are left stuck down on the desktop after any test failure or abort.
    /// </summary>
    public static void ReleaseAllModifiersSafe()
    {
        TryReleaseIfDown(VkRMenu, 0x38, extended: true);
        TryReleaseIfDown(VkLMenu, 0x38, extended: false);
        TryReleaseIfDown(VkLShift, 0x2A, extended: false);
        TryReleaseIfDown(VkRShift, 0x36, extended: false);
        TryReleaseIfDown(VkLControl, 0x1D, extended: false);
        TryReleaseIfDown(VkRControl, 0x1D, extended: true);
    }

    private static void TryReleaseIfDown(ushort vk, ushort scan, bool extended)
    {
        if ((Win32Native.GetAsyncKeyState(vk) & 0x8000) != 0)
        {
            KeyUp(vk, scan, extended);
        }
    }

    private static unsafe void SendSingleKeyboard(ushort vk, ushort scan, uint flags)
    {
        Win32Native.INPUT input = Win32Native.INPUT.CreateKeyboard(vk, scan, flags, extraInfo: 0);
        _ = Win32Native.SendInput(1u, &input, sizeof(Win32Native.INPUT));
    }

    private static ushort ResolveScanCode(ushort vk)
    {
        uint mapped = Win32Native.MapVirtualKeyExW(vk, Win32Native.MAPVK_VK_TO_VSC, 0);
        return (ushort)(mapped & 0xFFu);
    }

    private static (int AbsX, int AbsY) ToAbsoluteVirtualCoords(int screenX, int screenY)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        int absX = (int)Math.Round(((screenX - vx) * 65535.0) / Math.Max(1, vw - 1));
        int absY = (int)Math.Round(((screenY - vy) * 65535.0) / Math.Max(1, vh - 1));
        return (Math.Clamp(absX, 0, 65535), Math.Clamp(absY, 0, 65535));
    }

    private static Win32Native.INPUT CreateMouse(int dx, int dy, uint flags, uint mouseData = 0) => new()
    {
        Type = Win32Native.INPUT_MOUSE,
        U = new Win32Native.INPUTUNION
        {
            Mi = new Win32Native.MOUSEINPUT
            {
                Dx = dx,
                Dy = dy,
                MouseData = mouseData,
                DwFlags = flags,
                Time = 0,
                DwExtraInfo = 0,
            },
        },
    };

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);
}
