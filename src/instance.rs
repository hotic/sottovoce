//! Server instance locking, ownership metadata, and unified cross-platform shutdown coordination.
//!
//! Each running server acquires a per-port OS-level advisory/exclusive lock before loading models
//! and writes metadata (PID, unique `instance_id`, executable path, ownership) so `start`, `stop`,
//! `restart`, and `status` never misidentify a PID-reused or externally managed process.

use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

#[cfg(unix)]
use anyhow::anyhow;
use anyhow::{bail, Context, Result};
use serde::{Deserialize, Serialize};
use tokio::sync::watch;

use crate::model_store::replace_file;
use crate::paths;

/// Exclusive OS-level file lock held for the lifetime of the guard.
pub struct FileLock {
    _file: File,
}

impl FileLock {
    pub fn try_acquire(path: &Path) -> Result<Self> {
        if let Some(parent) = path.parent() {
            fs::create_dir_all(parent)?;
        }
        let file = OpenOptions::new().create(true).truncate(false).read(true).write(true).open(path)?;
        lock_file_nonblocking(&file)
            .with_context(|| format!("lock {} is already held by another process", path.display()))?;
        Ok(Self { _file: file })
    }

    /// Probe whether another process currently holds the exclusive lock at `path`.
    /// Distinguishes NotFound (unlocked) and contention (locked) from unexpected OS/permission errors.
    pub fn is_locked(path: &Path) -> Result<bool> {
        let file = match OpenOptions::new().read(true).write(true).open(path) {
            Ok(f) => f,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(false),
            Err(e) => {
                return Err(e).with_context(|| format!("failed to probe lock {}", path.display()));
            }
        };
        match lock_file_nonblocking(&file) {
            Ok(()) => Ok(false),
            Err(e) if is_lock_contention(&e) => Ok(true),
            Err(e) => Err(e).with_context(|| format!("failed to probe lock {}", path.display())),
        }
    }
}

fn is_lock_contention(err: &std::io::Error) -> bool {
    if err.kind() == std::io::ErrorKind::WouldBlock {
        return true;
    }
    #[cfg(unix)]
    {
        let raw = err.raw_os_error();
        raw == Some(libc::EWOULDBLOCK) || raw == Some(libc::EAGAIN)
    }
    #[cfg(windows)]
    {
        // ERROR_LOCK_VIOLATION (33)
        err.raw_os_error() == Some(33)
    }
}

#[cfg(unix)]
fn lock_file_nonblocking(file: &File) -> std::io::Result<()> {
    use std::os::unix::io::AsRawFd;
    // SAFETY: `file` is a valid open file descriptor for the duration of this call.
    let rc = unsafe { libc::flock(file.as_raw_fd(), libc::LOCK_EX | libc::LOCK_NB) };
    if rc == 0 {
        Ok(())
    } else {
        Err(std::io::Error::last_os_error())
    }
}

