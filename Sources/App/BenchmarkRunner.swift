import AVFoundation
import Foundation

enum BenchmarkRunner {
    static func resolvedSettings(
        from base: AppSettings,
        arguments: [String]
    ) -> AppSettings {
        var settings = base
        if let urlOverride = flagValue("--omlx-url", in: arguments), !urlOverride.isEmpty {
            settings.omlxBaseURL = urlOverride
        }
        if let asrOverride = flagValue("--asr", in: arguments), !asrOverride.isEmpty {
            settings.omlxASRModelID = asrOverride
        }
        if let llmOverride = flagValue("--llm", in: arguments), !llmOverride.isEmpty {
            settings.omlxLLMModelID = llmOverride
        }
        return settings
    }

    static func run(arguments: [String] = CommandLine.arguments) async throws {
        let settings = resolvedSettings(from: AppSettings.load(), arguments: arguments)
        let asrEngine = LocalASREngine()
        let llmEngine = LocalLLMEngine()

        let tempDir = URL(fileURLWithPath: "/tmp/voicemore-bench-\(ProcessInfo.processInfo.processIdentifier)")
        try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        print("============================================================")
        print("Voice More · oMLX Inference Benchmark")
        print("VAD : SileroVAD 16k (Bundled CPU)")
        print("ASR : \(settings.omlxASRModelID) (oMLX)")
        print("LLM : \(settings.omlxLLMModelID) (oMLX)")
        print("oMLX: \(settings.omlxBaseURL)")
        print("============================================================\n")

        // 1. Load bundled CPU SileroVAD
        let tVad = ContinuousClock.now
        print("[1/3] Loading bundled SileroVAD…")
        fflush(stdout)
        try await asrEngine.loadVAD()
        print("      Loaded in \(elapsedMs(since: tVad)) ms")

        // 2. Connect & warm up oMLX ASR
        let tAsr = ContinuousClock.now
        print("[2/3] Connecting oMLX ASR (\(settings.omlxASRModelID))…")
        fflush(stdout)
        try await asrEngine.load(
            modelID: settings.omlxASRModelID,
            omlxBaseURL: settings.omlxBaseURL,
            warmUpRemote: true
        )
        print("      Ready in \(elapsedMs(since: tAsr)) ms")

        // 3. Connect oMLX LLM
        let tLlm = ContinuousClock.now
        print("[3/3] Connecting oMLX LLM (\(settings.omlxLLMModelID))…")
        fflush(stdout)
        try await llmEngine.load(
            modelID: settings.omlxLLMModelID,
            omlxBaseURL: settings.omlxBaseURL
        )
        print("      Ready in \(elapsedMs(since: tLlm)) ms\n")

        // Prepare realistic dictionary & contexts
        let dictionary: [DictionaryEntry] = [
            DictionaryEntry(id: 1, spokenForm: "", writtenForm: "VoiceMore", notes: "macOS app name", createdAt: .now),
            DictionaryEntry(id: 2, spokenForm: "", writtenForm: "SileroVAD", notes: "VAD model", createdAt: .now),
            DictionaryEntry(id: 3, spokenForm: "", writtenForm: "Kubernetes", notes: "", createdAt: .now)
        ]

        // --- Case 1: Short dictation with filler words, self-correction, and ZH/EN code-switching ---
        print("------------------------------------------------------------")
        print("Case 1: Short ZH/EN Dictation (Filler + Self-Correction)")
        print("------------------------------------------------------------")
        let shortText = "嗯，那个，明天周三，哦不对，周四下午三点，我们用 Python 和 Kubernetes 在 VoiceMore 上跑一下 benchmark 测试。"
        let shortSamples = try synthesize16kPCM(text: shortText, voice: "Eddy (中文（中国大陆）)", in: tempDir, name: "short")
        let shortDur = Double(shortSamples.count) / 16_000.0
        let codeCtx = CapturedContext(
            bundleID: "com.apple.dt.Xcode",
            appName: "Xcode",
            windowTitle: "Benchmark.swift",
            scene: .code,
            customInstruction: "",
            selectedText: ""
        )
        let asrContext = PromptBuilder.buildASRContext(dictionary: dictionary, context: codeCtx)

        // Warmup run (primes oMLX shared system_prefix_end snapshots for dictation & selection edit)
        _ = try await asrEngine.transcribe(
            samples: shortSamples,
            modelID: settings.omlxASRModelID,
            context: asrContext,
            forcedLanguage: nil,
            omlxBaseURL: settings.omlxBaseURL
        )
        let warmPrompts = PromptBuilder.buildRewritePrompts(rawTranscript: "测试热身", context: codeCtx, dictionary: dictionary)
        await llmEngine.warmUpPrefix(
            systemPrompt: warmPrompts.system,
            modelID: settings.omlxLLMModelID,
            omlxBaseURL: settings.omlxBaseURL
        )
        let warmEditCtx = CapturedContext(
            bundleID: "", appName: "", windowTitle: "",
            scene: .general, customInstruction: "", selectedText: "x"
        )
        let warmEditPrompts = PromptBuilder.buildRewritePrompts(rawTranscript: "", context: warmEditCtx, dictionary: dictionary)
        await llmEngine.warmUpPrefix(
            systemPrompt: warmEditPrompts.system,
            modelID: settings.omlxLLMModelID,
            omlxBaseURL: settings.omlxBaseURL
        )

        // Measured warm run
        let shortASR = try await asrEngine.transcribe(
            samples: shortSamples,
            modelID: settings.omlxASRModelID,
            context: asrContext,
            forcedLanguage: nil,
            omlxBaseURL: settings.omlxBaseURL
        )
        let shortPrompts = PromptBuilder.buildRewritePrompts(
            rawTranscript: shortASR.text,
            context: codeCtx,
            dictionary: dictionary
        )
        let shortLLM = try await llmEngine.rewrite(
            prompts: shortPrompts,
            modelID: settings.omlxLLMModelID,
            omlxBaseURL: settings.omlxBaseURL
        )

        print(String(format: "Audio duration : %.2f s", shortDur))
        print("Raw ASR (\(shortASR.elapsedMs) ms): \(shortASR.text)")
        print("Polished (\(shortLLM.elapsedMs) ms | cached \(shortLLM.cachedPromptTokens)/\(shortLLM.cachedPromptTokens + shortLLM.promptTokens) | \(shortLLM.generationTokens) tok): \(shortLLM.text)")
        print("Total warm latency: \(shortASR.elapsedMs + shortLLM.elapsedMs) ms\n")

        // Case 1b: Consecutive same-app dictation (exercises full system-prompt KV-cache prefix hit)
        let followUpPrompts = PromptBuilder.buildRewritePrompts(
            rawTranscript: "嗯那个现在看一下有没有识别输入法，然后我觉得速度应该更快了。",
            context: codeCtx,
            dictionary: dictionary
        )
        let followUpLLM = try await llmEngine.rewrite(
            prompts: followUpPrompts,
            modelID: settings.omlxLLMModelID,
            omlxBaseURL: settings.omlxBaseURL
        )
        print("Case 1b (Same-App Prefix Cache Hit): \(followUpLLM.elapsedMs) ms | cached \(followUpLLM.cachedPromptTokens)/\(followUpLLM.cachedPromptTokens + followUpLLM.promptTokens) | \(followUpLLM.generationTokens) tok -> \(followUpLLM.text)\n")

        // --- Case 2: Long multi-sentence speech via SileroVAD streaming ---
        print("------------------------------------------------------------")
        print("Case 2: Long Multi-Pause Speech (SileroVAD Live Streaming)")
        print("------------------------------------------------------------")
        let s1 = try synthesize16kPCM(
            text: "嗯，我们今天下午主要同步三个事情，第一，本地语音识别已经切换到千问三模型。",
            voice: "Eddy (中文（中国大陆）)",
            in: tempDir,
            name: "seg1"
        )
        let s2 = try synthesize16kPCM(
            text: "第二，长语音现在接入了 SileroVAD，停顿的时候后台会自动分段转写。",
            voice: "Eddy (中文（中国大陆）)",
            in: tempDir,
            name: "seg2"
        )
        let s3 = try synthesize16kPCM(
            text: "第三，发布时间从周五，哦不对，提前到周四晚上八点前打包完成。",
            voice: "Eddy (中文（中国大陆）)",
            in: tempDir,
            name: "seg3"
        )
        let pause = Array(repeating: Float(0), count: Int(16_000 * 0.9)) // 900 ms natural pause
        let longSamples = pause + s1 + pause + s2 + pause + s3
        let longDur = Double(longSamples.count) / 16_000.0

        let docCtx = CapturedContext(
            bundleID: "md.obsidian",
            appName: "Obsidian",
            windowTitle: "Release Notes",
            scene: .document,
            customInstruction: "",
            selectedText: ""
        )
        let docAsrContext = PromptBuilder.buildASRContext(dictionary: dictionary, context: docCtx)

        try await asrEngine.beginStreamingSession(
            modelID: settings.omlxASRModelID,
            baseContext: docAsrContext,
            forcedLanguage: nil,
            omlxBaseURL: settings.omlxBaseURL
        )

        // Feed in 128 ms chunks (2048 samples) to mirror live microphone draining
        let step = 2048
        var midRecordingSegments = 0
        var idx = 0
        while idx < longSamples.count {
            let end = min(idx + step, longSamples.count)
            let slice = Array(longSamples[idx..<end])
            if let update = try await asrEngine.processStreamingSamples(slice) {
                midRecordingSegments = update.completedSegmentCount
            }
            idx = end
        }

        let tRelease = ContinuousClock.now
        let streamASR = try await asrEngine.finishStreamingSession(remainingSamples: [])
        let docPrompts = PromptBuilder.buildRewritePrompts(
            rawTranscript: streamASR.text,
            context: docCtx,
            dictionary: dictionary
        )
        let streamLLM = try await llmEngine.rewrite(
            prompts: docPrompts,
            modelID: settings.omlxLLMModelID,
            omlxBaseURL: settings.omlxBaseURL
        )
        let releaseToPasteMs = elapsedMs(since: tRelease)

        print(String(format: "Total audio duration       : %.2f s", longDur))
        print("Segments committed live    : \(midRecordingSegments) / \(streamASR.segmentCount)")
        print("Total background ASR time  : \(streamASR.elapsedMs) ms")
        print("Post-release tail ASR time : \(streamASR.tailElapsedMs) ms")
        print("LLM full-text polish time  : \(streamLLM.elapsedMs) ms (cached \(streamLLM.cachedPromptTokens)/\(streamLLM.cachedPromptTokens + streamLLM.promptTokens) | \(streamLLM.generationTokens) tok)")
        print("Perceived release->paste   : \(releaseToPasteMs) ms")
        print("Joined Raw ASR:\n\(streamASR.text)")
        print("Polished Output:\n\(streamLLM.text)\n")

        // --- Case 3: Selection Voice Edit ---
        print("------------------------------------------------------------")
        print("Case 3: Inline Selection Edit Mode")
        print("------------------------------------------------------------")
        let editCtx = CapturedContext(
            bundleID: "com.apple.mail",
            appName: "Mail",
            windowTitle: "Re: Architecture Review",
            scene: .email,
            customInstruction: "",
            selectedText: "Hi team, I will not be able to attend the Friday sync due to a scheduling conflict. Could we move it to Thursday afternoon instead?"
        )
        let editPrompts = PromptBuilder.buildRewritePrompts(
            rawTranscript: "帮我翻译成礼貌简洁的中文邮件",
            context: editCtx,
            dictionary: dictionary
        )
        let editLLM = try await llmEngine.rewrite(
            prompts: editPrompts,
            modelID: settings.omlxLLMModelID,
            omlxBaseURL: settings.omlxBaseURL
        )
        print("Edit LLM (\(editLLM.elapsedMs) ms | cached \(editLLM.cachedPromptTokens)/\(editLLM.cachedPromptTokens + editLLM.promptTokens) | \(editLLM.generationTokens) tok):\n\(editLLM.text)\n")
        print("============================================================")
    }

