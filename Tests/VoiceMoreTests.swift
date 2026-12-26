import XCTest
@testable import VoiceMore

final class VoiceMoreTests: XCTestCase {
    // MARK: - HotkeyStateMachine

    func testHoldToTalkCommit() {
        var sm = HotkeyStateMachine(doubleTapWindow: 0.35, quickTapMaxDuration: 0.28)
        XCTAssertEqual(sm.handleTriggerDown(at: 10.0), .startRecording)
        XCTAssertEqual(sm.handleTriggerUp(at: 11.2), .stopAndCommit)
        XCTAssertEqual(sm.phase, .idle)
    }

    func testAccidentalQuickTapCancels() {
        var sm = HotkeyStateMachine(doubleTapWindow: 0.35, quickTapMaxDuration: 0.28)
        XCTAssertEqual(sm.handleTriggerDown(at: 10.0), .startRecording)
        XCTAssertEqual(sm.handleTriggerUp(at: 10.12), .cancelRecording)
        XCTAssertEqual(sm.phase, .idle)
    }

    func testDoubleTapLocksAndNextTapCommits() {
        var sm = HotkeyStateMachine(doubleTapWindow: 0.35, quickTapMaxDuration: 0.28)
        XCTAssertEqual(sm.handleTriggerDown(at: 10.0), .startRecording)
        XCTAssertEqual(sm.handleTriggerUp(at: 10.10), .cancelRecording)
        XCTAssertEqual(sm.handleTriggerDown(at: 10.25), .lockRecording)
        XCTAssertEqual(sm.phase, .locked)
        // Releasing after second tap in locked mode should keep recording
        XCTAssertNil(sm.handleTriggerUp(at: 10.35))
        XCTAssertEqual(sm.phase, .locked)
        // Tapping again commits
        XCTAssertEqual(sm.handleTriggerDown(at: 14.0), .stopAndCommit)
        XCTAssertEqual(sm.phase, .idle)
    }

    func testFnComboCancelsDictation() {
        var sm = HotkeyStateMachine()
        XCTAssertEqual(sm.handleTriggerDown(at: 5.0), .startRecording)
        // User presses Delete (keyCode 51) while holding Left Fn -> Forward Delete shortcut
        XCTAssertEqual(sm.handleOtherKeyDown(keyCode: 51), .cancelRecording)
        // Releasing Fn after combo also cancels and does not commit
        XCTAssertEqual(sm.handleTriggerUp(at: 5.6), .cancelRecording)
    }

    func testEscapeCancelsLockedRecording() {
        var sm = HotkeyStateMachine()
        _ = sm.handleTriggerDown(at: 1.0)
        _ = sm.handleTriggerUp(at: 1.1)
        XCTAssertEqual(sm.handleTriggerDown(at: 1.25), .lockRecording)
        XCTAssertEqual(sm.handleOtherKeyDown(keyCode: 53), .cancelRecording)
        XCTAssertEqual(sm.phase, .idle)
    }

    // MARK: - Audio Silence Trimming

    func testTrimSilencePreservesSpeechWithPadding() {
        let sr = 16_000
        let silence = Array(repeating: Float(0.0), count: sr)       // 1.0s silence
        let speech = Array(repeating: Float(0.25), count: sr / 2)   // 0.5s speech
        let input = silence + speech + silence

        let trimmed = AudioProcessing.trimSilence(samples: input, sampleRate: sr, threshold: 0.01, windowMs: 20, padMs: 100)
        let expectedPad = sr / 10
        XCTAssertEqual(trimmed.count, speech.count + expectedPad * 2)
    }

    func testTrimSilenceReturnsEmptyForPureSilence() {
        let silence = Array(repeating: Float(0.0005), count: 16_000)
        XCTAssertTrue(AudioProcessing.trimSilence(samples: silence).isEmpty)
    }

    // MARK: - SceneClassifier

    func testSceneClassificationAndOverrides() {
        XCTAssertEqual(
            SceneClassifier.classify(bundleID: "com.tencent.xinWeChat", windowTitle: "", overrides: []).scene,
            .chat
        )
        XCTAssertEqual(
            SceneClassifier.classify(bundleID: "com.apple.dt.Xcode", windowTitle: "", overrides: []).scene,
            .code
        )
        XCTAssertEqual(
            SceneClassifier.classify(bundleID: "com.google.Chrome", windowTitle: "Inbox - Gmail", overrides: []).scene,
            .email
        )

        let overrideRule = AppStyleRule(
            bundleID: "com.tencent.xinWeChat",
            appName: "WeChat",
            scene: .email,
            customInstruction: "Always reply formally"
        )
        let result = SceneClassifier.classify(
            bundleID: "com.tencent.xinWeChat",
            windowTitle: "",
            overrides: [overrideRule]
        )
        XCTAssertEqual(result.scene, .email)
        XCTAssertEqual(result.customInstruction, "Always reply formally")
    }

