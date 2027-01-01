using System.Runtime.InteropServices;
using Microsoft.Win32;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.SystemServices;

/// <summary>
/// Windows implementation of <see cref="ISystemServices"/> consolidating power/session lock
/// monitoring, startup registration, microphone capability consent checks, process elevation,
/// AltGr keyboard layout detection, Windows Settings deep links, notifications, and app icon extraction.
/// </summary>
public sealed class WindowsSystemServices : ISystemServices, IDisposable
{
    public const string DefaultStartupValueName = "VoiceMore";
    public const string StartupRunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string StartupApprovedRunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    private const string MicConsentSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    private const string MicNonPackagedSubKeyPath = MicConsentSubKeyPath + @"\NonPackaged";

    private const string SettingsUriPrivacyMicrophone = "ms-settings:privacy-microphone";
    private const string SettingsUriRegionLanguage = "ms-settings:regionlanguage";

    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkLControl = 0xA2;
    private const int VkRMenu = 0xA5;

    // Flag bit 2 tells ToUnicodeEx (Win10 1607+) not to alter kernel keyboard/dead-key state.
    private const uint ToUnicodeFlagDoNotModifyState = 0x04u;

    // Representative AltGr-mapped characters across European and US-International Windows layouts.
    private static readonly char[] AltGrProbeChars =
    [
        '@', '€', '~', '\\', '|', '{', '}', '[', ']', 'µ', '²', '³', '£', '¤', '#', '§', '°', 'ß',
    ];

    private readonly INotificationService _notificationService;
    private readonly PowerSessionMonitor? _powerSessionMonitor;
    private readonly AppIconExtractor _appIconExtractor;
    private readonly string _startupValueName;
    private readonly string? _executablePathOverride;
    private readonly Action? _onRestartAsAdminLaunched;
    private bool _disposed;

    /// <inheritdoc />
    public event Action? SystemSuspendingOrLocking;

    /// <summary>Alias for <see cref="SystemSuspendingOrLocking"/>.</summary>
    public event Action? OnSystemSleepOrLock
    {
        add => SystemSuspendingOrLocking += value;
        remove => SystemSuspendingOrLocking -= value;
    }

    /// <inheritdoc />
    public event Action? SystemResumedOrUnlocked;

    /// <summary>Alias for <see cref="SystemResumedOrUnlocked"/>.</summary>
    public event Action? OnSystemResumeOrUnlock
    {
        add => SystemResumedOrUnlocked += value;
        remove => SystemResumedOrUnlocked -= value;
    }

    public PowerSessionMonitor? PowerMonitor => _powerSessionMonitor;
    public AppIconExtractor IconExtractor => _appIconExtractor;

    public WindowsSystemServices(
        INotificationService? notificationService = null,
        AppIconExtractor? appIconExtractor = null,
        bool startPowerMonitor = true,
        string startupValueName = DefaultStartupValueName,
        string? executablePathOverride = null,
        Action? onRestartAsAdminLaunched = null)
    {
        _notificationService = notificationService ?? NullNotificationService.Instance;
        _appIconExtractor = appIconExtractor ?? new AppIconExtractor();
        _startupValueName = string.IsNullOrWhiteSpace(startupValueName) ? DefaultStartupValueName : startupValueName;
        _executablePathOverride = executablePathOverride;
        _onRestartAsAdminLaunched = onRestartAsAdminLaunched;

        if (startPowerMonitor)
        {
            _powerSessionMonitor = new PowerSessionMonitor();
            _powerSessionMonitor.OnSystemSleepOrLock += HandlePowerSleepOrLock;
            _powerSessionMonitor.OnSystemResumeOrUnlock += HandlePowerResumeOrUnlock;
        }
    }

    /// <summary>
    /// Extracts a 32x32 RGBA PNG for <paramref name="exePath"/> via <see cref="AppIconExtractor"/>,
    /// returning <c>null</c> so WinUI callers can fall back to colored tiles.
    /// </summary>
    public byte[]? ExtractAppIconPngBytes(string? exePath, int sizePx = AppIconExtractor.DefaultIconSizePx) =>
        _appIconExtractor.ExtractPngBytes(exePath, sizePx);

    /// <inheritdoc />
    public bool HasMicrophonePermission() => IsMicrophonePermissionGranted(ResolveExecutablePath());

    /// <summary>
    /// Queries Windows CapabilityAccessManager microphone consent registry keys for the current
    /// user and executable without modifying any state.
    /// </summary>
    public static bool IsMicrophonePermissionGranted(string? executablePathOverride = null)
    {
        string? hkcuMaster = ReadRegistryString(RegistryHive.CurrentUser, MicConsentSubKeyPath, "Value");
        string? hklmMaster = ReadRegistryString(RegistryHive.LocalMachine, MicConsentSubKeyPath, "Value");
        string? hkcuNonPackaged = ReadRegistryString(RegistryHive.CurrentUser, MicNonPackagedSubKeyPath, "Value");
        string? hklmNonPackaged = ReadRegistryString(RegistryHive.LocalMachine, MicNonPackagedSubKeyPath, "Value");

        string? perAppValue = null;
        string? exePath = !string.IsNullOrWhiteSpace(executablePathOverride)
            ? executablePathOverride
            : Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            string encodedAppKey = exePath.Replace('\\', '#');
            perAppValue = ReadRegistryString(
                RegistryHive.CurrentUser,
                MicNonPackagedSubKeyPath + @"\" + encodedAppKey,
                "Value");
        }

