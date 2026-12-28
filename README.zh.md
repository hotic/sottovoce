<p align="center">
  <img src="media/icon.png" width="128" alt="Sottovoce 图标：一串声波逐渐变弱，最后收成一个点。">
</p>

<h1 align="center">Sottovoce</h1>

<p align="center">
  <strong>轻量级、纯本地的跨平台语音识别服务（macOS / Windows / Linux）。</strong><br>
  按住说话，松手出字。原生桌面客户端，自带 OpenAI 兼容接口。
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT 许可证"></a>
  <img src="https://img.shields.io/badge/platform-macOS%20·%20Windows%20·%20Linux-black" alt="macOS、Windows 与 Linux">
  <img src="https://img.shields.io/badge/built%20with-Rust%20%2B%20MLX%20%2F%20Candle-orange?logo=rust" alt="Rust 与 MLX / Candle 编写">
</p>

<p align="center"><a href="README.md">English</a> ｜ <strong>简体中文</strong></p>

<p align="center"><img src="media/readme/dictation-zh.gif" width="960" alt="一边看 GitHub issue 一边按住右 Option 键说话，然后点回终端里的 Claude Code 松手，整段需求直接出现在它的输入行里。"></p>

Sottovoce 把你的 Mac、Windows 电脑或 Linux 主机变成私有语音转文字服务器。语音模型只加载一次、一直待命；在 Apple Silicon 上一句话说完约三分之一秒就能拿到文字，在 Windows 与 Linux 上通过 Candle 支持纯 CPU 与 NVIDIA CUDA 推理。本机程序能用，局域网或 Tailscale 里的其他电脑也能直接用，录音始终留在你自己的机器上。

名字取自乐谱术语 *sotto voce*，意思是「压低声音」。

