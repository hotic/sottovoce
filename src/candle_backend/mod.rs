//! Pure-Rust Candle inference backend for Windows, Linux, and non-Apple-Silicon hosts.
//!
//! Loads official Hugging Face safetensors directly via memory mapping, supports CPU (dense F32
//! or load-time GGML Q8_0 quantization) and optional NVIDIA CUDA (`--features candle-cuda`).

pub mod qwen3_asr;
pub mod sensevoice;

use std::collections::HashSet;
use std::path::{Path, PathBuf};

use anyhow::{anyhow, bail, Context, Result};
use candle_core::quantized::{GgmlDType, QMatMul, QTensor};
use candle_core::safetensors::MmapedSafetensors;
use candle_core::{DType, Device, Module, Tensor};

/// Device selection for Candle inference.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DeviceChoice {
    Auto,
    Cpu,
    Cuda(usize),
}

impl DeviceChoice {
    pub fn parse(spec: &str) -> Result<Self> {
        let s = spec.trim().to_ascii_lowercase();
        if s.is_empty() || s == "auto" {
            return Ok(Self::Auto);
        }
        if s == "cpu" {
            return Ok(Self::Cpu);
        }
        if s == "cuda" {
            return Ok(Self::Cuda(0));
        }
        if let Some(idx) = s.strip_prefix("cuda:") {
            let n: usize = idx
                .parse()
                .with_context(|| format!("invalid CUDA device index in {spec}"))?;
            return Ok(Self::Cuda(n));
        }
        bail!("unsupported device {spec:?} (expected auto, cpu, cuda, or cuda:<index>)")
    }
}

/// Resolve the runtime Candle device and its human-readable label (e.g. `"cpu"` or `"cuda:0"`).
pub fn resolve_device(choice: DeviceChoice) -> Result<(Device, String)> {
    match choice {
        DeviceChoice::Cpu => Ok((Device::Cpu, "cpu".into())),
        DeviceChoice::Auto => {
            #[cfg(feature = "candle-cuda")]
            {
                match Device::new_cuda(0) {
                    Ok(dev) => return Ok((dev, "cuda:0".into())),
                    Err(e) => {
                        log::warn!("CUDA unavailable ({e}); falling back to CPU");
                    }
                }
            }
            Ok((Device::Cpu, "cpu".into()))
        }
        DeviceChoice::Cuda(idx) => {
            #[cfg(feature = "candle-cuda")]
            {
                let dev = Device::new_cuda(idx)
                    .map_err(|e| anyhow!("failed to initialize CUDA device {idx}: {e}"))?;
                Ok((dev, format!("cuda:{idx}")))
            }
            #[cfg(not(feature = "candle-cuda"))]
            {
                bail!(
                    "CUDA device cuda:{idx} requested, but this binary was built without CUDA support; \
                     rebuild with --features candle-cuda"
                );
            }
        }
    }
}

/// Load-time quantization modes supported by the Candle backend.
/// Kept distinct from MLX's affine quantization specs (4bit/6bit/8bit-gN).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CandleQuant {
    None,
    Q8_0,
}

impl CandleQuant {
    pub fn parse(spec: Option<&str>, device: &Device) -> Result<Self> {
        let Some(raw) = spec else {
            return Ok(Self::default_for(device));
        };
        let s = raw.trim().to_ascii_lowercase();
        match s.as_str() {
            "" | "auto" => Ok(Self::default_for(device)),
            "none" | "f32" | "bf16" | "f16" => Ok(Self::None),
            "q8_0" | "q8" => Ok(Self::Q8_0),
            other => bail!(
                "unsupported Candle quant spec {other:?} (expected auto, none, or q8_0; MLX specs like 4bit/6bit apply only on Apple Silicon)"
            ),
        }
    }

    fn default_for(device: &Device) -> Self {
        if device.is_cpu() {
            Self::Q8_0
        } else {
            Self::None
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            Self::None => "dense",
            Self::Q8_0 => "q8_0",
        }
    }
}

/// Preferred compute dtype for dense tensors: F32 on CPU (fast SIMD), BF16 on CUDA.
pub fn compute_dtype(device: &Device) -> DType {
    if device.is_cuda() {
        DType::BF16
    } else {
        DType::F32
    }
}

