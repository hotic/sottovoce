import AppKit
import ApplicationServices

/// Writes preview text straight into the focused text field (like an input method) and replaces it in place
/// with the final text.
///
/// Uses the Accessibility API: writes AXSelectedText at the cursor and remembers the position and length, so the
/// next update selects that range and replaces it. Every write is read back to verify; if it can't be read back
/// (terminals, some custom-drawn controls) the inline preview is abandoned and the final text falls back to a
/// clipboard paste.
@MainActor
final class InlineComposer {
    enum FocusKind {
        /// An editable text control
        case editable
        /// Clearly not a text field (desktop, file list, button…)
        case notEditable
        /// No focused element, or can't tell; just paste as usual
        case unknown
    }

    private var element: AXUIElement?
    /// Write position (UTF-16 offset, matching AX ranges)
    private var start = 0
    /// Text currently written
    private var text = ""
    /// The control doesn't support writing or the user edited the content; stop trying
    private var broken = false
    /// Only take ownership of the whole value in a known editor that started empty.
    private var wholeExpected: String?
    private var wholeWriteAt = Date.distantPast
    private var caretTask: Task<Void, Never>?
    /// Fixed diagnostic labels only; never include dictated text or field contents.
    private(set) var previewStatus = "waiting"
    /// Electron processes whose accessibility tree has already been enabled
    private var enabledPids = Set<pid_t>()

    private let systemWide: AXUIElement = {
        let el = AXUIElementCreateSystemWide()
        // Don't block the main thread when the target app hangs
        AXUIElementSetMessagingTimeout(el, 0.25)
        return el
    }()

    var isActive: Bool { element != nil && !text.isEmpty && !broken }

    /// Replace the previously written text with a new preview; if focus moved, clear the preview from the old
    /// control and write into the new one
    func update(_ preview: String) {
        let focused = focusedElement()
        if focused == nil { previewStatus = "no focused element" }
        if !same(focused, element) {
            discard()
            guard let focused, classify(focused) == .editable else { previewStatus = "no editable focus"; return }
            element = focused
            text = ""
            // Preview only at a plain caret whose surroundings can be read back. Writing over a selection would
            // replace it, and a cancel or an empty result couldn't bring it back; without a readable caret there is
            // no known place to write. Either way the final text is pasted instead, which replaces a selection as usual
            let host = wholeValueHost(focused)
            if let host, let value = plainValue(focused), value.isEmpty || (host == "com.tencent.qq" && value == "\n"),
               canSetValue(focused) {
                // An empty web textarea needs no AX caret range to replace its whole value. QQ can expose its
                // empty contenteditable as a selected newline; a newline in Acpira's textarea is actual content.
                wholeExpected = value
            } else if host == "com.tencent.qq" {
                previewStatus = "QQ draft not safely replaceable"
                broken = true
                return
            } else {
                guard let caret = selectedRange(focused), caret.length == 0,
                      string(focused, at: caret.location, length: 0) != nil else { previewStatus = "selection or unreadable caret"; broken = true; return }
                start = caret.location
            }
            broken = false
        }
        guard let el = element, !broken, preview != text else { return }
        if let expected = wholeExpected {
            guard replaceWholeValue(el, expected: expected, with: preview) else { previewStatus = "whole value changed or write refused"; broken = true; return }
            previewStatus = "whole value write accepted"
            wholeWriteAt = Date()
            wholeExpected = preview
            text = preview
            return
        }
        if !text.isEmpty {
            // Leave it alone if the user edited the content meanwhile
            guard string(el, at: start, length: text.utf16.count) == text else { previewStatus = "range changed"; broken = true; return }
            setSelectedRange(el, CFRange(location: start, length: text.utf16.count))
        }
        switch write(el, preview) {
        case .written:
            previewStatus = "verified range write"
            text = preview
        case .refused:
            previewStatus = "range write refused"
            broken = true
        case .altered:
            previewStatus = "range write not echoed"
            // The control changed the text on the way in, so it can't be tracked. Take back what was just written,
            // from the write position up to the caret the control left after it, so the final paste doesn't land
            // next to a stray preview
            if let caret = selectedRange(el), caret.length == 0, caret.location > start {
                setSelectedRange(el, CFRange(location: start, length: caret.location - start))
                AXUIElementSetAttributeValue(el, kAXSelectedTextAttribute as CFString, "" as CFTypeRef)
            }
            broken = true
        }
    }

