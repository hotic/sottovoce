using System.Runtime.InteropServices;
using Sottovoce.Core;
using static Sottovoce.App.Native;

namespace Sottovoce.App;

internal enum HotkeyEventKind
{
    TriggerDown,
    TriggerUp,
    OtherKey,
}

internal readonly record struct HotkeyEvent(HotkeyEventKind Kind, uint VirtualKey = 0);

/// <summary>
/// Global push-to-talk / tap-to-toggle keyboard monitor running `WH_KEYBOARD_LL` on a dedicated
/// background message-pump thread so UI activity never causes Windows to silently unhook it.
///
/// The hook callback stays strictly non-blocking: it only updates key state and posts events to
/// `MessageWindow` on the UI thread.
/// </summary>
internal sealed class HotkeyMonitor : IDisposable
{
    private const uint WM_APP_RESET_TRIGGER = 0x8001;
    private const uint AltGrSyntheticCtrlScanCode = 0x21D;

    private readonly MessageWindow _sink;
    // Keep delegate alive in an instance field until unhooked so GC never invalidates the native callback.
    private readonly LowLevelKeyboardProc _proc;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private uint _threadId;
    private IntPtr _hook;

    private volatile int _triggerOption = (int)TriggerKeyOption.RightCtrl;
    private TriggerKeyOption _lastMode = TriggerKeyOption.RightCtrl;
    private bool _triggerHeld;
    private bool _lCtrlHeld;
    private bool _rCtrlHeld;
    private bool _lWinHeld;
    private bool _rWinHeld;

    public bool IsActive { get; private set; }
    public int LastError { get; private set; }
    public event Action<HotkeyEvent>? KeyEvent;

    public HotkeyMonitor(MessageWindow sink)
    {
        _sink = sink;
        _proc = HookCallback;
        _thread = new Thread(HookLoop) { IsBackground = true, Name = "Sottovoce.KeyboardHook" };
        _thread.Start();
        _ready.Wait();
    }

    public void SetTrigger(TriggerKeyOption option)
    {
        Interlocked.Exchange(ref _triggerOption, (int)option);
        if (_threadId != 0)
        {
            // Ask the hook thread to release any currently held trigger immediately rather than stranding TriggerDown.
            PostThreadMessage(_threadId, WM_APP_RESET_TRIGGER, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public void Dispose()
    {
        if (_threadId != 0)
        {
            PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(1000);
        }
        _ready.Dispose();
    }

    private void HookLoop()
    {
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        _threadId = GetCurrentThreadId();
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
        {
            LastError = Marshal.GetLastWin32Error();
            IsActive = false;
            _ready.Set();
            return;
        }
        IsActive = true;
        _ready.Set();

        while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WM_APP_RESET_TRIGGER)
            {
                ResetHeldStateOnHookThread((TriggerKeyOption)Volatile.Read(ref _triggerOption));
            }
        }

        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private void ResetHeldStateOnHookThread(TriggerKeyOption nextMode)
    {
        if (_triggerHeld)
        {
            _triggerHeld = false;
            Post(new HotkeyEvent(HotkeyEventKind.TriggerUp, 0));
        }
        _lCtrlHeld = false;
        _rCtrlHeld = false;
        _lWinHeld = false;
        _rWinHeld = false;
        _lastMode = nextMode;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
        {
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        // Ignore our own injected keys (`SendInput` paste and menu-bar suppression dummy keys).
        if (info.dwExtraInfo == InjectedMarker)
        {
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        int msg = wParam.ToInt32();
        bool isDown = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
        bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
        if (!isDown && !isUp)
        {
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        uint vk = info.vkCode;
        var mode = (TriggerKeyOption)Volatile.Read(ref _triggerOption);
        if (mode != _lastMode)
        {
            ResetHeldStateOnHookThread(mode);
        }

        // Filter synthetic Left Ctrl emitted by Windows AltGr keyboard layouts (scanCode 0x21D or injected alongside Right Alt)
        // BEFORE dispatching any mode (including CtrlWin) so AltGr never triggers a false Ctrl press.
        bool isAltGrFakeCtrl = vk == VK_LCONTROL
            && (info.scanCode == AltGrSyntheticCtrlScanCode
                || ((info.flags & LLKHF_INJECTED) != 0 && mode == TriggerKeyOption.RightAlt));
        if (isAltGrFakeCtrl)
        {
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        if (mode == TriggerKeyOption.CtrlWin)
        {
            HandleCtrlWin(vk, isDown);
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        bool isTrigger = mode switch
        {
            TriggerKeyOption.RightCtrl => vk == VK_RCONTROL,
            TriggerKeyOption.RightAlt => vk == VK_RMENU,
            TriggerKeyOption.RightShift => vk == VK_RSHIFT,
            TriggerKeyOption.F13 => vk == VK_F13,
            _ => vk == VK_RCONTROL,
        };

        if (isTrigger)
        {
            if (isDown)
            {
                if (!_triggerHeld)
                {
                    _triggerHeld = true;
                    // Inject menu-suppression mask directly before any KeyUp can reach Windows (InjectedMarker prevents recursion).
                    if (mode == TriggerKeyOption.RightAlt)
                    {
                        SendKeys(KeyInput((ushort)VK_NONE, false), KeyInput((ushort)VK_NONE, true));
                    }
                    Post(new HotkeyEvent(HotkeyEventKind.TriggerDown, vk));
                }
            }
            else if (_triggerHeld)
            {
                _triggerHeld = false;
                Post(new HotkeyEvent(HotkeyEventKind.TriggerUp, vk));
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        if (isDown)
        {
            Post(new HotkeyEvent(HotkeyEventKind.OtherKey, vk));
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private void HandleCtrlWin(uint vk, bool isDown)
    {
        bool isCtrl = vk is VK_CONTROL or VK_LCONTROL or VK_RCONTROL;
        bool isWin = vk is VK_LWIN or VK_RWIN;
        if (vk == VK_LCONTROL) _lCtrlHeld = isDown;
        else if (vk == VK_RCONTROL) _rCtrlHeld = isDown;
        else if (vk == VK_CONTROL) { _lCtrlHeld = isDown; _rCtrlHeld = isDown; }
        if (vk == VK_LWIN) _lWinHeld = isDown;
        else if (vk == VK_RWIN) _rWinHeld = isDown;

        if (isCtrl || isWin)
        {
            bool both = (_lCtrlHeld || _rCtrlHeld) && (_lWinHeld || _rWinHeld);
            if (both && !_triggerHeld)
            {
                _triggerHeld = true;
                // Suppress Start menu popup synchronously before Win KeyUp reaches the shell.
                SendKeys(KeyInput((ushort)VK_NONE, false), KeyInput((ushort)VK_NONE, true));
                Post(new HotkeyEvent(HotkeyEventKind.TriggerDown, vk));
            }
            else if (!both && _triggerHeld)
            {
                _triggerHeld = false;
                Post(new HotkeyEvent(HotkeyEventKind.TriggerUp, vk));
            }
        }
        else if (isDown)
        {
            Post(new HotkeyEvent(HotkeyEventKind.OtherKey, vk));
        }
    }

    private void Post(HotkeyEvent evt) => _sink.Post(() => KeyEvent?.Invoke(evt));
}
