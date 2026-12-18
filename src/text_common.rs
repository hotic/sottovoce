//! Backend-agnostic text, tokenizer, chunking, and language helpers shared across backends.

use std::collections::BTreeMap;
use std::path::Path;

use anyhow::{anyhow, bail, Context, Result};
use serde::Deserialize;
use tokenizers::decoders::byte_level::ByteLevel as ByteLevelDecoder;
use tokenizers::models::bpe::BPE;
use tokenizers::normalizers::unicode::NFC;
use tokenizers::pre_tokenizers::byte_level::ByteLevel;
use tokenizers::pre_tokenizers::sequence::Sequence;
use tokenizers::pre_tokenizers::split::{Split, SplitPattern};
use tokenizers::{AddedToken, SplitDelimiterBehavior, Tokenizer};

use crate::audio::SAMPLE_RATE;

/// Audio longer than 20 minutes is split at low-energy points (matches mlx-audio's default chunk_duration).
pub const CHUNK_SECONDS: usize = 1200;

/// The OpenAI API passes ISO codes; Qwen3-ASR expects English language names.
pub const LANGUAGES: &[(&str, &str)] = &[
    ("zh", "Chinese"),
    ("cmn", "Chinese"),
    ("yue", "Cantonese"),
    ("en", "English"),
    ("ja", "Japanese"),
    ("ko", "Korean"),
    ("fr", "French"),
    ("de", "German"),
    ("es", "Spanish"),
    ("ru", "Russian"),
    ("it", "Italian"),
    ("pt", "Portuguese"),
];

#[derive(Debug, Clone)]
pub struct Transcript {
    pub text: String,
    /// Detected language name (e.g. "Chinese"); equals the requested language when the caller set one.
    pub language: Option<String>,
}

/// Map an ISO code like `"zh"` to Qwen3-ASR's English language name, leaving unknown values intact.
pub fn map_language_name(lang: String) -> String {
    let lower = lang.to_lowercase();
    LANGUAGES
        .iter()
        .find(|(k, _)| *k == lower)
        .map(|(_, v)| (*v).to_string())
        .unwrap_or(lang)
}

/// Build the Qwen3-ASR system context prompt from optional caller prompt and merged hotwords.
pub fn build_system_prompt(prompt: Option<String>, hotwords: &[String]) -> Option<String> {
    let prompt = prompt.filter(|p| !p.is_empty());
    let words = hotwords.join(", ");
    match (prompt, words.is_empty()) {
        (Some(p), false) => Some(format!("{p}\n{words}")),
        (Some(p), true) => Some(p),
        (None, false) => Some(words),
        (None, true) => None,
    }
}

/// Parse auto-detected Qwen3-ASR output `"language Chinese<asr_text>..."` into `(text, detected_language)`.
pub fn parse_qwen_output(text: String, forced_language: Option<&str>) -> (String, Option<String>) {
    if forced_language.is_some() {
        return (text, forced_language.map(str::to_string));
    }
    match (text.strip_prefix("language "), text.find("<asr_text>")) {
        (Some(_), Some(pos)) => {
            let lang = text["language ".len()..pos].trim().to_string();
            let body = text[pos + "<asr_text>".len()..].to_string();
            (body, (!lang.is_empty() && lang != "None").then_some(lang))
        }
        _ => (text, None),
    }
}

/// Build the Qwen2 BPE tokenizer from `vocab.json`, `merges.txt`, and `tokenizer_config.json`.
pub fn load_qwen2_tokenizer(dir: &Path) -> Result<Tokenizer> {
    const PATTERN: &str = r"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+";
    let vocab = dir.join("vocab.json");
    let merges = dir.join("merges.txt");
    let bpe = BPE::from_file(&vocab.to_string_lossy(), &merges.to_string_lossy())
        .build()
        .map_err(|e| anyhow!("failed to load BPE vocabulary: {e}"))?;
    let mut tk = Tokenizer::new(bpe);
    tk.with_normalizer(Some(NFC));
    let split = Split::new(SplitPattern::Regex(PATTERN.into()), SplitDelimiterBehavior::Isolated, false)
        .map_err(|e| anyhow!("invalid pre-tokenizer regex: {e}"))?;
    tk.with_pre_tokenizer(Some(Sequence::new(vec![
        split.into(),
        ByteLevel::new(false, false, false).into(),
    ])));
    tk.with_decoder(Some(ByteLevelDecoder::default()));

    #[derive(Deserialize)]
    struct Added {
        content: String,
        special: bool,
    }
    #[derive(Deserialize)]
    struct TokCfg {
        added_tokens_decoder: BTreeMap<String, Added>,
    }
    let cfg: TokCfg = serde_json::from_slice(
        &std::fs::read(dir.join("tokenizer_config.json"))
            .with_context(|| format!("failed to read {}", dir.join("tokenizer_config.json").display()))?,
    )?;
    let mut added: Vec<(u32, Added)> = cfg
        .added_tokens_decoder
        .into_iter()
        .map(|(id, t)| Ok((id.parse::<u32>()?, t)))
        .collect::<Result<_>>()?;
    added.sort_by_key(|(id, _)| *id);
    for (id, t) in added {
        let tok = AddedToken::from(t.content.clone(), t.special).normalized(false);
        if t.special {
            tk.add_special_tokens(&[tok]);
        } else {
            tk.add_tokens(&[tok]);
        }
        if tk.token_to_id(&t.content) != Some(id) {
            bail!(
                "added token {} should have id {id}, got {:?}",
                t.content,
                tk.token_to_id(&t.content)
            );
        }
    }
    Ok(tk)
}

