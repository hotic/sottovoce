using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Sottovoce.Core;
using static Sottovoce.App.Native;

namespace Sottovoce.App;

/// <summary>
/// Application entry point mirroring macOS `AppDelegate`:
/// single-instance tray process wiring `HotkeyMonitor`, `WasapiRecorder`, `LocalServerManager`,
/// `DictationCoordinator`, `HudOverlay`, and on-demand `SettingsWindow` / `WelcomeWindow`.
/// </summary>
public partial class App : Application
{
    private const string SinkTitle = "Sottovoce.MessageSink";
    private const int CommandSettings = 1;
    private const int CommandWelcome = 2;
    private static readonly int CommandMessage = RegisterWindowMessage("Sottovoce.Command");

    private Mutex? _instance;
    private MessageWindow? _sink;
    private Preferences? _prefs;
    private Transcriber? _transcriber;
    private TextPolisher? _polisher;
    private WasapiRecorder? _recorder;
    private HotkeyMonitor? _hotkeys;
    private TrayIcon? _tray;
    private HudOverlay? _hud;
    private LocalServerManager? _localServer;
    private DictationCoordinator? _coordinator;
    private SettingsWindow? _settings;
    private WelcomeWindow? _welcome;
    private bool _ready;
    private int _pendingCommand;

    public App()
    {
        InitializeComponent();
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) =>
        {
            Debug.WriteLine(e.Exception);
            // Do not blindly swallow fatal startup exceptions before tray/coordinator initialization completes;
            // doing so would leave a zombie process holding the single-instance mutex with no tray UI.
            if (_ready)
            {
                e.Handled = true;
                MessageBox(IntPtr.Zero, e.Exception.Message, "Sottovoce", MB_ICONWARNING);
            }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        string[] argv = Environment.GetCommandLineArgs();
        bool openSettings = argv.Contains("--settings");
        bool openWelcome = argv.Contains("--welcome");

        _instance = new Mutex(true, @"Local\Sottovoce.SingleInstance", out bool created);
        if (!created)
        {
            int cmd = openWelcome ? CommandWelcome : CommandSettings;
            // Retry briefly in case the primary instance acquired the mutex and is still creating MessageWindow.
            for (int attempt = 0; attempt < 10; attempt++)
            {
                IntPtr existing = FindWindow(null, SinkTitle);
                if (existing != IntPtr.Zero && PostMessage(existing, CommandMessage, new IntPtr(cmd), IntPtr.Zero))
                {
                    break;
                }
                Thread.Sleep(100);
            }
            Quit();
            return;
        }

        try
        {
            _prefs = Preferences.Load();
            _sink = new MessageWindow(SinkTitle);
            _sink.AddHook(OnCommand);
            TextInserter.SetClipboardOwner(_sink.Handle);

            _transcriber = new Transcriber();
            _polisher = new TextPolisher();
            _recorder = new WasapiRecorder();
            _hud = new HudOverlay();
            _localServer = new LocalServerManager(_prefs, _transcriber);
            _coordinator = new DictationCoordinator(_prefs, _transcriber, _polisher, _recorder, _hud, _localServer);
            _hotkeys = new HotkeyMonitor(_sink);
            _hotkeys.SetTrigger(_prefs.TriggerKey);
            _hotkeys.KeyEvent += evt => _coordinator?.HandleHotkey(evt);

            _localServer.StateChanged += _ => UpdateTrayTooltip();
            _coordinator.LastTextChanged += _ => _settings?.RefreshLastText();

            _tray = new TrayIcon(_sink);
            _tray.LeftClick += ShowSettings;
            _tray.MenuFactory = BuildTrayMenu;
            _tray.SetVisible(true);
            UpdateTrayTooltip();

            _localServer.Start();

            if (openWelcome || !_prefs.Onboarded)
            {
                ShowWelcome();
            }
            else if (openSettings)
            {
                ShowSettings();
            }

            _ready = true;
            if (_pendingCommand != 0)
            {
                RunCommand(_pendingCommand);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            MessageBox(IntPtr.Zero, ex.Message, "Sottovoce", MB_ICONWARNING);
            Quit();
        }
    }

    private IntPtr OnCommand(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != CommandMessage || CommandMessage == 0) return IntPtr.Zero;
        handled = true;
        int cmd = wParam.ToInt32();
        if (_ready) RunCommand(cmd);
        else _pendingCommand = cmd;
        return IntPtr.Zero;
    }

