import ApplicationServices
import AVFoundation
import Combine
import ServiceManagement
import SwiftUI

/// Settings window: a segmented control at the top switches between the General, Shortcut, Dictation, Polish
/// and Server pages. Default window size fits every page in common states; the form scrolls when taller content
/// is expanded (such as the prompt editor or extra sharing rows).
struct SettingsView: View {
    static let defaultSize = NSSize(width: 480, height: 596)

    @ObservedObject var controller: Controller
    @ObservedObject var server: LocalServer
    @ObservedObject var updater: Updater

    @AppStorage(Pref.triggerKey) private var triggerKey = TriggerShortcut.defaultShortcut.rawValue
    @AppStorage(Pref.tapToToggle) private var tapToToggle = false
    @AppStorage(Pref.microphoneUID) private var microphoneUID = ""
    @AppStorage(Pref.punctuation) private var punctuation = PunctuationMode.dropTrailing.rawValue
    @AppStorage(Pref.livePreview) private var livePreview = true
    @AppStorage(Pref.micAlwaysOn) private var micAlwaysOn = false
    @AppStorage(Pref.copyToClipboard) private var copyToClipboard = true
    @AppStorage(Pref.connection) private var connection = ConnectionMode.local.rawValue
    @AppStorage(Pref.remoteURL) private var remoteURL = ""
    @AppStorage(Pref.remoteToken) private var remoteToken = ""
    @AppStorage(Pref.model) private var model = SpeechModel.accurate.rawValue
    @AppStorage(Pref.shareServer) private var shareServer = false
    @AppStorage(Pref.shareToken) private var shareToken = ""
    @AppStorage(Pref.serverPort) private var serverPort = Pref.defaultPort
    @AppStorage(Pref.smartSummaryEnabled) private var smartSummaryEnabled = false
    @AppStorage(Pref.smartSummaryMode) private var smartSummaryMode = PolishMode.local.rawValue
    @AppStorage(Pref.smartSummaryURL) private var smartSummaryURL = ""
    @AppStorage(Pref.smartSummaryAPIKey) private var smartSummaryAPIKey = ""
    @AppStorage(Pref.smartSummaryModel) private var smartSummaryModel = ""
    @AppStorage(Pref.smartSummaryPrompt) private var smartSummaryPrompt = ""
    @AppStorage(Pref.smartSummaryFastURL) private var smartSummaryFastURL = ""
    @AppStorage(Pref.smartSummaryFastAPIKey) private var smartSummaryFastAPIKey = ""
    @AppStorage(Pref.smartSummaryFastModel) private var smartSummaryFastModel = ""
    @AppStorage(Pref.smartSummaryFastRequireLoaded) private var smartSummaryFastRequireLoaded = true
    @AppStorage(Pref.smartSummaryMinSeconds) private var smartSummaryMinSeconds = 5

    @State private var devices: [AudioInputDevice] = []
    @State private var accessibility = AXIsProcessTrusted()
    @State private var microphone = AVCaptureDevice.authorizationStatus(for: .audio)
    @State private var service: Transcriber.Status?
    @State private var launchAtLogin = SMAppService.mainApp.status == .enabled
    @State private var tab = SettingsTab.general
    @State private var addresses: [String] = []
    @State private var showFastGateway = false
    @State private var showPromptEditor = false
    @State private var promptDraft = ""
    @State private var polishTest: PolishTestState = .idle
    @State private var polishTestTask: Task<Void, Never>?
    @State private var fastTest: PolishTestState = .idle
    @State private var fastTestTask: Task<Void, Never>?
    @State private var remotePolish: TextPolisher.RemoteStatusResult?
    @State private var remoteTest: PolishTestState = .idle
    @State private var remoteTestTask: Task<Void, Never>?
    @State private var capturingShortcut = false
    @State private var capturePreview: String?
    @State private var captureNotice: String?

    private let poll = Timer.publish(every: 2, on: .main, in: .common).autoconnect()

