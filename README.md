<p align="center">
  <img src="media/icon.png" width="128" alt="Sottovoce icon: a waveform that fades out into a single dot.">
</p>

<h1 align="center">Sottovoce</h1>

<p align="center">
  <strong>Lightweight, fully local speech recognition across macOS, Windows, and Linux.</strong><br>
  Hold a key, talk, let go. Native desktop apps with an OpenAI-compatible API built in.
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT License"></a>
  <img src="https://img.shields.io/badge/platform-macOS%20·%20Windows%20·%20Linux-black" alt="macOS, Windows, and Linux">
  <img src="https://img.shields.io/badge/built%20with-Rust%20%2B%20MLX%20%2F%20Candle-orange?logo=rust" alt="Built with Rust, MLX, and Candle">
</p>

<p align="center"><strong>English</strong> ｜ <a href="README.zh.md">简体中文</a></p>

<p align="center"><img src="media/readme/dictation-en.gif" width="960" alt="Holding the right Option key while reading a GitHub issue, talking, then clicking into Claude Code in a terminal and letting go: the whole request appears at its prompt."></p>

Sottovoce turns a Mac, Windows PC, or Linux machine into a private speech-to-text server. It loads the speech model once and keeps it ready, so a short sentence comes back as text in about a third of a second on Apple Silicon. Apps on the same machine can use it, and so can your other computers over the local network or Tailscale. Your audio never leaves your own machines.

The name is the musical direction *sotto voce*: "in a low voice".

