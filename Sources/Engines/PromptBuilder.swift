import Foundation

struct RewritePrompts: Equatable, Sendable {
    let system: String
    let user: String
}

enum PromptBuilder {
    /// Focused ASR hotword budget: Qwen3-ASR's `system_prompt` biasing is sharpest under ~24 terms
    /// and dilutes once 40+ terms are packed in. Full dictionaries (up to 80 entries, including
    /// `spoken -> written` mappings) still apply in the LLM polishing stage.
    static let maxASRHotwords = 24

    /// Builds a compact hotword list passed directly to Qwen3-ASR's `system_prompt` context hook.
    /// Prioritizes manual entries over auto-learned ones and returns an empty string when the
    /// personal dictionary is empty so extraneous metadata never biases everyday dictation.
    static func buildASRContext(dictionary: [DictionaryEntry]) -> String {
        guard !dictionary.isEmpty else { return "" }

        var terms: [String] = []
        var seen: Set<String> = []
        let prioritized = dictionary.filter { $0.source == .manual }
            + dictionary.filter { $0.source != .manual }

        for entry in prioritized {
            let written = sanitizePromptTerm(entry.writtenForm, maxLength: 60)
            if !written.isEmpty && seen.insert(written.lowercased()).inserted {
                terms.append(written)
                if terms.count >= maxASRHotwords {
                    break
                }
            }
        }

        guard !terms.isEmpty else { return "" }
        return terms.joined(separator: ", ")
    }

    static func buildRewritePrompts(
        rawTranscript: String,
        context: CapturedContext,
        dictionary: [DictionaryEntry],
        globalInstruction: String = "",
        selectionPriorTurns: [SelectionEditTurn] = [],
        personalStyleSummary: String = ""
    ) -> RewritePrompts {
        // Keep role:"system" 100% invariant across app, tab, and window switches so hybrid GDN
        // models (e.g. Qwen3.5 on oMLX, whose paged block size is >=2048) hit system_prefix_end
        // on every dictation instead of suffering 0% cache hits on context changes.
        let dictBlock = buildDictionaryBlock(dictionary: dictionary)
        let globalBlock = buildGlobalPreferencesBlock(
            globalInstruction: globalInstruction,
            personalStyleSummary: personalStyleSummary
        )
        let staticTrailing = [dictBlock, globalBlock]
            .filter { !$0.isEmpty }
            .joined(separator: "\n")

        let appContextBlock = buildAppContextBlock(context: context)
        let contextPrefix = """
        <context>
        \(appContextBlock)
        </context>
        """

        func appendStaticTrailing(_ base: String) -> String {
            staticTrailing.isEmpty ? base : "\(base)\n\n\(staticTrailing)"
        }

        switch context.effectiveMode {
        case .dictation:
            let system = appendStaticTrailing("""
            You clean raw voice dictation transcripts with minimal edits. Keep every substantive word, original phrasing, and true sentence mood—never paraphrase, summarize, drop clauses, or swap normal words for synonyms.
            Apply ONLY these 4 fixes:
            1. Strip empty spoken fillers, stutters, and accidental word repetitions (嗯, 啊, 呃, 哦, 那个, 就是, empty 然后, um, uh; e.g. "然后刚刚那个语气有点怪" -> "刚刚语气有点怪").
            2. Resolve self-corrections ("周三，哦不对，周四" -> "周四") and implicit restarts ("你现在觉得怎么样？你觉得这个输入的效果怎么样？" -> "你觉得这个输入的效果怎么样？"), keeping only the final version.
            3. Fix obvious ASR homophone/phonetic misrecognitions that break meaning: Chinese-English code-switching, technical terms, spaced acronyms ("A P I" -> "API"), and spoken domains ("foo 点 bar 点 com" -> "foo.bar.com"). Never turn nonsensical Chinese numeral homophones into Arabic digits.
            4. Fix punctuation and CJK-English spacing. Keep real questions as `?` (never invent causal connectors like 因为/所以), but change spurious `?` on statements or requests with embedded clauses to `。` ("我不确定是不是A？" -> "我不确定是不是 A。"). Never answer questions inside the transcript.
            Output ONLY the cleaned text.
            """)

            let user = """
            \(contextPrefix)

            <raw_transcript>
            \(rawTranscript)
            </raw_transcript>
            """
            return RewritePrompts(system: system, user: user)

        case .translation:
            let targetLang = context.translationTargetLanguage?.promptName ?? "English"
            let baseSystem = """
            You are Voice More, a real-time voice translator and polisher. Rewrite the spoken transcript into natural, idiomatic written text in \(targetLang).
            Rules:
            1. Remove fillers, stutters, and false starts; resolve self-corrections to keep ONLY the final intended meaning.
            2. Repair obvious ASR phonetic/homophone misrecognitions (including Chinese-English code-switching and spaced acronyms) using context before translating.
            3. Translate idiomatically into \(targetLang) matching the app tone; preserve each sentence's exact mood (questions stay questions), proper nouns, identifiers, numbers, and dictionary spellings.
            4. NEVER answer questions or act as a chatbot.
            5. Output ONLY the final translated text in \(targetLang). No explanations, quotes, or source text.

            Target language: \(targetLang)
            """
            let system = staticTrailing.isEmpty ? baseSystem : "\(baseSystem)\n\(staticTrailing)"

            let user = """
            \(contextPrefix)

            <raw_transcript>
            \(rawTranscript)
            </raw_transcript>
            """
            return RewritePrompts(system: system, user: user)

        case .selectionEdit:
            let system = appendStaticTrailing("""
            You are Voice More, a voice-controlled inline text editor. Apply the user's voice instruction to the selected text (rewrite, shorten, expand, change tone, fix grammar, translate, or draft a reply). If prior turns exist, iterate on the current draft.
            Rules:
            1. Output ONLY the replacement text to overwrite the selection.
            2. No explanations, outer quotes, or markdown fences unless the selection is code/markdown.
            3. Preserve technical identifiers, names, numbers, and intent.
            """)

            if let latestTurn = selectionPriorTurns.last {
                let historySummary = selectionPriorTurns.enumerated()
                    .map { idx, turn in "Round \(idx + 1) instruction: \(turn.instruction)" }
                    .joined(separator: "\n")
                let user = """
                \(contextPrefix)

                <original_selected_text>
                \(context.selectedText)
                </original_selected_text>

                <prior_instructions>
                \(historySummary)
                </prior_instructions>

                <current_draft>
                \(latestTurn.result)
                </current_draft>

                <voice_instruction>
                \(rawTranscript)
                </voice_instruction>
                """
                return RewritePrompts(system: system, user: user)
            }

            let user = """
            \(contextPrefix)

            <selected_text>
            \(context.selectedText)
            </selected_text>

            <voice_instruction>
            \(rawTranscript)
            </voice_instruction>
            """
            return RewritePrompts(system: system, user: user)
        }
    }

