//! OS-native per-user background service install / uninstall / status.
//!
//! - Linux: `systemd --user` unit (`~/.config/systemd/user/sottovoce.service`)
//! - macOS: per-user LaunchAgent (`~/Library/LaunchAgents/sh.asgard.sottovoce.server.plist`), guarded against overwriting existing plists
//! - Windows: per-user Task Scheduler interactive logon task (`SottovoceServer`) with unlimited runtime and battery-safe settings
//!
//! System services always run `sottovoce serve` in the foreground (never `start`), keep secrets out of
//! command-line arguments (reading `SOTTOVOCE_TOKEN` from a private environment file where applicable),
//! and never delete downloaded models or user config on uninstall.

#[cfg(unix)]
use std::fs;
use std::path::Path;
#[cfg(unix)]
use std::path::PathBuf;
use std::process::Command;

#[cfg(unix)]
use anyhow::anyhow;
use anyhow::{bail, Context, Result};

#[cfg(unix)]
use crate::paths;

#[derive(Debug, Clone)]
pub struct ServiceSpec {
    pub host: String,
    pub port: u16,
    pub model: String,
    pub preview_model: String,
    pub language: Option<String>,
    pub quant: Option<String>,
    pub device: String,
    pub force: bool,
}

pub fn install(spec: &ServiceSpec) -> Result<()> {
    let exe = std::env::current_exe()
        .context("failed to determine current sottovoce executable path")?;
    let exe = exe.canonicalize().unwrap_or(exe);
    #[cfg(windows)]
    let exe = {
        let s = exe.to_string_lossy();
        if let Some(rest) = s.strip_prefix(r"\\?\UNC\") {
            std::path::PathBuf::from(format!(r"\\{rest}"))
        } else if let Some(rest) = s.strip_prefix(r"\\?\") {
            std::path::PathBuf::from(rest)
        } else {
            exe
        }
    };
    let args = build_serve_args(spec);

    #[cfg(all(unix, not(target_os = "macos")))]
    {
        install_systemd(&exe, &args, spec)
    }
    #[cfg(target_os = "macos")]
    {
        install_launchd(&exe, &args, spec)
    }
    #[cfg(windows)]
    {
        install_windows_task(&exe, &args, spec)
    }
}

pub fn uninstall() -> Result<()> {
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        uninstall_systemd()
    }
    #[cfg(target_os = "macos")]
    {
        uninstall_launchd()
    }
    #[cfg(windows)]
    {
        uninstall_windows_task()
    }
}

pub fn status() -> Result<()> {
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        status_systemd()
    }
    #[cfg(target_os = "macos")]
    {
        status_launchd()
    }
    #[cfg(windows)]
    {
        status_windows_task()
    }
}

fn build_serve_args(spec: &ServiceSpec) -> Vec<String> {
    let mut args = vec![
        "serve".to_string(),
        "--host".to_string(),
        spec.host.clone(),
        "--port".to_string(),
        spec.port.to_string(),
        "--model".to_string(),
        spec.model.clone(),
        format!("--preview-model={}", spec.preview_model),
        "--device".to_string(),
        spec.device.clone(),
    ];
    if let Some(lang) = spec.language.as_deref() {
        args.push(format!("--language={lang}"));
    }
    if let Some(q) = spec.quant.as_deref() {
        args.push(format!("--quant={q}"));
    }
    args
}

#[cfg(all(unix, not(target_os = "macos")))]
fn systemd_unit_path() -> Result<PathBuf> {
    let home = paths::home_dir().ok_or_else(|| anyhow!("HOME is not set"))?;
    Ok(home.join(".config/systemd/user/sottovoce.service"))
}

#[cfg(all(unix, not(target_os = "macos")))]
fn escape_systemd_arg(arg: &str) -> Result<String> {
    if arg.contains(['\n', '\r', '\0']) {
        bail!("systemd ExecStart argument contains unsupported control character: {arg:?}");
    }
    // systemd ExecStart quoting: wrap in double quotes and escape backslash, double-quote, '%', and '$'.
    let mut out = String::with_capacity(arg.len() + 2);
    out.push('"');
    for ch in arg.chars() {
        match ch {
            '\\' => out.push_str("\\\\"),
            '"' => out.push_str("\\\""),
            '%' => out.push_str("%%"),
            '$' => out.push_str("$$"),
            _ => out.push(ch),
        }
    }
    out.push('"');
    Ok(out)
}

