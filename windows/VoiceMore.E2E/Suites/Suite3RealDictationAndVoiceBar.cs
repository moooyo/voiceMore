using System.Diagnostics;
using VoiceMore.Core.Models;
using VoiceMore.Core.Storage;
using VoiceMore.E2E.Infrastructure;
using VoiceMore.Platform.Interop;
using VoiceMore.Platform.SystemServices;

namespace VoiceMore.E2E.Suites;

/// <summary>
/// Suite 3 — Real foreground Dictation, Translation, Selection-Edit, Direct2D VoiceBar Zero-Focus-Steal,
/// Next-Sentence FIFO Queueing, Mid-Speech Window Switch, Real Notepad Smoke, TrayPanel 2-Way Sync,
/// and Close-to-Tray vs Clean Exit.
/// </summary>
public static class Suite3RealDictationAndVoiceBar
{
    private const string SuiteName = "Suite3.DictationAndVoiceBar";
    private const string VoiceBarClassName = "VoiceMore_Direct2D_VoiceBar_Window";
    private const string ClipboardSentinel = "USER_ORIGINAL_CLIPBOARD_SENTINEL";

    public static async Task RunAsync(E2eReporter reporter, UiaDriver uia, string appExePath)
    {
        using MockLlamaCppServer mockServer = new(seedDefaultLoadedModels: true);
        using AppProcessSession app = new(appExePath, "Suite3");
        using Win32TargetEditorWindow editorA = new("VoiceMore E2E Editor A", x: 80, y: 80, width: 520, height: 300);
        using Win32TargetEditorWindow editorB = new("VoiceMore E2E Editor B", x: 640, y: 80, width: 520, height: 300);

        try
        {
            SeedSettings(app, mockServer.BaseUrl);
            app.Start(useSyntheticAudio: true);

            nint mainHwnd = 0;

            bool ready = await reporter.RunCaseAsync(SuiteName, "D0 Launch VoiceMore.App with Right Alt / Right Alt+Shift and confirm online ready", async () =>
            {
                await uia.WaitForNodeInAppAsync(
                    app.Pid,
                    static n => n.AutomationId == "NavItemOverview" || n.Name == "概览",
                    "MainWindow Overview",
                    timeoutMs: 15_000).ConfigureAwait(false);

                mainHwnd = await UiaDriver.WaitForConditionAsync(
                    () => UiaDriver.FindTopLevelWindowsByPid(app.Pid, visibleOnly: true)
                        .FirstOrDefault(static h => Win32Native.GetWindowRect(h, out Win32Native.RECT r) && r.Width >= 600),
                    static h => h != 0,
                    "MainWindow HWND",
                    timeoutMs: 6000).ConfigureAwait(false);

                await uia.WaitForNodeInWindowAsync(
                    mainHwnd,
                    static n => n.Name.Contains("就绪", StringComparison.Ordinal),
                    "MainWindow online ready status",
                    timeoutMs: 8000).ConfigureAwait(false);

                return $"MainWindow=0x{mainHwnd:X}, EditorA=0x{editorA.TopHwnd:X}, EditorB=0x{editorB.TopHwnd:X}";
            }).ConfigureAwait(false);

            if (!ready) return;

            // D1 — Real Hold-to-Talk Dictation + Clipboard 500ms Restore + VoiceBar Zero Focus Steal
            await reporter.RunCaseAsync(SuiteName, "D1 Hold-to-Talk Dictation + VoiceBar Zero Focus Steal + 500ms Clipboard Restore + SQLite", async () =>
            {
                mockServer.ClearCapturedRequests();
                mockServer.DefaultAsrText = "嗯测试实时听写和剪贴板恢复";
                mockServer.DefaultDictationPolishText = "测试实时听写和剪贴板恢复。";

                int historyBefore = QueryHistoryCount(app.DatabasePath);
                ClipboardGuard.SetText(ClipboardSentinel);
                editorA.Clear();
                await editorA.FocusAndVerifyForegroundAsync().ConfigureAwait(false);

                InputDriver.RightAltDown();
                try
                {
                    nint vbHwnd = await WaitForVoiceBarVisibleAsync(app.Pid, timeoutMs: 3000).ConfigureAwait(false);
                    E2eAssert.True(Win32Native.IsWindowVisible(vbHwnd), "VoiceBarWindow must be visible during recording");
                    E2eAssert.Equal(editorA.TopHwnd, Win32Native.GetForegroundWindow(), "VoiceBar MUST NOT steal foreground focus");

                    await Task.Delay(450).ConfigureAwait(false);
                    E2eAssert.Equal(editorA.TopHwnd, Win32Native.GetForegroundWindow(), "Target editor still foreground after 450ms hold");
                }
                finally
                {
                    InputDriver.RightAltUp();
                }

                string landed = await editorA.WaitForTextAsync(
                    static t => t.Contains("测试实时听写和剪贴板恢复。", StringComparison.Ordinal),
                    timeoutMs: 8000).ConfigureAwait(false);
                E2eAssert.Contains(landed, "测试实时听写和剪贴板恢复。", "Target Win32 Edit text after dictation");

                // Verify real multipart WAV & LLM protocol invariants
                IReadOnlyList<CapturedAsrRequest> asrReqs = mockServer.GetAsrRequests();
                E2eAssert.True(asrReqs.Count > 0, "Mock llama.cpp must receive /v1/audio/transcriptions");
                CapturedAsrRequest lastAsr = asrReqs[^1];
                E2eAssert.True(lastAsr.IsValidWavHeader, $"ASR upload must be valid 44-byte RIFF/WAVE 16kHz PCM16 (len={lastAsr.WavByteLength}, sr={lastAsr.SampleRate}, ch={lastAsr.Channels}, bits={lastAsr.BitsPerSample})");
                E2eAssert.True(lastAsr.PeakAbsPcm > 100, $"ASR PCM16 payload must be non-silent (peak={lastAsr.PeakAbsPcm})");

                IReadOnlyList<CapturedLlmRequest> llmReqs = mockServer.GetLlmRequests();
                E2eAssert.True(llmReqs.Count > 0, "Mock llama.cpp must receive /v1/chat/completions");
                CapturedLlmRequest lastLlm = llmReqs[^1];
                E2eAssert.Equal(0.0, lastLlm.Temperature, "LLM temperature");
                E2eAssert.Equal(false, lastLlm.EnableThinking, "LLM enable_thinking");
                E2eAssert.True(lastLlm.SystemPrompt.Length > 40, "LLM static system prefix must be present");

                // Wait 750ms -> assert Windows clipboard restored to sentinel!
                await Task.Delay(750).ConfigureAwait(false);
                string? restoredClipboard = await ClipboardGuard.WaitForTextAsync(
                    static t => string.Equals(t, ClipboardSentinel, StringComparison.Ordinal),
                    timeoutMs: 1500).ConfigureAwait(false);
                E2eAssert.Equal(ClipboardSentinel, restoredClipboard, "Clipboard restored after 500ms");

                // Assert SQLite dictation_history gained the new record
                await UiaDriver.WaitUntilAsync(
                    () => QueryHistoryCount(app.DatabasePath) > historyBefore,
                    "SQLite dictation_history gained new record",
                    timeoutMs: 4000).ConfigureAwait(false);

                return $"Text pasted, WAV valid ({lastAsr.WavByteLength} B, peak={lastAsr.PeakAbsPcm}), clipboard restored, SQLite rows={QueryHistoryCount(app.DatabasePath)}";
            }).ConfigureAwait(false);

            // D2 — Real Double-Tap Lock + Real Esc Cancel
            await reporter.RunCaseAsync(SuiteName, "D2 Double-Tap Lock + Real Esc Cancel (no text inserted)", async () =>
            {
                mockServer.ClearCapturedRequests();
                editorA.Clear();
                await editorA.FocusAndVerifyForegroundAsync().ConfigureAwait(false);

                // Double-tap Right Alt (tap 80ms, pause 100ms, tap 80ms)
                InputDriver.RightAltDown();
                await Task.Delay(80).ConfigureAwait(false);
                InputDriver.RightAltUp();
                await Task.Delay(100).ConfigureAwait(false);
                InputDriver.RightAltDown();
                await Task.Delay(80).ConfigureAwait(false);
                InputDriver.RightAltUp();

                nint vbHwnd = await WaitForVoiceBarVisibleAsync(app.Pid, timeoutMs: 3000).ConfigureAwait(false);
                E2eAssert.True(Win32Native.IsWindowVisible(vbHwnd), "VoiceBar visible in locked recording state");
                E2eAssert.Equal(editorA.TopHwnd, Win32Native.GetForegroundWindow(), "Target editor stays foreground when locked");

                await Task.Delay(250).ConfigureAwait(false);
                E2eAssert.True(Win32Native.IsWindowVisible(vbHwnd), "VoiceBar remains visible in locked state after releasing second tap");

                // Real Esc cancels locked recording
                await InputDriver.KeyTapAsync(InputDriver.VkEscape, 40).ConfigureAwait(false);

                await UiaDriver.WaitUntilAsync(
                    () => !Win32Native.IsWindowVisible(vbHwnd),
                    "VoiceBar hides after Esc cancel",
                    timeoutMs: 3000).ConfigureAwait(false);

                await Task.Delay(350).ConfigureAwait(false);
                E2eAssert.Equal(string.Empty, editorA.GetText(), "Target editor must remain empty after Esc cancel");
                E2eAssert.Equal(0, mockServer.GetLlmRequests().Count, "No LLM commit request after Esc cancel");

                return "Double-tap locked VoiceBar cleanly and Esc cancelled without text insertion";
            }).ConfigureAwait(false);

            // D3 — Real Translation Mode + Standalone Shift Language Cycling (en -> zh-Hans)
            await reporter.RunCaseAsync(SuiteName, "D3 Translation Mode + Standalone Shift Language Cycling (en -> zh-Hans)", async () =>
            {
                mockServer.ClearCapturedRequests();
                mockServer.DefaultAsrText = "Hello world from Voice More";
                mockServer.DefaultTranslationText = "来自 Voice More 的你好世界。";

                editorA.Clear();
                await editorA.FocusAndVerifyForegroundAsync().ConfigureAwait(false);
                E2eAssert.Equal("en", app.ReadSettings().ActiveTranslationLanguageCode, "Initial translation language must be en");

                // Press Right Alt down -> within 150ms press Left Shift down -> quick release combo -> enters Locked Translation!
                InputDriver.RightAltDown();
                await Task.Delay(70).ConfigureAwait(false);
                InputDriver.LeftShiftDown();
                await Task.Delay(70).ConfigureAwait(false);
                InputDriver.LeftShiftUp();
                await Task.Delay(35).ConfigureAwait(false);
                InputDriver.RightAltUp();

                nint vbHwnd = await WaitForVoiceBarVisibleAsync(app.Pid, timeoutMs: 3000).ConfigureAwait(false);
                await Task.Delay(200).ConfigureAwait(false);

                // Initial combo Shift MUST NOT cycle language!
                E2eAssert.Equal("en", app.ReadSettings().ActiveTranslationLanguageCode, "Initial combo Shift must NOT cycle language");

                // Press & release standalone Left Shift -> MUST cycle en -> zh-Hans!
                InputDriver.LeftShiftDown();
                await Task.Delay(60).ConfigureAwait(false);
                InputDriver.LeftShiftUp();

                await UiaDriver.WaitUntilAsync(
                    () => string.Equals(app.ReadSettings().ActiveTranslationLanguageCode, "zh-Hans", StringComparison.OrdinalIgnoreCase),
                    "Standalone Shift cycled translation language en -> zh-Hans",
                    timeoutMs: 3000).ConfigureAwait(false);

                // Record for 300ms then tap Right Alt to commit locked translation
                await Task.Delay(320).ConfigureAwait(false);
                InputDriver.RightAltDown();
                await Task.Delay(60).ConfigureAwait(false);
                InputDriver.RightAltUp();

                string landed = await editorA.WaitForTextAsync(
                    static t => t.Contains("来自 Voice More 的你好世界。", StringComparison.Ordinal),
                    timeoutMs: 8000).ConfigureAwait(false);
                E2eAssert.Contains(landed, "来自 Voice More 的你好世界。", "Translated text landed in target editor");

                CapturedLlmRequest transReq = await UiaDriver.WaitForConditionAsync(
                    () => mockServer.GetLlmRequests().LastOrDefault(),
                    static r => r is not null,
                    "Translation LLM request",
                    timeoutMs: 3000).ConfigureAwait(false);
                E2eAssert.Contains(transReq.SystemPrompt, "Target language: Simplified Chinese", "Translation system prompt target language");

                await UiaDriver.WaitUntilAsync(() => !Win32Native.IsWindowVisible(vbHwnd), "VoiceBar dismissed after translation", 4000).ConfigureAwait(false);
                return "Initial Shift suppressed, standalone Shift cycled en -> zh-Hans, prompt verified, text landed";
            }).ConfigureAwait(false);

            // D4 — Real Selection-Edit Card: Enter Replace, Esc Discard, AND Real Mouse Click on VoiceBar "复制" Without Stealing Focus
            await reporter.RunCaseAsync(SuiteName, "D4 Selection-Edit Card: UIA selection, Enter Replace, Esc Discard, Mouse Click 复制 Zero-Focus-Steal", async () =>
            {
                const string originalSelected = "Original selected sentence to rewrite.";
                const string rewrittenText = "Concise rewritten sentence.";

                // --- Part A: Enter Replace ---
                mockServer.ClearCapturedRequests();
                mockServer.DefaultAsrText = "改简短一点";
                mockServer.DefaultSelectionRewriteText = rewrittenText;

                editorA.SetText(originalSelected);
                await editorA.FocusAndVerifyForegroundAsync().ConfigureAwait(false);
                editorA.SelectAll();
                await Task.Delay(80).ConfigureAwait(false);

                nint vbHwnd = await HoldRightAltAndReleaseAsync(app.Pid, editorA.TopHwnd, holdMs: 450).ConfigureAwait(false);

                // Wait for LLM selection-edit request containing <selected_text>
                CapturedLlmRequest selReq = await UiaDriver.WaitForConditionAsync(
                    () => mockServer.GetLlmRequests().LastOrDefault(static r => r.UserPrompt.Contains("<selected_text>", StringComparison.Ordinal)),
                    static r => r is not null,
                    "Selection-Edit LLM request with <selected_text>",
                    timeoutMs: 6000).ConfigureAwait(false);
                E2eAssert.Contains(selReq.UserPrompt, originalSelected, "Real UIA <selected_text> capture");

                // Wait for Selection-Edit preview card (card height > 100 DIP, unlike 36 DIP capsule!)
                await WaitForSelectionEditCardVisibleAsync(vbHwnd, timeoutMs: 4000).ConfigureAwait(false);
                E2eAssert.Equal(editorA.TopHwnd, Win32Native.GetForegroundWindow(), "Editor stays foreground when Selection-Edit card appears");

                // Send real Enter -> replaces selected text & dismisses VoiceBar
                await InputDriver.KeyTapAsync(InputDriver.VkReturn, 40).ConfigureAwait(false);

                string afterEnter = await editorA.WaitForTextAsync(
                    static t => t.Contains(rewrittenText, StringComparison.Ordinal),
                    timeoutMs: 6000).ConfigureAwait(false);
                E2eAssert.Equal(rewrittenText, afterEnter, "Target editor text replaced on Enter");

                await UiaDriver.WaitUntilAsync(() => !Win32Native.IsWindowVisible(vbHwnd), "VoiceBar dismissed after Enter replace", 4000).ConfigureAwait(false);

                // --- Part B: Esc Discard ---
                editorA.SetText(originalSelected);
                await editorA.FocusAndVerifyForegroundAsync().ConfigureAwait(false);
                editorA.SelectAll();
                await Task.Delay(80).ConfigureAwait(false);

                vbHwnd = await HoldRightAltAndReleaseAsync(app.Pid, editorA.TopHwnd, holdMs: 450).ConfigureAwait(false);
                await WaitForSelectionEditCardVisibleAsync(vbHwnd, timeoutMs: 6000).ConfigureAwait(false);

                await InputDriver.KeyTapAsync(InputDriver.VkEscape, 40).ConfigureAwait(false);
                await UiaDriver.WaitUntilAsync(() => !Win32Native.IsWindowVisible(vbHwnd), "VoiceBar dismissed after Esc discard", 3000).ConfigureAwait(false);
                await Task.Delay(150).ConfigureAwait(false);
                E2eAssert.Equal(originalSelected, editorA.GetText(), "Target editor text UNCHANGED after Esc discard");

                // --- Part C: Real Mouse Click on VoiceBar "复制" Without Stealing Focus ---
                const string copyResultText = "Rewritten text copied without focus steal.";
                mockServer.DefaultSelectionRewriteText = copyResultText;
                ClipboardGuard.SetText("E2E_BEFORE_VOICEBAR_COPY");

                editorA.SetText(originalSelected);
                await editorA.FocusAndVerifyForegroundAsync().ConfigureAwait(false);
                editorA.SelectAll();
                await Task.Delay(80).ConfigureAwait(false);

                vbHwnd = await HoldRightAltAndReleaseAsync(app.Pid, editorA.TopHwnd, holdMs: 450).ConfigureAwait(false);
                await WaitForSelectionEditCardVisibleAsync(vbHwnd, timeoutMs: 6000).ConfigureAwait(false);

                // Calculate exact screen coordinates of "复制" button on VoiceBarWindow:
                // VoiceBarRenderer.RenderSelectionEditCard:
                //   ShadowPadXDip = 20, ShadowPadBottomDip = 24, CardPadRightDip = 12, CardPadBottomDip = 12, ButtonHeightDip = 28
                //   [替换 Enter] sits at [totalW - 32 - ~92, totalW - 32], gap 4 DIP, [复制] (~50 DIP wide) centered at X = totalW - 152 DIP, Y = totalH - 50 DIP.
                E2eAssert.True(Win32Native.GetWindowRect(vbHwnd, out Win32Native.RECT vbRect), "GetWindowRect(VoiceBar)");
                double scale = UiaDriver.GetDpiScale(vbHwnd);
                double totalWDip = vbRect.Width / scale;
                double totalHDip = vbRect.Height / scale;
                int copyClickX = vbRect.Left + (int)Math.Round((totalWDip - 152.0) * scale);
                int copyClickY = vbRect.Top + (int)Math.Round((totalHDip - 50.0) * scale);

                // Perform REAL mouse click and continuously verify GetForegroundWindow() NEVER leaves editorA!
                await InputDriver.MoveMouseScreenAsync(copyClickX, copyClickY).ConfigureAwait(false);
                E2eAssert.Equal(editorA.TopHwnd, Win32Native.GetForegroundWindow(), "Hovering VoiceBar must not steal focus");

                await InputDriver.ClickScreenAsync(copyClickX, copyClickY, holdMs: 45).ConfigureAwait(false);
                E2eAssert.Equal(editorA.TopHwnd, Win32Native.GetForegroundWindow(), "Clicking VoiceBar 复制 MUST NOT steal foreground focus");

                string? copied = await ClipboardGuard.WaitForTextAsync(
                    static t => string.Equals(t, copyResultText, StringComparison.Ordinal),
                    timeoutMs: 4000).ConfigureAwait(false);
                E2eAssert.Equal(copyResultText, copied, "Windows clipboard after real mouse click on VoiceBar 复制");
                E2eAssert.Equal(editorA.TopHwnd, Win32Native.GetForegroundWindow(), "Editor still foreground after VoiceBar 复制 completed");

                return $"UIA selection captured; Enter replaced; Esc discarded; real mouse click ({copyClickX},{copyClickY}) copied with 0 focus steal";
            }).ConfigureAwait(false);

            // D5 — Real Next-Sentence Queueing (Strict FIFO Ordering)
            await reporter.RunCaseAsync(SuiteName, "D5 Next-Sentence Queueing: S1 (900ms) + S2 (50ms) commit in strict FIFO order", async () =>
            {
                // Wait for prior Copied toast to settle
                await Task.Delay(300).ConfigureAwait(false);

                mockServer.ClearCapturedRequests();
                mockServer.DefaultAsrText = "队列测试句子";
                mockServer.EnqueueScriptedLlmReply("第一句结果。", delayMs: 900);
                mockServer.EnqueueScriptedLlmReply("第二句结果。", delayMs: 50);

                editorA.Clear();
                await editorA.FocusAndVerifyForegroundAsync().ConfigureAwait(false);

                // Sentence 1: hold 400ms & release
                InputDriver.RightAltDown();
                await Task.Delay(400).ConfigureAwait(false);
                InputDriver.RightAltUp();

                // Wait 150ms (Sentence 1 is STILL polishing inside 900ms LLM delay!)
                await Task.Delay(150).ConfigureAwait(false);

                // Sentence 2: hold 400ms & release (its LLM completes in 50ms, BEFORE Sentence 1!)
                InputDriver.RightAltDown();
                await Task.Delay(400).ConfigureAwait(false);
                InputDriver.RightAltUp();

                // Wait for BOTH sentences to land in editorA
                string combined = await editorA.WaitForTextAsync(
                    static t => t.Contains("第一句结果。", StringComparison.Ordinal)
                        && t.Contains("第二句结果。", StringComparison.Ordinal),
                    timeoutMs: 10_000).ConfigureAwait(false);

                int idx1 = combined.IndexOf("第一句结果。", StringComparison.Ordinal);
                int idx2 = combined.IndexOf("第二句结果。", StringComparison.Ordinal);
                E2eAssert.True(idx1 >= 0 && idx2 >= 0, $"Both sentences must land in target editor (got '{combined}')");
                E2eAssert.True(idx1 < idx2, $"Strict FIFO order violated: S1 at {idx1}, S2 at {idx2} in '{combined}'");

                return $"Strict FIFO verified: '{combined}'";
            }).ConfigureAwait(false);

            // D6 — Real Mid-Speech Window Switch -> Clipboard Fallback
            await reporter.RunCaseAsync(SuiteName, "D6 Mid-Speech Window Switch (Editor A -> Editor B) falls back to clipboard", async () =>
            {
                const string fallbackText = "窗口切换回退剪贴板文本。";
                mockServer.ClearCapturedRequests();
                mockServer.DefaultAsrText = "窗口切换测试";
                mockServer.DefaultDictationPolishText = fallbackText;
                ClipboardGuard.SetText("E2E_BEFORE_WINDOW_SWITCH");

                editorA.Clear();
                editorB.Clear();
                await editorA.FocusAndVerifyForegroundAsync().ConfigureAwait(false);

                InputDriver.RightAltDown();
                try
                {
                    await WaitForVoiceBarVisibleAsync(app.Pid, timeoutMs: 3000).ConfigureAwait(false);
                    await Task.Delay(250).ConfigureAwait(false);

                    // Switch foreground to Editor B mid-speech!
                    await editorB.FocusAndVerifyForegroundAsync().ConfigureAwait(false);
                    await Task.Delay(250).ConfigureAwait(false);
                }
                finally
                {
                    InputDriver.RightAltUp();
                }

                string? clip = await ClipboardGuard.WaitForTextAsync(
                    static t => string.Equals(t, fallbackText, StringComparison.Ordinal),
                    timeoutMs: 8000).ConfigureAwait(false);
                E2eAssert.Equal(fallbackText, clip, "Clipboard contains final text after mid-speech window switch");

                await Task.Delay(250).ConfigureAwait(false);
                E2eAssert.Equal(string.Empty, editorB.GetText(), "Editor B must receive NO pasted text");

                return "Editor B stayed empty and clipboard received fallback text";
            }).ConfigureAwait(false);

            // D7 — Real notepad.exe End-to-End Smoke
            await reporter.RunCaseAsync(SuiteName, "D7 Real notepad.exe end-to-end dictation smoke & clean teardown", async () =>
            {
                const string notepadExpected = "记事本端到端实测通过。";
                mockServer.ClearCapturedRequests();
                mockServer.DefaultAsrText = "记事本端到端实测通过";
                mockServer.DefaultDictationPolishText = notepadExpected;

                HashSet<int> preExistingNotepadPids = Process.GetProcessesByName("Notepad")
                    .Select(static p => { int id = p.Id; p.Dispose(); return id; })
                    .ToHashSet();

                string tempTxtName = $"VoiceMore_E2E_Notepad_{Guid.NewGuid():N}.txt";
                string tempTxtPath = Path.Combine(app.DataDirectory, tempTxtName);
                File.WriteAllText(tempTxtPath, string.Empty);

                Process? launchedNotepad = null;
                nint notepadHwnd = 0;
                try
                {
                    launchedNotepad = Process.Start(new ProcessStartInfo("notepad.exe", $"\"{tempTxtPath}\"")
                    {
                        UseShellExecute = false,
                    });

                    // Wait for Notepad top-level window matching our unique temp filename (handles Win11 Store Notepad re-parenting!)
                    notepadHwnd = await UiaDriver.WaitForConditionAsync(
                        () => UiaDriver.FindTopLevelWindow(
                            (h, title, cls) =>
                                string.Equals(cls, "Notepad", StringComparison.OrdinalIgnoreCase)
                                && title.Contains(Path.GetFileNameWithoutExtension(tempTxtName), StringComparison.OrdinalIgnoreCase),
                            visibleOnly: true),
                        static h => h != 0,
                        "Real Notepad window for temp txt file",
                        timeoutMs: 10_000).ConfigureAwait(false);

                    await UiaDriver.EnsureForegroundAsync(notepadHwnd).ConfigureAwait(false);
                    await Task.Delay(250).ConfigureAwait(false);

                    // Click inside Notepad's edit/document surface so caret is active
                    UiaNodeInfo? editNode = uia.FindFirstNodeInWindow(
                        notepadHwnd,
                        static n => (n.ControlType is UiaDriver.ControlTypeDocument or UiaDriver.ControlTypeEdit) && n.HasValidBounds);
                    if (editNode is not null)
                    {
                        await InputDriver.ClickScreenAsync(editNode.Bounds.Left + 60, editNode.Bounds.Top + 60).ConfigureAwait(false);
                    }
                    else if (Win32Native.GetWindowRect(notepadHwnd, out Win32Native.RECT nr))
                    {
                        await InputDriver.ClickScreenAsync(nr.Left + nr.Width / 2, nr.Top + nr.Height / 2).ConfigureAwait(false);
                    }

                    await Task.Delay(120).ConfigureAwait(false);

                    // Hold & release Right Alt
                    InputDriver.RightAltDown();
                    try
                    {
                        await WaitForVoiceBarVisibleAsync(app.Pid, timeoutMs: 3000).ConfigureAwait(false);
                        await Task.Delay(450).ConfigureAwait(false);
                    }
                    finally
                    {
                        InputDriver.RightAltUp();
                    }

                    // Verify text landed in real Notepad via UIA TextPattern/ValuePattern!
                    string? notepadText = await UiaDriver.WaitForConditionAsync(
                        () => uia.ReadWindowTextViaUia(notepadHwnd),
                        static t => t is not null && t.Contains(notepadExpected, StringComparison.Ordinal),
                        "Polished text inside real Notepad",
                        timeoutMs: 8000).ConfigureAwait(false);

                    E2eAssert.Contains(notepadText!, notepadExpected, "Real Notepad text");
                    return $"Verified '{notepadExpected}' inside real Notepad (HWND=0x{notepadHwnd:X})";
                }
                finally
                {
                    // Cleanly close our Notepad tab / kill ONLY newly spawned Notepad PID(s) without saving
                    try
                    {
                        if (notepadHwnd != 0 && Win32Native.IsWindow(notepadHwnd))
                        {
                            _ = Win32Native.GetWindowThreadProcessId(notepadHwnd, out uint npPid);
                            if (npPid != 0 && !preExistingNotepadPids.Contains((int)npPid))
                            {
                                using Process p = Process.GetProcessById((int)npPid);
                                p.Kill(entireProcessTree: true);
                                p.WaitForExit(3000);
                            }
                            else
                            {
                                // Pre-existing user Notepad absorbed the tab: close only our tab without saving!
                                await UiaDriver.EnsureForegroundAsync(notepadHwnd, 1500).ConfigureAwait(false);
                                await InputDriver.SendCtrlKeyAsync('W').ConfigureAwait(false);
                                await Task.Delay(300).ConfigureAwait(false);
                                UiaNodeInfo? dontSave = uia.FindFirstNodeInWindow(
                                    notepadHwnd,
                                    static n => n.ControlType == UiaDriver.ControlTypeButton
                                        && (n.Name.Contains("不保存", StringComparison.Ordinal)
                                            || n.Name.Contains("Don't save", StringComparison.OrdinalIgnoreCase)));
                                if (dontSave is not null && dontSave.HasValidBounds)
                                {
                                    await InputDriver.ClickScreenAsync(dontSave.CenterX, dontSave.CenterY).ConfigureAwait(false);
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Ignore cleanup race.
                    }

                    if (launchedNotepad is not null)
                    {
                        try
                        {
                            if (!launchedNotepad.HasExited && !preExistingNotepadPids.Contains(launchedNotepad.Id))
                            {
                                launchedNotepad.Kill(entireProcessTree: true);
                            }
                        }
                        catch { }
                        launchedNotepad.Dispose();
                    }

                    try { if (File.Exists(tempTxtPath)) File.Delete(tempTxtPath); } catch { }
                }
            }).ConfigureAwait(false);

            // D8 — Real TrayPanel 2-Way Sync & Close-to-Tray vs Clean Exit
            await reporter.RunCaseAsync(SuiteName, "D8 TrayPanel 2-way sync (轻声模式) + click-outside dismiss + Close-to-Tray vs Clean Exit", async () =>
            {
                bool initialWhisper = app.ReadSettings().EnableWhisperMode;

                // Open TrayPanelWindow (try real taskbar tray icon click first; fallback to registered automation message if icon is in overflow)
                nint trayPanelHwnd = await OpenTrayPanelAsync(uia, app.Pid).ConfigureAwait(false);
                E2eAssert.True(trayPanelHwnd != 0 && Win32Native.IsWindowVisible(trayPanelHwnd), "TrayPanelWindow must be visible");

                // Real click "轻声模式" tile inside TrayPanelWindow
                UiaNodeInfo whisperTile = await uia.WaitForNodeInWindowAsync(
                    trayPanelHwnd,
                    static n => n.AutomationId == "TileWhisperButton" || n.Name == "轻声模式",
                    "TrayPanel 轻声模式 tile",
                    timeoutMs: 4000).ConfigureAwait(false);
                await InputDriver.ClickScreenAsync(whisperTile.CenterX, whisperTile.CenterY).ConfigureAwait(false);

                // Assert settings.json EnableWhisperMode flipped
                await UiaDriver.WaitUntilAsync(
                    () => app.ReadSettings().EnableWhisperMode == !initialWhisper,
                    "settings.json EnableWhisperMode flipped via TrayPanel click",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Dismiss TrayPanelWindow by clicking outside on Editor A
                await editorA.FocusAndVerifyForegroundAsync().ConfigureAwait(false);
                await UiaDriver.WaitUntilAsync(
                    () => !Win32Native.IsWindowVisible(trayPanelHwnd),
                    "TrayPanelWindow dismissed on click outside",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Close MainWindow with keepRunningOnClose = true -> MUST stay running in background!
                E2eAssert.True(app.ReadSettings().KeepRunningOnClose, "KeepRunningOnClose should be true initially");
                await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);
                Win32Native.PostMessageW(mainHwnd, Win32Native.WM_CLOSE, 0, 0);

                await UiaDriver.WaitUntilAsync(
                    () => !Win32Native.IsWindowVisible(mainHwnd),
                    "MainWindow hidden on close-to-tray",
                    timeoutMs: 4000).ConfigureAwait(false);
                await Task.Delay(700).ConfigureAwait(false);
                E2eAssert.False(app.HasExited, "VoiceMore.App.exe MUST remain running in background when keepRunningOnClose=true");

                // Bring MainWindow back via real Single-Instance activation
                (bool secondExited, int secondCode) = await app.LaunchSecondaryInstanceAsync(timeoutMs: 5000).ConfigureAwait(false);
                E2eAssert.True(secondExited && secondCode == 0, "Secondary activation signal succeeded");
                await UiaDriver.WaitUntilAsync(
                    () => Win32Native.IsWindowVisible(mainHwnd),
                    "MainWindow re-shown from tray",
                    timeoutMs: 5000).ConfigureAwait(false);
                await UiaDriver.EnsureForegroundAsync(mainHwnd).ConfigureAwait(false);

                // Navigate to Settings -> 常规 -> toggle "关闭窗口后继续运行" OFF (keepRunningOnClose = false)
                await uia.ClickNodeInAppAsync(app.Pid, static n => n.AutomationId == "SettingsItem" || n.Name == "设置", "Settings nav item").ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(app.Pid, static n => n.AutomationId == "GeneralCard", "GeneralCard").ConfigureAwait(false);
                await uia.ClickNodeInAppAsync(app.Pid, static n => n.AutomationId == "KeepRunningToggle", "KeepRunningToggle OFF").ConfigureAwait(false);

                await UiaDriver.WaitUntilAsync(
                    () => !app.ReadSettings().KeepRunningOnClose,
                    "settings.json keepRunningOnClose=false",
                    timeoutMs: 4000).ConfigureAwait(false);

                // Close MainWindow -> MUST exit cleanly with code 0!
                Win32Native.PostMessageW(mainHwnd, Win32Native.WM_CLOSE, 0, 0);
                bool exited = await app.WaitForExitAsync(timeoutMs: 10_000).ConfigureAwait(false);
                E2eAssert.True(exited, "VoiceMore.App.exe must exit cleanly when keepRunningOnClose=false");
                E2eAssert.Equal(0, app.Process.ExitCode, "Clean exit code");

                return $"TrayPanel toggled whisper {initialWhisper}->{!initialWhisper}, dismissed on outside click, close-to-tray stayed alive, clean exit code=0";
            }).ConfigureAwait(false);
        }
        finally
        {
            InputDriver.ReleaseAllModifiersSafe();
        }
    }

    private static async Task<nint> HoldRightAltAndReleaseAsync(int appPid, nint expectedForegroundHwnd, int holdMs)
    {
        nint vbHwnd = 0;
        InputDriver.RightAltDown();
        try
        {
            vbHwnd = await WaitForVoiceBarVisibleAsync(appPid, timeoutMs: 3000).ConfigureAwait(false);
            E2eAssert.Equal(expectedForegroundHwnd, Win32Native.GetForegroundWindow(), "Target editor foreground while holding Right Alt");
            await Task.Delay(holdMs).ConfigureAwait(false);
        }
        finally
        {
            InputDriver.RightAltUp();
        }

        return vbHwnd;
    }

    private static Task<nint> WaitForVoiceBarVisibleAsync(int appPid, int timeoutMs = 3000) =>
        UiaDriver.WaitForConditionAsync(
            () =>
            {
                nint h = UiaDriver.FindWindowByClassAndPid(appPid, VoiceBarClassName, visibleOnly: true);
                if (h == 0)
                {
                    h = UiaDriver.FindWindowByTitleAndPid(appPid, "Voice More 语音条", visibleOnly: true);
                }

                return h;
            },
            static h => h != 0 && Win32Native.IsWindowVisible(h),
            "Visible Direct2D VoiceBarWindow HWND",
            timeoutMs: timeoutMs,
            pollMs: 30);

    private static Task WaitForSelectionEditCardVisibleAsync(nint vbHwnd, int timeoutMs = 5000) =>
        UiaDriver.WaitUntilAsync(
            () =>
            {
                if (!Win32Native.IsWindowVisible(vbHwnd)) return false;
                if (!Win32Native.GetWindowRect(vbHwnd, out Win32Native.RECT r)) return false;
                double scale = UiaDriver.GetDpiScale(vbHwnd);
                double hDip = r.Height / scale;
                double wDip = r.Width / scale;
                // Selection-Edit preview card is >= 400 DIP wide and >= 120 DIP tall (including shadow pad).
                return wDip >= 380.0 && hDip >= 120.0;
            },
            "VoiceBar Selection-Edit Preview Card visible (card dimensions)",
            timeoutMs: timeoutMs,
            pollMs: 40);

    private static async Task<nint> OpenTrayPanelAsync(UiaDriver uia, int appPid)
    {
        // Attempt 1: Real click on visible taskbar tray icon (if not hidden in Windows overflow chevron)
        if (!uia.TryClickTaskbarTrayIcon("Voice More"))
        {
            // Fallback: Registered Win32 automation message to VoiceMoreTrayHost window
            nint trayHostHwnd = UiaDriver.FindWindowByTitleAndPid(appPid, "VoiceMoreTrayHost", visibleOnly: false);
            E2eAssert.True(trayHostHwnd != 0, "Could not locate VoiceMoreTrayHost HWND");
            uint msg = Win32Native.RegisterWindowMessageW(TrayIconHost.TriggerLeftClickMessageName);
            E2eAssert.True(msg != 0, "RegisterWindowMessageW failed for TrayIconHost trigger");
            _ = Win32Native.PostMessageW(trayHostHwnd, msg, 0, 0);
        }

        return await UiaDriver.WaitForConditionAsync(
            () => UiaDriver.FindWindowByTitleAndPid(appPid, "Voice More 快捷面板", visibleOnly: true),
            static h => h != 0 && Win32Native.IsWindowVisible(h),
            "TrayPanelWindow visible",
            timeoutMs: 5000,
            pollMs: 50).ConfigureAwait(false);
    }

    private static int QueryHistoryCount(string dbPath)
    {
        using DatabaseStore db = new(dbPath);
        return db.ListHistory(500).Count;
    }

    private static void SeedSettings(AppProcessSession app, string mockBaseUrl)
    {
        app.WriteSettings(new AppSettings
        {
            Appearance = AppAppearance.System,
            HasCompletedOnboarding = true,
            HasReceivedRightFn = true,
            KeepRunningOnClose = true,
            IncognitoMode = false,
            HistoryRetention = HistoryRetentionPolicy.Forever,
            AudioArchiveMaxMB = 500,
            EnableAutoDictionaryLearning = true,
            EnablePersonalStyleLearning = true,
            EnableWhisperMode = false,
            BackgroundAudioMode = BackgroundAudioProcessingMode.Raw,
            EnableInteractionSounds = false,
            HotkeyActivationMode = HotkeyActivationMode.HoldAndDoubleTapLock,
            DictationShortcuts = [ShortcutBinding.RightAlt],
            TranslationShortcuts = [ShortcutBinding.RightAltShift],
            TranslationTargetLanguages = ["en", "zh-Hans", "ja"],
            ActiveTranslationLanguageCode = "en",
            EnableLiveCursorDraft = false,
            EnableStreamingVAD = true,
            EnableSelectionEdit = true,
            EnableLLMRewrite = true,
            EnableAutoPreload = true,
            LlamaBaseURL = mockBaseUrl,
        });
    }
}
