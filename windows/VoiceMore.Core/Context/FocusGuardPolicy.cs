using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Context;

/// <summary>
/// Pure focus-guard and application classification policies ported from macOS
/// <c>ContextCapture.swift</c> and extended with Windows launcher, terminal, and
/// password-manager catalogs from <c>shared/specs/catalogs.json</c>.
/// </summary>
public static class FocusGuardPolicy
{
    private static readonly HashSet<string> MacOSLauncherBundles = new(StringComparer.Ordinal)
    {
        "com.apple.Spotlight",
        "com.apple.campo",
        "com.raycast.macos",
        "com.runningwithcrayons.Alfred",
        "com.runningwithcrayons.Alfred-3",
        "at.obdev.LaunchBar",
        "com.blacktree.Quicksilver",
    };

    private static readonly HashSet<string> MacOSTerminalBundles = new(StringComparer.Ordinal)
    {
        "com.apple.Terminal",
        "com.googlecode.iterm2",
        "com.mitchellh.ghostty",
        "dev.warp.Warp-Stable",
        "net.kovidgoyal.kitty",
        "org.alacritty",
    };

    private static readonly HashSet<string> MacOSPasswordManagerBundles = new(StringComparer.Ordinal)
    {
        "com.1password.1password",
        "com.agilebits.onepassword7",
        "com.bitwarden.desktop",
    };

    private static readonly HashSet<string> FloatingWindowSubroles = new(StringComparer.Ordinal)
    {
        "AXFloatingWindow",
        "AXSystemFloatingWindow",
        "AXSystemDialog",
    };