    // MARK: - PromptBuilder

    func testDictationAndSelectionEditPrompts() {
        let dict = [
            DictionaryEntry(id: 1, spokenForm: "", writtenForm: "VoiceMore", notes: "", createdAt: .now),
            DictionaryEntry(id: 2, spokenForm: "派森", writtenForm: "Python", notes: "", createdAt: .now)
        ]

        let dictationCtx = CapturedContext(
            bundleID: "com.apple.dt.Xcode",
            appName: "Xcode",
            windowTitle: "App.swift",
            scene: .code,
            customInstruction: "",
            selectedText: ""
        )
        let asrCtx = PromptBuilder.buildASRContext(dictionary: dict, context: dictationCtx)
        XCTAssertTrue(asrCtx.contains("VoiceMore"))
        XCTAssertTrue(asrCtx.contains("Python"))

        let dictPrompts = PromptBuilder.buildRewritePrompts(
            rawTranscript: "嗯 明天周三哦不对周四用派森跑一下测试",
            context: dictationCtx,
            dictionary: dict
        )
        XCTAssertTrue(dictPrompts.system.contains("Personal dictionary"))
        XCTAssertTrue(dictPrompts.system.contains("\"派森\" -> \"Python\""))
        XCTAssertTrue(dictPrompts.user.contains("<raw_transcript>"))

        let editCtx = CapturedContext(
            bundleID: "com.apple.mail",
            appName: "Mail",
            windowTitle: "Re: Proposal",
            scene: .email,
            customInstruction: "",
            selectedText: "Please let me know if you are free tomorrow afternoon."
        )
        let editPrompts = PromptBuilder.buildRewritePrompts(
            rawTranscript: "翻译成自然的中文",
            context: editCtx,
            dictionary: dict
        )
        XCTAssertTrue(editPrompts.user.contains("<selected_text>"))
        XCTAssertTrue(editPrompts.user.contains("<voice_instruction>"))
    }

    func testSanitizeModelOutputStripsThinkTags() {
        let raw = "<think>\nLet me analyze the transcript.\n</think>\n明天周四开会。"
        XCTAssertEqual(PromptBuilder.sanitizeModelOutput(raw), "明天周四开会。")
    }

    // MARK: - DatabaseStore

    func testSQLiteCRUD() throws {
        let store = try DatabaseStore(path: ":memory:")

        let entry = try store.addDictionaryEntry(spokenForm: "库伯内提斯", writtenForm: "Kubernetes", notes: "K8s")
        XCTAssertEqual(try store.listDictionaryEntries().count, 1)
        XCTAssertEqual(entry.writtenForm, "Kubernetes")
        try store.deleteDictionaryEntry(id: entry.id)
        XCTAssertTrue(try store.listDictionaryEntries().isEmpty)

        let rule = AppStyleRule(bundleID: "com.apple.mail", appName: "Mail", scene: .email, customInstruction: "Concise")
        try store.upsertAppStyleRule(rule)
        XCTAssertEqual(try store.listAppStyleRules().first?.customInstruction, "Concise")
        try store.deleteAppStyleRule(bundleID: "com.apple.mail")
        XCTAssertTrue(try store.listAppStyleRules().isEmpty)

        let rec = try store.appendHistory(
            appName: "Notes",
            bundleID: "com.apple.Notes",
            mode: .dictation,
            rawTranscript: "嗯测试一下",
            finalText: "测试一下。",
            selectedText: "",
            asrMs: 320,
            llmMs: 280,
            audioDurationSeconds: 2.4
        )
        XCTAssertEqual(try store.listHistory().first?.id, rec.id)
        try store.clearHistory()
        XCTAssertTrue(try store.listHistory().isEmpty)
    }

    // MARK: - StreamingVADChunker

