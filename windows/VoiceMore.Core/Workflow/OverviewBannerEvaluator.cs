using System.Globalization;
using VoiceMore.Core.Input;
using VoiceMore.Core.Models;

namespace VoiceMore.Core.Workflow;

/// <summary>
/// Evaluates the strict 8-priority Overview <c>Need*</c> InfoBar selector (at most one banner
/// shown at a time; returns <c>null</c> when all checks pass or optional notices are dismissed).
/// Matches main-window.md Section 6.2 and visual-dictation.md Section 2.4 (AltGr layout rule).
/// </summary>
public static class OverviewBannerEvaluator
{
    private const double DefaultDownloadRateGBPerMinute = 0.75;

    /// <summary>
    /// Selects the single highest-priority Overview banner:
    /// 1 Mic -&gt; 2 Server -&gt; 3 NoModel -&gt; 4 Downloading -&gt; 5 Paused -&gt; 6 Cut -&gt; 7 NoFn -&gt; 8 NoIme.
    /// </summary>
    public static OverviewBannerInfo? Evaluate(
        AppSettings settings,
        bool hasMicrophonePermission,
        ServerConnectionState serverState,
        ModelCollectionState modelState,
        ImeRegistrationState imeState,
        bool isAltGrKeyboardLayout = false,
        ModelPackKind selectedPack = ModelPackKind.Full,
        double downloadedGB = 0.0,
        double? totalGBOverride = null,
        int? estimatedMinutesRemaining = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // Priority 1: NeedMic
        if (!hasMicrophonePermission)
        {
            return new OverviewBannerInfo(
                Kind: OverviewBannerKind.NeedMic,
                Severity: BannerSeverity.Warning,
                Title: "麦克风访问已关闭",
                Description: "在 Windows 隐私设置里允许后才能听写。",
                PrimaryActionLabel: "打开隐私设置",
                SecondaryActionLabel: null,
                IsDismissible: false);
        }

        // Priority 2: NeedServer
        if (serverState != ServerConnectionState.On)
        {
            return new OverviewBannerInfo(
                Kind: OverviewBannerKind.NeedServer,
                Severity: BannerSeverity.Warning,
                Title: "连不上 llama.cpp",
                Description: "现在无法听写。请确认它正在运行，然后重新连接。",
                PrimaryActionLabel: serverState == ServerConnectionState.Wait ? "正在连接…" : "重新连接",
                SecondaryActionLabel: "打开设置",
                IsDismissible: false);
        }

        double totalGB = totalGBOverride ?? ModelPresetInfo.GetPackTotalSizeGB(selectedPack);
        double clampedDownGB = Math.Clamp(downloadedGB, 0.0, totalGB);
        double progressRatio = totalGB > 0.0 ? Math.Clamp(clampedDownGB / totalGB, 0.0, 1.0) : 0.0;
        string totalText = totalGB.ToString("0.0", CultureInfo.InvariantCulture);
        string downText = clampedDownGB.ToString("0.0", CultureInfo.InvariantCulture);

        // Priority 3: NeedModel
        if (modelState == ModelCollectionState.None)
        {
            return new OverviewBannerInfo(
                Kind: OverviewBannerKind.NeedModel,
                Severity: BannerSeverity.Warning,
                Title: "还没有模型",
                Description: $"下载识别和润色模型后才能听写，共 {totalText} GB。",
                PrimaryActionLabel: "下载",
                SecondaryActionLabel: null,
                IsDismissible: false,
                TotalGB: totalGB);
        }

        // Priority 4: NeedModelRun (downloading)
        if (modelState == ModelCollectionState.Run)
        {
            int eta = estimatedMinutesRemaining
                ?? Math.Max(1, (int)Math.Ceiling(Math.Max(0.0, totalGB - clampedDownGB) / DefaultDownloadRateGBPerMinute));

            return new OverviewBannerInfo(
                Kind: OverviewBannerKind.NeedModelRun,
                Severity: BannerSeverity.Informational,
                Title: "正在下载模型",
                Description: $"{downText} / {totalText} GB，还要约 {eta} 分钟",
                PrimaryActionLabel: "暂停",
                SecondaryActionLabel: null,
                IsDismissible: false,
                ProgressRatio: progressRatio,
                DownloadedGB: clampedDownGB,
                TotalGB: totalGB,
                EstimatedMinutesRemaining: eta);
        }

        // Priority 5: NeedModelPaused
        if (modelState == ModelCollectionState.Stop)
        {
            return new OverviewBannerInfo(
                Kind: OverviewBannerKind.NeedModelPaused,
                Severity: BannerSeverity.Warning,
                Title: "下载已暂停",
                Description: $"{downText} / {totalText} GB",
                PrimaryActionLabel: "继续",
                SecondaryActionLabel: null,
                IsDismissible: false,
                ProgressRatio: progressRatio,
                DownloadedGB: clampedDownGB,
                TotalGB: totalGB);
        }

        // Priority 6: NeedModelCut
        if (modelState == ModelCollectionState.Cut)
        {
            return new OverviewBannerInfo(
                Kind: OverviewBannerKind.NeedModelCut,
                Severity: BannerSeverity.Warning,
                Title: "下载中断了",
                Description: $"{downText} / {totalText} GB",
                PrimaryActionLabel: "继续",
                SecondaryActionLabel: null,
                IsDismissible: false,
                ProgressRatio: progressRatio,
                DownloadedGB: clampedDownGB,
                TotalGB: totalGB);
        }

        // Priority 7: NeedKey (unverified Right Fn; respects AltGr layout recommendation)
        if (FnFallbackPolicy.ShouldShowOverviewBanner(settings))
        {
            FnFallbackRecommendation rec = FnFallbackPolicy.GetRecommendation(isAltGrKeyboardLayout);
            return new OverviewBannerInfo(
                Kind: OverviewBannerKind.NeedKey,
                Severity: BannerSeverity.Warning,
                Title: rec.BannerTitle,
                Description: rec.BannerDescription,
                PrimaryActionLabel: rec.ActionButtonLabel,
                SecondaryActionLabel: null,
                IsDismissible: true);
        }

        // Priority 8: NeedIme (live cursor draft ON, TSF IME not installed, not dismissed)
        if (settings.EnableLiveCursorDraft
            && imeState == ImeRegistrationState.None
            && !settings.HideIMENotice)
        {
            return new OverviewBannerInfo(
                Kind: OverviewBannerKind.NeedIme,
                Severity: BannerSeverity.Informational,
                Title: "安装 Voice More 输入法",
                Description: "草稿就能边说边出现在光标处；现在显示在语音条里。",
                PrimaryActionLabel: "安装…",
                SecondaryActionLabel: null,
                IsDismissible: true);
        }

        return null;
    }
}
