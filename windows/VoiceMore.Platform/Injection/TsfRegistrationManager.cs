using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Injection;

/// <summary>
/// Manages COM and Text Services Framework (TSF) registration, elevation handoff,
/// versioned <c>%ProgramData%</c> staging, AppContainer ACL provisioning, and safe cleanup
/// for <c>VoiceMore.Ime.dll</c> (both <c>x64</c> and <c>x86</c>).
/// </summary>
public sealed partial class TsfRegistrationManager
{
    public static readonly Guid ClsidVoiceMoreTextService = new("E4A9C172-53B8-4D6F-A219-8F3C6E104B51");
    public static readonly Guid GuidVoiceMoreProfile = new("91D3F648-2C7E-4A95-8B41-6E0F5D23C8A2");
    public static readonly Guid GuidVoiceMoreDisplayAttrDraft = new("3C8B2E15-9A41-4F72-B630-4D19E7A85C03");
    public static readonly Guid GuidVoiceMoreDisplayAttrPolish = new("6F21D8A4-7E39-4C18-95B2-1A7C4E90DF04");

    public const string ClsidString = "{E4A9C172-53B8-4D6F-A219-8F3C6E104B51}";
    public const string ProfileGuidString = "{91D3F648-2C7E-4A95-8B41-6E0F5D23C8A2}";
    public const string SpeechProfileLangKey = "0x00000409";
    public const string ImeDllFileName = "VoiceMore.Ime.dll";

    public const string RegisterImeArg = "--register-ime";
    public const string UnregisterImeArg = "--unregister-ime";

    private const string ClsidSubKeyPath = @"SOFTWARE\Classes\CLSID\" + ClsidString;
    private const string InprocServerSubKeyPath = ClsidSubKeyPath + @"\InprocServer32";
    private const string TipRootSubKeyPath = @"SOFTWARE\Microsoft\CTF\TIP\" + ClsidString;
    private const string TipLangProfilesSubKeyPath = TipRootSubKeyPath + @"\LanguageProfile";
    private const string DefaultProfileSubKeyPath = TipLangProfilesSubKeyPath + @"\" + SpeechProfileLangKey + @"\" + ProfileGuidString;

    private const uint MoveFileDelayUntilReboot = 0x00000004u;
    private const int ProcessTimeoutMs = 30_000;

    private readonly string _stagingRootDirectory;
    private readonly string? _executablePathOverride;

    public string StagingRootDirectory => _stagingRootDirectory;

