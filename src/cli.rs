//! Dual-track CLI: 100% backward-compatible direct server launch plus clean service control subcommands.
//!
//! Subcommands (`start`, `stop`, `restart`, `status`, `health`, `transcribe`, `models`, `hotwords`, `service`)
//! are dispatched before any backend/model initialization so control commands stay instant and work even
//! when no local model is downloaded.

use std::fs::{self, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::net::{IpAddr, SocketAddr};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::Arc;
use std::time::{Duration, Instant};

use anyhow::{anyhow, bail, Context, Result};
use clap::{Args, Parser, Subcommand};
use reqwest::header::AUTHORIZATION;
use reqwest::Client;
use serde_json::{json, Value};

use crate::engine::EngineConfig;
use crate::hotwords::HotwordsFile;
use crate::instance::{
    cleanup_stale_meta, default_log_path, is_process_alive, lock_path, read_meta,
    request_graceful_stop, wait_for_lock_release, FileLock, InstanceGuard, InstanceMeta,
    ShutdownSignal,
};
use crate::model_store::{
    default_main_model, default_preview_model, download_model, is_model_complete,
    list_cached_models, platform_presets, resolve_alias, DownloadEvent, DownloadOptions,
};
use crate::paths;
use crate::polish::PolishService;
use crate::server::{router, AppState, Recognition};
use crate::service::{self, ServiceSpec};

#[derive(Parser, Debug)]
#[command(
    name = "sottovoce",
    version,
    about = "Sottovoce: local speech recognition server and CLI",
    args_conflicts_with_subcommands = true
)]
pub struct Cli {
    #[command(subcommand)]
    pub command: Option<Cmd>,
    /// Legacy/direct invocation flags: running `sottovoce [flags]` with no subcommand runs `serve`.
    #[command(flatten)]
    pub serve: ServeArgs,
}

#[derive(Args, Debug, Clone)]
pub struct ServeArgs {
    #[arg(long, env = "SOTTOVOCE_HOST", default_value = "127.0.0.1")]
    pub host: String,
    #[arg(long, env = "SOTTOVOCE_PORT", default_value_t = 8008)]
    pub port: u16,
    #[arg(long, env = "SOTTOVOCE_MODEL", default_value_t = default_main_model().to_string())]
    pub model: String,
    /// Fast model for live dictation previews; pass an empty string to skip loading it
    #[arg(long, env = "SOTTOVOCE_PREVIEW_MODEL", default_value_t = default_preview_model().to_string())]
    pub preview_model: String,
    /// Default language, e.g. zh; auto-detected when unset
    #[arg(long, env = "SOTTOVOCE_LANGUAGE")]
    pub language: Option<String>,
    /// Optional load-time quantization override (MLX: 4bit/5bit/6bit/8bit[-gN]; Candle: auto/none/q8_0)
    #[arg(long, env = "SOTTOVOCE_QUANT")]
    pub quant: Option<String>,
    /// Inference device preference (`auto`, `cpu`, `cuda`, `cuda:0`, `metal`)
    #[arg(long, env = "SOTTOVOCE_DEVICE", default_value = "auto")]
    pub device: String,
    /// Global hotwords file, one per line, changes apply immediately; pass an empty string to disable
    #[arg(long, env = "SOTTOVOCE_HOTWORDS", default_value_t = default_hotwords_arg())]
    pub hotwords: String,
    /// Server-side polish configuration file (JSON), reloaded by mtime; pass an empty string to disable
    #[arg(long, env = "SOTTOVOCE_POLISH_CONFIG", default_value_t = default_polish_arg())]
    pub polish_config: String,
    #[arg(long, env = "SOTTOVOCE_FFMPEG", default_value_os_t = paths::default_ffmpeg_path())]
    pub ffmpeg: PathBuf,
    /// Set by desktop clients: exit cleanly when the parent process exits
    #[arg(long, hide = true)]
    pub exit_with_parent: bool,
    /// Explicit parent PID for `--exit-with-parent` (avoids startup PID snapshot race on Windows/Unix)
    #[arg(long, hide = true)]
    pub parent_pid: Option<u32>,
}

fn default_hotwords_arg() -> String {
    paths::default_hotwords_path().to_string_lossy().into_owned()
}

fn default_polish_arg() -> String {
    paths::default_polish_config_path().to_string_lossy().into_owned()
}

