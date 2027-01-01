using System.Runtime.InteropServices;
using System.Text;

namespace VoiceMore.Platform.Interop;

/// <summary>
/// Shared Win32 constants, native structures, delegates, and P/Invoke declarations
/// used across <c>VoiceMore.Platform</c>.
/// </summary>
public static partial class Win32Native
{
    #region VoiceMore Protocol & Synthetic Event Constants

    /// <summary>
    /// ASCII <c>"VMOR"</c> (<c>0x564D4F52</c>, decimal <c>1447907154</c>) stamped into
    /// <see cref="KEYBDINPUT.DwExtraInfo"/> so low-level hooks recognize VoiceMore-synthesized keystrokes.
    /// </summary>
    public const uint SyntheticEventMarker = 0x564D4F52u;

    /// <summary>Pointer-sized representation of <see cref="SyntheticEventMarker"/>.</summary>
    public static readonly nuint SyntheticEventMarkerPtr = SyntheticEventMarker;

    /// <summary>Windows clipboard suppression format: excludes transient paste content from clipboard monitors.</summary>
    public const string ClipboardFormatExcludeFromMonitor = "ExcludeClipboardContentFromMonitorProcessing";

    /// <summary>Windows clipboard suppression format: excludes transient paste content from Win+V Clipboard History.</summary>
    public const string ClipboardFormatCanIncludeInHistory = "CanIncludeInClipboardHistory";

    /// <summary>Windows clipboard suppression format: excludes transient paste content from cloud clipboard sync.</summary>
    public const string ClipboardFormatCanUploadToCloud = "CanUploadClipboardDataToCloud";

    #endregion

    #region Common Error & HRESULT Constants

    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_NOINTERFACE = unchecked((int)0x80004002);
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int E_INVALIDARG = unchecked((int)0x80070057);
    public const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    public const int ERROR_SUCCESS = 0;
    public const int ERROR_FILE_NOT_FOUND = 2;
    public const int ERROR_ACCESS_DENIED = 5;
    public const int ERROR_INSUFFICIENT_BUFFER = 122;
    public const int ERROR_CANCELLED = 1223;
    public const int ERROR_CLASS_ALREADY_EXISTS = 1410;

    #endregion

    #region Window Handles, Messages, Styles & Positioning

    public static readonly nint HWND_TOP = 0;
    public static readonly nint HWND_BOTTOM = 1;
    public static readonly nint HWND_TOPMOST = -1;
    public static readonly nint HWND_NOTOPMOST = -2;
    public static readonly nint HWND_MESSAGE = -3;

    public const uint WM_NULL = 0x0000;
    public const uint WM_CREATE = 0x0001;
    public const uint WM_DESTROY = 0x0002;
    public const uint WM_ACTIVATE = 0x0006;
    public const uint WM_CLOSE = 0x0010;
    public const uint WM_QUIT = 0x0012;
    public const uint WM_SETTINGCHANGE = 0x001A;
    public const uint WM_COPYDATA = 0x004A;
    public const uint WM_INPUTLANGCHANGE = 0x0051;
    public const uint WM_CONTEXTMENU = 0x007B;
    public const uint WM_INPUT = 0x00FF;
    public const uint WM_KEYDOWN = 0x0100;
    public const uint WM_KEYUP = 0x0101;
    public const uint WM_CHAR = 0x0102;
    public const uint WM_SYSKEYDOWN = 0x0104;
    public const uint WM_SYSKEYUP = 0x0105;
    public const uint WM_COMMAND = 0x0111;
    public const uint WM_TIMER = 0x0113;
    public const uint WM_MOUSEMOVE = 0x0200;
    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint WM_LBUTTONDBLCLK = 0x0203;
    public const uint WM_RBUTTONDOWN = 0x0204;
    public const uint WM_RBUTTONUP = 0x0205;
    public const uint WM_RBUTTONDBLCLK = 0x0206;
    public const uint WM_MBUTTONDOWN = 0x0207;
    public const uint WM_MBUTTONUP = 0x0208;
    public const uint WM_MOUSEWHEEL = 0x020A;
    public const uint WM_XBUTTONDOWN = 0x020B;
    public const uint WM_XBUTTONUP = 0x020C;
    public const uint WM_MOUSEHWHEEL = 0x020E;
    public const uint WM_POWERBROADCAST = 0x0218;
    public const uint WM_WTSSESSION_CHANGE = 0x02B1;
    public const uint WM_DPICHANGED = 0x02E0;
    public const uint WM_CLIPBOARDUPDATE = 0x031D;
    public const uint WM_USER = 0x0400;
    public const uint WM_APP = 0x8000;