    func testStreamingVADCommitsOnNaturalPauseWithPreRoll() {
        var cfg = StreamingVADChunker.Config()
        cfg.preRollFrames = 3
        cfg.trailingPadFrames = 2
        cfg.minSpeechFrames = 4
        cfg.minCommitSpeechFrames = 6
        cfg.commitSilenceFrames = 5
        var chunker = StreamingVADChunker(config: cfg)

        let silentFrame = Array(repeating: Float(0.0), count: cfg.frameSize)
        let speechFrame = Array(repeating: Float(0.2), count: cfg.frameSize)

        // 4 silent frames before speech (pre-roll keeps last 3)
        for _ in 0..<4 {
            XCTAssertNil(chunker.push(frame: silentFrame, speechProbability: 0.05))
        }
        // 8 speech frames
        for _ in 0..<8 {
            XCTAssertNil(chunker.push(frame: speechFrame, speechProbability: 0.92))
        }
        // 4 silence frames (below commit threshold 5)
        for _ in 0..<4 {
            XCTAssertNil(chunker.push(frame: silentFrame, speechProbability: 0.05))
        }
        // 5th silence frame commits: 3 pre-roll + 8 speech + 2 trailing pad = 13 frames
        let committed = chunker.push(frame: silentFrame, speechProbability: 0.05)
        XCTAssertNotNil(committed)
        XCTAssertEqual(committed?.count, 13 * cfg.frameSize)
    }

    func testStreamingVADDiscardsShortNoiseBurst() {
        var cfg = StreamingVADChunker.Config()
        cfg.minSpeechFrames = 5
        cfg.commitSilenceFrames = 3
        var chunker = StreamingVADChunker(config: cfg)

        let frame = Array(repeating: Float(0.1), count: cfg.frameSize)
        // Only 2 frames of click noise
        XCTAssertNil(chunker.push(frame: frame, speechProbability: 0.85))
        XCTAssertNil(chunker.push(frame: frame, speechProbability: 0.85))
        // Followed by silence -> discarded, not emitted
        for _ in 0..<4 {
            XCTAssertNil(chunker.push(frame: frame, speechProbability: 0.05))
        }
        XCTAssertNil(chunker.flush())
    }

    func testStreamingVADHardSplitsAtMaxSegmentFrames() {
        var cfg = StreamingVADChunker.Config()
        cfg.preRollFrames = 0
        cfg.maxSegmentFrames = 10
        var chunker = StreamingVADChunker(config: cfg)

        let frame = Array(repeating: Float(0.2), count: cfg.frameSize)
        var emitted: [Float]?
        for _ in 0..<10 {
            emitted = chunker.push(frame: frame, speechProbability: 0.95)
        }
        XCTAssertNotNil(emitted)
        XCTAssertEqual(emitted?.count, 10 * cfg.frameSize)
    }

    func testStreamingVADFlushReturnsFinalTail() {
        var cfg = StreamingVADChunker.Config()
        cfg.preRollFrames = 2
        cfg.minSpeechFrames = 4
        var chunker = StreamingVADChunker(config: cfg)

        let frame = Array(repeating: Float(0.15), count: cfg.frameSize)
        for _ in 0..<5 {
            XCTAssertNil(chunker.push(frame: frame, speechProbability: 0.9))
        }
        let tail = chunker.flush()
        XCTAssertEqual(tail?.count, 5 * cfg.frameSize)
        XCTAssertNil(chunker.flush())
    }

    func testJoinTranscriptsHandlesCJKAndEnglishSpacing() {
        XCTAssertEqual(
            StreamingVADChunker.joinTranscripts(["明天下午开会，", "改到周四三点。"]),
            "明天下午开会，改到周四三点。"
        )
        XCTAssertEqual(
            StreamingVADChunker.joinTranscripts(["Hello world.", "Let us run tests."]),
            "Hello world. Let us run tests."
        )
        XCTAssertEqual(
            StreamingVADChunker.joinTranscripts(["我们用 Python", "跑一下测试"]),
            "我们用 Python跑一下测试"
        )
    }

    func testStreamingVADCurrentSpeechSamples() {
        var cfg = StreamingVADChunker.Config()
        cfg.preRollFrames = 2
        cfg.minSpeechFrames = 3
        var chunker = StreamingVADChunker(config: cfg)

        let frame = Array(repeating: Float(0.2), count: cfg.frameSize)
        XCTAssertTrue(chunker.currentSpeechSamples().isEmpty)
        _ = chunker.push(frame: frame, speechProbability: 0.9)
        _ = chunker.push(frame: frame, speechProbability: 0.9)
        XCTAssertTrue(chunker.currentSpeechSamples().isEmpty) // below minSpeechFrames
        _ = chunker.push(frame: frame, speechProbability: 0.9)
        XCTAssertEqual(chunker.currentSpeechSamples().count, 3 * cfg.frameSize)
    }

