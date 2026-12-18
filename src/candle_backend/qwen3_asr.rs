//! Qwen3-ASR on Candle: Whisper-style Conv2d + windowed Transformer audio encoder + Qwen3 text decoder.
//!
//! Preserves exact official PyTorch NCHW/OIHW Conv2d layout, per-window encoder self-attention
//! (avoiding quadratic O(N^2) masks on long audio), explicit `head_dim` reading (critical for 0.6B),
//! split-half RoPE, offset-aware causal masks for prefix KV cache reuse, and load-time Q8_0 support.

use std::cell::RefCell;
use std::path::Path;

use anyhow::{anyhow, bail, Context, Result};
use candle_core::{DType, Device, Tensor, D};
use candle_nn::ops::softmax_last_dim;
use candle_nn::rotary_emb::rope;
use serde::Deserialize;
use tokenizers::Tokenizer;

use crate::audio::SAMPLE_RATE;
use crate::candle_backend::{
    compute_dtype, layer_norm, rms_norm, CandleQuant, CandleWeights, Embedding, Linear,
};
use crate::features::whisper_log_mel;
use crate::text_common::{
    after_cnn, load_qwen2_tokenizer, parse_qwen_output, split_chunks, Transcript,
};

/// Cap per-chunk audio length on Candle (5 minutes) so KV cache & prefill memory remain bounded on CPU/GPU.
const CANDLE_CHUNK_SECONDS: usize = 300;
const MAX_TOKENS: usize = 8192;
const BUDGET_BASE_TOKENS: usize = 64;
const BUDGET_TOKENS_PER_SECOND: usize = 20;
const PREFILL_STEP: usize = 1024;
/// Bound Conv2d micro-batch size (32 × 1s chunks) so 5-minute audio never materializes multi-GB conv buffers.
const CONV_MICRO_BATCH: usize = 32;
const MAX_ROPE_POS: usize = 32768;

#[derive(Deserialize)]
struct RawConfig {
    thinker_config: ThinkerConfig,
    #[serde(default)]
    support_languages: Vec<String>,
}

#[derive(Deserialize)]
struct ThinkerConfig {
    audio_config: AudioConfig,
    text_config: TextConfig,
}

#[derive(Deserialize, Clone)]
struct AudioConfig {
    d_model: usize,
    encoder_attention_heads: usize,
    encoder_layers: usize,
    num_mel_bins: usize,
    max_source_positions: usize,
    n_window: usize,
    n_window_infer: usize,
}

#[derive(Deserialize, Clone)]
struct TextConfig {
    num_hidden_layers: usize,
    num_attention_heads: usize,
    num_key_value_heads: usize,
    head_dim: usize,
    rms_norm_eps: f64,
    rope_theta: f64,
    #[serde(default = "default_tie_word_embeddings")]
    tie_word_embeddings: bool,
}

fn default_tie_word_embeddings() -> bool {
    true
}

struct PrefixCache {
    system_prompt: String,
    kv: Vec<KvCache>,
}

pub struct Qwen3Asr {
    encoder: AudioEncoder,
    decoder: TextDecoder,
    tokenizer: Tokenizer,
    languages: Vec<String>,
    eos: Vec<u32>,
    prefix_cache: RefCell<Option<PrefixCache>>,
}

impl Qwen3Asr {
    pub fn load(dir: &Path, device: &Device, quant: CandleQuant) -> Result<Self> {
        let raw: RawConfig = serde_json::from_slice(&std::fs::read(dir.join("config.json"))?)
            .context("failed to parse Qwen3-ASR config.json")?;
        let dtype = compute_dtype(device);
        let mut w = CandleWeights::load(dir, device, dtype)?;
        let encoder = AudioEncoder::load(&mut w, &raw.thinker_config.audio_config, quant)?;
        let decoder = TextDecoder::load(&mut w, &raw.thinker_config.text_config, quant)?;
        if raw.thinker_config.text_config.tie_word_embeddings {
            w.mark_ignored("lm_head.weight");
        }
        let left = w.leftover();
        if !left.is_empty() {
            bail!("{} weights were not used, e.g. {}", left.len(), left[0]);
        }
        let tokenizer = load_qwen2_tokenizer(dir)?;
        let eos = ["<|im_end|>", "<|endoftext|>"]
            .iter()
            .filter_map(|t| tokenizer.token_to_id(t))
            .collect();
        Ok(Self {
            encoder,
            decoder,
            tokenizer,
            languages: raw.support_languages,
            eos,
            prefix_cache: RefCell::new(None),
        })
    }

