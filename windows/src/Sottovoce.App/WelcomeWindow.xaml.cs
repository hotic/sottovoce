using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sottovoce.Core;

namespace Sottovoce.App;

public sealed partial class WelcomeWindow : Window
{
    private readonly Preferences _prefs;
    private readonly Transcriber _transcriber;
    private readonly LocalServerManager _localServer;
    private readonly Action<bool> _onSettingsChanged;
    private readonly Action _openSettings;
    private bool _loading;

    internal WelcomeWindow(
        Preferences prefs,
        Transcriber transcriber,
        LocalServerManager localServer,
        Action<bool> onSettingsChanged,
        Action openSettings)
    {
        _prefs = prefs;
        _transcriber = transcriber;
        _localServer = localServer;
        _onSettingsChanged = onSettingsChanged;
        _openSettings = openSettings;

        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        if (File.Exists(WindowInterop.AppIconPath))
        {
            AppWindow.SetIcon(WindowInterop.AppIconPath);
        }
        WindowInterop.SetMinSize(this, 500, 560);
        WindowInterop.ResizeAndCenter(this, 560, 660);

        ApplyLocalization();
        Populate();

        _localServer.StateChanged += OnLocalStateChanged;
        Closed += (_, _) => _localServer.StateChanged -= OnLocalStateChanged;
    }

    public void ShowAndActivate()
    {
        Activate();
        Native.ForceForeground(WindowInterop.Hwnd(this));
    }

    private void ApplyLocalization()
    {
        Title = Strings.T("Welcome to Sottovoce", "欢迎使用 Sottovoce");
        HeadingText.Text = Strings.T("Welcome to Sottovoce", "欢迎使用 Sottovoce");
        SubtitleText.Text = Strings.T(
            "Hold a key, speak, let go. Your words land where the cursor is.",
            "按住一个键说话，松手，文字就落在光标所在的位置。");
        ModeHeader.Text = Strings.T("1. Choose transcription service", "1. 选择语音识别服务");
        RemoteOption.Content = Strings.T("Connect to Remote Server (instant)", "连接远程服务端（免下载，即连即用）");
        LocalOption.Content = Strings.T("Run Locally on This PC", "在本机运行内置服务");
        RemoteHintText.Text = Strings.T(
            "Connect to a Sottovoce server on your Mac, Linux machine, or LAN / Tailscale — no local GPU or download required.",
            "直连局域网或 Tailscale 上的 Mac / Linux 服务端，无需显卡也无需下载大模型。");
        WelcomeRemoteUrl.Header = Strings.T("Server address", "服务端地址");
        WelcomeRemoteToken.Header = Strings.T("Bearer token (SOTTOVOCE_TOKEN)", "访问令牌（SOTTOVOCE_TOKEN）");
        WelcomeTestRemoteBtn.Content = Strings.T("Connect & Test", "连接并测试");
        LocalHintText.Text = Strings.T(
            "Downloaded once into ~/.cache/huggingface/hub. 0.6B is recommended for CPU; 1.7B gives highest accuracy.",
            "模型只需下载一次，保存在 ~/.cache/huggingface/hub。纯 CPU 推荐 0.6B，追求最高精度可选 1.7B。");
        DownloadBtn.Content = Strings.T("Download Model", "下载模型");
        BackgroundBtn.Content = Strings.T("Download in Background", "后台下载");
        TryHeader.Text = Strings.T("2. Try it out", "2. 试一下");
        string key = Strings.TriggerName(_prefs.TriggerKey);
        TryHint.Text = Strings.T(
            $"Click the box below, hold {key}, say something, then release.",
            $"点进下面的输入框，按住 {key} 说句话，然后松手。");
        TryBox.PlaceholderText = Strings.T($"Hold {key} and speak…", $"按住 {key} 说话…");
        OpenSettingsBtn.Content = Strings.T("Open Settings…", "打开设置…");
        FinishBtn.Content = Strings.T("Get Started", "开始使用");
    }

