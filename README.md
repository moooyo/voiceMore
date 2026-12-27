# Voice More

A native macOS AI voice dictation app built with Swift, SwiftUI Liquid Glass, bundled CPU SileroVAD, and oMLX.

## Highlights

- **Powered by oMLX**: Connects directly to your local (or configured) oMLX server for speech recognition and LLM polishing with zero in-process MLX memory overhead (with an explicit warning whenever a non-localhost server address is configured).
- **Bundled CPU SileroVAD**: Runs 16 kHz SileroVAD natively on CPU via Apple Accelerate for instant live speech segmentation and silence detection without GPU contention or external downloads.
- **Left Fn (Globe) push-to-talk**:
  - Hold **Left Fn** to speak, release to polish and insert at cursor.
  - Double-tap **Left Fn** to lock hands-free continuous dictation; tap again to commit.
  - Automatic combo-key guard (`Fn + Delete`, `Fn + Arrows`, `Fn + F1–F12`) and `Esc` to cancel.
- **Two-stage dictation pipeline**:
  - **ASR**: Configurable oMLX speech-to-text model (default `mlx-community--Qwen3-ASR-1.7B-8bit`) with personal vocabulary context injection and live type-as-you-speak cursor drafts.
  - **Rewrite LLM**: Configurable oMLX chat model (default `Qwen3.5-4B-8bit`) for filler removal, self-correction resolution, translation, and inline selection editing.
- **App-aware tone & inline selection editing**:
  - Detects the active app (`Chat`, `Email`, `Code`, `Docs`, `General`) with customizable per-app rules.
  - Select text in any app, hold Left Fn, and speak an editing instruction (e.g. shorten, translate, adjust tone) to replace it inline.
- **Personal dictionary & local history**: Stored locally in SQLite (`~/Library/Application Support/VoiceMore/voicemore.sqlite`).
- **Clipboard-friendly insertion**: Uses transient pasteboard markers (`org.nspasteboard.TransientType`) and restores your previous clipboard automatically.

## Build & Install

Requires macOS 26+, Xcode, `xcodegen`, a local `Apple Development` signing certificate so macOS TCC permissions persist across rebuilds, and a running oMLX server (default `http://127.0.0.1:8000`).

```bash
./scripts/build.sh Release
open "/Applications/Voice More.app"
```

Run unit tests:

```bash
./scripts/test.sh
```

Run headless oMLX end-to-end latency benchmark:

```bash
"/Applications/Voice More.app/Contents/MacOS/Voice More" --benchmark
```

## Permissions Setup

Grant three permissions in System Settings → Privacy & Security:

1. **Microphone**
2. **Accessibility**
3. **Input Monitoring**

For the best **Left Fn (Globe)** experience, set **System Settings → Keyboard → Press 🌐 key to → Do Nothing**.
