//! Recognition engine: models are loaded once and all inference runs serially on one dedicated thread.
//!
//! Supports two compile-time backends selected cleanly by platform + Cargo feature:
//! - macOS Apple Silicon (`mlx` feature): MLX + Metal (`Qwen3Asr` + optional `SenseVoice`)
//! - Windows / Linux / x86_64 (`candle` feature): Candle CPU / optional CUDA (`Qwen3Asr` + optional `SenseVoice`)
//!
//! A bounded queue provides backpressure, and abandoned requests whose caller disconnected are skipped
//! before invoking the model so slow/stale previews never block final dictations.

use std::sync::mpsc;
#[cfg(any(feature = "mlx", feature = "candle"))]
use std::time::Instant;

use anyhow::{anyhow, bail, Result};
use tokio::sync::oneshot;

#[cfg(any(feature = "mlx", feature = "candle"))]
use crate::{audio::SAMPLE_RATE, text_common::{build_system_prompt, map_language_name}};

#[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
use crate::nn::{resolve_model_dir, Quant as MlxQuant};
#[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
use crate::qwen3_asr::Qwen3Asr as MlxQwen3Asr;
#[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
use crate::sensevoice::SenseVoice as MlxSenseVoice;

#[cfg(all(feature = "candle", not(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))))]
use crate::candle_backend::qwen3_asr::Qwen3Asr as CandleQwen3Asr;
#[cfg(all(feature = "candle", not(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))))]
use crate::candle_backend::sensevoice::SenseVoice as CandleSenseVoice;
#[cfg(all(feature = "candle", not(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))))]
use crate::candle_backend::{resolve_device, CandleQuant, DeviceChoice};
#[cfg(all(feature = "candle", not(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))))]
use crate::model_store::resolve_model_dir;

#[cfg(all(not(unix), not(feature = "candle")))]
compile_error!("Enable the `candle` backend on Windows.");

/// Upper bound on MLX's buffer cache (freed GPU buffers kept for reuse).
#[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
const CACHE_LIMIT: usize = 1 << 30;

/// Maximum queued requests waiting on the single-threaded inference worker.
#[cfg(any(feature = "mlx", feature = "candle"))]
const QUEUE_CAPACITY: usize = 32;

#[derive(serde::Deserialize)]
pub struct Output {
    pub text: String,
    pub language: Option<String>,
    #[serde(rename = "duration")]
    pub audio_s: f64,
    #[serde(rename = "elapsed")]
    pub elapsed_s: f64,
}

pub struct Request {
    pub pcm: Vec<f32>,
    pub language: Option<String>,
    pub prompt: Option<String>,
    pub hotwords: Vec<String>,
    pub preview: bool,
}

#[derive(Debug, Clone)]
pub struct EngineConfig {
    pub model_id: String,
    pub preview_id: Option<String>,
    pub default_language: Option<String>,
    pub quant: Option<String>,
    /// Backend device preference (`auto`, `cpu`, `cuda`, `cuda:0`, `metal`).
    pub device: String,
}

type Job = (Request, oneshot::Sender<Result<Output>>);

pub struct Engine {
    pub model_id: String,
    pub has_preview: bool,
    pub backend: &'static str,
    pub device: String,
    tx: mpsc::SyncSender<Job>,
}

#[cfg(any(feature = "mlx", feature = "candle"))]
struct ReadyInfo {
    has_preview: bool,
    backend: &'static str,
    device: String,
}

#[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
struct Worker {
    main: MlxQwen3Asr,
    preview: Option<MlxSenseVoice>,
    default_language: Option<String>,
}

#[cfg(all(feature = "candle", not(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))))]
struct Worker {
    main: CandleQwen3Asr,
    preview: Option<CandleSenseVoice>,
    default_language: Option<String>,
}

impl Engine {
    /// A relay-only build must never fall back to local inference.
    #[cfg(not(any(feature = "mlx", feature = "candle")))]
    pub fn start(_cfg: EngineConfig) -> Result<Self> {
        bail!("this build has no local inference backend; set SOTTOVOCE_UPSTREAM_SOCKET")
    }

    /// Start the inference thread and load the models on it; returns once loading succeeds (or fails).
    #[cfg(any(feature = "mlx", feature = "candle"))]
    pub fn start(cfg: EngineConfig) -> Result<Self> {
        let (tx, rx) = mpsc::sync_channel::<Job>(QUEUE_CAPACITY);
        let (ready_tx, ready_rx) = mpsc::channel::<Result<ReadyInfo>>();
        let model_id = cfg.model_id.clone();

        std::thread::Builder::new().name("asr".into()).spawn(move || {
            #[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
            let _ = mlx_rs::memory::set_cache_limit(CACHE_LIMIT);

            let (worker, info) = match Worker::load(&cfg) {
                Ok(pair) => pair,
                Err(e) => {
                    let _ = ready_tx.send(Err(e));
                    return;
                }
            };
            let _ = ready_tx.send(Ok(info));

            for (req, reply) in rx {
                // Skip jobs whose HTTP caller already timed out or disconnected while queued.
                if reply.is_closed() {
                    continue;
                }
                let _ = reply.send(worker.run(req));
                #[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
                let _ = mlx_rs::memory::clear_cache();
            }
        })?;

        let info = ready_rx
            .recv()
            .map_err(|_| anyhow!("inference thread exited unexpectedly"))??;
        Ok(Self {
            model_id,
            has_preview: info.has_preview,
            backend: info.backend,
            device: info.device,
            tx,
        })
    }

