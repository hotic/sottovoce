using Microsoft.UI.Dispatching;
using static Sottovoce.App.Native;

namespace Sottovoce.App;

/// <summary>
/// Hidden top-level Win32 message sink for system tray callbacks, `TaskbarCreated`, and single-instance commands.
/// Top-level (not `HWND_MESSAGE`) so `FindWindow` locates it and Explorer broadcasts reach it.
/// </summary>
internal sealed class MessageWindow : IDisposable
{
    public delegate IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled);

    private const string ClassName = "Sottovoce.MessageWindow";
    private readonly WndProc _proc;
    private readonly List<Hook> _hooks = [];
    private readonly DispatcherQueue _queue;

    public IntPtr Handle { get; }

    public MessageWindow(string title)
    {
        _queue = DispatcherQueue.GetForCurrentThread();
        _proc = WindowProc;
        var wc = new WNDCLASSEX
        {
            cbSize = System.Runtime.InteropServices.Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = _proc,
            hInstance = GetModuleHandle(null),
            lpszClassName = ClassName,
        };
        RegisterClassEx(ref wc);
        Handle = CreateWindowEx(WS_EX_TOOLWINDOW, ClassName, title, WS_POPUP, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
    }

    public void AddHook(Hook hook) => _hooks.Add(hook);
    public void RemoveHook(Hook hook) => _hooks.Remove(hook);
    public void Post(Action action) => _queue.TryEnqueue(() => action());

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        for (int i = _hooks.Count - 1; i >= 0; i--)
        {
            bool handled = false;
            IntPtr res = _hooks[i](hwnd, (int)msg, wParam, lParam, ref handled);
            if (handled)
            {
                return res;
            }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose() => DestroyWindow(Handle);
}
