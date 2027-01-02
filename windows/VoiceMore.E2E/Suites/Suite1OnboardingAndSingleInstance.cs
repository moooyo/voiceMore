using VoiceMore.Core.Models;
using VoiceMore.Core.Storage;
using VoiceMore.E2E.Infrastructure;
using VoiceMore.Platform.Interop;

namespace VoiceMore.E2E.Suites;

/// <summary>
/// Suite 1 — Real foreground First-Run Onboarding (Steps 1–5) + Per-Data-Dir Single-Instance Activation.
/// </summary>
public static class Suite1OnboardingAndSingleInstance
{
    private const string SuiteName = "Suite1.Onboarding";
    private const string ExpectedInstallCommands = "winget install llama.cpp\nllama service start";

    public static async Task RunAsync(E2eReporter reporter, UiaDriver uia, string appExePath)
    {
        using AppProcessSession app = new(appExePath, "Suite1");
        MockLlamaCppServer? mockServer = null;

        try
        {
            nint onboardingHwnd = 0;
            nint mainHwnd = 0;

            bool ok = await reporter.RunCaseAsync(SuiteName, "S1.1 First-run opens OnboardingWindow (~680x560) and MainWindow is hidden", async () =>
            {
                app.Start(useSyntheticAudio: true);

                UiaNodeInfo welcome = await uia.WaitForNodeInAppAsync(
                    app.Pid,
                    static n => n.Name == "欢迎使用 Voice More",
                    "Onboarding welcome title",
                    timeoutMs: 15_000).ConfigureAwait(false);

                List<nint> visibleWindows = UiaDriver.FindTopLevelWindowsByPid(app.Pid, visibleOnly: true)
                    .Where(static h => Win32Native.GetWindowRect(h, out Win32Native.RECT r) && r.Width >= 200 && r.Height >= 200)
                    .ToList();

                E2eAssert.Equal(1, visibleWindows.Count, "Visible top-level window count on fresh launch");
                onboardingHwnd = visibleWindows[0];

                (double wDip, double hDip) = UiaDriver.GetWindowSizeDip(onboardingHwnd);
                E2eAssert.True(
                    Math.Abs(wDip - 680.0) <= 28.0 && Math.Abs(hDip - 560.0) <= 28.0,
                    $"Expected OnboardingWindow ~680x560 DIP, got {wDip:0.0}x{hDip:0.0} DIP");

                UiaNodeInfo? mainOverviewNav = uia.FindFirstNodeInWindow(onboardingHwnd, static n => n.AutomationId == "NavItemOverview");
                E2eAssert.True(mainOverviewNav is null, "MainWindow navigation must NOT be open during first-run onboarding");

                return $"Onboarding HWND=0x{onboardingHwnd:X} ({wDip:0}x{hDip:0} DIP), welcome='{welcome.Name}'";
            }).ConfigureAwait(false);

            if (!ok) return;

            ok = await reporter.RunCaseAsync(SuiteName, "S1.2 Step 1 offline warning, Copy Commands clipboard, connect to Mock llama.cpp", async () =>
            {
                await UiaDriver.EnsureForegroundAsync(onboardingHwnd).ConfigureAwait(false);

                // Wait for initial startup probe to settle to offline (Connect button enabled) & offline banner visible
                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.AutomationId == "PermServerConnectButton" && n.IsEnabled,
                    "Offline Connect button enabled after initial server probe",
                    timeoutMs: 10_000).ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name == "还没安装？在终端依次运行",
                    "Offline installation hint InfoBar",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Re-confirm foreground right before clicking Copy Commands after initial network probe wait
                await UiaDriver.EnsureForegroundAsync(onboardingHwnd).ConfigureAwait(false);
                ClipboardGuard.SetText("E2E_BEFORE_COPY_COMMANDS");
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "PermCopyCommandsButton" && n.ControlType == UiaDriver.ControlTypeButton,
                    "Copy Commands button").ConfigureAwait(false);

                string? copied = await ClipboardGuard.WaitForTextAsync(
                    static t => string.Equals(t, ExpectedInstallCommands, StringComparison.Ordinal),
                    timeoutMs: 3000).ConfigureAwait(false);
                E2eAssert.Equal(ExpectedInstallCommands, copied, "Clipboard after clicking 复制命令");

                // Start real local mock llama.cpp server (empty models so Step 2 runs full SSE download)
                mockServer = new MockLlamaCppServer(seedDefaultLoadedModels: false)
                {
                    HoldFirstDownloadAtMidpoint = true,
                    DownloadTickMs = 80,
                };

                // Enter mock server URL into "服务地址" TextBox
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeEdit && (n.Name == "服务地址" || n.AutomationId == "PermServerUrlBox"),
                    "Server URL TextBox").ConfigureAwait(false);
                await Task.Delay(60).ConfigureAwait(false);
                await InputDriver.ClearAndTypeTextAsync(mockServer.BaseUrl).ConfigureAwait(false);
                await Task.Delay(60).ConfigureAwait(false);

                // Click "连接" (ensure enabled)
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "PermServerConnectButton" && n.IsEnabled,
                    "Connect button").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name == "已连接",
                    "Green 已连接 badge",
                    timeoutMs: 8000).ConfigureAwait(false);

                // Advance to Step 2
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NextButton" || n.Name == "下一步",
                    "Step 1 Next button").ConfigureAwait(false);

                return $"Connected to {mockServer.BaseUrl} via real HTTP /health";
            }).ConfigureAwait(false);

            if (!ok) return;

            ok = await reporter.RunCaseAsync(SuiteName, "S1.3 Step 2 pack switch + real SSE download -> Pause -> Resume -> Ready", async () =>
            {
                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name == "下载两个模型",
                    "Step 2 title",
                    timeoutMs: 6000).ConfigureAwait(false);

                // Switch to Lite pack
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.Name == "轻量 · 2.2 GB",
                    "Lite pack SegmentedItem").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name.Contains("下载 2.2 GB", StringComparison.Ordinal),
                    "Download 2.2 GB button label",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Switch back to Recommended pack
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.Name == "推荐 · 5.3 GB",
                    "Recommended pack SegmentedItem").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name.Contains("下载 5.3 GB", StringComparison.Ordinal),
                    "Download 5.3 GB button label",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Start real SSE download
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "ModelStartDownloadButton" || n.Name.Contains("下载 5.3 GB", StringComparison.Ordinal),
                    "Start download 5.3 GB button").ConfigureAwait(false);

                // Assert real SSE progress updates (> 0%) and Pause button visible
                UiaNodeInfo progressBar = await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.ControlType == UiaDriver.ControlTypeProgressBar && n.RangeValue.HasValue && n.RangeValue.Value > 0.0,
                    "SSE download ProgressBar > 0%",
                    timeoutMs: 8000).ConfigureAwait(false);

                // Pause download
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "ModelPauseResumeButton" || (n.ControlType == UiaDriver.ControlTypeButton && n.Name == "暂停"),
                    "Pause button").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name == "下载已暂停",
                    "Paused state title 下载已暂停",
                    timeoutMs: 6000).ConfigureAwait(false);

                await UiaDriver.WaitUntilAsync(
                    () => mockServer!.GetUnloadRequests().Count >= 2,
                    "Mock server received POST /models/unload for both ASR and LLM on Pause",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Resume download -> wait for download_finished -> "模型准备好了"
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "ModelPauseResumeButton" || (n.ControlType == UiaDriver.ControlTypeButton && n.Name == "继续"),
                    "Resume button").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name == "模型准备好了",
                    "Completed title 模型准备好了",
                    timeoutMs: 10_000).ConfigureAwait(false);

                // Advance to Step 3
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NextButton" || n.Name == "下一步",
                    "Step 2 Next button").ConfigureAwait(false);

                return $"Observed SSE progress {progressBar.RangeValue:0}%, paused via /models/unload, resumed to Ready";
            }).ConfigureAwait(false);

            if (!ok) return;

            ok = await reporter.RunCaseAsync(SuiteName, "S1.4 Step 3 Mic controls & Step 4 Key fallback toggle -> Step 5 Start Using", async () =>
            {
                // Step 3: Mic
                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.AutomationId == "MicDeviceComboBox" || n.Name == "选择麦克风",
                    "Step 3 Microphone ComboBox",
                    timeoutMs: 6000).ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.AutomationId == "MicWhisperToggle" || n.Name == "轻声模式",
                    "Step 3 Whisper Mode Toggle",
                    timeoutMs: 4000).ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NextButton" || n.Name == "下一步",
                    "Step 3 Next button").ConfigureAwait(false);

                // Step 4: Keys
                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name == "按一下右 Fn 试试",
                    "Step 4 Right Fn test prompt",
                    timeoutMs: 6000).ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "KeysTestActionButton" || n.Name.Contains("没反应，改用", StringComparison.Ordinal),
                    "Switch to Right Alt fallback button").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name.StartsWith("已改用右", StringComparison.Ordinal),
                    "Switched to Right Alt confirmation title",
                    timeoutMs: 4000).ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "KeysTestActionButton" || n.Name == "再试右 Fn",
                    "Retry Right Fn button").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name == "按一下右 Fn 试试",
                    "Restored Right Fn prompt",
                    timeoutMs: 4000).ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "KeysTestActionButton" || n.Name.Contains("没反应，改用", StringComparison.Ordinal),
                    "Switch back to Right Alt fallback button").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name.StartsWith("已改用右", StringComparison.Ordinal),
                    "Switched back to Right Alt confirmation",
                    timeoutMs: 4000).ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NextButton" || n.Name == "下一步",
                    "Step 4 Next button").ConfigureAwait(false);

                // Step 5: Play -> hold Right Alt in real practice sandbox (must NOT write to history) -> Click "开始使用"
                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.Name == "来，说一句",
                    "Step 5 Practice title",
                    timeoutMs: 6000).ConfigureAwait(false);

                const string practiceExpected = "首次向导练习沙盒通过。";
                mockServer!.DefaultAsrText = "嗯首次向导练习沙盒通过";
                mockServer!.DefaultDictationPolishText = practiceExpected;

                await UiaDriver.EnsureForegroundAsync(onboardingHwnd).ConfigureAwait(false);
                await Task.Delay(120).ConfigureAwait(false);

                InputDriver.RightAltDown();
                try
                {
                    await uia.WaitForNodeInWindowAsync(
                        onboardingHwnd,
                        static n => n.AutomationId == "PlayTipText" && n.Name == "说完就松开",
                        "Step 5 Practice recording active (说完就松开)",
                        timeoutMs: 3000).ConfigureAwait(false);
                    await Task.Delay(300).ConfigureAwait(false);
                }
                finally
                {
                    InputDriver.RightAltUp();
                }

                await uia.WaitForNodeInWindowAsync(
                    onboardingHwnd,
                    static n => n.AutomationId == "PlayDraftTextBlock"
                        && n.Name.Contains(practiceExpected, StringComparison.Ordinal),
                    "Step 5 Practice polished result displayed",
                    timeoutMs: 8000).ConfigureAwait(false);

                using (DatabaseStore practiceDb = new(app.DatabasePath))
                {
                    E2eAssert.Equal(0, practiceDb.ListHistory(50).Count, "Step 5 practice MUST NOT save to dictation_history");
                }

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NextButton" || n.Name == "开始使用",
                    "Finish onboarding 开始使用 button").ConfigureAwait(false);

                // Assert OnboardingWindow closes and MainWindow opens automatically
                await uia.WaitForNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NavItemOverview" || n.Name == "概览",
                    "MainWindow Overview navigation item after onboarding",
                    timeoutMs: 10_000).ConfigureAwait(false);

                await UiaDriver.WaitUntilAsync(
                    () => !Win32Native.IsWindow(onboardingHwnd) || !Win32Native.IsWindowVisible(onboardingHwnd),
                    "OnboardingWindow closed",
                    timeoutMs: 5000).ConfigureAwait(false);

                // Locate MainWindow HWND
                mainHwnd = await UiaDriver.WaitForConditionAsync(
                    () => UiaDriver.FindTopLevelWindowsByPid(app.Pid, visibleOnly: true)
                        .FirstOrDefault(h => h != onboardingHwnd && Win32Native.GetWindowRect(h, out Win32Native.RECT r) && r.Width >= 600),
                    static h => h != 0,
                    "MainWindow visible HWND",
                    timeoutMs: 6000).ConfigureAwait(false);

                // Verify settings.json persisted hasCompletedOnboarding=true
                AppSettings saved = await UiaDriver.WaitForConditionAsync(
                    () => app.ReadSettings(),
                    static s => s is { HasCompletedOnboarding: true },
                    "settings.json hasCompletedOnboarding=true",
                    timeoutMs: 4000).ConfigureAwait(false);

                E2eAssert.True(saved.HasCompletedOnboarding, "HasCompletedOnboarding must be true");
                return $"Onboarding completed cleanly; MainWindow HWND=0x{mainHwnd:X}; hasCompletedOnboarding=true";
            }).ConfigureAwait(false);

            if (!ok) return;

            await reporter.RunCaseAsync(SuiteName, "S1.5 Single-Instance activation restores minimized MainWindow to foreground", async () =>
            {
                const int SW_MINIMIZE = 6;
                Win32Native.ShowWindow(mainHwnd, SW_MINIMIZE);
                await UiaDriver.WaitUntilAsync(
                    () => UiaDriver.IsWindowMinimized(mainHwnd),
                    "MainWindow minimized",
                    timeoutMs: 4000).ConfigureAwait(false);

                (bool exited, int exitCode) = await app.LaunchSecondaryInstanceAsync(timeoutMs: 5000).ConfigureAwait(false);
                E2eAssert.True(exited, "Second VoiceMore.App.exe instance must exit within 5s");
                E2eAssert.Equal(0, exitCode, "Second instance exit code");

                await UiaDriver.WaitUntilAsync(
                    () => !UiaDriver.IsWindowMinimized(mainHwnd)
                        && Win32Native.IsWindowVisible(mainHwnd)
                        && Win32Native.GetForegroundWindow() == mainHwnd,
                    "Primary MainWindow restored to foreground by single-instance signal",
                    timeoutMs: 6000).ConfigureAwait(false);

                return "Secondary exited with 0 and restored primary MainWindow to foreground";
            }).ConfigureAwait(false);
        }
        finally
        {
            InputDriver.ReleaseAllModifiersSafe();
            mockServer?.Dispose();
        }
    }
}