    pub fn transcribe(
        &self,
        pcm: &[f32],
        language: Option<&str>,
        system_prompt: Option<&str>,
    ) -> Result<Transcript> {
        let mut texts = Vec::new();
        let mut detected = None;
        for chunk in split_chunks(pcm, CANDLE_CHUNK_SECONDS) {
            let (text, lang) = self.transcribe_chunk(&chunk, language, system_prompt)?;
            texts.push(text);
            detected = detected.or(lang);
        }
        Ok(Transcript {
            text: texts.join(" ").trim().to_string(),
            language: detected,
        })
    }

    fn transcribe_chunk(
        &self,
        pcm: &[f32],
        language: Option<&str>,
        system_prompt: Option<&str>,
    ) -> Result<(String, Option<String>)> {
        let (mel, frames) = whisper_log_mel(pcm, self.encoder.n_mels);
        let audio = self.encoder.forward(&mel, frames)?;
        let budget = (BUDGET_BASE_TOKENS + BUDGET_TOKENS_PER_SECOND * pcm.len() / SAMPLE_RATE)
            .min(MAX_TOKENS);
        let tokens = self.generate_cached(&audio, language, system_prompt, budget)?;
        let text = self
            .tokenizer
            .decode(&tokens, true)
            .map_err(|e| anyhow!("failed to decode tokens: {e}"))?;
        Ok(parse_qwen_output(text, language))
    }

    fn language_prefix(&self, language: Option<&str>) -> String {
        match language {
            Some(lang) => {
                let name = self
                    .languages
                    .iter()
                    .find(|l| l.eq_ignore_ascii_case(lang))
                    .map(String::as_str)
                    .unwrap_or(lang);
                format!("language {name}<asr_text>")
            }
            None => String::new(),
        }
    }

    /// Return a cloned KV cache prefilled with the static system prompt + `<|audio_start|>` prefix.
    /// Recomputed only when the hotword / context prompt changes; cloning never mutates the cached prefix.
    fn cached_prefix_kv(&self, system_prompt: &str) -> Result<Vec<KvCache>> {
        if let Some(cached) = self.prefix_cache.borrow().as_ref() {
            if cached.system_prompt == system_prompt {
                return Ok(cached.kv.clone());
            }
        }
        let system = if system_prompt.is_empty() {
            String::new()
        } else {
            format!("{system_prompt}\n")
        };
        let prefix = format!("<|im_start|>system\n{system}<|im_end|>\n<|im_start|>user\n<|audio_start|>");
        let ids: Vec<u32> = self
            .tokenizer
            .encode(prefix, false)
            .map_err(|e| anyhow!("prefix tokenization failed: {e}"))?
            .get_ids()
            .to_vec();
        let embeds = self.decoder.embed.forward_ids(&ids)?;
        let total = embeds.dim(1)?;
        if total >= MAX_ROPE_POS {
            bail!(
                "system prompt prefix length {total} exceeds RoPE table capacity {MAX_ROPE_POS}"
            );
        }
        let mut cache: Vec<KvCache> = (0..self.decoder.layers.len()).map(|_| KvCache::default()).collect();
        let mut done = 0usize;
        while done < total {
            let n = PREFILL_STEP.min(total - done);
            let slice = embeds.narrow(1, done, n)?;
            let _h = self.decoder.forward(&slice, &mut cache)?;
            done += n;
        }
        *self.prefix_cache.borrow_mut() = Some(PrefixCache {
            system_prompt: system_prompt.to_string(),
            kv: cache.clone(),
        });
        Ok(cache)
    }

