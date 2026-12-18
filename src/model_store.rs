//! Hugging Face cache lookup, platform model presets, and resumable verified model downloads.
//!
//! Files download straight into `<hf_cache>/models--org--name/snapshots/<commit>/` via `.incomplete`
//! staging files, and `refs/main` is written atomically last so running servers never see a partial snapshot.

use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Component, Path, PathBuf};
use std::time::{Duration, Instant};

use anyhow::{anyhow, bail, Context, Result};
use reqwest::header::{AUTHORIZATION, CONTENT_RANGE, RANGE};
use reqwest::Client;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

use crate::instance::FileLock;
use crate::paths;

const ENDPOINTS: &[&str] = &["https://huggingface.co", "https://hf-mirror.com"];
const SKIPPED_FILES: &[&str] = &[".gitattributes", "README.md"];
const MAX_ATTEMPTS: usize = 5;

#[derive(Debug, Clone, Copy, Serialize)]
pub struct ModelPreset {
    pub alias: &'static str,
    pub repo: &'static str,
    pub role: &'static str,
    pub approx_size: &'static str,
    pub default_for_platform: bool,
}

/// Platform-appropriate model presets.
/// macOS Apple Silicon defaults to 8-bit MLX checkpoints; Windows / Linux use official HF safetensors.
pub fn platform_presets() -> &'static [ModelPreset] {
    #[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
    {
        const PRESETS: &[ModelPreset] = &[
            ModelPreset {
                alias: "1.7b",
                repo: "mlx-community/Qwen3-ASR-1.7B-8bit",
                role: "main",
                approx_size: "2.5 GB",
                default_for_platform: true,
            },
            ModelPreset {
                alias: "0.6b",
                repo: "mlx-community/Qwen3-ASR-0.6B-8bit",
                role: "main",
                approx_size: "1.0 GB",
                default_for_platform: false,
            },
            ModelPreset {
                alias: "preview",
                repo: "mlx-community/SenseVoiceSmall",
                role: "preview",
                approx_size: "0.9 GB",
                default_for_platform: false,
            },
        ];
        PRESETS
    }
    #[cfg(not(all(feature = "mlx", target_os = "macos", target_arch = "aarch64")))]
    {
        const PRESETS: &[ModelPreset] = &[
            ModelPreset {
                alias: "0.6b",
                repo: "Qwen/Qwen3-ASR-0.6B",
                role: "main",
                approx_size: "1.9 GB",
                default_for_platform: true,
            },
            ModelPreset {
                alias: "1.7b",
                repo: "Qwen/Qwen3-ASR-1.7B",
                role: "main",
                approx_size: "4.7 GB",
                default_for_platform: false,
            },
            ModelPreset {
                alias: "preview",
                repo: "mlx-community/SenseVoiceSmall",
                role: "preview",
                approx_size: "0.9 GB",
                default_for_platform: false,
            },
        ];
        PRESETS
    }
}

pub fn default_main_model() -> &'static str {
    #[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
    {
        "mlx-community/Qwen3-ASR-1.7B-8bit"
    }
    #[cfg(not(all(feature = "mlx", target_os = "macos", target_arch = "aarch64")))]
    {
        "Qwen/Qwen3-ASR-0.6B"
    }
}

pub fn default_preview_model() -> &'static str {
    #[cfg(all(feature = "mlx", target_os = "macos", target_arch = "aarch64"))]
    {
        "mlx-community/SenseVoiceSmall"
    }
    #[cfg(not(all(feature = "mlx", target_os = "macos", target_arch = "aarch64")))]
    {
        // Keep preview opt-in on Candle CPU so CPU users do not load a second ~1 GB model by default.
        ""
    }
}

/// Resolve a short preset alias (`0.6b`, `1.7b`, `preview`) or pass through a repo id / local path.
pub fn resolve_alias(spec: &str) -> String {
    let trimmed = spec.trim();
    for preset in platform_presets() {
        if preset.alias.eq_ignore_ascii_case(trimmed) {
            return preset.repo.to_string();
        }
    }
    trimmed.to_string()
}

pub fn repo_cache_dir(repo: &str) -> Result<PathBuf> {
    let cache = paths::hf_cache_dir().ok_or_else(|| anyhow!("Hugging Face cache directory not found"))?;
    Ok(cache.join(format!("models--{}", repo.replace('/', "--"))))
}