    enum CommitResult { case inserted, paste, clipboard }

    /// Finalize a verified preview. If ownership of a whole draft is lost, leave it alone and keep the final
    /// result on the clipboard rather than overwriting an edit or pasting a second copy next to the draft.
    func commit(_ final: String) -> CommitResult {
        caretTask?.cancel()
        if let el = element, let expected = wholeExpected {
            guard same(focusedElement(), el) else { discard(); return .paste }
            defer { reset() }
            if text.isEmpty && plainValue(el) == expected { return .paste }
            return !text.isEmpty && replaceWholeValue(el, expected: expected, with: final) ? .inserted : .clipboard
        }
        guard let el = element, !broken, !text.isEmpty else { reset(); return .paste }
        // Focus moved elsewhere: clear the preview from the old control and let the caller insert at the new focus
        guard same(focusedElement(), el) else { discard(); return .paste }
        defer { reset() }
        guard string(el, at: start, length: text.utf16.count) == text else { return .paste }
        setSelectedRange(el, CFRange(location: start, length: text.utf16.count))
        switch write(el, final) {
        case .written, .altered:
            // Altered: the control took the text and adjusted it; pasting as well would insert it twice
            return .inserted
        case .refused:
            // The control refused the write, so the preview is still selected and pasting replaces it
            TextInserter.insert(final)
            return .inserted
        }
    }

    /// Cancel: remove the preview that was written
    func discard() {
        caretTask?.cancel()
        defer { reset() }
        if let el = element, let expected = wholeExpected, !text.isEmpty {
            if !replaceWholeValue(el, expected: expected, with: ""), Date().timeIntervalSince(wholeWriteAt) < 0.2 {
                // Cancel can beat the renderer's AX echo. Retry once against the very same element and owned text.
                Task { [weak self] in
                    try? await Task.sleep(for: .milliseconds(150))
                    guard let self, !self.same(self.element, el) else { return }
                    _ = self.replaceWholeValue(el, expected: expected, with: "")
                }
            }
            return
        }
        guard let el = element, !broken, !text.isEmpty,
              string(el, at: start, length: text.utf16.count) == text else { return }
        setSelectedRange(el, CFRange(location: start, length: text.utf16.count))
        AXUIElementSetAttributeValue(el, kAXSelectedTextAttribute as CFString, "" as CFTypeRef)
    }

    /// Whether the current focus is a text field
    func focusKind() -> FocusKind {
        guard let el = focusedElement() else { return .unknown }
        return classify(el)
    }

    private func reset() {
        element = nil
        wholeExpected = nil
        text = ""
        broken = false
    }

    private func wholeValueHost(_ el: AXUIElement) -> String? {
        guard let app = NSWorkspace.shared.frontmostApplication, let id = app.bundleIdentifier,
              id == "com.tencent.qq" || id == "cc.hotic.acpira.desktop" else { return nil }
        // A WKWebView can export its textarea from a separate WebContent process. Verify it is the host's
        // focused element rather than requiring the element itself to have the host's PID.
        let appEl = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(appEl, 0.25)
        guard same(copyElement(appEl, kAXFocusedUIElementAttribute), el) else { return nil }
        var role: CFTypeRef?
        guard AXUIElementCopyAttributeValue(el, kAXRoleAttribute as CFString, &role) == .success,
              role as? String == "AXTextArea" else { return nil }
        return id
    }

    private func canSetValue(_ el: AXUIElement) -> Bool {
        var writable: DarwinBoolean = false
        return AXUIElementIsAttributeSettable(el, kAXValueAttribute as CFString, &writable) == .success && writable.boolValue
    }