    var body: some View {
        VStack(spacing: 0) {
            Picker("", selection: $tab) {
                ForEach(SettingsTab.allCases) { Text($0.title).tag($0) }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .fixedSize()
            .padding(.top, 14)

            Form {
                switch tab {
                case .general: generalPage
                case .hotkey: hotkeyPage
                case .recording: recordingPage
                case .polish: polishPage
                case .service: servicePage
                }
            }
            .formStyle(.grouped)
            .scrollIndicators(.automatic)
        }
        // Keep width fixed so the tab bar stays steady across pages, while allowing vertical resize and scrolling
        .frame(minWidth: Self.defaultSize.width, idealWidth: Self.defaultSize.width, maxWidth: Self.defaultSize.width,
               minHeight: 460, idealHeight: Self.defaultSize.height, maxHeight: 860, alignment: .top)
        .task {
            promptDraft = smartSummaryPrompt.isEmpty ? TextPolisher.defaultPrompt : smartSummaryPrompt
            devices = Recorder.inputDevices()
            await refresh()
        }
        .onDisappear {
            stopShortcutCapture()
            polishTestTask?.cancel()
            fastTestTask?.cancel()
            remoteTestTask?.cancel()
        }
        .onChange(of: tab) { _, next in
            if next != .hotkey { stopShortcutCapture() }
            if next == .polish && smartSummaryMode == PolishMode.remote.rawValue {
                Task { await refreshRemotePolish() }
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didResignActiveNotification)) { _ in
            stopShortcutCapture()
        }
        .onReceive(poll) { _ in Task { await refresh() } }
    }

    /// General: permission and service status, launch at login, last transcription
    @ViewBuilder private var generalPage: some View {
        Section("Status") {
            status(String(localized: "Accessibility"), ok: accessibility,
                   hint: String(localized: "Used to detect the shortcut and paste text")) {
                open("x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")
            }
            status(String(localized: "Microphone"), ok: microphone == .authorized, hint: String(localized: "Used for recording")) {
                if microphone == .notDetermined {
                    AVCaptureDevice.requestAccess(for: .audio) { _ in }
                } else {
                    open("x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone")
                }
            }
            status(String(localized: "Transcription service"), ok: service?.canTranscribe == true, hint: serviceHint, action: nil)
        }

        Section {
            Toggle("Launch at login", isOn: $launchAtLogin)
                .onChange(of: launchAtLogin) { _, on in
                    do {
                        if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
                    } catch {
                        launchAtLogin = SMAppService.mainApp.status == .enabled
                    }
                }
            if Updater.isAvailable {
                Toggle("Update automatically", isOn: Binding(get: { updater.automatic }, set: { updater.automatic = $0 }))
            }
        }

        if !controller.lastText.isEmpty {
            Section("Last transcription") {
                // Two lines at most, so the page still fits without scrolling
                Text(controller.lastText)
                    .lineLimit(2)
                    .textSelection(.enabled)
            }
        }
    }

    @ViewBuilder private var hotkeyPage: some View {
        let current = TriggerShortcut.decode(triggerKey)
        Section {
            HStack(spacing: 10) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Hold to talk")
                    Text("Click to record a key or combination")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }
                Spacer(minLength: 8)
                HStack(spacing: 6) {
                    Button {
                        if capturingShortcut {
                            stopShortcutCapture()
                        } else {
                            startShortcutCapture()
                        }
                    } label: {
                        Text(shortcutRecorderLabel(current: current))
                            .font(.callout.weight(.medium))
                            .lineLimit(1)
                            .padding(.horizontal, 12)
                            .padding(.vertical, 5)
                            .frame(minWidth: 112)
                            .background(
                                RoundedRectangle(cornerRadius: 6, style: .continuous)
                                    .fill(capturingShortcut ? Color.accentColor.opacity(0.14) : Color.primary.opacity(0.06))
                            )
                            .overlay(
                                RoundedRectangle(cornerRadius: 6, style: .continuous)
                                    .strokeBorder(capturingShortcut ? Color.accentColor : Color.primary.opacity(0.16),
                                                  lineWidth: capturingShortcut ? 1.5 : 1)
                            )
                    }
                    .buttonStyle(.plain)

                    if capturingShortcut {
                        Button {
                            stopShortcutCapture()
                        } label: {
                            Image(systemName: "xmark.circle.fill")
                                .foregroundStyle(.secondary)
                        }
                        .buttonStyle(.plain)
                        .help(String(localized: "Cancel"))
                    } else if current != .defaultShortcut {
                        Button {
                            triggerKey = TriggerShortcut.defaultShortcut.rawValue
                            captureNotice = nil
                        } label: {
                            Image(systemName: "arrow.counterclockwise")
                                .font(.callout)
                                .foregroundStyle(.secondary)
                        }
                        .buttonStyle(.plain)
                        .help(String(localized: "Reset to Right ⌥"))
                    }
                }
            }
            Toggle(isOn: $tapToToggle) {
                Text("Tap for hands-free")
                Text("Tap to start, tap again to finish, Esc to cancel").lineLimit(1)
            }
        } footer: {
            if let notice = captureNotice {
                Text(notice)
                    .font(.caption)
                    .foregroundStyle(.orange)
                    .frame(maxWidth: .infinity, alignment: .leading)
            } else if capturingShortcut {
                footnote(String(localized: "Press a modifier key, a function key (such as F5), or a key combination. Press Esc to cancel."))
            } else if current.isModifierOnly {
                footnote(String(localized: "Pressing another key while holding cancels, as it's likely a shortcut"))
            } else if current.isDictationKey {
                footnote(String(localized: "Takes over the F5 Dictation key so macOS Dictation won't open"))
            } else {
                footnote(String(localized: "Intercepted globally while active so the frontmost app won't receive it"))
            }
        }
    }

    private func shortcutRecorderLabel(current: TriggerShortcut) -> String {
        guard capturingShortcut else { return current.title }
        if let preview = capturePreview, !preview.isEmpty {
            return "\(preview)…"
        }
        return String(localized: "Press shortcut…")
    }

    private func startShortcutCapture() {
        captureNotice = nil
        capturePreview = nil
        let started = controller.beginShortcutCapture(
            onPreview: { preview in
                capturePreview = preview
                if preview != nil { captureNotice = nil }
            },
            onReject: { message in
                captureNotice = message
            },
            onFinish: { result in
                capturingShortcut = false
                capturePreview = nil
                if case .captured(let shortcut) = result {
                    triggerKey = shortcut.rawValue
                    captureNotice = nil
                }
            }
        )
        if started {
            capturingShortcut = true
        } else {
            captureNotice = String(localized: "Grant Accessibility permission in General first to record shortcuts")
        }
    }

    private func stopShortcutCapture() {
        guard capturingShortcut else { return }
        capturingShortcut = false
        capturePreview = nil
        controller.cancelShortcutCapture()
    }

    @ViewBuilder private var recordingPage: some View {
        Section {
            Picker(selection: $microphoneUID) {
                Text("Automatic").tag("")
                ForEach(devices) { Text($0.name).tag($0.uid) }
            } label: {
                Text("Microphone")
                Text("Default microphone for dictation").lineLimit(1)
            }
            .onChange(of: microphoneUID) { controller.applyMicSettings() }
            Toggle(isOn: $micAlwaysOn) {
                Text("Keep microphone on")
                Text("Catches the first word; the mic indicator stays on").lineLimit(1)
            }
            .onChange(of: micAlwaysOn) { controller.applyMicSettings() }
        }
        Section {
            Toggle(isOn: $livePreview) {
                Text("Live preview")
                if livePreview && service == .ready(hasPreview: false) {
                    Text("Server has no preview model. Text appears on release.")
                } else {
                    Text("Shows a draft in supported text fields while speaking")
                }
            }
            Picker(selection: $punctuation) {
                ForEach(PunctuationMode.allCases) { Text($0.title).tag($0.rawValue) }
            } label: {
                Text("Punctuation")
                if smartSummaryEnabled {
                    if smartSummaryMode == PolishMode.remote.rawValue {
                        Text("Used when remote summary skips or falls back").lineLimit(1)
                    } else if smartSummaryMinSeconds > 0 {
                        Text("Used for recordings under \(smartSummaryMinSeconds) s").lineLimit(1)
                    } else {
                        Text("Handled by Smart Summary while enabled").lineLimit(1)
                    }
                }
            }
            .disabled(smartSummaryEnabled && smartSummaryMode == PolishMode.local.rawValue && smartSummaryMinSeconds == 0)
            Toggle(isOn: $copyToClipboard) {
                Text("Keep result on clipboard")
                Text("In case pasting fails or you cancel").lineLimit(1)
            }
        }
    }

    @ViewBuilder private var polishPage: some View {
        Section {
            Toggle(isOn: $smartSummaryEnabled) {
                Text("Smart summary")
                Text("Clean up filler words, self-corrections, and formatting").lineLimit(1)
            }
            .onChange(of: smartSummaryEnabled) { Pref.syncPolishConfigToDisk() }

            Picker("Processing", selection: $smartSummaryMode) {
                ForEach(PolishMode.allCases) { Text($0.title).tag($0.rawValue) }
            }
            .pickerStyle(.segmented)
            .onChange(of: smartSummaryMode) { _, mode in
                Pref.syncPolishConfigToDisk()
                resetRemoteTestIfNeeded()
                if mode == PolishMode.remote.rawValue {
                    Task { await refreshRemotePolish() }
                }
            }

            if smartSummaryMode == PolishMode.local.rawValue {
                HStack(spacing: 10) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Minimum duration")
                        Text(smartSummaryMinSeconds > 0
                             ? String(localized: "Shorter recordings skip summary for faster output")
                             : String(localized: "Summarize every recording regardless of length"))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                    }
                    Spacer(minLength: 8)
                    Text(smartSummaryMinSeconds > 0
                         ? String(localized: "\(smartSummaryMinSeconds) s")
                         : String(localized: "Always"))
                        .font(.callout.monospacedDigit())
                        .foregroundStyle(smartSummaryEnabled ? .primary : .secondary)
                    Stepper("", value: $smartSummaryMinSeconds, in: 0...30)
                        .labelsHidden()
                        .onChange(of: smartSummaryMinSeconds) { Pref.syncPolishConfigToDisk() }
                }
                .disabled(!smartSummaryEnabled)
            }
        }

        if smartSummaryMode == PolishMode.remote.rawValue {
            remotePolishSection
        } else {
            Section {
                TextField("Gateway URL", text: $smartSummaryURL, prompt: Text(verbatim: "https://api.openai.com/v1"))
                    .onChange(of: smartSummaryURL) {
                        resetPolishTestIfNeeded()
                        Pref.syncPolishConfigToDisk()
                    }
                SecureField("API Key", text: $smartSummaryAPIKey, prompt: Text(verbatim: "sk-…"))
                    .onChange(of: smartSummaryAPIKey) {
                        resetPolishTestIfNeeded()
                        Pref.syncPolishConfigToDisk()
                    }
                TextField("Model", text: $smartSummaryModel, prompt: Text(verbatim: "gpt-4.1-mini"))
                    .onChange(of: smartSummaryModel) {
                        resetPolishTestIfNeeded()
                        Pref.syncPolishConfigToDisk()
                    }
                polishTestRow
            } footer: {
                footnote(String(localized: "OpenAI-compatible /chat/completions, non-thinking by default. Falls back to raw text on error."))
            }

            Section {
                collapsibleSectionHeader("Fast local gateway",
                                         summary: fastGatewaySummary,
                                         badge: isFastGatewayConfigured,
                                         isExpanded: $showFastGateway)
                if showFastGateway {
                    TextField("Gateway URL", text: $smartSummaryFastURL, prompt: Text(verbatim: "http://gpu-host:30000/v1"))
                        .onChange(of: smartSummaryFastURL) {
                            resetFastTestIfNeeded()
                            Pref.syncPolishConfigToDisk()
                        }
                    SecureField("API Key", text: $smartSummaryFastAPIKey, prompt: Text("Optional"))
                        .onChange(of: smartSummaryFastAPIKey) {
                            resetFastTestIfNeeded()
                            Pref.syncPolishConfigToDisk()
                        }
                    TextField("Model", text: $smartSummaryFastModel, prompt: Text(verbatim: "Qwen4-35B-A3B"))
                        .onChange(of: smartSummaryFastModel) {
                            resetFastTestIfNeeded()
                            Pref.syncPolishConfigToDisk()
                        }
                    Toggle(isOn: $smartSummaryFastRequireLoaded) {
                        Text("Only when model is already loaded")
                        Text("Skip if the model isn't in memory, so it won't hijack the GPU").lineLimit(1)
                    }
                    .onChange(of: smartSummaryFastRequireLoaded) {
                        resetFastTestIfNeeded()
                        Pref.syncPolishConfigToDisk()
                    }
                    fastPolishTestRow
                }
            } footer: {
                if showFastGateway {
                    footnote(String(localized: "Tried first over LAN; automatically falls back to the main gateway if unreachable or unloaded."))
                }
            }

            Section {
                collapsibleSectionHeader("System prompt",
                                         summary: isDefaultPrompt ? String(localized: "Default") : String(localized: "Custom"),
                                         badge: !isDefaultPrompt,
                                         isExpanded: $showPromptEditor)
                if showPromptEditor {
                    TextEditor(text: $promptDraft)
                        .font(.system(size: 12))
                        .lineSpacing(3.5)
                        .scrollContentBackground(.hidden)
                        .padding(.leading, 6)
                        .padding(.trailing, 2)
                        .padding(.vertical, 6)
                        .frame(height: 204)
                        .background(Color(nsColor: .textBackgroundColor).opacity(0.45),
                                    in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous)
                            .strokeBorder(Color(nsColor: .separatorColor).opacity(0.6), lineWidth: 0.5))
                        .padding(.vertical, 2)
                        .onChange(of: promptDraft) { _, value in
                            let trimmed = value.trimmingCharacters(in: .whitespacesAndNewlines)
                            if trimmed.isEmpty || trimmed == TextPolisher.defaultPrompt {
                                smartSummaryPrompt = ""
                            } else {
                                smartSummaryPrompt = value
                            }
                            Pref.syncPolishConfigToDisk()
                        }
                    HStack(spacing: 10) {
                        VStack(alignment: .leading, spacing: 2) {
                            Text(isDefaultPrompt
                                 ? String(localized: "Using default prompt")
                                 : String(localized: "Using custom prompt"))
                            Text("Concise prompt optimized for fast models")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                                .lineLimit(1)
                        }
                        Spacer()
                        Button("Reset to Default") {
                            smartSummaryPrompt = ""
                            promptDraft = TextPolisher.defaultPrompt
                            Pref.syncPolishConfigToDisk()
                        }
                        .disabled(isDefaultPrompt)
                    }
                }
            }
        }
    }

    /// Read-only status card shown when polishing is delegated to the remote Sottovoce server.
    @ViewBuilder private var remotePolishSection: some View {
        if connection != ConnectionMode.remote.rawValue || Pref.server.isEmpty {
            Section {
                status(String(localized: "No remote server connected"), ok: false,
                       hint: String(localized: "Switch Connection to Remote in Settings › Server to delegate summary"),
                       button: "Open Server") {
                    tab = .service
                }
            } footer: {
                footnote(String(localized: "Reuses the server address and token configured in Settings › Server"))
            }
        } else {
            Section {
                remotePolishStatusRow
                if case .ready(let info) = remotePolish {
                    LabeledContent("Model") {
                        Text(info.model.isEmpty ? String(localized: "Off") : info.model)
                            .foregroundStyle(info.model.isEmpty ? .secondary : .primary)
                            .lineLimit(1)
                    }
                    if !info.fastModel.isEmpty {
                        LabeledContent("Fast local gateway") {
                            Text(info.fastModel)
                                .font(.caption)
                                .foregroundStyle(.secondary)
                                .lineLimit(1)
                                .padding(.horizontal, 7)
                                .padding(.vertical, 2)
                                .background(.quaternary, in: Capsule())
                        }
                    }
                    LabeledContent("Minimum duration") {
                        Text(info.minSeconds > 0
                             ? String(localized: "\(info.minSeconds) s")
                             : String(localized: "Always"))
                            .font(.callout.monospacedDigit())
                            .foregroundStyle(.secondary)
                    }
                    LabeledContent("System prompt") {
                        Text(info.customPrompt ? String(localized: "Custom") : String(localized: "Default"))
                            .foregroundStyle(.secondary)
                    }
                    if info.configured {
                        remotePolishTestRow
                    }
                }
            } footer: {
                footnote(String(localized: "Managed by the remote server; turning off Smart Summary here skips polishing on this Mac."))
            }
        }
    }

    @ViewBuilder private var remotePolishStatusRow: some View {
        switch remotePolish {
        case nil:
            HStack(spacing: 10) {
                ProgressView().controlSize(.small)
                VStack(alignment: .leading, spacing: 2) {
                    Text("Checking remote summary…")
                    Text(verbatim: Pref.server).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            }
        case .ready(let info) where info.enabled && info.configured:
            status(String(localized: "Managed by remote server"), ok: true, hint: Pref.server, action: nil)
        case .ready(let info) where !info.enabled:
            HStack(spacing: 10) {
                Image(systemName: "moon.zzz.fill").foregroundStyle(.secondary)
                VStack(alignment: .leading, spacing: 2) {
                    Text("Disabled on remote server")
                    Text(verbatim: Pref.server).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            }
        case .ready:
            status(String(localized: "Not configured on remote server"), ok: false, hint: Pref.server, action: nil)
        case .unsupported:
            status(String(localized: "Remote server does not support polishing"), ok: false,
                   hint: String(localized: "Update Sottovoce on the remote Mac to enable remote summary"),
                   action: nil)
        case .unauthorized:
            status(String(localized: "Invalid token"), ok: false, hint: Pref.server, action: nil)
        case .unreachable:
            status(String(localized: "Can't reach the remote polish service"), ok: false, hint: Pref.server, action: nil)
        }
    }

    @ViewBuilder private var remotePolishTestRow: some View {
        HStack(spacing: 10) {
            switch remoteTest {
            case .idle:
                VStack(alignment: .leading) {
                    Text("Connection test")
                    Text("Test polishing through the remote server")
                        .font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            case .testing:
                ProgressView().controlSize(.small)
                VStack(alignment: .leading) {
                    Text("Testing remote summary…")
                    Text(verbatim: Pref.server).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            case .ok(let ms, let via, let sample):
                Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                VStack(alignment: .leading) {
                    if let via {
                        Text("Connected (\(ms) ms · \(via))")
                    } else {
                        Text("Connected (\(ms) ms)")
                    }
                    Text(verbatim: sample).font(.caption).foregroundStyle(.secondary).lineLimit(1).help(sample)
                }
            case .standby(let hint):
                Image(systemName: "moon.zzz.fill").foregroundStyle(.secondary)
                VStack(alignment: .leading) {
                    Text("Model not currently loaded")
                    Text(hint).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            case .failed(let message):
                Image(systemName: "exclamationmark.circle.fill").foregroundStyle(.orange)
                VStack(alignment: .leading) {
                    Text("Test failed")
                    Text(verbatim: message).font(.caption).foregroundStyle(.secondary).lineLimit(1).help(message)
                }
            }
            Spacer()
            Button("Test") { runRemotePolishTest() }
                .disabled(remoteTest == .testing)
        }
    }

    /// Standard grouped-form header row for expandable sections; placing child rows as direct Section
    /// siblings instead of inside a DisclosureGroup keeps native row dividers, spacing, and alignment.
    private func collapsibleSectionHeader(_ title: LocalizedStringKey, summary: String,
                                          badge: Bool, isExpanded: Binding<Bool>) -> some View {
        Button {
            withAnimation(.easeInOut(duration: 0.16)) {
                isExpanded.wrappedValue.toggle()
            }
        } label: {
            HStack(spacing: 8) {
                Text(title)
                    .foregroundStyle(.primary)
                Spacer()
                if badge {
                    Text(summary)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                        .padding(.horizontal, 7)
                        .padding(.vertical, 2)
                        .background(.quaternary, in: Capsule())
                } else {
                    Text(summary)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }
                Image(systemName: "chevron.right")
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(.tertiary)
                    .rotationEffect(.degrees(isExpanded.wrappedValue ? 90 : 0))
                    .frame(width: 12)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    private var isDefaultPrompt: Bool {
        let trimmed = smartSummaryPrompt.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty || trimmed == TextPolisher.defaultPrompt
    }

    private var isFastGatewayConfigured: Bool {
        let url = smartSummaryFastURL.trimmingCharacters(in: .whitespacesAndNewlines)
        let model = smartSummaryFastModel.trimmingCharacters(in: .whitespacesAndNewlines)
        return !url.isEmpty && !model.isEmpty
    }

    private var fastGatewaySummary: String {
        isFastGatewayConfigured
            ? smartSummaryFastModel.trimmingCharacters(in: .whitespacesAndNewlines)
            : String(localized: "Off")
    }

    @ViewBuilder private var polishTestRow: some View {
        HStack(spacing: 10) {
            switch polishTest {
            case .idle:
                if smartSummaryEnabled && !Pref.smartSummaryActive {
                    Image(systemName: "exclamationmark.circle.fill").foregroundStyle(.orange)
                    VStack(alignment: .leading) {
                        Text("Incomplete configuration")
                        Text("Enter the gateway URL and model name to enable")
                            .font(.caption).foregroundStyle(.secondary).lineLimit(1)
                    }
                } else {
                    VStack(alignment: .leading) {
                        Text("Connection test")
                        Text("Non-thinking mode (reasoning_effort: none)")
                            .font(.caption).foregroundStyle(.secondary).lineLimit(1)
                    }
                }
            case .testing:
                ProgressView().controlSize(.small)
                VStack(alignment: .leading) {
                    Text("Testing gateway…")
                    Text(verbatim: smartSummaryModel).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            case .ok(let ms, _, let sample):
                Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                VStack(alignment: .leading) {
                    Text("Connected (\(ms) ms)")
                    Text(verbatim: sample).font(.caption).foregroundStyle(.secondary).lineLimit(1).help(sample)
                }
            case .failed(let message):
                Image(systemName: "exclamationmark.circle.fill").foregroundStyle(.orange)
                VStack(alignment: .leading) {
                    Text("Test failed")
                    Text(verbatim: message).font(.caption).foregroundStyle(.secondary).lineLimit(1).help(message)
                }
            case .standby(let hint):
                Image(systemName: "moon.zzz.fill").foregroundStyle(.secondary)
                VStack(alignment: .leading) {
                    Text("Model not currently loaded")
                    Text(hint).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            }
            Spacer()
            Button("Test") { runPolishTest() }
                .disabled(polishTest == .testing ||
                          smartSummaryURL.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ||
                          smartSummaryModel.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
        }
    }

    @ViewBuilder private var fastPolishTestRow: some View {
        HStack(spacing: 10) {
            switch fastTest {
            case .idle:
                VStack(alignment: .leading) {
                    Text("Connection test")
                    Text("Check fast local gateway")
                        .font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            case .testing:
                ProgressView().controlSize(.small)
                VStack(alignment: .leading) {
                    Text("Testing gateway…")
                    Text(verbatim: smartSummaryFastModel).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            case .ok(let ms, _, let sample):
                Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                VStack(alignment: .leading) {
                    Text("Connected (\(ms) ms)")
                    Text(verbatim: sample).font(.caption).foregroundStyle(.secondary).lineLimit(1).help(sample)
                }
            case .standby(let hint):
                Image(systemName: "moon.zzz.fill").foregroundStyle(.secondary)
                VStack(alignment: .leading) {
                    Text("Model not currently loaded")
                    Text(hint).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            case .failed(let message):
                Image(systemName: "exclamationmark.circle.fill").foregroundStyle(.orange)
                VStack(alignment: .leading) {
                    Text("Test failed")
                    Text(verbatim: message).font(.caption).foregroundStyle(.secondary).lineLimit(1).help(message)
                }
            }
            Spacer()
            Button("Test") { runFastPolishTest() }
                .disabled(fastTest == .testing ||
                          smartSummaryFastURL.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ||
                          smartSummaryFastModel.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
        }
    }

    private func resetPolishTestIfNeeded() {
        if polishTest != .idle {
            polishTestTask?.cancel()
            polishTest = .idle
        }
    }

    private func resetFastTestIfNeeded() {
        if fastTest != .idle {
            fastTestTask?.cancel()
            fastTest = .idle
        }
    }

    private func resetRemoteTestIfNeeded() {
        if remoteTest != .idle {
            remoteTestTask?.cancel()
            remoteTest = .idle
        }
    }

    private func runPolishTest() {
        polishTestTask?.cancel()
        let config = Pref.smartSummaryConfig
        polishTest = .testing
        polishTestTask = Task {
            let started = Date()
            do {
                let result = try await TextPolisher.polish(TextPolisher.testSample, config: config)
                guard !Task.isCancelled else { return }
                let ms = max(1, Int(Date().timeIntervalSince(started) * 1000))
                polishTest = .ok(ms: ms, via: nil, sample: result.isEmpty ? String(localized: "(empty output)") : result)
            } catch is CancellationError {
                return
            } catch {
                guard !Task.isCancelled else { return }
                polishTest = .failed(error.localizedDescription)
            }
        }
    }

    private func runFastPolishTest() {
        fastTestTask?.cancel()
        guard let config = Pref.smartSummaryFastConfig else { return }
        let requireLoaded = smartSummaryFastRequireLoaded
        fastTest = .testing
        fastTestTask = Task {
            let probe = await TextPolisher.probeFastGateway(config: config, requireLoaded: requireLoaded, timeout: 1.5)
            guard !Task.isCancelled else { return }
            switch probe {
            case .unreachable:
                fastTest = .failed(String(localized: "Can't reach the summary gateway"))
                return
            case .notLoaded:
                fastTest = .standby(String(localized: "Will fall back to the main gateway"))
                return
            case .ready:
                break
            }
            let started = Date()
            do {
                let result = try await TextPolisher.polish(TextPolisher.testSample, config: config, timeout: 5)
                guard !Task.isCancelled else { return }
                let ms = max(1, Int(Date().timeIntervalSince(started) * 1000))
                fastTest = .ok(ms: ms, via: nil, sample: result.isEmpty ? String(localized: "(empty output)") : result)
            } catch is CancellationError {
                return
            } catch {
                guard !Task.isCancelled else { return }
                fastTest = .failed(error.localizedDescription)
            }
        }
    }

    private func runRemotePolishTest() {
        remoteTestTask?.cancel()
        let server = Pref.server, token = Pref.token
        guard !server.isEmpty else { return }
        remoteTest = .testing
        remoteTestTask = Task {
            let started = Date()
            do {
                let output = try await TextPolisher.polishRemote(TextPolisher.testSample, force: true,
                                                                 server: server, token: token)
                guard !Task.isCancelled else { return }
                let ms = max(1, Int(Date().timeIntervalSince(started) * 1000))
                let viaLabel: String? = switch output.via {
                case "fast": String(localized: "Fast local gateway")
                case "main": String(localized: "Main gateway")
                default: nil
                }
                remoteTest = .ok(ms: ms, via: viaLabel,
                                 sample: output.text.isEmpty ? String(localized: "(empty output)") : output.text)
            } catch is CancellationError {
                return
            } catch {
                guard !Task.isCancelled else { return }
                remoteTest = .failed(error.localizedDescription)
            }
        }
    }

    private func refreshRemotePolish() async {
        guard connection == ConnectionMode.remote.rawValue, !Pref.server.isEmpty else {
            remotePolish = nil
            return
        }
        let next = await TextPolisher.fetchRemoteStatus(server: Pref.server, token: Pref.token)
        if next != remotePolish { remotePolish = next }
    }

    @ViewBuilder private var servicePage: some View {
        Section {
            Picker("Connection", selection: $connection) {
                ForEach(ConnectionMode.allCases) { Text($0.title).tag($0.rawValue) }
            }
            .pickerStyle(.segmented)
            if connection == ConnectionMode.remote.rawValue {
                TextField("Address", text: $remoteURL, prompt: Text("http://mac-mini:8008"))
                    .onChange(of: remoteURL) {
                        remotePolish = nil
                        resetRemoteTestIfNeeded()
                    }
                SecureField("Token", text: $remoteToken, prompt: Text("SOTTOVOCE_TOKEN of the server"))
                    .onChange(of: remoteToken) {
                        remotePolish = nil
                        resetRemoteTestIfNeeded()
                    }
            }
        } footer: {
            footnote(connection == ConnectionMode.remote.rawValue
                     ? String(localized: "Use the server's LAN or Tailscale IP address")
                     : String(localized: "Runs inside Sottovoce; models are kept in ~/.cache/huggingface"))
        }
        .onChange(of: connection) {
            Pref.syncPolishConfigToDisk()
            remotePolish = nil
            resetRemoteTestIfNeeded()
            Task { await refresh() }
        }

        if connection == ConnectionMode.local.rawValue {
            Section {
                Picker("Model", selection: $model) {
                    ForEach(SpeechModel.allCases) { Text($0.title).tag($0.rawValue) }
                }
                // Taken when Return is pressed or the field loses focus; an unusable number is dropped
                TextField("Port", value: Binding(get: { Pref.localPort },
                                                 set: { if Pref.validPort($0) { serverPort = $0 } }),
                          format: .number.grouping(.never), prompt: Text(verbatim: String(Pref.defaultPort)))
                    .multilineTextAlignment(.trailing)
                serverStatus
            }

            Section {
                Toggle(isOn: $shareServer) {
                    Text("Share with other devices")
                    Text("Other Macs on your network or Tailscale can use this one").lineLimit(1)
                }
                .onChange(of: shareServer) { _, on in
                    if on { shareToken = Pref.serverToken }
                }
                if shareServer {
                    // One row per network, styled like the token: the address and a copy button. Tailscale is
                    // recommended because it reaches this Mac from anywhere, the LAN address only on the same network
                    ForEach(shareAddresses, id: \.address) { row in
                        copyableRow(shareURL(row.address)) {
                            HStack(spacing: 6) {
                                Text(row.tailscale ? "Tailscale" : "LAN")
                                if row.tailscale && shareAddresses.count > 1 {
                                    Text("Recommended")
                                        .font(.caption)
                                        .foregroundStyle(.secondary)
                                        .padding(.horizontal, 6)
                                        .padding(.vertical, 1)
                                        .background(.quaternary, in: Capsule())
                                }
                            }
                        }
                    }
                    shareTokenRow
                }
            }
        }
    }

    /// State of the server built into the app: download progress, starting, running, or what went wrong
    @ViewBuilder private var serverStatus: some View {
        switch server.state {
        case .off:
            EmptyView()
        case .needsDownload:
            status(String(localized: "Speech model not downloaded"), ok: false,
                   hint: String(localized: "Downloaded once, then kept on this Mac"),
                   button: "Download \(SpeechModel.downloadSize(Pref.speechModel, preview: server.wantsPreview))") {
                server.approveDownload()
            }
        case .downloading(let done, let total):
            VStack(alignment: .leading, spacing: 6) {
                Text("Downloading models…")
                ProgressView(value: Double(done), total: Double(max(total, 1)))
                Text(total > 0 ? "\(bytes(done)) of \(bytes(total))" : "Preparing…")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        case .downloadFailed(let message):
            status(String(localized: "Download failed"), ok: false, hint: message, button: "Retry") { server.retry() }
        case .starting:
            // Two lines like the other states, so the rows below don't jump while the server restarts
            HStack {
                ProgressView().controlSize(.small)
                VStack(alignment: .leading) {
                    Text("Starting the server…")
                    Text(verbatim: Pref.localServerURL).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            }
        case .running:
            status(String(localized: "Running on this Mac"), ok: true, hint: Pref.localServerURL, action: nil)
        case .external:
            status(String(localized: "Using the server already running on this Mac"), ok: true,
                   hint: String(localized: "Started outside the app; its own model applies"), action: nil)
        case .failed(let message):
            status(String(localized: "The server stopped"), ok: false, hint: message, button: "Restart") { server.retry() }
        }
    }

    private func shareURL(_ address: String) -> String { "http://\(address):\(String(Pref.localPort))" }

    /// The token row only appears once a request from another machine would be accepted with it. The server on the
    /// port may have been started outside the app, and the token this switch would configure is then the wrong one.
    @ViewBuilder private var shareTokenRow: some View {
        switch server.share {
        case .ready(let token, let external):
            copyableRow(token) {
                Text("Token")
            }
            if external {
                footnote(String(localized: "Started outside the app; this is its token"))
            }
        case .checking, .none:
            shareTokenPending
        case .unreachable where !server.serving:
            // Nothing is listening yet, so a failed check is the server still starting, not an address problem
            shareTokenPending
        case .rejected:
            footnote(String(localized: "The server on this port refuses this token"))
        case .unreachable:
            footnote(String(localized: "Can't check the token from this Mac's addresses"))
        }
    }

    /// The first address on the LAN and the first on Tailscale (100.64.0.0/10), Tailscale last
    private var shareAddresses: [(address: String, tailscale: Bool)] {
        func isTailscale(_ ip: String) -> Bool {
            let parts = ip.split(separator: ".").compactMap { Int($0) }
            return parts.count == 4 && parts[0] == 100 && (64...127).contains(parts[1])
        }
        let lan = addresses.first { !isTailscale($0) }.map { (address: $0, tailscale: false) }
        let tailscale = addresses.first(where: isTailscale).map { (address: $0, tailscale: true) }
        return [lan, tailscale].compactMap { $0 }
    }

    /// Single-line row with a fixed label on the left and a copyable value on the right; avoids LabeledContent
    /// stacking long tokens onto two lines and overflowing the form
    private func copyableRow<Label: View>(_ value: String, @ViewBuilder label: () -> Label) -> some View {
        HStack(spacing: 12) {
            label()
                .lineLimit(1)
                .layoutPriority(1)
            Spacer(minLength: 8)
            copyable(value)
        }
    }

    /// A value to hand to another Mac: monospaced, selectable, middle-truncated if long, with a copy button
    private func copyable(_ value: String) -> some View {
        HStack(spacing: 6) {
            Text(verbatim: value)
                .font(.system(.body, design: .monospaced))
                .lineLimit(1)
                .truncationMode(.middle)
                .textSelection(.enabled)
                .help(value)
            Button {
                copy(value)
            } label: {
                Image(systemName: "doc.on.doc")
            }
            .buttonStyle(.borderless)
            .help("Copy")
        }
    }

    private func copy(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
    }

    private func bytes(_ n: Int64) -> String {
        ByteCountFormatter.string(fromByteCount: n, countStyle: .memory)
    }

    /// Shown while the token has not been checked yet, including while this Mac's server is still starting
    private var shareTokenPending: some View {
        LabeledContent("Token") {
            HStack(spacing: 6) {
                ProgressView().controlSize(.small)
                Text("Checking the token…").foregroundStyle(.secondary)
            }
        }
    }

    private func footnote(_ text: String) -> some View {
        Text(text)
            .font(.caption)
            .foregroundStyle(.secondary)
            .lineLimit(1)
            .help(text)
            .frame(maxWidth: .infinity, alignment: .leading)
    }

    private func refresh() async {
        // Listing the CoreAudio devices is most of what a poll costs, and only the Dictation page shows them
        if tab == .recording {
            let found = Recorder.inputDevices()
            if found != devices { devices = found }
        }
        let trusted = AXIsProcessTrusted()
        if trusted != accessibility { accessibility = trusted }
        let micStatus = AVCaptureDevice.authorizationStatus(for: .audio)
        if micStatus != microphone { microphone = micStatus }
        let found = NetworkAddresses.current()
        if found != addresses { addresses = found }
        // The sharing section shows the token only after the server accepts it, but the value has to exist first
        if shareServer && shareToken.isEmpty { shareToken = Pref.serverToken }
        await server.refresh()
        let nextService = Pref.server.isEmpty ? .unreachable : await Transcriber.check(server: Pref.server, token: Pref.token)
        if nextService != service { service = nextService }
        if tab == .polish && smartSummaryMode == PolishMode.remote.rawValue {
            await refreshRemotePolish()
        }
    }

    private var serviceHint: String {
        switch service {
        case nil: return String(localized: "Checking…")
        case .ready where Pref.connectionMode == .local:
            return server.state == .external ? String(localized: "Using the server already running on this Mac") : Pref.server
        case .ready: return Pref.server
        case _ where Pref.connectionMode == .local:
            return localProblem
        case .unauthorized: return String(localized: "Invalid token: \(Pref.server)")
        case .unreachable:
            return Pref.server.isEmpty ? String(localized: "No remote address set") : String(localized: "Can't reach \(Pref.server)")
        }
    }

    /// Why the server on this Mac isn't answering, for the General page
    private var localProblem: String {
        switch server.state {
        case .downloading(let done, let total) where total > 0:
            return String(localized: "Downloading models: \(bytes(done)) of \(bytes(total))")
        case .downloading: return String(localized: "Downloading models…")
        case .needsDownload: return String(localized: "Speech model not downloaded")
        case .downloadFailed(let message): return String(localized: "Download failed: \(message)")
        case .failed(let message): return String(localized: "The server stopped: \(message)")
        default: return String(localized: "Starting the server…")
        }
    }

    private func status(_ title: String, ok: Bool, hint: String, button: LocalizedStringKey = "Grant Access",
                        action: (() -> Void)?) -> some View {
        HStack {
            Image(systemName: ok ? "checkmark.circle.fill" : "exclamationmark.circle.fill")
                .foregroundStyle(ok ? .green : .orange)
            VStack(alignment: .leading) {
                Text(title)
                // Errors can be long: one line here, the whole text on hover
                Text(hint).font(.caption).foregroundStyle(.secondary).lineLimit(1).help(hint)
            }
            Spacer()
            if !ok, let action {
                Button(button, action: action)
            }
        }
    }

    private func open(_ url: String) {
        if let u = URL(string: url) { NSWorkspace.shared.open(u) }
    }
}

private enum PolishTestState: Equatable {
    case idle
    case testing
    case ok(ms: Int, via: String?, sample: String)
    case standby(String)
    case failed(String)
}

private enum SettingsTab: String, CaseIterable, Identifiable {
    case general, hotkey, recording, polish, service

    var id: String { rawValue }

    var title: String {
        switch self {
        case .general: return String(localized: "General")
        case .hotkey: return String(localized: "Shortcut")
        case .recording: return String(localized: "Dictation")
        case .polish: return String(localized: "Polish")
        case .service: return String(localized: "Server")
        }
    }
}