    fn generate_cached(
        &self,
        audio: &Tensor,
        language: Option<&str>,
        system_prompt: Option<&str>,
        max_tokens: usize,
    ) -> Result<Vec<u32>> {
        let sys = system_prompt.unwrap_or("");
        let mut cache = self.cached_prefix_kv(sys)?;

        let suffix = format!(
            "<|audio_end|><|im_end|>\n<|im_start|>assistant\n{}",
            self.language_prefix(language)
        );
        let suf_ids: Vec<u32> = self
            .tokenizer
            .encode(suffix, false)
            .map_err(|e| anyhow!("suffix tokenization failed: {e}"))?
            .get_ids()
            .to_vec();
        let suf_embeds = self.decoder.embed.forward_ids(&suf_ids)?;
        let audio = audio.to_dtype(suf_embeds.dtype())?.unsqueeze(0)?;
        let embeds = Tensor::cat(&[&audio, &suf_embeds], 1)?;

        let total = embeds.dim(1)?;
        let prefix_len = cache.first().map_or(0, |c| c.offset);
        if prefix_len + total >= MAX_ROPE_POS {
            bail!(
                "prompt + audio sequence length {} exceeds RoPE table capacity {MAX_ROPE_POS}",
                prefix_len + total
            );
        }
        let effective_budget = max_tokens.min(MAX_ROPE_POS - (prefix_len + total));
        let mut done = 0usize;
        while total - done > 1 {
            let n = PREFILL_STEP.min(total - done - 1);
            let slice = embeds.narrow(1, done, n)?;
            let _h = self.decoder.forward(&slice, &mut cache)?;
            done += n;
        }

        let mut x = embeds.narrow(1, done, 1)?;
        let mut out = Vec::new();
        loop {
            let h = self.decoder.forward(&x, &mut cache)?;
            let last = h.narrow(1, h.dim(1)? - 1, 1)?.squeeze(1)?;
            let logits = self.decoder.project_logits(&last)?;
            let tok = logits
                .to_dtype(DType::F32)?
                .argmax(D::Minus1)?
                .squeeze(0)?
                .to_scalar::<u32>()?;
            if self.eos.contains(&tok) {
                break;
            }
            if out.len() >= effective_budget {
                log::warn!(
                    "decoding stopped at the {effective_budget}-token budget for this audio; the model was probably repeating itself"
                );
                break;
            }
            out.push(tok);
            x = self.decoder.embed.forward_ids(&[tok])?;
        }
        Ok(out)
    }

    #[cfg(test)]
    pub fn debug_prefill_last_logits(&self, pcm: &[f32], system_prompt: &str, use_cache: bool) -> Result<Vec<f32>> {
        let (mel, frames) = whisper_log_mel(pcm, self.encoder.n_mels);
        let audio = self.encoder.forward(&mel, frames)?;
        let suffix = "<|audio_end|><|im_end|>\n<|im_start|>assistant\n";
        let suf_ids: Vec<u32> = self.tokenizer.encode(suffix, false).map_err(|e| anyhow!("{e}"))?.get_ids().to_vec();
        let suf_embeds = self.decoder.embed.forward_ids(&suf_ids)?;
        let audio = audio.to_dtype(suf_embeds.dtype())?.unsqueeze(0)?;

        let h = if use_cache {
            let mut cache = self.cached_prefix_kv(system_prompt)?;
            let embeds = Tensor::cat(&[&audio, &suf_embeds], 1)?;
            self.decoder.forward(&embeds, &mut cache)?
        } else {
            let system = if system_prompt.is_empty() { String::new() } else { format!("{system_prompt}\n") };
            let prefix = format!("<|im_start|>system\n{system}<|im_end|>\n<|im_start|>user\n<|audio_start|>");
            let pre_ids: Vec<u32> = self.tokenizer.encode(prefix, false).map_err(|e| anyhow!("{e}"))?.get_ids().to_vec();
            let pre_embeds = self.decoder.embed.forward_ids(&pre_ids)?;
            let embeds = Tensor::cat(&[&pre_embeds, &audio, &suf_embeds], 1)?;
            let mut cache: Vec<KvCache> = (0..self.decoder.layers.len()).map(|_| KvCache::default()).collect();
            self.decoder.forward(&embeds, &mut cache)?
        };
        let last = h.narrow(1, h.dim(1)? - 1, 1)?.squeeze(1)?;
        let logits = self.decoder.project_logits(&last)?.to_dtype(DType::F32)?.squeeze(0)?;
        Ok(logits.to_vec1::<f32>()?)
    }
}