    // MARK: - DraftDiff

    func testDraftDiffPureAppend() {
        let diff = DraftDiff.compute(from: "明天下午", to: "明天下午三点开会")
        XCTAssertEqual(diff.deleteGraphemes, 0)
        XCTAssertEqual(diff.deleteUTF16, 0)
        XCTAssertEqual(diff.deletedSuffix, "")
        XCTAssertEqual(diff.insertText, "三点开会")
    }

    func testDraftDiffPolishRewriteAndEmojiUTF16() {
        let raw = "嗯，明天周三，哦不对，周四开会🚀"
        let polished = "明天周四开会。"
        let diff = DraftDiff.compute(from: raw, to: polished)
        XCTAssertEqual(diff.deleteGraphemes, raw.count)
        XCTAssertEqual(diff.deleteUTF16, raw.utf16.count)
        XCTAssertTrue(diff.deleteUTF16 > diff.deleteGraphemes) // 🚀 is 2 UTF-16 units, 1 grapheme
        XCTAssertEqual(diff.insertText, polished)

        let noop = DraftDiff.compute(from: polished, to: polished)
        XCTAssertTrue(noop.isEmpty)
    }

    func testStripUnstableInterimTrailingPunctuation() {
        XCTAssertEqual(
            StreamingVADChunker.stripUnstableInterimTrailingPunctuation("哦，我需要。"),
            "哦，我需要"
        )
        XCTAssertEqual(
            StreamingVADChunker.stripUnstableInterimTrailingPunctuation("Hello world, "),
            "Hello world"
        )
        XCTAssertEqual(
            StreamingVADChunker.stripUnstableInterimTrailingPunctuation("第一句，第二句！？"),
            "第一句，第二句"
        )
    }

    @MainActor
    func testLiveDraftSessionAbortsAfterUserIntervention() async {
        let ctx = CapturedContext(
            bundleID: "dev.baocode.desktop",
            appName: "BaoCode",
            windowTitle: "",
            scene: .code,
            customInstruction: "",
            selectedText: ""
        )
        guard let session = LiveDraftSession(context: ctx) else {
            XCTFail("Expected LiveDraftSession for non-terminal dictation context")
            return
        }
        defer { session.finish() }

        XCTAssertFalse(session.hasUserIntervened)
        session.armRewriteGuard()
        session.markUserIntervened()
        XCTAssertTrue(session.hasUserIntervened)

        let applied = await session.apply(targetText: "should not inject")
        XCTAssertFalse(applied)
        XCTAssertEqual(session.insertedText, "")
    }

    func testDefaultModelsAreQualityFirst() {
        XCTAssertEqual(ModelCatalog.defaultASRID, "mlx-community/Qwen3-ASR-1.7B-8bit")
        XCTAssertEqual(ModelCatalog.defaultLLMID, "mlx-community/Qwen3-8B-4bit")
        XCTAssertEqual(AppSettings().asrModelID, "mlx-community/Qwen3-ASR-1.7B-8bit")
        XCTAssertEqual(AppSettings().llmModelID, "mlx-community/Qwen3-8B-4bit")
        XCTAssertEqual(ModelCatalog.llmPresets.first?.id, "mlx-community/Qwen3-8B-4bit")
    }

    func testIMEBridgeIdentifiersFollowAppleTISConventions() {
        XCTAssertTrue(IMEBridge.imeBundleID.contains(".inputmethod."))
        XCTAssertEqual(IMEBridge.imeInputSourceID, IMEBridge.imeBundleID)
        XCTAssertTrue(AppSettings().enableIMEMarkedDraft)
    }

    // MARK: - Localization

    func testChineseAndEnglishLocalizationsAreBundled() {
        let bundle = Bundle(for: AppState.self)
        XCTAssertTrue(bundle.localizations.contains("en"), "Missing en localization: \(bundle.localizations)")
        XCTAssertTrue(bundle.localizations.contains("zh-Hans"), "Missing zh-Hans localization: \(bundle.localizations)")
    }