#[cfg(all(unix, not(target_os = "macos")))]
fn format_systemd_env_file(path: &Path) -> Result<String> {
    let raw = path.display().to_string();
    if !path.is_absolute() {
        bail!("systemd EnvironmentFile path must be absolute: {raw}");
    }
    if raw.contains(['\n', '\r', '\0']) {
        bail!("systemd EnvironmentFile path contains unsupported control character: {raw:?}");
    }
    // EnvironmentFile= does NOT unquote double quotes; emit raw absolute path with '%' escaped as '%%'.
    Ok(raw.replace('%', "%%"))
}

#[cfg(all(unix, not(target_os = "macos")))]
fn install_systemd(exe: &Path, args: &[String], spec: &ServiceSpec) -> Result<()> {
    let unit_path = systemd_unit_path()?;
    if unit_path.exists() && !spec.force {
        bail!(
            "systemd unit already exists at {}; pass --force to overwrite",
            unit_path.display()
        );
    }
    if let Some(parent) = unit_path.parent() {
        fs::create_dir_all(parent)?;
    }

    let env_file = paths::config_dir().join("server.env");
    if !env_file.exists() {
        fs::create_dir_all(paths::config_dir())?;
        fs::write(
            &env_file,
            "# Optional environment overrides for sottovoce.service (mode 0600)\n# SOTTOVOCE_TOKEN=replace-with-random-token\n",
        )?;
        let _ = paths::restrict_private_file(&env_file);
    }

    let mut exec_parts = Vec::with_capacity(args.len() + 1);
    exec_parts.push(escape_systemd_arg(&exe.display().to_string())?);
    for a in args {
        exec_parts.push(escape_systemd_arg(a)?);
    }
    let exec_start = exec_parts.join(" ");
    let env_file_spec = format_systemd_env_file(&env_file)?;

    let unit = format!(
        "[Unit]\n\
         Description=Sottovoce local speech recognition server\n\
         After=network-online.target\n\
         \n\
         [Service]\n\
         Type=simple\n\
         Environment=SOTTOVOCE_MANAGED_BY=service\n\
         EnvironmentFile=-{env_file_spec}\n\
         ExecStart={exec_start}\n\
         Restart=on-failure\n\
         RestartSec=5\n\
         \n\
         [Install]\n\
         WantedBy=default.target\n"
    );
    fs::write(&unit_path, unit)?;
    println!("Wrote systemd user unit: {}", unit_path.display());

    match Command::new("systemctl").args(["--user", "daemon-reload"]).status() {
        Ok(st) if st.success() => {
            let enable = Command::new("systemctl")
                .args(["--user", "enable", "sottovoce.service"])
                .status()
                .context("failed to run systemctl --user enable")?;
            if !enable.success() {
                bail!("systemctl --user enable sottovoce.service exited with {enable}");
            }
            // Use `restart` (not just `enable --now`) so `--force` updates apply immediately to a running unit.
            let restart = Command::new("systemctl")
                .args(["--user", "restart", "sottovoce.service"])
                .status()
                .context("failed to run systemctl --user restart")?;
            if !restart.success() {
                bail!("systemctl --user restart sottovoce.service exited with {restart}");
            }
            println!("Enabled and started/restarted sottovoce.service");
        }
        Ok(st) => {
            bail!(
                "unit written to {}, but `systemctl --user daemon-reload` failed ({st})",
                unit_path.display()
            );
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
            println!("systemctl not found; unit file was written only (enable manually when systemd --user is available).");
        }
        Err(e) => {
            return Err(e).context("failed to invoke systemctl --user daemon-reload");
        }
    }

    // Report linger status without attempting privilege escalation.
    if let Ok(user) = std::env::var("USER") {
        if let Ok(out) = Command::new("loginctl")
            .args(["show-user", &user, "-p", "Linger", "--value"])
            .output()
        {
            if out.status.success() {
                let val = String::from_utf8_lossy(&out.stdout).trim().to_string();
                if val != "yes" {
                    println!(
                        "Note: loginctl Linger={val}. To keep the service running after logout or at boot, run: sudo loginctl enable-linger {user}"
                    );
                }
            }
        }
    }
    Ok(())
}