struct EncoderLayer {
    q: Linear,
    k: Linear,
    v: Linear,
    o: Linear,
    ln1: (Tensor, Tensor),
    fc1: Linear,
    fc2: Linear,
    ln2: (Tensor, Tensor),
}

struct AudioEncoder {
    convs: Vec<(Tensor, Tensor)>,
    conv_out: Linear,
    pos: Tensor,
    layers: Vec<EncoderLayer>,
    ln_post: (Tensor, Tensor),
    proj1: Linear,
    proj2: Linear,
    heads: usize,
    d_model: usize,
    n_mels: usize,
    chunk: usize,
    infer_ratio: usize,
    device: Device,
    dtype: DType,
}

fn load_ln(w: &mut CandleWeights, prefix: &str) -> Result<(Tensor, Tensor)> {
    Ok((
        w.take(&format!("{prefix}.weight"))?,
        w.take(&format!("{prefix}.bias"))?,
    ))
}

impl AudioEncoder {
    fn load(w: &mut CandleWeights, c: &AudioConfig, quant: CandleQuant) -> Result<Self> {
        let p = "audio_tower";
        let convs = (1..=3)
            .map(|i| {
                // Candle Conv2d uses PyTorch OIHW layout natively; reject MLX OHWI weights explicitly.
                let wt = w.take(&format!("{p}.conv2d{i}.weight"))?;
                if i == 1 && wt.dim(1)? != 1 {
                    bail!(
                        "unexpected conv2d1 weight shape {:?} (expected PyTorch OIHW with in_channels=1)",
                        wt.dims()
                    );
                }
                let b = w.take(&format!("{p}.conv2d{i}.bias"))?.reshape((1, wt.dim(0)?, 1, 1))?;
                Ok((wt, b))
            })
            .collect::<Result<Vec<_>>>()?;

        let layers = (0..c.encoder_layers)
            .map(|i| {
                let l = format!("{p}.layers.{i}");
                Ok(EncoderLayer {
                    q: w.linear(&format!("{l}.self_attn.q_proj"), quant)?,
                    k: w.linear(&format!("{l}.self_attn.k_proj"), quant)?,
                    v: w.linear(&format!("{l}.self_attn.v_proj"), quant)?,
                    o: w.linear(&format!("{l}.self_attn.out_proj"), quant)?,
                    ln1: load_ln(w, &format!("{l}.self_attn_layer_norm"))?,
                    fc1: w.linear(&format!("{l}.fc1"), quant)?,
                    fc2: w.linear(&format!("{l}.fc2"), quant)?,
                    ln2: load_ln(w, &format!("{l}.final_layer_norm"))?,
                })
            })
            .collect::<Result<Vec<_>>>()?;

        let device = w.device().clone();
        let dtype = w.dtype();
        Ok(Self {
            convs,
            conv_out: w.linear(&format!("{p}.conv_out"), quant)?,
            pos: sinusoid(c.max_source_positions, c.d_model, &device, dtype)?,
            layers,
            ln_post: load_ln(w, &format!("{p}.ln_post"))?,
            proj1: w.linear(&format!("{p}.proj1"), quant)?,
            proj2: w.linear(&format!("{p}.proj2"), quant)?,
            heads: c.encoder_attention_heads,
            d_model: c.d_model,
            n_mels: c.num_mel_bins,
            chunk: c.n_window * 2,
            infer_ratio: c.n_window_infer / (c.n_window * 2),
            device,
            dtype,
        })
    }

