# Sottovoce Cross-Platform Backend & Windows Native PC Client Plan

## 1. Goals & Scope

Extend Sottovoce from a macOS Apple Silicon-only app (`Rust + mlx-rs` + SwiftUI menu bar app) to a **cross-platform, dual-track** speech recognition system:

1. **CLI / Server Track (macOS, Linux, Windows)**:
   - Full backward compatibility: invoking `sottovoce` with no subcommand and existing flags (`--host`, `--port`, `--model`, `--preview-model`, `--language`, `--quant`, `--hotwords`, `--polish-config`, `--ffmpeg`, `--exit-with-parent`, `SOTTOVOCE_*` env vars) behaves identically to v0.2.0.
   - 100% HTTP API compatibility: `/health` (additive optional metadata only), `/v1/models`, `/v1/audio/transcriptions`, `/v1/chat/completions`, `/v1/polish`, `/v1/polish/status`, loopback-exempt bearer auth, and FastAPI `{"detail": ...}` error shape.
   - Clean, restrained CLI subcommands: `serve`, `start`, `stop`, `restart`, `status`, `health`, `transcribe`, `models` (`list` / `download`), `hotwords` (`path` / `show` / `add`), and `service` (`install` / `uninstall` / `status` for `systemd --user` on Linux, `LaunchAgent` on macOS, Scheduled Task on Windows).
2. **Desktop PC Track (macOS & Windows only; Linux is CLI/Server only)**:
   - **macOS**: Keep `app/` untouched in behavior (zero regression on Apple Silicon MLX, Sparkle updates, TCC signing, and LaunchAgent adoption).
   - **Windows**: Add a native Windows 11 desktop dictation app (`windows/`) matching `app/`'s core experience: tray icon, global push-to-talk / tap-to-toggle hotkey, WASAPI 16 kHz mono recording, floating capsule HUD, text insertion/paste, Settings window, First-Run Welcome window, Local bundled server + Remote LAN/Tailscale server dual mode, model downloader, hotwords & smart-summary polish config, auto-start (`HKCU\...\Run`), and build/package/install scripts.

---

## 2. Empirical Technical Decisions

### Decision A: Cross-Platform Rust Inference Backend

| Option | Weight Availability (`Qwen3-ASR` + `SenseVoice`) | Platform & Hardware | Runtime / Binary Footprint | Verdict |
|---|---|---|---|---|
| **MLX (`mlx-rs 0.32`)** | `mlx-community/Qwen3-ASR-*-8bit`, `mlx-community/SenseVoiceSmall` | macOS Apple Silicon only (core MLX has no native Windows support; `mlx-rs` is macOS-first) | Single binary + `mlx.metallib` | **Keep as default on `macos/aarch64`** (zero regression, bit-exact parity) |
| **Candle (`candle-core 0.11.1` + `candle-nn 0.11.1`)** | **Directly loads official Hugging Face safetensors**: `Qwen/Qwen3-ASR-0.6B` (1.88 GB), `Qwen/Qwen3-ASR-1.7B` (4.70 GB), `mlx-community/SenseVoiceSmall` (0.94 GB F32 safetensors). Full hotword/system-prompt/language/prefix-KV-cache parity. | Linux & Windows CPU (pure Rust `gemm` SIMD AVX2/AVX-512/NEON) + optional NVIDIA CUDA (`candle-cuda` feature) | Pure static Rust binary (~15–20 MB) on CPU with **zero external DLLs**; optional `candle-cuda` build for NVIDIA workstations/servers | **Selected for Windows & Linux** |
| **ONNX Runtime (`ort 2.0.0-rc.15`)** | No official Qwen ONNX export. Community repos are fragmented (`andrewleech/qwen3-asr-1.7b-onnx` is 21.6 GB mixed files with split `decoder_init`/`decoder_step`; `sherpa-onnx` int8 1.7B has dynamic-quant breakdown issues and divergent graph schemas) | CPU, CUDA, DirectML | Requires shipping `onnxruntime.dll` + provider DLLs (~100–400 MB) and custom split-graph KV cache orchestration | **Rejected** (unstable 3rd-party weight formats, heavy DLL baggage, hotword/prefix-KV mismatch) |

