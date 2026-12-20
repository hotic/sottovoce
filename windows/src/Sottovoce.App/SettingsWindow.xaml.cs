using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sottovoce.Core;

namespace Sottovoce.App;

public sealed partial class SettingsWindow : Window
{
    private readonly Preferences _prefs;
    private readonly Transcriber _transcriber;
    private readonly TextPolisher _polisher;
    private readonly LocalServerManager _localServer;
    private readonly DictationCoordinator _coordinator;
    private readonly Action<bool> _onSettingsChanged;
    private readonly List<AudioInputDevice> _devices = [];
    private ServiceCheckResult? _lastServiceCheck;
    private bool _loading;

    internal SettingsWindow(
        Preferences prefs,
        Transcriber transcriber,
        TextPolisher polisher,
        LocalServerManager localServer,
        DictationCoordinator coordinator,
        Action<bool> onSettingsChanged)
    {
        _prefs = prefs;
        _transcriber = transcriber;
        _polisher = polisher;
        _localServer = localServer;
        _coordinator = coordinator;
        _onSettingsChanged = onSettingsChanged;

        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        if (File.Exists(WindowInterop.AppIconPath))
        {
            AppWindow.SetIcon(WindowInterop.AppIconPath);
        }
        WindowInterop.SetMinSize(this, 680, 520);
        WindowInterop.ResizeAndCenter(this, 780, 620);

        ApplyLocalization();
        PopulateControls();
        _localServer.StateChanged += OnLocalServerStateChanged;
        Closed += (_, _) => _localServer.StateChanged -= OnLocalServerStateChanged;

        Nav.SelectedItem = NavGeneral;
        ShowPage("general");
        _ = RefreshServiceStatusAsync();
    }

    public void ShowAndActivate()
    {
        RefreshLastText();
        Activate();
        Native.ForceForeground(WindowInterop.Hwnd(this));
    }