    /// `mel` is laid out `[n_mels][frames]`; returns `[audio_tokens, output_dim]`.
    fn forward(&self, mel: &[f32], frames: usize) -> Result<Tensor> {
        let mut lens = vec![self.chunk; frames / self.chunk];
        if !frames.is_multiple_of(self.chunk) {
            lens.push(frames % self.chunk);
        }
        if lens.is_empty() {
            bail!("audio is too short");
        }

        // Micro-batch the 3×Conv2d + conv_out projection so long audio (up to 5 min) stays well under
        // a ~200 MiB working set instead of allocating multi-GB intermediate/im2col tensors.
        let mut parts = Vec::with_capacity(lens.len());
        let mut pos = 0usize;
        for batch_lens in lens.chunks(CONV_MICRO_BATCH) {
            let max_len = *batch_lens.iter().max().expect("non-empty conv micro-batch");
            let mut buf = vec![0f32; batch_lens.len() * self.n_mels * max_len];
            for (c, &len) in batch_lens.iter().enumerate() {
                for m in 0..self.n_mels {
                    let dst = (c * self.n_mels + m) * max_len;
                    buf[dst..dst + len].copy_from_slice(&mel[m * frames + pos..m * frames + pos + len]);
                }
                pos += len;
            }
            // PyTorch / Candle NCHW layout: [B, 1, n_mels, max_len]
            let mut x = Tensor::from_vec(buf, (batch_lens.len(), 1, self.n_mels, max_len), &self.device)?;
            if x.dtype() != self.dtype {
                x = x.to_dtype(self.dtype)?;
            }
            for (wt, b) in &self.convs {
                x = x.conv2d(wt, 1, 2, 1, 1)?.broadcast_add(b)?.gelu_erf()?;
            }
            // [B, C, F, T] -> [B, T, C, F] -> [B, T, C * F] (exact match with PyTorch & MLX order)
            let (b, c, f, t) = x.dims4()?;
            let x = x.permute((0, 3, 1, 2))?.contiguous()?.reshape((b, t, c * f))?;
            let pos_emb = self.pos.narrow(0, 0, t)?.unsqueeze(0)?;
            let x = self.conv_out.forward(&x)?.broadcast_add(&pos_emb)?;

            for (i, &len) in batch_lens.iter().enumerate() {
                let v = after_cnn(len);
                parts.push(x.narrow(0, i, 1)?.squeeze(0)?.narrow(0, 0, v)?);
            }
        }
        let h_all = Tensor::cat(&parts, 0)?;
        let n = h_all.dim(0)?;
        let total = after_cnn(frames);
        if total != n {
            bail!("encoder frame count mismatch: {total} != {n}");
        }

        // True per-window self-attention: never materialize a dense [1, 1, N, N] mask on long audio.
        let window = (after_cnn(self.chunk) * self.infer_ratio).max(1);
        let head_dim = self.d_model / self.heads;
        let scale = (head_dim as f64).powf(-0.5);

        let mut win_outputs = Vec::with_capacity(n.div_ceil(window));
        let mut start = 0usize;
        while start < n {
            let wlen = window.min(n - start);
            let mut h = h_all.narrow(0, start, wlen)?.unsqueeze(0)?;
            for l in &self.layers {
                let y = layer_norm(&h, &l.ln1.0, &l.ln1.1, 1e-5)?;
                let q = l.q.forward(&y)?.reshape((1, wlen, self.heads, head_dim))?.transpose(1, 2)?.contiguous()?;
                let k = l.k.forward(&y)?.reshape((1, wlen, self.heads, head_dim))?.transpose(1, 2)?.contiguous()?;
                let v = l.v.forward(&y)?.reshape((1, wlen, self.heads, head_dim))?.transpose(1, 2)?.contiguous()?;

                let scores = (q.to_dtype(DType::F32)?.matmul(&k.to_dtype(DType::F32)?.t()?)? * scale)?;
                let probs = softmax_last_dim(&scores)?.to_dtype(v.dtype())?;
                let a = probs
                    .matmul(&v)?
                    .transpose(1, 2)?
                    .contiguous()?
                    .reshape((1, wlen, self.d_model))?;
                h = (&h + l.o.forward(&a)?)?;

                let y = layer_norm(&h, &l.ln2.0, &l.ln2.1, 1e-5)?;
                let y = l.fc2.forward(&l.fc1.forward(&y)?.gelu_erf()?)?;
                h = (&h + y)?;
            }
            win_outputs.push(h.squeeze(0)?);
            start += wlen;
        }

        let h = if win_outputs.len() == 1 {
            win_outputs.pop().expect("non-empty window list")
        } else {
            Tensor::cat(&win_outputs, 0)?
        };
        let h = layer_norm(&h, &self.ln_post.0, &self.ln_post.1, 1e-5)?;
        self.proj2.forward(&self.proj1.forward(&h)?.gelu_erf()?)
    }
}