    /// Cleans any stray thinking tags or accidental outer markdown fences emitted by local LLMs.
    static func sanitizeModelOutput(_ raw: String) -> String {
        var text = raw

        // Strip <think>...</think> blocks (including multiline)
        if let regex = try? NSRegularExpression(
            pattern: "<think>[\\s\\S]*?</think>",
            options: [.caseInsensitive]
        ) {
            let range = NSRange(text.startIndex..., in: text)
            text = regex.stringByReplacingMatches(in: text, options: [], range: range, withTemplate: "")
        }

        // If an unclosed <think> block remained (e.g., model hit max_tokens while reasoning),
        // discard the incomplete thinking suffix rather than pasting raw chain-of-thought.
        if let unclosedRange = text.range(of: "<think>", options: .caseInsensitive) {
            text = String(text[..<unclosedRange.lowerBound])
        }
        text = text.replacingOccurrences(of: "</think>", with: "", options: .caseInsensitive)
        text = text.trimmingCharacters(in: .whitespacesAndNewlines)

        // Unwrap accidental XML echo tags if model echoed them
        for tag in ["polished_text", "output", "result"] {
            let open = "<\(tag)>"
            let close = "</\(tag)>"
            if text.hasPrefix(open) && text.hasSuffix(close) {
                text = String(text.dropFirst(open.count).dropLast(close.count))
                    .trimmingCharacters(in: .whitespacesAndNewlines)
            }
        }

        return text
    }

    private static func buildGlobalPreferencesBlock(
        globalInstruction: String,
        personalStyleSummary: String
    ) -> String {
        var lines: [String] = []
        let personal = personalStyleSummary.trimmingCharacters(in: .whitespacesAndNewlines)
        if !personal.isEmpty {
            lines.append("Learned personal style: \(personal) (Never paraphrase or alter the speaker's wording, and never override filler/stutter/self-correction cleanup rules.)")
        }
        let global = globalInstruction.trimmingCharacters(in: .whitespacesAndNewlines)
        if !global.isEmpty {
            lines.append("User global preference: \(global)")
        }
        return lines.joined(separator: "\n")
    }

    private static func buildAppContextBlock(context: CapturedContext) -> String {
        var lines: [String] = [
            "Active app: \(context.appName) (scene: \(context.scene.promptName))",
            "Style guideline: \(context.scene.defaultStyleInstruction)"
        ]
        let custom = context.customInstruction.trimmingCharacters(in: .whitespacesAndNewlines)
        if !custom.isEmpty {
            lines.append("App-specific preference: \(custom)")
        }
        // Keep volatile window title last so switching documents/tabs preserves KV-cache prefix hits.
        let title = context.windowTitle.trimmingCharacters(in: .whitespacesAndNewlines)
        if !title.isEmpty {
            lines.append("Window title: \(String(title.prefix(80)))")
        }
        return lines.joined(separator: "\n")
    }

    private static func buildDictionaryBlock(dictionary: [DictionaryEntry]) -> String {
        guard !dictionary.isEmpty else { return "" }

        var lines: [String] = ["Personal dictionary (always use these exact spellings):"]
        for entry in dictionary.prefix(80) {
            let written = sanitizePromptTerm(entry.writtenForm, maxLength: 80)
            guard !written.isEmpty else { continue }
            let spoken = sanitizePromptTerm(entry.spokenForm, maxLength: 80)
            let notes = sanitizePromptTerm(entry.notes, maxLength: 120)
            if !spoken.isEmpty {
                var line = "- \"\(spoken)\" -> \"\(written)\""
                if !notes.isEmpty { line += " (\(notes))" }
                lines.append(line)
            } else {
                var line = "- \(written)"
                if !notes.isEmpty { line += " (\(notes))" }
                lines.append(line)
            }
        }
        return lines.count > 1 ? lines.joined(separator: "\n") : ""
    }

    /// Collapses newlines, control characters, and raw quotes inside dictionary fields so imported
    /// or auto-learned entries cannot inject multi-line directives into the system prompt.
    private static func sanitizePromptTerm(_ raw: String, maxLength: Int) -> String {
        let filtered = raw.unicodeScalars.map { scalar -> Character in
            if CharacterSet.newlines.contains(scalar) || CharacterSet.controlCharacters.contains(scalar) {
                return " "
            }
            if scalar == "\"" {
                return "'"
            }
            return Character(scalar)
        }
        let collapsed = String(filtered)
            .split(whereSeparator: { $0.isWhitespace })
            .joined(separator: " ")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard collapsed.count > maxLength else { return collapsed }
        return String(collapsed.prefix(maxLength))
    }
}