**Critical empirical finding on `candle-core 0.11.1` + CUDA (`crates.io` verified)**:
- `candle-core 0.11.1`'s `cuda` feature depends on `cudarc 0.19.10` with `dynamic-linking` (not `dynamic-loading`). A Windows binary built with `candle-cuda` links `cublas64_*.dll` / `cudart64_*.dll` at OS loader time and will fail to launch on machines without CUDA Toolkit installed.
- Therefore:
  - **Default Windows & Linux binary** compiles with `candle` (pure Rust CPU, zero external DLLs — never crashes on startup on any PC).
  - **Remote mode on Windows** never starts `sottovoce-server.exe`, so non-GPU Windows PCs connecting to a remote Mac/Linux Sottovoce server work out of the box with zero downloads.
  - **Local CPU mode on Windows & Linux** defaults to `Qwen/Qwen3-ASR-0.6B` with optional load-time GGML quantization (`Q8_0` / `Q4_K` via `candle_core::quantized::QTensor`, default `q8_0` on CPU to halve memory and speed up autoregressive decoding) and skips SenseVoice preview unless enabled.
  - **CUDA binary** is built via `--features candle-cuda` (e.g., on Linux GPU servers or Windows NVIDIA machines with CUDA Toolkit) and supports `--device auto|cuda|cpu` (trying CUDA first, falling back to CPU).

**Cargo Feature Wiring (zero bloat on macOS)**:
```toml
[features]
default = ["mlx", "candle"]
mlx = ["dep:mlx-rs"]
candle = ["dep:candle-core", "dep:candle-nn"]
candle-cuda = ["candle", "candle-core/cuda", "candle-nn/cuda"]

[target.'cfg(all(target_os = "macos", target_arch = "aarch64"))'.dependencies]
mlx-rs = { version = "0.32", optional = true }

[target.'cfg(not(all(target_os = "macos", target_arch = "aarch64")))'.dependencies]
candle-core = { version = "0.11", optional = true }
candle-nn = { version = "0.11", optional = true }
```
- On `macos/aarch64`, plain `cargo build --release` compiles only `mlx-rs` (`candle-core` is not even fetched/compiled for that target; `app/build.sh` stays identical).
- On Linux, Windows, and Intel macOS, plain `cargo build --release` compiles only `candle` (CPU); adding `--features candle-cuda` enables NVIDIA CUDA.
- Backend-agnostic modules (`features.rs`, `tokenizer.rs`, `model_store.rs`, `audio.rs`, `hotwords.rs`, `polish.rs`, `server.rs`, `engine.rs`, `cli.rs`, `service.rs`) are shared across all platforms. Only `src/backend/mlx/` and `src/backend/candle/` contain tensor-framework code.

---

### Decision B: Windows Native UI & Footprint Tradeoff

Why macOS SwiftUI apps are ~30 MB while Windows apps tend to be larger: macOS ships SwiftUI/AppKit/Foundation/AVFoundation inside the OS shared cache; Windows does **not** pre-install WinUI 3 (Windows App SDK) or .NET 8 Runtime.

Paste Local (`windows/src/PasteLocal.App`) measured ~290 MB unzipped / ~108 MB zip **specifically because `PasteLocal.Core.csproj` set `<UseWPF>true</UseWPF>`** (for WIC image encoding), pulling ~120 MB of WPF + WinForms (`Microsoft.WindowsDesktop.App`) on top of WinUI 3. Sottovoce needs **zero WPF and zero WinForms**.

