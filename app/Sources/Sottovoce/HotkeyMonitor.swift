import ApplicationServices
import Foundation

/// Global monitor and interactive recorder for the dictation shortcut, backed by a CGEventTap.
/// Single-modifier triggers are observed passively so regular shortcuts keep working; standalone special/function
/// keys (such as Apple's F5 Dictation key) and modifier+key combos are swallowed so neither macOS Dictation nor
/// the frontmost app sees them. Needs Accessibility permission.
final class HotkeyMonitor {
    enum Event {
        case triggerDown
        case triggerUp
        /// Any key other than the trigger (including other modifiers), used to detect key combos and Esc
        case otherKey(UInt16)
    }

    enum CaptureResult {
        case captured(TriggerShortcut)
        case cancelled
    }

    private final class CaptureSession {
        let onPreview: (String?) -> Void
        let onReject: (String) -> Void
        let onFinish: (CaptureResult) -> Void
        var pressedModifiers: Set<ModifierTrigger> = []
        var singleModifierCandidate: ModifierTrigger?
        var sawMultiModifier = false

        init(
            onPreview: @escaping (String?) -> Void,
            onReject: @escaping (String) -> Void,
            onFinish: @escaping (CaptureResult) -> Void
        ) {
            self.onPreview = onPreview
            self.onReject = onReject
            self.onFinish = onFinish
        }
    }

    var onEvent: ((Event) -> Void)?

    private static let escKeyCode: UInt16 = 53
    private static let deviceIndependentModifiers: CGEventFlags = [
        .maskAlphaShift, .maskShift, .maskControl, .maskAlternate, .maskCommand, .maskHelp, .maskSecondaryFn,
    ]

    private var eventTap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?
    private var triggerHeld = false
    /// Key code of an intercepted non-modifier trigger currently held down, so repeats and the matching keyUp are swallowed
    private var heldKeyCode: UInt16?
    /// Key code swallowed during shortcut capture whose matching keyUp may arrive right after capture finishes
    private var swallowKeyUpCode: UInt16?
    /// Tracks physical Fn presses separately from CGEventFlags.maskSecondaryFn, which macOS also sets automatically on F-keys and arrows
    private var physicalFnHeld = false
    private var lastTrigger: TriggerShortcut?
    private var capture: CaptureSession?

    deinit { stop() }

    @discardableResult
    func start() -> Bool {
        stop()
        // Avoid calling CGEvent.tapCreate before Accessibility is granted so macOS doesn't show an extra prompt at launch
        guard AXIsProcessTrusted() else { return false }

        let mask = (CGEventMask(1) << CGEventType.flagsChanged.rawValue)
            | (CGEventMask(1) << CGEventType.keyDown.rawValue)
            | (CGEventMask(1) << CGEventType.keyUp.rawValue)
        let userInfo = Unmanaged.passUnretained(self).toOpaque()

        // Prefer cghidEventTap so swallowed keys (like F5 Dictation) are dropped before WindowServer system shortcuts
        guard let tap = CGEvent.tapCreate(
            tap: .cghidEventTap,
            place: .headInsertEventTap,
            options: .defaultTap,
            eventsOfInterest: mask,
            callback: Self.tapCallback,
            userInfo: userInfo
        ) ?? CGEvent.tapCreate(
            tap: .cgSessionEventTap,
            place: .headInsertEventTap,
            options: .defaultTap,
            eventsOfInterest: mask,
            callback: Self.tapCallback,
            userInfo: userInfo
        ) else { return false }

        let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
        CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        CGEvent.tapEnable(tap: tap, enable: true)
        eventTap = tap
        runLoopSource = source
        return true
    }

    func stop() {
        cancelCapture(notify: false)
        if let tap = eventTap {
            CGEvent.tapEnable(tap: tap, enable: false)
            CFMachPortInvalidate(tap)
            eventTap = nil
        }
        if let source = runLoopSource {
            CFRunLoopRemoveSource(CFRunLoopGetMain(), source, .commonModes)
            runLoopSource = nil
        }
        triggerHeld = false
        heldKeyCode = nil
        swallowKeyUpCode = nil
        physicalFnHeld = false
        lastTrigger = nil
    }

