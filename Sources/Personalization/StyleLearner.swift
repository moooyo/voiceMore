import Foundation

struct PersonalStyleProfile: Codable, Equatable, Sendable {
    var analyzedRecordCount: Int = 0
    var lastDistilledRecordCount: Int = 0
    var lastDistilledHistoryID: Int64 = 0
    var lastUpdatedAt: Date? = nil
    /// 0.0 (casual) ... 1.0 (formal)
    var formalityScore: Double = 0.5
    /// 0.0 (detailed) ... 1.0 (concise)
    var concisenessScore: Double = 0.5
    /// 0.0 ... 1.0 progress indicating how strongly personalized the style model is.
    var matchProgress: Double = 0.0
    /// Concise, abstract English style directive injected into the local LLM rewrite prompt (never stores verbatim messages).
    var styleSummary: String = ""
    /// Optional UI-language explanation displayed in Writing Style › My Habits.
    var localizedSummary: String = ""
    /// Short abstract trait labels displayed in the Personalization Match Report.
    var traits: [String] = []
    /// Counts per WritingScene rawValue.
    var sceneCounts: [String: Int] = [:]

    private static let defaultsKey = "VoiceMore.PersonalStyleProfile.v1"

    init(
        analyzedRecordCount: Int = 0,
        lastDistilledRecordCount: Int = 0,
        lastDistilledHistoryID: Int64 = 0,
        lastUpdatedAt: Date? = nil,
        formalityScore: Double = 0.5,
        concisenessScore: Double = 0.5,
        matchProgress: Double = 0.0,
        styleSummary: String = "",
        localizedSummary: String = "",
        traits: [String] = [],
        sceneCounts: [String: Int] = [:]
    ) {
        self.analyzedRecordCount = analyzedRecordCount
        self.lastDistilledRecordCount = lastDistilledRecordCount
        self.lastDistilledHistoryID = lastDistilledHistoryID
        self.lastUpdatedAt = lastUpdatedAt
        self.formalityScore = formalityScore
        self.concisenessScore = concisenessScore
        self.matchProgress = matchProgress
        self.styleSummary = styleSummary
        self.localizedSummary = localizedSummary
        self.traits = traits
        self.sceneCounts = sceneCounts
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        analyzedRecordCount = try c.decodeIfPresent(Int.self, forKey: .analyzedRecordCount) ?? 0
        lastDistilledRecordCount = try c.decodeIfPresent(Int.self, forKey: .lastDistilledRecordCount) ?? 0
        lastDistilledHistoryID = try c.decodeIfPresent(Int64.self, forKey: .lastDistilledHistoryID) ?? 0
        lastUpdatedAt = try c.decodeIfPresent(Date.self, forKey: .lastUpdatedAt)
        formalityScore = try c.decodeIfPresent(Double.self, forKey: .formalityScore) ?? 0.5
        concisenessScore = try c.decodeIfPresent(Double.self, forKey: .concisenessScore) ?? 0.5
        matchProgress = try c.decodeIfPresent(Double.self, forKey: .matchProgress) ?? 0.0
        styleSummary = try c.decodeIfPresent(String.self, forKey: .styleSummary) ?? ""
        localizedSummary = try c.decodeIfPresent(String.self, forKey: .localizedSummary) ?? ""
        traits = try c.decodeIfPresent([String].self, forKey: .traits) ?? []
        sceneCounts = try c.decodeIfPresent([String: Int].self, forKey: .sceneCounts) ?? [:]
    }

    static func load() -> PersonalStyleProfile {
        guard let data = UserDefaults.standard.data(forKey: defaultsKey),
              let decoded = try? JSONDecoder().decode(PersonalStyleProfile.self, from: data) else {
            return PersonalStyleProfile()
        }
        return decoded
    }

    func save() {
        if let data = try? JSONEncoder().encode(self) {
            UserDefaults.standard.set(data, forKey: Self.defaultsKey)
        }
    }

    static func clear() {
        UserDefaults.standard.removeObject(forKey: defaultsKey)
    }

    var matchPercentage: Int {
        Int((min(max(matchProgress, 0), 1) * 100).rounded())
    }
}

/// Computes abstract writing-style metrics locally and periodically distills a concise
/// non-personal style directive using the local MLX LLM.
enum StyleLearner {
    static let autoDistillInterval = 20

    struct DistilledStylePayload: Decodable {
        let formality: Double?
        let conciseness: Double?
        let summary: String?
        let summary_ui: String?
        let traits: [String]?
    }