    private void RunCommand(int cmd)
    {
        if (cmd == CommandWelcome) ShowWelcome();
        else ShowSettings();
    }

    private List<TrayMenuItem> BuildTrayMenu()
    {
        var items = new List<TrayMenuItem>();
        string statusLine = BuildTrayStatusLine();
        items.Add(new TrayMenuItem(statusLine, Disabled: true));
        items.Add(TrayMenuItem.Separator);
        items.Add(new TrayMenuItem(Strings.T("Settings…", "设置…"), ShowSettings));
        items.Add(new TrayMenuItem(Strings.T("Welcome / Setup…", "欢迎引导…"), ShowWelcome));
        items.Add(TrayMenuItem.Separator);
        items.Add(new TrayMenuItem(Strings.T("Quit Sottovoce", "退出 Sottovoce"), Quit));
        return items;
    }

    private string BuildTrayStatusLine()
    {
        if (_prefs == null || _localServer == null) return "Sottovoce";
        if (_prefs.Connection == ConnectionMode.Remote)
        {
            string url = _prefs.EffectiveServerUrl;
            return string.IsNullOrEmpty(url)
                ? Strings.T("Remote: not configured", "远程：未配置地址")
                : Strings.T($"Remote: {url}", $"远程：{url}");
        }
        var snap = _localServer.Snapshot;
        return snap.Kind switch
        {
            LocalServerStateKind.Running => Strings.T("Local server: running", "本机服务：运行中"),
            LocalServerStateKind.External => Strings.T("Local server: external", "本机服务：外部运行中"),
            LocalServerStateKind.Downloading => Strings.T(
                $"Downloading model {_localServer.DownloadPercent()}%",
                $"模型下载中 {_localServer.DownloadPercent()}%"),
            LocalServerStateKind.NeedsDownload => Strings.T("Model not downloaded", "模型尚未下载"),
            LocalServerStateKind.Starting => Strings.T("Local server: starting…", "本机服务：启动中…"),
            LocalServerStateKind.Failed => Strings.T("Local server: stopped", "本机服务：已停止"),
            _ => "Sottovoce",
        };
    }

    private void UpdateTrayTooltip()
    {
        if (_tray == null || _prefs == null) return;
        string trigger = Strings.TriggerName(_prefs.TriggerKey);
        _tray.SetTooltip($"Sottovoce · {trigger} · {BuildTrayStatusLine()}");
    }

    internal void ApplySettingsChanged(bool connectionModeChanged)
    {
        if (_prefs == null) return;
        _prefs.Save();
        _hotkeys?.SetTrigger(_prefs.TriggerKey);
        if (connectionModeChanged)
        {
            _coordinator?.InvalidateActiveSessions();
        }
        _localServer?.NotifySettingsChanged();
        UpdateTrayTooltip();
    }

    internal void ShowSettings()
    {
        if (_prefs == null || _transcriber == null || _polisher == null || _localServer == null || _coordinator == null)
        {
            return;
        }
        if (_settings == null)
        {
            _settings = new SettingsWindow(_prefs, _transcriber, _polisher, _localServer, _coordinator, ApplySettingsChanged);
            _settings.Closed += (_, _) => _settings = null;
        }
        _settings.ShowAndActivate();
    }

    internal void ShowWelcome()
    {
        if (_prefs == null || _transcriber == null || _localServer == null)
        {
            return;
        }
        if (_welcome == null)
        {
            _welcome = new WelcomeWindow(_prefs, _transcriber, _localServer, ApplySettingsChanged, ShowSettings);
            _welcome.Closed += (_, _) => _welcome = null;
        }
        _welcome.ShowAndActivate();
    }

    private void Quit()
    {
        static void Safe(Action action)
        {
            try { action(); } catch { }
        }

        try
        {
            Safe(() => _settings?.Close());
            Safe(() => _welcome?.Close());
            Safe(() => _coordinator?.Dispose());
            Safe(() => _hotkeys?.Dispose());
            Safe(() => _recorder?.Dispose());
            Safe(() => _hud?.Dispose());
            Safe(() => _localServer?.Dispose());
            Safe(() => _tray?.Dispose());
            Safe(() => _polisher?.Dispose());
            Safe(() => _transcriber?.Dispose());
            Safe(() => TextInserter.SetClipboardOwner(IntPtr.Zero));
            Safe(() => _sink?.Dispose());
            Safe(() => _instance?.Dispose());
        }
        finally
        {
            Exit();
        }
    }
}