    private static func synthesize16kPCM(
        text: String,
        voice: String,
        in dir: URL,
        name: String
    ) throws -> [Float] {
        let aiffURL = dir.appendingPathComponent("\(name).aiff")
        let wavURL = dir.appendingPathComponent("\(name).wav")

        try runProcess("/usr/bin/say", arguments: ["-v", voice, "-o", aiffURL.path, text])
        try runProcess("/usr/bin/afconvert", arguments: [
            "-f", "WAVE",
            "-d", "LEF32@16000",
            "-c", "1",
            aiffURL.path,
            wavURL.path
        ])

        let audioFile = try AVAudioFile(forReading: wavURL)
        let frameCount = AVAudioFrameCount(audioFile.length)
        guard let buffer = AVAudioPCMBuffer(pcmFormat: audioFile.processingFormat, frameCapacity: frameCount) else {
            return []
        }
        try audioFile.read(into: buffer)
        guard let ptr = buffer.floatChannelData?[0] else { return [] }
        return Array(UnsafeBufferPointer(start: ptr, count: Int(buffer.frameLength)))
    }

    private static func runProcess(_ launchPath: String, arguments: [String]) throws {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: launchPath)
        proc.arguments = arguments
        try proc.run()
        proc.waitUntilExit()
        if proc.terminationStatus != 0 {
            throw NSError(
                domain: "BenchmarkRunner",
                code: Int(proc.terminationStatus),
                userInfo: [NSLocalizedDescriptionKey: "\(launchPath) exited with status \(proc.terminationStatus)"]
            )
        }
    }

    private static func flagValue(_ flag: String, in arguments: [String]) -> String? {
        guard let idx = arguments.firstIndex(of: flag), idx + 1 < arguments.count else { return nil }
        return arguments[idx + 1]
    }

    private static func elapsedMs(since start: ContinuousClock.Instant) -> Int {
        let d = start.duration(to: .now)
        return max(0, Int(d.components.seconds * 1000) + Int(d.components.attoseconds / 1_000_000_000_000_000))
    }
}