    /// Fast, zero-cost statistical analysis from local history records (works even before LLM distillation).
    static func analyzeBaseline(
        records: [DictationRecord],
        existing: PersonalStyleProfile,
        overrides: [AppStyleRule]
    ) -> PersonalStyleProfile {
        let dictationRecords = records.filter { $0.mode == .dictation && !$0.finalText.isEmpty }
        var profile = existing
        profile.analyzedRecordCount = dictationRecords.count

        var sceneCounts: [String: Int] = [:]
        var totalChars = 0
        var politeHits = 0
        var casualHits = 0
        var mixedZHENCount = 0

        let politeCJKMarkers = ["请", "谢谢", "感谢", "麻烦", "您好"]
        let politeASCIIWords: Set<String> = ["please", "thank", "thanks", "regards", "sincerely"]
        let politeASCIIPhrases = ["would you"]
        let casualCJKMarkers = ["哈哈", "嗯", "好的", "行吧", "行啊", "行呀", "没问题"]
        let casualASCIIWords: Set<String> = ["ok", "okay", "yeah", "hey", "cool", "yep", "nope"]

        for rec in dictationRecords {
            let scene = SceneClassifier.classify(
                bundleID: rec.bundleID,
                windowTitle: "",
                overrides: overrides
            ).scene
            sceneCounts[scene.rawValue, default: 0] += 1

            let text = rec.finalText
            totalChars += text.count
            let lower = text.lowercased()
            let asciiWords = extractASCIIWords(from: lower)

            let isPolite = politeCJKMarkers.contains(where: { text.contains($0) })
                || !asciiWords.isDisjoint(with: politeASCIIWords)
                || politeASCIIPhrases.contains(where: { lower.contains($0) })
            if isPolite { politeHits += 1 }

            let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
            let isStandaloneXing = trimmed == "行" || trimmed == "行。" || trimmed == "行！"
            let isCasual = casualCJKMarkers.contains(where: { text.contains($0) })
                || isStandaloneXing
                || !asciiWords.isDisjoint(with: casualASCIIWords)
            if isCasual { casualHits += 1 }
            if hasCJK(text) && hasASCIIWord(text) { mixedZHENCount += 1 }
        }

        profile.sceneCounts = sceneCounts

        let count = max(dictationRecords.count, 1)
        let avgChars = Double(totalChars) / Double(count)

        // Conciseness: short messages (~25 chars) -> ~0.85, longer paragraphs (~140+ chars) -> ~0.25
        let baselineConcise = min(max(1.0 - (avgChars - 20.0) / 140.0, 0.15), 0.92)
        // Formality: blend email/doc share + polite vs casual markers
        let formalScenes = (sceneCounts[WritingScene.email.rawValue] ?? 0) + (sceneCounts[WritingScene.document.rawValue] ?? 0)
        let sceneRatio = Double(formalScenes) / Double(count)
        let markerBias = Double(politeHits - casualHits) / Double(count) * 0.25
        let baselineFormal = min(max(0.35 + sceneRatio * 0.45 + markerBias, 0.15), 0.90)

        if profile.styleSummary.isEmpty {
            profile.concisenessScore = baselineConcise
            profile.formalityScore = baselineFormal
            var inferredTraits: [String] = []
            if baselineConcise >= 0.62 {
                inferredTraits.append("Concise & direct")
            } else if baselineConcise <= 0.38 {
                inferredTraits.append("Detailed & structured")
            } else {
                inferredTraits.append("Balanced detail")
            }
            if baselineFormal >= 0.60 {
                inferredTraits.append("Polite & professional")
            } else if baselineFormal <= 0.40 {
                inferredTraits.append("Conversational & casual")
            }
            if Double(mixedZHENCount) / Double(count) >= 0.20 {
                inferredTraits.append("Natural ZH/EN technical mix")
            }
            profile.traits = inferredTraits
        }

        // Progress climbs steadily to 85% from volume (60 records) + 15% when LLM summary is distilled.
        let volumePart = min(Double(dictationRecords.count) / 60.0, 1.0) * 0.85
        let llmPart = profile.styleSummary.isEmpty ? 0.0 : 0.15
        profile.matchProgress = dictationRecords.isEmpty ? 0.0 : min(volumePart + llmPart, 1.0)
        return profile
    }

    /// Maps built-in English style trait labels to localized display text for the active UI language.
    static func localizedTrait(_ trait: String) -> String {
        switch trait {
        case "Concise & direct": String(localized: "Concise & direct")
        case "Detailed & structured": String(localized: "Detailed & structured")
        case "Balanced detail": String(localized: "Balanced detail")
        case "Polite & professional": String(localized: "Polite & professional")
        case "Conversational & casual": String(localized: "Conversational & casual")
        case "Natural ZH/EN technical mix", "Natural ZH/EN tech mix":
            String(localized: "Natural ZH/EN technical mix")
        default: trait
        }
    }

    static func shouldTriggerAutoDistillation(
        totalDictations: Int,
        lastAnalyzedCount: Int
    ) -> Bool {
        guard totalDictations >= 5 else { return false }
        if lastAnalyzedCount == 0 && totalDictations >= 5 { return true }
        return (totalDictations - lastAnalyzedCount) >= autoDistillInterval
    }