    private static readonly Lazy<HashSet<string>> WindowsLaunchers = new(
        () => new HashSet<string>(SharedSpecLoader.Catalogs.WindowsLaunchers, StringComparer.OrdinalIgnoreCase),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<HashSet<string>> WindowsTerminals = new(
        () => new HashSet<string>(SharedSpecLoader.Catalogs.WindowsTerminals, StringComparer.OrdinalIgnoreCase),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<HashSet<string>> WindowsPasswordManagers = new(
        () => new HashSet<string>(SharedSpecLoader.Catalogs.WindowsPasswordManagers, StringComparer.OrdinalIgnoreCase),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Returns true if <paramref name="appOrBundleId"/> identifies a known Windows or macOS launcher
    /// (Start Menu, SearchHost, PowerToys Run, Flow Launcher, Spotlight, Raycast, Alfred, etc.).
    /// </summary>
    public static bool IsLauncherApp(string? appOrBundleId)
    {
        if (string.IsNullOrWhiteSpace(appOrBundleId))
        {
            return false;
        }

        string trimmed = appOrBundleId.Trim();
        string exeName = SceneClassifier.ExtractFileName(trimmed);

        if (WindowsLaunchers.Value.Contains(trimmed) || WindowsLaunchers.Value.Contains(exeName))
        {
            return true;
        }

        return MacOSLauncherBundles.Contains(trimmed)
            || trimmed.StartsWith("com.runningwithcrayons.Alfred", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true if <paramref name="appOrBundleId"/> identifies a known Windows or macOS terminal emulator.
    /// </summary>
    public static bool IsTerminalApp(string? appOrBundleId)
    {
        if (string.IsNullOrWhiteSpace(appOrBundleId))
        {
            return false;
        }

        string trimmed = appOrBundleId.Trim();
        string exeName = SceneClassifier.ExtractFileName(trimmed);

        return WindowsTerminals.Value.Contains(trimmed)
            || WindowsTerminals.Value.Contains(exeName)
            || MacOSTerminalBundles.Contains(trimmed);
    }

    /// <summary>
    /// Returns true if <paramref name="appOrBundleId"/> identifies a known Windows or macOS password manager.
    /// </summary>
    public static bool IsPasswordManagerApp(string? appOrBundleId)
    {
        if (string.IsNullOrWhiteSpace(appOrBundleId))
        {
            return false;
        }

        string trimmed = appOrBundleId.Trim();
        string exeName = SceneClassifier.ExtractFileName(trimmed);

        return WindowsPasswordManagers.Value.Contains(trimmed)
            || WindowsPasswordManagers.Value.Contains(exeName)
            || MacOSPasswordManagerBundles.Contains(trimmed);
    }

    /// <summary>
    /// Returns true when post-dictation auto-dictionary learning must be skipped (password fields,
    /// password managers, and terminal emulators).
    /// </summary>
    public static bool ShouldSkipAutoDictionaryLearning(CapturedContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ShouldSkipAutoDictionaryLearning(context.BundleId, context.IsPasswordField);
    }

    public static bool ShouldSkipAutoDictionaryLearning(string? appOrBundleId, bool isPasswordField) =>
        isPasswordField || IsTerminalApp(appOrBundleId) || IsPasswordManagerApp(appOrBundleId);

    /// <summary>
    /// Identifies helper processes nested inside a frontmost app bundle (or XPC service) so
    /// their focused controls are treated as part of the frontmost app rather than an external overlay.
    /// </summary>
    public static bool IsEmbeddedHelperBundle(string? focusedBundlePath, string? frontmostBundlePath)
    {
        if (string.IsNullOrWhiteSpace(focusedBundlePath))
        {
            return false;
        }

        string focused = focusedBundlePath.Trim().Replace('\\', '/').TrimEnd('/');
        if (focused.EndsWith(".xpc", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(frontmostBundlePath))
        {
            return false;
        }

        string front = frontmostBundlePath.Trim().Replace('\\', '/').TrimEnd('/');
        return front.Length > 0 && focused.StartsWith(front + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Classifies whether the focused input belongs to an ephemeral floating overlay
    /// (launcher, cross-PID non-activating overlay, popover, or floating panel).
    /// Exact port of macOS <c>ContextCapture.classifyFloatingOverlay</c>.
    /// </summary>
    public static bool ClassifyFloatingOverlay(
        int frontmostProcessId,
        int focusedProcessId,
        string? focusedBundleId,
        bool isFocusedProcessHelper = false,
        string? windowRole = null,
        string? windowSubrole = null,
        bool hasPopoverAncestor = false)
    {
        if (IsLauncherApp(focusedBundleId))
        {
            return true;
        }

        if (focusedProcessId > 0 && frontmostProcessId > 0 && focusedProcessId != frontmostProcessId && !isFocusedProcessHelper)
        {
            return true;
        }

        if (hasPopoverAncestor || string.Equals(windowRole, "AXPopover", StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(windowSubrole) && FloatingWindowSubroles.Contains(windowSubrole))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Pure focus-match policy verifying that the captured target still owns keyboard focus
    /// before pasting or committing text. Matches <c>ContextCapture.evaluateTargetStillFocused</c>
    /// plus optional Windows HWND check for same-PID multi-window switches.
    /// </summary>
    public static bool EvaluateTargetStillFocused(
        int targetProcessId,
        int focusedProcessId,
        bool isFloatingOverlay,
        bool isLauncher,
        int currentFrontProcessId,
        int? currentFocusedProcessId,
        bool currentFocusIsOverlay = false,
        nint targetWindowHandle = 0,
        nint currentFrontWindowHandle = 0)
    {
        if (targetProcessId == 0 && focusedProcessId == 0)
        {
            if (targetWindowHandle != 0 && currentFrontWindowHandle != 0)
            {
                return targetWindowHandle == currentFrontWindowHandle;
            }

            return true;
        }

        // Non-activating overlay (e.g. Spotlight / SearchHost / menu-bar popover over another frontmost app):
        // require the overlay's own PID to still hold system focus so dismissing it never pastes into
        // the underlying frontmost app.
        if (focusedProcessId > 0 && targetProcessId > 0 && focusedProcessId != targetProcessId)
        {
            return currentFocusedProcessId == focusedProcessId;
        }

        if (targetProcessId != 0 && currentFrontProcessId != targetProcessId)
        {
            return false;
        }

        // On Windows, detect switching between two distinct top-level windows owned by the same PID.
        if (targetWindowHandle != 0 && currentFrontWindowHandle != 0 && targetWindowHandle != currentFrontWindowHandle)
        {
            return false;
        }

        // Abort if a different process took system focus as a non-activating overlay mid-polish.
        if (currentFocusedProcessId.HasValue
            && currentFocusedProcessId.Value > 0
            && focusedProcessId > 0
            && currentFocusedProcessId.Value != focusedProcessId)
        {
            return false;
        }

        // For in-app popovers / floating panels (same PID as host app, not a standalone launcher),
        // require focus to remain inside an overlay so closing the popover never pastes into the main document.
        if (isFloatingOverlay && !isLauncher)
        {
            return currentFocusIsOverlay;
        }

        return true;
    }

    /// <summary>
    /// Evaluates whether a <see cref="CapturedContext"/> still owns foreground focus given
    /// the current foreground process, optional focused process, and optional foreground window handle.
    /// </summary>
    public static bool EvaluateTargetStillFocused(
        CapturedContext context,
        int currentFrontProcessId,
        int? currentFocusedProcessId = null,
        bool currentFocusIsOverlay = false,
        nint currentFrontWindowHandle = 0)
    {
        ArgumentNullException.ThrowIfNull(context);
        return EvaluateTargetStillFocused(
            targetProcessId: context.TargetProcessId,
            focusedProcessId: context.FocusedProcessId,
            isFloatingOverlay: context.IsFloatingOverlay,
            isLauncher: IsLauncherApp(context.BundleId),
            currentFrontProcessId: currentFrontProcessId,
            currentFocusedProcessId: currentFocusedProcessId,
            currentFocusIsOverlay: currentFocusIsOverlay,
            targetWindowHandle: context.TargetWindowHandle,
            currentFrontWindowHandle: currentFrontWindowHandle);
    }
}