/// Resolve a model id to a local directory: existing directories are used as-is; otherwise look up
/// `<hf_cache>/models--org--name/snapshots/<refs/main>`. The server never downloads models on its own.
pub fn resolve_model_dir(id: &str) -> Result<PathBuf> {
    let p = paths::expand_home(id);
    if p.is_dir() {
        return Ok(p);
    }
    let repo = repo_cache_dir(id)?;
    let rev = fs::read_to_string(repo.join("refs").join("main")).with_context(|| {
        format!(
            "model {id} not found locally ({}); run `sottovoce models download {id}` first",
            repo.display()
        )
    })?;
    let dir = repo.join("snapshots").join(rev.trim());
    if !dir.is_dir() {
        bail!("model snapshot directory does not exist: {}", dir.display());
    }
    Ok(dir)
}

/// True when `refs/main` resolves to a snapshot containing `config.json` and at least one `.safetensors` file.
pub fn is_model_complete(repo: &str) -> bool {
    let Ok(dir) = resolve_model_dir(repo) else {
        return false;
    };
    if !dir.join("config.json").is_file() {
        return false;
    }
    let Ok(entries) = fs::read_dir(&dir) else {
        return false;
    };
    entries
        .filter_map(|e| e.ok())
        .any(|e| e.path().extension().is_some_and(|x| x == "safetensors") && e.path().is_file())
}

#[derive(Debug, Clone, Serialize)]
pub struct CachedModel {
    pub repo: String,
    pub complete: bool,
    pub snapshot: Option<PathBuf>,
    pub bytes: u64,
}

pub fn list_cached_models() -> Result<Vec<CachedModel>> {
    let Some(root) = paths::hf_cache_dir() else {
        return Ok(Vec::new());
    };
    if !root.is_dir() {
        return Ok(Vec::new());
    }
    let mut out = Vec::new();
    for entry in fs::read_dir(&root)? {
        let entry = entry?;
        let name = entry.file_name().to_string_lossy().into_owned();
        let Some(rest) = name.strip_prefix("models--") else {
            continue;
        };
        let repo = rest.replacen("--", "/", 1);
        let snapshot = resolve_model_dir(&repo).ok();
        let complete = is_model_complete(&repo);
        let bytes = snapshot.as_deref().map(dir_size_bytes).unwrap_or(0);
        out.push(CachedModel { repo, complete, snapshot, bytes });
    }
    out.sort_by(|a, b| a.repo.cmp(&b.repo));
    Ok(out)
}

fn dir_size_bytes(dir: &Path) -> u64 {
    let Ok(entries) = fs::read_dir(dir) else {
        return 0;
    };
    let mut total = 0u64;
    for entry in entries.flatten() {
        let path = entry.path();
        if let Ok(meta) = fs::metadata(&path) {
            if meta.is_file() {
                total = total.saturating_add(meta.len());
            } else if meta.is_dir() {
                total = total.saturating_add(dir_size_bytes(&path));
            }
        }
    }
    total
}

#[derive(Debug, Clone, Serialize)]
#[serde(tag = "event", rename_all = "snake_case")]
pub enum DownloadEvent {
    Manifest { repo: String, endpoint: String, commit: String, total: u64, files: usize },
    Progress { repo: String, file: String, done: u64, total: u64 },
    Verifying { repo: String, file: String },
    Done { repo: String, snapshot: String, total: u64 },
}

#[derive(Debug, Clone, Default)]
pub struct DownloadOptions {
    /// Override the primary endpoint (e.g. `https://hf-mirror.com` or `HF_ENDPOINT`).
    pub endpoint: Option<String>,
}

#[derive(Deserialize)]
struct RepoInfo {
    sha: String,
    siblings: Vec<RepoFile>,
}

#[derive(Deserialize)]
struct RepoFile {
    rfilename: String,
    size: Option<u64>,
    lfs: Option<LfsInfo>,
}

#[derive(Deserialize)]
struct LfsInfo {
    sha256: String,
}