    /// Enter interactive shortcut recording using the same event tap so system shortcuts (such as F5 Dictation)
    /// are intercepted while recording and never trigger dictation or macOS actions. Returns false without Accessibility.
    func beginCapture(
        onPreview: @escaping (String?) -> Void,
        onReject: @escaping (String) -> Void,
        onFinish: @escaping (CaptureResult) -> Void
    ) -> Bool {
        if eventTap == nil && !start() { return false }
        triggerHeld = false
        heldKeyCode = nil
        capture = CaptureSession(onPreview: onPreview, onReject: onReject, onFinish: onFinish)
        return true
    }

    func cancelCapture(notify: Bool = true) {
        guard let session = capture else { return }
        capture = nil
        if notify {
            DispatchQueue.main.async { session.onFinish(.cancelled) }
        }
    }

    private static let tapCallback: CGEventTapCallBack = { _, type, event, userInfo in
        guard let userInfo else { return Unmanaged.passUnretained(event) }
        let monitor = Unmanaged<HotkeyMonitor>.fromOpaque(userInfo).takeUnretainedValue()
        return monitor.handle(type: type, event: event)
    }

    private func handle(type: CGEventType, event: CGEvent) -> Unmanaged<CGEvent>? {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            if let tap = eventTap { CGEvent.tapEnable(tap: tap, enable: true) }
            return Unmanaged.passUnretained(event)
        }

        let keyCode = UInt16(truncatingIfNeeded: event.getIntegerValueField(.keyboardEventKeycode))
        let flags = event.flags

        if type == .flagsChanged && keyCode == ModifierTrigger.fn.keyCode {
            physicalFnHeld = flags.contains(.maskSecondaryFn)
        } else if !flags.contains(.maskSecondaryFn) {
            physicalFnHeld = false
        }

        if let session = capture {
            return handleCapture(session: session, type: type, keyCode: keyCode, flags: flags, event: event)
        }

        if type == .keyUp, swallowKeyUpCode == keyCode {
            swallowKeyUpCode = nil
            return nil
        }

        let trigger = Pref.trigger
        if lastTrigger != trigger {
            lastTrigger = trigger
            triggerHeld = false
            heldKeyCode = nil
        }