/// Streaming memory-mapped safetensors reader that loads one tensor at a time so load-time
/// quantization does not duplicate the entire checkpoint in memory.
pub struct CandleWeights {
    mmap: MmapedSafetensors,
    /// Map from canonical key (with optional `thinker.` stripped) -> original safetensors key.
    keys: std::collections::HashMap<String, String>,
    consumed: HashSet<String>,
    device: Device,
    dtype: DType,
}

impl CandleWeights {
    pub fn load(dir: &Path, device: &Device, dtype: DType) -> Result<Self> {
        let mut files: Vec<PathBuf> = std::fs::read_dir(dir)
            .with_context(|| format!("failed to read model directory: {}", dir.display()))?
            .filter_map(|e| e.ok().map(|e| e.path()))
            .filter(|p| p.extension().is_some_and(|x| x == "safetensors"))
            .collect();
        files.sort();
        if files.is_empty() {
            bail!("no safetensors files in model directory: {}", dir.display());
        }
        // SAFETY: safetensors files in the HF snapshot cache are immutable once `refs/main` is published.
        let mmap = unsafe { MmapedSafetensors::multi(&files) }
            .with_context(|| format!("failed to mmap safetensors in {}", dir.display()))?;

        let mut keys = std::collections::HashMap::new();
        let mut raw_seen = HashSet::new();
        for (raw_name, _) in mmap.tensors() {
            if !raw_seen.insert(raw_name.clone()) {
                bail!("duplicate weight tensor {raw_name:?} across safetensors shards in {}", dir.display());
            }
            if raw_name.ends_with(".scales") {
                bail!(
                    "model in {} uses MLX affine-quantized weights ({raw_name}); on Windows/Linux use official \
                     Hugging Face weights such as Qwen/Qwen3-ASR-0.6B or Qwen/Qwen3-ASR-1.7B",
                    dir.display()
                );
            }
            let canonical = raw_name.strip_prefix("thinker.").unwrap_or(&raw_name).to_string();
            if let Some(prev) = keys.insert(canonical.clone(), raw_name.clone()) {
                bail!(
                    "conflicting canonical weight key {canonical:?} from {prev:?} and {raw_name:?} in {}",
                    dir.display()
                );
            }
        }

        Ok(Self {
            mmap,
            keys,
            consumed: HashSet::new(),
            device: device.clone(),
            dtype,
        })
    }

    pub fn device(&self) -> &Device {
        &self.device
    }

    pub fn dtype(&self) -> DType {
        self.dtype
    }

    pub fn take_raw(&mut self, key: &str, device: &Device, target_dtype: DType) -> Result<Tensor> {
        let orig = self
            .keys
            .get(key)
            .cloned()
            .ok_or_else(|| anyhow!("missing weight: {key}"))?;
        self.consumed.insert(key.to_string());
        let t = self.mmap.load(&orig, device)?;
        if t.dtype() == target_dtype {
            Ok(t)
        } else {
            Ok(t.to_dtype(target_dtype)?)
        }
    }

    pub fn take(&mut self, key: &str) -> Result<Tensor> {
        let dev = self.device.clone();
        self.take_raw(key, &dev, self.dtype)
    }

    pub fn take_opt(&mut self, key: &str) -> Result<Option<Tensor>> {
        if !self.keys.contains_key(key) {
            return Ok(None);
        }
        Ok(Some(self.take(key)?))
    }

    pub fn mark_ignored(&mut self, key: &str) {
        if self.keys.contains_key(key) {
            self.consumed.insert(key.to_string());
        }
    }

    pub fn linear(&mut self, prefix: &str, quant: CandleQuant) -> Result<Linear> {
        let bias = self.take_opt(&format!("{prefix}.bias"))?;
        match quant {
            CandleQuant::None => {
                let weight = self.take(&format!("{prefix}.weight"))?;
                Ok(Linear::Dense { weight_t: weight.t()?.contiguous()?, bias })
            }
            CandleQuant::Q8_0 => {
                // Quantize from CPU F32 straight onto target device so CUDA Q8_0 avoids an F32 VRAM spike.
                let w_f32 = self.take_raw(&format!("{prefix}.weight"), &Device::Cpu, DType::F32)?;
                let last_dim = w_f32.dim(w_f32.rank().saturating_sub(1))?;
                if !last_dim.is_multiple_of(32) {
                    let w = w_f32.to_device(&self.device)?.to_dtype(self.dtype)?;
                    return Ok(Linear::Dense { weight_t: w.t()?.contiguous()?, bias });
                }
                let q = QTensor::quantize_onto(&w_f32, GgmlDType::Q8_0, &self.device)?;
                drop(w_f32);
                let matmul = QMatMul::from_qtensor(q)?;
                Ok(Linear::Quantized { matmul, bias })
            }
        }
    }