    private void Populate()
    {
        _loading = true;
        try
        {
            // Highlight Remote mode cleanly on first launch if no local model is already cached.
            bool hasLocal = LocalModelCache.IsComplete(_prefs.Model);
            if (!_prefs.Onboarded && !hasLocal && string.IsNullOrWhiteSpace(_prefs.RemoteUrl))
            {
                ModeRadio.SelectedIndex = 0;
            }
            else
            {
                ModeRadio.SelectedIndex = _prefs.Connection == ConnectionMode.Remote ? 0 : 1;
            }

            WelcomeRemoteUrl.Text = _prefs.RemoteUrl;
            WelcomeRemoteToken.Password = _prefs.RemoteToken;

            WelcomeModelCombo.Items.Clear();
            WelcomeModelCombo.Items.Add(new ComboBoxItem { Content = Strings.ModelTitle(SpeechModels.Qwen06B), Tag = SpeechModels.Qwen06B });
            WelcomeModelCombo.Items.Add(new ComboBoxItem { Content = Strings.ModelTitle(SpeechModels.Qwen17B), Tag = SpeechModels.Qwen17B });
            WelcomeModelCombo.SelectedIndex = _prefs.Model == SpeechModels.Qwen17B ? 1 : 0;

            UpdatePanels();
            RenderLocalState(_localServer.Snapshot);
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdatePanels()
    {
        bool remote = ModeRadio.SelectedIndex == 0;
        RemoteSetupPanel.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        LocalSetupPanel.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ModeRadio_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        bool remote = ModeRadio.SelectedIndex == 0;
        var next = remote ? ConnectionMode.Remote : ConnectionMode.Local;
        bool changed = _prefs.Connection != next;
        _prefs.Connection = next;
        UpdatePanels();
        _onSettingsChanged(changed);
    }

    private async void TestRemote_Click(object sender, RoutedEventArgs e)
    {
        _prefs.Connection = ConnectionMode.Remote;
        _prefs.RemoteUrl = WelcomeRemoteUrl.Text.Trim();
        _prefs.RemoteToken = WelcomeRemoteToken.Password.Trim();
        _onSettingsChanged(true);

        WelcomeRemoteStatus.Text = Strings.T("Checking…", "连接测试中…");
        var res = await _transcriber.CheckAsync(_prefs.EffectiveServerUrl, _prefs.EffectiveToken);
        WelcomeRemoteStatus.Text = res.Kind switch
        {
            ServiceStatusKind.Ready => Strings.T(
                $"Ready · {res.ModelId ?? "connected"}",
                $"已就绪 · {res.ModelId ?? "连接成功"}"),
            ServiceStatusKind.Unauthorized => Strings.T("Invalid token", "令牌错误"),
            _ => Strings.T("Cannot reach server", "无法连接服务端"),
        };
    }

    private void WelcomeModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || WelcomeModelCombo.SelectedItem is not ComboBoxItem { Tag: string repo }) return;
        _prefs.Model = repo;
        _onSettingsChanged(false);
        RenderLocalState(_localServer.Snapshot);
    }

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        _prefs.Connection = ConnectionMode.Local;
        _onSettingsChanged(false);
        if (_localServer.Snapshot.Kind == LocalServerStateKind.DownloadFailed || _localServer.Snapshot.Kind == LocalServerStateKind.Failed)
        {
            _localServer.Retry();
        }
        else
        {
            _localServer.ApproveDownload();
        }
    }

    private void Background_Click(object sender, RoutedEventArgs e)
    {
        _prefs.Onboarded = true;
        _prefs.Save();
        Close();
    }

    private void OnLocalStateChanged(LocalServerSnapshot snap)
    {
        DispatcherQueue.TryEnqueue(() => RenderLocalState(snap));
    }

    private void RenderLocalState(LocalServerSnapshot snap)
    {
        WelcomeDownloadBar.Visibility = Visibility.Collapsed;
        BackgroundBtn.Visibility = Visibility.Collapsed;
        DownloadBtn.IsEnabled = true;

        switch (snap.Kind)
        {
            case LocalServerStateKind.NeedsDownload:
                bool includePreview = _prefs.LivePreview || _prefs.ShareServer;
                DownloadBtn.Content = Strings.T(
                    $"Download ({SpeechModels.ApproximateSize(_prefs.Model, includePreview)})",
                    $"下载模型（{SpeechModels.ApproximateSize(_prefs.Model, includePreview)}）");
                WelcomeLocalStatus.Text = Strings.T("Ready to download.", "点击按钮开始下载模型。");
                break;

            case LocalServerStateKind.Downloading:
                int pct = _localServer.DownloadPercent();
                DownloadBtn.IsEnabled = false;
                BackgroundBtn.Visibility = Visibility.Visible;
                WelcomeDownloadBar.Value = pct;
                WelcomeDownloadBar.Visibility = Visibility.Visible;
                WelcomeLocalStatus.Text = snap.DownloadTotal > 0
                    ? Strings.T(
                        $"Downloading… {pct}% ({snap.DownloadDone / 1e9:0.00} / {snap.DownloadTotal / 1e9:0.00} GB)",
                        $"正在下载… {pct}%（{snap.DownloadDone / 1e9:0.00} / {snap.DownloadTotal / 1e9:0.00} GB）")
                    : Strings.T("Preparing download…", "准备下载中…");
                break;

            case LocalServerStateKind.DownloadFailed:
                DownloadBtn.Content = Strings.T("Retry Download", "重试下载");
                WelcomeLocalStatus.Text = Strings.T($"Download failed: {snap.Error}", $"下载失败：{snap.Error}");
                break;

            case LocalServerStateKind.Starting:
                DownloadBtn.IsEnabled = false;
                WelcomeLocalStatus.Text = Strings.T("Starting local server and loading model…", "正在启动本机服务并加载模型…");
                break;

            case LocalServerStateKind.Running:
            case LocalServerStateKind.External:
                DownloadBtn.IsEnabled = false;
                WelcomeLocalStatus.Text = Strings.T(
                    $"Ready · {snap.ModelId} ({snap.Backend}/{snap.Device})",
                    $"已就绪 · {snap.ModelId}（{snap.Backend}/{snap.Device}）");
                break;

            case LocalServerStateKind.Failed:
                DownloadBtn.Content = Strings.T("Retry", "重试");
                WelcomeLocalStatus.Text = Strings.T($"Server stopped: {snap.Error}", $"服务停止：{snap.Error}");
                break;
        }
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        _openSettings();
    }

    private void Finish_Click(object sender, RoutedEventArgs e)
    {
        if (ModeRadio.SelectedIndex == 0)
        {
            _prefs.Connection = ConnectionMode.Remote;
            _prefs.RemoteUrl = WelcomeRemoteUrl.Text.Trim();
            _prefs.RemoteToken = WelcomeRemoteToken.Password.Trim();
        }
        _prefs.Onboarded = true;
        _onSettingsChanged(false);
        Close();
    }
}
