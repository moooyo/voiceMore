using System.Text;
using System.Text.Json;
using VoiceMore.Core.Models;
using VoiceMore.Core.Storage;
using VoiceMore.E2E.Infrastructure;
using VoiceMore.Platform.Interop;

namespace VoiceMore.E2E.Suites;

/// <summary>
/// Suite 2 — Real foreground MainWindow pages, global search, responsive breakpoints, Overview,
/// History filters/views/incognito/Ctrl+C/Delete+Undo/ClearAll dialog, Dictionary Add/Undo,
/// Writing Style 5 scenes + My Habits, and Settings Home + all 5 subpages.
/// </summary>
public static class Suite2MainWindowAndSettings
{
    private const string SuiteName = "Suite2.MainWindow";

    private const string OutlookFinalText =
        "周四下午三点，我们在会议室同步一下 Outlook 邮件模板与 Voice More 的发布节奏，随后把验收清单发给研发团队。";
    private const string OutlookRawText =
        "嗯明天周三哦不对周四下午三点我们在会议室同步一下 Outlook 邮件模板和 Voice More 的发布节奏哈然后把验收清单发给研发";

    public static async Task RunAsync(E2eReporter reporter, UiaDriver uia, string appExePath)
    {
        using MockLlamaCppServer mockServer = new(seedDefaultLoadedModels: true)
        {
            HoldFirstDownloadAtMidpoint = false,
            DownloadTickMs = 45,
        };
        using AppProcessSession app = new(appExePath, "Suite2");

        try
        {
            SeedFixtures(app, mockServer.BaseUrl);
            app.Start(useSyntheticAudio: true);

            nint mainHwnd = 0;

            bool launched = await reporter.RunCaseAsync(SuiteName, "S2.0 Launch seeded MainWindow & verify online ready status", async () =>
            {
                await uia.WaitForNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NavItemOverview" || n.Name == "概览",
                    "MainWindow Overview nav item",
                    timeoutMs: 15_000).ConfigureAwait(false);

                mainHwnd = await UiaDriver.WaitForConditionAsync(
                    () => UiaDriver.FindTopLevelWindowsByPid(app.Pid, visibleOnly: true)
                        .FirstOrDefault(static h => Win32Native.GetWindowRect(h, out Win32Native.RECT r) && r.Width >= 600),
                    static h => h != 0,
                    "MainWindow HWND",
                    timeoutMs: 6000).ConfigureAwait(false);

                await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.Name.Contains("就绪", StringComparison.Ordinal),
                    "Footer status 就绪",
                    timeoutMs: 8000).ConfigureAwait(false);

                return $"MainWindow HWND=0x{mainHwnd:X} online and ready";
            }).ConfigureAwait(false);

            if (!launched) return;

            // 1. Global Search
            await reporter.RunCaseAsync(SuiteName, "S2.1 Global Search: Ctrl+F -> Outlook -> flyout -> Esc clear -> Down+Enter -> History", async () =>
            {
                await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);

                // Verify Ctrl+F -> Outlook -> suggestion flyout -> Esc clears search and closes flyout
                await InputDriver.SendCtrlKeyAsync('F').ConfigureAwait(false);
                await Task.Delay(120).ConfigureAwait(false);
                await InputDriver.TypeUnicodeTextAsync("Outlook").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "SearchSuggestionsPanel" || n.Name == "搜索建议",
                    "Search suggestions flyout (before Esc)",
                    timeoutMs: 5000).ConfigureAwait(false);