#[derive(Subcommand, Debug)]
pub enum Cmd {
    /// Run the HTTP speech recognition server in the foreground
    Serve(ServeArgs),
    /// Start the server in the background and wait until it is ready
    Start {
        #[command(flatten)]
        serve: ServeArgs,
        /// Log file path (defaults to the platform log directory)
        #[arg(long)]
        log_file: Option<PathBuf>,
        /// Maximum seconds to wait for the server to become healthy (0 = do not wait)
        #[arg(long, default_value_t = 120)]
        wait_seconds: u64,
    },
    /// Gracefully stop a background server started with `sottovoce start`
    Stop {
        #[arg(long, env = "SOTTOVOCE_PORT", default_value_t = 8008)]
        port: u16,
        /// Allow stopping an instance not started by `sottovoce start` (still requires port lock & identity check)
        #[arg(long)]
        force: bool,
        /// Seconds to wait for clean shutdown
        #[arg(long, default_value_t = 15)]
        timeout: u64,
    },
    /// Restart the background server on the given port
    Restart {
        #[command(flatten)]
        serve: ServeArgs,
        /// Reuse flags saved by the previous `start` when only `--port` is supplied
        #[arg(long)]
        reuse_args: bool,
        #[arg(long)]
        log_file: Option<PathBuf>,
        #[arg(long, default_value_t = 120)]
        wait_seconds: u64,
    },
    /// Show server process, lock, health, and configuration status
    Status {
        #[arg(long, env = "SOTTOVOCE_HOST", default_value = "127.0.0.1")]
        host: String,
        #[arg(long, env = "SOTTOVOCE_PORT", default_value_t = 8008)]
        port: u16,
        #[arg(long)]
        json: bool,
    },
    /// Probe `/health` (and `/v1/models` when token is provided); exits 0 when healthy
    Health {
        #[arg(long, default_value = "http://127.0.0.1:8008")]
        url: String,
        #[arg(long, env = "SOTTOVOCE_TOKEN", hide_env_values = true)]
        token: Option<String>,
    },
    /// Transcribe a local audio file against a running Sottovoce server
    Transcribe {
        file: PathBuf,
        #[arg(long, default_value = "http://127.0.0.1:8008")]
        url: String,
        #[arg(long, env = "SOTTOVOCE_TOKEN", hide_env_values = true)]
        token: Option<String>,
        #[arg(long)]
        language: Option<String>,
        #[arg(long)]
        prompt: Option<String>,
        #[arg(long)]
        hotwords: Option<String>,
        #[arg(long, default_value = "text")]
        format: String,
        /// Send to the fast preview model (`model=preview`)
        #[arg(long)]
        preview: bool,
    },
    /// Inspect and download speech models in the shared Hugging Face cache
    Models {
        #[command(subcommand)]
        action: ModelsCmd,
    },
    /// View or edit the global hotwords and replacement rules file
    Hotwords {
        #[command(subcommand)]
        action: HotwordsCmd,
        #[arg(long, env = "SOTTOVOCE_HOTWORDS", default_value_t = default_hotwords_arg())]
        file: String,
    },
    /// Manage the OS-native per-user background service (systemd / LaunchAgent / Scheduled Task)
    Service {
        #[command(subcommand)]
        action: ServiceCmd,
    },
}

#[derive(Subcommand, Debug)]
pub enum ModelsCmd {
    /// List recommended platform presets and cached local models
    List {
        #[arg(long)]
        json: bool,
    },
    /// Download a model preset (`0.6b`, `1.7b`, `preview`) or Hugging Face repo id
    Download {
        /// Preset alias (`0.6b`, `1.7b`, `preview`) or Hugging Face repo (`org/name`)
        model: String,
        /// Override Hugging Face endpoint (e.g. `https://hf-mirror.com`)
        #[arg(long)]
        endpoint: Option<String>,
        /// Emit newline-delimited JSON progress events on stdout (used by desktop apps)
        #[arg(long)]
        json_progress: bool,
    },
}

#[derive(Subcommand, Debug)]
pub enum HotwordsCmd {
    /// Print the active hotwords file path
    Path,
    /// Print the contents of the hotwords file
    Show,
    /// Append a hotword or `regex => replacement` rule
    Add {
        entry: String,
    },
}

#[derive(Subcommand, Debug)]
pub enum ServiceCmd {
    /// Install and enable the per-user background service
    Install {
        #[arg(long, env = "SOTTOVOCE_HOST", default_value = "127.0.0.1")]
        host: String,
        #[arg(long, env = "SOTTOVOCE_PORT", default_value_t = 8008)]
        port: u16,
        #[arg(long, env = "SOTTOVOCE_MODEL", default_value_t = default_main_model().to_string())]
        model: String,
        #[arg(long, env = "SOTTOVOCE_PREVIEW_MODEL", default_value_t = default_preview_model().to_string())]
        preview_model: String,
        #[arg(long, env = "SOTTOVOCE_LANGUAGE")]
        language: Option<String>,
        #[arg(long, env = "SOTTOVOCE_QUANT")]
        quant: Option<String>,
        #[arg(long, env = "SOTTOVOCE_DEVICE", default_value = "auto")]
        device: String,
        /// Overwrite an existing service definition
        #[arg(long)]
        force: bool,
    },
    /// Disable and remove the per-user background service (preserves models and config)
    Uninstall,
    /// Show OS service installation and runtime status
    Status,
}