    func testChineseLocalizationResolvesUIAndInfoPlistStrings() throws {
        let appBundle = Bundle(for: AppState.self)
        let zhPath = try XCTUnwrap(appBundle.path(forResource: "zh-Hans", ofType: "lproj"))
        let enPath = try XCTUnwrap(appBundle.path(forResource: "en", ofType: "lproj"))
        let zhBundle = try XCTUnwrap(Bundle(path: zhPath))
        let enBundle = try XCTUnwrap(Bundle(path: enPath))

        XCTAssertEqual(
            zhBundle.localizedString(forKey: "Overview", value: nil, table: "Localizable"),
            "概览"
        )
        XCTAssertEqual(
            enBundle.localizedString(forKey: "Overview", value: nil, table: "Localizable"),
            "Overview"
        )
        XCTAssertEqual(
            zhBundle.localizedString(forKey: "Left Fn (Globe)", value: nil, table: "Localizable"),
            "左 Fn（地球仪）"
        )
        XCTAssertEqual(
            zhBundle.localizedString(forKey: "Open Dashboard…", value: nil, table: "Localizable"),
            "打开控制面板…"
        )
        XCTAssertEqual(
            zhBundle.localizedString(forKey: "LOCKED", value: nil, table: "Localizable"),
            "已锁定"
        )
        XCTAssertEqual(
            zhBundle.localizedString(forKey: "Accessibility permission required", value: nil, table: "Localizable"),
            "需要辅助功能权限"
        )
        XCTAssertEqual(
            zhBundle.localizedString(
                forKey: "Use Input Method Marked Text (Zero-Backspace Rewrite)",
                value: nil,
                table: "Localizable"
            ),
            "使用系统输入法预上屏（零退格瞬时重写）"
        )

        // Verify single- and multi-placeholder format strings match runtime lookup keys
        let modelName = "Qwen3-ASR"
        XCTAssertEqual(
            String(localized: "Loading ASR (\(modelName))…", bundle: zhBundle),
            "正在加载 ASR (Qwen3-ASR)…"
        )
        let asrMs = 320
        let llmMs = 240
        let duration = "2.5"
        XCTAssertEqual(
            String(localized: "ASR \(asrMs)ms · LLM \(llmMs)ms · \(duration)s", bundle: zhBundle),
            "ASR 320ms · LLM 240ms · 2.5 秒"
        )
        XCTAssertEqual(
            String(localized: "ASR \(asrMs)ms · LLM \(llmMs)ms · \(duration)s", bundle: enBundle),
            "ASR 320ms · LLM 240ms · 2.5s"
        )
        let sceneName = "邮件"
        let customPref = "保持简洁"
        XCTAssertEqual(
            String(localized: "Scene: \(sceneName) · \(customPref)", bundle: zhBundle),
            "场景：邮件 · 保持简洁"
        )

        // Verify InfoPlist usage descriptions are localized
        let micUsageZh = zhBundle.localizedString(
            forKey: "NSMicrophoneUsageDescription",
            value: nil,
            table: "InfoPlist"
        )
        XCTAssertTrue(micUsageZh.contains("本地录制语音"), "Unexpected zh-Hans mic usage: \(micUsageZh)")

        let appleEventsZh = zhBundle.localizedString(
            forKey: "NSAppleEventsUsageDescription",
            value: nil,
            table: "InfoPlist"
        )
        XCTAssertTrue(appleEventsZh.contains("活跃应用"), "Unexpected zh-Hans AppleEvents usage: \(appleEventsZh)")
    }

    func testPromptBuilderKeepsInvariantEnglishSceneMetadata() {
        let ctx = CapturedContext(
            bundleID: "com.apple.dt.Xcode",
            appName: "Xcode",
            windowTitle: "App.swift",
            scene: .code,
            customInstruction: "",
            selectedText: ""
        )
        let prompts = PromptBuilder.buildRewritePrompts(
            rawTranscript: "测试一下",
            context: ctx,
            dictionary: []
        )
        XCTAssertTrue(prompts.system.contains("(scene: Code & Technical)"))
        XCTAssertTrue(prompts.system.contains("Precise technical style."))
    }

    // MARK: - Wave 1: Audio, Whisper Mode, Sounds, Settings & Model Cache

    func testWhisperGainBoostsQuietSpeechAndSoftLimitsPeaks() {
        var samples: [Float] = [0.0, 0.05, -0.05, 0.8, -0.9]
        AudioProcessing.applyWhisperGain(samples: &samples, gain: 4.0)

        XCTAssertEqual(samples[0], 0.0, accuracy: 1e-6)
        XCTAssertGreaterThan(samples[1], 0.18) // boosted ~4x
        XCTAssertLessThan(samples[2], -0.18)
        XCTAssertLessThanOrEqual(samples[3], 1.0)
        XCTAssertGreaterThanOrEqual(samples[4], -1.0)
    }