#[cfg(all(unix, not(target_os = "macos")))]
fn uninstall_systemd() -> Result<()> {
    let unit_path = systemd_unit_path()?;
    if !unit_path.exists() {
        println!("No systemd user unit found at {}", unit_path.display());
        return Ok(());
    }
    match Command::new("systemctl")
        .args(["--user", "disable", "--now", "sottovoce.service"])
        .output()
    {
        Ok(out) if out.status.success() => {}
        Ok(out) => {
            let stderr = String::from_utf8_lossy(&out.stderr);
            if !stderr.contains("not loaded") && !stderr.contains("does not exist") {
                bail!("systemctl --user disable --now failed: {}", stderr.trim());
            }
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(e) => return Err(e).context("failed to run systemctl --user disable --now"),
    }
    fs::remove_file(&unit_path)?;
    println!("Removed {}", unit_path.display());
    if let Ok(st) = Command::new("systemctl").args(["--user", "daemon-reload"]).status() {
        if !st.success() {
            log::warn!("systemctl --user daemon-reload exited with {st}");
        }
    }
    Ok(())
}

#[cfg(all(unix, not(target_os = "macos")))]
fn status_systemd() -> Result<()> {
    let unit_path = systemd_unit_path()?;
    println!("Unit file: {} ({})", unit_path.display(), if unit_path.exists() { "installed" } else { "not installed" });
    let out = Command::new("systemctl")
        .args(["--user", "status", "--no-pager", "sottovoce.service"])
        .output();
    match out {
        Ok(o) => {
            print!("{}", String::from_utf8_lossy(&o.stdout));
            if !o.stderr.is_empty() {
                eprint!("{}", String::from_utf8_lossy(&o.stderr));
            }
        }
        Err(e) => println!("systemctl unavailable: {e}"),
    }
    Ok(())
}

#[cfg(target_os = "macos")]
const LAUNCHD_LABEL: &str = "sh.asgard.sottovoce.server";

#[cfg(target_os = "macos")]
fn launchd_plist_path() -> Result<PathBuf> {
    let home = paths::home_dir().ok_or_else(|| anyhow!("HOME is not set"))?;
    Ok(home.join(format!("Library/LaunchAgents/{LAUNCHD_LABEL}.plist")))
}

#[cfg(target_os = "macos")]
fn xml_escape(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&apos;")
}

#[cfg(target_os = "macos")]
fn install_launchd(exe: &Path, args: &[String], spec: &ServiceSpec) -> Result<()> {
    let plist_path = launchd_plist_path()?;
    if plist_path.exists() && !spec.force {
        bail!(
            "LaunchAgent already exists at {}; refusing to overwrite an existing agent without --force",
            plist_path.display()
        );
    }
    if let Some(parent) = plist_path.parent() {
        fs::create_dir_all(parent)?;
    }
    let log_file = paths::log_dir().join("server.log");
    if let Some(parent) = log_file.parent() {
        fs::create_dir_all(parent)?;
    }

    let mut prog_args = String::new();
    prog_args.push_str(&format!("    <string>{}</string>\n", xml_escape(&exe.display().to_string())));
    for a in args {
        prog_args.push_str(&format!("    <string>{}</string>\n", xml_escape(a)));
    }
    let log_str = xml_escape(&log_file.display().to_string());

    let plist = format!(
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n\
         <!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n\
         <plist version=\"1.0\">\n\
         <dict>\n\
           <key>Label</key>\n\
           <string>{LAUNCHD_LABEL}</string>\n\
           <key>ProgramArguments</key>\n\
           <array>\n\
         {prog_args}\
           </array>\n\
           <key>EnvironmentVariables</key>\n\
           <dict>\n\
             <key>PATH</key>\n\
             <string>/opt/homebrew/bin:/usr/bin:/bin</string>\n\
             <key>SOTTOVOCE_MANAGED_BY</key>\n\
             <string>service</string>\n\
           </dict>\n\
           <key>RunAtLoad</key>\n\
           <true/>\n\
           <key>KeepAlive</key>\n\
           <true/>\n\
           <key>ThrottleInterval</key>\n\
           <integer>30</integer>\n\
           <key>ProcessType</key>\n\
           <string>Interactive</string>\n\
           <key>StandardOutPath</key>\n\
           <string>{log_str}</string>\n\
           <key>StandardErrorPath</key>\n\
           <string>{log_str}</string>\n\
         </dict>\n\
         </plist>\n"
    );
    fs::write(&plist_path, plist)?;
    let _ = paths::restrict_private_file(&plist_path);
    println!("Wrote LaunchAgent plist: {}", plist_path.display());

    // SAFETY: getuid() has no preconditions.
    let uid = unsafe { libc::getuid() };
    let domain = format!("gui/{uid}");
    let _ = Command::new("launchctl")
        .args(["bootout", &domain, &plist_path.display().to_string()])
        .status();
    let status = Command::new("launchctl")
        .args(["bootstrap", &domain, &plist_path.display().to_string()])
        .status()
        .context("failed to invoke launchctl bootstrap")?;
    if !status.success() {
        bail!("launchctl bootstrap exited with {status}");
    }
    println!("Loaded {LAUNCHD_LABEL} in {domain}");
    Ok(())
}

#[cfg(target_os = "macos")]
fn uninstall_launchd() -> Result<()> {
    let plist_path = launchd_plist_path()?;
    if !plist_path.exists() {
        println!("No LaunchAgent found at {}", plist_path.display());
        return Ok(());
    }
    // SAFETY: getuid() has no preconditions.
    let uid = unsafe { libc::getuid() };
    let domain = format!("gui/{uid}");
    let out = Command::new("launchctl")
        .args(["bootout", &domain, &plist_path.display().to_string()])
        .output()
        .context("failed to run launchctl bootout")?;
    if !out.status.success() {
        let stderr = String::from_utf8_lossy(&out.stderr);
        // Exit code 3 / "No such process" / "Could not find service" means already unloaded.
        if !stderr.contains("Could not find service") && !stderr.contains("No such process") {
            log::warn!("launchctl bootout returned {}: {}", out.status, stderr.trim());
        }
    }
    fs::remove_file(&plist_path)?;
    println!("Removed {}", plist_path.display());
    Ok(())
}

#[cfg(target_os = "macos")]
fn status_launchd() -> Result<()> {
    let plist_path = launchd_plist_path()?;
    println!(
        "Plist: {} ({})",
        plist_path.display(),
        if plist_path.exists() { "installed" } else { "not installed" }
    );
    // SAFETY: getuid() has no preconditions.
    let uid = unsafe { libc::getuid() };
    let target = format!("gui/{uid}/{LAUNCHD_LABEL}");
    let out = Command::new("launchctl").args(["print", &target]).output();
    match out {
        Ok(o) if o.status.success() => {
            let text = String::from_utf8_lossy(&o.stdout);
            for line in text.lines().take(20) {
                println!("{line}");
            }
        }
        Ok(_) => println!("LaunchAgent {target} is not loaded."),
        Err(e) => println!("launchctl unavailable: {e}"),
    }
    Ok(())
}

#[cfg(windows)]
fn current_windows_user_sid() -> Result<String> {
    // `whoami /user /fo csv /nh` prints `"DOMAIN\user","S-1-5-21-..."` without requiring elevation.
    let out = Command::new("whoami")
        .args(["/user", "/fo", "csv", "/nh"])
        .output()
        .context("failed to resolve current Windows user SID via `whoami /user`")?;
    if !out.status.success() {
        bail!(
            "whoami /user failed: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        );
    }
    let line = String::from_utf8_lossy(&out.stdout).trim().to_string();
    let sid = line
        .rsplit(',')
        .next()
        .map(|s| s.trim().trim_matches('"').to_string())
        .filter(|s| s.starts_with("S-1-"))
        .ok_or_else(|| anyhow::anyhow!("unexpected `whoami /user` output: {line:?}"))?;
    Ok(sid)
}

#[cfg(windows)]
fn windows_task_name() -> Result<String> {
    let sid = current_windows_user_sid()?;
    Ok(format!("SottovoceServer-{sid}"))
}

#[cfg(windows)]
fn xml_escape(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&apos;")
}

#[cfg(windows)]
fn quote_windows_arg(arg: &str) -> String {
    if !arg.is_empty() && !arg.contains([' ', '\t', '"']) {
        return arg.to_string();
    }
    let mut out = String::from("\"");
    let mut backslashes = 0usize;
    for ch in arg.chars() {
        match ch {
            '\\' => backslashes += 1,
            '"' => {
                out.push_str(&"\\".repeat(backslashes * 2 + 1));
                out.push('"');
                backslashes = 0;
            }
            _ => {
                out.push_str(&"\\".repeat(backslashes));
                backslashes = 0;
                out.push(ch);
            }
        }
    }
    out.push_str(&"\\".repeat(backslashes * 2));
    out.push('"');
    out
}

#[cfg(windows)]
fn install_windows_task(exe: &Path, args: &[String], spec: &ServiceSpec) -> Result<()> {
    let sid = current_windows_user_sid()?;
    let task_name = format!("SottovoceServer-{sid}");
    let arg_str = args.iter().map(|a| quote_windows_arg(a)).collect::<Vec<_>>().join(" ");
    let sid_xml = xml_escape(&sid);
    // MS-TSCH requires LogonTrigger/UserId to match the current user SID for standard (non-admin) registration.
    let xml = format!(
        "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n\
         <Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n\
           <RegistrationInfo>\r\n\
             <Description>Sottovoce local speech recognition server</Description>\r\n\
           </RegistrationInfo>\r\n\
           <Triggers>\r\n\
             <LogonTrigger>\r\n\
               <Enabled>true</Enabled>\r\n\
               <UserId>{sid_xml}</UserId>\r\n\
             </LogonTrigger>\r\n\
           </Triggers>\r\n\
           <Principals>\r\n\
             <Principal id=\"Author\">\r\n\
               <UserId>{sid_xml}</UserId>\r\n\
               <LogonType>InteractiveToken</LogonType>\r\n\
               <RunLevel>LeastPrivilege</RunLevel>\r\n\
             </Principal>\r\n\
           </Principals>\r\n\
           <Settings>\r\n\
             <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n\
             <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n\
             <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n\
             <AllowHardTerminate>true</AllowHardTerminate>\r\n\
             <StartWhenAvailable>true</StartWhenAvailable>\r\n\
             <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n\
             <AllowStartOnDemand>true</AllowStartOnDemand>\r\n\
             <Enabled>true</Enabled>\r\n\
             <Hidden>true</Hidden>\r\n\
             <RestartOnFailure>\r\n\
               <Interval>PT1M</Interval>\r\n\
               <Count>3</Count>\r\n\
             </RestartOnFailure>\r\n\
           </Settings>\r\n\
           <Actions Context=\"Author\">\r\n\
             <Exec>\r\n\
               <Command>{}</Command>\r\n\
               <Arguments>{}</Arguments>\r\n\
             </Exec>\r\n\
           </Actions>\r\n\
         </Task>\r\n",
        xml_escape(&exe.display().to_string()),
        xml_escape(&arg_str),
    );

    let mut tmp = tempfile::Builder::new().suffix(".xml").tempfile()?;
    // Task Scheduler XML expects UTF-16LE with BOM when declared UTF-16.
    use std::io::Write;
    let mut utf16 = Vec::with_capacity(2 + xml.len() * 2);
    utf16.extend_from_slice(&[0xFF, 0xFE]);
    for unit in xml.encode_utf16() {
        utf16.extend_from_slice(&unit.to_le_bytes());
    }
    tmp.write_all(&utf16)?;
    tmp.flush()?;

    let mut cmd = Command::new("schtasks");
    cmd.args(["/Create", "/TN", &task_name, "/XML"]).arg(tmp.path());
    if spec.force {
        cmd.arg("/F");
    }
    let out = cmd.output().context("failed to run schtasks /Create")?;
    if !out.status.success() {
        bail!(
            "schtasks /Create failed (pass --force to replace an existing task): {}",
            String::from_utf8_lossy(&out.stderr).trim()
        );
    }
    println!("Installed Windows Scheduled Task: {task_name} (interactive logon, unlimited runtime)");
    println!("Run `schtasks /Run /TN {task_name}` to start it immediately.");
    Ok(())
}

#[cfg(windows)]
fn uninstall_windows_task() -> Result<()> {
    let task_name = windows_task_name()?;
    // Check whether the task exists first so uninstalling an absent task stays idempotent while real errors fail.
    let query = Command::new("schtasks")
        .args(["/Query", "/TN", &task_name])
        .output()
        .context("failed to run schtasks /Query")?;
    if !query.status.success() {
        println!("Scheduled Task {task_name} is not installed.");
        return Ok(());
    }
    // Disable trigger and stop any running task instance BEFORE deleting the task definition.
    let _ = Command::new("schtasks")
        .args(["/Change", "/TN", &task_name, "/DISABLE"])
        .output();
    let end = Command::new("schtasks")
        .args(["/End", "/TN", &task_name])
        .output()
        .context("failed to run schtasks /End")?;
    if !end.status.success() {
        let stderr = String::from_utf8_lossy(&end.stderr);
        if !stderr.to_ascii_lowercase().contains("not currently running") {
            log::warn!("schtasks /End returned: {}", stderr.trim());
        }
    }
    let out = Command::new("schtasks")
        .args(["/Delete", "/TN", &task_name, "/F"])
        .output()
        .context("failed to run schtasks /Delete")?;
    if !out.status.success() {
        bail!(
            "failed to delete Scheduled Task {task_name}: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        );
    }
    println!("Stopped and removed Windows Scheduled Task: {task_name}");
    Ok(())
}

#[cfg(windows)]
fn status_windows_task() -> Result<()> {
    let task_name = windows_task_name()?;
    let out = Command::new("schtasks")
        .args(["/Query", "/TN", &task_name, "/FO", "LIST", "/V"])
        .output()
        .context("failed to run schtasks /Query")?;
    if out.status.success() {
        print!("{}", String::from_utf8_lossy(&out.stdout));
    } else {
        println!("Scheduled Task {task_name} is not installed.");
    }
    Ok(())
}
