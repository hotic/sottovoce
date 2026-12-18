using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using Windows.Graphics;
using static Sottovoce.App.Native;

namespace Sottovoce.App;

/// <summary>Bridge between WinUI 3 `Window` and Win32 HWND / DPI sizing / system theme.</summary>
internal static class WindowInterop
{
    public static string AppIconPath => Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");

    public static IntPtr Hwnd(Window window) => WinRT.Interop.WindowNative.GetWindowHandle(window);

    public static double Scale(Window window) => GetDpiForWindow(Hwnd(window)) / 96.0;

    public static void ResizeAndCenter(Window window, double dipWidth, double dipHeight)
    {
        double scale = Scale(window);
        var size = new SizeInt32((int)(dipWidth * scale), (int)(dipHeight * scale));
        var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        window.AppWindow.MoveAndResize(new RectInt32(
            area.X + (area.Width - size.Width) / 2,
            area.Y + (area.Height - size.Height) / 2,
            size.Width,
            size.Height));
    }

    public static void SetMinSize(Window window, double dipWidth, double dipHeight)
    {
        if (window.AppWindow.Presenter is not OverlappedPresenter presenter) return;
        double scale = Scale(window);
        presenter.PreferredMinimumWidth = (int)(dipWidth * scale);
        presenter.PreferredMinimumHeight = (int)(dipHeight * scale);
    }

    /// <summary>Reads Windows system Apps light/dark mode preference.</summary>
    public static bool IsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Launch at Windows logon via `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.</summary>
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Sottovoce";

    private static string ExePath =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Sottovoce.exe");

    public static bool Enabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue(ValueName) is string value
                    && value.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
        if (enabled) key.SetValue(ValueName, $"\"{ExePath}\"");
        else key.DeleteValue(ValueName, false);
    }
}