    /// Load a tied embedding table (`model.embed_tokens.weight`) without keeping a duplicate full F32 copy
    /// when `Q8_0` is enabled. Uses Candle's native quantized `QMatMul::embedding` for O(seq_len) lookups.
    pub fn embedding(&mut self, prefix: &str, quant: CandleQuant) -> Result<Embedding> {
        let key = format!("{prefix}.weight");
        match quant {
            CandleQuant::None => {
                let weight = self.take(&key)?;
                let weight_t = weight.t()?.contiguous()?;
                Ok(Embedding::Dense { weight, weight_t })
            }
            CandleQuant::Q8_0 => {
                // Quantize from CPU F32 straight onto target device so CUDA Q8_0 avoids a 1.1+ GiB F32 VRAM spike.
                let w_f32 = self.take_raw(&key, &Device::Cpu, DType::F32)?;
                let (_, hidden) = w_f32.dims2()?;
                if !hidden.is_multiple_of(32) {
                    let w = w_f32.to_device(&self.device)?.to_dtype(self.dtype)?;
                    let weight_t = w.t()?.contiguous()?;
                    return Ok(Embedding::Dense { weight: w, weight_t });
                }
                let q = QTensor::quantize_onto(&w_f32, GgmlDType::Q8_0, &self.device)?;
                drop(w_f32);
                let head = QMatMul::from_qtensor(q)?;
                Ok(Embedding::Quantized {
                    head,
                    device: self.device.clone(),
                    dtype: self.dtype,
                })
            }
        }
    }

    pub fn leftover(&self) -> Vec<&str> {
        let mut out: Vec<&str> = self
            .keys
            .keys()
            .filter(|k| !self.consumed.contains(k.as_str()))
            .map(String::as_str)
            .collect();
        out.sort_unstable();
        out
    }
}

pub enum Linear {
    Dense { weight_t: Tensor, bias: Option<Tensor> },
    Quantized { matmul: QMatMul, bias: Option<Tensor> },
}

impl Linear {
    pub fn forward(&self, x: &Tensor) -> Result<Tensor> {
        let y = match self {
            Linear::Dense { weight_t, bias } => {
                let y = matmul_last_dim(x, weight_t)?;
                match bias {
                    Some(b) => y.broadcast_add(b)?,
                    None => y,
                }
            }
            Linear::Quantized { matmul, bias } => {
                let orig_dtype = x.dtype();
                let x_f32 = if orig_dtype == DType::F32 {
                    x.clone()
                } else {
                    x.to_dtype(DType::F32)?
                };
                let mut y = matmul.forward(&x_f32)?;
                if y.dtype() != orig_dtype {
                    y = y.to_dtype(orig_dtype)?;
                }
                match bias {
                    Some(b) => y.broadcast_add(b)?,
                    None => y,
                }
            }
        };
        Ok(y)
    }
}

/// Matrix multiply `x [..., in] @ w_t [in, out] -> [..., out]` supporting 2D and 3D inputs cleanly.
fn matmul_last_dim(x: &Tensor, w_t: &Tensor) -> Result<Tensor> {
    let dims = x.dims();
    if dims.len() == 2 {
        return Ok(x.matmul(w_t)?);
    }
    let in_dim = dims[dims.len() - 1];
    let rows: usize = dims[..dims.len() - 1].iter().product();
    let out_dim = w_t.dim(1)?;
    let x2d = x.reshape((rows, in_dim))?;
    let y2d = x2d.matmul(w_t)?;
    let mut out_shape = dims[..dims.len() - 1].to_vec();
    out_shape.push(out_dim);
    Ok(y2d.reshape(out_shape)?)
}

/// Tied embedding table + output head.
pub enum Embedding {
    Dense {
        weight: Tensor,
        weight_t: Tensor,
    },
    /// Stores a single quantized `QMatMul` shared by both token lookup (`QMatMul::embedding`) and output projection.
    Quantized {
        head: QMatMul,
        device: Device,
        dtype: DType,
    },
}