/// Download a Hugging Face repository into the local HF cache with resume, LFS SHA-256 verification,
/// single-endpoint commit pinning, and atomic `refs/main` publication.
pub async fn download_model<F>(repo: &str, opts: &DownloadOptions, mut on_event: F) -> Result<PathBuf>
where
    F: FnMut(DownloadEvent),
{
    validate_repo_id(repo)?;
    let repo_dir = repo_cache_dir(repo)?;
    fs::create_dir_all(&repo_dir)
        .with_context(|| format!("failed to create cache directory {}", repo_dir.display()))?;

    // Per-repo download lock prevents concurrent CLI/app downloads from clobbering `.incomplete` files.
    let _lock = FileLock::try_acquire(&repo_dir.join(".download.lock"))
        .with_context(|| format!("another download is already in progress for {repo}"))?;

    let client = Client::builder()
        .connect_timeout(Duration::from_secs(15))
        .read_timeout(Duration::from_secs(60))
        .user_agent(format!("sottovoce/{}", env!("CARGO_PKG_VERSION")))
        .build()?;

    let hf_token = std::env::var("HF_TOKEN")
        .or_else(|_| std::env::var("HUGGING_FACE_HUB_TOKEN"))
        .ok()
        .filter(|t| !t.trim().is_empty());

    let endpoints = candidate_endpoints(opts.endpoint.as_deref());
    let (endpoint, info) = fetch_manifest(&client, repo, &endpoints, hf_token.as_deref()).await?;
    validate_manifest(&info)?;

    let files: Vec<&RepoFile> = info
        .siblings
        .iter()
        .filter(|f| !SKIPPED_FILES.contains(&f.rfilename.as_str()))
        .collect();
    if files.is_empty() {
        bail!("repository {repo} has no downloadable files");
    }

    let snapshot = repo_dir.join("snapshots").join(&info.sha);
    fs::create_dir_all(&snapshot)?;

    let total: u64 = files.iter().map(|f| f.size.unwrap_or(0)).sum();
    on_event(DownloadEvent::Manifest {
        repo: repo.to_string(),
        endpoint: endpoint.clone(),
        commit: info.sha.clone(),
        total,
        files: files.len(),
    });

    let mut done: u64 = files.iter().map(|f| existing_bytes(&snapshot, &f.rfilename)).sum();
    let mut last_report = Instant::now() - Duration::from_secs(1);

    // Only send HF credentials to official huggingface.co, never to third-party mirrors.
    let token_for_endpoint = is_official_hf(&endpoint).then_some(hf_token.as_deref()).flatten();

    for file in &files {
        let target = snapshot.join(&file.rfilename);
        if let Some(expected) = file.size {
            if file_size(&target) == Some(expected) {
                let intact = match &file.lfs {
                    Some(lfs) => {
                        on_event(DownloadEvent::Verifying {
                            repo: repo.to_string(),
                            file: file.rfilename.clone(),
                        });
                        let target_clone = target.clone();
                        let actual =
                            tokio::task::spawn_blocking(move || sha256_file(&target_clone)).await??;
                        actual.eq_ignore_ascii_case(&lfs.sha256)
                    }
                    None => true,
                };
                if intact {
                    continue;
                }
                let _ = fs::remove_file(&target);
                done = done.saturating_sub(expected);
            }
        }
        if let Some(parent) = target.parent() {
            fs::create_dir_all(parent)?;
        }
        let part = partial_path(&target);
        if let (Some(expected), Some(have)) = (file.size, file_size(&part)) {
            if have > expected {
                let _ = fs::remove_file(&part);
                done = done.saturating_sub(have);
            }
        }

        let url = format!("{endpoint}/{repo}/resolve/{}/{}", info.sha, file.rfilename);
        let mut attempt = 0usize;
        loop {
            if let (Some(exp), Some(have_before)) = (file.size, file_size(&part)) {
                if have_before == exp {
                    break;
                }
            }
            let res = fetch_file_chunked(
                &client,
                &url,
                &part,
                file.size,
                token_for_endpoint,
                |delta| {
                    if delta >= 0 {
                        done = done.saturating_add(delta as u64);
                    } else {
                        done = done.saturating_sub(delta.unsigned_abs());
                    }
                    if last_report.elapsed() >= Duration::from_millis(200) {
                        last_report = Instant::now();
                        on_event(DownloadEvent::Progress {
                            repo: repo.to_string(),
                            file: file.rfilename.clone(),
                            done: done.min(total),
                            total,
                        });
                    }
                },
            )
            .await;

            match res {
                Ok(()) => {
                    if file.size.is_none() || file_size(&part) == file.size {
                        break;
                    }
                    attempt += 1;
                    if attempt >= MAX_ATTEMPTS {
                        bail!("download truncated for {}", file.rfilename);
                    }
                }
                Err(e) => {
                    attempt += 1;
                    if attempt >= MAX_ATTEMPTS {
                        return Err(e).with_context(|| format!("failed to download {}", file.rfilename));
                    }
                }
            }
            tokio::time::sleep(Duration::from_secs((1u64 << attempt).min(16))).await;
        }

        if let Some(lfs) = &file.lfs {
            on_event(DownloadEvent::Verifying {
                repo: repo.to_string(),
                file: file.rfilename.clone(),
            });
            let part_clone = part.clone();
            let actual = tokio::task::spawn_blocking(move || sha256_file(&part_clone)).await??;
            if !actual.eq_ignore_ascii_case(&lfs.sha256) {
                let _ = fs::remove_file(&part);
                bail!(
                    "SHA-256 mismatch for {}: expected {}, got {actual}",
                    file.rfilename,
                    lfs.sha256
                );
            }
        }

        replace_file(&part, &target)?;
        on_event(DownloadEvent::Progress {
            repo: repo.to_string(),
            file: file.rfilename.clone(),
            done: done.min(total),
            total,
        });
    }

    // Publish snapshot atomically by writing refs/main last.
    let refs_dir = repo_dir.join("refs");
    fs::create_dir_all(&refs_dir)?;
    let refs_tmp = refs_dir.join(format!(".main.tmp.{}", uuid::Uuid::new_v4().simple()));
    fs::write(&refs_tmp, &info.sha)?;
    replace_file(&refs_tmp, &refs_dir.join("main"))?;

    on_event(DownloadEvent::Done {
        repo: repo.to_string(),
        snapshot: snapshot.display().to_string(),
        total,
    });
    Ok(snapshot)
}