    func testWhisperVADConfigDetectsQuieterSpeechProbabilities() {
        let frame = Array(repeating: Float(0.05), count: 512)
        var standard = StreamingVADChunker(config: .standard)
        var whisper = StreamingVADChunker(config: .whisper)

        // Probability 0.35 sits below standard 0.50 threshold but above whisper 0.28 threshold
        for _ in 0..<6 {
            _ = standard.push(frame: frame, speechProbability: 0.35)
            _ = whisper.push(frame: frame, speechProbability: 0.35)
        }
        XCTAssertNil(standard.flush())
        XCTAssertNotNil(whisper.flush())
    }

    func testSoundFeedbackGeneratesValidWAVHeaders() {
        for event in SoundFeedbackEvent.allCases {
            let wav = SoundFeedback.generateWAVData(for: event)
            XCTAssertGreaterThan(wav.count, 44)
            XCTAssertEqual(String(data: wav.prefix(4), encoding: .ascii), "RIFF")
            XCTAssertEqual(String(data: wav.subdata(in: 8..<12), encoding: .ascii), "WAVE")
        }
    }

    func testAudioDeviceLookupHandlesEmptyAndUnknownUID() {
        XCTAssertNil(AudioDeviceManager.deviceID(forUID: ""))
        XCTAssertNil(AudioDeviceManager.deviceID(forUID: "nonexistent-mic-uid-xyz"))
    }

    func testAppSettingsWave1DefaultsAndRoundTrip() throws {
        var settings = AppSettings()
        XCTAssertEqual(settings.selectedMicrophoneUID, "")
        XCTAssertEqual(settings.backgroundAudioMode, .raw)
        XCTAssertFalse(settings.enableWhisperMode)
        XCTAssertTrue(settings.enableInteractionSounds)
        XCTAssertFalse(settings.showInDock)
        XCTAssertEqual(settings.appearance, .system)

        settings.selectedMicrophoneUID = "BuiltInMicrophoneDevice"
        settings.backgroundAudioMode = .voiceProcessing
        settings.enableWhisperMode = true
        settings.enableInteractionSounds = false
        settings.showInDock = true
        settings.appearance = .dark

        let encoded = try JSONEncoder().encode(settings)
        let decoded = try JSONDecoder().decode(AppSettings.self, from: encoded)
        XCTAssertEqual(decoded, settings)
    }

    func testPromptBuilderIncludesHomophoneRepairAndWindowTitleContext() {
        let ctx = CapturedContext(
            bundleID: "dev.baocode.desktop",
            appName: "BaoCode",
            windowTitle: "voiceMore — Main",
            scene: .code,
            customInstruction: "",
            selectedText: ""
        )
        let prompts = PromptBuilder.buildRewritePrompts(
            rawTranscript: "他这个有走书法吗",
            context: ctx,
            dictionary: []
        )
        XCTAssertTrue(prompts.system.contains("homophone misrecognitions"))
        XCTAssertTrue(prompts.system.contains("Window title: voiceMore — Main"))
    }