    static func shouldTriggerAutoDistillation(
        newDictationsSinceLastDistill: Int,
        totalAvailableDictations: Int,
        hasDistilledBefore: Bool
    ) -> Bool {
        guard totalAvailableDictations >= 5 else { return false }
        if !hasDistilledBefore { return true }
        return newDictationsSinceLastDistill >= autoDistillInterval
    }

    static func buildDistillationPrompts(samples: [String]) -> RewritePrompts {
        let clipped = samples.prefix(24).enumerated().map { idx, text in
            "\(idx + 1). \(String(text.prefix(180)))"
        }.joined(separator: "\n")

        let preferredLang = Locale.preferredLanguages.first ?? "en"
        let uiLanguageName = preferredLang.lowercased().hasPrefix("zh") ? "Simplified Chinese" : "English"

        let system = """
        You analyze abstract writing style preferences from a user's recent polished dictations.
        Privacy rule: NEVER include names, projects, dates, personal facts, or verbatim quotes from the samples.
        Quality rule: NEVER recommend or describe speaking defects (fast speech, filler words, vocal stutters, repetitions, fragmented sentences, high redundancy) in summary, summary_ui, or traits.
        Extract ONLY target written-style preferences (formality, conciseness, punctuation habits, tone, ZH/EN technical code-switching). Write `summary` as a short imperative writing-style directive (e.g. "Use clear, conversational Chinese with natural English technical terms."), NOT a critique of how the user speaks.
        Respond with strict JSON only:
        {"formality": 0.0-1.0, "conciseness": 0.0-1.0, "summary": "one short imperative English writing-style directive under 25 words", "summary_ui": "one concise positive user-facing sentence in \(uiLanguageName) describing target written style", "traits": ["3 short positive written-style trait labels in \(uiLanguageName)"]}
        """

        let user = """
        <recent_samples>
        \(clipped)
        </recent_samples>
        """
        return RewritePrompts(system: system, user: user)
    }

    static func parseDistilledJSON(_ rawOutput: String, into existing: PersonalStyleProfile) -> PersonalStyleProfile? {
        let cleaned = PromptBuilder.sanitizeModelOutput(rawOutput)
        guard let start = cleaned.firstIndex(of: "{"),
              let end = cleaned.lastIndex(of: "}"),
              start < end else {
            return nil
        }
        let jsonSlice = String(cleaned[start...end])
        guard let data = jsonSlice.data(using: .utf8),
              let payload = try? JSONDecoder().decode(DistilledStylePayload.self, from: data) else {
            return nil
        }

        var updated = existing
        if let f = payload.formality {
            updated.formalityScore = min(max(f, 0.0), 1.0)
        }
        if let c = payload.conciseness {
            updated.concisenessScore = min(max(c, 0.0), 1.0)
        }
        if let summary = payload.summary?.trimmingCharacters(in: .whitespacesAndNewlines), !summary.isEmpty {
            updated.styleSummary = String(summary.prefix(220))
        }
        if let uiSummary = payload.summary_ui?.trimmingCharacters(in: .whitespacesAndNewlines), !uiSummary.isEmpty {
            updated.localizedSummary = String(uiSummary.prefix(220))
        }
        if let traits = payload.traits?.map({ $0.trimmingCharacters(in: .whitespacesAndNewlines) }).filter({ !$0.isEmpty }),
           !traits.isEmpty {
            updated.traits = Array(traits.prefix(5))
        }
        updated.lastUpdatedAt = Date()
        let volumePart = min(Double(updated.analyzedRecordCount) / 60.0, 1.0) * 0.85
        updated.matchProgress = min(volumePart + (updated.styleSummary.isEmpty ? 0.0 : 0.15), 1.0)
        return updated
    }

    private static func hasCJK(_ text: String) -> Bool {
        text.unicodeScalars.contains { (0x4E00...0x9FFF).contains($0.value) }
    }

    private static func hasASCIIWord(_ text: String) -> Bool {
        text.unicodeScalars.contains { $0.isASCII && CharacterSet.letters.contains($0) }
    }

    /// Splits ASCII words along non-letter boundaries so `"hey"` never matches `"they"` and `"ok"` never matches `"look"`.
    private static func extractASCIIWords(from lowercased: String) -> Set<String> {
        var words: Set<String> = []
        var current = ""
        for scalar in lowercased.unicodeScalars {
            if scalar.isASCII && CharacterSet.letters.contains(scalar) {
                current.unicodeScalars.append(scalar)
            } else if !current.isEmpty {
                words.insert(current)
                current.removeAll(keepingCapacity: true)
            }
        }
        if !current.isEmpty {
            words.insert(current)
        }
        return words
    }
}