pub fn run(cli: Cli) -> Result<()> {
    match cli.command {
        None => run_serve(cli.serve),
        Some(Cmd::Serve(args)) => run_serve(args),
        Some(Cmd::Start {
            serve,
            log_file,
            wait_seconds,
        }) => run_start(serve, log_file, wait_seconds),
        Some(Cmd::Stop { port, force, timeout }) => run_stop(port, force, timeout),
        Some(Cmd::Restart {
            serve,
            reuse_args,
            log_file,
            wait_seconds,
        }) => run_restart(serve, reuse_args, log_file, wait_seconds),
        Some(Cmd::Status { host, port, json }) => run_status(&host, port, json),
        Some(Cmd::Health { url, token }) => run_health(&url, token.as_deref()),
        Some(Cmd::Transcribe {
            file,
            url,
            token,
            language,
            prompt,
            hotwords,
            format,
            preview,
        }) => run_transcribe(
            &file,
            &url,
            token.as_deref(),
            language.as_deref(),
            prompt.as_deref(),
            hotwords.as_deref(),
            &format,
            preview,
        ),
        Some(Cmd::Models { action }) => run_models(action),
        Some(Cmd::Hotwords { action, file }) => run_hotwords(action, &file),
        Some(Cmd::Service { action }) => run_service(action),
    }
}

/// Parse listen host + port safely for both IPv4 and IPv6 (`::1`, `[::1]`, `localhost`, `0.0.0.0`).
pub fn parse_listen_addr(host: &str, port: u16) -> Result<SocketAddr> {
    let trimmed = host.trim();
    let normalized = if trimmed.eq_ignore_ascii_case("localhost") {
        "127.0.0.1"
    } else {
        trimmed.trim_start_matches('[').trim_end_matches(']')
    };
    let ip: IpAddr = normalized
        .parse()
        .with_context(|| format!("invalid listen host: {host:?} (expected an IPv4/IPv6 address or localhost)"))?;
    Ok(SocketAddr::new(ip, port))
}

fn local_probe_url(host: &str, port: u16) -> String {
    let trimmed = host.trim().trim_start_matches('[').trim_end_matches(']');
    if trimmed == "0.0.0.0" || trimmed.eq_ignore_ascii_case("localhost") || trimmed.is_empty() {
        format!("http://127.0.0.1:{port}")
    } else if trimmed == "::" || trimmed == "::1" {
        format!("http://[::1]:{port}")
    } else if trimmed.contains(':') {
        format!("http://[{trimmed}]:{port}")
    } else {
        format!("http://{trimmed}:{port}")
    }
}

fn direct_client(timeout: Duration) -> Result<Client> {
    Ok(Client::builder().no_proxy().timeout(timeout).build()?)
}

fn init_server_logger() {
    let _ = env_logger::Builder::new()
        .filter_level(log::LevelFilter::Info)
        .format(|buf, r| {
            let now = chrono::Local::now();
            writeln!(
                buf,
                "{},{:03} {} {}",
                now.format("%Y-%m-%d %H:%M:%S"),
                now.timestamp_subsec_millis(),
                r.level(),
                r.args()
            )
        })
        .try_init();
}

fn run_serve(args: ServeArgs) -> Result<()> {
    init_server_logger();
    let addr = parse_listen_addr(&args.host, args.port)?;

    let token = std::env::var("SOTTOVOCE_TOKEN").ok().filter(|t| !t.is_empty());
    if !addr.ip().is_loopback() && token.is_none() {
        log::warn!(
            "listening on {} without SOTTOVOCE_TOKEN; anyone on the network can call the API",
            args.host
        );
    }

    let instance_id = std::env::var("SOTTOVOCE_INSTANCE_ID")
        .ok()
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| uuid::Uuid::new_v4().simple().to_string());
    let managed_by = std::env::var("SOTTOVOCE_MANAGED_BY")
        .ok()
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| {
            if args.exit_with_parent {
                "desktop".to_string()
            } else {
                "foreground".to_string()
            }
        });
    let saved_launch_args = std::env::var("SOTTOVOCE_LAUNCH_ARGS_JSON")
        .ok()
        .and_then(|raw| serde_json::from_str::<Vec<String>>(&raw).ok())
        .unwrap_or_default();
    let log_path = std::env::var("SOTTOVOCE_LOG_PATH").ok().filter(|s| !s.is_empty());

    let meta = InstanceMeta {
        pid: std::process::id(),
        instance_id: instance_id.clone(),
        host: args.host.clone(),
        port: args.port,
        exe_path: std::env::current_exe()
            .map(|p| p.display().to_string())
            .unwrap_or_default(),
        started_at: chrono::Utc::now().to_rfc3339(),
        managed_by,
        launch_args: saved_launch_args,
        log_path,
        auth_required: token.is_some(),
    };

    // Install shutdown watchers (including Windows named stop event) BEFORE publishing the lock/metadata
    // so `sottovoce stop` can never observe metadata before the stop event exists.
    let shutdown = ShutdownSignal::new();
    shutdown.install_watchers(&instance_id, args.exit_with_parent, args.parent_pid)?;

    // Acquire per-port OS lock BEFORE loading multi-GB models so duplicate launches fail immediately.
    let _instance_guard = InstanceGuard::acquire(&meta)?;

    #[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
    use_bundled_metallib()?;

    if shutdown.is_triggered() {
        return Ok(());
    }

    let model_id = resolve_alias(&args.model);
    let preview_id = Some(args.preview_model.trim())
        .filter(|m| !m.is_empty())
        .map(resolve_alias);
    let language = args.language.filter(|l| !l.trim().is_empty());
    let quant = args.quant.filter(|q| !q.trim().is_empty());

    let recognition = Recognition::start(EngineConfig {
        model_id,
        preview_id,
        default_language: language,
        quant,
        device: args.device.clone(),
    })?;

    if shutdown.is_triggered() {
        return Ok(());
    }

    let hotwords = HotwordsFile::new(paths::resolve_optional_path(&args.hotwords));
    let polish = PolishService::new(paths::resolve_optional_path(&args.polish_config));
    let state = Arc::new(AppState {
        recognition,
        token,
        hotwords,
        polish,
        ffmpeg: args.ffmpeg,
        instance_id,
    });

    let rt = tokio::runtime::Builder::new_multi_thread().enable_all().build()?;
    rt.block_on(async move {
        let listener = tokio::net::TcpListener::bind(addr)
            .await
            .with_context(|| format!("failed to listen on {addr}"))?;
        log::info!("listening on http://{addr}");
        let app = router(state).into_make_service_with_connect_info::<SocketAddr>();
        let sig = shutdown.clone();
        axum::serve(listener, app)
            .with_graceful_shutdown(async move {
                sig.wait().await;
            })
            .await?;
        Ok(())
    })
}