fn candidate_endpoints(override_ep: Option<&str>) -> Vec<String> {
    let mut eps = Vec::new();
    let env_ep = std::env::var("HF_ENDPOINT").ok().filter(|v| !v.trim().is_empty());
    for raw in [override_ep, env_ep.as_deref()].into_iter().flatten() {
        let ep = raw.trim().trim_end_matches('/').to_string();
        if !ep.is_empty() && !eps.contains(&ep) {
            eps.push(ep);
        }
    }
    for &ep in ENDPOINTS {
        let s = ep.to_string();
        if !eps.contains(&s) {
            eps.push(s);
        }
    }
    eps
}

fn is_official_hf(endpoint: &str) -> bool {
    let Ok(url) = reqwest::Url::parse(endpoint) else {
        return false;
    };
    if url.scheme() != "https" {
        return false;
    }
    url.host_str()
        .map(str::to_ascii_lowercase)
        .is_some_and(|h| h == "huggingface.co" || h.ends_with(".huggingface.co"))
}

async fn fetch_manifest(
    client: &Client,
    repo: &str,
    endpoints: &[String],
    hf_token: Option<&str>,
) -> Result<(String, RepoInfo)> {
    let mut last_err = None;
    for endpoint in endpoints {
        let url = format!("{endpoint}/api/models/{repo}/revision/main?blobs=true");
        let mut req = client.get(&url).timeout(Duration::from_secs(15));
        if is_official_hf(endpoint) {
            if let Some(tok) = hf_token {
                req = req.header(AUTHORIZATION, format!("Bearer {tok}"));
            }
        }
        match req.send().await {
            Ok(resp) if resp.status().is_success() => match resp.json::<RepoInfo>().await {
                Ok(info) => return Ok((endpoint.clone(), info)),
                Err(e) => last_err = Some(anyhow!("{endpoint}: invalid manifest JSON: {e}")),
            },
            Ok(resp) => last_err = Some(anyhow!("{endpoint}: HTTP {}", resp.status().as_u16())),
            Err(e) => last_err = Some(anyhow!("{endpoint}: {e}")),
        }
    }
    Err(last_err.unwrap_or_else(|| anyhow!("failed to fetch manifest for {repo}")))
}

