using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Sottovoce.Core;
using static Sottovoce.App.Native;

namespace Sottovoce.App;

internal enum HudStateKind
{
    Idle,
    Recording,
    Transcribing,
    Polishing,
    Done,
    Notice,
    Failed,
}

internal sealed record HudSnapshot(
    HudStateKind Kind,
    bool HandsFree = false,
    bool MicReady = false,
    float[]? Levels = null,
    double Progress = 0,
    string? Message = null,
    string? PreviewText = null);

/// <summary>
/// Translucent floating dictation capsule centered near the bottom of the cursor's monitor.
/// Rendered via Win32 Layered Window (`WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
/// | WS_EX_TRANSPARENT`) + GDI+ premultiplied alpha so it never steals focus, clicks pass right through,
/// and idle CPU stays strictly zero (timer runs only while visible).
/// </summary>
internal sealed class HudOverlay : IDisposable
{
    private const string ClassName = "Sottovoce.HudOverlay";
    private const double CapsuleWidthDip = 184;
    private const double CapsuleHeightDip = 44;
    private const double MessageWidthDip = 260;
    private const double PreviewWidthDip = 380;
    private const double PreviewHeightDip = 88;
    private const float PreviewCornerRadiusDip = 16f;
    private const int MarginDip = 24;
    private const int BarCount = 16;

    private readonly WndProc _wndProc;
    private readonly IntPtr _hwnd;
    private readonly IntPtr _gdipToken;
    private readonly DispatcherQueueTimer _timer;
    private HudSnapshot _state = new(HudStateKind.Idle);
    private bool _visible;
    private double _animPhase;

    public HudOverlay()
    {
        var input = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out _gdipToken, ref input, IntPtr.Zero);

