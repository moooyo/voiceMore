# Voice More Project Guidelines

## Code Signing & Installation

- **Always sign with the local `Apple Development` certificate** (`CODE_SIGN_IDENTITY: "Apple Development"`, `DEVELOPMENT_TEAM: F7RUXB86VY` in `project.yml`).
- **Never fall back to ad-hoc signing (`"-"`)**: ad-hoc signatures bind macOS TCC permissions (Accessibility, Input Monitoring, Microphone) to a per-build `cdhash`, forcing the user to re-grant permissions after every rebuild.
- **Single install location**: `./scripts/build.sh` installs directly to `/Applications/Voice More.app`, and both `build.sh` and `test.sh` unregister and remove duplicate `.app` bundles under `DerivedData/Build/Products/` and `build/` so Spotlight, LaunchServices, and TCC only track one app bundle.

## Build, Test, and Benchmark

- Requires Xcode (`DEVELOPER_DIR=/Applications/Xcode.app/Contents/Developer`) and `xcodegen`. No external SwiftPM packages or Metal Toolchain are required.
- Regenerate & build Release + install to `/Applications`: `./scripts/build.sh Release`
- Run unit tests: `./scripts/test.sh`
- Run headless oMLX benchmark (Bundled CPU SileroVAD + oMLX ASR + oMLX LLM): `"/Applications/Voice More.app/Contents/MacOS/Voice More" --benchmark`