async fn fetch_file_chunked<F>(
    client: &Client,
    url: &str,
    part: &Path,
    expected_size: Option<u64>,
    token: Option<&str>,
    mut on_bytes: F,
) -> Result<()>
where
    F: FnMut(i64),
{
    let mut file = OpenOptions::new().create(true).truncate(false).write(true).read(true).open(part)?;
    let offset = file.seek(SeekFrom::End(0))?;

    let mut req = client.get(url);
    if offset > 0 {
        req = req.header(RANGE, format!("bytes={offset}-"));
    }
    if let Some(tok) = token {
        req = req.header(AUTHORIZATION, format!("Bearer {tok}"));
    }

    let mut resp = req.send().await?;
    let status = resp.status().as_u16();
    let mut expected_chunk_bytes: Option<u64> = None;
    match status {
        206 => {
            let header = resp
                .headers()
                .get(CONTENT_RANGE)
                .and_then(|v| v.to_str().ok())
                .ok_or_else(|| anyhow!("HTTP 206 missing Content-Range header for {url}"))?;
            let (start, end, total) = parse_content_range(header)
                .with_context(|| format!("invalid Content-Range {header:?} for {url}"))?;
            if start != offset {
                bail!("HTTP 206 Content-Range start {start} != requested offset {offset} for {url}");
            }
            if let (Some(exp), Some(tot)) = (expected_size, total) {
                if tot != exp {
                    bail!("HTTP 206 Content-Range total {tot} != manifest size {exp} for {url}");
                }
            }
            expected_chunk_bytes = Some(end - start + 1);
        }
        200 => {
            if offset > 0 {
                file.set_len(0)?;
                file.seek(SeekFrom::Start(0))?;
                on_bytes(-(offset as i64));
            }
        }
        416 if expected_size.is_some_and(|exp| offset == exp) => {
            return Ok(());
        }
        _ => bail!("HTTP {status} fetching {url}"),
    }

    let mut written: u64 = 0;
    while let Some(chunk) = resp.chunk().await? {
        file.write_all(&chunk)?;
        written = written.saturating_add(chunk.len() as u64);
        on_bytes(chunk.len() as i64);
    }
    file.flush()?;
    if let Some(exp_len) = expected_chunk_bytes {
        if written != exp_len {
            bail!("HTTP 206 short read for {url}: expected {exp_len} bytes, got {written}");
        }
    }
    Ok(())
}

/// Parse RFC 9110 `Content-Range: bytes <start>-<end>/<total|*>`.
fn parse_content_range(header: &str) -> Result<(u64, u64, Option<u64>)> {
    let rest = header
        .trim()
        .strip_prefix("bytes ")
        .ok_or_else(|| anyhow!("unsupported Content-Range unit"))?;
    let (range_part, total_part) = rest
        .split_once('/')
        .ok_or_else(|| anyhow!("missing '/' in Content-Range"))?;
    let (start_s, end_s) = range_part
        .split_once('-')
        .ok_or_else(|| anyhow!("missing '-' in Content-Range"))?;
    let start: u64 = start_s.parse().context("invalid Content-Range start")?;
    let end: u64 = end_s.parse().context("invalid Content-Range end")?;
    if end < start {
        bail!("Content-Range end {end} < start {start}");
    }
    let total = if total_part == "*" {
        None
    } else {
        let t: u64 = total_part.parse().context("invalid Content-Range total")?;
        if end >= t {
            bail!("Content-Range end {end} >= total {t}");
        }
        Some(t)
    };
    Ok((start, end, total))
}

fn validate_repo_id(repo: &str) -> Result<()> {
    let mut parts = repo.split('/');
    let (Some(org), Some(name), None) = (parts.next(), parts.next(), parts.next()) else {
        bail!("invalid Hugging Face repo id: {repo} (expected org/name)");
    };
    let valid_part = |s: &str| {
        !s.is_empty()
            && s != "."
            && s != ".."
            && s.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.'))
    };
    if !valid_part(org) || !valid_part(name) {
        bail!("invalid Hugging Face repo id: {repo}");
    }
    Ok(())
}

fn validate_manifest(info: &RepoInfo) -> Result<()> {
    if info.sha.len() != 40 || !info.sha.bytes().all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f')) {
        bail!("invalid commit sha in manifest: {}", info.sha);
    }
    for f in &info.siblings {
        validate_relative_filename(&f.rfilename)?;
    }
    Ok(())
}

/// Strictly validate a manifest `rfilename` so it can never escape `snapshot` on Unix or Windows
/// (rejecting backslashes, root/drive prefixes, colon/ADS syntax, NUL bytes, and `.`/`..` components).
fn validate_relative_filename(name: &str) -> Result<()> {
    if name.is_empty()
        || name.starts_with('/')
        || name.contains('\\')
        || name.contains(':')
        || name.contains('\0')
    {
        bail!("invalid file path in manifest: {name}");
    }
    for comp in name.split('/') {
        if comp.is_empty() || comp == "." || comp == ".." {
            bail!("invalid file path in manifest: {name}");
        }
    }
    let path = Path::new(name);
    if path.is_absolute()
        || !path.components().all(|c| matches!(c, Component::Normal(_)))
    {
        bail!("invalid file path in manifest: {name}");
    }
    Ok(())
}