    public void RefreshLastText()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            LastTextBlock.Text = string.IsNullOrWhiteSpace(_coordinator.LastText) ? "—" : _coordinator.LastText;
        });
    }

    private void ApplyLocalization()
    {
        Title = Strings.T("Sottovoce Settings", "Sottovoce 设置");
        AppTitleBar.Subtitle = Strings.T("Settings", "设置");
        NavGeneral.Content = Strings.T("General", "通用");
        NavShortcut.Content = Strings.T("Shortcut", "快捷键");
        NavDictation.Content = Strings.T("Dictation", "听写");
        NavPolish.Content = Strings.T("Smart Summary", "整理");
        NavServer.Content = Strings.T("Server", "服务");

        ServiceStatusTitle.Text = Strings.T("Transcription Service", "识别服务");
        RefreshStatusButton.Content = Strings.T("Refresh", "刷新");
        AutoStartLabel.Text = Strings.T("Launch at Windows logon", "登录 Windows 时启动");
        AutoStartDesc.Text = Strings.T("Start Sottovoce in the system tray when you sign in", "登录系统后在托盘后台运行 Sottovoce");
        LastTextHeader.Text = Strings.T("Last transcription", "最近一次识别");

        TriggerKeyLabel.Text = Strings.T("Hold to talk", "按住说话");
        TriggerKeyDesc.Text = Strings.T("Hold to dictate, release to finish. Right Ctrl avoids AltGr conflicts.", "按住说话、松手结束；默认右 Ctrl，避免与 AltGr 冲突");
        TapToggleLabel.Text = Strings.T("Tap for hands-free", "轻按开启免提");
        TapToggleDesc.Text = Strings.T("Tap once to start, tap again to finish, Esc to cancel", "点一下开始，再点一下结束，Esc 取消");

        MicLabel.Text = Strings.T("Microphone", "麦克风");
        MicDesc.Text = Strings.T("Input device used for dictation", "用于语音输入的默认麦克风");
        LivePreviewLabel.Text = Strings.T("Live preview", "实时预览");
        LivePreviewDesc.Text = Strings.T(
            "Show live draft text in the HUD while speaking using the fast SenseVoice model",
            "说话时用快速 SenseVoice 模型在浮窗里实时出字");
        PunctLabel.Text = Strings.T("Punctuation", "标点设置");
        PunctDesc.Text = Strings.T("Applied when Smart Summary is off or skipped", "关闭或跳过智能总结时生效");
        ClipboardLabel.Text = Strings.T("Keep result on clipboard", "识别结果留在剪贴板");
        ClipboardDesc.Text = Strings.T("Preserves dictated text if pasting is blocked (e.g. elevated windows)", "遇到管理员窗口等无法粘贴的情况时保留文字");
        HotwordsHeader.Text = Strings.T("Hotwords & replacements", "热词与替换规则");
        SaveHotwordsButton.Content = Strings.T("Save hotwords", "保存热词");

        PolishEnableLabel.Text = Strings.T("Smart summary", "智能总结");
        PolishEnableDesc.Text = Strings.T("Remove filler words, self-corrections, and format clean text", "用快速模型去口语、纠错并整理排版");
        PolishModeLabel.Text = Strings.T("Processing mode", "整理方式");
        PolishModeDesc.Text = Strings.T("Run via configured gateway or delegate to the remote Sottovoce server", "本机直连网关或交由远程 Sottovoce 服务端统一整理");
        TestPolishButton.Content = Strings.T("Test", "测试");
        TestRemotePolishButton.Content = Strings.T("Test remote polish", "测试远程整理");

        ConnLabel.Text = Strings.T("Connection", "连接方式");
        ConnDesc.Text = Strings.T("Use a remote Mac/Linux/PC Sottovoce server or run locally on this PC", "连接远程 Mac/Linux/PC 服务，或在本机运行内置服务");
        TestRemoteButton.Content = Strings.T("Test connection", "测试连接");
    }

    private void PopulateControls()
    {
        _loading = true;
        try
        {
            AutoStartToggle.IsOn = AutoStart.Enabled;
            LastTextBlock.Text = string.IsNullOrWhiteSpace(_coordinator.LastText) ? "—" : _coordinator.LastText;

            TriggerCombo.Items.Clear();
            foreach (TriggerKeyOption opt in Enum.GetValues<TriggerKeyOption>())
            {
                TriggerCombo.Items.Add(new ComboBoxItem { Content = Strings.TriggerName(opt), Tag = opt });
            }
            SelectByTag(TriggerCombo, _prefs.TriggerKey);
            TapToggleSwitch.IsOn = _prefs.TapToToggle;

            _devices.Clear();
            _devices.AddRange(WasapiRecorder.ListInputDevices());
            MicCombo.Items.Clear();
            MicCombo.Items.Add(new ComboBoxItem { Content = Strings.T("Automatic (System Default)", "自动（系统默认）"), Tag = "" });
            foreach (var d in _devices)
            {
                MicCombo.Items.Add(new ComboBoxItem { Content = d.Name, Tag = d.Id });
            }
            SelectByTag(MicCombo, _prefs.MicrophoneId);
            LivePreviewToggle.IsOn = _prefs.LivePreview;

            PunctCombo.Items.Clear();
            foreach (PunctuationMode mode in Enum.GetValues<PunctuationMode>())
            {
                PunctCombo.Items.Add(new ComboBoxItem { Content = Strings.PunctuationName(mode), Tag = mode });
            }
            SelectByTag(PunctCombo, _prefs.Punctuation);
            ClipboardToggle.IsOn = _prefs.CopyToClipboard;

            PolishToggle.IsOn = _prefs.SmartSummaryEnabled;
            PolishModeCombo.Items.Clear();
            PolishModeCombo.Items.Add(new ComboBoxItem { Content = Strings.T("This PC", "本机网关"), Tag = PolishMode.Local });
            PolishModeCombo.Items.Add(new ComboBoxItem { Content = Strings.T("Remote Server", "远程服务端"), Tag = PolishMode.Remote });
            SelectByTag(PolishModeCombo, _prefs.SmartSummaryMode);

            PolishUrlBox.Text = _prefs.SmartSummaryUrl;
            PolishKeyBox.Password = _prefs.SmartSummaryApiKey;
            PolishModelBox.Text = _prefs.SmartSummaryModel;
            PolishMinSecBox.Value = Math.Clamp(_prefs.SmartSummaryMinSeconds, 0, 30);
            PolishFastUrlBox.Text = _prefs.SmartSummaryFastUrl;
            PolishFastModelBox.Text = _prefs.SmartSummaryFastModel;

            ConnCombo.Items.Clear();
            ConnCombo.Items.Add(new ComboBoxItem { Content = Strings.T("Remote Server", "远程服务"), Tag = ConnectionMode.Remote });
            ConnCombo.Items.Add(new ComboBoxItem { Content = Strings.T("This PC (Local)", "本机内置服务"), Tag = ConnectionMode.Local });
            SelectByTag(ConnCombo, _prefs.Connection);

            RemoteUrlBox.Text = _prefs.RemoteUrl;
            RemoteTokenBox.Password = _prefs.RemoteToken;

            ModelCombo.Items.Clear();
            ModelCombo.Items.Add(new ComboBoxItem { Content = Strings.ModelTitle(SpeechModels.Qwen06B), Tag = SpeechModels.Qwen06B });
            ModelCombo.Items.Add(new ComboBoxItem { Content = Strings.ModelTitle(SpeechModels.Qwen17B), Tag = SpeechModels.Qwen17B });
            SelectByTag(ModelCombo, _prefs.Model == SpeechModels.Qwen17B ? SpeechModels.Qwen17B : SpeechModels.Qwen06B);

            PortBox.Value = _prefs.EffectivePort;
            ShareToggle.IsOn = _prefs.ShareServer;

            UpdateModeDependentPanels();
            RenderLocalServerSnapshot(_localServer.Snapshot);
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateModeDependentPanels()
    {
        bool isRemote = _prefs.Connection == ConnectionMode.Remote;
        RemoteServerPanel.Visibility = isRemote ? Visibility.Visible : Visibility.Collapsed;
        LocalServerPanel.Visibility = isRemote ? Visibility.Collapsed : Visibility.Visible;

        // Clear config ownership boundary: hotwords.txt belongs to the server, not the remote client.
        if (isRemote)
        {
            HotwordsNote.Text = Strings.T(
                "In Remote mode, hotwords and replacement rules are managed on the remote Sottovoce server.",
                "远程模式下，热词与替换规则由远程 Sottovoce 服务端统一管理（此处只读）。");
            HotwordsBox.IsReadOnly = true;
            SaveHotwordsButton.IsEnabled = false;
        }
        else
        {
            HotwordsNote.Text = Strings.T(
                $"Applies immediately to the local server ({HotwordsStore.FilePath()}). One term per line, or `regex => replacement`.",
                $"立即对本机服务生效（{HotwordsStore.FilePath()}）。每行一个热词，或写 `正则 => 替换词`。");
            HotwordsBox.IsReadOnly = false;
            HotwordsBox.Text = HotwordsStore.Load();
            SaveHotwordsButton.IsEnabled = true;
        }

        bool remotePolish = _prefs.SmartSummaryMode == PolishMode.Remote;
        PolishLocalPanel.Visibility = remotePolish ? Visibility.Collapsed : Visibility.Visible;
        PolishRemoteCard.Visibility = remotePolish ? Visibility.Visible : Visibility.Collapsed;
        if (remotePolish)
        {
            PolishRemoteInfo.Text = isRemote
                ? Strings.T(
                    "Reuses the remote server address and token configured under Settings › Server.",
                    "直接复用「设置 › 服务」里的远程地址和令牌，由远程机器统一执行润色。")
                : Strings.T(
                    "Switch Connection to Remote Server in Settings › Server to delegate Smart Summary.",
                    "请在「设置 › 服务」切换为远程服务后再启用远程润色。");
        }

        ShareInfoPanel.Visibility = _prefs.ShareServer ? Visibility.Visible : Visibility.Collapsed;
        if (_prefs.ShareServer)
        {
            var ips = LocalServerManager.LocalNetworkAddresses();
            string addrList = ips.Count > 0
                ? string.Join(", ", ips.Select(ip => $"http://{ip}:{_prefs.EffectivePort}"))
                : Strings.T("No LAN/Tailscale IPv4 address detected", "未检测到局域网或 Tailscale IPv4 地址");
            ShareAddressesText.Text = Strings.T($"Addresses: {addrList}", $"共享地址：{addrList}");
            ShareTokenText.Text = Strings.T($"Token: {_prefs.EnsureShareToken()}", $"共享令牌：{_prefs.EnsureShareToken()}");
        }
        UpdateLivePreviewNote();
    }

    private void OnLocalServerStateChanged(LocalServerSnapshot snap)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            RenderLocalServerSnapshot(snap);
            _ = RefreshServiceStatusAsync();
        });
    }

    private void RenderLocalServerSnapshot(LocalServerSnapshot snap)
    {
        DownloadProgressBar.Visibility = Visibility.Collapsed;
        LocalActionButton.Visibility = Visibility.Collapsed;

        switch (snap.Kind)
        {
            case LocalServerStateKind.NeedsDownload:
                bool includePreview = _prefs.LivePreview || _prefs.ShareServer;
                LocalStateDetail.Text = Strings.T(
                    $"Model not downloaded yet ({SpeechModels.ApproximateSize(_prefs.Model, includePreview)}). Stored in {LocalModelCache.RootDir()}",
                    $"尚未下载模型（约 {SpeechModels.ApproximateSize(_prefs.Model, includePreview)}），缓存目录：{LocalModelCache.RootDir()}");
                LocalActionButton.Content = Strings.T("Download", "下载模型");
                LocalActionButton.Visibility = Visibility.Visible;
                break;

            case LocalServerStateKind.Downloading:
                int pct = _localServer.DownloadPercent();
                LocalStateDetail.Text = snap.DownloadTotal > 0
                    ? Strings.T(
                        $"Downloading model… {pct}% ({snap.DownloadDone / 1e9:0.00} / {snap.DownloadTotal / 1e9:0.00} GB)",
                        $"正在下载模型… {pct}%（{snap.DownloadDone / 1e9:0.00} / {snap.DownloadTotal / 1e9:0.00} GB）")
                    : Strings.T("Preparing download…", "准备下载中…");
                DownloadProgressBar.Value = pct;
                DownloadProgressBar.Visibility = Visibility.Visible;
                break;

            case LocalServerStateKind.DownloadFailed:
                LocalStateDetail.Text = Strings.T($"Download failed: {snap.Error}", $"下载失败：{snap.Error}");
                LocalActionButton.Content = Strings.T("Retry", "重试");
                LocalActionButton.Visibility = Visibility.Visible;
                break;

            case LocalServerStateKind.Starting:
                LocalStateDetail.Text = Strings.T("Starting local server and loading model…", "正在启动本机服务并加载模型…");
                break;

            case LocalServerStateKind.Running:
                LocalStateDetail.Text = Strings.T(
                    $"Running on port {_prefs.EffectivePort} · {snap.ModelId} ({snap.Backend}/{snap.Device})",
                    $"已在端口 {_prefs.EffectivePort} 运行 · {snap.ModelId}（{snap.Backend}/{snap.Device}）");
                break;

            case LocalServerStateKind.External:
                LocalStateDetail.Text = Strings.T(
                    $"Using existing server on port {_prefs.EffectivePort} · {snap.ModelId} ({snap.Backend}/{snap.Device})",
                    $"正在使用端口 {_prefs.EffectivePort} 上已运行的服务 · {snap.ModelId}（{snap.Backend}/{snap.Device}）");
                break;

            case LocalServerStateKind.Failed:
                LocalStateDetail.Text = Strings.T($"Stopped: {snap.Error}", $"已停止：{snap.Error}");
                LocalActionButton.Content = Strings.T("Retry", "重试");
                LocalActionButton.Visibility = Visibility.Visible;
                break;

            default:
                LocalStateDetail.Text = Strings.T("Inactive in Remote mode", "远程模式下未启用本机服务");
                break;
        }
        UpdateLivePreviewNote();
    }

    private void UpdateLivePreviewNote()
    {
        if (!_prefs.LivePreview)
        {
            LivePreviewNote.Visibility = Visibility.Collapsed;
            return;
        }

        string? note = null;
        if (_prefs.Connection == ConnectionMode.Remote)
        {
            if (_lastServiceCheck is { Kind: ServiceStatusKind.Ready, HasPreview: false })
            {
                note = Strings.T(
                    "The remote server has no preview model loaded. Start it with SenseVoiceSmall to enable live preview.",
                    "远程服务端未加载预览模型，实时预览暂不可用（请在服务端启用 SenseVoiceSmall）。");
            }
        }
        else
        {
            var snap = _localServer.Snapshot;
            if (snap.Kind == LocalServerStateKind.External && !snap.HasPreview)
            {
                note = Strings.T(
                    "The external server on this port has no preview model loaded.",
                    "当前端口上的外部服务端未加载预览模型。");
            }
            else if (snap.Kind == LocalServerStateKind.Downloading)
            {
                note = Strings.T(
                    "Downloading SenseVoiceSmall (~0.9 GB) for live preview…",
                    "正在下载实时预览模型 SenseVoiceSmall（约 0.9 GB）…");
            }
            else if (!LocalModelCache.IsComplete(SpeechModels.Preview))
            {
                note = Strings.T(
                    "Requires SenseVoiceSmall (~0.9 GB). Go to Settings › Server to download it.",
                    "需要额外下载 SenseVoiceSmall（约 0.9 GB），可在「设置 › 服务」中下载。");
            }
        }

        LivePreviewNote.Text = note ?? "";
        LivePreviewNote.Visibility = string.IsNullOrEmpty(note) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task RefreshServiceStatusAsync()
    {
        string url = _prefs.EffectiveServerUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            _lastServiceCheck = null;
            ServiceStatusDetail.Text = Strings.T("No server address set", "尚未配置服务地址");
            UpdateLivePreviewNote();
            return;
        }
        ServiceStatusDetail.Text = Strings.T("Checking…", "检测中…");
        ServiceCheckResult res = await _transcriber.CheckAsync(url, _prefs.EffectiveToken);
        _lastServiceCheck = res;
        string previewSuffix = res.HasPreview
            ? Strings.T(" · preview ready", " · 支持实时预览")
            : "";
        ServiceStatusDetail.Text = res.Kind switch
        {
            ServiceStatusKind.Ready => Strings.T(
                $"Connected · {url} · {res.ModelId ?? "ready"}" + (res.Backend != null ? $" ({res.Backend}/{res.Device})" : "") + previewSuffix,
                $"已连接 · {url} · {res.ModelId ?? "就绪"}" + (res.Backend != null ? $"（{res.Backend}/{res.Device}）" : "") + previewSuffix),
            ServiceStatusKind.Unauthorized => Strings.T($"Invalid bearer token for {url}", $"令牌无效：{url}"),
            _ => Strings.T($"Cannot reach {url}", $"无法连接到 {url}"),
        };
        UpdateLivePreviewNote();
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            ShowPage(tag);
        }
    }

    private void ShowPage(string tag)
    {
        GeneralPage.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
        ShortcutPage.Visibility = tag == "shortcut" ? Visibility.Visible : Visibility.Collapsed;
        DictationPage.Visibility = tag == "dictation" ? Visibility.Visible : Visibility.Collapsed;
        PolishPage.Visibility = tag == "polish" ? Visibility.Visible : Visibility.Collapsed;
        ServerPage.Visibility = tag == "server" ? Visibility.Visible : Visibility.Collapsed;

        PageTitle.Text = tag switch
        {
            "shortcut" => Strings.T("Shortcut", "快捷键"),
            "dictation" => Strings.T("Dictation", "听写"),
            "polish" => Strings.T("Smart Summary", "智能总结"),
            "server" => Strings.T("Server", "服务"),
            _ => Strings.T("General", "通用"),
        };
    }

    private void RefreshStatus_Click(object sender, RoutedEventArgs e) => _ = RefreshServiceStatusAsync();

    private void AutoStartToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try { AutoStart.Set(AutoStartToggle.IsOn); }
        catch { AutoStartToggle.IsOn = AutoStart.Enabled; }
    }

    private void TriggerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TriggerCombo.SelectedItem is not ComboBoxItem { Tag: TriggerKeyOption opt }) return;
        _prefs.TriggerKey = opt;
        _onSettingsChanged(false);
    }

    private void TapToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _prefs.TapToToggle = TapToggleSwitch.IsOn;
        _onSettingsChanged(false);
    }

    private void MicCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MicCombo.SelectedItem is not ComboBoxItem { Tag: string id }) return;
        _prefs.MicrophoneId = id;
        _onSettingsChanged(false);
    }

    private void LivePreviewToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _prefs.LivePreview = LivePreviewToggle.IsOn;
        _onSettingsChanged(false);
        UpdateLivePreviewNote();
        RenderLocalServerSnapshot(_localServer.Snapshot);
    }

    private void PunctCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || PunctCombo.SelectedItem is not ComboBoxItem { Tag: PunctuationMode mode }) return;
        _prefs.Punctuation = mode;
        _onSettingsChanged(false);
    }

    private void ClipboardToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _prefs.CopyToClipboard = ClipboardToggle.IsOn;
        _onSettingsChanged(false);
    }

    private void SaveHotwords_Click(object sender, RoutedEventArgs e)
    {
        if (_prefs.Connection != ConnectionMode.Local) return;
        try
        {
            HotwordsStore.Save(HotwordsBox.Text);
            HotwordsSavedText.Text = Strings.T("Saved", "已保存");
        }
        catch (Exception ex)
        {
            HotwordsSavedText.Text = ex.Message;
        }
    }

    private void PolishToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _prefs.SmartSummaryEnabled = PolishToggle.IsOn;
        _onSettingsChanged(false);
    }

    private void PolishModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || PolishModeCombo.SelectedItem is not ComboBoxItem { Tag: PolishMode mode }) return;
        _prefs.SmartSummaryMode = mode;
        UpdateModeDependentPanels();
        _onSettingsChanged(false);
    }

    private void PolishField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _prefs.SmartSummaryUrl = PolishUrlBox.Text.Trim();
        _prefs.SmartSummaryApiKey = PolishKeyBox.Password.Trim();
        _prefs.SmartSummaryModel = PolishModelBox.Text.Trim();
        _prefs.SmartSummaryFastUrl = PolishFastUrlBox.Text.Trim();
        _prefs.SmartSummaryFastModel = PolishFastModelBox.Text.Trim();
        _onSettingsChanged(false);
    }

    private void PolishMinSec_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue)) return;
        _prefs.SmartSummaryMinSeconds = Math.Clamp((int)args.NewValue, 0, 30);
        _onSettingsChanged(false);
    }

    private async void TestPolish_Click(object sender, RoutedEventArgs e)
    {
        PolishField_LostFocus(sender, e);
        TestPolishResult.Text = Strings.T("Testing…", "测试中…");
        try
        {
            string sample = Strings.T(
                "Um, let's meet tomorrow—no wait, Thursday at 3 PM.",
                "呃 明天不对 后天下午三点开会");
            string outText = await _polisher.PolishLocalAsync(
                sample, _prefs.MainPolishConfig(), _prefs.FastPolishConfig(), _prefs.SmartSummaryFastRequireLoaded);
            TestPolishResult.Text = outText;
        }
        catch (Exception ex)
        {
            TestPolishResult.Text = ex.Message;
        }
    }

    private async void TestRemotePolish_Click(object sender, RoutedEventArgs e)
    {
        TestRemotePolishResult.Text = Strings.T("Testing…", "测试中…");
        try
        {
            var status = await _polisher.CheckRemoteStatusAsync(_prefs.EffectiveServerUrl, _prefs.EffectiveToken);
            if (status == null)
            {
                TestRemotePolishResult.Text = Strings.T("Remote server unreachable or does not support polishing", "无法连接远程整理服务");
                return;
            }
            var outRes = await _polisher.PolishRemoteAsync(
                Strings.T("Um let's meet Thursday at 3.", "呃 后天下午三点见"),
                null,
                _prefs.EffectiveServerUrl,
                _prefs.EffectiveToken,
                force: true);
            TestRemotePolishResult.Text = $"{outRes.Text} ({outRes.ElapsedMs} ms)";
        }
        catch (Exception ex)
        {
            TestRemotePolishResult.Text = ex.Message;
        }
    }

    private void ConnCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ConnCombo.SelectedItem is not ComboBoxItem { Tag: ConnectionMode mode }) return;
        bool changed = _prefs.Connection != mode;
        _prefs.Connection = mode;
        UpdateModeDependentPanels();
        _onSettingsChanged(changed);
        _ = RefreshServiceStatusAsync();
    }

    private void RemoteField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _prefs.RemoteUrl = RemoteUrlBox.Text.Trim();
        _prefs.RemoteToken = RemoteTokenBox.Password.Trim();
        _onSettingsChanged(true);
    }

    private async void TestRemote_Click(object sender, RoutedEventArgs e)
    {
        RemoteField_LostFocus(sender, e);
        TestRemoteResult.Text = Strings.T("Checking…", "检测中…");
        var res = await _transcriber.CheckAsync(_prefs.EffectiveServerUrl, _prefs.EffectiveToken);
        TestRemoteResult.Text = res.Kind switch
        {
            ServiceStatusKind.Ready => Strings.T(
                $"Connected ({res.ModelId ?? "ok"})",
                $"连接正常（{res.ModelId ?? "就绪"}）"),
            ServiceStatusKind.Unauthorized => Strings.T("Invalid token", "令牌错误"),
            _ => Strings.T("Can't reach server", "无法连接服务端"),
        };
        _ = RefreshServiceStatusAsync();
    }

    private void ModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ModelCombo.SelectedItem is not ComboBoxItem { Tag: string repo }) return;
        _prefs.Model = repo;
        _onSettingsChanged(false);
        RenderLocalServerSnapshot(_localServer.Snapshot);
    }

    private void PortBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue)) return;
        int port = (int)args.NewValue;
        if (!Preferences.ValidPort(port)) return;
        _prefs.LocalPort = port;
        UpdateModeDependentPanels();
        _onSettingsChanged(true);
    }

    private void ShareToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _prefs.ShareServer = ShareToggle.IsOn;
        if (_prefs.ShareServer) _prefs.EnsureShareToken();
        UpdateModeDependentPanels();
        _onSettingsChanged(false);
    }

    private void LocalAction_Click(object sender, RoutedEventArgs e)
    {
        if (_localServer.Snapshot.Kind == LocalServerStateKind.NeedsDownload)
        {
            _localServer.ApproveDownload();
        }
        else
        {
            _localServer.Retry();
        }
    }

    private static void SelectByTag(ComboBox box, object target)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && Equals(item.Tag, target))
            {
                box.SelectedIndex = i;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }
}