    // Power broadcast wParam values
    public const nuint PBT_APMSUSPEND = 0x0004;
    public const nuint PBT_APMRESUMECRITICAL = 0x0006;
    public const nuint PBT_APMRESUMESUSPEND = 0x0007;
    public const nuint PBT_APMRESUMEAUTOMATIC = 0x0012;

    // WTS session change constants
    public const uint NOTIFY_FOR_THIS_SESSION = 0;
    public const nuint WTS_CONSOLE_CONNECT = 0x1;
    public const nuint WTS_CONSOLE_DISCONNECT = 0x2;
    public const nuint WTS_REMOTE_CONNECT = 0x3;
    public const nuint WTS_REMOTE_DISCONNECT = 0x4;
    public const nuint WTS_SESSION_LOCK = 0x7;
    public const nuint WTS_SESSION_UNLOCK = 0x8;

    // Window styles & extended styles
    public const uint WS_POPUP = 0x80000000u;
    public const uint WS_CHILD = 0x40000000u;
    public const uint WS_VISIBLE = 0x10000000u;
    public const uint WS_DISABLED = 0x08000000u;
    public const uint WS_CLIPSIBLINGS = 0x04000000u;
    public const uint WS_CLIPCHILDREN = 0x02000000u;

    public const uint WS_EX_TOPMOST = 0x00000008u;
    public const uint WS_EX_TRANSPARENT = 0x00000020u;
    public const uint WS_EX_TOOLWINDOW = 0x00000080u;
    public const uint WS_EX_LAYERED = 0x00080000u;
    public const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000u;
    public const uint WS_EX_NOACTIVATE = 0x08000000u;

    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const int GWLP_WNDPROC = -4;
    public const int GWLP_USERDATA = -21;

    public const uint SWP_NOSIZE = 0x0001u;
    public const uint SWP_NOMOVE = 0x0002u;
    public const uint SWP_NOZORDER = 0x0004u;
    public const uint SWP_NOACTIVATE = 0x0010u;
    public const uint SWP_SHOWWINDOW = 0x0040u;
    public const uint SWP_HIDEWINDOW = 0x0080u;

    public const int SW_HIDE = 0;
    public const int SW_SHOWNORMAL = 1;
    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_SHOW = 5;
    public const int SW_RESTORE = 9;

    public const uint PM_NOREMOVE = 0x0000u;
    public const uint PM_REMOVE = 0x0001u;

    public const uint GA_PARENT = 1u;
    public const uint GA_ROOT = 2u;
    public const uint GA_ROOTOWNER = 3u;

    public const uint MONITOR_DEFAULTTONULL = 0u;
    public const uint MONITOR_DEFAULTTOPRIMARY = 1u;
    public const uint MONITOR_DEFAULTTONEAREST = 2u;

    public const uint MSGFLT_RESET = 0u;
    public const uint MSGFLT_ALLOW = 1u;
    public const uint MSGFLT_DISALLOW = 2u;

    #endregion

    #region Hook, Raw Input & SendInput Constants

    public const int WH_KEYBOARD_LL = 13;
    public const int WH_MOUSE_LL = 14;
    public const int HC_ACTION = 0;

