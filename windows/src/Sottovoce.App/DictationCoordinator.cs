using Microsoft.UI.Dispatching;
using Sottovoce.Core;
using static Sottovoce.App.Native;

namespace Sottovoce.App;

/// <summary>
/// Dictation session orchestrator connecting global hotkeys, WASAPI capture, background VAD chunking,
/// optional Smart Summary polishing, HUD updates, and text insertion.
///
/// Every recording increments a monotonic `_generation` session ID; cancelling, starting a new take,
/// or switching Local/Remote mode invalidates any in-flight async work so stale transcripts never paste.
/// </summary>
internal sealed class DictationCoordinator : IDisposable
{
    private const int BarCount = 16;
    private const double TapThresholdSeconds = 0.30;
    private const double WaveformIntervalSeconds = 0.096;
    private const double PreviewWindowSeconds = 20.0;
    private const int PreviewFirstDelayMs = 80;
    private const int PreviewIntervalMs = 300;
    private const double PreviewMinTotalSeconds = 0.32;
    private const double PreviewMinDeltaSeconds = 0.25;
    private const double SpeechMeanSquareThreshold = 0.001; // -30 dBFS
    private const double SpeechNeededSeconds = 0.20;

    private readonly Preferences _prefs;
    private readonly Transcriber _transcriber;
    private readonly TextPolisher _polisher;
    private readonly WasapiRecorder _recorder;
    private readonly HudOverlay _hud;
    private readonly LocalServerManager _localServer;
    private readonly DispatcherQueue _queue;
    private readonly DispatcherQueueTimer _dismissTimer;
    private readonly DispatcherQueueTimer _progressTimer;

    private enum Phase { Idle, Recording, Transcribing, Polishing, Done, Notice, Failed }

    private Phase _phase = Phase.Idle;
    private bool _handsFree;
    private bool _micReady;
    private int _generation;
    private DateTimeOffset _pressedAt;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _micTimeoutCts;
    private CancellationTokenSource? _previewCts;

    private readonly float[] _levels = new float[BarCount];
    private double _waveformDuration;
    private double _waveformEnergy;
    private double _speechDuration;
    private bool _sessionLivePreview;
    private string _previewText = "";

    private readonly Queue<byte[]> _bgPendingWavs = new();
    private readonly List<string> _bgTranscripts = [];
    private bool _bgFailed;
    private Task? _bgWorker;
    private string _sessionServer = "";
    private string _sessionToken = "";

    private DateTimeOffset _progressStart;
    private double _progressExpected = 0.5;
    private double _progressFrom;
    private double _progressCeiling = 0.92;

    public string LastText { get; private set; } = "";
    public event Action<string>? LastTextChanged;

    public DictationCoordinator(
        Preferences prefs,
        Transcriber transcriber,
        TextPolisher polisher,
        WasapiRecorder recorder,
        HudOverlay hud,
        LocalServerManager localServer)
    {
        _prefs = prefs;
        _transcriber = transcriber;
        _polisher = polisher;
        _recorder = recorder;
        _hud = hud;
        _localServer = localServer;
        _queue = DispatcherQueue.GetForCurrentThread();

        _dismissTimer = _queue.CreateTimer();
        _dismissTimer.IsRepeating = false;
        _dismissTimer.Tick += (_, _) =>
        {
            if (_phase is Phase.Done or Phase.Notice or Phase.Failed)
            {
                _phase = Phase.Idle;
                _hud.Update(new HudSnapshot(HudStateKind.Idle));
            }
        };

        _progressTimer = _queue.CreateTimer();
        _progressTimer.Interval = TimeSpan.FromMilliseconds(40);
        _progressTimer.IsRepeating = true;
        _progressTimer.Tick += (_, _) => PushProgressHud();

        _recorder.AudioLevel += (ms, dur, take) => _queue.TryEnqueue(() => OnAudioLevel(ms, dur, take));
        _recorder.SpeechSegment += (wav, take) => _queue.TryEnqueue(() => OnSpeechSegment(wav, take));
        _recorder.CaptureError += (err, take) => _queue.TryEnqueue(() =>
        {
            if (take == _generation && _phase == Phase.Recording)
            {
                Cancel(err);
            }
        });
    }