#[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
fn use_bundled_metallib() -> Result<()> {
    let exe = std::env::current_exe().context("failed to locate the server executable")?;
    let Some(lib) = exe
        .parent()
        .and_then(|d| d.parent())
        .map(|c| c.join("Resources/mlx.metallib"))
    else {
        return Ok(());
    };
    if lib.is_file() {
        mlx_rs::metal::set_metallib_path(lib.to_string_lossy()).map_err(|e| anyhow!("{e}"))?;
        log::info!("using the bundled Metal kernels: {}", lib.display());
    }
    Ok(())
}

fn serialize_serve_flags(args: &ServeArgs) -> Vec<String> {
    let mut out = vec![
        "--host".into(),
        args.host.clone(),
        "--port".into(),
        args.port.to_string(),
        "--model".into(),
        args.model.clone(),
        format!("--preview-model={}", args.preview_model),
        "--device".into(),
        args.device.clone(),
        "--hotwords".into(),
        args.hotwords.clone(),
        "--polish-config".into(),
        args.polish_config.clone(),
        "--ffmpeg".into(),
        args.ffmpeg.to_string_lossy().into_owned(),
    ];
    if let Some(lang) = args.language.as_deref() {
        out.push(format!("--language={lang}"));
    }
    if let Some(q) = args.quant.as_deref() {
        out.push(format!("--quant={q}"));
    }
    out
}

fn run_start(serve: ServeArgs, log_file: Option<PathBuf>, wait_seconds: u64) -> Result<()> {
    let _ = parse_listen_addr(&serve.host, serve.port)?;
    let lp = lock_path(serve.port);
    if FileLock::is_locked(&lp)? {
        if let Some(meta) = read_meta(serve.port) {
            bail!(
                "Sottovoce server is already running on port {} (pid {}, managed_by={})",
                serve.port,
                meta.pid,
                meta.managed_by
            );
        }
        bail!("port {} lock ({}) is already held by another Sottovoce instance", serve.port, lp.display());
    }

    let exe = std::env::current_exe().context("failed to determine current executable path")?;
    let log_path = log_file.unwrap_or_else(|| default_log_path(serve.port));
    if let Some(parent) = log_path.parent() {
        fs::create_dir_all(parent)?;
    }
    let stdout_file = OpenOptions::new().create(true).append(true).open(&log_path)?;
    let stderr_file = stdout_file.try_clone()?;

    let instance_id = uuid::Uuid::new_v4().simple().to_string();
    let flag_args = serialize_serve_flags(&serve);
    let launch_args_json = serde_json::to_string(&flag_args)?;

    let mut cmd = Command::new(&exe);
    cmd.arg("serve")
        .args(&flag_args)
        .env("SOTTOVOCE_INSTANCE_ID", &instance_id)
        .env("SOTTOVOCE_MANAGED_BY", "cli-start")
        .env("SOTTOVOCE_LAUNCH_ARGS_JSON", &launch_args_json)
        .env("SOTTOVOCE_LOG_PATH", log_path.display().to_string())
        .stdin(Stdio::null())
        .stdout(Stdio::from(stdout_file))
        .stderr(Stdio::from(stderr_file));

    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        // Detach into its own session so closing the terminal does not send SIGHUP.
        // SAFETY: `setsid()` is async-signal-safe and called in child before exec.
        unsafe {
            cmd.pre_exec(|| {
                libc::setsid();
                Ok(())
            });
        }
    }
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        const DETACHED_PROCESS: u32 = 0x0000_0008;
        cmd.creation_flags(CREATE_NO_WINDOW | DETACHED_PROCESS);
    }

    let mut child = cmd.spawn().with_context(|| format!("failed to spawn {}", exe.display()))?;
    let pid = child.id();

    if wait_seconds == 0 {
        println!(
            "Started Sottovoce in background (pid {pid}, port {}, log: {})",
            serve.port,
            log_path.display()
        );
        return Ok(());
    }

    let rt = tokio::runtime::Builder::new_current_thread().enable_all().build()?;
    let probe_base = local_probe_url(&serve.host, serve.port);
    let client = direct_client(Duration::from_secs(2))?;
    let deadline = Instant::now() + Duration::from_secs(wait_seconds);

    loop {
        if let Some(status) = child.try_wait()? {
            let tail = read_log_tail(&log_path, 15);
            bail!(
                "Sottovoce server exited during startup ({status}); see {}\n{tail}",
                log_path.display()
            );
        }
        let ready = rt.block_on(probe_health_json(&client, &probe_base));
        if let Some(val) = ready {
            // Confirm this health response belongs to the instance we spawned, not an unrelated server.
            if val.get("instance_id").and_then(Value::as_str) == Some(instance_id.as_str()) {
                let model = val.get("model").and_then(Value::as_str).unwrap_or("?");
                let backend = val.get("backend").and_then(Value::as_str).unwrap_or("?");
                let device = val.get("device").and_then(Value::as_str).unwrap_or("?");
                println!(
                    "Sottovoce is ready on {probe_base} (pid {pid}, {backend}/{device}, model={model}, log: {})",
                    log_path.display()
                );
                return Ok(());
            }
        }
        if Instant::now() >= deadline {
            bail!(
                "timed out after {wait_seconds}s waiting for Sottovoce (pid {pid}) on {probe_base}; check {}",
                log_path.display()
            );
        }
        std::thread::sleep(Duration::from_millis(250));
    }
}