    public TsfRegistrationManager(
        string? stagingRootDirectory = null,
        string? executablePathOverride = null)
    {
        _stagingRootDirectory = !string.IsNullOrWhiteSpace(stagingRootDirectory)
            ? stagingRootDirectory
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "VoiceMore",
                "ime");
        _executablePathOverride = executablePathOverride;
    }

    /// <summary>
    /// Inspects <c>HKLM\SOFTWARE\Classes\CLSID\{CLSID_VoiceMoreTextService}</c> and
    /// <c>HKCU</c>/<c>HKLM</c> TSF TIP profile registry keys to determine whether the
    /// Voice More speech text service is not installed, installed, or enabled.
    /// </summary>
    public ImeRegistrationState QueryStatus()
    {
        string? registeredX64Path = ReadRegisteredDllPath(RegistryView.Registry64);
        if (string.IsNullOrWhiteSpace(registeredX64Path) || !File.Exists(registeredX64Path))
        {
            return ImeRegistrationState.None;
        }

        // Check per-user HKCU override first (Windows Settings writes Enable=0/1 here).
        bool? hkcuEnabled = TryReadProfileEnableFlag(RegistryHive.CurrentUser, RegistryView.Default);
        if (hkcuEnabled.HasValue)
        {
            return hkcuEnabled.Value ? ImeRegistrationState.Enabled : ImeRegistrationState.Installed;
        }

        // Fall back to machine-wide HKLM TSF TIP profile registration (bEnabledByDefault).
        bool? hklmEnabled = TryReadProfileEnableFlag(RegistryHive.LocalMachine, RegistryView.Registry64);
        if (hklmEnabled.HasValue)
        {
            return hklmEnabled.Value ? ImeRegistrationState.Enabled : ImeRegistrationState.Installed;
        }

        return ImeRegistrationState.Installed;
    }

    /// <summary>
    /// Launches the current executable elevated via <c>ShellExecuteExW("runas")</c> with
    /// <c>--register-ime</c> and awaits completion.
    /// </summary>
    public Task<bool> LaunchElevatedInstallAsync(CancellationToken cancellationToken = default) =>
        LaunchElevatedSelfAsync(RegisterImeArg, cancellationToken);

    /// <summary>
    /// Launches the current executable elevated via <c>ShellExecuteExW("runas")</c> with
    /// <c>--unregister-ime</c> and awaits completion.
    /// </summary>
    public Task<bool> LaunchElevatedUninstallAsync(CancellationToken cancellationToken = default) =>
        LaunchElevatedSelfAsync(UnregisterImeArg, cancellationToken);

    /// <summary>
    /// Stages <c>x64</c> and <c>x86</c> <c>VoiceMore.Ime.dll</c> binaries from
    /// <c><paramref name="appBaseDir"/>\ime\{x64,x86}\</c> into
    /// <c>%ProgramData%\VoiceMore\ime\&lt;version&gt;\{x64,x86}\</c>, applies Read+Execute ACLs for
    /// Users and AppContainer packages (<c>S-1-15-2-1</c>, <c>S-1-15-2-2</c>), and registers both
    /// DLLs via 64-bit and 32-bit <c>regsvr32 /s</c>. Must be invoked from an elevated process.
    /// </summary>
    public bool ExecuteElevatedRegister(string appBaseDir, string version)
    {
        if (string.IsNullOrWhiteSpace(appBaseDir))
        {
            return false;
        }

        string sanitizedVersion = SanitizeVersionFolder(version);
        string srcX64 = Path.Combine(appBaseDir, "ime", "x64", ImeDllFileName);
        string srcX86 = Path.Combine(appBaseDir, "ime", "x86", ImeDllFileName);

        if (!File.Exists(srcX64))
        {
            return false;
        }

        string versionDir = Path.Combine(_stagingRootDirectory, sanitizedVersion);
        string dstX64Dir = Path.Combine(versionDir, "x64");
        string dstX86Dir = Path.Combine(versionDir, "x86");
        string dstX64 = Path.Combine(dstX64Dir, ImeDllFileName);
        string dstX86 = Path.Combine(dstX86Dir, ImeDllFileName);

        try
        {
            if (HasReparsePointInPath(_stagingRootDirectory))
            {
                return false;
            }

            Directory.CreateDirectory(_stagingRootDirectory);

            // Lock down ownership and DACL BEFORE staging binaries so no unprivileged
            // pre-creator retains write access via CREATOR OWNER inheritance.
            if (!ApplyAppContainerReadExecuteAcl(_stagingRootDirectory))
            {
                return false;
            }

            if (HasReparsePointUnderRoot(_stagingRootDirectory, dstX64Dir))
            {
                return false;
            }

            Directory.CreateDirectory(dstX64Dir);
            CopyDllSafely(srcX64, dstX64);

            bool hasX86 = File.Exists(srcX86);
            if (hasX86)
            {
                if (HasReparsePointUnderRoot(_stagingRootDirectory, dstX86Dir))
                {
                    return false;
                }

                Directory.CreateDirectory(dstX86Dir);
                CopyDllSafely(srcX86, dstX86);
            }

            // Re-apply authoritative non-inherited ACL recursively over newly staged binaries.
            if (!ApplyAppContainerReadExecuteAcl(_stagingRootDirectory))
            {
                return false;
            }

            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string regsvr64 = Path.Combine(windowsDir, "System32", "regsvr32.exe");
            string regsvr32 = Path.Combine(windowsDir, "SysWOW64", "regsvr32.exe");

            if (!RunHiddenProcess(regsvr64, $"/s \"{dstX64}\""))
            {
                return false;
            }

            if (hasX86 && File.Exists(regsvr32))
            {
                if (!RunHiddenProcess(regsvr32, $"/s \"{dstX86}\""))
                {
                    return false;
                }
            }

            TryPruneOlderVersions(keepVersionFolder: sanitizedVersion);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Unregisters both 64-bit and 32-bit <c>VoiceMore.Ime.dll</c> COM/TSF registrations and
    /// safely cleans up staged files under <c>%ProgramData%\VoiceMore\ime</c>. Must be invoked
    /// from an elevated process.
    /// </summary>
    public bool ExecuteElevatedUnregister()
    {
        bool overallOk = true;
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string regsvr64 = Path.Combine(windowsDir, "System32", "regsvr32.exe");
        string regsvr32 = Path.Combine(windowsDir, "SysWOW64", "regsvr32.exe");

        string? x64Path = ReadRegisteredDllPath(RegistryView.Registry64);
        string? x86Path = ReadRegisteredDllPath(RegistryView.Registry32);

        if (!string.IsNullOrWhiteSpace(x64Path) && File.Exists(x64Path) && File.Exists(regsvr64))
        {
            if (!RunHiddenProcess(regsvr64, $"/u /s \"{x64Path}\""))
            {
                overallOk = false;
            }
        }

        if (!string.IsNullOrWhiteSpace(x86Path) && File.Exists(x86Path) && File.Exists(regsvr32))
        {
            if (!RunHiddenProcess(regsvr32, $"/u /s \"{x86Path}\""))
            {
                overallOk = false;
            }
        }

        // Ensure stale registry entries are removed even if staged DLLs were already deleted manually.
        DeleteRegistryTreeSafe(RegistryHive.LocalMachine, RegistryView.Registry64, ClsidSubKeyPath);
        DeleteRegistryTreeSafe(RegistryHive.LocalMachine, RegistryView.Registry32, ClsidSubKeyPath);
        DeleteRegistryTreeSafe(RegistryHive.LocalMachine, RegistryView.Registry64, TipRootSubKeyPath);
        DeleteRegistryTreeSafe(RegistryHive.LocalMachine, RegistryView.Registry32, TipRootSubKeyPath);
        DeleteRegistryTreeSafe(RegistryHive.CurrentUser, RegistryView.Default, TipRootSubKeyPath);

        CleanupStagingDirectorySafe(_stagingRootDirectory);
        return overallOk;
    }

    /// <summary>
    /// Normalizes a version string into a safe single directory segment (never traversing paths).
    /// </summary>
    public static string SanitizeVersionFolder(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "1.0.0";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        Span<char> buffer = stackalloc char[Math.Min(version.Length, 64)];
        int count = 0;

        foreach (char ch in version.Trim())
        {
            if (count >= buffer.Length)
            {
                break;
            }

            if (ch is '/' or '\\' or ':' || Array.IndexOf(invalid, ch) >= 0)
            {
                buffer[count++] = '_';
            }
            else
            {
                buffer[count++] = ch;
            }
        }

        string sanitized = new string(buffer[..count]).Replace("..", "_", StringComparison.Ordinal).Trim('.', '_');
        return string.IsNullOrEmpty(sanitized) ? "1.0.0" : sanitized;
    }

    private async Task<bool> LaunchElevatedSelfAsync(string arguments, CancellationToken cancellationToken)
    {
        string? exePath = !string.IsNullOrWhiteSpace(_executablePathOverride)
            ? _executablePathOverride
            : Environment.ProcessPath;

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return false;
        }

        Win32Native.SHELLEXECUTEINFOW sei = new()
        {
            CbSize = (uint)Marshal.SizeOf<Win32Native.SHELLEXECUTEINFOW>(),
            FMask = Win32Native.SEE_MASK_NOCLOSEPROCESS | Win32Native.SEE_MASK_NOASYNC,
            Hwnd = 0,
            LpVerb = "runas",
            LpFile = exePath,
            LpParameters = arguments,
            LpDirectory = Path.GetDirectoryName(exePath),
            NShow = Win32Native.SW_HIDE,
        };

        if (!Win32Native.ShellExecuteExW(ref sei))
        {
            return false;
        }

        nint hProcess = sei.HProcess;
        if (hProcess == 0)
        {
            return false;
        }

        try
        {
            return await WaitForProcessExitZeroAsync(hProcess, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Win32Native.CloseHandle(hProcess);
        }
    }

    private static Task<bool> WaitForProcessExitZeroAsync(nint hProcess, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                uint waitResult = Win32Native.WaitForSingleObject(hProcess, 100u);
                if (waitResult == Win32Native.WAIT_OBJECT_0)
                {
                    return Win32Native.GetExitCodeProcess(hProcess, out uint exitCode) && exitCode == 0u;
                }

                if (waitResult != Win32Native.WAIT_TIMEOUT)
                {
                    return false;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }, cancellationToken);

    private static void CopyDllSafely(string sourcePath, string destinationPath)
    {
        if (File.Exists(destinationPath))
        {
            FileAttributes existingAttrs = File.GetAttributes(destinationPath);
            if ((existingAttrs & FileAttributes.ReparsePoint) != 0)
            {
                File.Delete(destinationPath);
            }
            else
            {
                try
                {
                    File.Copy(sourcePath, destinationPath, overwrite: true);
                    return;
                }
                catch (IOException)
                {
                    // Destination DLL is locked by a running process; only keep it if its
                    // exact byte contents match the source binary (never trust length alone).
                    if (FilesAreByteIdentical(sourcePath, destinationPath))
                    {
                        return;
                    }

                    throw;
                }
            }
        }

        File.Copy(sourcePath, destinationPath, overwrite: true);
    }

    private static bool FilesAreByteIdentical(string pathA, string pathB)
    {
        try
        {
            using FileStream streamA = new(pathA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using FileStream streamB = new(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            if (streamA.Length != streamB.Length)
            {
                return false;
            }

            byte[] bufA = new byte[8192];
            byte[] bufB = new byte[8192];
            while (true)
            {
                int readA = ReadFully(streamA, bufA);
                int readB = ReadFully(streamB, bufB);
                if (readA != readB)
                {
                    return false;
                }

                if (readA == 0)
                {
                    return true;
                }

                if (!bufA.AsSpan(0, readA).SequenceEqual(bufB.AsSpan(0, readB)))
                {
                    return false;
                }
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static int ReadFully(Stream stream, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    internal static bool IsReparsePointPath(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool HasReparsePointInPath(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        string? current = full;

        while (!string.IsNullOrEmpty(current) && !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
        {
            if ((Directory.Exists(current) || File.Exists(current)) && IsReparsePointPath(current))
            {
                return true;
            }

            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    private static bool HasReparsePointUnderRoot(string rootDir, string targetDir)
    {
        string normalizedRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? current = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        while (!string.IsNullOrEmpty(current))
        {
            if ((Directory.Exists(current) || File.Exists(current)) && IsReparsePointPath(current))
            {
                return true;
            }

            if (string.Equals(current, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    private static bool ApplyAppContainerReadExecuteAcl(string directoryPath)
    {
        if (IsReparsePointPath(directoryPath))
        {
            return false;
        }

        string icaclsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "icacls.exe");

        // Take Administrators ownership first (/L avoids following symlinks/junctions).
        if (!RunHiddenProcess(icaclsPath, $"\"{directoryPath}\" /setowner \"*S-1-5-32-544\" /T /L /Q"))
        {
            return false;
        }

        // Replace inherited and pre-existing ACEs (/inheritance:r + /grant:r) so CREATOR OWNER
        // or pre-created non-admin write ACEs under %ProgramData% are stripped completely.
        // Locale-invariant well-known SIDs:
        //   *S-1-5-18     = NT AUTHORITY\SYSTEM
        //   *S-1-5-32-544 = BUILTIN\Administrators
        //   *S-1-5-32-545 = BUILTIN\Users
        //   *S-1-15-2-1   = ALL APPLICATION PACKAGES
        //   *S-1-15-2-2   = ALL RESTRICTED APPLICATION PACKAGES
        string args =
            $"\"{directoryPath}\" /inheritance:r /grant:r \"*S-1-5-18:(OI)(CI)F\" \"*S-1-5-32-544:(OI)(CI)F\" \"*S-1-5-32-545:(OI)(CI)RX\" \"*S-1-15-2-1:(OI)(CI)RX\" \"*S-1-15-2-2:(OI)(CI)RX\" /T /L /Q";

        return RunHiddenProcess(icaclsPath, args);
    }

    private static bool RunHiddenProcess(string fileName, string arguments)
    {
        if (!File.Exists(fileName))
        {
            return false;
        }

        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using Process? process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(ProcessTimeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // Best-effort process cleanup on timeout.
                }

                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? ReadRegisteredDllPath(RegistryView view)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using RegistryKey? inprocKey = baseKey.OpenSubKey(InprocServerSubKeyPath, writable: false);
            return inprocKey?.GetValue(null) as string;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool? TryReadProfileEnableFlag(RegistryHive hive, RegistryView view)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? defaultProfileKey = baseKey.OpenSubKey(DefaultProfileSubKeyPath, writable: false);
            if (defaultProfileKey is not null)
            {
                return ParseEnableValue(defaultProfileKey.GetValue("Enable"));
            }

            using RegistryKey? langProfilesKey = baseKey.OpenSubKey(TipLangProfilesSubKeyPath, writable: false);
            if (langProfilesKey is null)
            {
                return null;
            }

            foreach (string langSubKeyName in langProfilesKey.GetSubKeyNames())
            {
                using RegistryKey? langKey = langProfilesKey.OpenSubKey(langSubKeyName, writable: false);
                using RegistryKey? profileKey = langKey?.OpenSubKey(ProfileGuidString, writable: false);
                if (profileKey is not null)
                {
                    return ParseEnableValue(profileKey.GetValue("Enable"));
                }
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool? ParseEnableValue(object? rawValue) => rawValue switch
    {
        int i => i != 0,
        long l => l != 0,
        uint u => u != 0,
        string s when int.TryParse(s, out int parsed) => parsed != 0,
        _ => null,
    };

    private static void DeleteRegistryTreeSafe(RegistryHive hive, RegistryView view, string subKeyPath)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            baseKey.DeleteSubKeyTree(subKeyPath, throwOnMissingSubKey: false);
        }
        catch (Exception)
        {
            // Ignore missing or inaccessible keys during cleanup.
        }
    }

    private void TryPruneOlderVersions(string keepVersionFolder)
    {
        if (!Directory.Exists(_stagingRootDirectory))
        {
            return;
        }

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(_stagingRootDirectory))
            {
                string folderName = Path.GetFileName(dir);
                if (string.Equals(folderName, keepVersionFolder, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                TryDeleteDirectorySafe(dir, scheduleLockedOnReboot: false);
            }
        }
        catch (Exception)
        {
            // Best-effort pruning of previous version folders.
        }
    }

    private static void CleanupStagingDirectorySafe(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory))
        {
            return;
        }

        TryDeleteDirectorySafe(rootDirectory, scheduleLockedOnReboot: true);
    }

    internal static void TryDeleteDirectorySafe(string directoryPath, bool scheduleLockedOnReboot)
    {
        try
        {
            // Never traverse into directory junctions or symbolic links (prevents elevated
            // arbitrary file deletion / MoveFileExW reboot-delete abuse).
            if (IsReparsePointPath(directoryPath))
            {
                try
                {
                    Directory.Delete(directoryPath, recursive: false);
                }
                catch (Exception)
                {
                    // Never schedule MoveFileExW against an unverified reparse point target.
                }

                return;
            }

            foreach (string subDir in Directory.EnumerateDirectories(directoryPath))
            {
                TryDeleteDirectorySafe(subDir, scheduleLockedOnReboot);
            }

            foreach (string file in Directory.EnumerateFiles(directoryPath))
            {
                try
                {
                    if (IsReparsePointPath(file))
                    {
                        File.Delete(file);
                        continue;
                    }

                    File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                }
                catch (Exception)
                {
                    if (scheduleLockedOnReboot && !IsReparsePointPath(file))
                    {
                        MoveFileExW(file, null, MoveFileDelayUntilReboot);
                    }
                }
            }

            try
            {
                Directory.Delete(directoryPath, recursive: false);
            }
            catch (Exception)
            {
                if (scheduleLockedOnReboot && !IsReparsePointPath(directoryPath))
                {
                    MoveFileExW(directoryPath, null, MoveFileDelayUntilReboot);
                }
            }
        }
        catch (Exception)
        {
            // Never throw from best-effort uninstall cleanup.
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileExW(string lpExistingFileName, string? lpNewFileName, uint dwFlags);
}