/// Whisper-style sinusoidal position encoding `[length, channels]`: sin in first half, cos in second.
fn sinusoid(length: usize, channels: usize, device: &Device, dtype: DType) -> Result<Tensor> {
    let half = channels / 2;
    let inc = (10000f64.ln() / (half - 1) as f64) as f32;
    let inv: Vec<f32> = (0..half).map(|i| (-(i as f32) * inc).exp()).collect();
    let mut data = vec![0f32; length * channels];
    for p in 0..length {
        let pf = p as f32;
        let row = &mut data[p * channels..(p + 1) * channels];
        for i in 0..half {
            let angle = pf * inv[i];
            row[i] = angle.sin();
            row[half + i] = angle.cos();
        }
    }
    let t = Tensor::from_vec(data, (length, channels), device)?;
    if dtype == DType::F32 {
        Ok(t)
    } else {
        Ok(t.to_dtype(dtype)?)
    }
}

struct DecoderLayer {
    q: Linear,
    k: Linear,
    v: Linear,
    o: Linear,
    q_norm: Tensor,
    k_norm: Tensor,
    in_norm: Tensor,
    post_norm: Tensor,
    gate: Linear,
    up: Linear,
    down: Linear,
}

struct TextDecoder {
    embed: Embedding,
    lm_head: Option<Linear>,
    layers: Vec<DecoderLayer>,
    norm: Tensor,
    cos: Tensor,
    sin: Tensor,
    heads: usize,
    kv_heads: usize,
    head_dim: usize,
    eps: f64,
}

#[derive(Default, Clone)]
struct KvCache {
    k: Option<Tensor>,
    v: Option<Tensor>,
    offset: usize,
}

impl KvCache {
    fn update(&mut self, k: Tensor, v: Tensor) -> Result<(Tensor, Tensor)> {
        let (k, v) = match (self.k.take(), self.v.take()) {
            (Some(pk), Some(pv)) => (Tensor::cat(&[&pk, &k], 2)?, Tensor::cat(&[&pv, &v], 2)?),
            _ => (k, v),
        };
        self.offset = k.dim(2)?;
        self.k = Some(k.clone());
        self.v = Some(v.clone());
        Ok((k, v))
    }
}

impl TextDecoder {
    fn project_logits(&self, last: &Tensor) -> Result<Tensor> {
        match &self.lm_head {
            Some(head) => head.forward(last),
            None => self.embed.as_linear(last),
        }
    }

    fn load(w: &mut CandleWeights, c: &TextConfig, quant: CandleQuant) -> Result<Self> {
        let layers = (0..c.num_hidden_layers)
            .map(|i| {
                let l = format!("model.layers.{i}");
                Ok(DecoderLayer {
                    q: w.linear(&format!("{l}.self_attn.q_proj"), quant)?,
                    k: w.linear(&format!("{l}.self_attn.k_proj"), quant)?,
                    v: w.linear(&format!("{l}.self_attn.v_proj"), quant)?,
                    o: w.linear(&format!("{l}.self_attn.o_proj"), quant)?,
                    q_norm: w.take(&format!("{l}.self_attn.q_norm.weight"))?,
                    k_norm: w.take(&format!("{l}.self_attn.k_norm.weight"))?,
                    in_norm: w.take(&format!("{l}.input_layernorm.weight"))?,
                    post_norm: w.take(&format!("{l}.post_attention_layernorm.weight"))?,
                    gate: w.linear(&format!("{l}.mlp.gate_proj"), quant)?,
                    up: w.linear(&format!("{l}.mlp.up_proj"), quant)?,
                    down: w.linear(&format!("{l}.mlp.down_proj"), quant)?,
                })
            })
            .collect::<Result<Vec<_>>>()?;

        let embed = w.embedding("model.embed_tokens", quant)?;
        let lm_head = if c.tie_word_embeddings {
            None
        } else {
            Some(w.linear("lm_head", quant)?)
        };
        let norm = w.take("model.norm.weight")?;
        let (cos, sin) = build_rope_tables(MAX_ROPE_POS, c.head_dim, c.rope_theta, w.device(), w.dtype())?;
        Ok(Self {
            embed,
            lm_head,
            layers,
            norm,
            cos,
            sin,
            heads: c.num_attention_heads,
            kv_heads: c.num_key_value_heads,
            head_dim: c.head_dim,
            eps: c.rms_norm_eps,
        })
    }