    public void InvalidateActiveSessions()
    {
        if (_phase != Phase.Idle)
        {
            Cancel();
        }
        else
        {
            _generation++;
        }
    }

    public void HandleHotkey(HotkeyEvent evt)
    {
        switch (evt.Kind)
        {
            case HotkeyEventKind.TriggerDown when _phase is Phase.Idle or Phase.Done or Phase.Notice or Phase.Failed:
                _pressedAt = DateTimeOffset.UtcNow;
                BeginRecording();
                break;

            case HotkeyEventKind.TriggerDown when _phase == Phase.Recording && _handsFree:
                FinishRecording();
                break;

            case HotkeyEventKind.TriggerUp when _phase == Phase.Recording && !_handsFree:
                if ((DateTimeOffset.UtcNow - _pressedAt).TotalSeconds < TapThresholdSeconds)
                {
                    if (_prefs.TapToToggle)
                    {
                        _handsFree = true;
                        PushRecordingHud();
                    }
                    else
                    {
                        Cancel();
                    }
                }
                else
                {
                    FinishRecording();
                }
                break;

            case HotkeyEventKind.OtherKey when _phase == Phase.Recording && !_handsFree:
                // Another key pressed while holding the modifier trigger: treat as shortcut, cancel dictation.
                Cancel();
                break;

            case HotkeyEventKind.OtherKey when evt.VirtualKey == VK_ESCAPE
                && _phase is Phase.Recording or Phase.Transcribing or Phase.Polishing:
                Cancel();
                break;
        }
    }

    public void Dispose()
    {
        _dismissTimer.Stop();
        _progressTimer.Stop();
        Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _micTimeoutCts?.Dispose();
        _micTimeoutCts = null;
        _sessionCts?.Dispose();
        _sessionCts = null;
    }