    public const uint LLKHF_EXTENDED = 0x01u;
    public const uint LLKHF_LOWER_IL_INJECTED = 0x02u;
    public const uint LLKHF_INJECTED = 0x10u;
    public const uint LLKHF_ALTDOWN = 0x20u;
    public const uint LLKHF_UP = 0x80u;

    public const uint LLMHF_INJECTED = 0x01u;
    public const uint LLMHF_LOWER_IL_INJECTED = 0x02u;

    public const uint INPUT_MOUSE = 0u;
    public const uint INPUT_KEYBOARD = 1u;
    public const uint INPUT_HARDWARE = 2u;

    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001u;
    public const uint KEYEVENTF_KEYUP = 0x0002u;
    public const uint KEYEVENTF_UNICODE = 0x0004u;
    public const uint KEYEVENTF_SCANCODE = 0x0008u;

    public const uint MAPVK_VK_TO_VSC = 0u;
    public const uint MAPVK_VSC_TO_VK = 1u;
    public const uint MAPVK_VK_TO_CHAR = 2u;
    public const uint MAPVK_VSC_TO_VK_EX = 3u;
    public const uint MAPVK_VK_TO_VSC_EX = 4u;

    public const uint RID_INPUT = 0x10000003u;
    public const uint RID_HEADER = 0x10000005u;

    public const uint RIM_TYPEMOUSE = 0u;
    public const uint RIM_TYPEKEYBOARD = 1u;
    public const uint RIM_TYPEHID = 2u;

    public const uint RIDEV_REMOVE = 0x00000001u;
    public const uint RIDEV_INPUTSINK = 0x00000100u;
    public const uint RIDEV_DEVNOTIFY = 0x00002000u;

    public const ushort RI_KEY_MAKE = 0x0000;
    public const ushort RI_KEY_BREAK = 0x0001;
    public const ushort RI_KEY_E0 = 0x0002;
    public const ushort RI_KEY_E1 = 0x0004;

    public const ushort HID_USAGE_PAGE_GENERIC = 0x01;
    public const ushort HID_USAGE_GENERIC_KEYBOARD = 0x06;
    public const ushort HID_USAGE_PAGE_CONSUMER = 0x0C;
    public const ushort HID_USAGE_CONSUMER_CONTROL = 0x01;

    public const uint RIDI_DEVICENAME = 0x20000007u;
    public const uint RIDI_DEVICEINFO = 0x2000000Bu;

    #endregion

    #region Clipboard & Global Memory Constants

    public const uint CF_TEXT = 1u;
    public const uint CF_BITMAP = 2u;
    public const uint CF_OEMTEXT = 7u;
    public const uint CF_DIB = 8u;
    public const uint CF_UNICODETEXT = 13u;
    public const uint CF_HDROP = 15u;
    public const uint CF_LOCALE = 16u;
    public const uint CF_DIBV5 = 17u;

    public const uint GMEM_FIXED = 0x0000u;
    public const uint GMEM_MOVEABLE = 0x0002u;
    public const uint GMEM_ZEROINIT = 0x0040u;
    public const uint GHND = GMEM_MOVEABLE | GMEM_ZEROINIT;

    #endregion

    #region Tray Icon, Shell & Menu Constants

    public const uint NIM_ADD = 0x00000000u;
    public const uint NIM_MODIFY = 0x00000001u;
    public const uint NIM_DELETE = 0x00000002u;
    public const uint NIM_SETFOCUS = 0x00000003u;
    public const uint NIM_SETVERSION = 0x00000004u;

    public const uint NIF_MESSAGE = 0x00000001u;
    public const uint NIF_ICON = 0x00000002u;
    public const uint NIF_TIP = 0x00000004u;
    public const uint NIF_STATE = 0x00000008u;
    public const uint NIF_INFO = 0x00000010u;
    public const uint NIF_GUID = 0x00000020u;
    public const uint NIF_REALTIME = 0x00000040u;
    public const uint NIF_SHOWTIP = 0x00000080u;

