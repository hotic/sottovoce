//! Cross-platform paths for config files, daemon state, logs, Hugging Face cache, and ffmpeg.

use std::path::{Path, PathBuf};

/// User home directory (`HOME` on Unix, `USERPROFILE` on Windows).
pub fn home_dir() -> Option<PathBuf> {
    #[cfg(windows)]
    {
        std::env::var_os("USERPROFILE")
            .or_else(|| std::env::var_os("HOME"))
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
    }
    #[cfg(not(windows))]
    {
        std::env::var_os("HOME")
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
    }
}

/// Expand a leading `~/` or `~\` against the user's home directory.
pub fn expand_home(raw: &str) -> PathBuf {
    let rest = raw.strip_prefix("~/").or_else(|| raw.strip_prefix("~\\"));
    match (rest, home_dir()) {
        (Some(sub), Some(home)) => home.join(sub),
        _ => PathBuf::from(raw),
    }
}

/// User configuration directory:
/// - Unix (macOS / Linux): `~/.config/sottovoce` (preserves v0.2.0 paths)
/// - Windows: `%APPDATA%\Sottovoce` (falls back to `~/.config/sottovoce`)
pub fn config_dir() -> PathBuf {
    #[cfg(windows)]
    {
        if let Some(appdata) = std::env::var_os("APPDATA").filter(|v| !v.is_empty()) {
            return PathBuf::from(appdata).join("Sottovoce");
        }
    }
    home_dir()
        .map(|h| h.join(".config").join("sottovoce"))
        .unwrap_or_else(|| PathBuf::from(".sottovoce"))
}

pub fn default_hotwords_path() -> PathBuf {
    config_dir().join("hotwords.txt")
}

pub fn default_polish_config_path() -> PathBuf {
    config_dir().join("polish.json")
}

/// Directory for per-instance lock files and daemon runtime metadata.
pub fn state_dir() -> PathBuf {
    #[cfg(target_os = "macos")]
    {
        if let Some(h) = home_dir() {
            return h.join("Library/Application Support/Sottovoce/state");
        }
    }
    #[cfg(windows)]
    {
        if let Some(local) = std::env::var_os("LOCALAPPDATA").filter(|v| !v.is_empty()) {
            return PathBuf::from(local).join("Sottovoce").join("state");
        }
    }
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        if let Some(xdg) = std::env::var_os("XDG_STATE_HOME").filter(|v| !v.is_empty()) {
            return PathBuf::from(xdg).join("sottovoce");
        }
        if let Some(h) = home_dir() {
            return h.join(".local/state/sottovoce");
        }
    }
    std::env::temp_dir().join("sottovoce-state")
}

/// Directory for background server logs.
pub fn log_dir() -> PathBuf {
    #[cfg(target_os = "macos")]
    {
        if let Some(h) = home_dir() {
            return h.join("Library/Logs/Sottovoce");
        }
        std::env::temp_dir().join("sottovoce-logs")
    }
    #[cfg(windows)]
    {
        if let Some(local) = std::env::var_os("LOCALAPPDATA").filter(|v| !v.is_empty()) {
            return PathBuf::from(local).join("Sottovoce").join("Logs");
        }
        std::env::temp_dir().join("sottovoce-logs")
    }
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        state_dir().join("logs")
    }
}

/// Hugging Face hub cache root, matching `huggingface_hub` precedence:
/// `HF_HUB_CACHE` > `HUGGINGFACE_HUB_CACHE` > `$HF_HOME/hub` > `$XDG_CACHE_HOME/huggingface/hub` > `~/.cache/huggingface/hub`.
pub fn hf_cache_dir() -> Option<PathBuf> {
    let env_path = |key: &str| {
        std::env::var(key)
            .ok()
            .filter(|v| !v.trim().is_empty())
            .map(|v| expand_home(v.trim()))
    };
    env_path("HF_HUB_CACHE")
        .or_else(|| env_path("HUGGINGFACE_HUB_CACHE"))
        .or_else(|| env_path("HF_HOME").map(|h| h.join("hub")))
        .or_else(|| {
            env_path("XDG_CACHE_HOME").map(|c| c.join("huggingface").join("hub"))
        })
        .or_else(|| home_dir().map(|h| h.join(".cache").join("huggingface").join("hub")))
}

/// Default ffmpeg binary path. Preserves Homebrew on Apple Silicon Macs while falling back to `PATH` everywhere else.
pub fn default_ffmpeg_path() -> PathBuf {
    #[cfg(target_os = "macos")]
    {
        let brew = Path::new("/opt/homebrew/bin/ffmpeg");
        if brew.is_file() {
            return brew.to_path_buf();
        }
    }
    #[cfg(windows)]
    {
        if let Ok(exe) = std::env::current_exe() {
            if let Some(dir) = exe.parent() {
                let bundled = dir.join("ffmpeg.exe");
                if bundled.is_file() {
                    return bundled;
                }
            }
        }
        return PathBuf::from("ffmpeg.exe");
    }
    #[cfg(not(windows))]
    {
        PathBuf::from("ffmpeg")
    }
}

/// Normalize optional user path argument: empty string disables the feature, otherwise expands `~/`.
pub fn resolve_optional_path(raw: &str) -> Option<PathBuf> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        None
    } else {
        Some(expand_home(trimmed))
    }
}

/// Restrict file permissions to owner read/write (0600) on Unix.
pub fn restrict_private_file(path: &Path) -> std::io::Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o600))?;
    }
    #[cfg(not(unix))]
    {
        let _ = path;
    }
    Ok(())
}