    func testModelCacheManagerScansMergesWithoutDoubleCountingSymlinksAndDeletesUnused() throws {
        let fm = FileManager.default
        let tempRoot = fm.temporaryDirectory.appendingPathComponent("VoiceMoreCacheTest-\(UUID().uuidString)", isDirectory: true)
        defer { try? fm.removeItem(at: tempRoot) }

        // Model A: standard HF hub dir with blob + snapshot symlink + companion metadata + mlx-audio mirror
        let modelAHub = tempRoot.appendingPathComponent("models--mlx-community--Qwen3-8B-4bit", isDirectory: true)
        let modelABlobs = modelAHub.appendingPathComponent("blobs", isDirectory: true)
        let modelASnap = modelAHub.appendingPathComponent("snapshots/rev1", isDirectory: true)
        let modelAMeta = tempRoot.appendingPathComponent(".metadata/models--mlx-community--Qwen3-8B-4bit", isDirectory: true)
        let modelAMlxAudio = tempRoot.appendingPathComponent("mlx-audio/mlx-community_Qwen3-8B-4bit", isDirectory: true)

        try fm.createDirectory(at: modelABlobs, withIntermediateDirectories: true)
        try fm.createDirectory(at: modelASnap, withIntermediateDirectories: true)
        try fm.createDirectory(at: modelAMeta, withIntermediateDirectories: true)
        try fm.createDirectory(at: modelAMlxAudio, withIntermediateDirectories: true)

        let blobFile = modelABlobs.appendingPathComponent("weights.bin")
        try Data(repeating: 0xAB, count: 16_384).write(to: blobFile)
        try fm.createSymbolicLink(at: modelASnap.appendingPathComponent("model.safetensors"), withDestinationURL: blobFile)
        try Data(repeating: 0xCD, count: 8_192).write(to: modelAMlxAudio.appendingPathComponent("config.bin"))

        // Model B: unused cached model
        let modelBHub = tempRoot.appendingPathComponent("models--mlx-community--Old-Model", isDirectory: true)
        try fm.createDirectory(at: modelBHub, withIntermediateDirectories: true)
        try Data(repeating: 0xEF, count: 4_096).write(to: modelBHub.appendingPathComponent("weights.bin"))

        let scanned = ModelCacheManager.scanCachedModels(roots: [tempRoot])
        XCTAssertEqual(scanned.count, 2)

        let qwen = try XCTUnwrap(scanned.first { $0.id == "mlx-community/Qwen3-8B-4bit" })
        // Must include hub + metadata + mlx-audio paths
        XCTAssertEqual(qwen.paths.count, 3)
        // Must not double-count the symlink inside snapshots/
        let exactHubBlobSize = ModelCacheManager.directoryDiskUsage(at: modelAHub)
        let directBlobOnly = ModelCacheManager.directoryDiskUsage(at: modelABlobs)
        XCTAssertEqual(exactHubBlobSize, directBlobOnly)

        // Delete unused models while keeping Model A
        let freed = try ModelCacheManager.deleteUnusedModels(
            from: scanned,
            keeping: ["mlx-community/Qwen3-8B-4bit"]
        )
        XCTAssertGreaterThan(freed, 0)

        let remaining = ModelCacheManager.scanCachedModels(roots: [tempRoot])
        XCTAssertEqual(remaining.map(\.id), ["mlx-community/Qwen3-8B-4bit"])
        XCTAssertFalse(fm.fileExists(atPath: modelBHub.path))
    }

    func testWave1ChineseLocalizationStringsResolve() throws {
        let appBundle = Bundle(for: AppState.self)
        let zhPath = try XCTUnwrap(appBundle.path(forResource: "zh-Hans", ofType: "lproj"))
        let zhBundle = try XCTUnwrap(Bundle(path: zhPath))

        XCTAssertEqual(
            zhBundle.localizedString(forKey: "Launch at Login", value: nil, table: "Localizable"),
            "开机自启动"
        )
        XCTAssertEqual(
            zhBundle.localizedString(forKey: "Whisper Mode (Quiet Speech)", value: nil, table: "Localizable"),
            "轻声模式（悄悄话）"
        )
        XCTAssertEqual(
            zhBundle.localizedString(forKey: "Echo Cancellation & Denoise (Keep Media Playing)", value: nil, table: "Localizable"),
            "回声消除与降噪（不暂停媒体）"
        )
        XCTAssertEqual(
            zhBundle.localizedString(forKey: "Model Cache & Storage", value: nil, table: "Localizable"),
            "模型缓存与存储"
        )
    }

    // MARK: - Wave 2: Multi-Mode Hotkeys, Translation Mode & Multi-Turn Selection Edit

    func testMultiModeHotkeySeamlessFnToFnLeftShiftTranslationUpgrade() {
        var sm = MultiModeHotkeyStateMachine(
            activationMode: .holdAndDoubleTapLock,
            dictationShortcuts: [.leftFn, .rightOption],
            translationShortcuts: [.fnLeftShift]
        )

        // User aims for Fn + Left Shift; Fn arrives 40 ms before Left Shift.
        XCTAssertEqual(
            sm.handleFlagsChanged(keyCode: 63, flags: .maskSecondaryFn, at: 10.0),
            .startRecording(mode: .dictation, locked: false)
        )
        XCTAssertEqual(
            sm.handleFlagsChanged(keyCode: 56, flags: [.maskSecondaryFn, .maskShift], at: 10.04),
            .switchMode(mode: .translation, locked: false)
        )

        // Quick tap release of Shift then Fn locks Translation hands-free without stopping immediately!
        XCTAssertEqual(
            sm.handleFlagsChanged(keyCode: 56, flags: .maskSecondaryFn, at: 10.14),
            .lockRecording(mode: .translation)
        )
        // Trailing Fn release must be ignored cleanly while modifiers clear.
        XCTAssertNil(sm.handleFlagsChanged(keyCode: 63, flags: [], at: 10.17))

        // Tapping primary dictation shortcut (or external keyboard Right Option) commits!
        XCTAssertEqual(
            sm.handleFlagsChanged(keyCode: 61, flags: .maskAlternate, at: 14.0),
            .stopAndCommit
        )
        XCTAssertEqual(sm.phase, .idle)
    }