| Option | Native Win11 Look | App Size (excl. Rust server) | Runtime Requirement | Floating Capsule HUD | Maintainability |
|---|---|---|---|---|---|
| **1. C# .NET 8 (LTS) + WinUI 3 (no WPF/WinForms, `ExcludeAssets` on AI/ML/Search/Widgets) — Self-Contained** | ★★★★★ True Win11 Fluent 2 (`NavigationView`, `SettingsCard`, `MicaBackdrop`, auto Dark/Light) | ~110–145 MB dir / **~45–60 MB zip** (>50% smaller than Paste Local) | **None** (unzip & run) | Win32 Layered Window + GDI+ per-pixel alpha capsule (zero XAML overhead, zero focus steal, true pill corners) | ★★★★★ Reuses proven Paste Local patterns (`MessageWindow`, `TrayIcon`, `HotkeyManager`, `WindowInterop`, `AutoStart`) |
| **2. Same WinUI 3 codebase — Framework-Dependent build mode** | ★★★★★ Identical | ~8–15 MB dir / **~5 MB zip** (+ ~15 MB server ≈ **~20 MB total**, matching macOS DMG) | .NET 8 Runtime + Windows App Runtime (auto-checked by `install.ps1` / `winget`) | Identical | ★★★★★ Zero extra code — just a `-Mode FrameworkDependent` flag in `package.ps1` |
| **3. .NET 9/10 WPF (`ThemeMode="System"`)** | ★★★★☆ Good Fluent style, but no native `SettingsCard` and Mica requires DWM hacks | Self-contained ~75–90 MB dir / ~35 MB zip; FDD ~4 MB | .NET 9 STS is EOL (2026-11); requires .NET 10 | Good (`AllowsTransparency`) | ★★★★☆ Cannot reuse Paste Local WinUI 3 assets |
| **4. Rust + Win32/Direct2D or Tauri (WebView2)** | ★★☆☆☆ (Win32) / ★★★☆☆ (HTML fake Fluent) | Win32 ~4 MB / Tauri ~12 MB | None / WebView2 (~100 MB RAM per window) | Win32 tiny; WebView2 heavy | ★★☆☆☆ High UI/a11y/CJK layout cost or extra Node/Web toolchain |

### Selected Architecture (Post-Review Adjudication)
- **C# .NET 10 (LTS, supported until 2028-11-14)** + **WinUI 3** (`Microsoft.WindowsAppSDK 2.7.2`, excluding unused `AI`/`ML`/`Search`/`Widgets` sub-packages via `ExcludeAssets="all"`, zero WPF/WinForms, and zero `CommunityToolkit.WinUI.Controls.SettingsControls` transitive dependency risk — settings cards built with native WinUI 3 `Border` + Fluent theme resources) for **SettingsWindow** and **WelcomeWindow** (created on demand and closed when not in use).
- **Win32 Layered Window + GDI+ (`gdiplus.dll`)** for the **floating dictation capsule HUD** (`176 × 44 DIP`, `WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT`): genuine premultiplied-alpha anti-aliased rounded pill, per-monitor DPI scaled, light/dark system theme aware, clear recording/transcribing/polishing/done/error states, timer stopped when idle; skips complex rim shimmer animation and routine `EmptyWorkingSet` calls in v1.
- **Direct Win32 COM WASAPI (`IMMDeviceEnumerator` + `IAudioClient` with `AUTOCONVERTPCM`)** on a dedicated MTA capture thread owning `GetBuffer`/`ReleaseBuffer` pairs, handling `SILENT`, device invalidation, and privacy errors cleanly.
- **Dedicated-thread `WH_KEYBOARD_LL`** for push-to-talk / tap-to-toggle hotkeys: default **`Right Ctrl`** (avoids international `AltGr` and Alt menu-bar conflicts completely), with `Right Alt`, `Right Shift`, `Ctrl+Win`, and `F13` as explicit options.
- **Single-source Rust model downloader**: Windows Local mode delegates downloads to `sottovoce-server.exe models download <repo> --json-progress` instead of duplicating a second downloader in C#.
- **Single self-contained `win-x64` release artifact in v1** (zero prerequisites for end users; Framework-Dependent build mode deferred until runtime bootstrapper testing on clean Windows hosts).

---

## Stage 1 Astra Pro Review Adjudication

