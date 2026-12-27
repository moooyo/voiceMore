# Voice More

A native macOS AI voice dictation app built with Swift, SwiftUI Liquid Glass, and Apple Silicon MLX (running built-in on-device models or connecting to your oMLX server).

## Highlights

- **On-device MLX or oMLX server**: Run speech recognition and LLM polishing locally on Apple Silicon via built-in MLX models or reuse models served by oMLX (with explicit warning whenever a non-localhost server address is configured).
- **Left Fn (Globe) push-to-talk**:
  - Hold **Left Fn** to speak, release to polish and insert at cursor.
  - Double-tap **Left Fn** to lock hands-free continuous dictation; tap again to commit.
  - Automatic combo-key guard (`Fn + Delete`, `Fn + Arrows`, `Fn + F1–F12`) and `Esc` to cancel.
- **Two-stage local MLX pipeline (Quality-first defaults)**:
  - **ASR**: `mlx-community/Qwen3-ASR-1.7B-8bit` (30 languages + 22 Chinese dialects, auto ZH/EN detection, personal vocabulary context injection).
  - **Rewrite LLM**: `mlx-community/Qwen3-8B-4bit` (non-thinking mode for high-accuracy filler removal, self-correction resolution, and formatting; `Qwen3-4B` also available for lower latency).
- **App-aware tone & inline selection editing**:
  - Detects the active app (`Chat`, `Email`, `Code`, `Docs`, `General`) with customizable per-app rules.
  - Select text in any app, hold Left Fn, and speak an editing instruction (e.g. shorten, translate, adjust tone) to replace it inline.
- **Personal dictionary & local history**: Stored locally in SQLite (`~/Library/Application Support/VoiceMore/voicemore.sqlite`).
- **Clipboard-friendly insertion**: Uses transient pasteboard markers (`org.nspasteboard.TransientType`) and restores your previous clipboard automatically.

## Build & Install

Requires Apple Silicon Mac, macOS 26+, Xcode (with Metal Toolchain), `xcodegen`, and a local `Apple Development` signing certificate so macOS TCC permissions persist across rebuilds.

```bash
./scripts/build.sh Release
open "/Applications/Voice More.app"
```

Run unit tests:

```bash
./scripts/test.sh
```

Run local MLX end-to-end latency benchmark:

```bash
"/Applications/Voice More.app/Contents/MacOS/Voice More" --benchmark
```

## Permissions Setup

Grant three permissions in System Settings → Privacy & Security:

1. **Microphone**
2. **Accessibility**
3. **Input Monitoring**

For the best **Left Fn (Globe)** experience, set **System Settings → Keyboard → Press 🌐 key to → Do Nothing**.