        switch trigger {
        case .modifier(let mod):
            return handleModifierTrigger(mod, type: type, keyCode: keyCode, flags: flags, event: event)
        case .key(let targetCode, let targetMods):
            return handleKeyTrigger(targetCode: targetCode, targetMods: targetMods, type: type, keyCode: keyCode, flags: flags, event: event)
        }
    }

    private func handleCapture(
        session: CaptureSession,
        type: CGEventType,
        keyCode: UInt16,
        flags: CGEventFlags,
        event: CGEvent
    ) -> Unmanaged<CGEvent>? {
        switch type {
        case .flagsChanged:
            guard let mod = ModifierTrigger.from(keyCode: keyCode) else {
                return Unmanaged.passUnretained(event)
            }
            let down = (flags.rawValue & mod.deviceMask) != 0
            if down {
                session.pressedModifiers.insert(mod)
                if session.pressedModifiers.count == 1 && !session.sawMultiModifier {
                    session.singleModifierCandidate = mod
                } else {
                    session.singleModifierCandidate = nil
                    session.sawMultiModifier = true
                }
            } else {
                session.pressedModifiers.remove(mod)
                if session.pressedModifiers.isEmpty {
                    if let candidate = session.singleModifierCandidate, !session.sawMultiModifier {
                        capture = nil
                        DispatchQueue.main.async { session.onFinish(.captured(.modifier(candidate))) }
                        return Unmanaged.passUnretained(event)
                    }
                    session.singleModifierCandidate = nil
                    session.sawMultiModifier = false
                }
            }
            let preview: String?
            if session.pressedModifiers.count == 1, let only = session.singleModifierCandidate {
                preview = only.title
            } else {
                let symbols = activeShortcutModifiers(from: flags).symbols.trimmingCharacters(in: .whitespaces)
                preview = symbols.isEmpty ? nil : symbols
            }
            DispatchQueue.main.async { session.onPreview(preview) }
            return Unmanaged.passUnretained(event)

        case .keyDown:
            swallowKeyUpCode = keyCode
            let isRepeat = event.getIntegerValueField(.keyboardEventAutorepeat) != 0
            if isRepeat { return nil }

            let mods = activeShortcutModifiers(from: flags)
            if keyCode == Self.escKeyCode && mods.isEmpty {
                capture = nil
                DispatchQueue.main.async { session.onFinish(.cancelled) }
                return nil
            }

            session.singleModifierCandidate = nil
            session.sawMultiModifier = true

            if !mods.isEmpty || TriggerShortcut.allowsStandaloneKey(keyCode) {
                capture = nil
                let shortcut = TriggerShortcut.key(keyCode: keyCode, modifiers: mods)
                DispatchQueue.main.async { session.onFinish(.captured(shortcut)) }
            } else {
                let msg = String(localized: "Combine regular keys with a modifier, or press a modifier or function key")
                DispatchQueue.main.async { session.onReject(msg) }
            }
            return nil

        case .keyUp:
            if swallowKeyUpCode == keyCode {
                swallowKeyUpCode = nil
                return nil
            }
            return nil

        default:
            return Unmanaged.passUnretained(event)
        }
    }

    private func handleModifierTrigger(
        _ mod: ModifierTrigger,
        type: CGEventType,
        keyCode: UInt16,
        flags: CGEventFlags,
        event: CGEvent
    ) -> Unmanaged<CGEvent>? {
        switch type {
        case .flagsChanged:
            if keyCode == mod.keyCode {
                let down = (flags.rawValue & mod.deviceMask) != 0
                if down != triggerHeld {
                    triggerHeld = down
                    emit(down ? .triggerDown : .triggerUp)
                }
            } else if !flags.intersection(Self.deviceIndependentModifiers).isEmpty {
                // Only presses matter; releasing another modifier doesn't count
                emit(.otherKey(keyCode))
            }
            return Unmanaged.passUnretained(event)

        case .keyDown:
            if event.getIntegerValueField(.keyboardEventAutorepeat) == 0 {
                emit(.otherKey(keyCode))
            }
            return Unmanaged.passUnretained(event)

        default:
            return Unmanaged.passUnretained(event)
        }
    }

    private func handleKeyTrigger(
        targetCode: UInt16,
        targetMods: ShortcutModifiers,
        type: CGEventType,
        keyCode: UInt16,
        flags: CGEventFlags,
        event: CGEvent
    ) -> Unmanaged<CGEvent>? {
        switch type {
        case .flagsChanged:
            let mods = activeShortcutModifiers(from: flags)
            if triggerHeld {
                if !targetMods.isEmpty && !mods.isSuperset(of: targetMods) {
                    // User released a required modifier before releasing the main key: end the hold cleanly
                    triggerHeld = false
                    emit(.triggerUp)
                } else if !mods.subtracting(targetMods).isEmpty {
                    emit(.otherKey(keyCode))
                }
            }
            return Unmanaged.passUnretained(event)

        case .keyDown:
            let isRepeat = event.getIntegerValueField(.keyboardEventAutorepeat) != 0
            if heldKeyCode == keyCode {
                // Swallow key repeats while holding the trigger
                return nil
            }
            let mods = activeShortcutModifiers(from: flags)
            if keyCode == targetCode && mods == targetMods {
                if !isRepeat && !triggerHeld {
                    triggerHeld = true
                    heldKeyCode = keyCode
                    emit(.triggerDown)
                }
                return nil
            }
            if !isRepeat { emit(.otherKey(keyCode)) }
            return Unmanaged.passUnretained(event)

        case .keyUp:
            if heldKeyCode == keyCode {
                heldKeyCode = nil
                if triggerHeld {
                    triggerHeld = false
                    emit(.triggerUp)
                }
                return nil
            }
            // Swallow stray bare Dictation keyUp as well so macOS Dictation never fires on release
            if targetCode == TriggerShortcut.dictationKeyCode && targetMods.isEmpty
                && keyCode == TriggerShortcut.dictationKeyCode && activeShortcutModifiers(from: flags).isEmpty {
                return nil
            }
            return Unmanaged.passUnretained(event)

        default:
            return Unmanaged.passUnretained(event)
        }
    }

    private func activeShortcutModifiers(from flags: CGEventFlags) -> ShortcutModifiers {
        var mods: ShortcutModifiers = []
        if flags.contains(.maskControl) { mods.insert(.control) }
        if flags.contains(.maskAlternate) { mods.insert(.option) }
        if flags.contains(.maskShift) { mods.insert(.shift) }
        if flags.contains(.maskCommand) { mods.insert(.command) }
        if physicalFnHeld { mods.insert(.fn) }
        return mods
    }

    /// Dispatch asynchronously so the event tap callback returns immediately and never gets disabled by timeout
    private func emit(_ event: Event) {
        DispatchQueue.main.async { [weak self] in self?.onEvent?(event) }
    }
}