    /// Rich content (e.g. a pasted image) may have no representation in AXValue. Only accept a small plain-text tree.
    private func plainValue(_ el: AXUIElement) -> String? {
        var pending = [el], checked = 0
        while let node = pending.popLast() {
            var out: CFTypeRef?
            let status = AXUIElementCopyAttributeValue(node, kAXChildrenAttribute as CFString, &out)
            if status == .noValue || status == .attributeUnsupported { continue } // Leaf controls may omit AXChildren
            guard checked < 32, status == .success,
                  let children = out as? [AXUIElement], children.count + pending.count + checked < 32 else { return nil }
            for child in children {
                var role: CFTypeRef?
                guard AXUIElementCopyAttributeValue(child, kAXRoleAttribute as CFString, &role) == .success,
                      let r = role as? String, ["AXGroup", "AXStaticText"].contains(r) else { return nil }
                if r == "AXGroup" { pending.append(child) }
            }
            checked += 1
        }
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(el, kAXValueAttribute as CFString, &value) == .success else { return nil }
        return value as? String
    }

    private func replaceWholeValue(_ el: AXUIElement, expected: String, with next: String) -> Bool {
        // QQ applies the write in its renderer after the AX call returns. Read back before each subsequent
        // replace/commit/discard; an immediate read of the old value would strand a successfully queued draft.
        guard plainValue(el) == expected else { return false }
        if !next.utf16.elementsEqual(expected.utf16),
           AXUIElementSetAttributeValue(el, kAXValueAttribute as CFString, next as CFTypeRef) != .success { return false }
        if !next.isEmpty { followWholeValueCaret(el, previous: expected, next: next) }
        return true
    }

    /// Some web editors leave the caret at zero (or the old end) after replacing AXValue. Wait for the
    /// renderer to echo this write before setting the range. An editor already tracking the end needs no write.
    private func followWholeValueCaret(_ el: AXUIElement, previous: String, next: String) {
        caretTask?.cancel()
        caretTask = Task { [weak self] in
            for delay in [16, 32, 64] {
                do { try await Task.sleep(for: .milliseconds(delay)) } catch { return }
                guard let self, self.wholeValueHost(el) != nil, let value = self.plainValue(el) else { return }
                guard value == next else {
                    if value == previous { continue } // The new value hasn't reached the accessibility tree yet.
                    return // Edited meanwhile.
                }
                let end = value.utf16.count
                guard let caret = self.selectedRange(el), caret.length == 0, caret.location != end,
                      caret.location == 0 || caret.location == previous.utf16.count else { return }
                self.setSelectedRange(el, CFRange(location: end, length: 0))
            }
        }
    }

    private enum WriteResult {
        /// Written and read back unchanged; the caret was moved to its end
        case written
        /// The control rejected the write; nothing changed
        case refused
        /// The control accepted the write but holds something else there (autocorrect, trimming, a length limit)
        case altered
    }

    /// Write at the selection and verify by reading back; on success move the cursor to the end
    private func write(_ el: AXUIElement, _ s: String) -> WriteResult {
        guard AXUIElementSetAttributeValue(el, kAXSelectedTextAttribute as CFString, s as CFTypeRef) == .success else {
            return .refused
        }
        guard string(el, at: start, length: s.utf16.count) == s else { return .altered }
        setSelectedRange(el, CFRange(location: start + s.utf16.count, length: 0))
        return .written
    }

    /// Focused element of the frontmost app. On macOS 27 asking the system-wide element for focus returns
    /// kAXErrorCannotComplete, so ask the app instead
    private func focusedElement() -> AXUIElement? {
        guard let app = NSWorkspace.shared.frontmostApplication else { return nil }
        let pid = app.processIdentifier
        let appEl = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(appEl, 0.25)
        if let el = copyElement(appEl, kAXFocusedUIElementAttribute) { return el }
        // Electron / Chromium apps don't build an accessibility tree by default, so focus is unavailable;
        // enable AXManualAccessibility and try again
        guard !enabledPids.contains(pid) else { return copyElement(systemWide, kAXFocusedUIElementAttribute) }
        enabledPids.insert(pid)
        AXUIElementSetAttributeValue(appEl, "AXManualAccessibility" as CFString, kCFBooleanTrue)
        return copyElement(appEl, kAXFocusedUIElementAttribute) ?? copyElement(systemWide, kAXFocusedUIElementAttribute)
    }