        return EvaluateMicrophoneConsent(hkcuMaster, hklmMaster, hkcuNonPackaged, hklmNonPackaged, perAppValue);
    }

    /// <summary>
    /// Pure consent evaluator across Windows CapabilityAccessManager registry values:
    /// any explicit <c>"Deny"</c> at machine policy, user master switch, desktop NonPackaged switch,
    /// or per-app override denies microphone access; otherwise defaults to granted.
    /// </summary>
    public static bool EvaluateMicrophoneConsent(
        string? hkcuMaster,
        string? hklmMaster,
        string? hkcuNonPackaged,
        string? hklmNonPackaged,
        string? hkcuPerApp = null)
    {
        if (IsDenied(hklmMaster) || IsDenied(hkcuMaster))
        {
            return false;
        }

        if (IsDenied(hklmNonPackaged) || IsDenied(hkcuNonPackaged))
        {
            return false;
        }

        if (IsDenied(hkcuPerApp))
        {
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public bool IsProcessElevated() => IsCurrentProcessElevated();

    /// <summary>
    /// Queries the current process token via <c>OpenProcessToken</c> + <c>GetTokenInformation(TokenElevation)</c>.
    /// </summary>
    public static unsafe bool IsCurrentProcessElevated()
    {
        if (!Win32Native.OpenProcessToken(
                Win32Native.GetCurrentProcess(),
                Win32Native.TOKEN_QUERY,
                out nint tokenHandle)
            || tokenHandle == 0)
        {
            return false;
        }

        try
        {
            Win32Native.TOKEN_ELEVATION elevation = default;
            uint size = (uint)Marshal.SizeOf<Win32Native.TOKEN_ELEVATION>();
            bool ok = Win32Native.GetTokenInformation(
                tokenHandle,
                Win32Native.TokenElevationClass,
                &elevation,
                size,
                out _);

            return ok && elevation.TokenIsElevated != 0;
        }
        finally
        {
            Win32Native.CloseHandle(tokenHandle);
        }
    }

    /// <inheritdoc />
    public bool IsAltGrKeyboardLayout()
    {
        nint foreground = Win32Native.GetForegroundWindow();
        uint threadId = foreground != 0 ? Win32Native.GetWindowThreadProcessId(foreground, out _) : 0u;
        nint hkl = Win32Native.GetKeyboardLayout(threadId);
        if (hkl == 0)
        {
            hkl = Win32Native.GetKeyboardLayout(0u);
        }

        return IsAltGrKeyboardLayout(hkl);
    }

    /// <summary>
    /// Detects whether the given Windows keyboard layout (<c>HKL</c>) uses Right Alt as AltGr
    /// (<c>Ctrl+Alt</c> producing printable characters, such as German, French, or US-International).
    /// </summary>
    public static unsafe bool IsAltGrKeyboardLayout(nint hkl)
    {
        if (hkl == 0)
        {
            return false;
        }

        // Fast path: check well-known AltGr characters via VkKeyScanExW (high byte bits 1 & 2 = Ctrl+Alt).
        foreach (char ch in AltGrProbeChars)
        {
            short scan = Win32Native.VkKeyScanExW(ch, hkl);
            if (scan != -1)
            {
                int modifiers = (scan >> 8) & 0xFF;
                if ((modifiers & 0x06) == 0x06)
                {
                    return true;
                }
            }
        }

        // Fallback: probe standard printable virtual keys with Ctrl+Alt pressed without mutating dead-key state.
        byte* keyState = stackalloc byte[256];
        new Span<byte>(keyState, 256).Clear();
        keyState[VkControl] = 0x80;
        keyState[VkMenu] = 0x80;
        keyState[VkLControl] = 0x80;
        keyState[VkRMenu] = 0x80;

        char* output = stackalloc char[8];
        for (uint vk = 0x30u; vk <= 0xDFu; vk++)
        {
            // Skip reserved / non-printable VK ranges.
            if ((vk > 0x39u && vk < 0x41u) || (vk > 0x5Au && vk < 0xBAu))
            {
                continue;
            }

            uint scanCode = Win32Native.MapVirtualKeyExW(vk, Win32Native.MAPVK_VK_TO_VSC, hkl);
            if (scanCode == 0)
            {
                continue;
            }

            int chars = Win32Native.ToUnicodeEx(vk, scanCode, keyState, output, 8, ToUnicodeFlagDoNotModifyState, hkl);
            if (chars > 0 && !char.IsControl(output[0]))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public bool GetLaunchAtLoginEnabled()
    {
        try
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(StartupRunSubKeyPath, writable: false);
            if (runKey?.GetValue(_startupValueName) is not string value || string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            // Respect Task Manager's StartupApproved disable toggle when present.
            using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunSubKeyPath, writable: false);
            if (approvedKey?.GetValue(_startupValueName) is byte[] stateBytes && stateBytes.Length > 0)
            {
                // Even status values (0x02, 0x06) mean enabled; odd values (0x03, 0x01, etc.) mean disabled.
                if ((stateBytes[0] & 0x01) != 0)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public bool SetLaunchAtLoginEnabled(bool enabled)
    {
        try
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(StartupRunSubKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(StartupRunSubKeyPath, writable: true);
            if (runKey is null)
            {
                return false;
            }

            if (enabled)
            {
                string? exePath = ResolveExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return false;
                }

                string command = $"\"{exePath}\" --background";
                runKey.SetValue(_startupValueName, command, RegistryValueKind.String);

                // Clear any Task Manager disabled marker so the startup item actually runs on next login.
                using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunSubKeyPath, writable: true);
                if (approvedKey?.GetValue(_startupValueName) is byte[] stateBytes && stateBytes.Length > 0 && (stateBytes[0] & 0x01) != 0)
                {
                    byte[] enabledBytes = new byte[Math.Max(12, stateBytes.Length)];
                    enabledBytes[0] = 0x02;
                    approvedKey.SetValue(_startupValueName, enabledBytes, RegistryValueKind.Binary);
                }

                return true;
            }

            runKey.DeleteValue(_startupValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void RestartAsAdministrator()
    {
        if (TryRestartAsAdministrator())
        {
            _onRestartAsAdminLaunched?.Invoke();
        }
    }

    /// <summary>
    /// Relaunches the current executable with UAC elevation via <c>ShellExecuteExW("runas")</c>,
    /// returning <c>true</c> if the elevated process was started or <c>false</c> if the user cancelled.
    /// </summary>
    public bool TryRestartAsAdministrator(string? arguments = null)
    {
        string? exePath = ResolveExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return false;
        }

        Win32Native.SHELLEXECUTEINFOW sei = new()
        {
            CbSize = (uint)Marshal.SizeOf<Win32Native.SHELLEXECUTEINFOW>(),
            FMask = Win32Native.SEE_MASK_NOASYNC,
            Hwnd = 0,
            LpVerb = "runas",
            LpFile = exePath,
            LpParameters = arguments,
            LpDirectory = Path.GetDirectoryName(exePath),
            NShow = Win32Native.SW_SHOWNORMAL,
        };

        return Win32Native.ShellExecuteExW(ref sei);
    }

    /// <inheritdoc />
    public void OpenMicrophonePrivacySettings() => LaunchShellUri(SettingsUriPrivacyMicrophone);

    /// <summary>Alias for <see cref="OpenMicrophonePrivacySettings"/>.</summary>
    public void OpenPrivacyMicrophoneSettings() => OpenMicrophonePrivacySettings();

    /// <inheritdoc />
    public void OpenLanguageSettings() => LaunchShellUri(SettingsUriRegionLanguage);

    /// <inheritdoc />
    public void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? parsed))
        {
            return;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.Scheme, "ms-settings", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        LaunchShellUri(parsed.AbsoluteUri);
    }

    /// <inheritdoc />
    public void ShowModelReadyNotification(string title, string body) =>
        _notificationService.ShowModelReadyNotification(title, body);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_powerSessionMonitor is not null)
        {
            _powerSessionMonitor.OnSystemSleepOrLock -= HandlePowerSleepOrLock;
            _powerSessionMonitor.OnSystemResumeOrUnlock -= HandlePowerResumeOrUnlock;
            _powerSessionMonitor.Dispose();
        }
    }

    private void HandlePowerSleepOrLock() => InvokeSafe(SystemSuspendingOrLocking);

    private void HandlePowerResumeOrUnlock() => InvokeSafe(SystemResumedOrUnlocked);

    private string? ResolveExecutablePath() =>
        !string.IsNullOrWhiteSpace(_executablePathOverride)
            ? _executablePathOverride
            : Environment.ProcessPath;

    private static void LaunchShellUri(string target)
    {
        Win32Native.ShellExecuteW(0, "open", target, null, null, Win32Native.SW_SHOWNORMAL);
    }

    private static bool IsDenied(string? consentValue) =>
        string.Equals(consentValue?.Trim(), "Deny", StringComparison.OrdinalIgnoreCase);

    private static string? ReadRegistryString(RegistryHive hive, string subKeyPath, string valueName)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using RegistryKey? key = baseKey.OpenSubKey(subKeyPath, writable: false);
            return key?.GetValue(valueName) as string;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void InvokeSafe(Action? handler)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler();
        }
        catch (Exception)
        {
            // Prevent subscriber errors from propagating into Win32 window procedures.
        }
    }
}
