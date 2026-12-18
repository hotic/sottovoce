using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Sottovoce.Core;
using static Sottovoce.App.Native;

namespace Sottovoce.App;

internal enum LocalServerStateKind
{
    Off,
    NeedsDownload,
    Downloading,
    DownloadFailed,
    Starting,
    Running,
    External,
    Failed,
}

internal sealed record LocalServerSnapshot(
    LocalServerStateKind Kind,
    bool Serving,
    long DownloadDone = 0,
    long DownloadTotal = 0,
    string? Error = null,
    string? ModelId = null,
    string? Backend = null,
    string? Device = null,
    bool HasPreview = false);

/// <summary>
/// Manages the bundled `sottovoce-server.exe` in Local mode, mirroring macOS `LocalServer.swift`:
/// - Completely inert in Remote mode (never checks local models or spawns `sottovoce-server.exe`).
/// - Adopts an externally started Sottovoce server on the configured port without claiming stop ownership.
/// - Delegates model downloads to `sottovoce-server.exe models download <repo> --json-progress` (single downloader).
/// - Uses `--exit-with-parent --parent-pid <pid>` and graceful Windows named stop events (`Local\SottovoceStop_<id>`).
/// </summary>
internal sealed class LocalServerManager : IDisposable
{
    private sealed record LaunchConfig(int Port, string Model, string Preview, bool Share, string Token, string Device);

    private readonly Preferences _prefs;
    private readonly Transcriber _transcriber;
    private readonly DispatcherQueue _queue;
    private readonly DispatcherQueueTimer _pollTimer;

    private Process? _serverProcess;
    private LaunchConfig? _runningConfig;
    private string? _runningInstanceId;
    private bool _stoppingOwnProcess;
    private readonly List<DateTimeOffset> _recentCrashes = [];

    private Process? _downloadProcess;
    private CancellationTokenSource? _downloadCts;
    private Task? _downloadTask;
    private string? _downloadError;
    private LaunchConfig? _lastWanted;
    private bool _syncing;
    private bool _syncPending;
    private int _syncEpoch;
    private bool _disposed;

    public LocalServerSnapshot Snapshot { get; private set; } = new(LocalServerStateKind.Off, false);
    public event Action<LocalServerSnapshot>? StateChanged;

