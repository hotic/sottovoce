import AVFoundation
import AppKit
import OSLog

/// State machine for the dictation flow: key events drive recording, live preview (written straight into
/// the text field), transcription and insertion.
@MainActor
final class Controller: ObservableObject {
    /// Continuous progress state shared across transcription and optional smart summary so the HUD bar
    /// hands off seamlessly from its exact current fraction without jumping back to zero.
    struct ProgressState: Equatable {
        let started: Date
        let expected: TimeInterval
        /// Starting fraction (0 at transcription start; exact handoff fraction when smart summary begins)
        let from: Double
        /// Asymptotic ceiling for this segment (0.58 when smart summary will follow, 0.92 otherwise)
        let ceiling: Double

        func fraction(at date: Date) -> Double {
            let dt = max(0, date.timeIntervalSince(started))
            let rate = ceiling < 0.7 ? 2.7 : 2.4
            return from + (ceiling - from) * (1 - exp(-rate * dt / max(expected, 0.1)))
        }
    }

    enum Phase: Equatable {
        case idle
        /// handsFree is true for hands-free recording started by a tap; pressing the trigger again ends it
        case recording(handsFree: Bool)
        /// Final transcription in progress
        case transcribing(ProgressState)
        /// Smart summary post-processing in progress, continuing the same progress bar from ASR handoff
        case polishing(ProgressState)
        /// Transcribed, but focus is not in a text field; wait for the user to click into one before inserting
        case pending
        /// Inserted; the HUD progress bar fills smoothly from `from` to 1.0 and then hides
        case done(from: Double, finished: Date)
        /// Informational message (e.g. copied to clipboard), disappears after two seconds
        case notice(String)
        case failed(String)
    }

    @Published private(set) var phase: Phase = .idle
    /// Recent levels, used by the HUD waveform
    @Published private(set) var levels: [Float] = Array(repeating: 0, count: Controller.barCount)
    /// Whether the first audio frame of this recording has arrived. On a cold start the device takes
    /// 0.3–1 s to produce sound; until then the HUD shows a "starting" state
    @Published private(set) var micReady = false
    @Published private(set) var lastText = ""
    /// Why dictation can't start yet (the server on this Mac is downloading models or starting); nil when it can
    var notReady: @MainActor () -> String? = { nil }

    static let barCount = 16  // 16 bars, 3pt wide with 3pt gaps, exactly fill the HUD content area
    /// Keep the cadence of the old audio tap even when the capture session delivers smaller buffers.
    private static let waveformInterval: TimeInterval = 0.096
    /// Holding for less than this counts as an accidental press (or a tap)
    private let tapThreshold: TimeInterval = 0.3
    /// Measured cold starts are under two seconds, but a driver can stall or never deliver audio.
    private let microphoneStartTimeout: Duration = .seconds(4)
    private let escKeyCode: UInt16 = 53
    /// Preview only sends the most recent audio of this length, so requests don't grow during long dictation
    private let previewWindow: Double = 20
    private let previewInterval: UInt64 = 300_000_000
    private static let previewLog = Logger(subsystem: "sh.asgard.sottovoce", category: "LivePreview")
    /// Longest wait for the user to click a text field; on timeout the text goes to the clipboard
    private let pendingTimeout: TimeInterval = 60

    private let recorder = Recorder()
    private let hotkeys = HotkeyMonitor()
    private let composer = InlineComposer()
    private var pressedAt = Date.distantPast
    /// Incremented on every start or cancel, to discard stale recordings and results
    private var generation = 0
    private var dismissTimer: Timer?
    private var microphoneStartTask: Task<Void, Never>?
    private var previewTask: Task<Void, Never>?
    private var transcribeTask: Task<Void, Never>?
    private var pendingTask: Task<Void, Never>?
    private var pendingText = ""
    /// Background VAD segment queue (FIFO, active when live preview is off so earlier sentences transcribe while speaking)
    private var bgPendingWavs: [Data] = []
    private var bgTranscripts: [String] = []
    private var bgFailed = false
    private var bgWorkerTask: Task<Void, Never>?
    private var waveformDuration: TimeInterval = 0
    private var waveformEnergy: Double = 0
    /// Preview waits for about 0.2 s of speech so the fast model doesn't transcribe short key clicks as speech.
    /// Use audio duration rather than the number of buffers, which varies by input device.
    private var speechDuration: TimeInterval = 0
    private let speechMeanSquare = 0.001   // -30 dBFS
    private let speechNeeded: TimeInterval = 0.2