impl Embedding {
    /// Gather embeddings for 1D slice of token IDs, returning `[1, ids.len(), hidden]`.
    pub fn forward_ids(&self, ids: &[u32]) -> Result<Tensor> {
        match self {
            Embedding::Dense { weight, .. } => {
                let idx = Tensor::from_slice(ids, (ids.len(),), weight.device())?;
                Ok(weight.index_select(&idx, 0)?.unsqueeze(0)?)
            }
            Embedding::Quantized { head, device, dtype } => {
                let idx = Tensor::from_slice(ids, (ids.len(),), device)?;
                let t = head.embedding(&idx)?.unsqueeze(0)?;
                if t.dtype() == *dtype {
                    Ok(t)
                } else {
                    Ok(t.to_dtype(*dtype)?)
                }
            }
        }
    }

    /// Output head projection with tied weights: `x @ E^T`.
    pub fn as_linear(&self, x: &Tensor) -> Result<Tensor> {
        match self {
            Embedding::Dense { weight_t, .. } => matmul_last_dim(x, weight_t),
            Embedding::Quantized { head, .. } => {
                let x_f32 = if x.dtype() == DType::F32 {
                    x.clone()
                } else {
                    x.to_dtype(DType::F32)?
                };
                Ok(head.forward(&x_f32)?)
            }
        }
    }
}

/// LayerNorm computed in F32 (including affine weight/bias) and cast back to input dtype,
/// matching PyTorch CUDA LayerNorm and FunASR SenseVoice upstream.
pub fn layer_norm(x: &Tensor, weight: &Tensor, bias: &Tensor, eps: f64) -> Result<Tensor> {
    let orig = x.dtype();
    let xf = if orig == DType::F32 { x.clone() } else { x.to_dtype(DType::F32)? };
    let mean = xf.mean_keepdim(candle_core::D::Minus1)?;
    let centered = xf.broadcast_sub(&mean)?;
    let var = centered.sqr()?.mean_keepdim(candle_core::D::Minus1)?;
    let inv = (var + eps)?.sqrt()?;
    let norm = centered.broadcast_div(&inv)?;
    let out = if orig == DType::F32 {
        norm.broadcast_mul(weight)?.broadcast_add(bias)?
    } else {
        let wf = weight.to_dtype(DType::F32)?;
        let bf = bias.to_dtype(DType::F32)?;
        norm.broadcast_mul(&wf)?.broadcast_add(&bf)?.to_dtype(orig)?
    };
    Ok(out)
}

/// RMSNorm computed in F32 and cast back to input dtype.
pub fn rms_norm(x: &Tensor, weight: &Tensor, eps: f64) -> Result<Tensor> {
    let orig = x.dtype();
    let xf = if orig == DType::F32 { x.clone() } else { x.to_dtype(DType::F32)? };
    let ms = xf.sqr()?.mean_keepdim(candle_core::D::Minus1)?;
    let inv = (ms + eps)?.sqrt()?;
    let norm = xf.broadcast_div(&inv)?;
    let norm = if orig == DType::F32 { norm } else { norm.to_dtype(orig)? };
    Ok(norm.broadcast_mul(weight)?)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn q8_0_matmul_is_row_independent() {
        let k = 512usize;
        let n = 256usize;
        let w_data: Vec<f32> = (0..n * k).map(|i| ((i as f32) * 0.013).sin()).collect();
        let w = Tensor::from_vec(w_data, (n, k), &Device::Cpu).unwrap();
        let q = QTensor::quantize(&w, GgmlDType::Q8_0).unwrap();
        let mm = QMatMul::from_qtensor(q).unwrap();

        let x_data: Vec<f32> = (0..41 * k).map(|i| ((i as f32) * 0.017).cos()).collect();
        let x_full = Tensor::from_vec(x_data.clone(), (1, 41, k), &Device::Cpu).unwrap();
        let x_tail = Tensor::from_vec(x_data[14 * k..].to_vec(), (1, 27, k), &Device::Cpu).unwrap();

        let y_full = mm.forward(&x_full).unwrap().squeeze(0).unwrap().narrow(0, 14, 27).unwrap().to_vec2::<f32>().unwrap();
        let y_tail = mm.forward(&x_tail).unwrap().squeeze(0).unwrap().to_vec2::<f32>().unwrap();

        let mut max_diff = 0f32;
        for (r1, r2) in y_full.iter().zip(y_tail.iter()) {
            for (a, b) in r1.iter().zip(r2.iter()) {
                max_diff = max_diff.max((a - b).abs());
            }
        }
        assert!(max_diff < 1e-5, "Q8_0 matmul row output depended on batch size: {max_diff}");
    }
}