    public static string LogFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Sottovoce",
            "Logs",
            "server.log");

    public static string BundledServerPath =>
        Path.Combine(AppContext.BaseDirectory, "sottovoce-server.exe");

    public LocalServerManager(Preferences prefs, Transcriber transcriber)
    {
        _prefs = prefs;
        _transcriber = transcriber;
        _queue = DispatcherQueue.GetForCurrentThread();
        _pollTimer = _queue.CreateTimer();
        _pollTimer.IsRepeating = false;
        _pollTimer.Tick += (_, _) => _ = SyncAsync();
    }

    public void Start()
    {
        if (_disposed) return;
        _ = SyncAsync();
    }

    public void NotifySettingsChanged()
    {
        if (_disposed) return;
        // Invalidate any in-flight SyncAsync across await boundaries immediately.
        _syncEpoch++;
        if (_prefs.Connection != ConnectionMode.Local)
        {
            _pollTimer.Stop();
            CancelDownload();
        }
        _ = SyncAsync();
    }

    public void ApproveDownload()
    {
        if (_disposed) return;
        _prefs.DownloadApproved = true;
        _prefs.Save();
        _downloadError = null;
        _syncEpoch++;
        _ = SyncAsync();
    }

    public void Retry()
    {
        if (_disposed) return;
        _downloadError = null;
        _recentCrashes.Clear();
        _syncEpoch++;
        _ = SyncAsync();
    }

    /// <summary>Short user-facing reason why local dictation is not ready yet; null when ready.</summary>
    public string? NotReadyMessage()
    {
        if (_prefs.Connection == ConnectionMode.Remote)
        {
            return string.IsNullOrWhiteSpace(_prefs.EffectiveServerUrl)
                ? Strings.T("Set remote server address in Settings", "请先在设置中填写远程服务地址")
                : null;
        }
        if (Snapshot.Serving) return null;
        return Snapshot.Kind switch
        {
            LocalServerStateKind.NeedsDownload => Strings.T("Model not downloaded", "模型尚未下载"),
            LocalServerStateKind.Downloading => Strings.T(
                $"Downloading model {DownloadPercent()}%",
                $"模型下载中 {DownloadPercent()}%"),
            LocalServerStateKind.DownloadFailed => Strings.T("Model download failed", "模型下载失败"),
            LocalServerStateKind.Starting => Strings.T("Server starting…", "服务启动中…"),
            LocalServerStateKind.Failed => Strings.T("Server stopped", "服务已停止"),
            _ => null,
        };
    }

    public int DownloadPercent()
    {
        if (Snapshot.DownloadTotal <= 0) return 0;
        return (int)Math.Clamp(Snapshot.DownloadDone * 100 / Snapshot.DownloadTotal, 0, 100);
    }

    public void StopOwnedServer()
    {
        _syncEpoch++;
        CancelDownload();
        TerminateOwnedProcess();
    }

    public void Dispose()
    {
        // Permanently mark disposed BEFORE stopping processes so OnProcessExited / in-flight SyncAsync never resurrect it.
        _disposed = true;
        _syncEpoch++;
        _pollTimer.Stop();
        CancelDownload();
        TerminateOwnedProcess();
    }

    private bool IsStale(int epoch) => _disposed || epoch != _syncEpoch;

    public async Task SyncAsync()
    {
        if (_disposed) return;
        if (_syncing)
        {
            _syncPending = true;
            return;
        }
        _syncing = true;
        int epoch = _syncEpoch;
        try
        {
            if (_prefs.Connection != ConnectionMode.Local)
            {
                // Strict Remote isolation: cancel any local download, stop owned server, never probe local models.
                CancelDownload();
                await TerminateOwnedProcessAsync(blocking: false);
                if (!IsStale(epoch))
                {
                    Publish(new LocalServerSnapshot(LocalServerStateKind.Off, false));
                }
                return;
            }

            var want = BuildWantedConfig();
            if (!Equals(want, _lastWanted))
            {
                _lastWanted = want;
                _downloadError = null;
                _recentCrashes.Clear();
                CancelDownload();
            }

            // If we already spawned a server process and it is still running:
            if (_serverProcess is { HasExited: false })
            {
                bool revoked = _runningConfig is { Share: true } rc && (!want.Share || rc.Token != want.Token);
                bool moved = _runningConfig is { } r && r.Port != want.Port;
                List<string> missingNow = MissingRepos(want);

                if (!Equals(_runningConfig, want) && (missingNow.Count == 0 || revoked || moved))
                {
                    await TerminateOwnedProcessAsync(blocking: false);
                    return;
                }

                // If the user switched to an undownloaded model or enabled missing preview while the old server
                // is still healthy, kick off the download in parallel so configuration always converges.
                if (missingNow.Count > 0)
                {
                    EnsureDownload(missingNow);
                    if (Snapshot.Kind is LocalServerStateKind.NeedsDownload
                        or LocalServerStateKind.Downloading
                        or LocalServerStateKind.DownloadFailed)
                    {
                        return;
                    }
                }

                var health = await _transcriber.ProbeHealthAsync($"http://127.0.0.1:{want.Port}");
                if (IsStale(epoch) || _prefs.Connection != ConnectionMode.Local) return;
                if (health != null)
                {
                    var check = await _transcriber.CheckAsync($"http://127.0.0.1:{want.Port}", "");
                    if (IsStale(epoch) || _prefs.Connection != ConnectionMode.Local) return;
                    Publish(new LocalServerSnapshot(
                        LocalServerStateKind.Running,
                        Serving: true,
                        ModelId: health.Model,
                        Backend: health.Backend,
                        Device: health.Device,
                        HasPreview: check.HasPreview));
                }
                else
                {
                    Publish(new LocalServerSnapshot(LocalServerStateKind.Starting, Serving: false));
                }
                return;
            }

            // No child process owned by us: probe port before launching.
            var portProbe = await ProbePortAsync(want.Port);
            if (IsStale(epoch) || _prefs.Connection != ConnectionMode.Local) return;
            if (portProbe.Kind == PortProbeKind.Sottovoce)
            {
                var check = await _transcriber.CheckAsync($"http://127.0.0.1:{want.Port}", "");
                if (IsStale(epoch) || _prefs.Connection != ConnectionMode.Local) return;
                Publish(new LocalServerSnapshot(
                    LocalServerStateKind.External,
                    Serving: true,
                    ModelId: portProbe.Health!.Model,
                    Backend: portProbe.Health.Backend,
                    Device: portProbe.Health.Device,
                    HasPreview: check.HasPreview));
                return;
            }
            if (portProbe.Kind == PortProbeKind.OtherApp)
            {
                Publish(new LocalServerSnapshot(
                    LocalServerStateKind.Failed,
                    Serving: false,
                    Error: Strings.T(
                        $"Port {want.Port} is used by another app; choose another port",
                        $"端口 {want.Port} 被其他程序占用，请更换端口")));
                return;
            }

            List<string> missing = MissingRepos(want);
            if (missing.Count > 0)
            {
                EnsureDownload(missing);
                return;
            }

            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddSeconds(-60);
            _recentCrashes.RemoveAll(t => t < cutoff);
            if (_recentCrashes.Count >= 3)
            {
                Publish(new LocalServerSnapshot(
                    LocalServerStateKind.Failed,
                    Serving: false,
                    Error: ReadLastLogError() ?? Strings.T("The server keeps exiting", "服务反复退出")));
                return;
            }

            LaunchServer(want);
        }
        finally
        {
            _syncing = false;
            if (!_disposed)
            {
                if (_syncPending)
                {
                    _syncPending = false;
                    _queue.TryEnqueue(() => _ = SyncAsync());
                }
                else
                {
                    SchedulePoll();
                }
            }
        }
    }

    private void SchedulePoll()
    {
        _pollTimer.Stop();
        if (_disposed || _prefs.Connection != ConnectionMode.Local) return;
        _pollTimer.Interval = Snapshot.Kind is LocalServerStateKind.Running or LocalServerStateKind.External
            ? TimeSpan.FromSeconds(10)
            : TimeSpan.FromSeconds(2);
        _pollTimer.Start();
    }

    private LaunchConfig BuildWantedConfig()
    {
        bool share = _prefs.ShareServer;
        bool wantPreview = _prefs.LivePreview || share;
        return new LaunchConfig(
            _prefs.EffectivePort,
            string.IsNullOrWhiteSpace(_prefs.Model) ? SpeechModels.Qwen06B : _prefs.Model.Trim(),
            wantPreview ? SpeechModels.Preview : "",
            share,
            share ? _prefs.EnsureShareToken() : "",
            string.IsNullOrWhiteSpace(_prefs.LocalDevice) ? "auto" : _prefs.LocalDevice.Trim());
    }

    private static List<string> MissingRepos(LaunchConfig cfg)
    {
        var list = new List<string>();
        if (!LocalModelCache.IsComplete(cfg.Model)) list.Add(cfg.Model);
        if (!string.IsNullOrEmpty(cfg.Preview) && !LocalModelCache.IsComplete(cfg.Preview)) list.Add(cfg.Preview);
        return list;
    }

    private void EnsureDownload(List<string> repos)
    {
        if (_downloadCts != null) return;
        if (_downloadError != null)
        {
            Publish(new LocalServerSnapshot(LocalServerStateKind.DownloadFailed, false, Error: _downloadError));
            return;
        }
        if (!_prefs.DownloadApproved)
        {
            Publish(new LocalServerSnapshot(LocalServerStateKind.NeedsDownload, false));
            return;
        }
        if (!File.Exists(BundledServerPath))
        {
            Publish(new LocalServerSnapshot(
                LocalServerStateKind.Failed,
                false,
                Error: Strings.T("sottovoce-server.exe is missing from the app folder", "应用目录缺少 sottovoce-server.exe")));
            return;
        }

        StartRustDownload(repos);
    }

    /// <summary>
    /// Delegate downloads to `sottovoce-server.exe models download <repo> --json-progress`
    /// so resume, SHA-256 verification, mirror fallback, and cache publishing live in one place.
    /// </summary>
    private void StartRustDownload(List<string> repos)
    {
        Task? previousDownload = _downloadTask;
        CancelDownload();
        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        _downloadCts = cts;
        Publish(new LocalServerSnapshot(LocalServerStateKind.Downloading, false, 0, 0));

        _downloadTask = Task.Run(async () =>
        {
            try
            {
                // Wait for any cancelled downloader subprocess to finish exiting so only one downloader runs at a time.
                if (previousDownload != null)
                {
                    try { await previousDownload.ConfigureAwait(false); } catch { }
                }
                foreach (string repo in repos)
                {
                    token.ThrowIfCancellationRequested();
                    await RunDownloadSubprocessAsync(repo, token).ConfigureAwait(false);
                }
                _queue.TryEnqueue(() =>
                {
                    if (_disposed || !ReferenceEquals(_downloadCts, cts)) return;
                    _downloadCts = null;
                    _downloadProcess = null;
                    _downloadError = null;
                    if (_prefs.Connection == ConnectionMode.Local)
                    {
                        Publish(new LocalServerSnapshot(LocalServerStateKind.Starting, false));
                        _ = SyncAsync();
                    }
                });
            }
            catch (OperationCanceledException)
            {
                _queue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_downloadCts, cts)) _downloadCts = null;
                    _downloadProcess = null;
                });
            }
            catch (Exception ex)
            {
                _queue.TryEnqueue(() =>
                {
                    if (_disposed || !ReferenceEquals(_downloadCts, cts)) return;
                    _downloadCts = null;
                    _downloadProcess = null;
                    _downloadError = ex.Message;
                    Publish(new LocalServerSnapshot(LocalServerStateKind.DownloadFailed, false, Error: ex.Message));
                });
            }
            finally
            {
                cts.Dispose();
            }
        });
    }

    private async Task RunDownloadSubprocessAsync(string repo, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = BundledServerPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("models");
        psi.ArgumentList.Add("download");
        psi.ArgumentList.Add(repo);
        psi.ArgumentList.Add("--json-progress");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start model downloader");
        _downloadProcess = proc;
        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        try
        {
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
            while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                TryHandleDownloadEvent(line);
            }
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                string msg = stderr.Trim();
                throw new InvalidOperationException(msg.Length > 0 ? msg : $"Download exited with code {proc.ExitCode}");
            }
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
            }
            catch { }
        }
    }

    private void TryHandleDownloadEvent(string jsonLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            string? ev = root.TryGetProperty("event", out var eEl) ? eEl.GetString() : null;
            if (ev is "progress" or "manifest")
            {
                long done = root.TryGetProperty("done", out var dEl) ? dEl.GetInt64() : 0;
                long total = root.TryGetProperty("total", out var tEl) ? tEl.GetInt64() : 0;
                _queue.TryEnqueue(() =>
                {
                    if (Snapshot.Kind == LocalServerStateKind.Downloading)
                    {
                        Publish(new LocalServerSnapshot(LocalServerStateKind.Downloading, false, done, total));
                    }
                });
            }
        }
        catch { }
    }

    private void CancelDownload()
    {
        var cts = Interlocked.Exchange(ref _downloadCts, null);
        if (cts != null)
        {
            // Do not dispose `cts` here: the background task disposes it in its finally block.
            try { cts.Cancel(); } catch { }
        }
        _downloadProcess = null;
    }

    private void LaunchServer(LaunchConfig cfg)
    {
        if (!File.Exists(BundledServerPath))
        {
            Publish(new LocalServerSnapshot(
                LocalServerStateKind.Failed,
                false,
                Error: Strings.T("sottovoce-server.exe is missing from the app folder", "应用目录缺少 sottovoce-server.exe")));
            return;
        }

        string instanceId = Guid.NewGuid().ToString("N");
        var psi = new ProcessStartInfo
        {
            FileName = BundledServerPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--host");
        psi.ArgumentList.Add(cfg.Share ? "0.0.0.0" : "127.0.0.1");
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(cfg.Port.ToString());
        psi.ArgumentList.Add("--model");
        psi.ArgumentList.Add(cfg.Model);
        psi.ArgumentList.Add($"--preview-model={cfg.Preview}");
        psi.ArgumentList.Add("--device");
        psi.ArgumentList.Add(cfg.Device);
        psi.ArgumentList.Add("--exit-with-parent");
        psi.ArgumentList.Add("--parent-pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());

        psi.Environment["SOTTOVOCE_INSTANCE_ID"] = instanceId;
        psi.Environment["SOTTOVOCE_MANAGED_BY"] = "desktop";
        if (cfg.Share && !string.IsNullOrEmpty(cfg.Token))
        {
            psi.Environment["SOTTOVOCE_TOKEN"] = cfg.Token;
        }
        else
        {
            psi.Environment.Remove("SOTTOVOCE_TOKEN");
        }

        try
        {
            RotateLogIfNeeded();
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) AppendLog(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) AppendLog(e.Data); };
            proc.Exited += (_, _) => _queue.TryEnqueue(() => OnProcessExited(proc));
            if (!proc.Start())
            {
                Publish(new LocalServerSnapshot(LocalServerStateKind.Failed, false, Error: "Failed to start server process"));
                return;
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _serverProcess = proc;
            _runningConfig = cfg;
            _runningInstanceId = instanceId;
            _stoppingOwnProcess = false;
            Publish(new LocalServerSnapshot(LocalServerStateKind.Starting, false));
        }
        catch (Exception ex)
        {
            Publish(new LocalServerSnapshot(LocalServerStateKind.Failed, false, Error: ex.Message));
        }
    }

    private void OnProcessExited(Process exited)
    {
        if (!ReferenceEquals(exited, _serverProcess)) return;
        if (!_stoppingOwnProcess)
        {
            _recentCrashes.Add(DateTimeOffset.UtcNow);
        }
        _stoppingOwnProcess = false;
        _serverProcess = null;
        _runningConfig = null;
        _runningInstanceId = null;
        try { exited.Dispose(); } catch { }
        if (!_disposed && _prefs.Connection == ConnectionMode.Local)
        {
            _ = SyncAsync();
        }
    }

    private void TerminateOwnedProcess()
    {
        var proc = _serverProcess;
        string? instanceId = _runningInstanceId;
        if (proc == null) return;
        _stoppingOwnProcess = true;
        SignalAndWaitForExit(proc, instanceId);
    }

    private async Task TerminateOwnedProcessAsync(bool blocking)
    {
        var proc = _serverProcess;
        string? instanceId = _runningInstanceId;
        if (proc == null) return;
        _stoppingOwnProcess = true;
        if (blocking)
        {
            SignalAndWaitForExit(proc, instanceId);
            return;
        }
        await Task.Run(() => SignalAndWaitForExit(proc, instanceId));
    }

    private static void SignalAndWaitForExit(Process proc, string? instanceId)
    {
        try
        {
            // Signal graceful shutdown first via the named stop event `Local\SottovoceStop_<instance_id>`.
            if (!string.IsNullOrEmpty(instanceId))
            {
                IntPtr ev = OpenEvent(EVENT_MODIFY_STATE, false, $"Local\\SottovoceStop_{instanceId}");
                if (ev != IntPtr.Zero)
                {
                    try { SetEvent(ev); }
                    finally { CloseHandle(ev); }
                }
            }
            if (!proc.HasExited && !proc.WaitForExit(2000))
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch { }
    }

    private enum PortProbeKind { Free, Sottovoce, OtherApp }
    private readonly record struct PortProbe(PortProbeKind Kind, HealthInfo? Health = null);

    private async Task<PortProbe> ProbePortAsync(int port)
    {
        HealthInfo? health = await _transcriber.ProbeHealthAsync($"http://127.0.0.1:{port}");
        if (health != null) return new PortProbe(PortProbeKind.Sottovoce, health);

        // Distinguish free port from another non-Sottovoce app listening on it.
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(300);
            await tcp.ConnectAsync("127.0.0.1", port, cts.Token);
            return new PortProbe(PortProbeKind.OtherApp);
        }
        catch
        {
            return new PortProbe(PortProbeKind.Free);
        }
    }

    private void Publish(LocalServerSnapshot next)
    {
        if (Equals(Snapshot, next)) return;
        Snapshot = next;
        StateChanged?.Invoke(next);
    }

    private static readonly object LogLock = new();

    private static void RotateLogIfNeeded()
    {
        string path = LogFilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && new FileInfo(path).Length > 5_000_000)
        {
            File.Delete(path);
        }
    }

    private static void AppendLog(string line)
    {
        lock (LogLock)
        {
            try
            {
                string path = LogFilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch { }
        }
    }

    private static string? ReadLastLogError()
    {
        try
        {
            if (!File.Exists(LogFilePath)) return null;
            string[] lines = File.ReadAllLines(LogFilePath);
            for (int i = lines.Length - 1; i >= Math.Max(0, lines.Length - 30); i--)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("Error: ", StringComparison.Ordinal)) return line[7..];
                int idx = line.IndexOf(" ERROR ", StringComparison.Ordinal);
                if (idx >= 0) return line[(idx + 7)..];
            }
        }
        catch { }
        return null;
    }

    /// <summary>Active non-loopback, non-APIPA, non-fake-IP IPv4 addresses for LAN / Tailscale sharing.</summary>
    public static List<string> LocalNetworkAddresses()
    {
        var result = new List<string>();
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("127.", StringComparison.Ordinal)
                        || ip.StartsWith("169.254.", StringComparison.Ordinal)
                        || ip.StartsWith("198.18.", StringComparison.Ordinal)
                        || ip.StartsWith("198.19.", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (!result.Contains(ip)) result.Add(ip);
                }
            }
        }
        catch { }
        return result;
    }
}