    init() {
        recorder.onAudioLevel = { [weak self] meanSquare, duration, take in
            guard let self, take == self.generation, case .recording = self.phase else { return }
            if !self.micReady {
                self.micReady = true
                self.microphoneStartTask?.cancel()
                self.startPreview(gen: take)
            }
            self.updateWaveform(meanSquare: meanSquare, duration: duration)
            if meanSquare >= self.speechMeanSquare { self.speechDuration += duration }
        }
        recorder.onSpeechSegment = { [weak self] wav, take in
            guard let self, take == self.generation, !self.bgFailed else { return }
            // Accept segments emitted just before release whose WAV encoding lands after phase switches to .transcribing
            if case .recording = self.phase {
                self.enqueueBackgroundSegment(wav, gen: take)
            } else if case .transcribing = self.phase {
                self.enqueueBackgroundSegment(wav, gen: take)
            }
        }
        hotkeys.onEvent = { [weak self] in self?.handle($0) }
    }

    /// Accumulate audio energy over each display interval, carrying any overlap into the next bar.
    private func updateWaveform(meanSquare: Double, duration: TimeInterval) {
        var remaining = duration
        var needed = Self.waveformInterval - waveformDuration
        while remaining >= needed {
            waveformEnergy += meanSquare * needed
            let db = 10 * log10(max(waveformEnergy / Self.waveformInterval, 1e-12))
            let level = Float(min(max((db + 50) / 50, 0), 1))
            levels = Array(levels.dropFirst()) + [level]
            remaining -= needed
            waveformDuration = 0
            waveformEnergy = 0
            needed = Self.waveformInterval
        }
        waveformDuration += remaining
        waveformEnergy += meanSquare * remaining
    }

    /// Global monitors only take effect after re-registering once Accessibility is granted
    func startMonitoring() { hotkeys.start() }

    /// Record a new trigger shortcut through the active event tap (cancels any active recording first).
    func beginShortcutCapture(
        onPreview: @escaping (String?) -> Void,
        onReject: @escaping (String) -> Void,
        onFinish: @escaping (HotkeyMonitor.CaptureResult) -> Void
    ) -> Bool {
        if case .recording = phase { cancel() }
        return hotkeys.beginCapture(onPreview: onPreview, onReject: onReject, onFinish: onFinish)
    }

    func cancelShortcutCapture() {
        hotkeys.cancelCapture()
    }

    /// Pre-build the microphone engine from the current settings (also called when the microphone or
    /// always-on setting changes). Skipped without microphone permission, to avoid a prompt at launch
    func applyMicSettings() {
        guard AVCaptureDevice.authorizationStatus(for: .audio) == .authorized else { return }
        let d = UserDefaults.standard
        recorder.prepare(deviceUID: d.string(forKey: Pref.microphoneUID) ?? "", alwaysOn: d.bool(forKey: Pref.micAlwaysOn))
    }

    private func handle(_ event: HotkeyMonitor.Event) {
        switch (event, phase) {
        case (.triggerDown, .idle), (.triggerDown, .failed), (.triggerDown, .notice), (.triggerDown, .done):
            pressedAt = Date()
            beginRecording()
        case (.triggerDown, .pending):
            // Starting the next take before the last one was inserted: put the last one on the clipboard so it isn't lost
            copyPendingToClipboard()
            pressedAt = Date()
            beginRecording()
        case (.triggerDown, .recording(handsFree: true)):
            finishRecording()
        case (.triggerUp, .recording(handsFree: false)):
            if Date().timeIntervalSince(pressedAt) < tapThreshold {
                if UserDefaults.standard.bool(forKey: Pref.tapToToggle) {
                    phase = .recording(handsFree: true)
                } else {
                    cancel()
                }
            } else {
                finishRecording()
            }
        case (.otherKey, .recording(handsFree: false)):
            // Another key pressed while holding the trigger: it's a key combo, not dictation
            cancel()
        case (.otherKey(let code), .recording(handsFree: true)) where code == escKeyCode,
             (.otherKey(let code), .transcribing) where code == escKeyCode,
             (.otherKey(let code), .polishing) where code == escKeyCode,
             (.otherKey(let code), .pending) where code == escKeyCode:
            cancel()
        default:
            break
        }
    }

