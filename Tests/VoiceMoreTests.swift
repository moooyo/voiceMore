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
}