    fn forward(&self, x: &Tensor, cache: &mut [KvCache]) -> Result<Tensor> {
        let (b, l, _) = x.dims3()?;
        let past_len = cache.first().map_or(0, |c| c.offset);
        if past_len + l > MAX_ROPE_POS {
            bail!(
                "decoder sequence length {} exceeds RoPE table capacity {MAX_ROPE_POS}",
                past_len + l
            );
        }
        let cos = self.cos.narrow(0, past_len, l)?.contiguous()?;
        let sin = self.sin.narrow(0, past_len, l)?.contiguous()?;
        let scale = (self.head_dim as f64).powf(-0.5);
        let repeat = self.heads / self.kv_heads;

        // Build offset-aware causal mask once for all layers when prefilling multiple tokens:
        // query i may attend to key j iff j <= past_len + i.
        let causal_mask = if l > 1 {
            let total_k = past_len + l;
            let mut m = vec![0f32; l * total_k];
            for qi in 0..l {
                let allow = past_len + qi;
                for kj in (allow + 1)..total_k {
                    m[qi * total_k + kj] = f32::NEG_INFINITY;
                }
            }
            Some(Tensor::from_vec(m, (1, 1, l, total_k), x.device())?)
        } else {
            None
        };

        let mut x = x.clone();
        for (layer, c) in self.layers.iter().zip(cache.iter_mut()) {
            let h = rms_norm(&x, &layer.in_norm, self.eps)?;
            let q = layer.q.forward(&h)?.reshape((b, l, self.heads, self.head_dim))?;
            let k = layer.k.forward(&h)?.reshape((b, l, self.kv_heads, self.head_dim))?;
            let v = layer.v.forward(&h)?.reshape((b, l, self.kv_heads, self.head_dim))?;

            let q = rms_norm(&q, &layer.q_norm, self.eps)?.transpose(1, 2)?.contiguous()?;
            let k = rms_norm(&k, &layer.k_norm, self.eps)?.transpose(1, 2)?.contiguous()?;
            let v = v.transpose(1, 2)?.contiguous()?;

            // Split-half RoPE matching Qwen3 and MLX fast::rope(..., traditional=false).
            let q = rope(&q, &cos, &sin)?;
            let k = rope(&k, &cos, &sin)?;
            let (k, v) = c.update(k, v)?;

            let k_rep = repeat_kv(&k, repeat)?;
            let v_rep = repeat_kv(&v, repeat)?;

            let mut scores = (q.to_dtype(DType::F32)?.matmul(&k_rep.to_dtype(DType::F32)?.t()?)? * scale)?;
            if let Some(mask) = &causal_mask {
                scores = scores.broadcast_add(mask)?;
            }
            let probs = softmax_last_dim(&scores)?.to_dtype(v_rep.dtype())?;
            let a = probs
                .matmul(&v_rep)?
                .transpose(1, 2)?
                .contiguous()?
                .reshape((b, l, self.heads * self.head_dim))?;
            x = (&x + layer.o.forward(&a)?)?;

            let h = rms_norm(&x, &layer.post_norm, self.eps)?;
            let g = candle_nn::ops::silu(&layer.gate.forward(&h)?)?.mul(&layer.up.forward(&h)?)?;
            x = (&x + layer.down.forward(&g)?)?;
        }
        rms_norm(&x, &self.norm, self.eps)
    }
}