- **识别准确。** 使用开源语音识别模型 [Qwen3-ASR](https://huggingface.co/Qwen/Qwen3-ASR-1.7B)（1.7B / 0.6B），实测错字比 Whisper 少得多，中文、英文和多种语言都能识别。
- **跨平台、零 Python 依赖。** 提供 **macOS**（SwiftUI + MLX）和 **Windows**（.NET 10 + WinUI 3 + Candle）原生听写客户端，以及覆盖 **Linux / macOS / Windows** 的单文件 CLI 服务端（默认纯 CPU 开箱即用，可选 NVIDIA CUDA）。
- **现有工具直接接入。** 支持 OpenAI 语音转文字接口的 app，改一个地址就能切到 Sottovoce。
- **记得住你的词。** 总被听错的名字和术语可以加进热词表，还能用正则替换固定写法，改完即生效。
- **可选智能润色。** 接入任意 OpenAI 兼容网关，自动去掉口语赘词、修正中途改口并补全标点，支持本地调用或委托给远程 Sottovoce 服务端处理。
- **一台服务多台机器用。** 在 Mac mini 或独显主机上跑一份服务端，MacBook 或 Windows 笔记本在局域网 / Tailscale 任何地方都能远程听写，客户端无需下载本地模型。

## 整体结构

```mermaid
flowchart LR
  subgraph Server["服务端主机（macOS MLX / Linux 或 Windows Candle）"]
    A1["本机听写 app 或 CLI"] -->|本机回环，免令牌| S["sottovoce 服务端<br/>Qwen3-ASR (:8008)"]
    C1["curl、脚本、机器人"] -->|本机回环，免令牌| S
  end
  A2["macOS 或 Windows 听写 app（远程模式）"] -->|局域网 / Tailscale + 令牌| S
  C2["任意 OpenAI 兼容客户端"] -->|局域网 / Tailscale + 令牌| S
```

服务端支持 **macOS（Apple Silicon，MLX）**、**Linux（Candle CPU / NVIDIA CUDA）** 和 **Windows（Candle CPU / NVIDIA CUDA）**。桌面听写客户端提供 **macOS（`app/`，SwiftUI）** 与 **Windows（`windows/`，.NET 10 + WinUI 3）** 两个原生版本；Linux 仅提供命令行与服务端模式。无独显的 Windows 电脑或轻薄本可直接在远程模式下连接局域网 / Tailscale 上的 Mac 或 Linux 服务端，零本地模型下载。

## 安装

### macOS（Apple Silicon，macOS 14 及以上）

1. 从 [Releases](https://github.com/hotic/sottovoce/releases/latest) 下载 `Sottovoce-<版本>.dmg`，打开后把 Sottovoce 拖进「应用程序」。app 已使用 Developer ID 签名并通过苹果公证，打开时不弹警告。
2. 打开 Sottovoce，它待在菜单栏里。按欢迎窗口提示允许辅助功能和麦克风权限。
3. 选好模型大小点「下载」，或直接切到远程模式连接已有服务端。下载可放后台：菜单栏图标会显示进度，就绪后欢迎窗口自动回到前台。
4. 按住右 ⌥（也可在「设置 › 快捷键」里录制任意自定义快捷键）说话，松手出字。

安装包本身约 25–30 MB，模型不在里面。首次使用本机模式时从 Hugging Face 下载一次：

| 模型（macOS MLX） | 下载大小 | 用途 |
|---|---|---|
| `mlx-community/Qwen3-ASR-1.7B-8bit` | 2.3 GB | 缺省，最准 |
| `mlx-community/Qwen3-ASR-0.6B-8bit` | 1.0 GB | 更轻，准确度略低；在欢迎窗口或「设置 › 服务」里选 |
| `mlx-community/SenseVoiceSmall` | 0.9 GB | 实时预览要用；关掉实时预览就不下 |

macOS 版内置 Sparkle 自动更新：每天检查一次 Releases，有新版本就在后台下载，下次退出时装好。更新包带 EdDSA 签名，签名不匹配一律拒绝；可在「设置 › 通用」里关闭自动更新，菜单里的「检查更新…」可立即检查。

### Windows（Windows 10 2004+ / Windows 11，x64）

1. 从 [Releases](https://github.com/hotic/sottovoce/releases/latest) 下载 `Sottovoce-<版本>-win-x64.zip` 并解压。
2. 运行 `install.ps1` 安装到 `%LOCALAPPDATA%\Programs\Sottovoce` 并创建开始菜单快捷方式，或直接运行解压目录里的 `Sottovoce.exe`（当前 Windows 发行包未做 Authenticode 代码签名，首次启动 SmartScreen 可能提示确认）。
3. 在欢迎窗口选择**远程模式**（零下载，填 Mac / Linux / PC 服务端地址和令牌）或**本地模式**（使用内置纯 Rust Candle CPU 版 `sottovoce-server.exe`，按需下载模型）。
4. 按住右 Ctrl（默认热键，避开国际键盘 AltGr 冲突；另可选右 Alt、右 Shift、Ctrl+Win、F13）说话，松手出字。

| 模型（Windows / Linux Candle） | 下载大小 | 用途 |
|---|---|---|
| `Qwen/Qwen3-ASR-0.6B` | 1.9 GB | CPU 缺省，加载时自动 Q8_0 量化 |
| `Qwen/Qwen3-ASR-1.7B` | 4.7 GB | 精度更高；推荐性能较强的 CPU 或 CUDA 构建 |
| `mlx-community/SenseVoiceSmall` | 0.9 GB | 可选快速预览模型（Candle 默认关闭） |

源码编译与打包方式见 [windows/README.md](windows/README.md)。

### Linux（x86_64）

1. 从 [Releases](https://github.com/hotic/sottovoce/releases/latest) 下载 `sottovoce-<版本>-linux-x86_64.tar.gz`，解压得到单文件 `sottovoce`（附带 `sottovoce.service` 模板）。
2. 下载模型并启动后台服务：

```sh
sottovoce models download 0.6b
sottovoce start --port 8008
sottovoce transcribe speech.wav
```

需要 NVIDIA 显卡加速时，按下方步骤带 `--features candle-cuda` 从源码编译即可。

### 共享模型缓存

三个平台共用标准 Hugging Face 缓存目录（Unix 为 `~/.cache/huggingface/hub`，Windows 为 `%USERPROFILE%\.cache\huggingface\hub`，遵循 `HF_HUB_CACHE` / `HF_HOME`），`huggingface-cli` 和 `sottovoce models download` 下好的模型彼此通用。下载支持断点续传、LFS SHA-256 校验，连不上 `huggingface.co` 时自动回退到 `hf-mirror.com`。

## 不用 app，单独跑服务端

服务端也是一个独立的命令行程序，适合无头服务器、脚本调用或自定义部署。

### 命令行与服务管理（macOS / Linux / Windows）

直接传参启动服务端（`sottovoce --host ... --port ...`）保持完全兼容；同时提供一组无需加载推理引擎即可瞬间执行的管理子命令：

```sh
sottovoce models list
sottovoce models download 0.6b                # 支持 0.6b / 1.7b / preview 或 HF 仓库名
sottovoce serve --port 8008                   # 前台启动（CUDA 版本可加 --device cuda）
sottovoce start --port 8008                   # 后台启动并等待就绪
sottovoce status                              # 查看进程、端口锁、模型与后端状态
sottovoce health                              # 健康检查（正常退出码 0）
sottovoce transcribe speech.wav               # 发送本地音频给运行中的服务端转写
sottovoce stop                                # 优雅停止（Unix 发 SIGTERM，Windows 发命名事件）
sottovoce restart --reuse-args                # 重启并复用上次参数
sottovoce hotwords path | show | add "Sottovoce"
sottovoce service install | status | uninstall # Linux systemd --user / macOS LaunchAgent / Windows 计划任务
```

用 HTTP 直接转写文件：

```sh
curl -F file=@speech.m4a http://127.0.0.1:8008/v1/audio/transcriptions
```

### 从源码编译

需要安装 [Rust](https://rustup.rs)。

- **macOS（Apple Silicon，MLX）**——另需 Xcode：

```sh
xcodebuild -downloadComponent MetalToolchain      # 只需一次：编译 MLX 的 Metal 内核要用
cargo build --release                             # 首次构建从源码编译 MLX，约 5 分钟
target/release/sottovoce models download 1.7b
target/release/sottovoce serve                    # 不下 SenseVoice 时加 --preview-model=
```

- **Linux / Windows（Candle CPU 或 NVIDIA CUDA）**：

```sh
cargo build --release                             # 纯 Rust Candle CPU，零外部 DLL 依赖
cargo build --release --features candle-cuda      # 可选 NVIDIA CUDA（需安装 CUDA Toolkit）
```

`serve` 本身从不自动下载模型，先用 `sottovoce models download` 或 `huggingface-cli` 下载即可。`--model` 可以是本地目录或共享缓存里的 Hugging Face 仓库名。已经是 16 kHz 单声道 16 bit 的 WAV 直接读取；MP3、M4A / AAC、CAF、Opus 等其他格式经由 ffmpeg 解码（`brew install ffmpeg`、`apt install ffmpeg` 或 `winget install Gyan.FFmpeg`）。桌面听写客户端发的都是 16 kHz 单声道 WAV，用不到 ffmpeg。

桌面端内置服务端默认监听 8008 端口，冲突时可在「设置 › 服务」里修改。端口上已经有 Sottovoce 服务端在跑时，客户端会直接复用，不再重复启动。

### 参数

每个参数都有对应的环境变量，写在 LaunchAgent、systemd unit 或计划任务里更方便。

| 参数 | 环境变量 | 缺省值 |
|---|---|---|
| `--host` | `SOTTOVOCE_HOST` | `127.0.0.1` |
| `--port` | `SOTTOVOCE_PORT` | `8008` |
| `--model` | `SOTTOVOCE_MODEL` | `mlx-community/Qwen3-ASR-1.7B-8bit`（MLX）/ `Qwen/Qwen3-ASR-0.6B`（Candle） |
| `--preview-model` | `SOTTOVOCE_PREVIEW_MODEL` | `mlx-community/SenseVoiceSmall`（MLX）/ 空（Candle）；传空字符串不加载 |
| `--language` | `SOTTOVOCE_LANGUAGE` | 自动检测；设成 `zh` 等可固定语言 |
| `--quant` | `SOTTOVOCE_QUANT` | 不设（MLX：`4bit`/`5bit`/`6bit`/`8bit[-gN]`；Candle：`auto`/`none`/`q8_0`） |
| `--device` | `SOTTOVOCE_DEVICE` | `auto`（`auto`、`cpu`、`cuda`、`cuda:0`、`metal`） |
| `--hotwords` | `SOTTOVOCE_HOTWORDS` | `~/.config/sottovoce/hotwords.txt`（Windows 为 `%APPDATA%\Sottovoce\hotwords.txt`），传空字符串不用 |
| `--polish-config` | `SOTTOVOCE_POLISH_CONFIG` | `~/.config/sottovoce/polish.json`（Windows 为 `%APPDATA%\Sottovoce\polish.json`），传空字符串不用 |
| `--ffmpeg` | `SOTTOVOCE_FFMPEG` | Apple Silicon 优先 `/opt/homebrew/bin/ffmpeg`，其余平台回退 `ffmpeg` / `ffmpeg.exe` |
| | `SOTTOVOCE_TOKEN` | 不设；非本机客户端需要带的 Bearer 令牌 |
| | `SOTTOVOCE_UPSTREAM_SOCKET` | 不设。Unix 上可指定转发到另一台 Sottovoce 服务器回环端口的私有套接字 |

设置 `SOTTOVOCE_UPSTREAM_SOCKET` 后，`serve` 将识别和预览请求转发到上游，不加载本机模型。鉴权、热词、替换规则和文字整理保留在本机。上游信任回环连接，因此套接字必须仅限当前用户访问。上游不可达时返回 HTTP 502。Unix 上可用 `cargo build --release --no-default-features` 构建仅支持转发的版本。

Apple Silicon MLX 内存占用（按活动监视器口径；MLX 权重在 GPU 缓冲里，`ps` RSS 会严重偏小）：

| 配置 | 内存 |
|---|---|
| 只加载 Qwen3-ASR 1.7B | 约 2.5 GB |
| 1.7B 加 SenseVoice 预览模型 | 约 5 GB |
| 只加载 Qwen3-ASR 0.6B | 约 1.1 GB |

请求按到达顺序逐个处理。

### 后台常驻

直接执行 `sottovoce service install` 即可自动注册当前用户的常驻服务（macOS 为 LaunchAgent、Linux 为 `systemd --user`、Windows 为用户级计划任务）。仓库里也保留了手动模板：`deploy/sh.asgard.sottovoce.server.plist`（macOS，日志写到 `/tmp/sottovoce.log`）与 `deploy/sottovoce.service`（Linux）。

## 开放给其他机器

在 macOS 或 Windows 桌面端打开「设置 › 服务 › 共享给其他设备」，会列出可用的局域网 / Tailscale 地址和一个令牌（端口上的服务实际接受后才显示）。在另一台 Mac 或 Windows 电脑上选「远程」，填入地址和令牌即可。端口上如果已有外部常驻服务端，沿用它自己的令牌。

单独跑的服务端这样开放：

1. 把监听地址改成 `0.0.0.0`（`--host 0.0.0.0` 或 `SOTTOVOCE_HOST=0.0.0.0`）。
2. 把 `SOTTOVOCE_TOKEN` 设成随机值，比如 `openssl rand -hex 24`。
3. 重启服务，系统防火墙询问时允许传入连接。

远程客户端带上 `Authorization: Bearer <令牌>`。来自 `127.0.0.1` 和 `::1` 的请求免令牌，本机客户端不用改配置。走的是明文 HTTP，请放在 Tailscale 这类可信网络里使用。

## 接口

| 路径 | 用途 |
|---|---|
| `GET /health` | 探活（返回 `ok`、`model`、`backend`、`device`、`instance_id`），免令牌。 |
| `GET /v1/models` | 模型列表。 |
| `POST /v1/audio/transcriptions` | OpenAI 格式的 multipart 上传。 |
| `POST /v1/chat/completions` | 音频放在聊天消息里，与 vLLM 部署 Qwen3-ASR 的格式一致。 |
| `GET /v1/polish/status` | 服务端智能润色状态（脱敏返回，不含 URL、API Key 与提示词）。 |
| `POST /v1/polish` | 使用服务端配置的 LLM 网关（`polish.json`）润色转写文本。 |

`/v1/audio/transcriptions` 的字段：

- **`file`**：音频文件。
- **`language`**：语言代码，如 `zh`。
- **`prompt`**：上下文提示，比如话题或说话人的名字，用来引导识别。
- **`hotwords`**：逗号分隔的热词，是对 OpenAI 接口的扩展。
- **`response_format`**：`json`、`text` 或 `verbose_json`。
- **`model`**：只做兼容，唯一的例外是 `preview` 会改用快速预览模型。预览模型不支持提示词和热词，没加载时返回 400。

`/v1/chat/completions` 把音频放在消息内容里：用 `input_audio`，带 base64 数据和 `format`；或者用 `audio_url` 的 data URI。system 消息作为上下文提示。`stream: true` 可以用，整段结果一次返回。

```sh
curl http://127.0.0.1:8008/v1/chat/completions -H 'Content-Type: application/json' -d '{
  "messages": [{"role": "user", "content": [
    {"type": "input_audio", "input_audio": {"data": "'"$(base64 -i speech.wav)"'", "format": "wav"}}
  ]}]
}'
```

`/v1/polish` 接收 `{"text": "...", "duration": 6.5, "force": false}`。服务端按修改时间自动热加载 `polish.json`（桌面端在本机模式配置智能润色时会自动同步写入），支持低延迟局域网快速网关与 `/models` 已加载检测，在按文本长度自适应的超时预算内（短句 2 秒，长口述最高 10 秒）自动回退主网关，返回 `{"text": "...", "polished": true, "via": "fast"|"main"|"skipped", "elapsed_ms": ...}`。

错误响应沿用 FastAPI 的格式 `{"detail": "..."}`，解不出来的音频返回 400。

## 热词

总被听错的名字写进 `~/.config/sottovoce/hotwords.txt`（Windows 为 `%APPDATA%\Sottovoce\hotwords.txt`，也可以用 `sottovoce hotwords add` 或桌面端设置编辑），保存后下一条请求就生效，不用重启。`#` 后面是注释，文件里有两种行：

```
Sottovoce                     # 热词：让模型往这个词上听
Qwen 3 ASR                    # 热词按念出来的样子写
qwen\s*3[\s-]*asr => Qwen3-ASR   # 替换规则：正则 => 替换成
```

- **热词**对所有定稿识别生效，与请求自带的 `hotwords` 合并。预览模型不支持热词。
- **替换规则**忽略大小写，识别完对文本做替换，定稿与预览都生效。热词只能让模型听对音，写法仍可能在 `Qwen3`、`Qwen 3` 之间摇摆，固定写法靠规则。

热词的力度很大，发音相近的词会被拉过去，哪怕真正说的就是那个相近的词。只放平时不会和常用词撞车的词。新规则写好后，拿几句容易混淆的话试一下，规则写宽了会改掉正常的句子。

## 听写 app

### macOS（`app/`）

原生 SwiftUI 菜单栏 app（macOS 14 及以上，支持英文和简体中文，Sparkle 自动更新）。

- **自定义快捷键录制。** 支持按住说话与轻按免提（Esc 取消）。可录制任意单个修饰键（区分左右 ⌥ / ⌘ / ⌃ / ⇧ 及 `fn`）、功能键或苹果顶排键（含 F5 听写键），以及修饰键组合。缺省为右 ⌥；按住单修饰键时再按其他键会自动取消，避免和快捷键冲突。
- **先说，再选位置。** 在哪儿都能按住开始说，边说边继续看资料，最后点进想输入的地方再松手，文字落到松手那一刻光标所在的输入框里。
- **实时预览与后台分片。** 开实时预览时，快速模型的结果直接写进当前输入框并在松手后原地替换成定稿（不通过辅助功能暴露输入框的 app 会直接粘贴定稿）；关实时预览时，后台 VAD 分片会在说话停顿处提前转写，显著缩短长句松手后的等待时间。
- **智能润色。** 可选接入本地 OpenAI 兼容网关（支持快速局域网网关自动回退）或委托远程服务端的 `/v1/polish`，去赘词、修正中途改口并整理列表，支持设置最短触发时长。
- **先说后选与剪贴板兜底。** 焦点明显不在输入框时（如 Finder 桌面或列表）会等你点进输入框再插入；结果可保留在剪贴板里，不丢字。
- **跟手。** 麦克风用完后保温 2 分钟；开启「麦克风常开」还能保留按下前 0.3 秒的声音。
- **内置或远程。** 缺省由 app 自己跑内置 MLX 服务端，也可填写另一台主机的地址和令牌使用远程服务。

内置服务端的日志在 `~/Library/Logs/Sottovoce/server.log`。从源码编译 macOS app：

```sh
app/build.sh             # 编译打包到 app/build/Sottovoce.app，服务端一起打进去
app/build.sh --install   # 再复制到 /Applications 并重启 app
```

首次编译还要编译 MLX，约 5 分钟。脚本会自动复用匹配的 Developer ID 证书，否则使用独立钥匙串里的自签证书签名；重新编译签名不变，辅助功能和麦克风授权不会失效。

### Windows（`windows/`）

原生 Windows 10 2004+ / Windows 11（x64）托盘听写客户端，采用 **.NET 10 + WinUI 3**（非打包自包含，零 WPF / WinForms 依赖）与 Win32 分层窗口 GDI+ 胶囊浮窗。

- **全局热键与免提模式。** 支持按住说话和轻按切换免提（Esc 取消）；缺省右 Ctrl 以避开 AltGr 冲突，另支持右 Alt、右 Shift、Ctrl+Win 与 F13。
- **实时预览与后台分片。** 在「设置 › 听写」开启「实时预览」后，说话时用快速 SenseVoice 模型在悬浮胶囊 HUD 中实时出字（所有应用通用、不干扰输入法）；关闭时则启用后台 VAD 分片提前转写长句。
- **WASAPI 录音与上屏。** 独立采集线程，配合剪贴板与 `SendInput` 自动粘贴，并在关闭「识别结果留在剪贴板」时自动恢复原剪贴板内容。
- **智能润色与热词。** 支持直连 OpenAI 兼容网关（含局域网快速网关回退）、委托远程 `/v1/polish` 以及内置热词编辑器。
- **远程或本地内置服务。** 远程模式零下载直连局域网 / Tailscale 上的 Mac / Linux / PC 服务端；本地模式运行内置纯 Rust Candle CPU 版 `sottovoce-server.exe`，按需下载模型，也会自动复用端口上已启动的独立或 CUDA 服务端。

源码编译、测试和打包步骤见 [windows/README.md](windows/README.md)。

## 选型依据

2026 年 10 月在 M4 Pro 的 Mac mini 上，从 WenetSpeech 两个测试集各抽 60 句测字错率，越低越好。

| 模型 | test_meeting | test_net | 单句耗时中位数 |
|---|---|---|---|
| **Qwen3-ASR-1.7B-8bit** | 6.64% | 4.23% | 约 260 ms |
| Qwen3-ASR-0.6B-8bit | 6.70% | 6.13% | 约 135 ms |
| SenseVoice-Small | 9.02% | 5.87% | 约 25 ms |
| GLM-ASR-Nano-8bit | 9.08% | 6.04% | 约 270 ms |
| FireRedASR2-AED（MLX） | 4.57% | 7.68% | 约 540 ms |
| whisper-large-v3-turbo | 39.51% | 9.58% | 约 500 ms |

样本量小，一个百分点以内的差距视为噪声。test_meeting 的参考文本保留了「呃」「啊」等语气词，Whisper 会删掉它们，这部分也计入错误。

MLX 版 Qwen3-ASR 与 SenseVoice 的前向逐层移植自 [mlx-audio](https://github.com/Blaizzy/mlx-audio) 0.5.9，同样的音频，Rust 版生成的 token 与 Python 版逐个相同；Candle 后端在 Linux 与 Windows 上实现了相同的模型结构以支持 CPU 与 NVIDIA CUDA 推理。

## 计划

- 请求优先级，让实时听写排在批量任务前面。
- 预编译 NVIDIA CUDA 发行包与带代码签名的 Windows 安装包。

## 致谢

Sottovoce 建立在 [Qwen3-ASR](https://github.com/QwenLM/Qwen3-ASR)、[SenseVoice](https://github.com/FunAudioLLM/SenseVoice)、[MLX](https://github.com/ml-explore/mlx)、[mlx-rs](https://github.com/oxiglade/mlx-rs)、[mlx-audio](https://github.com/Blaizzy/mlx-audio)、[Candle](https://github.com/huggingface/candle)、[Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) 和 [Sparkle](https://sparkle-project.org) 之上。模型权重需要单独下载，各自遵循原有的许可证。

## 许可证

[MIT](LICENSE)