/// Split very long audio at low-energy points; pad anything shorter than 1 second to 1 second.
pub fn split_chunks(pcm: &[f32], max_seconds: usize) -> Vec<Vec<f32>> {
    let min = SAMPLE_RATE;
    let pad = |c: &[f32]| {
        let mut v = c.to_vec();
        if v.len() < min {
            v.resize(min, 0.0);
        }
        v
    };
    let max = max_seconds.max(1) * SAMPLE_RATE;
    if pcm.len() <= max {
        return vec![pad(pcm)];
    }
    let search = (5 * SAMPLE_RATE).min(max / 4);
    let win = SAMPLE_RATE / 10;
    let mut out = Vec::new();
    let mut start = 0;
    while start < pcm.len() {
        let end = (start + max).min(pcm.len());
        if end >= pcm.len() {
            out.push(pad(&pcm[start..]));
            break;
        }
        let (s0, s1) = (start.max(end.saturating_sub(search)), (end + search).min(pcm.len()));
        let region = &pcm[s0..s1];
        let mut cut = end;
        if region.len() > win {
            let mut acc: f64 = region[..win].iter().map(|&x| f64::from(x).powi(2)).sum();
            let (mut best, mut best_i) = (acc, 0);
            for i in 1..=region.len() - win {
                acc += f64::from(region[i + win - 1]).powi(2) - f64::from(region[i - 1]).powi(2);
                if acc < best {
                    best = acc;
                    best_i = i;
                }
            }
            cut = s0 + best_i + win / 2;
        }
        let cut = cut.max(start + SAMPLE_RATE);
        out.push(pad(&pcm[start..cut]));
        start = cut;
    }
    out
}

/// Frame count after Qwen3-ASR's three stride-2 convolutions on 100-frame chunks.
pub fn after_cnn(len: usize) -> usize {
    let f = |x: i64| (x - 1).div_euclid(2) + 1;
    let rem = (len % 100) as i64;
    (f(f(f(rem))) + (len / 100) as i64 * 13) as usize
}

/// AddShift (negated mean) and Rescale (inverse std) from SenseVoice's `am.mvn`.
pub fn parse_am_mvn(text: &str) -> Result<(Vec<f32>, Vec<f32>)> {
    let section = |tag: &str| -> Result<Vec<f32>> {
        let rest = &text[text.find(tag).ok_or_else(|| anyhow!("am.mvn is missing {tag}"))?..];
        let rest = &rest[rest
            .find("<LearnRateCoef>")
            .ok_or_else(|| anyhow!("am.mvn has an unexpected format"))?..];
        let s = rest.find('[').ok_or_else(|| anyhow!("am.mvn missing '['"))? + 1;
        let e = rest.find(']').ok_or_else(|| anyhow!("am.mvn missing ']'"))?;
        if e < s {
            bail!("am.mvn bracket order invalid");
        }
        rest[s..e]
            .split_whitespace()
            .map(|x| x.parse::<f32>().map_err(Into::into))
            .collect()
    };
    Ok((section("<AddShift>")?, section("<Rescale>")?))
}

#[derive(Debug, Clone)]
pub enum PieceKind {
    Normal,
    Unknown,
    Control,
    Byte(u8),
}

#[derive(Debug, Clone)]
pub struct Piece {
    pub text: String,
    pub kind: PieceKind,
}