fn run_stop(port: u16, force: bool, timeout: u64) -> Result<()> {
    let lp = lock_path(port);
    let locked = FileLock::is_locked(&lp)?;
    let Some(meta) = read_meta(port) else {
        if locked {
            bail!(
                "port {port} lock is held, but metadata file is missing; cannot verify process identity safely"
            );
        }
        println!("No managed Sottovoce server is running on port {port}.");
        return Ok(());
    };
    if !locked || !is_process_alive(meta.pid) {
        if cleanup_stale_meta(port, &meta.instance_id)? {
            println!("Cleaned up stale state for port {port}; no Sottovoce server is running.");
            return Ok(());
        }
        bail!(
            "port {port} state changed concurrently while checking stale metadata; re-run `sottovoce status --port {port}`"
        );
    }
    if meta.managed_by != "cli-start" && !force {
        bail!(
            "Sottovoce on port {port} (pid {}) is managed by {:?}, not `sottovoce start`; stop it via its owner or pass --force",
            meta.pid,
            meta.managed_by
        );
    }

    // If `/health` responds, require an explicit matching `instance_id` (refuse missing or mismatched IDs).
    let rt = tokio::runtime::Builder::new_current_thread().enable_all().build()?;
    let client = direct_client(Duration::from_secs(1))?;
    let probe_base = local_probe_url(&meta.host, meta.port);
    if let Some(health) = rt.block_on(probe_health_json(&client, &probe_base)) {
        match health.get("instance_id").and_then(Value::as_str) {
            Some(live_id) if live_id == meta.instance_id => {}
            Some(live_id) => {
                bail!(
                    "instance mismatch on port {port}: metadata has {}, live server reports {live_id}; refusing to signal pid {}",
                    meta.instance_id,
                    meta.pid
                );
            }
            None => {
                bail!(
                    "live server on port {port} did not report an instance_id in /health; refusing to signal pid {}",
                    meta.pid
                );
            }
        }
    }

    request_graceful_stop(&meta)?;
    if wait_for_lock_release(port, Duration::from_secs(timeout))? {
        println!("Stopped Sottovoce on port {port} (pid {}).", meta.pid);
        Ok(())
    } else {
        bail!(
            "sent stop signal to pid {}, but port {port} lock was still held after {timeout}s",
            meta.pid
        );
    }
}