    /// Controls that are clearly not text input. Only these make it wait for the user to click a text field;
    /// anything uncertain (web areas, groups, custom-drawn controls) is treated as a text field, so apps with
    /// nonstandard control roles like WeChat and Chrome don't get stuck at "Click a text field"
    private static let nonTextRoles: Set<String> = [
        "AXList", "AXOutline", "AXTable", "AXBrowser", "AXRow", "AXCell", "AXColumn",
        "AXButton", "AXCheckBox", "AXRadioButton", "AXPopUpButton", "AXMenuButton", "AXSlider",
        "AXImage", "AXMenuItem", "AXMenuBarItem", "AXWindow", "AXTabGroup", "AXToolbar",
        "AXSplitGroup", "AXDisclosureTriangle", "AXIncrementor", "AXColorWell",
    ]

    private func classify(_ el: AXUIElement) -> FocusKind {
        var role: CFTypeRef?
        var subrole: CFTypeRef?
        AXUIElementCopyAttributeValue(el, kAXRoleAttribute as CFString, &role)
        AXUIElementCopyAttributeValue(el, kAXSubroleAttribute as CFString, &subrole)
        let r = role as? String ?? ""
        if ["AXTextField", "AXTextArea", "AXComboBox", "AXSearchField"].contains(r) { return .editable }
        var settable: DarwinBoolean = false
        if AXUIElementIsAttributeSettable(el, kAXSelectedTextAttribute as CFString, &settable) == .success, settable.boolValue {
            return .editable
        }
        // The Finder desktop is an AXGroup with the AXDesktop subrole
        if subrole as? String == "AXDesktop" || Self.nonTextRoles.contains(r) { return .notEditable }
        return .unknown
    }

    private func copyElement(_ el: AXUIElement, _ attr: String) -> AXUIElement? {
        var v: CFTypeRef?
        guard AXUIElementCopyAttributeValue(el, attr as CFString, &v) == .success, let v,
              CFGetTypeID(v) == AXUIElementGetTypeID() else { return nil }
        return (v as! AXUIElement)
    }

    private func same(_ a: AXUIElement?, _ b: AXUIElement?) -> Bool {
        switch (a, b) {
        case (nil, nil): return true
        case let (a?, b?): return CFEqual(a, b)
        default: return false
        }
    }

    private func selectedRange(_ el: AXUIElement) -> CFRange? {
        var v: CFTypeRef?
        guard AXUIElementCopyAttributeValue(el, kAXSelectedTextRangeAttribute as CFString, &v) == .success, let v,
              CFGetTypeID(v) == AXValueGetTypeID() else { return nil }
        var r = CFRange()
        return AXValueGetValue(v as! AXValue, .cfRange, &r) ? r : nil
    }

    private func setSelectedRange(_ el: AXUIElement, _ range: CFRange) {
        var r = range
        if let v = AXValueCreate(.cfRange, &r) {
            AXUIElementSetAttributeValue(el, kAXSelectedTextRangeAttribute as CFString, v)
        }
    }

    /// Read the text in a range: prefer the parameterized string-for-range attribute, falling back to slicing the
    /// whole value when unsupported
    private func string(_ el: AXUIElement, at location: Int, length: Int) -> String? {
        var r = CFRange(location: location, length: length)
        if let rv = AXValueCreate(.cfRange, &r) {
            var out: CFTypeRef?
            if AXUIElementCopyParameterizedAttributeValue(el, kAXStringForRangeParameterizedAttribute as CFString, rv, &out) == .success,
               let s = out as? String {
                return s
            }
        }
        var v: CFTypeRef?
        guard AXUIElementCopyAttributeValue(el, kAXValueAttribute as CFString, &v) == .success, let all = v as? String else { return nil }
        let ns = all as NSString
        guard location >= 0, location + length <= ns.length else { return nil }
        return ns.substring(with: NSRange(location: location, length: length))
    }
}
