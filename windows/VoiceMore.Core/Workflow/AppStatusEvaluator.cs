using System.Text.RegularExpressions;
using VoiceMore.Core.Models;

namespace VoiceMore.Core.Workflow;

public sealed record SettingsCueInfo(string Text, bool ShowWarningIcon);

/// <summary>
/// Evaluates the canonical 8-level priority application status shared across the
/// NavigationView footer, Tray Panel footer, and Tray icon tooltip (<c>"Voice More · " + text</c>).
/// Matches main-window.md Section 3.3 and settings-onboarding-tray.md Section 6.
/// </summary>
public static partial class AppStatusEvaluator
{
    [GeneratedRegex(@"^https?://(127\.0\.0\.1|localhost|\[::1\])(:|/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LocalhostUrlRegex();

    public static bool IsLocalAddress(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return false;
        }

        return LocalhostUrlRegex().IsMatch(baseUrl.Trim());
    }

    public static int ComputeDownloadPercent(long downloadedBytes, long totalBytes)
    {
        if (totalBytes <= 0)
        {
            return 0;
        }

        double ratio = Math.Clamp((double)downloadedBytes / totalBytes, 0.0, 1.0);
        return (int)Math.Round(ratio * 100.0, MidpointRounding.AwayFromZero);
    }

    public static int ComputePackDownloadPercent(double downloadedGB, ModelPackKind pack)
    {
        double totalGB = ModelPresetInfo.GetPackTotalSizeGB(pack);
        if (totalGB <= 0.0)
        {
            return 0;
        }

        double ratio = Math.Clamp(downloadedGB / totalGB, 0.0, 1.0);
        return (int)Math.Round(ratio * 100.0, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Evaluates the strict 8-level priority table from top to bottom (first matching condition wins):
    /// <list type="number">
    /// <item>No microphone permission -&gt; <c>需要麦克风权限</c></item>
    /// <item>llama.cpp offline -&gt; <c>llama.cpp 未连接</c></item>
    /// <item>llama.cpp connecting -&gt; <c>正在连接</c></item>
    /// <item>Models downloading -&gt; <c>正在下载模型 {pct}%</c></item>
    /// <item>Model download paused or interrupted -&gt; <c>模型没下载完</c></item>
    /// <item>Models missing -&gt; <c>还没有模型</c></item>
    /// <item>Ready + localhost address -&gt; <c>就绪 · 本机处理</c></item>
    /// <item>Ready + remote address -&gt; <c>就绪</c></item>
    /// </list>
    /// </summary>
    public static AppStatusInfo Evaluate(
        bool hasMicrophonePermission,
        ServerConnectionState serverState,
        ModelCollectionState modelState,
        string? llamaBaseUrl,
        int? downloadPercent = null)
    {
        if (!hasMicrophonePermission)
        {
            return new AppStatusInfo(
                AppStatusLevel.NoMicPermission,
                AppStatusTone.Warning,
                "需要麦克风权限");
        }

        if (serverState == ServerConnectionState.Off)
        {
            return new AppStatusInfo(
                AppStatusLevel.ServerOffline,
                AppStatusTone.Warning,
                "llama.cpp 未连接");
        }

        if (serverState == ServerConnectionState.Wait)
        {
            return new AppStatusInfo(
                AppStatusLevel.ServerConnecting,
                AppStatusTone.Neutral,
                "正在连接");
        }

        if (modelState == ModelCollectionState.Run)
        {
            int pct = Math.Clamp(downloadPercent ?? 0, 0, 100);
            return new AppStatusInfo(
                AppStatusLevel.ModelsDownloading,
                AppStatusTone.Accent,
                $"正在下载模型 {pct}%",
                DownloadPercent: pct);
        }

        if (modelState is ModelCollectionState.Stop or ModelCollectionState.Cut)
        {
            return new AppStatusInfo(
                AppStatusLevel.ModelsDownloadIncomplete,
                AppStatusTone.Warning,
                "模型没下载完");
        }

        if (modelState == ModelCollectionState.None)
        {
            return new AppStatusInfo(
                AppStatusLevel.ModelsMissing,
                AppStatusTone.Warning,
                "还没有模型");
        }

        if (IsLocalAddress(llamaBaseUrl))
        {
            return new AppStatusInfo(
                AppStatusLevel.ReadyLocal,
                AppStatusTone.Ok,
                "就绪 · 本机处理");
        }

        return new AppStatusInfo(
            AppStatusLevel.ReadyRemote,
            AppStatusTone.Ok,
            "就绪");
    }

    /// <summary>
    /// Evaluates the Settings Home › AI Models right-side cue per settings-onboarding-tray.md Section 2.1.
    /// </summary>
    public static SettingsCueInfo? EvaluateSettingsModelsCue(
        ServerConnectionState serverState,
        ModelCollectionState modelState,
        int? downloadPercent = null)
    {
        if (serverState == ServerConnectionState.Off)
        {
            return new SettingsCueInfo("llama.cpp 未连接", ShowWarningIcon: true);
        }

        if (serverState == ServerConnectionState.Wait)
        {
            return new SettingsCueInfo("正在连接", ShowWarningIcon: false);
        }

        return modelState switch
        {
            ModelCollectionState.None => new SettingsCueInfo("还没有模型", ShowWarningIcon: true),
            ModelCollectionState.Run => new SettingsCueInfo($"正在下载 {Math.Clamp(downloadPercent ?? 0, 0, 100)}%", ShowWarningIcon: false),
            ModelCollectionState.Stop => new SettingsCueInfo("下载已暂停", ShowWarningIcon: false),
            ModelCollectionState.Cut => new SettingsCueInfo("下载中断了", ShowWarningIcon: true),
            _ => null,
        };
    }
}