    public const uint NIIF_NONE = 0x00000000u;
    public const uint NIIF_INFO = 0x00000001u;
    public const uint NIIF_WARNING = 0x00000002u;
    public const uint NIIF_ERROR = 0x00000003u;
    public const uint NIIF_NOSOUND = 0x00000010u;

    public const uint NOTIFYICON_VERSION_4 = 4u;

    public const uint NIN_SELECT = WM_USER + 0u;
    public const uint NIN_KEYSELECT = WM_USER + 1u;
    public const uint NIN_BALLOONSHOW = WM_USER + 2u;
    public const uint NIN_BALLOONHIDE = WM_USER + 3u;
    public const uint NIN_BALLOONTIMEOUT = WM_USER + 4u;
    public const uint NIN_BALLOONUSERCLICK = WM_USER + 5u;
    public const uint NIN_POPUPOPEN = WM_USER + 6u;
    public const uint NIN_POPUPCLOSE = WM_USER + 7u;

    public const uint SEE_MASK_NOCLOSEPROCESS = 0x00000040u;
    public const uint SEE_MASK_NOASYNC = 0x00000100u;
    public const uint SEE_MASK_FLAG_NO_UI = 0x00000400u;

    public const uint IMAGE_ICON = 1u;
    public const uint LR_LOADFROMFILE = 0x00000010u;
    public const uint LR_DEFAULTSIZE = 0x00000040u;
    public const uint LR_SHARED = 0x00008000u;

    public const uint MF_STRING = 0x00000000u;
    public const uint MF_GRAYED = 0x00000001u;
    public const uint MF_CHECKED = 0x00000008u;
    public const uint MF_SEPARATOR = 0x00000800u;

    public const uint TPM_LEFTALIGN = 0x0000u;
    public const uint TPM_RIGHTBUTTON = 0x0002u;
    public const uint TPM_BOTTOMALIGN = 0x0020u;
    public const uint TPM_NONOTIFY = 0x0080u;
    public const uint TPM_RETURNCMD = 0x0100u;

    #endregion

    #region Process, Token, Synchronization, COM & Audio Constants

    public const uint PROCESS_QUERY_INFORMATION = 0x0400u;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000u;
    public const uint PROCESS_SYNCHRONIZE = 0x00100000u;

    public const uint TOKEN_QUERY = 0x0008u;
    public const uint TokenElevationTypeClass = 18u;
    public const uint TokenElevationClass = 20u;
    public const uint TokenIntegrityLevelClass = 25u;
    public const uint SECURITY_MANDATORY_HIGH_RID = 0x00003000u;

    public const uint CREATE_NO_WINDOW = 0x08000000u;
    public const uint INFINITE = 0xFFFFFFFFu;
    public const uint WAIT_OBJECT_0 = 0x00000000u;
    public const uint WAIT_TIMEOUT = 0x00000102u;
    public const uint WAIT_FAILED = 0xFFFFFFFFu;

    public const uint COINIT_MULTITHREADED = 0x0u;
    public const uint COINIT_APARTMENTTHREADED = 0x2u;
    public const uint COINIT_DISABLE_OLE1DDE = 0x4u;

    public const uint CLSCTX_INPROC_SERVER = 0x1u;
    public const uint CLSCTX_LOCAL_SERVER = 0x4u;
    public const uint CLSCTX_ALL = 0x17u;

    public const uint SND_SYNC = 0x0000u;
    public const uint SND_ASYNC = 0x0001u;
    public const uint SND_NODEFAULT = 0x0002u;
    public const uint SND_MEMORY = 0x0004u;
    public const uint SND_NOSTOP = 0x0010u;
    public const uint SND_NOWAIT = 0x00002000u;

    public const ushort WAVE_FORMAT_PCM = 1;
    public const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    public const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    public static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    #endregion

    #region Delegates

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate nint HookProc(int nCode, nuint wParam, nint lParam);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    #endregion