fn run_restart(serve: ServeArgs, reuse_args: bool, log_file: Option<PathBuf>, wait_seconds: u64) -> Result<()> {
    let prev = read_meta(serve.port);

    // Resolve and validate the target launch arguments BEFORE stopping the currently running server.
    let (target_serve, chosen_log) = if reuse_args {
        if let Some(ref meta) = prev {
            if !meta.launch_args.is_empty() {
                let mut argv = vec!["sottovoce".to_string(), "serve".to_string()];
                argv.extend(meta.launch_args.clone());
                let parsed = Cli::try_parse_from(argv)?;
                if let Some(Cmd::Serve(saved)) = parsed.command {
                    let addr = parse_listen_addr(&saved.host, saved.port)?;
                    let has_token = std::env::var("SOTTOVOCE_TOKEN")
                        .ok()
                        .is_some_and(|t| !t.is_empty());
                    if !has_token && (meta.auth_required || !addr.ip().is_loopback()) {
                        bail!(
                            "refusing to restart authenticated/non-loopback server ({}) without SOTTOVOCE_TOKEN set in the current environment",
                            saved.host
                        );
                    }
                    let log = log_file.or_else(|| meta.log_path.clone().map(PathBuf::from));
                    (saved, log)
                } else {
                    (serve, log_file)
                }
            } else {
                (serve, log_file)
            }
        } else {
            (serve, log_file)
        }
    } else {
        (serve, log_file)
    };

    let _ = parse_listen_addr(&target_serve.host, target_serve.port)?;
    if FileLock::is_locked(&lock_path(target_serve.port))? {
        run_stop(target_serve.port, false, 15)?;
    }
    run_start(target_serve, chosen_log, wait_seconds)
}

fn run_status(host: &str, port: u16, as_json: bool) -> Result<()> {
    let lp = lock_path(port);
    let locked = FileLock::is_locked(&lp)?;
    let meta = read_meta(port);
    let probe_base = local_probe_url(host, port);
    let rt = tokio::runtime::Builder::new_current_thread().enable_all().build()?;
    let client = direct_client(Duration::from_secs(2))?;
    let health = rt.block_on(probe_health_json(&client, &probe_base));

    if as_json {
        println!(
            "{}",
            serde_json::to_string_pretty(&json!({
                "url": probe_base,
                "lock_held": locked,
                "managed": meta,
                "healthy": health.as_ref().and_then(|v| v.get("ok")).and_then(Value::as_bool) == Some(true),
                "health": health,
                "hotwords_path": paths::default_hotwords_path(),
                "polish_config_path": paths::default_polish_config_path(),
            }))?
        );
        return Ok(());
    }

    println!("URL:     {probe_base}");
    match (&health, &meta) {
        (Some(h), Some(m)) if locked => {
            println!(
                "Status:  running (pid {}, managed_by={})",
                m.pid, m.managed_by
            );
            println!(
                "Model:   {} ({}/{})",
                h.get("model").and_then(Value::as_str).unwrap_or("?"),
                h.get("backend").and_then(Value::as_str).unwrap_or("?"),
                h.get("device").and_then(Value::as_str).unwrap_or("?"),
            );
            if let Some(log) = &m.log_path {
                println!("Log:     {log}");
            }
        }
        (Some(h), _) => {
            println!("Status:  running (external / unmanaged)");
            println!(
                "Model:   {} ({}/{})",
                h.get("model").and_then(Value::as_str).unwrap_or("?"),
                h.get("backend").and_then(Value::as_str).unwrap_or("?"),
                h.get("device").and_then(Value::as_str).unwrap_or("?"),
            );
        }
        (None, Some(m)) if locked && is_process_alive(m.pid) => {
            println!(
                "Status:  starting (pid {}, managed_by={}, waiting for models to load)",
                m.pid, m.managed_by
            );
            if let Some(log) = &m.log_path {
                println!("Log:     {log}");
            }
        }
        _ => {
            println!("Status:  stopped");
        }
    }
    println!("Hotwords: {}", paths::default_hotwords_path().display());
    println!("Polish:   {}", paths::default_polish_config_path().display());
    Ok(())
}

fn run_health(url: &str, token: Option<&str>) -> Result<()> {
    let base = normalize_base_url(url);
    let rt = tokio::runtime::Builder::new_current_thread().enable_all().build()?;
    let client = direct_client(Duration::from_secs(3))?;
    let health = rt
        .block_on(probe_health_json(&client, &base))
        .ok_or_else(|| anyhow!("server unreachable or unhealthy at {base}/health"))?;
    if health.get("ok").and_then(Value::as_bool) != Some(true) {
        bail!("unhealthy response from {base}/health: {health}");
    }
    if let Some(tok) = token.filter(|t| !t.is_empty()) {
        let status = rt.block_on(async {
            client
                .get(format!("{base}/v1/models"))
                .header(AUTHORIZATION, format!("Bearer {tok}"))
                .send()
                .await
        })?;
        if !status.status().is_success() {
            bail!("token check failed at {base}/v1/models: HTTP {}", status.status().as_u16());
        }
    }
    println!("{}", serde_json::to_string(&health)?);
    Ok(())
}