All 23 findings from Stage 1 (`sottovoce-cross-platform-plan`) were individually adjudicated:
- **Adopted**:
  - **#1 (BLOCKING)**: Candle `AudioEncoder` runs true per-window self-attention (`h` split by `window`) instead of constructing a dense `[1, 1, N, N]` mask.
  - **#2 (BLOCKING)**: Explicitly read `head_dim` from `config.json` (never compute `hidden_size / heads`, critical for 0.6B where `1024/16 != 128`); verify CPU F32, CPU Q8_0, and CUDA BF16 inference on a Linux GPU workstation.
  - **#3 (HIGH)**: Use Candle split-half `rope` (NOT `rope_i`), offset-aware causal mask (`key_idx <= past_len + query_idx`), and immutable prefix KV snapshots; verify full vs prefix-cached prefill logits parity.
  - **#4 (HIGH)**: Keep native PyTorch NCHW/OIHW layout in Candle Conv2d and `[B, T, C, F] -> [B, T, C*F]` flatten; preserve chunked `after_cnn()`.
  - **#5 (HIGH)**: Expose only `none` and `q8_0` on Candle in v1 (defer `Q4_K`), quantize per-tensor to bound load peak RAM, share quantized tied embeddings without keeping a duplicate F32 table, and keep MLX/Candle quant parsers separate.
  - **#6 (HIGH)**: Implement SenseVoice depthwise FSMN via K-tap shifted vectorized multiply-add (avoiding Candle's per-channel grouped conv1d loop), keeping preview off by default on Candle CPU.
  - **#7 (BLOCKING)**: Gate every MLX/Candle module, import, and hook on BOTH platform `cfg` and feature flag; minimize diff to existing MLX files; commit `Cargo.lock` without upgrading `mlx-rs` and verify `--locked` build.
  - **#8 (HIGH)**: Confirmed `src/audio.rs::fast_wav` decodes 16 kHz mono 16-bit WAV directly without ffmpeg (used by both macOS and Windows apps); default GUI always bundles CPU server; `--device cuda` fails loudly while `auto` falls back with explicit logging.
  - **#9 (HIGH)**: Add bounded queue (`sync_channel`) and pre-execution cancellation check (`reply.is_closed()`) in `engine.rs`, plus defensive rejection if `preview=true` without preview model; Windows client checks `/v1/models` before polling preview.
  - **#10 (HIGH)**: Dispatch `Option<Command>` before any backend init, use `args_conflicts_with_subcommands`, and construct `SocketAddr::new(ip, port)` directly to fix IPv6 (`::1`) binding.
  - **#11 (BLOCKING)**: Per-port OS-level file lock (`flock`/`LockFileEx`) acquired before model loading, instance metadata JSON (`pid`, `instance_id`, `exe_path`, `managed_by`), verified `instance_id` readiness on `start`, ownership-verified `stop`, and lock-release wait on `restart`.
  - **#12 (HIGH)**: Unified shutdown channel across Unix signals, Windows `Ctrl-C`/`Ctrl-Break`/named event (`Local\SottovoceStop_<instance_id>`), and parent process handle watch (`--parent-pid` + `WaitForSingleObject` on Windows) with bounded drain.
  - **#13 (HIGH)**: OS services always run foreground `serve`, keep tokens in 0600 env files (not CLI argv), set `PT0S` unlimited execution time & battery flags in Windows Scheduled Task XML, guard macOS LaunchAgent against overwriting existing plists, and report Linux `loginctl` linger status without `sudo`.
  - **#14 (HIGH)**: Strict Remote mode isolation (no local model probe/download/fallback; server-owned hotwords clearly labeled read-only in Remote mode; mode switch invalidates in-flight dictation).
  - **#15 (HIGH)**: Single Rust downloader (`models download --json-progress`) reused by Windows app; pin single commit per chosen mirror, never forward `HF_TOKEN` to mirrors, verify `lfs.sha256` only for LFS files, atomic publish (`refs/main` last).
  - **#16 (HIGH)**: Upgrade Windows target from EOL .NET 8 to **.NET 10 LTS** (`net10.0-windows10.0.19041.0`) with pinned `Microsoft.WindowsAppSDK 2.7.2`.
  - **#17 (HIGH)**: Drop `CommunityToolkit.WinUI.Controls.SettingsControls` (use native WinUI 3 styled cards) and ship one clean self-contained `win-x64` package in v1; report estimated sizes honestly as targets until measured on Windows.
  - **#18 (BLOCKING)**: Verify macOS MLX + Linux Candle CPU/CUDA + `Sottovoce.Core` (.NET 10 on Linux) + Rust Windows `cargo xwin` + `actionlint`; transparently report Windows WinUI XAML build & interactive tests as pending Windows host / GitHub Actions.
  - **#19 (HIGH)**: Dedicated WASAPI MTA thread owning `GetBuffer`/`ReleaseBuffer`, explicit `SILENT`/device-loss/permission handling.
  - **#20 (HIGH)**: Default Windows trigger key changed to **`Right Ctrl`** (zero AltGr/menu conflict), with `Right Alt` / `Right Shift` / `Ctrl+Win` / `F13` optional; hook thread strictly non-blocking.
  - **#21 (HIGH)**: Dictation session ID + foreground/UIPI check before `SendInput`, safe clipboard policy (default keep on clipboard; best-effort restore only when `GetClipboardSequenceNumber` unchanged).
  - **#22 & #23 (建议)**: Defer HUD rim-shimmer, routine `EmptyWorkingSet`, `Q4_K`, and FDD second package; keep backend dispatch concrete and minimal.