#[cfg(windows)]
fn lock_file_nonblocking(file: &File) -> std::io::Result<()> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        LockFileEx, LOCKFILE_EXCLUSIVE_LOCK, LOCKFILE_FAIL_IMMEDIATELY,
    };
    use windows_sys::Win32::System::IO::OVERLAPPED;

    // SAFETY: `file` is a valid open Win32 file handle; `overlapped` is zero-initialized as required by LockFileEx.
    let mut overlapped: OVERLAPPED = unsafe { std::mem::zeroed() };
    let ok = unsafe {
        LockFileEx(
            file.as_raw_handle(),
            LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY,
            0,
            1,
            0,
            &mut overlapped,
        )
    };
    if ok != 0 {
        Ok(())
    } else {
        Err(std::io::Error::last_os_error())
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct InstanceMeta {
    pub pid: u32,
    pub instance_id: String,
    pub host: String,
    pub port: u16,
    pub exe_path: String,
    pub started_at: String,
    /// `"foreground"`, `"cli-start"`, `"desktop"`, or `"service"`.
    pub managed_by: String,
    /// CLI arguments saved by `start` so `restart` can reproduce the same flags without duplicating secrets.
    #[serde(default)]
    pub launch_args: Vec<String>,
    #[serde(default)]
    pub log_path: Option<String>,
    /// True when the instance was started with `SOTTOVOCE_TOKEN` configured (never stores the secret itself).
    #[serde(default)]
    pub auth_required: bool,
}

pub fn lock_path(port: u16) -> PathBuf {
    paths::state_dir().join(format!("server-{port}.lock"))
}

pub fn meta_path(port: u16) -> PathBuf {
    paths::state_dir().join(format!("server-{port}.json"))
}

pub fn default_log_path(port: u16) -> PathBuf {
    paths::log_dir().join(format!("server-{port}.log"))
}

pub fn read_meta(port: u16) -> Option<InstanceMeta> {
    let raw = fs::read_to_string(meta_path(port)).ok()?;
    serde_json::from_str(&raw).ok()
}

pub fn write_meta(meta: &InstanceMeta) -> Result<()> {
    let path = meta_path(meta.port);
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    let tmp = path.with_extension(format!("json.tmp.{}", uuid::Uuid::new_v4().simple()));
    let json = serde_json::to_string_pretty(meta)?;
    let mut opts = OpenOptions::new();
    opts.create_new(true).write(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        opts.mode(0o600);
    }
    let mut f = opts
        .open(&tmp)
        .with_context(|| format!("failed to create metadata temp file {}", tmp.display()))?;
    f.write_all(json.as_bytes())?;
    f.flush()?;
    drop(f);
    replace_file(&tmp, &path)
}

/// Active server instance guard: holds the OS port lock and removes our metadata file on clean drop.
pub struct InstanceGuard {
    _lock: FileLock,
    port: u16,
    instance_id: String,
}

impl InstanceGuard {
    pub fn acquire(meta: &InstanceMeta) -> Result<Self> {
        let lp = lock_path(meta.port);
        let lock = FileLock::try_acquire(&lp).with_context(|| {
            format!(
                "another Sottovoce instance already holds port {} lock ({})",
                meta.port,
                lp.display()
            )
        })?;
        write_meta(meta)?;
        Ok(Self {
            _lock: lock,
            port: meta.port,
            instance_id: meta.instance_id.clone(),
        })
    }
}

impl Drop for InstanceGuard {
    fn drop(&mut self) {
        if let Some(current) = read_meta(self.port) {
            if current.instance_id == self.instance_id {
                let _ = fs::remove_file(meta_path(self.port));
            }
        }
    }
}

/// Check whether `pid` currently refers to a live OS process.
pub fn is_process_alive(pid: u32) -> bool {
    if pid == 0 {
        return false;
    }
    #[cfg(unix)]
    {
        // SAFETY: `kill(pid, 0)` performs existence/permission checking without sending a signal.
        let rc = unsafe { libc::kill(pid as libc::pid_t, 0) };
        if rc == 0 {
            return true;
        }
        std::io::Error::last_os_error().raw_os_error() == Some(libc::EPERM)
    }
    #[cfg(windows)]
    {
        use windows_sys::Win32::Foundation::{CloseHandle, WAIT_TIMEOUT};
        use windows_sys::Win32::System::Threading::{
            OpenProcess, WaitForSingleObject, PROCESS_SYNCHRONIZE,
        };
        // SAFETY: `OpenProcess` with `PROCESS_SYNCHRONIZE` returns a handle we check and close immediately.
        unsafe {
            let h = OpenProcess(PROCESS_SYNCHRONIZE, 0, pid);
            if h.is_null() {
                return false;
            }
            let alive = WaitForSingleObject(h, 0) == WAIT_TIMEOUT;
            CloseHandle(h);
            alive
        }
    }
}

/// Verify best-effort that `pid` still corresponds to our recorded executable on Unix before sending SIGTERM
/// during model loading (when `/health` is not yet reachable), guarding against PID reuse.
#[cfg(unix)]
pub fn verify_process_matches_meta(meta: &InstanceMeta) -> bool {
    if !is_process_alive(meta.pid) {
        return false;
    }
    #[cfg(target_os = "linux")]
    {
        if let Ok(live_exe) = fs::read_link(format!("/proc/{}/exe", meta.pid)) {
            if !meta.exe_path.is_empty() {
                let recorded = Path::new(&meta.exe_path);
                let live_norm = live_exe.canonicalize().unwrap_or(live_exe);
                let rec_norm = recorded.canonicalize().unwrap_or_else(|_| recorded.to_path_buf());
                return live_norm == rec_norm;
            }
        }
    }
    #[cfg(target_os = "macos")]
    {
        if let Ok(out) = std::process::Command::new("ps")
            .args(["-p", &meta.pid.to_string(), "-o", "comm="])
            .output()
        {
            if out.status.success() {
                let comm = String::from_utf8_lossy(&out.stdout).trim().to_string();
                if !comm.is_empty() && !meta.exe_path.is_empty() {
                    let live_name = Path::new(&comm).file_name();
                    let rec_name = Path::new(&meta.exe_path).file_name();
                    return live_name == rec_name || comm == meta.exe_path;
                }
            }
        }
    }
    true
}

/// Remove a stale metadata file ONLY while holding the port's exclusive lock and verifying the
/// metadata still matches `expected_instance_id`, preventing a race with a newly started server.
pub fn cleanup_stale_meta(port: u16, expected_instance_id: &str) -> Result<bool> {
    let lp = lock_path(port);
    let Ok(_lock) = FileLock::try_acquire(&lp) else {
        return Ok(false);
    };
    if let Some(current) = read_meta(port) {
        if current.instance_id == expected_instance_id {
            let _ = fs::remove_file(meta_path(port));
            return Ok(true);
        }
    }
    Ok(false)
}

/// Signal a running Sottovoce instance to shut down gracefully.
/// On Unix sends SIGTERM; on Windows pulses the instance's named stop event `Local\SottovoceStop_<instance_id>`.
pub fn request_graceful_stop(meta: &InstanceMeta) -> Result<()> {
    #[cfg(unix)]
    {
        if !verify_process_matches_meta(meta) {
            bail!(
                "pid {} no longer matches recorded executable {}; refusing to send SIGTERM",
                meta.pid,
                meta.exe_path
            );
        }
        // SAFETY: sends SIGTERM to a PID verified against both the port lock and recorded executable.
        let rc = unsafe { libc::kill(meta.pid as libc::pid_t, libc::SIGTERM) };
        if rc != 0 {
            let err = std::io::Error::last_os_error();
            if err.raw_os_error() != Some(libc::ESRCH) {
                return Err(anyhow!("failed to send SIGTERM to pid {}: {err}", meta.pid));
            }
        }
        Ok(())
    }
    #[cfg(windows)]
    {
        use windows_sys::Win32::Foundation::CloseHandle;
        use windows_sys::Win32::System::Threading::{OpenEventW, SetEvent, EVENT_MODIFY_STATE};

        let name = wide_null(&stop_event_name(&meta.instance_id));
        // `Local\` namespace works for all standard (non-admin) Windows users across CLI, desktop app,
        // and our interactive logon task (`LogonType=InteractiveToken`); `Global\` requires SeCreateGlobalPrivilege.
        // SAFETY: `name` is null-terminated UTF-16; returned handle is validated and closed.
        unsafe {
            let h = OpenEventW(EVENT_MODIFY_STATE, 0, name.as_ptr());
            if h.is_null() {
                if !is_process_alive(meta.pid) {
                    return Ok(());
                }
                bail!(
                    "cannot signal stop event for instance {} (pid {}); the server may be running in a different Windows session",
                    meta.instance_id,
                    meta.pid
                );
            }
            let ok = SetEvent(h);
            CloseHandle(h);
            if ok == 0 {
                bail!("SetEvent failed for pid {}: {}", meta.pid, std::io::Error::last_os_error());
            }
        }
        Ok(())
    }
}

/// Wait until the port lock is released (or `timeout` expires).
pub fn wait_for_lock_release(port: u16, timeout: Duration) -> Result<bool> {
    let lp = lock_path(port);
    let deadline = Instant::now() + timeout;
    while Instant::now() < deadline {
        if !FileLock::is_locked(&lp)? {
            return Ok(true);
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    Ok(!FileLock::is_locked(&lp)?)
}

#[cfg(windows)]
fn stop_event_name(instance_id: &str) -> String {
    format!("Local\\SottovoceStop_{instance_id}")
}

#[cfg(windows)]
fn wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/// Unified shutdown signal shared across model loading, HTTP graceful drain, OS signals,
/// Windows named stop events, and `--exit-with-parent`.
#[derive(Clone)]
pub struct ShutdownSignal {
    tx: Arc<watch::Sender<bool>>,
    rx: watch::Receiver<bool>,
    triggered: Arc<AtomicBool>,
}

impl ShutdownSignal {
    pub fn new() -> Self {
        let (tx, rx) = watch::channel(false);
        Self {
            tx: Arc::new(tx),
            rx,
            triggered: Arc::new(AtomicBool::new(false)),
        }
    }

    pub fn is_triggered(&self) -> bool {
        self.triggered.load(Ordering::Acquire)
    }

    pub fn trigger(&self, reason: &str) {
        if !self.triggered.swap(true, Ordering::AcqRel) {
            log::info!("shutdown requested ({reason})");
            let _ = self.tx.send(true);
        }
    }

    /// Install Windows named stop event listener (synchronously creating the event before returning)
    /// and optional parent watcher.
    pub fn install_watchers(
        &self,
        instance_id: &str,
        exit_with_parent: bool,
        parent_pid: Option<u32>,
    ) -> Result<()> {
        #[cfg(windows)]
        self.watch_windows_stop_event(instance_id)?;
        #[cfg(not(windows))]
        let _ = instance_id;

        if exit_with_parent {
            self.watch_parent(parent_pid)?;
        }
        Ok(())
    }

    /// Wait until shutdown is triggered by OS signals, named stop event, or parent exit.
    pub async fn wait(&self) {
        if self.is_triggered() {
            return;
        }
        let mut rx = self.rx.clone();
        let wait_watch = async move {
            while !*rx.borrow() {
                if rx.changed().await.is_err() {
                    break;
                }
            }
        };

        #[cfg(unix)]
        {
            use tokio::signal::unix::{signal, SignalKind};
            let mut term = signal(SignalKind::terminate()).expect("failed to register SIGTERM handler");
            tokio::select! {
                _ = tokio::signal::ctrl_c() => self.trigger("SIGINT"),
                _ = term.recv() => self.trigger("SIGTERM"),
                _ = wait_watch => {}
            }
        }
        #[cfg(windows)]
        {
            let ctrl_break = tokio::signal::windows::ctrl_break().ok();
            let ctrl_close = tokio::signal::windows::ctrl_close().ok();
            let wait_break = async {
                if let Some(mut s) = ctrl_break {
                    s.recv().await;
                } else {
                    std::future::pending::<()>().await;
                }
            };
            let wait_close = async {
                if let Some(mut s) = ctrl_close {
                    s.recv().await;
                } else {
                    std::future::pending::<()>().await;
                }
            };
            tokio::select! {
                _ = tokio::signal::ctrl_c() => self.trigger("CTRL_C"),
                _ = wait_break => self.trigger("CTRL_BREAK"),
                _ = wait_close => self.trigger("CTRL_CLOSE"),
                _ = wait_watch => {}
            }
        }
    }

    #[cfg(windows)]
    fn watch_windows_stop_event(&self, instance_id: &str) -> Result<()> {
        use windows_sys::Win32::Foundation::CloseHandle;
        use windows_sys::Win32::System::Threading::{CreateEventW, WaitForSingleObject, INFINITE};

        let name = wide_null(&stop_event_name(instance_id));
        // Create the named event synchronously BEFORE returning so callers/stop commands never race it.
        // SAFETY: `name` is null-terminated UTF-16; handle ownership transfers to the waiter thread below.
        let handle = unsafe { CreateEventW(std::ptr::null(), 1, 0, name.as_ptr()) };
        if handle.is_null() {
            bail!(
                "failed to create Windows stop event {}: {}",
                stop_event_name(instance_id),
                std::io::Error::last_os_error()
            );
        }
        let raw_handle = handle as usize;
        let signal = self.clone();
        if let Err(e) = std::thread::Builder::new().name("stop-event".into()).spawn(move || {
            let h = raw_handle as windows_sys::Win32::Foundation::HANDLE;
            // SAFETY: `h` is a valid event handle created above and closed right after wait completes.
            unsafe {
                let _ = WaitForSingleObject(h, INFINITE);
                CloseHandle(h);
            }
            signal.trigger("stop event");
        }) {
            // SAFETY: thread failed to spawn; release the created event handle immediately.
            unsafe { CloseHandle(handle) };
            return Err(e).context("failed to spawn Windows stop-event thread");
        }
        Ok(())
    }

    fn watch_parent(&self, explicit_ppid: Option<u32>) -> Result<()> {
        let signal = self.clone();

        #[cfg(unix)]
        {
            let direct_parent = explicit_ppid.is_none();
            let parent = explicit_ppid.unwrap_or_else(std::os::unix::process::parent_id);
            if parent <= 1 {
                signal.trigger("parent already exited");
                return Ok(());
            }
            std::thread::Builder::new()
                .name("watch-parent".into())
                .spawn(move || loop {
                    std::thread::sleep(Duration::from_secs(1));
                    let gone = if direct_parent {
                        std::os::unix::process::parent_id() != parent || !is_process_alive(parent)
                    } else {
                        !is_process_alive(parent)
                    };
                    if gone {
                        signal.trigger(&format!("parent process {parent} exited"));
                        // Hard fallback in case a synchronous inference step blocks graceful drain.
                        std::thread::sleep(Duration::from_secs(5));
                        std::process::exit(0);
                    }
                })
                .context("failed to spawn parent watcher thread")?;
        }

        #[cfg(windows)]
        {
            let parent = explicit_ppid.or_else(windows_parent_pid);
            let Some(ppid) = parent.filter(|&p| p != 0) else {
                signal.trigger("parent pid unavailable");
                return Ok(());
            };
            std::thread::Builder::new()
                .name("watch-parent".into())
                .spawn(move || {
                    use windows_sys::Win32::Foundation::CloseHandle;
                    use windows_sys::Win32::System::Threading::{
                        OpenProcess, WaitForSingleObject, INFINITE, PROCESS_SYNCHRONIZE,
                    };
                    // SAFETY: opens parent process with SYNCHRONIZE only, waits until exit, and closes handle.
                    unsafe {
                        let handle = OpenProcess(PROCESS_SYNCHRONIZE, 0, ppid);
                        if !handle.is_null() {
                            let _ = WaitForSingleObject(handle, INFINITE);
                            CloseHandle(handle);
                        }
                    }
                    signal.trigger(&format!("parent process {ppid} exited"));
                    std::thread::sleep(Duration::from_secs(5));
                    std::process::exit(0);
                })
                .context("failed to spawn parent watcher thread")?;
        }
        Ok(())
    }
}

impl Default for ShutdownSignal {
    fn default() -> Self {
        Self::new()
    }
}

#[cfg(windows)]
fn windows_parent_pid() -> Option<u32> {
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W,
        TH32CS_SNAPPROCESS,
    };

    let me = std::process::id();
    // SAFETY: standard ToolHelp32 process enumeration; snapshot handle is closed before returning.
    unsafe {
        let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if snap == INVALID_HANDLE_VALUE {
            return None;
        }
        let mut entry: PROCESSENTRY32W = std::mem::zeroed();
        entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
        let mut found = None;
        if Process32FirstW(snap, &mut entry) != 0 {
            loop {
                if entry.th32ProcessID == me {
                    found = Some(entry.th32ParentProcessID);
                    break;
                }
                if Process32NextW(snap, &mut entry) == 0 {
                    break;
                }
            }
        }
        CloseHandle(snap);
        found
    }
}