#[allow(clippy::too_many_arguments)]
fn run_transcribe(
    file: &Path,
    url: &str,
    token: Option<&str>,
    language: Option<&str>,
    prompt: Option<&str>,
    hotwords: Option<&str>,
    format: &str,
    preview: bool,
) -> Result<()> {
    let bytes = fs::read(file).with_context(|| format!("failed to read audio file {}", file.display()))?;
    let filename = file
        .file_name()
        .map(|n| n.to_string_lossy().into_owned())
        .unwrap_or_else(|| "audio.wav".into());
    let base = normalize_base_url(url);
    let endpoint = format!("{base}/v1/audio/transcriptions");

    let rt = tokio::runtime::Builder::new_current_thread().enable_all().build()?;
    let client = direct_client(Duration::from_secs(300))?;
    let out = rt.block_on(async move {
        let mut form = reqwest::multipart::Form::new()
            .text("response_format", format.to_string())
            .part(
                "file",
                reqwest::multipart::Part::bytes(bytes).file_name(filename),
            );
        if preview {
            form = form.text("model", "preview");
        }
        if let Some(lang) = language.filter(|s| !s.is_empty()) {
            form = form.text("language", lang.to_string());
        }
        if let Some(p) = prompt.filter(|s| !s.is_empty()) {
            form = form.text("prompt", p.to_string());
        }
        if let Some(hw) = hotwords.filter(|s| !s.is_empty()) {
            form = form.text("hotwords", hw.to_string());
        }
        let mut req = client.post(&endpoint).multipart(form);
        if let Some(tok) = token.filter(|t| !t.is_empty()) {
            req = req.header(AUTHORIZATION, format!("Bearer {tok}"));
        }
        let resp = req.send().await.with_context(|| format!("request failed: {endpoint}"))?;
        let code = resp.status();
        let body = resp.text().await?;
        if !code.is_success() {
            bail!("HTTP {}: {}", code.as_u16(), body.trim());
        }
        Ok::<String, anyhow::Error>(body)
    })?;
    println!("{}", out.trim_end());
    Ok(())
}

fn run_models(action: ModelsCmd) -> Result<()> {
    match action {
        ModelsCmd::List { json } => {
            let presets = platform_presets();
            let cached = list_cached_models()?;
            if json {
                let preset_rows: Vec<Value> = presets
                    .iter()
                    .map(|p| {
                        json!({
                            "alias": p.alias,
                            "repo": p.repo,
                            "role": p.role,
                            "approx_size": p.approx_size,
                            "default": p.default_for_platform,
                            "installed": is_model_complete(p.repo),
                        })
                    })
                    .collect();
                println!(
                    "{}",
                    serde_json::to_string_pretty(&json!({
                        "cache_dir": paths::hf_cache_dir(),
                        "presets": preset_rows,
                        "cached": cached,
                    }))?
                );
                return Ok(());
            }
            println!(
                "Cache: {}",
                paths::hf_cache_dir()
                    .map(|p| p.display().to_string())
                    .unwrap_or_else(|| "(unknown)".into())
            );
            println!("\nRecommended presets for this platform:");
            for p in presets {
                let state = if is_model_complete(p.repo) { "installed" } else { "not downloaded" };
                let def = if p.default_for_platform { " [default]" } else { "" };
                println!(
                    "  {:<8} {:<38} {:<8} {:<8} {}{}",
                    p.alias, p.repo, p.role, p.approx_size, state, def
                );
            }
            if !cached.is_empty() {
                println!("\nCached repositories:");
                for m in cached {
                    let gb = m.bytes as f64 / 1e9;
                    let st = if m.complete { "complete" } else { "incomplete" };
                    println!("  {:<42} {:>6.2} GB  {}", m.repo, gb, st);
                }
            }
            Ok(())
        }
        ModelsCmd::Download {
            model,
            endpoint,
            json_progress,
        } => {
            let repo = resolve_alias(&model);
            let rt = tokio::runtime::Builder::new_current_thread().enable_all().build()?;
            let opts = DownloadOptions { endpoint };
            rt.block_on(download_model(&repo, &opts, |ev| {
                if json_progress {
                    if let Ok(line) = serde_json::to_string(&ev) {
                        println!("{line}");
                        let _ = std::io::stdout().flush();
                    }
                } else {
                    match ev {
                        DownloadEvent::Manifest {
                            repo,
                            endpoint,
                            commit,
                            total,
                            files,
                        } => {
                            println!(
                                "Downloading {repo} ({files} files, {:.2} GB) from {endpoint} @ {}",
                                total as f64 / 1e9,
                                &commit[..8]
                            );
                        }
                        DownloadEvent::Progress { file, done, total, .. } => {
                            let pct = if total > 0 { (done as f64 / total as f64) * 100.0 } else { 0.0 };
                            eprint!(
                                "\r  {:5.1}%  ({:.2} / {:.2} GB)  {}        ",
                                pct,
                                done as f64 / 1e9,
                                total as f64 / 1e9,
                                file
                            );
                            let _ = std::io::stderr().flush();
                        }
                        DownloadEvent::Verifying { file, .. } => {
                            eprint!("\r  Verifying SHA-256: {file}                         ");
                            let _ = std::io::stderr().flush();
                        }
                        DownloadEvent::Done { repo, snapshot, .. } => {
                            eprintln!();
                            println!("Ready: {repo} -> {snapshot}");
                        }
                    }
                }
            }))?;
            Ok(())
        }
    }
}