    pub async fn transcribe(&self, req: Request) -> Result<Output> {
        let (reply, rx) = oneshot::channel();
        match self.tx.try_send((req, reply)) {
            Ok(()) => {}
            Err(mpsc::TrySendError::Full(_)) => bail!("inference queue is full; try again shortly"),
            Err(mpsc::TrySendError::Disconnected(_)) => bail!("inference thread has exited"),
        }
        rx.await.map_err(|_| anyhow!("inference thread has exited"))?
    }
}

#[cfg(any(feature = "mlx", feature = "candle"))]
impl Worker {
    #[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
    fn load(cfg: &EngineConfig) -> Result<(Self, ReadyInfo)> {
        let dev = cfg.device.trim().to_ascii_lowercase();
        if !dev.is_empty() && dev != "auto" && dev != "metal" {
            bail!("MLX backend on Apple Silicon supports only --device auto or metal (got {:?})", cfg.device);
        }
        let quant = cfg.quant.as_deref().map(MlxQuant::parse).transpose()?.flatten();
        let silence = vec![0f32; SAMPLE_RATE];
        let t = Instant::now();
        let main = MlxQwen3Asr::load_with_quant(&resolve_model_dir(&cfg.model_id)?, quant)?;
        main.transcribe(&silence, None, None)?;
        let q_tag = match quant {
            Some(q) => format!(" [quant {}bit-g{}]", q.bits, q.group_size),
            None => String::new(),
        };
        log::info!(
            "model loaded (mlx/metal): {}{q_tag} ({:.1}s)",
            cfg.model_id,
            t.elapsed().as_secs_f64()
        );
        let preview = match cfg.preview_id.as_deref() {
            Some(id) => {
                let t = Instant::now();
                let m = MlxSenseVoice::load(&resolve_model_dir(id)?)?;
                m.transcribe(&silence, "auto")?;
                log::info!("preview model loaded (mlx/metal): {id} ({:.1}s)", t.elapsed().as_secs_f64());
                Some(m)
            }
            None => None,
        };
        let has_preview = preview.is_some();
        Ok((
            Self {
                main,
                preview,
                default_language: cfg.default_language.clone(),
            },
            ReadyInfo {
                has_preview,
                backend: "mlx",
                device: "metal".into(),
            },
        ))
    }

    #[cfg(all(feature = "candle", not(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))))]
    fn load(cfg: &EngineConfig) -> Result<(Self, ReadyInfo)> {
        let choice = DeviceChoice::parse(&cfg.device)?;
        let (device, device_label) = resolve_device(choice)?;
        let quant = CandleQuant::parse(cfg.quant.as_deref(), &device)?;
        let silence = vec![0f32; SAMPLE_RATE];

        let t = Instant::now();
        let main = CandleQwen3Asr::load(&resolve_model_dir(&cfg.model_id)?, &device, quant)?;
        // Warm up once so kernel compilation / allocation happens before listening.
        main.transcribe(&silence, None, None)?;
        log::info!(
            "model loaded (candle/{device_label}, {}): {} ({:.1}s)",
            quant.label(),
            cfg.model_id,
            t.elapsed().as_secs_f64()
        );

        let preview = match cfg.preview_id.as_deref() {
            Some(id) => {
                let t = Instant::now();
                let m = CandleSenseVoice::load(&resolve_model_dir(id)?, &device, quant)?;
                m.transcribe(&silence, "auto")?;
                log::info!(
                    "preview model loaded (candle/{device_label}, {}): {id} ({:.1}s)",
                    quant.label(),
                    t.elapsed().as_secs_f64()
                );
                Some(m)
            }
            None => None,
        };
        let has_preview = preview.is_some();
        Ok((
            Self {
                main,
                preview,
                default_language: cfg.default_language.clone(),
            },
            ReadyInfo {
                has_preview,
                backend: "candle",
                device: device_label,
            },
        ))
    }

    fn run(&self, req: Request) -> Result<Output> {
        let audio_s = req.pcm.len() as f64 / SAMPLE_RATE as f64;
        let lang = req.language.filter(|l| !l.is_empty()).or_else(|| self.default_language.clone());
        let t = Instant::now();
        if req.preview {
            let Some(preview) = &self.preview else {
                bail!("preview model is not loaded");
            };
            // Preview: fast but rough, no prompt or hotword support; requests are frequent, so they are not logged.
            let lang = lang.unwrap_or_else(|| "auto".into()).to_lowercase();
            let lang = if ["zh", "en", "yue", "ja", "ko"].contains(&lang.as_str()) {
                lang
            } else {
                "auto".into()
            };
            let text = preview.transcribe(&req.pcm, &lang)?;
            return Ok(Output {
                text,
                language: None,
                audio_s,
                elapsed_s: t.elapsed().as_secs_f64(),
            });
        }

        let lang = lang.map(map_language_name);
        let system = build_system_prompt(req.prompt, &req.hotwords);
        let out = self.main.transcribe(&req.pcm, lang.as_deref(), system.as_deref())?;
        let elapsed = t.elapsed().as_secs_f64();
        log::info!(
            "transcribed {audio_s:.1}s of audio in {:.0}ms, {} chars",
            elapsed * 1000.0,
            out.text.chars().count()
        );
        Ok(Output {
            text: out.text,
            language: out.language.or(lang),
            audio_s,
            elapsed_s: elapsed,
        })
    }
}
