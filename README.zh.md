<p align="center">
  <img src="media/icon.png" width="128" alt="Sottovoce 图标：一串声波逐渐变弱，最后收成一个点。">
</p>

<h1 align="center">Sottovoce</h1>

<p align="center">
  <strong>轻量级、纯本地的语音识别服务。</strong><br>
  按住说话，松手出字。原生液态玻璃界面，自带 OpenAI 兼容接口。
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT 许可证"></a>
  <img src="https://img.shields.io/badge/platform-macOS%20·%20Windows%20·%20Linux-black" alt="macOS、Windows 与 Linux">
  <img src="https://img.shields.io/badge/built%20with-Rust%20%2B%20MLX%20%2F%20Candle-orange?logo=rust" alt="Rust 与 MLX / Candle 编写">
</p>

<p align="center"><a href="README.md">English</a> ｜ <strong>简体中文</strong></p>

<p align="center"><img src="media/readme/dictation-zh.gif" width="960" alt="一边看 GitHub issue 一边按住右 Option 键说话，然后点回终端里的 Claude Code 松手，整段需求直接出现在它的输入行里。"></p>

Sottovoce 把一台 Apple Silicon Mac 变成语音转文字服务器。语音模型只加载一次、一直待命，一句话说完，大约三分之一秒就能拿到文字。同一台 Mac 上的 app 能用，你的其他电脑也能通过局域网或 Tailscale 来用。录音始终留在你自己的机器上。

名字取自乐谱术语 sotto voce，意思是「压低声音」。

