using System.Runtime.InteropServices;
using static Sottovoce.App.Native;

namespace Sottovoce.App;

internal sealed record TrayMenuItem(string? Title, Action? Action = null, string Gesture = "", bool Disabled = false)
{
    public static readonly TrayMenuItem Separator = new(Title: null);
}

/// <summary>
/// Windows notification-area icon backed directly by `Shell_NotifyIcon`.
/// Follows Windows 11 dark/light theme for its popup menu and re-registers after Explorer restarts.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = WM_USER + 0x50;
    private readonly MessageWindow _sink;
    private readonly MessageWindow.Hook _hook;
    private readonly int _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private IntPtr _icon;
    private bool _added;
    private string _tooltip = "Sottovoce";

    public event Action? LeftClick;
    public Func<List<TrayMenuItem>>? MenuFactory { get; set; }

    public TrayIcon(MessageWindow sink)
    {
        _sink = sink;
        _hook = WndProc;
        _sink.AddHook(_hook);
        try
        {
            SetPreferredAppMode(1);
            FlushMenuThemes();
        }
        catch (EntryPointNotFoundException) { }
    }

    public void Dispose()
    {
        SetVisible(false);
        _sink.RemoveHook(_hook);
        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }

    public void SetVisible(bool visible)
    {
        if (visible == _added)
        {
            if (visible) Update();
            return;
        }
        var data = BuildData();
        if (visible)
        {
            _added = Shell_NotifyIcon(NIM_ADD, ref data);
            data.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, ref data);
        }
        else
        {
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }
    }

    public void SetTooltip(string text)
    {
        _tooltip = text.Length > 127 ? text[..127] : text;
        if (_added) Update();
    }

    private void Update()
    {
        var data = BuildData();
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private NOTIFYICONDATA BuildData()
    {
        if (_icon == IntPtr.Zero)
        {
            _icon = AppIcons.LoadSmallIcon(GetDpiForWindow(_sink.Handle));
        }
        return new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _sink.Handle,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP,
            uCallbackMessage = CallbackMessage,
            hIcon = _icon,
            szTip = _tooltip,
            szInfo = "",
            szInfoTitle = "",
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            bool wanted = _added;
            _added = false;
            if (wanted) SetVisible(true);
        }
        else if (msg == CallbackMessage)
        {
            int evt = lParam.ToInt32() & 0xFFFF;
            if (evt == WM_LBUTTONUP)
            {
                handled = true;
                LeftClick?.Invoke();
            }
            else if (evt is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                handled = true;
                int x = (short)(wParam.ToInt64() & 0xFFFF);
                int y = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                _sink.Post(() => ShowMenu(x, y));
            }
        }
        return IntPtr.Zero;
    }

    private void ShowMenu(int x, int y)
    {
        var items = MenuFactory?.Invoke();
        if (items == null || items.Count == 0) return;

        IntPtr menu = CreatePopupMenu();
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.Title == null)
                {
                    AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
                }
                else
                {
                    uint flags = MF_STRING | (item.Disabled ? MF_GRAYED : 0);
                    string label = item.Gesture.Length > 0 ? item.Title + "\t" + item.Gesture : item.Title;
                    AppendMenu(menu, flags, (UIntPtr)(uint)(i + 1), label);
                }
            }
            SetForegroundWindow(_sink.Handle);
            int cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_BOTTOMALIGN, x, y, _sink.Handle, IntPtr.Zero);
            PostMessage(_sink.Handle, 0, IntPtr.Zero, IntPtr.Zero);
            if (cmd > 0 && cmd <= items.Count && !items[cmd - 1].Disabled)
            {
                items[cmd - 1].Action?.Invoke();
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }
}

/// <summary>Extracts the closest DPI-matched HICON from the embedded `AppIcon.ico` resource.</summary>
internal static class AppIcons
{
    private static byte[]? _ico;

    private static byte[] LoadBytes()
    {
        if (_ico != null) return _ico;
        using var stream = typeof(AppIcons).Assembly.GetManifestResourceStream("AppIcon.ico");
        if (stream == null) return _ico = [];
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return _ico = ms.ToArray();
    }

    public static IntPtr LoadSmallIcon(uint dpi)
    {
        byte[] ico = LoadBytes();
        if (ico.Length < 22) return IntPtr.Zero;
        int size = GetSystemMetricsForDpi(SM_CXSMICON, dpi == 0 ? 96 : dpi);
        int count = BitConverter.ToUInt16(ico, 4);
        int best = -1, bestScore = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int entry = 6 + i * 16;
            if (entry + 16 > ico.Length) break;
            int width = ico[entry] == 0 ? 256 : ico[entry];
            int score = width >= size ? width - size : 1000 + size - width;
            if (score < bestScore)
            {
                bestScore = score;
                best = entry;
            }
        }
        if (best < 0) return IntPtr.Zero;
        int length = BitConverter.ToInt32(ico, best + 8);
        int offset = BitConverter.ToInt32(ico, best + 12);
        if (offset < 0 || length <= 0 || offset + length > ico.Length) return IntPtr.Zero;
        byte[] image = ico.AsSpan(offset, length).ToArray();
        return CreateIconFromResourceEx(image, (uint)image.Length, true, 0x00030000, size, size, 0);
    }
}