- **High accuracy.** It runs [Qwen3-ASR](https://huggingface.co/Qwen/Qwen3-ASR-1.7B) (1.7B or 0.6B), an open speech recognition model that made far fewer mistakes than Whisper in our tests. It understands Chinese, English, and many other languages.
- **Cross-platform, zero Python.** Native dictation apps for **macOS** (SwiftUI, MLX) and **Windows** (.NET 10 + WinUI 3, Candle), plus a single standalone CLI/server binary for **Linux**, **macOS**, and **Windows** (CPU out of the box, optional NVIDIA CUDA).
- **Works with existing tools.** Apps that can use OpenAI's speech-to-text API can use Sottovoce instead by changing one address.
- **Learns your words.** Add names and terms it keeps getting wrong, and choose exactly how they should be spelled.
- **Optional Smart Summary.** Clean up filler words, mid-sentence self-corrections, and punctuation through any OpenAI-compatible gateway — locally or delegated to the remote Sottovoce server.
- **One server for many machines.** Run the server on a Mac mini or GPU host and dictate from a MacBook or Windows laptop anywhere on your LAN or Tailscale network — no local model download required on client machines.

## How it fits together

```mermaid
flowchart LR
  subgraph Server["Host machine (macOS MLX / Linux or Windows Candle)"]
    A1["Local dictation app or CLI"] -->|loopback, no token| S["sottovoce server<br/>Qwen3-ASR (:8008)"]
    C1["curl, scripts, bots"] -->|loopback, no token| S
  end
  A2["macOS or Windows app (Remote)"] -->|LAN / Tailscale + token| S
  C2["Any OpenAI-compatible client"] -->|LAN / Tailscale + token| S
```

The server runs on **macOS (Apple Silicon via MLX)**, **Linux (CPU / NVIDIA CUDA via Candle)**, and **Windows (CPU / NVIDIA CUDA via Candle)**. Desktop dictation apps are provided for **macOS (`app/`, SwiftUI)** and **Windows (`windows/`, .NET 10 + WinUI 3)**; Linux is CLI / server only. A Windows PC or laptop without a fast local GPU can connect straight to a remote Mac or Linux Sottovoce server in Remote mode without downloading models locally.

## Install

### macOS (Apple Silicon, macOS 14+)

1. Download `Sottovoce-<version>.dmg` from [Releases](https://github.com/hotic/sottovoce/releases/latest), open it, and drag Sottovoce into Applications. Apple has checked the app (it is Developer ID signed and notarized), so it opens without warnings.
2. Open Sottovoce. It lives in the menu bar, and its welcome window asks for Accessibility and Microphone access.
3. Pick a model size and press Download, or switch to Remote mode to connect to an existing server. Downloads can run in the background: the menu bar icon shows progress, and the welcome window comes back when the model is ready.
4. Hold right ⌥ (or record your own shortcut in Settings › Shortcut), talk, and let go.

The macOS DMG is about 25–30 MB because models are downloaded once on first launch:

| Model (macOS MLX) | Download size | Role |
|---|---|---|
| `mlx-community/Qwen3-ASR-1.7B-8bit` | 2.3 GB | Default, most accurate |
| `mlx-community/Qwen3-ASR-0.6B-8bit` | 1.0 GB | Lighter, a little less accurate; choose it in the welcome window or Settings › Server |
| `mlx-community/SenseVoiceSmall` | 0.9 GB | Powers live preview; skipped while live preview is off |

The macOS app keeps itself up to date through Sparkle. Once a day it checks this repository's Releases, downloads a new version in the background, and installs it the next time it quits. Updates are EdDSA-signed, and the app refuses one that isn't. Turn this off with Update automatically in Settings › General; Check for Updates… in the menu checks right away.

### Windows (Windows 10 2004+ / Windows 11, x64)

1. Download `Sottovoce-<version>-win-x64.zip` from [Releases](https://github.com/hotic/sottovoce/releases/latest) and extract it.
2. Run `install.ps1` to install into `%LOCALAPPDATA%\Programs\Sottovoce` with a Start Menu shortcut, or launch `Sottovoce.exe` directly from the extracted folder. (Windows releases are not currently Authenticode-signed, so SmartScreen may ask for confirmation on first launch.)
3. In the welcome window, choose **Remote** (zero local download — enter the URL and token of a Mac/Linux/PC server) or **Local** (uses the bundled pure-Rust Candle CPU `sottovoce-server.exe` and downloads a model on demand).
4. Hold Right Ctrl (default, chosen to avoid AltGr conflicts; Right Alt, Right Shift, Ctrl+Win, and F13 are also available), talk, and let go.

| Model (Windows / Linux Candle) | Download size | Role |
|---|---|---|
| `Qwen/Qwen3-ASR-0.6B` | 1.9 GB | Default on CPU, quantized to Q8_0 at load time |
| `Qwen/Qwen3-ASR-1.7B` | 4.7 GB | Highest accuracy; recommended with a fast CPU or CUDA build |
| `mlx-community/SenseVoiceSmall` | 0.9 GB | Optional fast preview model (off by default on Candle) |

See [windows/README.md](windows/README.md) for building and packaging from source.

### Linux (x86_64)

1. Download `sottovoce-<version>-linux-x86_64.tar.gz` from [Releases](https://github.com/hotic/sottovoce/releases/latest) and extract `sottovoce` (and the optional `sottovoce.service` unit).
2. Download a model and start the server:

```sh
sottovoce models download 0.6b
sottovoce start --port 8008
sottovoce transcribe speech.wav
```

For NVIDIA GPU acceleration on Linux or Windows, build from source with `--features candle-cuda` (see below).

### Shared model cache

On all platforms, models live in the standard Hugging Face cache (`~/.cache/huggingface/hub` on Unix, `%USERPROFILE%\.cache\huggingface\hub` on Windows, honoring `HF_HUB_CACHE` / `HF_HOME`), so models fetched by `huggingface-cli` or `sottovoce models download` are shared automatically. Interrupted downloads resume where they left off, LFS files are verified by SHA-256, and `hf-mirror.com` is tried automatically when `huggingface.co` is unreachable.

## Run the server without the app

The server is also a single command-line program, suitable for headless machines, scripts, or custom deployments.

### CLI & Service Control (macOS / Linux / Windows)

Direct invocation (`sottovoce --host ... --port ...`) remains supported for backward compatibility. Subcommands manage the background server, models, hotwords, and OS services without initializing the inference engine:

```sh
sottovoce models list
sottovoce models download 0.6b                # or 1.7b / preview / Hugging Face org/name
sottovoce serve --port 8008                   # foreground server (add --device cuda on CUDA builds)
sottovoce start --port 8008                   # background daemon (waits for verified readiness)
sottovoce status                              # PID, lock, model, backend/device, config paths
sottovoce health                              # exits 0 when healthy
sottovoce transcribe speech.wav               # transcribe a local file via the running server
sottovoce stop                                # graceful stop (SIGTERM on Unix, named event on Windows)
sottovoce restart --reuse-args                # stop and relaunch with previous flags
sottovoce hotwords path | show | add "Sottovoce"
sottovoce service install | status | uninstall # systemd --user (Linux), LaunchAgent (macOS), Task Scheduler (Windows)
```

Then transcribe a file over HTTP:

```sh
curl -F file=@speech.m4a http://127.0.0.1:8008/v1/audio/transcriptions
```

### Build from source

Building needs [Rust](https://rustup.rs).

- **macOS (Apple Silicon, MLX)** — also needs Xcode:

```sh
xcodebuild -downloadComponent MetalToolchain      # once; needed to compile MLX's Metal kernels
cargo build --release                             # first build compiles MLX from source (~5 min)
target/release/sottovoce models download 1.7b
target/release/sottovoce serve                    # add --preview-model= to skip SenseVoice
```

- **Linux / Windows (Candle CPU or NVIDIA CUDA)**:

```sh
cargo build --release                             # pure-Rust Candle CPU, zero external DLLs
cargo build --release --features candle-cuda      # optional NVIDIA CUDA (needs CUDA Toolkit)
```

On its own, `serve` never downloads models; fetch them first with `sottovoce models download` or `huggingface-cli`. `--model` takes a local directory or a Hugging Face repo name from the shared cache. A WAV that is already 16 kHz mono 16-bit is read directly. Other formats, such as MP3, M4A/AAC, CAF, and Opus, go through ffmpeg (`brew install ffmpeg`, `apt install ffmpeg`, or `winget install Gyan.FFmpeg`). The desktop dictation apps always send 16 kHz mono WAV, so they don't need ffmpeg.

The app's server listens on port 8008; if another app needs that port, change it under Settings › Server. When a Sottovoce server already answers on the port, the app adopts it instead of starting a second one.

### Options

Every flag also has an environment variable, which is handier in a LaunchAgent, systemd unit, or scheduled task.

| Flag | Environment | Default |
|---|---|---|
| `--host` | `SOTTOVOCE_HOST` | `127.0.0.1` |
| `--port` | `SOTTOVOCE_PORT` | `8008` |
| `--model` | `SOTTOVOCE_MODEL` | `mlx-community/Qwen3-ASR-1.7B-8bit` (MLX) / `Qwen/Qwen3-ASR-0.6B` (Candle) |
| `--preview-model` | `SOTTOVOCE_PREVIEW_MODEL` | `mlx-community/SenseVoiceSmall` (MLX) / empty (Candle); empty disables it |
| `--language` | `SOTTOVOCE_LANGUAGE` | auto-detect; set e.g. `zh` to force one |
| `--quant` | `SOTTOVOCE_QUANT` | unset (MLX: `4bit`/`5bit`/`6bit`/`8bit[-gN]`; Candle: `auto`/`none`/`q8_0`) |
| `--device` | `SOTTOVOCE_DEVICE` | `auto` (`auto`, `cpu`, `cuda`, `cuda:0`, `metal`) |
| `--hotwords` | `SOTTOVOCE_HOTWORDS` | `~/.config/sottovoce/hotwords.txt` (`%APPDATA%\Sottovoce\hotwords.txt` on Windows); empty disables it |
| `--polish-config` | `SOTTOVOCE_POLISH_CONFIG` | `~/.config/sottovoce/polish.json` (`%APPDATA%\Sottovoce\polish.json` on Windows); empty disables it |
| `--ffmpeg` | `SOTTOVOCE_FFMPEG` | `/opt/homebrew/bin/ffmpeg` (Apple Silicon if present), else `ffmpeg` / `ffmpeg.exe` |
| | `SOTTOVOCE_TOKEN` | unset; the bearer token required from non-loopback clients |
| | `SOTTOVOCE_UPSTREAM_SOCKET` | unset; on Unix, a private socket forwarded to another Sottovoce server's loopback port |

With `SOTTOVOCE_UPSTREAM_SOCKET` set, `serve` relays recognition and preview requests without loading local models. Authentication, hotwords, replacements and polishing stay local. The socket must be private because the upstream treats loopback as trusted. An unreachable upstream returns HTTP 502. A relay-only binary can be built with `cargo build --release --no-default-features` on Unix.

Apple Silicon MLX memory use, measured with Activity Monitor rather than `ps`, since MLX keeps weights in GPU buffers:

| Setup | Memory |
|---|---|
| Qwen3-ASR 1.7B only | about 2.5 GB |
| 1.7B plus SenseVoice preview | about 5 GB |
| Qwen3-ASR 0.6B only | about 1.1 GB |

Requests are processed one at a time in arrival order.

### Run it in the background

Use `sottovoce service install` to register a per-user service automatically (`LaunchAgent` on macOS, `systemd --user` on Linux, or a per-user Task Scheduler logon task on Windows). Manual templates are also provided in `deploy/sh.asgard.sottovoce.server.plist` (macOS LaunchAgent, logging to `/tmp/sottovoce.log`) and `deploy/sottovoce.service` (Linux `systemd --user`).

## Serve other machines

In either desktop app (macOS or Windows), turn on **Settings › Server › Share with other devices**. It lists reachable LAN / Tailscale addresses and a bearer token, shown only after the server on the port accepts it. On another Mac or Windows PC, choose **Remote** and enter one of the addresses and the token. A server already running on the port keeps its own token.

For a standalone server:

1. Set `--host 0.0.0.0` (or `SOTTOVOCE_HOST=0.0.0.0`).
2. Set `SOTTOVOCE_TOKEN` to a random value, for example from `openssl rand -hex 24`.
3. Restart the server and allow incoming connections through the OS firewall if prompted.

Remote clients send `Authorization: Bearer <token>`. Requests from `127.0.0.1` and `::1` never need it, so local clients keep working unchanged. The traffic is plain HTTP, so keep it on a trusted network such as Tailscale.

## API

| Endpoint | Purpose |
|---|---|
| `GET /health` | Liveness check (`ok`, `model`, `backend`, `device`, `instance_id`). Never needs the token. |
| `GET /v1/models` | Model list. |
| `POST /v1/audio/transcriptions` | Multipart upload in the OpenAI format. |
| `POST /v1/chat/completions` | Audio inside a chat message, as vLLM serves Qwen3-ASR. |
| `GET /v1/polish/status` | Sanitized status of server-side Smart Summary (never exposes URLs, keys, or prompt text). |
| `POST /v1/polish` | Clean up a transcript through the server's configured LLM gateway (`polish.json`). |

Fields for `/v1/audio/transcriptions`:

- **`file`**: the audio.
- **`language`**: a language code such as `zh`.
- **`prompt`**: context that biases recognition, such as the topic or the names of the people talking.
- **`hotwords`**: a comma-separated list of terms. This is an extension to the OpenAI API.
- **`response_format`**: `json`, `text`, or `verbose_json`.
- **`model`**: ignored, except that `preview` selects the fast preview model. Preview ignores prompts and hotwords, and returns 400 when the preview model isn't loaded.

For `/v1/chat/completions`, put the audio in the message content as `input_audio` with base64 data and a `format`, or as an `audio_url` data URI. A system message becomes the context prompt. `stream: true` is accepted and returns the whole result in one chunk.

```sh
curl http://127.0.0.1:8008/v1/chat/completions -H 'Content-Type: application/json' -d '{
  "messages": [{"role": "user", "content": [
    {"type": "input_audio", "input_audio": {"data": "'"$(base64 -i speech.wav)"'", "format": "wav"}}
  ]}]
}'
```

For `/v1/polish`, send `{"text": "...", "duration": 6.5, "force": false}`. The server reloads `polish.json` automatically by modification time (written automatically when Local Smart Summary is configured in a desktop app), supports an optional fast LAN gateway with `/models` loaded-state probing and transparent fallback to the main gateway within a length-scaled budget (2 seconds for short takes, scaling up to 10 seconds for long dictations), and returns `{"text": "...", "polished": true, "via": "fast"|"main"|"skipped", "elapsed_ms": ...}`.

Errors use FastAPI's shape, `{"detail": "..."}`. Undecodable audio returns 400.

## Hotwords

Put names the model keeps mishearing in `~/.config/sottovoce/hotwords.txt` (`%APPDATA%\Sottovoce\hotwords.txt` on Windows, or edit them with `sottovoce hotwords add` / in Settings). Changes apply on the next request without a restart. Text after `#` is a comment, and there are two kinds of lines:

```
Sottovoce                     # a hotword: biases recognition toward this term
Qwen 3 ASR                    # write hotwords the way they are spoken
qwen\s*3[\s-]*asr => Qwen3-ASR   # a replacement rule: regex => replacement
```

- **Hotwords** apply to every final transcription and merge with the request's own `hotwords`. The preview model ignores them.
- **Replacement rules** are case-insensitive and run on the recognized text, for both final and preview results. A hotword makes the model hear the right sound, but spelling can still vary between `Qwen3`, `Qwen 3`, and so on. A rule pins it down.

Hotwords are strong. A term with a similar-sounding neighbor will swallow it, even when the neighbor is what was actually said. Keep the list to terms that don't collide with everyday words. Test a new rule on a few sentences that could be confused with it, because a rule that is too broad rewrites normal speech.

## Dictation apps

### macOS (`app/`)

A native menu bar app written in SwiftUI (macOS 14+, English and Simplified Chinese, updates via Sparkle).

- **Custom shortcut recorder.** Hold to talk or tap for hands-free (Esc cancels). Record any single modifier key (distinguishing left and right ⌥ / ⌘ / ⌃ / ⇧, or `fn`), standalone function / Apple top-row keys (including the F5 Dictation key), or modifier + key combinations. Default is right ⌥; pressing another key while holding a modifier cancels.
- **Talk first, aim later.** Start talking wherever you are, keep reading or browsing, then click into the field you want and let go. The text goes wherever the cursor is when you release the key.
- **Live preview & background chunking.** With live preview on, the fast preview model writes directly in the focused field and is replaced in place by the final result (apps that don't expose fields via Accessibility get the final text pasted instead). With live preview off, background VAD chunking transcribes completed phrases while you keep speaking.
- **Smart Summary (Polish).** Optionally clean up filler words, self-corrections, and punctuation through a local OpenAI-compatible gateway (with optional fast LAN fallback) or delegate to a remote server's `/v1/polish`, with a configurable minimum duration.
- **Pick a field afterwards & clipboard safety net.** When focus is clearly not a text field (such as the Finder desktop or a list), the app waits for you to click into one; results can stay on the clipboard so nothing is lost.
- **Fast start.** The microphone stays warm for 2 minutes after use; an always-on option also keeps the 0.3 seconds before you press the key.
- **Built-in or remote.** Runs the bundled MLX server automatically, or connects to a remote Sottovoce server over LAN / Tailscale.

The built-in server logs to `~/Library/Logs/Sottovoce/server.log`. To build the macOS app from source:

```sh
app/build.sh             # builds app/build/Sottovoce.app with the server inside
app/build.sh --install   # also copies it to /Applications and relaunches it
```

The first build also compiles MLX, which takes about 5 minutes. A build from source is signed with a self-signed certificate that the build script creates in its own keychain (or reuses a matching Developer ID identity when available). Rebuilds keep the same signature, so Accessibility and Microphone permissions survive.

### Windows (`windows/`)

A native Windows 10 2004+ / Windows 11 (x64) system tray app written in **.NET 10 + WinUI 3** (unpackaged, self-contained, zero WPF/WinForms dependency) with a Win32 Layered Window + GDI+ floating capsule HUD.

- **Global hotkey & hands-free.** Hold to talk or tap to toggle (Esc cancels). Defaults to Right Ctrl to avoid AltGr conflicts; Right Alt, Right Shift, Ctrl+Win, and F13 are also available.
- **Live preview & background chunking.** Enable **Live preview** under Settings › Dictation to stream rolling SenseVoice drafts directly inside the floating HUD capsule while speaking (works in every Windows app without interfering with IMEs); when off, background VAD chunking transcribes completed phrases while you keep speaking.
- **WASAPI capture & pasting.** Dedicated capture thread with clipboard + `SendInput` text insertion and automatic clipboard restoration when keeping results on the clipboard is disabled.
- **Smart Summary & hotwords.** Local OpenAI-compatible gateway (with fast LAN fallback), remote `/v1/polish` delegation, and built-in hotwords editor.
- **Remote or built-in local server.** Connect instantly to a remote Mac/Linux/PC server with zero local downloads, or run the bundled pure-Rust Candle CPU `sottovoce-server.exe` locally (downloading models on demand and adopting any standalone or CUDA server already listening on the port).

See [windows/README.md](windows/README.md) for source build, test, and packaging instructions.

## Choosing the model

Character error rate on 60 utterances from each of two WenetSpeech test sets, measured on an M4 Pro Mac mini in October 2026. Lower is better.

| Model | test_meeting | test_net | Median latency |
|---|---|---|---|
| **Qwen3-ASR-1.7B-8bit** | 6.64% | 4.23% | ~260 ms |
| Qwen3-ASR-0.6B-8bit | 6.70% | 6.13% | ~135 ms |
| SenseVoice-Small | 9.02% | 5.87% | ~25 ms |
| GLM-ASR-Nano-8bit | 9.08% | 6.04% | ~270 ms |
| FireRedASR2-AED (MLX) | 4.57% | 7.68% | ~540 ms |
| whisper-large-v3-turbo | 39.51% | 9.58% | ~500 ms |

The sample is small, so treat differences under one point as noise. The test_meeting references keep filler words, which Whisper drops, and those count as errors.

The MLX forward passes of Qwen3-ASR and SenseVoice are ported layer by layer from [mlx-audio](https://github.com/Blaizzy/mlx-audio) 0.5.9; on the same audio, the Rust server produces exactly the same tokens as the Python reference. The Candle backend implements the same model architectures for CPU and NVIDIA CUDA on Linux and Windows.

## Roadmap

- Request priority, so live dictation jumps ahead of batch jobs.
- Prebuilt NVIDIA CUDA release binaries and code-signed Windows packages.

## Acknowledgements

Sottovoce stands on [Qwen3-ASR](https://github.com/QwenLM/Qwen3-ASR), [SenseVoice](https://github.com/FunAudioLLM/SenseVoice), [MLX](https://github.com/ml-explore/mlx), [mlx-rs](https://github.com/oxiglade/mlx-rs), [mlx-audio](https://github.com/Blaizzy/mlx-audio), [Candle](https://github.com/huggingface/candle), [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK), and [Sparkle](https://sparkle-project.org). Model weights are downloaded separately and keep their own licenses.

## License

[MIT](LICENSE) · Contact: s@asgard.sh / s@asgard.me
