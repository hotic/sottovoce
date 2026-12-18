//! SenseVoice-Small on Candle: SANM encoder + vectorized K-tap depthwise FSMN + greedy CTC decoding.
//!
//! Loads `mlx-community/SenseVoiceSmall` (plain F32 safetensors + `am.mvn` + SentencePiece model).
//! Depthwise FSMN convolution is computed as K shifted elementwise broadcast multiply-adds rather than
//! Candle's per-channel grouped `conv1d` loop, keeping preview latency low on both CPU and CUDA.

use std::path::Path;

use anyhow::{bail, Context, Result};
use candle_core::{DType, Device, Tensor, D};
use candle_nn::ops::{log_softmax, softmax_last_dim};
use serde::Deserialize;

use crate::candle_backend::{compute_dtype, layer_norm, CandleQuant, CandleWeights, Embedding, Linear};
use crate::features::kaldi_fbank;
use crate::text_common::{decode_sentencepiece, load_sentencepiece_pieces, parse_am_mvn, Piece};

#[derive(Deserialize)]
struct Config {
    input_size: usize,
    encoder_conf: EncoderConf,
    frontend_conf: FrontendConf,
}

#[derive(Deserialize)]
struct EncoderConf {
    output_size: usize,
    attention_heads: usize,
    num_blocks: usize,
    tp_blocks: usize,
    kernel_size: usize,
    #[serde(default, alias = "sanm_shfit")]
    sanm_shift: i32,
}

#[derive(Deserialize)]
struct FrontendConf {
    n_mels: usize,
    lfr_m: usize,
    lfr_n: usize,
}

struct Layer {
    norm1: (Tensor, Tensor),
    qkv: Linear,
    out: Linear,
    /// K taps of shape `[1, 1, d]` extracted from PyTorch depthwise `[d, 1, K]` FSMN kernel.
    fsmn_taps: Vec<Tensor>,
    norm2: (Tensor, Tensor),
    w1: Linear,
    w2: Linear,
    residual: bool,
}

pub struct SenseVoice {
    embed: Embedding,
    layers: Vec<Layer>,
    after_norm: (Tensor, Tensor),
    tp_layers: Vec<Layer>,
    tp_norm: (Tensor, Tensor),
    ctc: Linear,
    cmvn: (Vec<f32>, Vec<f32>),
    pieces: Vec<Piece>,
    heads: usize,
    d: usize,
    input_size: usize,
    pad: (usize, usize),
    n_mels: usize,
    lfr: (usize, usize),
    device: Device,
    dtype: DType,
}