/// Parse a SentencePiece ModelProto (`chn_jpn_yue_eng_ko_spectok.bpe.model`).
pub fn load_sentencepiece_pieces(path: &Path) -> Result<Vec<Piece>> {
    let data = std::fs::read(path).with_context(|| format!("failed to read {}", path.display()))?;
    let mut pieces = Vec::new();
    let mut r = ProtoReader(&data);
    while let Some((field, value)) = r.next()? {
        let (1, Wire::Bytes(msg)) = (field, value) else {
            continue;
        };
        let (mut text, mut kind) = (String::new(), 1u64);
        let mut m = ProtoReader(msg);
        while let Some((f, v)) = m.next()? {
            match (f, v) {
                (1, Wire::Bytes(b)) => text = String::from_utf8_lossy(b).into_owned(),
                (3, Wire::Varint(t)) => kind = t,
                _ => {}
            }
        }
        let kind = match kind {
            2 => PieceKind::Unknown,
            3 => PieceKind::Control,
            6 => {
                let hex = text.trim_start_matches("<0x").trim_end_matches('>');
                PieceKind::Byte(u8::from_str_radix(hex, 16).unwrap_or(b'?'))
            }
            _ => PieceKind::Normal,
        };
        pieces.push(Piece { text, kind });
    }
    if pieces.is_empty() {
        bail!("no pieces in sentencepiece model: {}", path.display());
    }
    Ok(pieces)
}

pub fn decode_sentencepiece(pieces: &[Piece], ids: &[u32]) -> String {
    let mut bytes = Vec::new();
    for &id in ids {
        match pieces.get(id as usize) {
            Some(Piece { kind: PieceKind::Byte(b), .. }) => bytes.push(*b),
            Some(Piece { kind: PieceKind::Normal, text }) => bytes.extend_from_slice(text.as_bytes()),
            Some(Piece { kind: PieceKind::Unknown, .. }) => bytes.extend_from_slice(" ⁇ ".as_bytes()),
            _ => {}
        }
    }
    String::from_utf8_lossy(&bytes).replace('▁', " ").trim().to_string()
}

enum Wire<'a> {
    Varint(u64),
    Bytes(&'a [u8]),
    Other,
}

struct ProtoReader<'a>(&'a [u8]);

impl<'a> ProtoReader<'a> {
    fn varint(&mut self) -> Result<u64> {
        let mut v = 0u64;
        for shift in (0..64).step_by(7) {
            let (&b, rest) = self.0.split_first().ok_or_else(|| anyhow!("truncated protobuf"))?;
            self.0 = rest;
            v |= u64::from(b & 0x7f) << shift;
            if b & 0x80 == 0 {
                return Ok(v);
            }
        }
        bail!("protobuf varint too long")
    }

    fn next(&mut self) -> Result<Option<(u64, Wire<'a>)>> {
        if self.0.is_empty() {
            return Ok(None);
        }
        let key = self.varint()?;
        let value = match key & 7 {
            0 => Wire::Varint(self.varint()?),
            1 | 5 => {
                let n = if key & 7 == 1 { 8 } else { 4 };
                if self.0.len() < n {
                    bail!("truncated protobuf");
                }
                self.0 = &self.0[n..];
                Wire::Other
            }
            2 => {
                let n = self.varint()? as usize;
                if self.0.len() < n {
                    bail!("truncated protobuf");
                }
                let (b, rest) = self.0.split_at(n);
                self.0 = rest;
                Wire::Bytes(b)
            }
            w => bail!("unsupported protobuf wire type {w}"),
        };
        Ok(Some((key >> 3, value)))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn after_cnn_matches_chunked_formula() {
        assert_eq!(after_cnn(100), 13);
        assert_eq!(after_cnn(200), 26);
        assert_eq!(after_cnn(101), 14);
        assert_eq!(after_cnn(150), 13 + 7);
        assert_eq!(after_cnn(99), 13);
    }

    #[test]
    fn parse_qwen_output_extracts_language_and_body() {
        let (body, lang) = parse_qwen_output("language Chinese<asr_text>你好世界".into(), None);
        assert_eq!(body, "你好世界");
        assert_eq!(lang.as_deref(), Some("Chinese"));

        let (body2, lang2) = parse_qwen_output("language None<asr_text>".into(), None);
        assert_eq!(body2, "");
        assert_eq!(lang2, None);

        let (body3, lang3) = parse_qwen_output("hello".into(), Some("English"));
        assert_eq!(body3, "hello");
        assert_eq!(lang3.as_deref(), Some("English"));
    }

    #[test]
    fn split_chunks_pads_short_and_splits_long() {
        let short = vec![0.1f32; 4000];
        let chunks = split_chunks(&short, 10);
        assert_eq!(chunks.len(), 1);
        assert_eq!(chunks[0].len(), SAMPLE_RATE);

        let long = vec![0.05f32; SAMPLE_RATE * 25];
        let chunks = split_chunks(&long, 10);
        assert!(chunks.len() >= 3);
        assert!(chunks.iter().all(|c| c.len() >= SAMPLE_RATE));
    }
}