    #region Native Structures

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int Cx;
        public int Cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public nint Hwnd;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public POINT Pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEXW
    {
        public uint CbSize;
        public uint Style;
        public nint LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public nint HInstance;
        public nint HIcon;
        public nint HCursor;
        public nint HbrBackground;
        public string? LpszMenuName;
        public string? LpszClassName;
        public nint HIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO
    {
        public uint CbSize;
        public uint Flags;
        public nint HwndActive;
        public nint HwndFocus;
        public nint HwndCapture;
        public nint HwndMenuOwner;
        public nint HwndMoveSize;
        public nint HwndCaret;
        public RECT RcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public uint CbSize;
        public RECT RcMonitor;
        public RECT RcWork;
        public uint DwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CHANGEFILTERSTRUCT
    {
        public uint CbSize;
        public uint ExtStatus;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public nuint DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public uint Time;
        public nuint DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HARDWAREINPUT
    {
        public uint UMsg;
        public ushort WParamL;
        public ushort WParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct INPUTUNION
    {
        [FieldOffset(0)]
        public MOUSEINPUT Mi;

        [FieldOffset(0)]
        public KEYBDINPUT Ki;

        [FieldOffset(0)]
        public HARDWAREINPUT Hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint Type;
        public INPUTUNION U;

        public static INPUT CreateKeyboard(ushort vk, ushort scanCode = 0, uint flags = 0, nuint extraInfo = 0) => new()
        {
            Type = INPUT_KEYBOARD,
            U = new INPUTUNION
            {
                Ki = new KEYBDINPUT
                {
                    WVk = vk,
                    WScan = scanCode,
                    DwFlags = flags,
                    Time = 0,
                    DwExtraInfo = extraInfo,
                },
            },
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUTDEVICE
    {
        public ushort UsUsagePage;
        public ushort UsUsage;
        public uint DwFlags;
        public nint HwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUTHEADER
    {
        public uint DwType;
        public uint DwSize;
        public nint HDevice;
        public nuint WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    /// <summary>
    /// Fixed header of Win32 <c>RAWHID</c>. Variable-length report bytes immediately follow these 8 bytes
    /// in the buffer returned by <see cref="GetRawInputData"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RAWHID
    {
        public uint DwSizeHid;
        public uint DwCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUT_KEYBOARD
    {
        public RAWINPUTHEADER Header;
        public RAWKEYBOARD Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct NOTIFYICONDATAW
    {
        public uint CbSize;
        public nint HWnd;
        public uint UID;
        public uint UFlags;
        public uint UCallbackMessage;
        public nint HIcon;
        public fixed char SzTip[128];
        public uint DwState;
        public uint DwStateMask;
        public fixed char SzInfo[256];
        public uint UTimeoutOrVersion;
        public fixed char SzInfoTitle[64];
        public uint DwInfoFlags;
        public Guid GuidItem;
        public nint HBalloonIcon;

        public void SetTip(string? text)
        {
            fixed (char* dst = SzTip)
            {
                CopyNullTerminated(text, dst, 128);
            }
        }

        public void SetInfo(string? title, string? body)
        {
            fixed (char* titleDst = SzInfoTitle)
            {
                CopyNullTerminated(title, titleDst, 64);
            }

            fixed (char* bodyDst = SzInfo)
            {
                CopyNullTerminated(body, bodyDst, 256);
            }
        }

        private static void CopyNullTerminated(string? source, char* destination, int capacity)
        {
            if (capacity <= 0)
            {
                return;
            }

            if (string.IsNullOrEmpty(source))
            {
                destination[0] = '\0';
                return;
            }

            int count = Math.Min(source.Length, capacity - 1);
            source.AsSpan(0, count).CopyTo(new Span<char>(destination, capacity));
            destination[count] = '\0';
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NOTIFYICONIDENTIFIER
    {
        public uint CbSize;
        public nint HWnd;
        public uint UID;
        public Guid GuidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public nint HProcess;
        public nint HThread;
        public uint DwProcessId;
        public uint DwThreadId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFOW
    {
        public uint Cb;
        public string? LpReserved;
        public string? LpDesktop;
        public string? LpTitle;
        public uint DwX;
        public uint DwY;
        public uint DwXSize;
        public uint DwYSize;
        public uint DwXCountChars;
        public uint DwYCountChars;
        public uint DwFillAttribute;
        public uint DwFlags;
        public ushort WShowWindow;
        public ushort CbReserved2;
        public nint LpReserved2;
        public nint HStdInput;
        public nint HStdOutput;
        public nint HStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHELLEXECUTEINFOW
    {
        public uint CbSize;
        public uint FMask;
        public nint Hwnd;
        public string? LpVerb;
        public string? LpFile;
        public string? LpParameters;
        public string? LpDirectory;
        public int NShow;
        public nint HInstApp;
        public nint LpIDList;
        public string? LpClass;
        public nint HkeyClass;
        public uint DwHotKey;
        public nint HIconOrMonitor;
        public nint HProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TOKEN_ELEVATION
    {
        public uint TokenIsElevated;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WAVEFORMATEX
    {
        public ushort WFormatTag;
        public ushort NChannels;
        public uint NSamplesPerSec;
        public uint NAvgBytesPerSec;
        public ushort NBlockAlign;
        public ushort WBitsPerSample;
        public ushort CbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort Samples;
        public uint DwChannelMask;
        public Guid SubFormat;
    }

    #endregion

    #region User32 — Windowing, Messages, Focus & Monitors

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnregisterClassW(string lpClassName, nint hInstance);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string? lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    public static partial nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool TranslateMessage(ref MSG lpMsg);

    [LibraryImport("user32.dll")]
    public static partial nint DispatchMessageW(ref MSG lpMsg);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PostThreadMessageW(uint idThread, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint SendMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    public static partial void PostQuitMessage(int nExitCode);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nuint SetTimer(nint hWnd, nuint nIDEvent, uint uElapse, nint lpTimerFunc);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool KillTimer(nint hWnd, nuint uIDEvent);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterWindowMessageW(string lpString);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShowWindow(nint hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint hWnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetWindowRect(nint hWnd, out RECT lpRect);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetClientRect(nint hWnd, out RECT lpRect);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int GetWindowLongW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int SetWindowLongW(nint hWnd, int nIndex, int dwNewLong);

    public static nint GetWindowLongPtr(nint hWnd, int nIndex) =>
        nint.Size == 8 ? GetWindowLongPtrW(hWnd, nIndex) : GetWindowLongW(hWnd, nIndex);

    public static nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong) =>
        nint.Size == 8 ? SetWindowLongPtrW(hWnd, nIndex, dwNewLong) : SetWindowLongW(hWnd, nIndex, (int)dwNewLong);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    public static partial nint GetAncestor(nint hWnd, uint gaFlags);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial int GetWindowTextLengthW(nint hWnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static unsafe partial int GetWindowTextW(nint hWnd, char* lpString, int nMaxCount);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static unsafe partial int GetClassNameW(nint hWnd, char* lpClassName, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [LibraryImport("user32.dll")]
    public static partial nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [LibraryImport("user32.dll")]
    public static partial nint MonitorFromPoint(POINT pt, uint dwFlags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(nint hwnd);

    public const int MDT_EFFECTIVE_DPI = 0;

    [LibraryImport("shcore.dll")]
    public static partial int GetDpiForMonitor(
        nint hmonitor,
        int dpiType,
        out uint dpiX,
        out uint dpiY);

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForSystem();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(out POINT lpPoint);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ChangeWindowMessageFilterEx(nint hWnd, uint message, uint action, ref CHANGEFILTERSTRUCT pChangeFilterStruct);

    #endregion

    #region User32 — Hooks, Raw Input, SendInput & Keyboard Layout

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint SetWindowsHookExW(int idHook, nint lpfn, nint hMod, uint dwThreadId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnhookWindowsHookEx(nint hhk);

    [LibraryImport("user32.dll")]
    public static partial nint CallNextHookEx(nint hhk, int nCode, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool RegisterRawInputDevices(RAWINPUTDEVICE* pRawInputDevices, uint uiNumDevices, uint cbSize);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static unsafe partial uint GetRawInputData(nint hRawInput, uint uiCommand, void* pData, ref uint pcbSize, uint cbSizeHeader);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static unsafe partial uint GetRawInputDeviceInfoW(nint hDevice, uint uiCommand, void* pData, ref uint pcbSize);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static unsafe partial uint SendInput(uint cInputs, INPUT* pInputs, int cbSize);

    [LibraryImport("user32.dll")]
    public static partial nint GetKeyboardLayout(uint idThread);

    [LibraryImport("user32.dll")]
    public static unsafe partial int GetKeyboardLayoutList(int nBuff, nint* lpList);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool GetKeyboardState(byte* lpKeyState);

    [LibraryImport("user32.dll")]
    public static partial short GetAsyncKeyState(int vKey);

    [LibraryImport("user32.dll")]
    public static partial short GetKeyState(int nVirtKey);

    [LibraryImport("user32.dll")]
    public static partial uint MapVirtualKeyExW(uint uCode, uint uMapType, nint dwhkl);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial short VkKeyScanExW(char ch, nint dwhkl);

    [LibraryImport("user32.dll")]
    public static unsafe partial int ToUnicodeEx(
        uint wVirtKey,
        uint wScanCode,
        byte* lpKeyState,
        char* pwszBuff,
        int cchBuff,
        uint wFlags,
        nint dwhkl);

    #endregion

    #region User32 — Clipboard, Icons & Menus

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenClipboard(nint hWndNewOwner);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint GetClipboardData(uint uFormat);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint SetClipboardData(uint uFormat, nint hMem);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial uint EnumClipboardFormats(uint format);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static unsafe partial int GetClipboardFormatNameW(uint format, char* lpszFormatName, int cchMaxCount);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterClipboardFormatW(string lpszFormat);

    [LibraryImport("user32.dll")]
    public static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll")]
    public static partial nint GetClipboardOwner();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AddClipboardFormatListener(nint hwnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RemoveClipboardFormatListener(nint hwnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyIcon(nint hIcon);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial int TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hwnd, nint lptpm);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyMenu(nint hMenu);

    #endregion

    #region Kernel32 — Modules, Processes, Memory, Timing & Events

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint GetModuleHandleW(string? lpModuleName);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint LoadLibraryW(string lpLibFileName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FreeLibrary(nint hLibModule);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint GetProcAddress(nint hModule, string lpProcName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll")]
    public static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    public static partial uint GetCurrentProcessId();

    [LibraryImport("kernel32.dll")]
    public static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder? lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint GlobalFree(nint hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint GlobalLock(nint hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GlobalUnlock(nint hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nuint GlobalSize(nint hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryPerformanceCounter(out long lpPerformanceCount);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryPerformanceFrequency(out long lpFrequency);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateEventW(
        nint lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        string? lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetEvent(nint hEvent);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ResetEvent(nint hEvent);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static unsafe partial uint WaitForMultipleObjects(
        uint nCount,
        nint* lpHandles,
        [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
        uint dwMilliseconds);

    #endregion

    #region Advapi32, Shell32, Wtsapi32, Ole32, Winmm, Avrt & Version

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool GetTokenInformation(
        nint tokenHandle,
        uint tokenInformationClass,
        void* tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [LibraryImport("shell32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [LibraryImport("shell32.dll")]
    public static partial int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShellExecuteExW(ref SHELLEXECUTEINFOW pExecInfo);

    [LibraryImport("shell32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint ShellExecuteW(
        nint hwnd,
        string? lpOperation,
        string lpFile,
        string? lpParameters,
        string? lpDirectory,
        int nShowCmd);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WTSRegisterSessionNotification(nint hWnd, uint dwFlags);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WTSUnRegisterSessionNotification(nint hWnd);

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    public static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    public static partial int CoIncrementMTAUsage(out nint pCookie);

    [LibraryImport("ole32.dll")]
    public static partial int CoDecrementMTAUsage(nint cookie);

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(nint pv);

    [LibraryImport("ole32.dll")]
    public static partial int PropVariantClear(nint pvar);

    [LibraryImport("winmm.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool PlaySoundW(byte* pszSound, nint hmod, uint fdwSound);

    [LibraryImport("avrt.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [LibraryImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AvRevertMmThreadCharacteristics(nint avrtHandle);

    [LibraryImport("version.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetFileVersionInfoSizeW(string lptstrFilename, out uint lpdwHandle);

    [LibraryImport("version.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool GetFileVersionInfoW(string lptstrFilename, uint dwHandle, uint dwLen, void* lpData);

    [LibraryImport("version.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool VerQueryValueW(void* pBlock, string lpSubBlock, out nint lplpBuffer, out uint puLen);

    #endregion

    #region Managed Helper Utilities

    /// <summary>
    /// Converts a QueryPerformanceCounter tick value to nanoseconds using the given QPC frequency
    /// without overflowing <see cref="ulong"/> even for multi-week system uptimes.
    /// </summary>
    public static ulong QpcTicksToNanoseconds(long ticks, long frequency)
    {
        if (ticks <= 0 || frequency <= 0)
        {
            return 0;
        }

        ulong t = (ulong)ticks;
        ulong f = (ulong)frequency;
        ulong seconds = t / f;
        ulong rem = t % f;
        return (seconds * 1_000_000_000UL) + ((rem * 1_000_000_000UL) / f);
    }

    /// <summary>Returns the current monotonic host timestamp in nanoseconds via QPC.</summary>
    public static ulong GetHostTimestampNanoseconds()
    {
        if (!QueryPerformanceFrequency(out long freq) || !QueryPerformanceCounter(out long counter))
        {
            return 0;
        }

        return QpcTicksToNanoseconds(counter, freq);
    }

    /// <summary>Returns the window title text, or an empty string if unavailable.</summary>
    public static unsafe string GetWindowTextSafe(nint hWnd)
    {
        if (hWnd == 0)
        {
            return string.Empty;
        }

        int len = GetWindowTextLengthW(hWnd);
        if (len <= 0)
        {
            return string.Empty;
        }

        int capacity = Math.Min(len + 1, 2048);
        char[] buffer = new char[capacity];
        fixed (char* ptr = buffer)
        {
            int copied = GetWindowTextW(hWnd, ptr, capacity);
            return copied > 0 ? new string(ptr, 0, copied) : string.Empty;
        }
    }

    /// <summary>Returns the Win32 window class name, or an empty string if unavailable.</summary>
    public static unsafe string GetWindowClassNameSafe(nint hWnd)
    {
        if (hWnd == 0)
        {
            return string.Empty;
        }

        char* buffer = stackalloc char[256];
        int copied = GetClassNameW(hWnd, buffer, 256);
        return copied > 0 ? new string(buffer, 0, copied) : string.Empty;
    }

    /// <summary>Queries the full Win32 executable path for an open process handle.</summary>
    public static unsafe string? QueryProcessImagePath(nint hProcess)
    {
        if (hProcess == 0)
        {
            return null;
        }

        uint size = 1024;
        char[] buffer = new char[size];
        fixed (char* ptr = buffer)
        {
            if (QueryFullProcessImageNameW(hProcess, 0, ptr, ref size) && size > 0)
            {
                return new string(ptr, 0, (int)size);
            }
        }

        return null;
    }

    #endregion
}