impl SenseVoice {
    pub fn load(dir: &Path, device: &Device, quant: CandleQuant) -> Result<Self> {
        let cfg: Config = serde_json::from_slice(&std::fs::read(dir.join("config.json"))?)
            .context("failed to parse SenseVoice config.json")?;
        let enc = &cfg.encoder_conf;
        let dtype = compute_dtype(device);
        let mut w = CandleWeights::load(dir, device, dtype)?;

        let load_norm = |w: &mut CandleWeights, p: &str| -> Result<(Tensor, Tensor)> {
            Ok((w.take(&format!("{p}.weight"))?, w.take(&format!("{p}.bias"))?))
        };
        let load_layer = |w: &mut CandleWeights, p: String, residual: bool| -> Result<Layer> {
            // PyTorch depthwise conv1d weight shape is [d, 1, K]; slice into K taps of [1, 1, d].
            let fsmn = w.take(&format!("{p}.self_attn.fsmn_block.weight"))?;
            let (ch, _, k_len) = fsmn.dims3()?;
            let fsmn_kd = fsmn.squeeze(1)?.t()?.contiguous()?; // [K, d]
            let mut fsmn_taps = Vec::with_capacity(k_len);
            for k in 0..k_len {
                fsmn_taps.push(fsmn_kd.narrow(0, k, 1)?.reshape((1, 1, ch))?);
            }
            Ok(Layer {
                norm1: load_norm(w, &format!("{p}.norm1"))?,
                qkv: w.linear(&format!("{p}.self_attn.linear_q_k_v"), quant)?,
                out: w.linear(&format!("{p}.self_attn.linear_out"), quant)?,
                fsmn_taps,
                norm2: load_norm(w, &format!("{p}.norm2"))?,
                w1: w.linear(&format!("{p}.feed_forward.w_1"), quant)?,
                w2: w.linear(&format!("{p}.feed_forward.w_2"), quant)?,
                residual,
            })
        };

        let mut layers = vec![load_layer(
            &mut w,
            "encoder.encoders0.0".into(),
            cfg.input_size == enc.output_size,
        )?];
        for i in 0..enc.num_blocks - 1 {
            layers.push(load_layer(&mut w, format!("encoder.encoders.{i}"), true)?);
        }
        let tp_layers = (0..enc.tp_blocks)
            .map(|i| load_layer(&mut w, format!("encoder.tp_encoders.{i}"), true))
            .collect::<Result<Vec<_>>>()?;

        let left = ((enc.kernel_size as i32 - 1) / 2 + enc.sanm_shift.max(0)) as usize;
        let right = (enc.kernel_size - 1).saturating_sub(left);

        let model = Self {
            embed: w.embedding("embed", CandleQuant::None)?,
            layers,
            after_norm: load_norm(&mut w, "encoder.after_norm")?,
            tp_layers,
            tp_norm: load_norm(&mut w, "encoder.tp_norm")?,
            ctc: w.linear("ctc.ctc_lo", quant)?,
            cmvn: parse_am_mvn(&std::fs::read_to_string(dir.join("am.mvn"))?)?,
            pieces: load_sentencepiece_pieces(&dir.join("chn_jpn_yue_eng_ko_spectok.bpe.model"))?,
            heads: enc.attention_heads,
            d: enc.output_size,
            input_size: cfg.input_size,
            pad: (left, right),
            n_mels: cfg.frontend_conf.n_mels,
            lfr: (cfg.frontend_conf.lfr_m, cfg.frontend_conf.lfr_n),
            device: device.clone(),
            dtype,
        };
        let leftover = w.leftover();
        if !leftover.is_empty() {
            bail!(
                "SenseVoice: {} weights were not used, e.g. {}",
                leftover.len(),
                leftover[0]
            );
        }
        Ok(model)
    }

    pub fn transcribe(&self, pcm: &[f32], language: &str) -> Result<String> {
        let feats = self.features(pcm);
        if feats.is_empty() {
            return Ok(String::new());
        }
        let t = feats.len() / self.input_size;
        let feats = Tensor::from_vec(feats, (1, t, self.input_size), &self.device)?.to_dtype(self.dtype)?;

        let lid: u32 = match language {
            "zh" => 3,
            "en" => 4,
            "yue" => 7,
            "ja" => 11,
            "ko" => 12,
            _ => 0,
        };
        let prefix = self.embed.forward_ids(&[lid, 1, 2, 14])?;
        let speech = Tensor::cat(&[&prefix, &feats], 1)?;

        let encoded = self.encode(speech)?;
        let logits = self.ctc.forward(&encoded)?.to_dtype(DType::F32)?;
        let logp = log_softmax(&logits, D::Minus1)?;
        let total_t = logp.dim(1)?;
        if total_t <= 4 {
            return Ok(String::new());
        }
        let pred = logp
            .narrow(1, 4, total_t - 4)?
            .squeeze(0)?
            .argmax(D::Minus1)?
            .to_vec1::<u32>()?;

        let mut ids = Vec::new();
        let mut prev = None;
        for t in pred {
            if Some(t) != prev && t != 0 {
                ids.push(t);
            }
            prev = Some(t);
        }
        Ok(decode_sentencepiece(&self.pieces, &ids))
    }

    fn features(&self, pcm: &[f32]) -> Vec<f32> {
        let fbank = kaldi_fbank(pcm, self.n_mels);
        if fbank.is_empty() {
            return Vec::new();
        }
        let (m, n) = self.lfr;
        let left = (m - 1) / 2;
        let padded: Vec<&Vec<f32>> = std::iter::repeat_n(&fbank[0], left).chain(fbank.iter()).collect();
        let rows = fbank.len().div_ceil(n);
        let (means, istd) = &self.cmvn;
        let mut out = Vec::with_capacity(rows * m * self.n_mels);
        for i in 0..rows {
            for j in 0..m {
                let frame = padded.get(i * n + j).copied().unwrap_or(padded[padded.len() - 1]);
                out.extend_from_slice(frame);
            }
        }
        for (k, v) in out.iter_mut().enumerate() {
            let c = k % means.len();
            *v = (*v + means[c]) * istd[c];
        }
        out
    }