    func testMultiModeHotkeySingleTapToggleAndNonModifierCombo() {
        let optT = ShortcutBinding(keyCode: 17, modifierMask: CGEventFlags.maskAlternate.rawValue, isModifierOnly: false)
        var sm = MultiModeHotkeyStateMachine(
            activationMode: .singleTapToggle,
            dictationShortcuts: [.leftFn],
            translationShortcuts: [optT]
        )

        // Single tap Left Fn starts locked dictation
        XCTAssertEqual(
            sm.handleFlagsChanged(keyCode: 63, flags: .maskSecondaryFn, at: 1.0),
            .startRecording(mode: .dictation, locked: true)
        )
        XCTAssertNil(sm.handleFlagsChanged(keyCode: 63, flags: [], at: 1.1))
        // Second tap commits
        XCTAssertEqual(
            sm.handleFlagsChanged(keyCode: 63, flags: .maskSecondaryFn, at: 3.0),
            .stopAndCommit
        )
        XCTAssertNil(sm.handleFlagsChanged(keyCode: 63, flags: [], at: 3.1))

        // Non-modifier combo ⌥ + T starts translation and Esc cancels
        XCTAssertEqual(
            sm.handleKeyDown(keyCode: 17, flags: .maskAlternate, at: 5.0),
            .startRecording(mode: .translation, locked: true)
        )
        XCTAssertEqual(sm.handleKeyDown(keyCode: 53, flags: [], at: 6.0), .cancelRecording)
        XCTAssertEqual(sm.phase, .idle)
        // Esc while idle emits escapePressed for dismissing selection preview cards
        XCTAssertEqual(sm.handleKeyDown(keyCode: 53, flags: [], at: 7.0), .escapePressed)
    }

    @MainActor
    func testTranslationPromptAndMultiTurnSelectionEditPrompt() {
        let dict = [
            DictionaryEntry(id: 1, spokenForm: "", writtenForm: "VoiceMore", notes: "", createdAt: .now)
        ]
        let ja = TranslationCatalog.language(forCode: "ja")
        let transCtx = CapturedContext(
            bundleID: "com.tinyspeck.slackmacgap",
            appName: "Slack",
            windowTitle: "#general",
            scene: .chat,
            customInstruction: "",
            selectedText: "",
            requestedMode: .translation,
            translationTargetLanguage: ja
        )
        XCTAssertEqual(transCtx.effectiveMode, .translation)
        XCTAssertFalse(LiveDraftSession.supportsLiveCursorDraft(for: transCtx))

        let transPrompts = PromptBuilder.buildRewritePrompts(
            rawTranscript: "嗯 明天下午三点开会",
            context: transCtx,
            dictionary: dict
        )
        XCTAssertTrue(transPrompts.system.contains("Target language: Japanese"))
        XCTAssertTrue(transPrompts.user.contains("<raw_transcript>"))

        // Multi-turn selection edit includes original text, prior instructions, and current draft
        let editCtx = CapturedContext(
            bundleID: "com.apple.mail",
            appName: "Mail",
            windowTitle: "Draft",
            scene: .email,
            customInstruction: "",
            selectedText: "Can we move tomorrow's meeting?"
        )
        let turn1 = SelectionEditTurn(
            instruction: "改正式一点",
            result: "Would it be possible to reschedule tomorrow's meeting?",
            asrMs: 120,
            llmMs: 210,
            audioDurationSeconds: 1.4
        )
        let followUpPrompts = PromptBuilder.buildRewritePrompts(
            rawTranscript: "再简短一点并翻译成中文",
            context: editCtx,
            dictionary: dict,
            selectionPriorTurns: [turn1]
        )
        XCTAssertTrue(followUpPrompts.user.contains("<original_selected_text>"))
        XCTAssertTrue(followUpPrompts.user.contains("<current_draft>"))
        XCTAssertTrue(followUpPrompts.user.contains("Round 1 instruction: 改正式一点"))
    }
}
