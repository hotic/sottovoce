using System.Runtime.InteropServices;
using System.Text;
using static Sottovoce.App.Native;

namespace Sottovoce.App;

internal enum InsertOutcome
{
    Pasted,
    ClipboardOnly,
    Failed,
}

/// <summary>
/// Inserts transcribed text into the active Windows application via clipboard + `SendInput` (`Ctrl+V`),
/// with a real Win32 clipboard owner HWND, UIPI elevation checks, non-editable shell detection,
/// modifier release waiting, and atomic sequence-number/owner verification.
/// </summary>
internal static class TextInserter
{
    private static readonly bool SelfElevated = IsProcessElevated((uint)Environment.ProcessId);
    private static IntPtr _clipboardOwner;

    /// <summary>Register a stable process-owned HWND (such as `MessageWindow.Handle`) for `OpenClipboard`.</summary>
    public static void SetClipboardOwner(IntPtr hwnd) => _clipboardOwner = hwnd;

    public static bool CopyToClipboard(string text) => TryWriteClipboard(text, out _);

    private static bool TryWriteClipboard(string text, out uint seqAfterWrite)
    {
        seqAfterWrite = 0;
        IntPtr owner = _clipboardOwner;
        if (owner == IntPtr.Zero) return false;

        // Allocate and populate the global memory block BEFORE opening/emptying the clipboard so any
        // managed or allocation failure never destroys existing clipboard content or leaks `hMem`.
        char[] chars = text.ToCharArray();
        int bytes = (chars.Length + 1) * sizeof(char);
        IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
        if (hMem == IntPtr.Zero) return false;
        bool transferredToSystem = false;
        try
        {
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero) return false;
            try
            {
                Marshal.Copy(chars, 0, ptr, chars.Length);
                Marshal.WriteInt16(ptr, chars.Length * sizeof(char), 0);
            }
            finally
            {
                GlobalUnlock(hMem);
            }

            for (int attempt = 0; attempt < 8; attempt++)
            {
                if (OpenClipboard(owner))
                {
                    try
                    {
                        if (!EmptyClipboard()) return false;
                        if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero) return false;
                        transferredToSystem = true;
                        // Capture the sequence number INSIDE the same clipboard lock so no concurrent writer can interleave.
                        seqAfterWrite = GetClipboardSequenceNumber();
                        return true;
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                Thread.Sleep(15);
            }
            return false;
        }
        finally
        {
            if (!transferredToSystem) GlobalFree(hMem);
        }
    }

    public static string? TryReadClipboardText()
    {
        if (!OpenClipboard(_clipboardOwner)) return null;
        try
        {
            IntPtr hData = GetClipboardData(CF_UNICODETEXT);
            if (hData == IntPtr.Zero) return null;
            IntPtr ptr = GlobalLock(hData);
            if (ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(ptr); }
            finally { GlobalUnlock(hData); }
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>
    /// Runs on the UI thread (do not use `ConfigureAwait(false)`) so final cancellation / generation checks
    /// and `SendInput` commit are strictly serialized with `DictationCoordinator.Cancel()`.
    /// </summary>
    public static async Task<InsertOutcome> InsertAsync(
        string text,
        bool keepOnClipboard,
        Func<bool> isCancelled,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || isCancelled())
        {
            return InsertOutcome.Failed;
        }

        string? priorText = keepOnClipboard ? null : TryReadClipboardText();

        if (!TryWriteClipboard(text, out uint writtenSeq))
        {
            return InsertOutcome.Failed;
        }

        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || IsNonEditableShellWindow(fg) || IsBlockedByUipi(fg))
        {
            return InsertOutcome.ClipboardOnly;
        }

        // Wait briefly for any held modifier keys (such as Right Ctrl) to lift before injecting Ctrl+V.
        var deadline = Environment.TickCount64 + 350;
        while (AnyModifierDown() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15, ct);
        }