        _wndProc = WindowProc;
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = _wndProc,
            hInstance = GetModuleHandle(null),
            lpszClassName = ClassName,
        };
        RegisterClassEx(ref wc);

        uint exStyle = WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
        _hwnd = CreateWindowEx(exStyle, ClassName, "", WS_POPUP, 0, 0, 1, 1,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(33); // ~30 fps only while HUD is active
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) =>
        {
            _animPhase += 0.033;
            Render();
        };
    }

    public void Update(HudSnapshot snapshot)
    {
        _state = snapshot;
        if (snapshot.Kind == HudStateKind.Idle)
        {
            _timer.Stop();
            if (_visible)
            {
                ShowWindow(_hwnd, SW_HIDE);
                _visible = false;
            }
            return;
        }

        if (!_visible)
        {
            _animPhase = 0;
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            _visible = true;
        }
        Render();

        bool needsAnimation = snapshot.Kind is HudStateKind.Recording or HudStateKind.Transcribing or HudStateKind.Polishing;
        if (needsAnimation && !_timer.IsRunning) _timer.Start();
        else if (!needsAnimation && _timer.IsRunning) _timer.Stop();
    }

    public void Dispose()
    {
        _timer.Stop();
        if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
        if (_gdipToken != IntPtr.Zero) GdiplusShutdown(_gdipToken);
    }

    private static IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam) =>
        DefWindowProc(hwnd, msg, wParam, lParam);

    private void Render()
    {
        if (!_visible || _hwnd == IntPtr.Zero) return;

        GetCursorPos(out POINT cursor);
        IntPtr monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref mi)) return;
        uint dpi = GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 ? dpiX : 96;
        float scale = dpi / 96f;

        bool isMessage = _state.Kind is HudStateKind.Notice or HudStateKind.Failed;
        string previewDisplay = _state.Kind == HudStateKind.Recording
            ? DictationHelpers.FormatLivePreview(_state.PreviewText ?? "")
            : "";
        bool hasPreview = previewDisplay.Length > 0;
        double dipW = hasPreview ? PreviewWidthDip : isMessage ? MessageWidthDip : CapsuleWidthDip;
        double dipH = hasPreview ? PreviewHeightDip : CapsuleHeightDip;
        int pxW = Math.Max(1, (int)Math.Ceiling(dipW * scale));
        int pxH = Math.Max(1, (int)Math.Ceiling(dipH * scale));
        int x = mi.rcWork.Left + (mi.rcWork.Right - mi.rcWork.Left - pxW) / 2;
        int y = mi.rcWork.Bottom - pxH - (int)(MarginDip * scale);

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        IntPtr graphics = IntPtr.Zero;

        try
        {
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = pxW,
                    biHeight = -pxH, // top-down 32bpp PARGB
                    biPlanes = 1,
                    biBitCount = 32,
                },
            };
            hBitmap = CreateDIBSection(memDc, ref bmi, 0, out _, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero) return;
            oldBitmap = SelectObject(memDc, hBitmap);

            if (GdipCreateFromHDC(memDc, out graphics) != 0) return;
            GdipSetSmoothingMode(graphics, 4); // SmoothingModeAntiAlias
            GdipSetTextRenderingHint(graphics, 4); // TextRenderingHintAntiAlias
            GdipGraphicsClear(graphics, 0x00000000);

            bool light = WindowInterop.IsLightTheme();
            uint bgColor = light ? 0xEB_F6F6F8u : 0xEA_1E1E22u;
            uint borderColor = light ? 0x30_000000u : 0x33_FFFFFFu;
            uint fgColor = light ? 0xFF_1A1A1Eu : 0xFF_F5F5F7u;
            uint mutedFgColor = light ? 0x99_1A1A1Eu : 0x99_F5F5F7u;
            uint trackColor = light ? 0x26_000000u : 0x2E_FFFFFFu;
            uint accentColor = _state.Kind == HudStateKind.Failed ? 0xFF_F59E0B
                : _state.Kind == HudStateKind.Polishing ? 0xFF_60A5FA
                : _state.Kind == HudStateKind.Done ? 0xFF_22C55E
                : fgColor;

            // Background pill or expanded live-preview card + 1px hairline border
            if (hasPreview)
            {
                DrawRoundedRect(graphics, 0.5f, 0.5f, pxW - 1f, pxH - 1f, PreviewCornerRadiusDip * scale, bgColor, borderColor, scale);

                float padX = 16f * scale;
                DrawTextBox(
                    graphics,
                    previewDisplay,
                    padX,
                    10f * scale,
                    pxW - padX * 2f,
                    40f * scale,
                    13f * scale,
                    align: 0,
                    lineAlign: 1,
                    noWrap: false,
                    fgColor);

                float bottomCenterY = 68f * scale;
                DrawStatusIcon(graphics, padX, bottomCenterY, scale, accentColor, _state.Kind);
                float waveLeft = padX + 22f * scale;
                float waveW = 140f * scale;
                DrawWaveform(graphics, waveLeft, bottomCenterY, waveW, scale, fgColor);

                string caption = _state.HandsFree
                    ? Strings.T("Esc to cancel", "Esc 取消")
                    : Strings.T("Live preview", "实时预览");
                float capLeft = waveLeft + waveW + 12f * scale;
                DrawTextBox(
                    graphics,
                    caption,
                    capLeft,
                    54f * scale,
                    pxW - capLeft - padX,
                    28f * scale,
                    11.5f * scale,
                    align: 2,
                    lineAlign: 1,
                    noWrap: true,
                    mutedFgColor);
            }
            else
            {
                DrawCapsule(graphics, 0.5f, 0.5f, pxW - 1f, pxH - 1f, bgColor, borderColor, scale);

                // Left status badge dot / glyph
                float padX = 16f * scale;
                float centerY = pxH / 2f;
                DrawStatusIcon(graphics, padX, centerY, scale, accentColor, _state.Kind);

                float contentLeft = padX + 22f * scale;
                float contentW = pxW - contentLeft - 16f * scale;

                if (_state.Kind == HudStateKind.Recording)
                {
                    DrawWaveform(graphics, contentLeft, centerY, contentW, scale, fgColor);
                }
                else if (_state.Kind is HudStateKind.Transcribing or HudStateKind.Polishing or HudStateKind.Done)
                {
                    double frac = _state.Kind == HudStateKind.Done ? 1.0 : Math.Clamp(_state.Progress, 0.06, 0.96);
                    DrawProgressBar(graphics, contentLeft, centerY, contentW, scale, trackColor, accentColor, (float)frac);
                }
                else if (!string.IsNullOrWhiteSpace(_state.Message))
                {
                    DrawTextBox(graphics, _state.Message!, contentLeft, 0f, contentW, pxH, 12.5f * scale, align: 0, lineAlign: 1, noWrap: true, fgColor);
                }
            }

            var dstPt = new POINT { X = x, Y = y };
            var size = new SIZE { cx = pxW, cy = pxH };
            var srcPt = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA,
            };

            // Update bitmap content before making the layered window visible to prevent 1-frame empty flash.
            UpdateLayeredWindow(_hwnd, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
            SetWindowPos(_hwnd, HWND_TOPMOST, x, y, pxW, pxH, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        finally
        {
            if (graphics != IntPtr.Zero) GdipDeleteGraphics(graphics);
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void DrawRoundedRect(
        IntPtr g,
        float x,
        float y,
        float w,
        float h,
        float radius,
        uint fill,
        uint stroke,
        float scale)
    {
        float d = Math.Min(Math.Min(w, h), radius * 2f);
        if (GdipCreatePath(0, out IntPtr path) != 0) return;
        try
        {
            GdipAddPathArc(path, x, y, d, d, 180, 90);
            GdipAddPathArc(path, x + w - d, y, d, d, 270, 90);
            GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0, 90);
            GdipAddPathArc(path, x, y + h - d, d, d, 90, 90);
            GdipClosePathFigure(path);

            if (GdipCreateSolidFill(fill, out IntPtr brush) == 0)
            {
                try { GdipFillPath(g, brush, path); }
                finally { GdipDeleteBrush(brush); }
            }
            if (GdipCreatePen1(stroke, 1f * scale, 2 /* UnitPixel */, out IntPtr pen) == 0)
            {
                try { GdipDrawPath(g, pen, path); }
                finally { GdipDeletePen(pen); }
            }
        }
        finally
        {
            GdipDeletePath(path);
        }
    }

    private static void DrawCapsule(IntPtr g, float x, float y, float w, float h, uint fill, uint stroke, float scale)
    {
        float d = Math.Min(w, h);
        if (GdipCreatePath(0, out IntPtr path) != 0) return;
        try
        {
            GdipAddPathArc(path, x, y, d, d, 90, 180);
            GdipAddPathArc(path, x + w - d, y, d, d, 270, 180);
            GdipClosePathFigure(path);

            if (GdipCreateSolidFill(fill, out IntPtr brush) == 0)
            {
                try { GdipFillPath(g, brush, path); }
                finally { GdipDeleteBrush(brush); }
            }
            if (GdipCreatePen1(stroke, 1f * scale, 2 /* UnitPixel */, out IntPtr pen) == 0)
            {
                try { GdipDrawPath(g, pen, path); }
                finally { GdipDeletePen(pen); }
            }
        }
        finally
        {
            GdipDeletePath(path);
        }
    }

    private static void DrawStatusIcon(IntPtr g, float left, float centerY, float scale, uint color, HudStateKind kind)
    {
        if (kind == HudStateKind.Done)
        {
            if (GdipCreatePen1(color, 2.2f * scale, 2, out IntPtr pen) == 0)
            {
                try
                {
                    GdipDrawLine(g, pen, left + 1f * scale, centerY + 0.5f * scale, left + 5f * scale, centerY + 4.5f * scale);
                    GdipDrawLine(g, pen, left + 5f * scale, centerY + 4.5f * scale, left + 12f * scale, centerY - 4f * scale);
                }
                finally { GdipDeletePen(pen); }
            }
            return;
        }

        float r = kind == HudStateKind.Recording ? 5f * scale : 4.5f * scale;
        uint dotColor = kind == HudStateKind.Recording ? 0xFF_EF4444 : color;
        if (GdipCreateSolidFill(dotColor, out IntPtr brush) == 0)
        {
            try { GdipFillEllipse(g, brush, left + 1f * scale, centerY - r, r * 2f, r * 2f); }
            finally { GdipDeleteBrush(brush); }
        }
    }

    private void DrawWaveform(IntPtr g, float left, float centerY, float width, float scale, uint color)
    {
        float barW = 3f * scale;
        float gap = (width - BarCount * barW) / Math.Max(1, BarCount - 1);
        float[]? levels = _state.Levels;
        if (GdipCreateSolidFill(color, out IntPtr brush) != 0) return;
        try
        {
            for (int i = 0; i < BarCount; i++)
            {
                float h;
                if (_state.MicReady && levels != null && i < levels.Length)
                {
                    h = (4f + Math.Clamp(levels[i], 0f, 1f) * 16f) * scale;
                }
                else
                {
                    // Gentle sweep while the microphone opens.
                    double wave = 0.5 + 0.5 * Math.Sin(_animPhase * 6.0 - i * 0.45);
                    h = (float)(4.0 + wave * 6.0) * scale;
                }
                float bx = left + i * (barW + gap);
                float by = centerY - h / 2f;
                FillRoundedPill(g, brush, bx, by, barW, h);
            }
        }
        finally
        {
            GdipDeleteBrush(brush);
        }
    }

    private static void DrawProgressBar(IntPtr g, float left, float centerY, float width, float scale, uint track, uint fill, float fraction)
    {
        float h = 6f * scale;
        float y = centerY - h / 2f;
        if (GdipCreateSolidFill(track, out IntPtr trackBrush) == 0)
        {
            try { FillRoundedPill(g, trackBrush, left, y, width, h); }
            finally { GdipDeleteBrush(trackBrush); }
        }
        float fw = Math.Max(h, width * fraction);
        if (GdipCreateSolidFill(fill, out IntPtr fillBrush) == 0)
        {
            try { FillRoundedPill(g, fillBrush, left, y, fw, h); }
            finally { GdipDeleteBrush(fillBrush); }
        }
    }

    private static void FillRoundedPill(IntPtr g, IntPtr brush, float x, float y, float w, float h)
    {
        float d = Math.Min(w, h);
        if (GdipCreatePath(0, out IntPtr path) != 0) return;
        try
        {
            if (w >= h)
            {
                GdipAddPathArc(path, x, y, d, d, 90, 180);
                GdipAddPathArc(path, x + w - d, y, d, d, 270, 180);
            }
            else
            {
                GdipAddPathArc(path, x, y, d, d, 180, 180);
                GdipAddPathArc(path, x, y + h - d, d, d, 0, 180);
            }
            GdipClosePathFigure(path);
            GdipFillPath(g, brush, path);
        }
        finally
        {
            GdipDeletePath(path);
        }
    }

    private static void DrawTextBox(
        IntPtr g,
        string text,
        float left,
        float top,
        float width,
        float height,
        float fontSizePx,
        int align,
        int lineAlign,
        bool noWrap,
        uint color)
    {
        if (GdipCreateFontFamilyFromName("Segoe UI Variable Text", IntPtr.Zero, out IntPtr family) != 0
            && GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out family) != 0)
        {
            return;
        }
        try
        {
            if (GdipCreateFont(family, fontSizePx, 0, 2 /* UnitPixel */, out IntPtr font) != 0) return;
            try
            {
                int formatFlags = noWrap ? 0x00001000 /* StringFormatFlagsNoWrap */ : 0;
                if (GdipCreateStringFormat(formatFlags, 0, out IntPtr fmt) != 0) return;
                try
                {
                    GdipSetStringFormatAlign(fmt, align);
                    GdipSetStringFormatLineAlign(fmt, lineAlign);
                    GdipSetStringFormatTrimming(fmt, 3); // ellipsis character
                    if (GdipCreateSolidFill(color, out IntPtr brush) == 0)
                    {
                        try
                        {
                            var rect = new RectF { X = left, Y = top, Width = width, Height = height };
                            GdipDrawString(g, text, text.Length, font, ref rect, fmt, brush);
                        }
                        finally { GdipDeleteBrush(brush); }
                    }
                }
                finally { GdipDeleteStringFormat(fmt); }
            }
            finally { GdipDeleteFont(font); }
        }
        finally
        {
            GdipDeleteFontFamily(family);
        }
    }
}