    fn encode(&self, x: Tensor) -> Result<Tensor> {
        let scale = (self.d as f64).sqrt();
        let mut x = (x * scale)?;
        let pos = position_encoding(x.dim(1)?, x.dim(2)?, &self.device, self.dtype)?;
        x = x.broadcast_add(&pos)?;
        for l in &self.layers {
            x = self.layer(l, &x)?;
        }
        x = layer_norm(&x, &self.after_norm.0, &self.after_norm.1, 1e-5)?;
        for l in &self.tp_layers {
            x = self.layer(l, &x)?;
        }
        layer_norm(&x, &self.tp_norm.0, &self.tp_norm.1, 1e-5)
    }

    fn layer(&self, l: &Layer, x: &Tensor) -> Result<Tensor> {
        let (b, t, _) = x.dims3()?;
        let h = layer_norm(x, &l.norm1.0, &l.norm1.1, 1e-5)?;
        let qkv = l.qkv.forward(&h)?;
        let q = qkv.narrow(D::Minus1, 0, self.d)?;
        let k = qkv.narrow(D::Minus1, self.d, self.d)?;
        let v = qkv.narrow(D::Minus1, 2 * self.d, self.d)?;

        // Vectorized K-tap depthwise FSMN accumulated in F32 before adding residual `v` once,
        // preventing BF16 rounding from swallowing small per-tap updates into the residual.
        let v_f32 = if v.dtype() == DType::F32 { v.clone() } else { v.to_dtype(DType::F32)? };
        let padded = v_f32.pad_with_zeros(1, self.pad.0, self.pad.1)?;
        let mut conv_acc: Option<Tensor> = None;
        for (tap_idx, tap) in l.fsmn_taps.iter().enumerate() {
            let shifted = padded.narrow(1, tap_idx, t)?;
            let tap_f32 = if tap.dtype() == DType::F32 {
                tap.clone()
            } else {
                tap.to_dtype(DType::F32)?
            };
            let prod = shifted.broadcast_mul(&tap_f32)?;
            conv_acc = Some(match conv_acc {
                Some(acc) => (acc + prod)?,
                None => prod,
            });
        }
        let conv_out = match conv_acc {
            Some(acc) if v.dtype() == DType::F32 => acc,
            Some(acc) => acc.to_dtype(v.dtype())?,
            None => Tensor::zeros_like(&v)?,
        };
        let fsmn = (&v + &conv_out)?;

        let dk = self.d / self.heads;
        let qh = q.reshape((b, t, self.heads, dk))?.transpose(1, 2)?.contiguous()?;
        let kh = k.reshape((b, t, self.heads, dk))?.transpose(1, 2)?.contiguous()?;
        let vh = v.reshape((b, t, self.heads, dk))?.transpose(1, 2)?.contiguous()?;

        let scale = (dk as f64).powf(-0.5);
        let scores = (qh.to_dtype(DType::F32)?.matmul(&kh.to_dtype(DType::F32)?.t()?)? * scale)?;
        let probs = softmax_last_dim(&scores)?.to_dtype(vh.dtype())?;
        let attn = probs
            .matmul(&vh)?
            .transpose(1, 2)?
            .contiguous()?
            .reshape((b, t, self.d))?;
        let attn = (&l.out.forward(&attn)? + &fsmn)?;

        let x = if l.residual { (x + &attn)? } else { attn };
        let h = layer_norm(&x, &l.norm2.0, &l.norm2.1, 1e-5)?;
        let ff = l.w2.forward(&l.w1.forward(&h)?.relu()?)?;
        Ok((&x + ff)?)
    }
}

/// 1-based sinusoidal position encoding `[1, t, dim]`: sin in first half, cos in second.
fn position_encoding(t: usize, dim: usize, device: &Device, dtype: DType) -> Result<Tensor> {
    let half = dim / 2;
    let inc = (10000f64.ln() / (half - 1) as f64) as f32;
    let inv: Vec<f32> = (0..half).map(|i| (-(i as f32) * inc).exp()).collect();
    let mut data = vec![0f32; t * dim];
    for p in 0..t {
        let pf = (p + 1) as f32;
        let row = &mut data[p * dim..(p + 1) * dim];
        for i in 0..half {
            let angle = pf * inv[i];
            row[i] = angle.sin();
            row[half + i] = angle.cos();
        }
    }
    let out = Tensor::from_vec(data, (1, t, dim), device)?;
    if dtype == DType::F32 {
        Ok(out)
    } else {
        Ok(out.to_dtype(dtype)?)
    }
}