    private func beginRecording() {
        // Say so on the press rather than after the user has finished speaking
        if let reason = notReady() {
            fail(reason)
            return
        }
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized:
            break
        case .notDetermined:
            AVCaptureDevice.requestAccess(for: .audio) { ok in
                if ok { Task { @MainActor in self.applyMicSettings() } }
            }
            return
        default:
            fail(String(localized: "Microphone access not granted"))
            return
        }

        generation += 1
        let gen = generation
        dismissTimer?.invalidate()
        transcribeTask?.cancel()
        pendingTask?.cancel()
        resetBackgroundSegments()
        levels = Array(repeating: 0, count: Self.barCount)
        waveformDuration = 0
        waveformEnergy = 0
        speechDuration = 0
        micReady = false
        // Hide cold TCP/TLS handshake to the polish gateway behind speech, or refresh remote polish metadata
        if Pref.smartSummaryLocalActive {
            TextPolisher.prewarm()
        } else if Pref.smartSummaryRemoteActive {
            TextPolisher.refreshRemoteStatusIfStale(server: Pref.server, token: Pref.token)
        }
        // Show the HUD before starting the microphone, so a press gets immediate feedback
        phase = .recording(handsFree: false)
        microphoneStartTask = Task { [weak self, microphoneStartTimeout] in
            do { try await Task.sleep(for: microphoneStartTimeout) } catch { return }
            guard let self, gen == self.generation, case .recording = self.phase, !self.micReady else { return }
            self.cancel(withError: String(localized: "Microphone sent no audio"))
        }
        let enableVAD = !UserDefaults.standard.bool(forKey: Pref.livePreview)
        recorder.start(deviceUID: UserDefaults.standard.string(forKey: Pref.microphoneUID) ?? "",
                       take: gen, enableVAD: enableVAD) { [weak self] err in
            guard let self, gen == self.generation, case .recording = self.phase, let err else { return }
            self.cancel(withError: err.localizedDescription)
        }
    }

    /// Poll for previews while recording and write them into the current text field. The next request is sent
    /// only after the previous one returns and enough new audio has been recorded, so requests never pile up
    private func startPreview(gen: Int) {
        previewTask?.cancel()
        guard UserDefaults.standard.bool(forKey: Pref.livePreview) else { return }
        let server = Pref.server, token = Pref.token
        previewTask = Task { [weak self] in
            var sent = 0.0
            var lastStatus = ""
            while !Task.isCancelled {
                // Check for the first syllable promptly; retain normal cadence after the first upload.
                let delay = sent == 0 ? 80_000_000 : (self?.previewInterval ?? 300_000_000)
                do { try await Task.sleep(nanoseconds: delay) } catch { return }
                guard let self, gen == self.generation, case .recording = self.phase else { return }
                guard self.speechDuration >= self.speechNeeded,
                      let snap = self.recorder.snapshot(maxSeconds: self.previewWindow),
                      snap.total >= 0.32, snap.total - sent >= 0.25 else { continue }
                // Past the preview window only the tail is available, and writing it would drop earlier text;
                // keep the existing preview and finalize on release
                guard snap.total <= self.previewWindow else { return }
                sent = snap.total
                guard let text = try? await Transcriber.transcribe(wav: snap.wav, server: server, token: token,
                                                                    model: "preview", timeout: 5) else {
                    if !Task.isCancelled { Self.previewLog.notice("Draft request failed") }
                    return  // Finalizing is unaffected
                }
                guard gen == self.generation, case .recording = self.phase else { return }
                let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
                guard !Self.isNoiseHallucination(t) else { continue }
                self.composer.update(t)
                let status = self.composer.previewStatus
                if status != lastStatus {
                    Self.previewLog.notice("Draft delivery: \(status, privacy: .public)")
                    lastStatus = status
                }
            }
        }
    }

    /// Typical fast-model output for noise: a single English word ("Yeah." "The." "I." "Oh.").
    /// A genuinely spoken single English word just shows up in the preview a bit later; the final result is unaffected
    static func isNoiseHallucination(_ text: String) -> Bool {
        let words = text.split(whereSeparator: { !$0.isLetter && !$0.isNumber })
        return words.count <= 1 && text.unicodeScalars.allSatisfy { $0.isASCII }
    }

    private func enqueueBackgroundSegment(_ wav: Data, gen: Int) {
        bgPendingWavs.append(wav)
        guard bgWorkerTask == nil else { return }
        let server = Pref.server, token = Pref.token
        bgWorkerTask = Task { [weak self] in
            await self?.drainBackgroundSegments(gen: gen, server: server, token: token)
        }
    }

    private func drainBackgroundSegments(gen: Int, server: String, token: String) async {
        defer {
            if gen == generation { bgWorkerTask = nil }
        }
        while !bgPendingWavs.isEmpty {
            guard !Task.isCancelled, gen == generation, !bgFailed else { return }
            let wav = bgPendingWavs.removeFirst()
            do {
                let text = try await Transcriber.transcribe(wav: wav, server: server, token: token)
                guard !Task.isCancelled, gen == generation else { return }
                let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
                if !trimmed.isEmpty { bgTranscripts.append(trimmed) }
            } catch {
                guard gen == generation else { return }
                bgFailed = true
                bgPendingWavs.removeAll()
                return
            }
        }
    }

    private func resetBackgroundSegments() {
        bgWorkerTask?.cancel()
        bgWorkerTask = nil
        bgPendingWavs.removeAll()
        bgTranscripts.removeAll()
        bgFailed = false
    }

    /// Join incrementally transcribed segments cleanly: insert a space only between ASCII boundaries
    /// (e.g. English sentences) so Chinese prose stays seamless.
    static func joinSegments(_ parts: [String]) -> String {
        var acc = ""
        for raw in parts {
            let s = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !s.isEmpty else { continue }
            if !acc.isEmpty, let last = acc.unicodeScalars.last, let first = s.unicodeScalars.first,
               last.isASCII && first.isASCII {
                acc.append(" ")
            }
            acc.append(s)
        }
        return acc
    }

    private enum PolishPlan {
        case none
        case local
        case remote(server: String, token: String)
    }

    private func finishRecording() {
        let gen = generation
        microphoneStartTask?.cancel()
        previewTask?.cancel()
        // Reserve the upper half of the bar for smart summary when this take is expected to be polished
        let estimatedSeconds = max(0, Date().timeIntervalSince(pressedAt))
        let likelyPolish = Pref.shouldPolishLocally(durationSeconds: estimatedSeconds) || Pref.smartSummaryRemoteActive
        let initialCeiling = likelyPolish ? 0.58 : 0.92
        // Show the progress bar between stopping and the result; recalibrate from the actual length in the stop callback
        phase = .transcribing(ProgressState(started: Date(), expected: 0.5, from: 0, ceiling: initialCeiling))
        recorder.stop { [weak self] result in
            guard let self, gen == self.generation else { return }
            guard result.totalSeconds >= 0.3 else {
                self.resetBackgroundSegments()
                self.composer.discard()
                if result.totalSeconds == 0 {
                    self.fail(String(localized: "Microphone sent no audio"))
                } else {
                    self.phase = .idle
                }
                return
            }
            let useChunked = result.hadBackgroundSegments && !self.bgFailed
            if useChunked, let tailWav = result.tailWav {
                self.enqueueBackgroundSegment(tailWav, gen: gen)
            }
            let plan: PolishPlan
            if Pref.smartSummaryLocalActive {
                plan = Pref.shouldPolishLocally(durationSeconds: result.totalSeconds) ? .local : .none
            } else if Pref.smartSummaryRemoteActive {
                plan = .remote(server: Pref.server, token: Pref.token)
            } else {
                plan = .none
            }
            let ceiling: Double = switch plan {
            case .none: 0.92
            case .local, .remote: 0.58
            }
            // Calibrate progress from only the remaining tail audio when earlier segments ran in the background
            let pendingSeconds = useChunked ? max(result.tailSeconds, 0.5) : result.totalSeconds
            let expected = 0.12 + 0.055 * pendingSeconds + (Pref.connectionMode == .remote ? 0.12 : 0)
            let now = Date()
            let currentFrom: Double
            if case .transcribing(let prev) = self.phase {
                currentFrom = prev.fraction(at: now)
            } else {
                currentFrom = 0
            }
            self.phase = .transcribing(ProgressState(started: now, expected: expected, from: currentFrom, ceiling: ceiling))
            self.transcribeTask?.cancel()
            self.transcribeTask = Task {
                await self.transcribe(result, useChunked: useChunked, plan: plan, gen: gen)
            }
        }
    }

    private func transcribe(_ result: Recorder.StopResult, useChunked: Bool, plan: PolishPlan, gen: Int) async {
        do {
            let raw: String
            if useChunked {
                // Wait for any in-flight background segments (plus the tail just queued) to finish in order
                while let worker = bgWorkerTask {
                    await worker.value
                }
                guard gen == generation else { return }
                if !bgFailed {
                    let merged = Self.joinSegments(bgTranscripts)
                    resetBackgroundSegments()
                    raw = merged
                } else {
                    // Any background chunk failed: fall back transparently to full-audio transcription
                    resetBackgroundSegments()
                    raw = try await Transcriber.transcribe(wav: result.fullWav, server: Pref.server, token: Pref.token)
                }
            } else {
                resetBackgroundSegments()
                raw = try await Transcriber.transcribe(wav: result.fullWav, server: Pref.server, token: Pref.token)
            }
            guard gen == generation else { return }
            let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty else {
                composer.discard()
                phase = .idle
                return
            }
            let text: String
            switch plan {
            case .local:
                // Continue the same progress bar from the exact ASR handoff point; fall back to raw speech +
                // local punctuation on any gateway error so dictated words are never lost
                let now = Date()
                let handoff: Double
                if case .transcribing(let prev) = phase {
                    handoff = prev.fraction(at: now)
                } else {
                    handoff = 0.5
                }
                phase = .polishing(ProgressState(started: now, expected: 0.9, from: handoff, ceiling: 0.92))
                do {
                    let polished = try await TextPolisher.polishWithFallback(trimmed)
                    guard gen == generation else { return }
                    text = polished
                } catch {
                    guard gen == generation else { return }
                    text = Punctuation.apply(trimmed, mode: Pref.punctuationMode)
                }
            case .remote(let server, let token):
                // If cached remote status already tells us polishing is off or the take is below the remote
                // threshold, skip the /v1/polish round trip altogether
                if let cached = await TextPolisher.cachedRemoteStatus(for: server),
                   (!cached.enabled || !cached.configured ||
                    (cached.minSeconds > 0 && result.totalSeconds < Double(cached.minSeconds))) {
                    text = Punctuation.apply(trimmed, mode: Pref.punctuationMode)
                } else {
                    let now = Date()
                    let handoff: Double
                    if case .transcribing(let prev) = phase {
                        handoff = prev.fraction(at: now)
                    } else {
                        handoff = 0.5
                    }
                    phase = .polishing(ProgressState(started: now, expected: 0.9, from: handoff, ceiling: 0.92))
                    do {
                        let out = try await TextPolisher.polishRemote(trimmed, duration: result.totalSeconds,
                                                                      server: server, token: token)
                        guard gen == generation else { return }
                        if out.polished && !out.text.isEmpty {
                            text = out.text
                        } else {
                            text = Punctuation.apply(trimmed, mode: Pref.punctuationMode)
                        }
                    } catch {
                        guard gen == generation else { return }
                        text = Punctuation.apply(trimmed, mode: Pref.punctuationMode)
                    }
                }
            case .none:
                text = Punctuation.apply(trimmed, mode: Pref.punctuationMode)
            }
            guard !text.isEmpty else {
                composer.discard()
                phase = .idle
                return
            }
            lastText = text
            // Copy to the clipboard first: if it never gets inserted, or the wait for a click is cancelled, the text survives
            if UserDefaults.standard.bool(forKey: Pref.copyToClipboard) { TextInserter.copy(text) }
            deliver(text, gen: gen)
        } catch {
            guard gen == generation else { return }
            composer.discard()
            fail(error.localizedDescription)
        }
    }

    /// Insert the final text: replace the inline preview in place if there is one; paste if focus is in a text
    /// field (or can't be determined); if focus is clearly not in a text field, wait for the user to click one
    private func deliver(_ text: String, gen: Int) {
        switch composer.commit(text) {
        case .inserted:
            finishWithDone()
            return
        case .clipboard:
            TextInserter.copy(text)
            show(.notice(String(localized: "Copied to clipboard")), for: 2)
            return
        case .paste: break
        }
        if composer.focusKind() != .notEditable {
            TextInserter.insert(text)
            finishWithDone()
            return
        }
        pendingText = text
        phase = .pending
        pendingTask?.cancel()
        pendingTask = Task { [weak self] in
            let deadline = Date().addingTimeInterval(self?.pendingTimeout ?? 60)
            while Date() < deadline {
                try? await Task.sleep(nanoseconds: 250_000_000)
                guard let self, !Task.isCancelled, gen == self.generation, self.phase == .pending else { return }
                // Insert once focus leaves a place that is clearly not a text field; clicking into a field whose
                // type can't be determined (e.g. WeChat) counts too
                if self.composer.focusKind() != .notEditable {
                    // Wait for this click's mouse-up before pasting
                    try? await Task.sleep(nanoseconds: 150_000_000)
                    guard gen == self.generation, self.phase == .pending else { return }
                    TextInserter.insert(text)
                    self.pendingText = ""
                    self.finishWithDone()
                    return
                }
            }
            guard let self, gen == self.generation, self.phase == .pending else { return }
            self.copyPendingToClipboard()
            self.show(.notice(String(localized: "Copied to clipboard")), for: 2)
        }
    }

    private func copyPendingToClipboard() {
        guard !pendingText.isEmpty else { return }
        TextInserter.copy(pendingText)
        pendingText = ""
    }

    private func finishWithDone() {
        // Coming straight from transcribing or polishing, continue filling from the bar's current position;
        // coming from the click wait, the bar isn't on screen, so show it full
        let now = Date()
        switch phase {
        case .transcribing(let progress), .polishing(let progress):
            show(.done(from: progress.fraction(at: now), finished: now), for: 0.35)
        default:
            show(.done(from: 1, finished: .distantPast), for: 0.35)
        }
    }

    private func cancel(withError error: String? = nil) {
        generation += 1
        microphoneStartTask?.cancel()
        previewTask?.cancel()
        transcribeTask?.cancel()
        pendingTask?.cancel()
        resetBackgroundSegments()
        pendingText = ""
        recorder.cancel(resetSession: error != nil)
        composer.discard()
        if let error {
            fail(error)
        } else {
            phase = .idle
        }
    }

    private func fail(_ message: String) {
        previewTask?.cancel()
        show(.failed(message), for: 2)
    }

    /// Show a transient state, then return to idle automatically
    private func show(_ p: Phase, for seconds: TimeInterval) {
        phase = p
        dismissTimer?.invalidate()
        dismissTimer = Timer.scheduledTimer(withTimeInterval: seconds, repeats: false) { [weak self] _ in
            Task { @MainActor in
                guard let self, self.phase == p else { return }
                self.phase = .idle
            }
        }
    }
}
