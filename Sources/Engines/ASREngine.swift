import Foundation
import MLX
import MLXAudioCore
import MLXAudioSTT

struct ASRResult: Sendable {
    let text: String
    let language: String?
    let elapsedMs: Int
}

actor LocalASREngine {
    private enum LoadedModel {
        case qwen3(Qwen3ASRModel)
        case glm(GLMASRModel)
    }

    private var loadedID: String?
    private var model: LoadedModel?

    var currentModelID: String? { loadedID }
    var isLoaded: Bool { model != nil }

    func load(modelID: String) async throws {
        if loadedID == modelID, model != nil {
            return
        }

        unload()

        if modelID.lowercased().contains("glm-asr") {
            let loaded = try await GLMASRModel.fromPretrained(modelID)
            self.model = .glm(loaded)
        } else {
            let loaded = try await Qwen3ASRModel.fromPretrained(modelID)
            self.model = .qwen3(loaded)
        }
        self.loadedID = modelID
    }

    func unload() {
        model = nil
        loadedID = nil
        MLX.Memory.clearCache()
    }

    func transcribe(
        samples: [Float],
        modelID: String,
        context: String,
        forcedLanguage: String?
    ) async throws -> ASRResult {
        try await load(modelID: modelID)
        guard let model else {
            return ASRResult(text: "", language: nil, elapsedMs: 0)
        }

        let start = ContinuousClock.now
        let audioArray = MLXArray(samples)
        let normalizedLanguage = forcedLanguage?
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let langParam = (normalizedLanguage?.isEmpty == false) ? normalizedLanguage : nil

        let output: STTOutput
        switch model {
        case .qwen3(let qwen):
            output = qwen.generate(
                audio: audioArray,
                maxTokens: 2048,
                temperature: 0.0,
                context: context,
                language: langParam
            )
        case .glm(let glm):
            output = glm.generate(audio: audioArray)
        }

        let duration = start.duration(to: .now)
        let ms = Int(duration.components.seconds * 1000) + Int(duration.components.attoseconds / 1_000_000_000_000_000)

        return ASRResult(
            text: output.text.trimmingCharacters(in: .whitespacesAndNewlines),
            language: output.language,
            elapsedMs: max(ms, 0)
        )
    }
}