    private void BeginRecording()
    {
        string? notReady = _localServer.NotReadyMessage();
        if (notReady != null)
        {
            Fail(notReady);
            return;
        }

        _generation++;
        int gen = _generation;
        _dismissTimer.Stop();
        _progressTimer.Stop();
        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();
        _micTimeoutCts?.Cancel();
        _micTimeoutCts?.Dispose();
        _micTimeoutCts = new CancellationTokenSource();
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;

        ResetBackgroundSegments();
        _sessionServer = _prefs.EffectiveServerUrl;
        _sessionToken = _prefs.EffectiveToken;
        _sessionLivePreview = _prefs.LivePreview;
        Array.Clear(_levels);
        _waveformDuration = 0;
        _waveformEnergy = 0;
        _speechDuration = 0;
        _previewText = "";
        _micReady = false;
        _handsFree = false;
        _phase = Phase.Recording;
        PushRecordingHud();

        // Guard against stalled audio drivers that never deliver frames.
        CancellationToken micToken = _micTimeoutCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(4000, micToken).ConfigureAwait(false);
                _queue.TryEnqueue(() =>
                {
                    if (gen == _generation && _phase == Phase.Recording && !_micReady)
                    {
                        Cancel(Strings.T("Microphone sent no audio", "未收到麦克风音频"));
                    }
                });
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        });

        _recorder.Start(_prefs.MicrophoneId, gen, enableVad: !_sessionLivePreview);
    }

    private void OnAudioLevel(double meanSquare, double duration, int take)
    {
        if (take != _generation || _phase != Phase.Recording) return;
        if (!_micReady)
        {
            _micReady = true;
            _micTimeoutCts?.Cancel();
            if (_sessionLivePreview)
            {
                _previewCts = new CancellationTokenSource();
                _ = RunPreviewLoopAsync(take, _sessionServer, _sessionToken, _previewCts.Token);
            }
        }
        if (meanSquare >= SpeechMeanSquareThreshold)
        {
            _speechDuration += duration;
        }
        double remaining = duration;
        double needed = WaveformIntervalSeconds - _waveformDuration;
        while (remaining >= needed)
        {
            _waveformEnergy += meanSquare * needed;
            double db = 10.0 * Math.Log10(Math.Max(_waveformEnergy / WaveformIntervalSeconds, 1e-12));
            float level = (float)Math.Clamp((db + 50.0) / 50.0, 0.0, 1.0);
            Array.Copy(_levels, 1, _levels, 0, BarCount - 1);
            _levels[BarCount - 1] = level;
            remaining -= needed;
            _waveformDuration = 0;
            _waveformEnergy = 0;
            needed = WaveformIntervalSeconds;
        }
        _waveformDuration += remaining;
        _waveformEnergy += meanSquare * remaining;
        PushRecordingHud();
    }

    private async Task RunPreviewLoopAsync(int gen, string server, string token, CancellationToken ct)
    {
        double sent = 0.0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Check for the first syllable promptly; retain normal cadence after the first upload.
                int delayMs = sent == 0.0 ? PreviewFirstDelayMs : PreviewIntervalMs;
                await Task.Delay(delayMs, ct);
                if (ct.IsCancellationRequested || gen != _generation || _phase != Phase.Recording) return;
                if (_speechDuration < SpeechNeededSeconds) continue;

                var snap = _recorder.Snapshot(PreviewWindowSeconds);
                if (snap == null) continue;
                var (wav, totalSec) = snap.Value;
                if (totalSec < PreviewMinTotalSeconds || totalSec - sent < PreviewMinDeltaSeconds) continue;

                // Past the preview window only the tail is available, and replacing with it would drop earlier text;
                // keep the existing preview and finalize on release.
                if (totalSec > PreviewWindowSeconds) return;

                sent = totalSec;
                string raw;
                try
                {
                    raw = await _transcriber.TranscribeAsync(
                        wav, server, token, model: "preview", timeout: TimeSpan.FromSeconds(5), ct: ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // Preview errors (such as HTTP 400 when no preview model is loaded) never affect finalization.
                    return;
                }

                if (ct.IsCancellationRequested || gen != _generation || _phase != Phase.Recording) return;
                string trimmed = raw.Trim();
                if (DictationHelpers.IsNoiseHallucination(trimmed)) continue;
                if (!string.Equals(trimmed, _previewText, StringComparison.Ordinal))
                {
                    _previewText = trimmed;
                    PushRecordingHud();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private void OnSpeechSegment(byte[] wav, int take)
    {
        if (take != _generation || _bgFailed) return;
        if (_phase is Phase.Recording or Phase.Transcribing)
        {
            EnqueueBackgroundSegment(wav, take);
        }
    }

    private void EnqueueBackgroundSegment(byte[] wav, int gen)
    {
        _bgPendingWavs.Enqueue(wav);
        if (_bgWorker is { IsCompleted: false }) return;
        CancellationToken ct = _sessionCts?.Token ?? CancellationToken.None;
        // Guard against synchronous completion writing a completed Task back after finally cleared `_bgWorker`.
        Task worker = DrainBackgroundSegmentsAsync(gen, _sessionServer, _sessionToken, ct);
        _bgWorker = worker.IsCompleted ? null : worker;
    }

    private async Task DrainBackgroundSegmentsAsync(int gen, string server, string token, CancellationToken ct)
    {
        try
        {
            while (_bgPendingWavs.Count > 0)
            {
                if (ct.IsCancellationRequested || gen != _generation || _bgFailed) return;
                byte[] wav = _bgPendingWavs.Dequeue();
                try
                {
                    string text = await _transcriber.TranscribeAsync(wav, server, token, ct: ct);
                    if (ct.IsCancellationRequested || gen != _generation) return;
                    string trimmed = text.Trim();
                    if (trimmed.Length > 0) _bgTranscripts.Add(trimmed);
                }
                catch
                {
                    if (gen != _generation) return;
                    _bgFailed = true;
                    _bgPendingWavs.Clear();
                    return;
                }
            }
        }
        finally
        {
            if (gen == _generation) _bgWorker = null;
        }
    }

    private void ResetBackgroundSegments()
    {
        _bgPendingWavs.Clear();
        _bgTranscripts.Clear();
        _bgFailed = false;
        _bgWorker = null;
    }

    private void FinishRecording()
    {
        int gen = _generation;
        _micTimeoutCts?.Cancel();
        _previewCts?.Cancel();
        _previewText = "";
        StopCaptureResult capture = _recorder.Stop();
        if (capture.TotalSeconds < 0.3)
        {
            ResetBackgroundSegments();
            if (capture.TotalSeconds == 0)
            {
                Fail(Strings.T("Microphone sent no audio", "未收到麦克风音频"));
            }
            else
            {
                _phase = Phase.Idle;
                _hud.Update(new HudSnapshot(HudStateKind.Idle));
            }
            return;
        }

        // Snapshot connection & polish settings at take completion so mid-flight setting edits cannot mix state.
        string server = _sessionServer;
        string token = _sessionToken;
        bool willPolishLocal = _prefs.ShouldPolishLocally(capture.TotalSeconds);
        bool willPolishRemote = !willPolishLocal && _prefs.SmartSummaryRemoteActive;
        bool willPolish = willPolishLocal || willPolishRemote;
        PolishGatewayConfig mainPolishCfg = _prefs.MainPolishConfig();
        PolishGatewayConfig? fastPolishCfg = _prefs.FastPolishConfig();
        bool fastRequireLoaded = _prefs.SmartSummaryFastRequireLoaded;
        PunctuationMode punctMode = _prefs.Punctuation;
        bool keepOnClipboard = _prefs.CopyToClipboard;
        bool isRemote = _prefs.Connection == ConnectionMode.Remote;
        CancellationToken ct = _sessionCts?.Token ?? CancellationToken.None;

        _phase = Phase.Transcribing;
        _progressStart = DateTimeOffset.UtcNow;
        double pendingSec = capture.HadBackgroundSegments ? Math.Max(capture.TailSeconds, 0.5) : capture.TotalSeconds;
        _progressExpected = 0.25 + 0.12 * pendingSec + (isRemote ? 0.12 : 0);
        _progressFrom = 0;
        _progressCeiling = willPolish ? 0.58 : 0.92;
        _progressTimer.Start();
        PushProgressHud();

        // FIFO dispatcher barrier: `_recorder.Stop()` already joined the capture thread, so enqueuing here
        // guarantees every previously posted `SpeechSegment` callback runs in order BEFORE we append `TailWav`.
        _queue.TryEnqueue(() =>
        {
            if (gen != _generation || ct.IsCancellationRequested) return;
            bool useChunked = capture.HadBackgroundSegments && !_bgFailed;
            if (useChunked && capture.TailWav != null)
            {
                EnqueueBackgroundSegment(capture.TailWav, gen);
            }
            _ = RunTranscribeAndDeliverAsync(
                capture,
                useChunked,
                server,
                token,
                willPolishLocal,
                willPolishRemote,
                mainPolishCfg,
                fastPolishCfg,
                fastRequireLoaded,
                punctMode,
                keepOnClipboard,
                gen,
                ct);
        });
    }

    private async Task RunTranscribeAndDeliverAsync(
        StopCaptureResult capture,
        bool useChunked,
        string server,
        string token,
        bool polishLocal,
        bool polishRemote,
        PolishGatewayConfig mainPolishCfg,
        PolishGatewayConfig? fastPolishCfg,
        bool fastRequireLoaded,
        PunctuationMode punctMode,
        bool keepOnClipboard,
        int gen,
        CancellationToken ct)
    {
        try
        {
            string raw;
            if (useChunked)
            {
                while (_bgWorker is { IsCompleted: false } activeWorker)
                {
                    await activeWorker;
                    if (gen != _generation || ct.IsCancellationRequested) return;
                }
                if (gen != _generation || ct.IsCancellationRequested) return;
                if (!_bgFailed)
                {
                    raw = DictationHelpers.JoinSegments(_bgTranscripts);
                    ResetBackgroundSegments();
                }
                else
                {
                    ResetBackgroundSegments();
                    raw = await _transcriber.TranscribeAsync(capture.FullWav, server, token, ct: ct);
                }
            }
            else
            {
                ResetBackgroundSegments();
                raw = await _transcriber.TranscribeAsync(capture.FullWav, server, token, ct: ct);
            }

            if (gen != _generation || ct.IsCancellationRequested) return;
            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                _progressTimer.Stop();
                _phase = Phase.Idle;
                _hud.Update(new HudSnapshot(HudStateKind.Idle));
                return;
            }

            string finalText;
            if (polishLocal)
            {
                TransitionToPolishing();
                try
                {
                    finalText = await _polisher.PolishLocalAsync(
                        trimmed,
                        mainPolishCfg,
                        fastPolishCfg,
                        fastRequireLoaded,
                        ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    finalText = Punctuation.Apply(trimmed, punctMode);
                }
            }
            else if (polishRemote)
            {
                TransitionToPolishing();
                try
                {
                    RemotePolishOutput outRes = await _polisher.PolishRemoteAsync(
                        trimmed, capture.TotalSeconds, server, token, force: false, ct: ct);
                    finalText = outRes.Polished && !string.IsNullOrWhiteSpace(outRes.Text)
                        ? outRes.Text
                        : Punctuation.Apply(trimmed, punctMode);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    finalText = Punctuation.Apply(trimmed, punctMode);
                }
            }
            else
            {
                finalText = Punctuation.Apply(trimmed, punctMode);
            }

            if (gen != _generation || ct.IsCancellationRequested) return;
            if (string.IsNullOrWhiteSpace(finalText))
            {
                _progressTimer.Stop();
                _phase = Phase.Idle;
                _hud.Update(new HudSnapshot(HudStateKind.Idle));
                return;
            }

            LastText = finalText;
            LastTextChanged?.Invoke(finalText);

            InsertOutcome outcome = await TextInserter.InsertAsync(
                finalText,
                keepOnClipboard,
                () => gen != _generation,
                ct);
            if (gen != _generation || ct.IsCancellationRequested) return;

            _progressTimer.Stop();
            if (outcome == InsertOutcome.Pasted)
            {
                ShowTransient(Phase.Done, new HudSnapshot(HudStateKind.Done, Progress: 1.0), TimeSpan.FromMilliseconds(380));
            }
            else if (outcome == InsertOutcome.ClipboardOnly)
            {
                ShowTransient(
                    Phase.Notice,
                    new HudSnapshot(HudStateKind.Notice, Message: Strings.T("Copied to clipboard", "已复制到剪贴板")),
                    TimeSpan.FromSeconds(2));
            }
            else
            {
                Fail(Strings.T("Failed to copy to clipboard", "写入剪贴板失败"));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (gen == _generation) Fail(ex.Message);
        }
    }

    private void TransitionToPolishing()
    {
        var now = DateTimeOffset.UtcNow;
        double handoff = DictationHelpers.ProgressFraction(_progressStart, _progressExpected, _progressFrom, _progressCeiling, now);
        _phase = Phase.Polishing;
        _progressStart = now;
        _progressExpected = 0.9;
        _progressFrom = handoff;
        _progressCeiling = 0.92;
        PushProgressHud();
    }

    private void PushRecordingHud()
    {
        if (_phase != Phase.Recording) return;
        _hud.Update(new HudSnapshot(
            HudStateKind.Recording,
            HandsFree: _handsFree,
            MicReady: _micReady,
            Levels: (float[])_levels.Clone(),
            PreviewText: _previewText.Length > 0 ? _previewText : null));
    }

    private void PushProgressHud()
    {
        if (_phase is not (Phase.Transcribing or Phase.Polishing)) return;
        double frac = DictationHelpers.ProgressFraction(
            _progressStart, _progressExpected, _progressFrom, _progressCeiling, DateTimeOffset.UtcNow);
        _hud.Update(new HudSnapshot(
            _phase == Phase.Polishing ? HudStateKind.Polishing : HudStateKind.Transcribing,
            Progress: frac));
    }

    private void Cancel(string? error = null)
    {
        _generation++;
        _micTimeoutCts?.Cancel();
        _previewCts?.Cancel();
        _previewText = "";
        _sessionCts?.Cancel();
        _progressTimer.Stop();
        ResetBackgroundSegments();
        _recorder.Cancel();
        if (error != null)
        {
            Fail(error);
        }
        else
        {
            _phase = Phase.Idle;
            _hud.Update(new HudSnapshot(HudStateKind.Idle));
        }
    }

    private void Fail(string message)
    {
        _progressTimer.Stop();
        ShowTransient(Phase.Failed, new HudSnapshot(HudStateKind.Failed, Message: message), TimeSpan.FromSeconds(2.2));
    }

    private void ShowTransient(Phase phase, HudSnapshot snap, TimeSpan duration)
    {
        _phase = phase;
        _hud.Update(snap);
        _dismissTimer.Stop();
        _dismissTimer.Interval = duration;
        _dismissTimer.Start();
    }
}