fn run_hotwords(action: HotwordsCmd, file: &str) -> Result<()> {
    let path = paths::resolve_optional_path(file)
        .ok_or_else(|| anyhow!("hotwords file path is empty"))?;
    match action {
        HotwordsCmd::Path => {
            println!("{}", path.display());
            Ok(())
        }
        HotwordsCmd::Show => {
            if !path.exists() {
                println!("(no hotwords file yet at {})", path.display());
                return Ok(());
            }
            print!("{}", fs::read_to_string(&path)?);
            Ok(())
        }
        HotwordsCmd::Add { entry } => {
            let trimmed = entry.trim();
            if trimmed.is_empty() {
                bail!("hotword entry cannot be empty");
            }
            if let Some(parent) = path.parent() {
                fs::create_dir_all(parent)?;
            }
            let needs_leading_newline = if let Ok(mut existing) = fs::File::open(&path) {
                let len = existing.metadata().map(|m| m.len()).unwrap_or(0);
                if len > 0 && existing.seek(SeekFrom::End(-1)).is_ok() {
                    let mut b = [0u8; 1];
                    existing.read_exact(&mut b).is_ok() && b[0] != b'\n'
                } else {
                    false
                }
            } else {
                false
            };
            let mut f = OpenOptions::new().create(true).append(true).open(&path)?;
            if needs_leading_newline {
                writeln!(f)?;
            }
            writeln!(f, "{trimmed}")?;
            println!("Added to {}: {trimmed}", path.display());
            Ok(())
        }
    }
}

fn run_service(action: ServiceCmd) -> Result<()> {
    match action {
        ServiceCmd::Install {
            host,
            port,
            model,
            preview_model,
            language,
            quant,
            device,
            force,
        } => {
            let _ = parse_listen_addr(&host, port)?;
            service::install(&ServiceSpec {
                host,
                port,
                model: resolve_alias(&model),
                preview_model: if preview_model.trim().is_empty() {
                    String::new()
                } else {
                    resolve_alias(&preview_model)
                },
                language,
                quant,
                device,
                force,
            })
        }
        ServiceCmd::Uninstall => service::uninstall(),
        ServiceCmd::Status => service::status(),
    }
}

fn normalize_base_url(raw: &str) -> String {
    let trimmed = raw.trim().trim_end_matches('/');
    if trimmed.contains("://") {
        trimmed.to_string()
    } else {
        format!("http://{trimmed}")
    }
}

async fn probe_health_json(client: &Client, base: &str) -> Option<Value> {
    let resp = client.get(format!("{base}/health")).send().await.ok()?;
    if !resp.status().is_success() {
        return None;
    }
    resp.json::<Value>().await.ok()
}

fn read_log_tail(path: &Path, lines: usize) -> String {
    const MAX_TAIL_BYTES: u64 = 16 * 1024;
    let Ok(mut f) = fs::File::open(path) else {
        return String::new();
    };
    let Ok(meta) = f.metadata() else {
        return String::new();
    };
    let start_pos = meta.len().saturating_sub(MAX_TAIL_BYTES);
    if f.seek(SeekFrom::Start(start_pos)).is_err() {
        return String::new();
    }
    let mut buf = Vec::new();
    if f.read_to_end(&mut buf).is_err() {
        return String::new();
    }
    let raw = String::from_utf8_lossy(&buf);
    let collected: Vec<&str> = raw.lines().collect();
    let start = collected.len().saturating_sub(lines);
    collected[start..].join("\n")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parse_listen_addr_handles_ipv4_ipv6_and_localhost() {
        assert_eq!(parse_listen_addr("127.0.0.1", 8008).unwrap().to_string(), "127.0.0.1:8008");
        assert_eq!(parse_listen_addr("localhost", 8008).unwrap().to_string(), "127.0.0.1:8008");
        assert_eq!(parse_listen_addr("::1", 8008).unwrap().to_string(), "[::1]:8008");
        assert_eq!(parse_listen_addr("[::1]", 8008).unwrap().to_string(), "[::1]:8008");
        assert_eq!(parse_listen_addr("0.0.0.0", 9000).unwrap().to_string(), "0.0.0.0:9000");
    }

    #[test]
    fn clap_accepts_legacy_root_flags_and_subcommands() {
        let legacy = Cli::try_parse_from(["sottovoce", "--port", "9001", "--preview-model="]).unwrap();
        assert!(legacy.command.is_none());
        assert_eq!(legacy.serve.port, 9001);
        assert_eq!(legacy.serve.preview_model, "");

        let explicit = Cli::try_parse_from(["sottovoce", "serve", "--port", "9002"]).unwrap();
        assert!(matches!(explicit.command, Some(Cmd::Serve(ref a)) if a.port == 9002));

        let status = Cli::try_parse_from(["sottovoce", "status", "--port", "9003"]).unwrap();
        assert!(matches!(status.command, Some(Cmd::Status { port: 9003, .. })));

        // Mixing root flags with a subcommand is rejected cleanly.
        assert!(Cli::try_parse_from(["sottovoce", "--port", "9001", "status"]).is_err());
    }
}