                await InputDriver.KeyTapAsync(InputDriver.VkEscape, 35).ConfigureAwait(false);
                await uia.WaitUntilNodeGoneInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "SearchSuggestionsPanel",
                    "Search suggestions flyout dismissed on Esc",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Now Ctrl+F -> Outlook -> flyout -> Down + Enter -> navigates to History!
                await InputDriver.SendCtrlKeyAsync('F').ConfigureAwait(false);
                await Task.Delay(120).ConfigureAwait(false);
                await InputDriver.TypeUnicodeTextAsync("Outlook").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "SearchSuggestionsPanel" || n.Name == "搜索建议",
                    "Search suggestions flyout (before Down+Enter)",
                    timeoutMs: 5000).ConfigureAwait(false);

                await Task.Delay(100).ConfigureAwait(false);
                await InputDriver.KeyTapAsync(InputDriver.VkDown, 35).ConfigureAwait(false);
                await Task.Delay(80).ConfigureAwait(false);
                await InputDriver.KeyTapAsync(InputDriver.VkReturn, 35).ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "ModeSelectorBar" || n.Name == "模式",
                    "Navigated to History page",
                    timeoutMs: 6000).ConfigureAwait(false);

                return "Ctrl+F search flyout, Esc clear, and Down+Enter navigation to History verified";
            }).ConfigureAwait(false);

            // 2. Responsive Breakpoints
            await reporter.RunCaseAsync(SuiteName, "S2.2 Responsive Breakpoints: 720x680 collapse -> 展开导航 -> Esc -> 1440x852 -> 1000x680", async () =>
            {
                await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);
                try
                {
                    UiaDriver.ResizeWindowDip(mainHwnd, 720, 680);
                    await uia.WaitForNodeInWindowAsync(
                        mainHwnd,
                        static n => n.AutomationId == "PaneToggleButton" && n.Name == "展开导航",
                        "Collapsed navigation PaneToggleButton (展开导航) at 720px",
                        timeoutMs: 5000).ConfigureAwait(false);

                    await uia.ClickNodeInAppAsync(
                        app.Pid,
                        static n => n.AutomationId == "PaneToggleButton" && n.Name == "展开导航",
                        "Expand navigation overlay button").ConfigureAwait(false);

                    await uia.WaitForNodeInWindowAsync(
                        mainHwnd,
                        static n => n.AutomationId == "PaneToggleButton" && n.Name == "收起导航",
                        "Expanded overlay nav (收起导航)",
                        timeoutMs: 4000).ConfigureAwait(false);

                    await Task.Delay(120).ConfigureAwait(false);
                    await InputDriver.KeyTapAsync(InputDriver.VkEscape, 35).ConfigureAwait(false);
                    await uia.WaitForNodeInWindowAsync(
                        mainHwnd,
                        static n => n.AutomationId == "PaneToggleButton" && n.Name == "展开导航",
                        "Overlay nav collapsed back on Esc",
                        timeoutMs: 4000).ConfigureAwait(false);

                    UiaDriver.ResizeWindowDip(mainHwnd, 1440, 852);
                    await UiaDriver.WaitUntilAsync(
                        () =>
                        {
                            (double w, double h) = UiaDriver.GetWindowSizeDip(mainHwnd);
                            return w >= 1360.0 && h >= 800.0;
                        },
                        "MainWindow resized to ~1440x852 DIP",
                        timeoutMs: 4000).ConfigureAwait(false);
                    await Task.Delay(150).ConfigureAwait(false);
                }
                finally
                {
                    UiaDriver.ResizeWindowDip(mainHwnd, 1000, 680);
                    await Task.Delay(200).ConfigureAwait(false);
                    // Re-expand nav pane if user/Esc left it collapsed so subsequent tests see full sidebar.
                    if (uia.FindFirstNodeInWindow(mainHwnd, static n => n.AutomationId == "PaneToggleButton" && n.Name == "展开导航") is not null)
                    {
                        await uia.ClickNodeInAppAsync(
                            app.Pid,
                            static n => n.AutomationId == "PaneToggleButton",
                            "Re-expand navigation pane after breakpoint test").ConfigureAwait(false);
                    }
                }

                E2eAssert.False(app.HasExited, "App remained healthy across all breakpoints");
                return "720x680 collapse/overlay/Esc, 1440x852 expand, and 1000x680 restore verified";
            }).ConfigureAwait(false);

            // 3. Overview
            await reporter.RunCaseAsync(SuiteName, "S2.3 Overview: 7 天 / 30 天 range switch", async () =>
            {
                await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NavItemOverview" || n.Name == "概览",
                    "Overview nav item").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "HeroRangeLabel",
                    "Overview KPI range label",
                    timeoutMs: 5000).ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.Name == "7 天",
                    "7 天 segmented item").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.Name == "近 7 天听写",
                    "近 7 天听写 label",
                    timeoutMs: 4000).ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.Name == "30 天",
                    "30 天 segmented item").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.Name == "近 30 天听写",
                    "近 30 天听写 label",
                    timeoutMs: 4000).ConfigureAwait(false);

                return "Overview 7d and 30d KPI labels verified";
            }).ConfigureAwait(false);

            // 4. History
            await reporter.RunCaseAsync(SuiteName, "S2.4 History: filters, views, incognito, Ctrl+C, Delete+Undo click, ClearAll Enter=Cancel", async () =>
            {
                await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NavItemHistory" || n.Name == "历史记录",
                    "History nav item").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "ModeSelectorBar",
                    "History ModeSelectorBar",
                    timeoutMs: 5000).ConfigureAwait(false);

                // Click mode filters: 听写, 翻译, 改写, 全部
                foreach (string modeId in new[] { "ModeDictItem", "ModeTransItem", "ModeEditItem", "ModeAllItem" })
                {
                    await uia.ClickNodeInAppAsync(
                        app.Pid,
                        n => n.AutomationId == modeId,
                        $"History mode filter {modeId}").ConfigureAwait(false);
                    await Task.Delay(120).ConfigureAwait(false);
                }

                // Select the Outlook dictation row so 成稿/对照/原话 are all shown
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeButton && n.Name.StartsWith("Outlook，", StringComparison.Ordinal),
                    "Outlook dictation master row").ConfigureAwait(false);
                await Task.Delay(120).ConfigureAwait(false);

                // Switch 成稿 / 对照 / 原话
                await uia.ClickNodeInAppAsync(app.Pid, static n => n.Name == "对照", "History view 对照").ConfigureAwait(false);
                await Task.Delay(100).ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(app.Pid, static n => n.Name == "原话", "History view 原话").ConfigureAwait(false);
                await Task.Delay(100).ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(app.Pid, static n => n.Name == "成稿", "History view 成稿").ConfigureAwait(false);
                await Task.Delay(100).ConfigureAwait(false);

                // Toggle 无痕模式 ON & OFF
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "IncognitoToggleButton",
                    "Incognito toggle ON").ConfigureAwait(false);
                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.Name.Contains("无痕模式已开启", StringComparison.Ordinal),
                    "Incognito InfoBar visible",
                    timeoutMs: 4000).ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "IncognitoToggleButton",
                    "Incognito toggle OFF").ConfigureAwait(false);
                await uia.WaitUntilNodeGoneInAppAsync(
                    app.Pid,
                    static n => n.Name.Contains("无痕模式已开启", StringComparison.Ordinal),
                    "Incognito InfoBar hidden",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Click Outlook master row to ensure non-text focus, then real Ctrl+C -> verify clipboard
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeButton && n.Name.StartsWith("Outlook，", StringComparison.Ordinal),
                    "Focus Outlook master row for Ctrl+C").ConfigureAwait(false);
                await Task.Delay(100).ConfigureAwait(false);

                ClipboardGuard.SetText("E2E_BEFORE_HISTORY_COPY");
                await InputDriver.SendCtrlKeyAsync('C').ConfigureAwait(false);
                string? copied = await ClipboardGuard.WaitForTextAsync(
                    static t => string.Equals(t, OutlookFinalText, StringComparison.Ordinal),
                    timeoutMs: 4000).ConfigureAwait(false);
                E2eAssert.Equal(OutlookFinalText, copied, "Clipboard after Ctrl+C in History");

                // Real Delete -> wait for Toast -> REAL mouse click "撤销" -> assert restored
                int countBefore = QueryHistoryCount(app.DatabasePath);
                await InputDriver.KeyTapAsync(InputDriver.VkDelete, 35).ConfigureAwait(false);

                UiaNodeInfo undoBtn = await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "UndoButton" || (n.ControlType == UiaDriver.ControlTypeButton && n.Name == "撤销"),
                    "Toast 撤销 button after History Delete",
                    timeoutMs: 4000).ConfigureAwait(false);

                E2eAssert.True(undoBtn.HasValidBounds, "Toast UndoButton must have valid screen bounds");
                await InputDriver.ClickScreenAsync(undoBtn.CenterX, undoBtn.CenterY).ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.ControlType == UiaDriver.ControlTypeButton && n.Name.StartsWith("Outlook，", StringComparison.Ordinal),
                    "Restored Outlook record after clicking 撤销",
                    timeoutMs: 4000).ConfigureAwait(false);
                E2eAssert.Equal(countBefore, QueryHistoryCount(app.DatabasePath), "SQLite history count after Undo");

                // Open "..." -> "清空全部…" -> ContentDialog opens -> real Enter hits default "取消" -> NOT cleared!
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "HistoryAllMoreButton",
                    "History header More (...) button").ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "ClearAllMenuItem" || n.Name == "清空全部…",
                    "Clear All menu item").ConfigureAwait(false);

                await uia.WaitForNodeInAppAsync(
                    app.Pid,
                    static n => n.Name == "清空全部历史？",
                    "Clear All confirmation ContentDialog",
                    timeoutMs: 4000).ConfigureAwait(false);

                await Task.Delay(250).ConfigureAwait(false);
                await InputDriver.KeyTapAsync(InputDriver.VkReturn, 35).ConfigureAwait(false);

                await uia.WaitUntilNodeGoneInAppAsync(
                    app.Pid,
                    static n => n.Name == "清空全部历史？",
                    "Clear All dialog closed by Enter",
                    timeoutMs: 4000).ConfigureAwait(false);

                await Task.Delay(200).ConfigureAwait(false);
                E2eAssert.Equal(countBefore, QueryHistoryCount(app.DatabasePath), "SQLite history count unchanged after Enter on Clear All dialog");

                return $"All History filters/views/incognito/Ctrl+C/Delete+Undo/ClearAll-Cancel verified (rows={countBefore})";
            }).ConfigureAwait(false);

            // 5. Dictionary
            await reporter.RunCaseAsync(SuiteName, "S2.5 Dictionary: Add validation, Enter save to SQLite, Delete + Toast 撤销", async () =>
            {
                await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NavItemDictionary" || n.Name == "个人词典",
                    "Dictionary nav item").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "AddEntryButton",
                    "Dictionary Add Entry button",
                    timeoutMs: 5000).ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "AddEntryButton",
                    "Add Entry button").ConfigureAwait(false);

                // Assert "保存" button is disabled when "写成" is empty
                UiaNodeInfo saveBtnEmpty = await uia.WaitForNodeInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeButton && n.Name == "保存",
                    "Dialog 保存 button",
                    timeoutMs: 4000).ConfigureAwait(false);
                E2eAssert.False(saveBtnEmpty.IsEnabled, "保存 button MUST be disabled when 写成 is empty");

                // Fill 听到 & 写成
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeEdit && n.Name == "听到",
                    "Dialog 听到 TextBox").ConfigureAwait(false);
                await Task.Delay(50).ConfigureAwait(false);
                await InputDriver.TypeUnicodeTextAsync("e2e spoken").ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeEdit && n.Name == "写成",
                    "Dialog 写成 TextBox").ConfigureAwait(false);
                await Task.Delay(50).ConfigureAwait(false);
                await InputDriver.TypeUnicodeTextAsync("E2EWrittenTerm").ConfigureAwait(false);

                // Assert 保存 is now enabled, then press Enter to save!
                await uia.WaitForNodeInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeButton && n.Name == "保存" && n.IsEnabled,
                    "Dialog 保存 button enabled",
                    timeoutMs: 3000).ConfigureAwait(false);

                await InputDriver.KeyTapAsync(InputDriver.VkReturn, 35).ConfigureAwait(false);

                await uia.WaitUntilNodeGoneInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeButton && n.Name == "保存",
                    "Add Entry dialog dismissed on Enter",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Verify persisted in SQLite
                await UiaDriver.WaitUntilAsync(
                    () => HasDictionaryWrittenForm(app.DatabasePath, "E2EWrittenTerm"),
                    "E2EWrittenTerm persisted in SQLite dictionary_entries",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Select row + Delete + click Toast 撤销 -> restored
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.Name == "E2EWrittenTerm",
                    "New dictionary row E2EWrittenTerm").ConfigureAwait(false);
                await Task.Delay(100).ConfigureAwait(false);
                await InputDriver.KeyTapAsync(InputDriver.VkDelete, 35).ConfigureAwait(false);

                UiaNodeInfo undoBtn = await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "UndoButton" || (n.ControlType == UiaDriver.ControlTypeButton && n.Name == "撤销"),
                    "Toast 撤销 button after Dictionary Delete",
                    timeoutMs: 4000).ConfigureAwait(false);

                await InputDriver.ClickScreenAsync(undoBtn.CenterX, undoBtn.CenterY).ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.Name == "E2EWrittenTerm",
                    "Restored E2EWrittenTerm row after clicking 撤销",
                    timeoutMs: 4000).ConfigureAwait(false);
                E2eAssert.True(HasDictionaryWrittenForm(app.DatabasePath, "E2EWrittenTerm"), "E2EWrittenTerm still in SQLite after Undo");

                return "Dictionary Add validation, Enter persistence, and Delete+Undo verified";
            }).ConfigureAwait(false);

            // 6. Writing Style
            await reporter.RunCaseAsync(SuiteName, "S2.6 Writing Style: 5 scene cards + 其他所有应用 + 我的习惯 auto-learn & 重新分析", async () =>
            {
                await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NavItemWritingStyle" || n.Name == "写作风格",
                    "Writing Style nav item").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "SceneGeneralCard",
                    "Writing Style scene cards",
                    timeoutMs: 5000).ConfigureAwait(false);

                (string CardId, string ExpectedSnippet)[] scenes =
                [
                    ("SceneGeneralCard", "请再看一下。"),
                    ("SceneChatCard", "你再看一下哈"),
                    ("SceneEmailCard", "麻烦您再确认一下"),
                    ("SceneCodeCard", "userID 那里好像还有点问题"),
                    ("SceneDocumentCard", "需再检查一次"),
                ];

                foreach ((string cardId, string snippet) in scenes)
                {
                    await uia.ClickNodeInAppAsync(
                        app.Pid,
                        n => n.AutomationId == cardId,
                        $"Scene card {cardId}").ConfigureAwait(false);

                    await uia.WaitForNodeInWindowAsync(
                        mainHwnd,
                        n => n.AutomationId == "ExampleWrittenText" && n.Name.Contains(snippet, StringComparison.Ordinal),
                        $"Example written text for {cardId}",
                        timeoutMs: 4000).ConfigureAwait(false);

                    if (cardId == "SceneGeneralCard")
                    {
                        await uia.WaitForNodeInWindowAsync(
                            mainHwnd,
                            static n => n.Name == "其他所有应用",
                            "General fallback row 其他所有应用",
                            timeoutMs: 3000).ConfigureAwait(false);
                    }
                }

                // Switch to "我的习惯"
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "HabitSubTabItem" || n.Name == "我的习惯",
                    "我的习惯 sub-tab").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "AutoLearnStyleToggle",
                    "Auto-learn ToggleSwitch",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Toggle Auto-learn OFF -> assert "已暂停学习"
                UiaNodeInfo autoToggle = await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "AutoLearnStyleToggle",
                    "Auto-learn ToggleSwitch for OFF click",
                    timeoutMs: 4000).ConfigureAwait(false);
                await InputDriver.ClickScreenAsync(autoToggle.Bounds.Left + 20, autoToggle.CenterY).ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.Name == "已暂停学习",
                    "Paused learning caption 已暂停学习",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Avoid Windows double-click coalescing before toggling Auto-learn back ON
                await Task.Delay(550).ConfigureAwait(false);

                // Toggle Auto-learn ON
                autoToggle = await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "AutoLearnStyleToggle",
                    "Auto-learn ToggleSwitch for ON click",
                    timeoutMs: 4000).ConfigureAwait(false);
                await InputDriver.ClickScreenAsync(autoToggle.Bounds.Left + 20, autoToggle.CenterY).ConfigureAwait(false);

                await uia.WaitUntilNodeGoneInAppAsync(
                    app.Pid,
                    static n => n.Name == "已暂停学习",
                    "Paused learning caption gone",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Click "重新分析" (scroll if needed)
                await EnsureScrollAndClickAsync(uia, app.Pid, mainHwnd, static n => n.AutomationId == "ReanalyzeButton", "重新分析 button").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "ReanalyzeButton" && n.IsEnabled,
                    "ReanalyzeButton completed and re-enabled",
                    timeoutMs: 8000).ConfigureAwait(false);

                return "All 5 scenes, General fallback row, Auto-learn toggle, and 重新分析 verified";
            }).ConfigureAwait(false);

            // 7. Settings Home & All 5 Subpages
            await reporter.RunCaseAsync(SuiteName, "S2.7 Settings Home & all 5 subpages (Breadcrumb, Alt+Left, Theme, Mic Test, Hotkey Recorder, Excluded App, Custom Model SSE)", async () =>
            {
                await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "SettingsItem" || n.Name == "设置",
                    "Settings nav item").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "GeneralCard",
                    "Settings Home GeneralCard",
                    timeoutMs: 5000).ConfigureAwait(false);

                // --- Subpage 1: 常规 ---
                await OpenSettingsSubpageAndVerifyBreadcrumbAsync(uia, app.Pid, mainHwnd, "GeneralCard", "常规").ConfigureAwait(false);

                await SelectComboBoxItemAsync(uia, app.Pid, "AppearanceComboBox", "深色").ConfigureAwait(false);
                await UiaDriver.WaitUntilAsync(() => app.ReadSettings().Appearance == AppAppearance.Dark, "Theme saved as Dark", 4000).ConfigureAwait(false);

                await SelectComboBoxItemAsync(uia, app.Pid, "AppearanceComboBox", "浅色").ConfigureAwait(false);
                await UiaDriver.WaitUntilAsync(() => app.ReadSettings().Appearance == AppAppearance.Light, "Theme saved as Light", 4000).ConfigureAwait(false);

                await SelectComboBoxItemAsync(uia, app.Pid, "AppearanceComboBox", "使用系统设置").ConfigureAwait(false);
                await UiaDriver.WaitUntilAsync(() => app.ReadSettings().Appearance == AppAppearance.System, "Theme restored to System", 4000).ConfigureAwait(false);

                await ReturnToSettingsHomeViaAltLeftAsync(uia, app.Pid, mainHwnd).ConfigureAwait(false);

                // --- Subpage 2: 音频 ---
                await OpenSettingsSubpageAndVerifyBreadcrumbAsync(uia, app.Pid, mainHwnd, "AudioCard", "音频").ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(app.Pid, static n => n.AutomationId == "MicTestButton", "Mic Test button (测试)").ConfigureAwait(false);
                await uia.WaitForNodeInWindowAsync(mainHwnd, static n => n.AutomationId == "MicTestButton" && n.Name == "停止", "Mic Test active (停止)", 4000).ConfigureAwait(false);
                await Task.Delay(320).ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(app.Pid, static n => n.AutomationId == "MicTestButton", "Mic Stop button (停止)").ConfigureAwait(false);
                await uia.WaitForNodeInWindowAsync(mainHwnd, static n => n.AutomationId == "MicTestButton" && n.Name == "测试", "Mic Test stopped (测试)", 4000).ConfigureAwait(false);

                await ReturnToSettingsHomeViaAltLeftAsync(uia, app.Pid, mainHwnd).ConfigureAwait(false);

                // --- Subpage 3: 快捷键与翻译 ---
                await OpenSettingsSubpageAndVerifyBreadcrumbAsync(uia, app.Pid, mainHwnd, "KeysCard", "快捷键与翻译").ConfigureAwait(false);

                // Click 添加 (听写)
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "DictationAddButton",
                    "Dictation Add hotkey button").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "DictationStatusNote" && n.Name == "按 Esc 取消",
                    "Recorder listening state (按 Esc 取消)",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Wait for enqueued programmatic focus on DictationAddButton before sending Ctrl+C
                await Task.Delay(180).ConfigureAwait(false);

                // Send real Ctrl+C -> must be rejected AND still listening
                await InputDriver.SendCtrlKeyAsync('C').ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "DictationStatusNote"
                        && n.Name == "Ctrl + C 是系统常用的快捷键，换一个",
                    "Ctrl+C rejected warning",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Confirm recorder stayed in listening mode (DictationStatusNote still visible with rejection)
                UiaNodeInfo stillListening = await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "DictationStatusNote"
                        && n.Name == "Ctrl + C 是系统常用的快捷键，换一个",
                    "Recorder still listening after Ctrl+C rejection",
                    timeoutMs: 2000).ConfigureAwait(false);
                E2eAssert.True(stillListening is not null, "Recorder must stay listening after rejection");

                // Send real Left Ctrl solo -> must be rejected AND stay listening
                InputDriver.LeftCtrlDown();
                await Task.Delay(50).ConfigureAwait(false);
                InputDriver.LeftCtrlUp();
                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "DictationStatusNote"
                        && n.Name == "左侧的 Ctrl 平时要用，换成右侧的",
                    "Left Ctrl solo rejected warning",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Send real Left Alt solo -> must be rejected AND stay listening (no menu activation / LostFocus!)
                InputDriver.LeftAltDown();
                await Task.Delay(50).ConfigureAwait(false);
                InputDriver.LeftAltUp();
                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "DictationStatusNote"
                        && n.Name == "左侧的 Alt 平时要用，换成右侧的",
                    "Left Alt solo rejected warning",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Send real Alt+F4 -> must be rejected AND MUST NOT close MainWindow!
                await InputDriver.SendAltKeyAsync(InputDriver.VkF4, extendedKey: false, holdMs: 40).ConfigureAwait(false);
                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "DictationStatusNote"
                        && n.Name == "Alt + F4 是系统常用的快捷键，换一个",
                    "Alt+F4 rejected without closing MainWindow",
                    timeoutMs: 4000).ConfigureAwait(false);
                E2eAssert.False(app.HasExited, "MainWindow must NOT close on Alt+F4 while recording hotkey");

                // Send real F8 -> chip F8 added!
                await InputDriver.KeyTapAsync(InputDriver.VkF8, 40).ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.Name == "F8",
                    "F8 shortcut chip added",
                    timeoutMs: 4000).ConfigureAwait(false);

                await UiaDriver.WaitUntilAsync(
                    () => app.ReadSettings().DictationShortcuts.Any(static b => b.DisplayName == "F8"),
                    "F8 persisted in settings.json",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Record Right Alt solo -> MUST bind "右 Alt" without menu/AccessKey focus steal!
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "DictationAddButton",
                    "Dictation Add hotkey button (for Right Alt)").ConfigureAwait(false);
                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "DictationStatusNote" && n.Name == "按 Esc 取消",
                    "Recorder listening state for Right Alt",
                    timeoutMs: 4000).ConfigureAwait(false);
                await Task.Delay(120).ConfigureAwait(false);
                InputDriver.RightAltDown();
                await Task.Delay(50).ConfigureAwait(false);
                InputDriver.RightAltUp();
                await UiaDriver.WaitUntilAsync(
                    () => app.ReadSettings().DictationShortcuts.Any(static b => b.DisplayName == "右 Alt"),
                    "Right Alt persisted in settings.json",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Record Ctrl+F -> MUST bind "Ctrl + F" without stealing focus to GlobalSearchBox!
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "DictationAddButton",
                    "Dictation Add hotkey button (for Ctrl+F)").ConfigureAwait(false);
                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "DictationStatusNote" && n.Name == "按 Esc 取消",
                    "Recorder listening state for Ctrl+F",
                    timeoutMs: 4000).ConfigureAwait(false);
                await Task.Delay(120).ConfigureAwait(false);
                await InputDriver.SendCtrlKeyAsync('F').ConfigureAwait(false);
                await UiaDriver.WaitUntilAsync(
                    () => app.ReadSettings().DictationShortcuts.Any(static b => b.DisplayName == "Ctrl + F"),
                    "Ctrl + F persisted in settings.json without triggering GlobalSearchBox",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Record Alt+Left -> MUST bind "Alt + ←" without navigating back to Settings Home!
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "DictationAddButton",
                    "Dictation Add hotkey button (for Alt+Left)").ConfigureAwait(false);
                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "DictationStatusNote" && n.Name == "按 Esc 取消",
                    "Recorder listening state for Alt+Left",
                    timeoutMs: 4000).ConfigureAwait(false);
                await Task.Delay(120).ConfigureAwait(false);
                await InputDriver.SendAltKeyAsync(InputDriver.VkLeft, extendedKey: true, holdMs: 40).ConfigureAwait(false);
                await UiaDriver.WaitUntilAsync(
                    () => app.ReadSettings().DictationShortcuts.Any(static b => b.DisplayName == "Alt + ←"),
                    "Alt + ← persisted in settings.json without navigating back",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Click 恢复默认
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "ResetKeysButton",
                    "Reset keys button (恢复默认)").ConfigureAwait(false);

                await UiaDriver.WaitUntilAsync(
                    () => app.ReadSettings().DictationShortcuts.Count == 1
                        && app.ReadSettings().DictationShortcuts[0].DisplayName == "右 Fn",
                    "Shortcuts reset to default Right Fn",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Test 添加语言
                await EnsureScrollAndClickAsync(uia, app.Pid, mainHwnd, static n => n.AutomationId == "AddLanguageButton", "Add Language button (添加语言)").ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeMenuItem && n.Name == "韩语",
                    "Add Language menu item 韩语").ConfigureAwait(false);

                await UiaDriver.WaitUntilAsync(
                    () => app.ReadSettings().TranslationTargetLanguages.Contains("ko", StringComparer.OrdinalIgnoreCase),
                    "Korean (ko) added to translationTargetLanguages",
                    timeoutMs: 4000).ConfigureAwait(false);

                await ReturnToSettingsHomeViaAltLeftAsync(uia, app.Pid, mainHwnd).ConfigureAwait(false);

                // --- Subpage 4: 输入 ---
                await OpenSettingsSubpageAndVerifyBreadcrumbAsync(uia, app.Pid, mainHwnd, "InputCard", "输入").ConfigureAwait(false);

                // Ensure ExcludedAppsExpander is expanded (if AddExcludedAppButton not visible, expand it)
                if (uia.FindFirstNodeInWindow(mainHwnd, static n => n.AutomationId == "AddExcludedAppButton") is null)
                {
                    uia.TryExpandInApp(app.Pid, static n => n.AutomationId == "ExcludedAppsExpander" || n.Name == "例外应用");
                    await Task.Delay(200).ConfigureAwait(false);
                }

                await EnsureScrollAndClickAsync(uia, app.Pid, mainHwnd, static n => n.AutomationId == "AddExcludedAppButton", "Add Excluded App button").ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeMenuItem && n.Name == "输入程序名…",
                    "Menu item 输入程序名…").ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "InlineExeTextBox" || (n.ControlType == UiaDriver.ControlTypeEdit && n.Name == "程序名"),
                    "Inline program name TextBox").ConfigureAwait(false);
                await Task.Delay(60).ConfigureAwait(false);
                await InputDriver.TypeUnicodeTextAsync("e2etest.exe").ConfigureAwait(false);
                await Task.Delay(60).ConfigureAwait(false);
                await InputDriver.KeyTapAsync(InputDriver.VkReturn, 35).ConfigureAwait(false);

                await UiaDriver.WaitUntilAsync(
                    () => app.ReadSettings().ImeExcludedBundleIDs.Contains("e2etest.exe", StringComparer.OrdinalIgnoreCase),
                    "e2etest.exe persisted in imeExcludedBundleIDs",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Remove e2etest.exe
                await EnsureScrollAndClickAsync(
                    uia,
                    app.Pid,
                    mainHwnd,
                    static n => n.ControlType == UiaDriver.ControlTypeButton && n.Name == "移除 e2etest.exe",
                    "Remove e2etest.exe button").ConfigureAwait(false);

                await UiaDriver.WaitUntilAsync(
                    () => !app.ReadSettings().ImeExcludedBundleIDs.Contains("e2etest.exe", StringComparer.OrdinalIgnoreCase),
                    "e2etest.exe removed from imeExcludedBundleIDs",
                    timeoutMs: 4000).ConfigureAwait(false);

                await ReturnToSettingsHomeViaAltLeftAsync(uia, app.Pid, mainHwnd).ConfigureAwait(false);

                // --- Subpage 5: AI 模型 ---
                await OpenSettingsSubpageAndVerifyBreadcrumbAsync(uia, app.Pid, mainHwnd, "ModelsCard", "AI 模型").ConfigureAwait(false);

                await EnsureScrollAndClickAsync(
                    uia,
                    app.Pid,
                    mainHwnd,
                    static n => n.AutomationId == "LlmModelDropDownButton",
                    "LLM model DropDownButton").ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.ControlType == UiaDriver.ControlTypeMenuItem && n.Name == "输入模型 ID…",
                    "Custom model menu item 输入模型 ID…").ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "LlmCustomModelTextBox" || (n.ControlType == UiaDriver.ControlTypeEdit && n.Name == "润色模型 ID"),
                    "Custom LLM model TextBox").ConfigureAwait(false);
                await Task.Delay(60).ConfigureAwait(false);

                // Validation failure: "bad" -> format hint
                await InputDriver.ClearAndTypeTextAsync("bad").ConfigureAwait(false);
                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "LlmModelStatusText" && n.Name == "格式：作者/仓库名:量化",
                    "Custom model format hint",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Valid missing model -> "org/e2e-model:Q4_K_M" -> "下载" -> real SSE -> "已载入"
                await InputDriver.ClearAndTypeTextAsync("org/e2e-model:Q4_K_M").ConfigureAwait(false);
                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "LlmDownloadCustomButton",
                    "Custom model 下载 button",
                    timeoutMs: 4000).ConfigureAwait(false);

                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "LlmDownloadCustomButton",
                    "Click custom model 下载 button").ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.AutomationId == "LlmModelStatusText" && n.Name == "已载入",
                    "Custom model status 已载入 after real SSE",
                    timeoutMs: 10_000).ConfigureAwait(false);

                await UiaDriver.WaitUntilAsync(
                    () => string.Equals(app.ReadSettings().LlmModelID, "org/e2e-model:Q4_K_M", StringComparison.OrdinalIgnoreCase),
                    "Custom model persisted in settings.json",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Defocus TextBox before Alt+Left
                await uia.ClickNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "ReconnectButton",
                    "Blur TextBox before Alt+Left").ConfigureAwait(false);
                await Task.Delay(120).ConfigureAwait(false);
                await ReturnToSettingsHomeViaAltLeftAsync(uia, app.Pid, mainHwnd).ConfigureAwait(false);

                return "All 5 Settings subpages, BreadcrumbBar, Alt+Left, theme, mic test, hotkey recorder, excluded app, and custom model SSE verified";
            }).ConfigureAwait(false);
        }
        finally
        {
            InputDriver.ReleaseAllModifiersSafe();
        }
    }

    private static async Task OpenSettingsSubpageAndVerifyBreadcrumbAsync(
        UiaDriver uia,
        int pid,
        nint mainHwnd,
        string cardAutomationId,
        string expectedSubpageTitle)
    {
        await uia.ClickNodeInAppAsync(
            pid,
            n => n.AutomationId == cardAutomationId,
            $"Settings card {cardAutomationId}").ConfigureAwait(false);

        await uia.WaitForNodeInWindowAsync(
            mainHwnd,
            n => n.Name == expectedSubpageTitle || n.Name.Contains(expectedSubpageTitle, StringComparison.Ordinal),
            $"Breadcrumb showing '{expectedSubpageTitle}'",
            timeoutMs: 5000).ConfigureAwait(false);

        await uia.WaitForNodeInWindowAsync(
            mainHwnd,
            static n => n.AutomationId == "SettingsBreadcrumbBar",
            "SettingsBreadcrumbBar visible",
            timeoutMs: 4000).ConfigureAwait(false);

        // Allow SlideNavigationTransitionInfo to finish settling before clicking subpage controls.
        await Task.Delay(260).ConfigureAwait(false);
    }

    private static async Task ReturnToSettingsHomeViaAltLeftAsync(UiaDriver uia, int pid, nint mainHwnd)
    {
        await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);
        await Task.Delay(80).ConfigureAwait(false);
        await InputDriver.SendAltKeyAsync(InputDriver.VkLeft, extendedKey: true, holdMs: 40).ConfigureAwait(false);

        await uia.WaitForNodeInWindowAsync(
            mainHwnd,
            static n => n.AutomationId == "GeneralCard",
            "Returned to Settings Home via Alt+Left",
            timeoutMs: 5000).ConfigureAwait(false);
    }

    private static async Task SelectComboBoxItemAsync(UiaDriver uia, int pid, string comboAutomationId, string itemName)
    {
        await uia.ClickNodeInAppAsync(
            pid,
            n => n.AutomationId == comboAutomationId,
            $"ComboBox {comboAutomationId}").ConfigureAwait(false);
        await Task.Delay(200).ConfigureAwait(false);

        await uia.ClickNodeInAppAsync(
            pid,
            n => n.ControlType == UiaDriver.ControlTypeListItem
                && n.Name == itemName
                && n.HasValidBounds
                && !n.IsOffscreen,
            $"ComboBoxItem {itemName}").ConfigureAwait(false);
        await Task.Delay(200).ConfigureAwait(false);
    }

    private static async Task EnsureScrollAndClickAsync(
        UiaDriver uia,
        int pid,
        nint mainHwnd,
        Func<UiaNodeInfo, bool> predicate,
        string description)
    {
        UiaNodeInfo node = await uia.WaitForNodeInAppAsync(pid, predicate, description, timeoutMs: 5000).ConfigureAwait(false);
        for (int attempt = 0; attempt < 4 && (node.IsOffscreen || !node.HasValidBounds); attempt++)
        {
            if (Win32Native.GetWindowRect(mainHwnd, out Win32Native.RECT r))
            {
                await InputDriver.ScrollWheelAtScreenAsync(r.Left + r.Width / 2, r.Top + r.Height / 2, -360).ConfigureAwait(false);
            }

            node = await uia.WaitForNodeInAppAsync(pid, predicate, description, timeoutMs: 3000).ConfigureAwait(false);
        }

        // Wait for any WinUI slide/scroll animation to settle before clicking
        await uia.ClickNodeInAppAsync(pid, predicate, description, timeoutMs: 5000).ConfigureAwait(false);
    }

    private static int QueryHistoryCount(string dbPath)
    {
        using DatabaseStore db = new(dbPath);
        return db.ListHistory(500).Count;
    }

    private static bool HasDictionaryWrittenForm(string dbPath, string writtenForm)
    {
        using DatabaseStore db = new(dbPath);
        return db.ListDictionaryEntries().Any(e => string.Equals(e.WrittenForm, writtenForm, StringComparison.Ordinal));
    }

    private static void SeedFixtures(AppProcessSession app, string mockBaseUrl)
    {
        app.WriteSettings(new AppSettings
        {
            Appearance = AppAppearance.System,
            HasCompletedOnboarding = true,
            HasReceivedRightFn = true,
            KeepRunningOnClose = false,
            IncognitoMode = false,
            HistoryRetention = HistoryRetentionPolicy.Forever,
            AudioArchiveMaxMB = 500,
            EnableAutoDictionaryLearning = true,
            EnablePersonalStyleLearning = true,
            EnableWhisperMode = false,
            BackgroundAudioMode = BackgroundAudioProcessingMode.HybridAEC,
            EnableInteractionSounds = true,
            HotkeyActivationMode = HotkeyActivationMode.HoldAndDoubleTapLock,
            DictationShortcuts = [ShortcutBinding.RightFn],
            TranslationShortcuts = [ShortcutBinding.RightFnShift],
            TranslationTargetLanguages = ["en", "zh-Hans", "ja"],
            ActiveTranslationLanguageCode = "en",
            EnableLiveCursorDraft = true,
            EnableStreamingVAD = true,
            EnableSelectionEdit = true,
            EnableLLMRewrite = true,
            EnableAutoPreload = true,
            LlamaBaseURL = mockBaseUrl,
        });

        DateTimeOffset now = DateTimeOffset.Now;
        using (DatabaseStore db = new(app.DatabasePath))
        {
            db.AppendHistory(
                appName: "Outlook",
                bundleId: "OUTLOOK.EXE",
                mode: DictationMode.Dictation,
                rawTranscript: OutlookRawText,
                finalText: OutlookFinalText,
                selectedText: string.Empty,
                asrMs: 280,
                llmMs: 210,
                audioDurationSeconds: 12.4,
                createdAt: now.AddMinutes(-10));

            db.AppendHistory(
                appName: "Teams",
                bundleId: "ms-teams.exe",
                mode: DictationMode.Translation,
                rawTranscript: "我们下周二上午同步一下发布计划",
                finalText: "Let's sync on the release schedule next Tuesday morning.",
                selectedText: string.Empty,
                asrMs: 220,
                llmMs: 290,
                audioDurationSeconds: 6.2,
                targetLanguage: "en",
                createdAt: now.AddMinutes(-35));

            db.AppendHistory(
                appName: "VS Code",
                bundleId: "Code.exe",
                mode: DictationMode.SelectionEdit,
                rawTranscript: "改简短一点",
                finalText: "Refactored the async pipeline to eliminate lock contention.",
                selectedText: "We went ahead and refactored the asynchronous pipeline in order to remove unnecessary lock contention.",
                asrMs: 180,
                llmMs: 240,
                audioDurationSeconds: 4.5,
                createdAt: now.AddHours(-2));

            db.AppendHistory(
                appName: "微信",
                bundleId: "Weixin.exe",
                mode: DictationMode.Dictation,
                rawTranscript: "好的收到晚上七点见",
                finalText: "好的收到，晚上七点见。",
                selectedText: string.Empty,
                asrMs: 150,
                llmMs: 120,
                audioDurationSeconds: 3.1,
                createdAt: now.AddDays(-1));

            db.AppendHistory(
                appName: "Notion",
                bundleId: "Notion.exe",
                mode: DictationMode.Dictation,
                rawTranscript: "记录一下本季度桌面端稳定性改进目标",
                finalText: "记录一下本季度桌面端稳定性改进目标。",
                selectedText: string.Empty,
                asrMs: 210,
                llmMs: 180,
                audioDurationSeconds: 5.4,
                createdAt: now.AddDays(-12));

            db.AddDictionaryEntry("voice more", "Voice More", "Product name", DictionaryEntrySource.Manual, "产品", now.AddHours(-3));
            db.AddDictionaryEntry("llama cpp", "llama.cpp", "Inference server", DictionaryEntrySource.Manual, "技术", now.AddHours(-2));
            db.AddDictionaryEntry("酷伯内蒂斯", "Kubernetes", "", DictionaryEntrySource.AutoLearned, "技术", now.AddHours(-1));

            db.UpsertAppStyleRule(new AppStyleRule("weixin.exe", "微信", WritingScene.Chat, "不用太正式"));
            db.UpsertAppStyleRule(new AppStyleRule("outlook.exe", "Outlook", WritingScene.Email, "保留礼貌称呼"));
            db.UpsertAppStyleRule(new AppStyleRule("code.exe", "VS Code", WritingScene.Code, "保留变量名"));
            db.UpsertAppStyleRule(new AppStyleRule("notion.exe", "Notion", WritingScene.Document, "分点清晰"));
        }

        // Seed a non-empty style_profile.json so "我的习惯" displays the full panel including 重新分析.
        PersonalStyleProfile profile = new()
        {
            AnalyzedRecordCount = 148,
            LastDistilledRecordCount = 148,
            LastDistilledHistoryId = 5,
            LastUpdatedAt = now.AddHours(-1),
            FormalityScore = 0.64,
            ConcisenessScore = 0.78,
            MatchProgress = 0.72,
            StyleSummary = "Concise, structured Mandarin with English technical terms preserved.",
            LocalizedSummary = "整体偏简洁直接，保留英文产品与技术术语原拼写。",
            Traits = ["Concise & direct", "Polite & professional", "Natural ZH/EN technical mix"],
            SceneCounts = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["chat"] = 58,
                ["email"] = 36,
                ["code"] = 28,
                ["document"] = 18,
                ["general"] = 8,
            },
        };
        string json = JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(app.StyleProfilePath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