---

## 3. Detailed Module & File Plan

### Rust Backend & CLI (`src/`)
1. `Cargo.toml`: platform-gated `mlx-rs` (`macos/aarch64`) and `candle-core`/`candle-nn` (non-`macos/aarch64`), `candle-cuda` feature, plus `sha2` (for model download SHA-256 verification) and `windows-sys` (Win32 target only: parent-process handle wait, named shutdown event, process liveness check, `CREATE_NO_WINDOW`).
2. `src/paths.rs`: cross-platform config/state/log/cache path helpers (`~/.config/sottovoce` on Unix, `%APPDATA%\Sottovoce` on Windows; state/PID/logs in platform-appropriate dirs; `ffmpeg` auto-detection).
3. `src/model_store.rs`: `Quant` spec parsing (MLX + Candle GGML), HF cache resolution (`resolve_model_dir`), preset catalog, and resumable HF downloader with SHA-256 verification + `hf-mirror.com` fallback.
4. `src/tokenizer.rs`: shared Qwen2 BPE tokenizer loader, SentencePiece protobuf parser, `am.mvn` parser, `split_chunks`, `Transcript`, `LANGUAGES` mapping, and `parse_qwen_output`.
5. `src/backend/mod.rs`: `DevicePreference`, `BackendInfo`, `AsrBackend` dispatch (`mlx` vs `candle`).
6. `src/backend/mlx/` (`nn.rs`, `qwen3_asr.rs`, `sensevoice.rs`): existing MLX implementation preserved verbatim (re-using `tokenizer.rs` and `model_store.rs`).
7. `src/backend/candle/` (`nn.rs`, `qwen3_asr.rs`, `sensevoice.rs`): Candle implementation of Qwen3-ASR (BF16/F16/F32 + load-time `Q8_0`/`Q4_K` quantization on CPU, prefix KV cache, CUDA/CPU) and SenseVoice-Small (SANM + FSMN depthwise conv1d + CTC).
8. `src/engine.rs`: backend-agnostic single-thread worker queue; calls `mlx_rs::memory` cache hooks only under MLX cfg.
9. `src/audio.rs`: cross-platform ffmpeg invocation (`CREATE_NO_WINDOW` on Windows, OS-appropriate missing-ffmpeg hint).
10. `src/server.rs`: keep all endpoints/status codes/errors identical; add `backend` and `device` metadata fields to `/health` (backward compatible).
11. `src/cli.rs` & `src/service.rs` & `src/main.rs`:
    - Backward-compatible default invocation (`sottovoce [serve flags]`) + subcommands: `serve`, `start`, `stop`, `restart`, `status`, `health`, `transcribe`, `models`, `hotwords`, `service`.
    - Cross-platform `--exit-with-parent` (Unix `getppid` poll; Windows `WaitForSingleObject` on parent handle via `--parent-pid` or parent snapshot).
    - Cross-platform graceful shutdown (Unix `SIGINT`/`SIGTERM`; Windows `Ctrl-C`/`Ctrl-Break` + named Win32 Event `Local\SottovoceStop_<pid>`).
    - OS service install/uninstall/status (`systemd --user`, macOS `LaunchAgent` with non-destructive guard, Windows Scheduled Task).