fn repeat_kv(x: &Tensor, n_rep: usize) -> Result<Tensor> {
    if n_rep == 1 {
        return Ok(x.contiguous()?);
    }
    let (b, kv_heads, t, d) = x.dims4()?;
    Ok(x
        .unsqueeze(2)?
        .expand((b, kv_heads, n_rep, t, d))?
        .reshape((b, kv_heads * n_rep, t, d))?
        .contiguous()?)
}

fn build_rope_tables(
    max_len: usize,
    head_dim: usize,
    theta: f64,
    device: &Device,
    dtype: DType,
) -> Result<(Tensor, Tensor)> {
    let half = head_dim / 2;
    let inv_freq: Vec<f64> = (0..half)
        .map(|i| 1.0 / theta.powf((2 * i) as f64 / head_dim as f64))
        .collect();
    let mut cos_v = Vec::with_capacity(max_len * half);
    let mut sin_v = Vec::with_capacity(max_len * half);
    for pos in 0..max_len {
        let p = pos as f64;
        for &inv in &inv_freq {
            let angle = p * inv;
            cos_v.push(angle.cos() as f32);
            sin_v.push(angle.sin() as f32);
        }
    }
    let cos = Tensor::from_vec(cos_v, (max_len, half), device)?.to_dtype(dtype)?;
    let sin = Tensor::from_vec(sin_v, (max_len, half), device)?.to_dtype(dtype)?;
    Ok((cos, sin))
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Ignored by default because it requires a local Qwen3-ASR safetensors checkpoint
    /// (pass `SOTTOVOCE_TEST_MODEL=/path/to/model`). Verifies that cached prefix KV prefill
    /// matches full uncached prefill logits numerically.
    #[test]
    #[ignore]
    fn prefill_cache_matches_full_prefill() {
        let model_dir = std::env::var("SOTTOVOCE_TEST_MODEL")
            .expect("set SOTTOVOCE_TEST_MODEL to a local Qwen3-ASR directory");
        let quant = match std::env::var("SOTTOVOCE_TEST_QUANT").as_deref() {
            Ok("none") => CandleQuant::None,
            _ => CandleQuant::Q8_0,
        };
        let asr = Qwen3Asr::load(Path::new(&model_dir), &Device::Cpu, quant).unwrap();
        // 1.5s deterministic synthetic tone + silence so audio encoder produces real frames.
        let pcm: Vec<f32> = (0..24_000)
            .map(|i| ((i as f32) * 0.03).sin() * 0.1)
            .collect();
        let prompt = "Sottovoce, Qwen3-ASR";
        let uncached1 = asr.debug_prefill_last_logits(&pcm, prompt, false).unwrap();
        let uncached2 = asr.debug_prefill_last_logits(&pcm, prompt, false).unwrap();
        let det_diff = uncached1
            .iter()
            .zip(uncached2.iter())
            .map(|(a, b)| (a - b).abs())
            .fold(0f32, f32::max);
        let uncached = uncached2;
        let cached = asr.debug_prefill_last_logits(&pcm, prompt, true).unwrap();
        assert_eq!(uncached.len(), cached.len());
        let max_diff = uncached
            .iter()
            .zip(cached.iter())
            .map(|(a, b)| (a - b).abs())
            .fold(0f32, f32::max);
        let mean_diff: f32 = uncached
            .iter()
            .zip(cached.iter())
            .map(|(a, b)| (a - b).abs())
            .sum::<f32>()
            / uncached.len() as f32;
        let argmax_uncached = uncached
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.total_cmp(b.1))
            .unwrap()
            .0;
        let argmax_cached = cached
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.total_cmp(b.1))
            .unwrap()
            .0;
        eprintln!(
            "prefill parity (quant={}): det_diff={det_diff:.6e}, max_abs_diff={max_diff:.6e}, mean_abs_diff={mean_diff:.6e}, argmax=({argmax_uncached}, {argmax_cached})",
            quant.label()
        );
        assert_eq!(det_diff, 0.0, "uncached prefill is not deterministic");
        assert_eq!(argmax_uncached, argmax_cached, "cached vs uncached argmax diverged");
        if quant == CandleQuant::None {
            assert!(
                max_diff < 1e-3,
                "dense cached vs uncached prefill logits diverged: {max_diff}"
            );
        }
    }
}