fn partial_path(target: &Path) -> PathBuf {
    let mut name = target.as_os_str().to_os_string();
    name.push(".incomplete");
    PathBuf::from(name)
}

fn file_size(path: &Path) -> Option<u64> {
    fs::metadata(path).ok().filter(|m| m.is_file()).map(|m| m.len())
}

fn existing_bytes(snapshot: &Path, rfilename: &str) -> u64 {
    let target = snapshot.join(rfilename);
    file_size(&target).or_else(|| file_size(&partial_path(&target))).unwrap_or(0)
}

fn sha256_file(path: &Path) -> Result<String> {
    let mut file = File::open(path)?;
    let mut hasher = Sha256::new();
    let mut buf = vec![0u8; 4 * 1024 * 1024];
    loop {
        let n = file.read(&mut buf)?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    let digest = hasher.finalize();
    let mut hex = String::with_capacity(64);
    for b in digest {
        use std::fmt::Write;
        let _ = write!(&mut hex, "{b:02x}");
    }
    Ok(hex)
}

pub fn replace_file(src: &Path, dst: &Path) -> Result<()> {
    // Rust's `fs::rename` calls `MoveFileExW(MOVEFILE_REPLACE_EXISTING)` on Windows and `rename(2)` on Unix.
    // Never delete `dst` before renaming; only retry briefly on transient Windows sharing/AV contention.
    #[cfg(windows)]
    {
        let mut last_err = None;
        for attempt in 0..4 {
            match fs::rename(src, dst) {
                Ok(()) => return Ok(()),
                Err(e) if e.kind() == std::io::ErrorKind::PermissionDenied && attempt < 3 => {
                    last_err = Some(e);
                    std::thread::sleep(Duration::from_millis(50));
                }
                Err(e) => {
                    return Err(e).with_context(|| {
                        format!("failed to move {} -> {}", src.display(), dst.display())
                    });
                }
            }
        }
        Err(last_err.expect("retry loop recorded error"))
            .with_context(|| format!("failed to move {} -> {}", src.display(), dst.display()))
    }
    #[cfg(not(windows))]
    {
        fs::rename(src, dst)
            .with_context(|| format!("failed to move {} -> {}", src.display(), dst.display()))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn repo_id_validation() {
        assert!(validate_repo_id("Qwen/Qwen3-ASR-0.6B").is_ok());
        assert!(validate_repo_id("mlx-community/SenseVoiceSmall").is_ok());
        assert!(validate_repo_id("../escape/repo").is_err());
        assert!(validate_repo_id("singlepart").is_err());
        assert!(validate_repo_id("a/b/c").is_err());
    }

    #[test]
    fn manifest_rejects_path_traversal() {
        let ok = RepoInfo {
            sha: "0123456789abcdef0123456789abcdef01234567".into(),
            siblings: vec![RepoFile { rfilename: "config.json".into(), size: Some(10), lfs: None }],
        };
        assert!(validate_manifest(&ok).is_ok());

        let bad_path = RepoInfo {
            sha: "0123456789abcdef0123456789abcdef01234567".into(),
            siblings: vec![RepoFile { rfilename: "../evil".into(), size: Some(10), lfs: None }],
        };
        assert!(validate_manifest(&bad_path).is_err());

        let bad_sha = RepoInfo { sha: "not-a-sha".into(), siblings: vec![] };
        assert!(validate_manifest(&bad_sha).is_err());

        assert!(validate_relative_filename("C:evil.txt").is_err());
        assert!(validate_relative_filename("C:/evil.txt").is_err());
        assert!(validate_relative_filename("model.safetensors:ads").is_err());
        assert!(validate_relative_filename("subdir/model.safetensors").is_ok());
    }

    #[test]
    fn hf_token_never_sent_to_mirror() {
        assert!(is_official_hf("https://huggingface.co"));
        assert!(!is_official_hf("http://huggingface.co"));
        assert!(!is_official_hf("https://hf-mirror.com"));
        assert!(!is_official_hf("https://huggingface.co.evil.example"));
    }

    #[test]
    fn content_range_validation() {
        assert_eq!(parse_content_range("bytes 100-199/500").unwrap(), (100, 199, Some(500)));
        assert_eq!(parse_content_range("bytes 0-0/*").unwrap(), (0, 0, None));
        assert!(parse_content_range("items 0-10/20").is_err());
        assert!(parse_content_range("bytes 200-100/500").is_err());
        assert!(parse_content_range("bytes 0-500/500").is_err());
    }
}