- **识别准确。** 使用开源语音识别模型 [Qwen3-ASR](https://huggingface.co/Qwen/Qwen3-ASR-1.7B)，实测错字比 Whisper 少得多。中文、英文和其他多种语言都能识别。
- **安装简单。** 只有一个 app：打开后选好模型大小，它自己下载模型、自己跑服务端。不用装 Python，也不用开终端。
- **现有工具直接接入。** 支持 OpenAI 语音转文字接口的 app，改一个地址就能用 Sottovoce。
- **记得住你的词。** 总被听错的名字和术语可以加进去，还能指定它们的写法。
- **听写 app。** 按住快捷键说话，松手，文字落进当前输入框。
- **一台服务多台机器用。** 在 Mac mini 上打开共享，MacBook 在 Tailscale 网络里任何地方都能听写。

## 整体结构

```mermaid
flowchart LR
  subgraph Server["Mac mini（Apple Silicon）"]
    A1["Sottovoce app"] -->|启动| S["内置服务端<br/>Qwen3-ASR on MLX<br/>:8008"]
    C1["curl、脚本、机器人"] -->|本机回环，免令牌| S
  end
  A2["MacBook 上的 Sottovoce app"] -->|局域网 / Tailscale + 令牌| S
  C2["任意 OpenAI 兼容客户端"] -->|局域网 / Tailscale + 令牌| S
```

服务端支持 **macOS（Apple Silicon，MLX）**、**Linux（Candle CPU / NVIDIA CUDA）** 和 **Windows（Candle CPU / NVIDIA CUDA）**。桌面听写客户端提供 **macOS（`app/`，SwiftUI）** 与 **Windows（`windows/`，.NET 10 + WinUI 3）** 两个版本；Linux 仅提供命令行与服务端模式。无独显的 Windows 电脑可直接在远程模式下连接局域网或 Tailscale 上的 Mac / Linux 服务端，无需本地下载模型。

## 安装

需要一台 macOS 14 及以上的 Apple Silicon Mac。

1. 从 [Releases](https://github.com/hotic/sottovoce/releases/latest) 下载 `Sottovoce-<版本>.dmg`，打开后把 Sottovoce 拖进「应用程序」。app 经过了苹果的公证，打开时不会弹警告。
2. 打开 Sottovoce，它待在菜单栏里。按欢迎窗口的提示，允许辅助功能和麦克风权限。
3. 选一个模型大小，点「下载」。下载可以放到后台：菜单栏图标会显示进度，模型就绪后欢迎窗口会回来。
4. 按住右 ⌥ 说话，松手。

安装包本身约 30 MB，模型不在里面。首次启动时，app 会从 Hugging Face 下载需要的模型，只下一次：

| 模型 | 下载大小 | 用途 |
|---|---|---|
| `mlx-community/Qwen3-ASR-1.7B-8bit` | 2.3 GB | 缺省，最准 |
| `mlx-community/Qwen3-ASR-0.6B-8bit` | 1.0 GB | 更轻，准确度略低；在欢迎窗口或「设置 › 服务」里选 |
| `mlx-community/SenseVoiceSmall` | 0.9 GB | 实时预览要用；关掉实时预览就不下 |

模型存放在 `~/.cache/huggingface/hub`，和 `huggingface-cli` 用的是同一个位置，已经下过的模型不会重复下载。下载中断后会接着下。连不上 huggingface.co 时，app 会改用 hf-mirror.com 镜像。

app 会自己保持最新：每天检查一次本仓库的 Releases，有新版本就在后台下载，下次退出时装好。更新包带签名，没签名或签名不对的一律不装。不想自动更新，可以在「设置 › 通用」里关掉「自动更新」；菜单里的「检查更新…」会立刻检查一次。

## 不用 app，单独跑服务端

服务端也是一个独立的命令行程序，适合没人登录的 Mac 或脚本调用。编译需要 [Rust](https://rustup.rs) 和 Xcode。

```sh
xcodebuild -downloadComponent MetalToolchain      # 只需一次：编译 MLX 的 Metal 内核要用
huggingface-cli download mlx-community/Qwen3-ASR-1.7B-8bit
huggingface-cli download mlx-community/SenseVoiceSmall   # 可选，实时预览要用

cargo build --release        # 首次构建要从源码编译 MLX，约 5 分钟
target/release/sottovoce     # 没下 SenseVoice 时加 --preview-model=
```

然后转写一个文件：

```sh
curl -F file=@speech.m4a http://127.0.0.1:8008/v1/audio/transcriptions
```

单独跑时，服务端从不下载模型。`--model` 可以是本地目录，也可以是 Hugging Face 仓库名，按仓库名时从 `~/.cache/huggingface/hub` 读取。已经是 16 kHz 单声道 16 bit 的 WAV 直接读取；MP3、M4A / AAC、CAF、Opus 等其他格式要经过 ffmpeg 解码，要传这些格式就先 `brew install ffmpeg`。听写 app 发的都是这种 WAV，用不到 ffmpeg。

app 的服务端默认监听 8008 端口，和其他程序冲突时可以在「设置 › 服务」里改。端口上已经有 Sottovoce 服务端在跑时，app 直接用它，不再自己启动。

### 参数

每个参数都有对应的环境变量，写在 LaunchAgent 里更方便。

| 参数 | 环境变量 | 缺省值 |
|---|---|---|
| `--host` | `SOTTOVOCE_HOST` | `127.0.0.1` |
| `--port` | `SOTTOVOCE_PORT` | `8008` |
| `--model` | `SOTTOVOCE_MODEL` | `mlx-community/Qwen3-ASR-1.7B-8bit` |
| `--preview-model` | `SOTTOVOCE_PREVIEW_MODEL` | `mlx-community/SenseVoiceSmall`，传空字符串不加载 |
| `--language` | `SOTTOVOCE_LANGUAGE` | 自动检测；设成 `zh` 等可固定语言 |
| `--hotwords` | `SOTTOVOCE_HOTWORDS` | `~/.config/sottovoce/hotwords.txt`，传空字符串不用 |
| `--ffmpeg` | `SOTTOVOCE_FFMPEG` | `/opt/homebrew/bin/ffmpeg` |
| | `SOTTOVOCE_TOKEN` | 不设；非本机客户端需要带的 Bearer 令牌 |

内存占用按活动监视器的口径。MLX 把权重放在 GPU 缓冲里，`ps` 看到的数字会严重偏小。

| 配置 | 内存 |
|---|---|
| 只加载 Qwen3-ASR 1.7B | 约 2.5 GB |
| 1.7B 加 SenseVoice 预览模型 | 约 5 GB |
| 只加载 Qwen3-ASR 0.6B | 约 1.1 GB |

请求按到达顺序逐个处理。

### 命令行与服务管理（macOS / Linux / Windows）

直接传参启动服务端（`sottovoce --host ... --port ...`）保持完全兼容；同时提供一组不加载模型即可执行的管理子命令：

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

Linux 与 Windows 上默认 `cargo build --release` 生成零外部 DLL 依赖的纯 CPU 版本；有 NVIDIA 显卡与 CUDA Toolkit 时可用 `cargo build --release --features candle-cuda` 编译 CUDA 版本。Linux 服务模板见 `deploy/sottovoce.service`，Windows 桌面客户端说明见 `windows/README.md`。

### 后台常驻

`deploy/sh.asgard.sottovoce.server.plist` 是 LaunchAgent 模板，登录时启动服务，崩溃后自动拉起。安装命令写在文件开头的注释里。日志写到 `/tmp/sottovoce.log`，每次转写一行。

## 开放给其他机器

在 app 里打开「设置 › 服务 › 共享给其他设备」，会列出这台 Mac 的地址和一个令牌，令牌要等端口上的服务接受了才显示。在另一台 Mac 上选「远程」，填其中一个地址和令牌。端口上如果已经有服务在听（比如 LaunchAgent），用的是它自己的令牌：app 能从已安装的 LaunchAgent 里读到、并且服务端接受，才显示那份，否则说明这个令牌会被拒绝。

单独跑的服务端这样开放：

1. 把监听地址改成 `0.0.0.0`。
2. 把 `SOTTOVOCE_TOKEN` 设成随机值，比如用 `openssl rand -hex 24` 生成。
3. 重启服务，macOS 防火墙询问时允许传入连接。

远程客户端带上 `Authorization: Bearer <令牌>`。来自 `127.0.0.1` 和 `::1` 的请求免令牌，本机客户端不用改配置。走的是明文 HTTP，请放在 Tailscale 这类可信网络里用。

## 接口

| 路径 | 用途 |
|---|---|
| `GET /health` | 探活，免令牌。 |
| `GET /v1/models` | 模型列表。 |
| `POST /v1/audio/transcriptions` | OpenAI 格式的 multipart 上传。 |
| `POST /v1/chat/completions` | 音频放在聊天消息里，与 vLLM 部署 Qwen3-ASR 的格式一致。 |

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

错误响应沿用 FastAPI 的格式 `{"detail": "..."}`，解不出来的音频返回 400。

## 热词

总被听错的名字写进 `~/.config/sottovoce/hotwords.txt`，保存后下一条请求就生效，不用重启。`#` 后面是注释，文件里有两种行：

```
Sottovoce                     # 热词：让模型往这个词上听
Qwen 3 ASR                    # 热词按念出来的样子写
qwen\s*3[\s-]*asr => Qwen3-ASR   # 替换规则：正则 => 替换成
```

- **热词**对所有定稿识别生效，与请求自带的 `hotwords` 合并。预览模型不支持热词。
- **替换规则**忽略大小写，识别完对文本做替换，定稿与预览都生效。热词只能让模型听对音，写法仍可能在 `Qwen3`、`Qwen 3` 之间摇摆，固定写法靠规则。

热词的力度很大，发音相近的词会被拉过去，哪怕真正说的就是那个相近的词。只放平时不会和常用词撞车的词。新规则写好后，拿几句容易混淆的话试一下，规则写宽了会改掉正常的句子。

## 听写 app

`app/` 是一个 macOS 菜单栏 app，SwiftUI 编写，没有第三方依赖，需要 macOS 14 及以上，界面支持英文和简体中文。

- **按住说话。** 按住快捷键说话，松手结束。缺省是右 ⌥，也可以选右 ⌘、右 ⌃、右 ⇧ 或 fn。按住时又按了别的键，视为组合键并取消录音。
- **先说，再选位置。** 在哪儿都能按住开始说，边说边继续看资料，最后点进想输入的地方再松手。文字会落在松手那一刻光标所在的输入框里。
- **免提。** 可以开启「轻按开启免提」：轻按一下开始，再按一下结束，Esc 取消。
- **实时预览。** 说话时，快速模型的结果直接写进当前输入框，松手后原地替换成定稿。不通过辅助功能暴露输入框的 app（很多 Electron app 都是这样）在松手后直接粘贴定稿。
- **先说后选。** 焦点明显不在输入框时，比如 Finder 桌面或文件列表，app 会等你点进一个输入框再插入。60 秒内没点就放进剪贴板。
- **剪贴板兜底。** 识别结果可以留在剪贴板里，插入失败或中途取消都不会丢字。
- **跟手。** 麦克风用完后保温 2 分钟。开启「麦克风常开」还能保留按下前 0.3 秒的声音。
- **内置或远程。** 缺省由 app 自己跑服务端：随 app 启动，退出 app 时一起停。也可以填另一台 Mac 的地址和令牌，改用它的服务。

内置服务端的日志在 `~/Library/Logs/Sottovoce/server.log`。从源码编译 app：

```sh
app/build.sh             # 编译打包到 app/build/Sottovoce.app，服务端一起打进去
app/build.sh --install   # 再复制到 /Applications 并重启 app
```

首次编译还要编译 MLX，约 5 分钟。从源码编译的 app 用打包脚本在独立钥匙串里创建的自签证书签名，重新编译后签名不变，辅助功能和麦克风授权不会失效。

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

Qwen3-ASR 与 SenseVoice 的前向逐层移植自 [mlx-audio](https://github.com/Blaizzy/mlx-audio) 0.5.9。同样的音频，Rust 版生成的 token 与 Python 版逐个相同。

## 计划

- Windows 原生听写客户端，连接 Sottovoce 服务。
- 请求优先级，让实时听写排在批量任务前面。

## 致谢

Sottovoce 建立在 [Qwen3-ASR](https://github.com/QwenLM/Qwen3-ASR)、[SenseVoice](https://github.com/FunAudioLLM/SenseVoice)、[MLX](https://github.com/ml-explore/mlx)、[mlx-rs](https://github.com/oxiglade/mlx-rs) 和 [mlx-audio](https://github.com/Blaizzy/mlx-audio) 之上，自动更新用的是 [Sparkle](https://sparkle-project.org)。模型权重需要单独下载，各自遵循原有的许可证。

## 许可证

[MIT](LICENSE)