### Windows Native Client (`windows/`)
1. `windows/Sottovoce.sln`, `windows/Directory.Build.props` (version synced with `Cargo.toml`).
2. `windows/src/Sottovoce.Core/` (`net8.0`): `Preferences.cs`, `SpeechModels.cs`, `ModelDownloader.cs`, `Transcriber.cs`, `TextPolisher.cs`, `Punctuation.cs`, `WavEncoder.cs`, `VadChunker.cs`, `DictationController.cs`, `HotwordsStore.cs`.
3. `windows/src/Sottovoce.App/` (`net8.0-windows10.0.19041.0`, WinUI 3, no WPF/WinForms): `App.xaml/.cs`, `app.manifest`, `Native.cs`, `MessageWindow.cs`, `TrayIcon.cs`, `WindowInterop.cs`, `AutoStart.cs`, `HotkeyMonitor.cs`, `WasapiRecorder.cs`, `TextInserter.cs`, `HudOverlay.cs`, `LocalServerManager.cs`, `Strings.cs` (en / zh-Hans), `SettingsWindow.xaml/.cs`, `WelcomeWindow.xaml/.cs`, `Resources/AppIcon.ico` (generated from `media/icon.png`).
4. `windows/tests/Sottovoce.Tests/` (`net8.0`, xUnit): unit tests for `Punctuation`, `WavEncoder`, `VadChunker`, `DictationController`, `Preferences`, `ModelCache`, `Transcriber`, `TextPolisher`, `HotwordsStore`.
5. `windows/scripts/`: `build.ps1`, `package.ps1`, `install.ps1`.

### Deploy, CI & Docs
1. `deploy/sottovoce.service`: Linux `systemd --user` template.
2. `.github/workflows/ci.yml`: macOS + Linux + Windows build/test checks.
3. `.github/workflows/release.yml`: preserve macOS notarized DMG + Sparkle `appcast.xml`; add Linux tarball and Windows ZIP release jobs.
4. `README.md`, `README.zh.md`, `AGENTS.md`, `windows/README.md`: concise documentation updates.

---

## 4. Verification Plan & Risks

- **macOS (local, isolated `CARGO_TARGET_DIR`, non-8008 port)**: `cargo test`, `cargo build --release`, CLI subcommands (`start`/`status`/`health`/`transcribe`/`stop`), HTTP API smoke test on temp port, Swift `app/` compilation check (never overwriting `/Applications` or main `target/`).
- **Linux GPU workstation (Ubuntu 24.04, NVIDIA CUDA)**: real `cargo test`, `cargo build --release` (Candle CPU) AND `cargo build --release --features candle-cuda` (Candle CUDA), real end-to-end `Qwen/Qwen3-ASR-1.7B` inference & latency measurement on generated test WAVs, and `systemd-analyze verify` check.
- **Windows (cross-compilation + .NET 10 Core tests + GitHub Actions)**: `cargo xwin build --release --target x86_64-pc-windows-msvc` (full linked `sottovoce.exe`), `Sottovoce.Core` + `Sottovoce.Tests` on `.NET 10`, and `actionlint` on workflows. WinUI 3 XAML compilation, WASAPI capture, `WH_KEYBOARD_LL` hotkey, layered HUD rendering, and `SendInput` insertion require a real Windows host or GitHub Actions `windows-latest` runner.
- **Key Risks**:
  1. Candle `Qwen3-ASR` numerical & shape parity (Conv2d padding/stride, split-half RoPE, GQA broadcast, tied embedding matmul, `Q8_0` accuracy on Chinese/English/long clips) — mitigated by running real inference against `Qwen/Qwen3-ASR-1.7B` and comparing against macOS reference transcripts.
  2. Windows `Right Alt` / `AltGr` and menu-bar focus activation when holding `Right Alt` — mitigated by handling `LLKHF_EXTENDED`, suppressing stray Alt key-up menu activation via dummy key injection, and offering `Right Ctrl` / `Right Shift` / `F13` options.
  3. Windows XAML/C# compile errors written without local `dotnet` — mitigated by rigorous static code audit, strict alignment with verified `paste/windows` XAML/WinUI 3 idioms, and Astra Pro adversarial review of the Windows code.
