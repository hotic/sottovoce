//! Sottovoce: an always-on cross-platform local speech recognition server.
//! Qwen3-ASR for final transcripts, optional SenseVoice for live previews; runs on MLX (Apple Silicon)
//! or Candle (Windows / Linux / x86_64).

pub mod audio;
pub mod cli;
pub mod engine;
pub mod features;
pub mod hotwords;
pub mod instance;
pub mod model_store;
pub mod paths;
pub mod polish;
pub mod server;
pub mod service;
pub mod text_common;

#[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
pub mod nn;
#[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
pub mod qwen3_asr;
#[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
pub mod sensevoice;

#[cfg(all(feature = "candle", not(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))))]
pub mod candle_backend;