        // Re-verify cancellation, modifier release, foreground window, and clipboard ownership right before SendInput.
        if (ct.IsCancellationRequested || isCancelled())
        {
            return InsertOutcome.ClipboardOnly;
        }
        if (AnyModifierDown() || GetForegroundWindow() != fg || GetClipboardSequenceNumber() != writtenSeq)
        {
            return InsertOutcome.ClipboardOnly;
        }

        const ushort vkCtrl = 0x11;
        const ushort vkV = 0x56;
        uint sent = SendKeys(
            KeyInput(vkCtrl, false),
            KeyInput(vkV, false),
            KeyInput(vkV, true),
            KeyInput(vkCtrl, true));
        if (sent != 4)
        {
            return InsertOutcome.ClipboardOnly;
        }

        // Conservative best-effort restore when "Keep on clipboard" is disabled: wait 500ms so slow apps
        // consume Ctrl+V, then verify BOTH sequence number and owner atomically inside OpenClipboard.
        if (!keepOnClipboard && priorText != null)
        {
            IntPtr owner = _clipboardOwner;
            _ = Task.Run(async () =>
            {
                await Task.Delay(500).ConfigureAwait(false);
                TryRestoreIfUnchanged(priorText, writtenSeq, owner);
            });
        }
        return InsertOutcome.Pasted;
    }

    private static void TryRestoreIfUnchanged(string priorText, uint expectedSeq, IntPtr owner)
    {
        if (owner == IntPtr.Zero || GetClipboardSequenceNumber() != expectedSeq) return;
        char[] chars = priorText.ToCharArray();
        int bytes = (chars.Length + 1) * sizeof(char);
        IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
        if (hMem == IntPtr.Zero) return;
        bool transferred = false;
        try
        {
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero) return;
            try
            {
                Marshal.Copy(chars, 0, ptr, chars.Length);
                Marshal.WriteInt16(ptr, chars.Length * sizeof(char), 0);
            }
            finally { GlobalUnlock(hMem); }

            if (!OpenClipboard(owner)) return;
            try
            {
                // Verify atomically under the clipboard lock that nobody else touched the clipboard.
                if (GetClipboardSequenceNumber() != expectedSeq || GetClipboardOwner() != owner) return;
                if (!EmptyClipboard()) return;
                if (SetClipboardData(CF_UNICODETEXT, hMem) != IntPtr.Zero) transferred = true;
            }
            finally { CloseClipboard(); }
        }
        finally
        {
            if (!transferred) GlobalFree(hMem);
        }
    }

    private static bool AnyModifierDown() =>
        IsKeyDown(VK_CONTROL) || IsKeyDown(VK_LCONTROL) || IsKeyDown(VK_RCONTROL)
        || IsKeyDown(VK_MENU) || IsKeyDown(VK_LMENU) || IsKeyDown(VK_RMENU)
        || IsKeyDown(VK_SHIFT) || IsKeyDown(VK_LSHIFT) || IsKeyDown(VK_RSHIFT)
        || IsKeyDown(VK_LWIN) || IsKeyDown(VK_RWIN);

    private static bool IsNonEditableShellWindow(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        if (GetClassName(hwnd, sb, sb.Capacity) <= 0) return false;
        string cls = sb.ToString();
        return cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow";
    }

    private static bool IsBlockedByUipi(IntPtr hwnd)
    {
        if (SelfElevated) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId) return false;
        return IsProcessElevated(pid);
    }

    private static bool IsProcessElevated(uint pid)
    {
        IntPtr proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (proc == IntPtr.Zero)
        {
            // Access denied on an existing process typically means higher integrity level (elevated / UIPI).
            return Marshal.GetLastWin32Error() == 5;
        }
        try
        {
            if (!OpenProcessToken(proc, TOKEN_QUERY, out IntPtr token)) return false;
            try
            {
                return GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _) && elevated != 0;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(proc);
        }
    }
}
