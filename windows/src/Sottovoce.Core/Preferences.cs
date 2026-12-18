using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sottovoce.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectionMode
{
    Local,
    Remote,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PolishMode
{
    Local,
    Remote,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PunctuationMode
{
    Smart,
    Full,
    DropTrailing,
    Spaces,
}

/// <summary>
/// Global trigger key options on Windows. Defaults to Right Ctrl to avoid AltGr and menu-bar conflicts
/// on international keyboard layouts; Right Alt remains available as an explicit option.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TriggerKeyOption
{
    RightCtrl,
    RightAlt,
    RightShift,
    CtrlWin,
    F13,
}

public static class SpeechModels
{
    public const string Qwen06B = "Qwen/Qwen3-ASR-0.6B";
    public const string Qwen17B = "Qwen/Qwen3-ASR-1.7B";
    public const string Preview = "mlx-community/SenseVoiceSmall";

    public static string ApproximateSize(string repo, bool includePreview)
    {
        double mainGb = repo == Qwen17B ? 4.7 : 1.9;
        double total = mainGb + (includePreview ? 0.9 : 0.0);
        return $"{total:0.0} GB";
    }
}

/// <summary>
/// Read-only inspection of the shared Hugging Face cache layout used by `sottovoce-server.exe`.
/// Actual downloads are performed exclusively by `sottovoce-server.exe models download` to avoid duplicate logic.
/// </summary>
public static class LocalModelCache
{
    public static string RootDir()
    {
        string? hubCache = Environment.GetEnvironmentVariable("HF_HUB_CACHE");
        if (!string.IsNullOrWhiteSpace(hubCache))
        {
            return hubCache.Trim();
        }
        string? hfHome = Environment.GetEnvironmentVariable("HF_HOME");
        if (!string.IsNullOrWhiteSpace(hfHome))
        {
            return Path.Combine(hfHome.Trim(), "hub");
        }
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".cache", "huggingface", "hub");
    }

    public static string RepoDir(string repo) =>
        Path.Combine(RootDir(), "models--" + repo.Replace("/", "--", StringComparison.Ordinal));

    public static bool IsComplete(string repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
        {
            return false;
        }
        if (Directory.Exists(repo))
        {
            return HasConfigAndWeights(repo);
        }
        string repoDir = RepoDir(repo);
        string refPath = Path.Combine(repoDir, "refs", "main");
        if (!File.Exists(refPath))
        {
            return false;
        }
        string rev = File.ReadAllText(refPath).Trim();
        if (rev.Length == 0)
        {
            return false;
        }
        string snapshot = Path.Combine(repoDir, "snapshots", rev);
        return HasConfigAndWeights(snapshot);
    }

    private static bool HasConfigAndWeights(string dir)
    {
        if (!Directory.Exists(dir) || !File.Exists(Path.Combine(dir, "config.json")))
        {
            return false;
        }
        foreach (string path in Directory.EnumerateFiles(dir, "*.safetensors"))
        {
            if (File.Exists(path))
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>
/// Persisted Windows client settings in `%APPDATA%\Sottovoce\settings.json`.
/// Mirrors local Smart Summary configuration into `%APPDATA%\Sottovoce\polish.json` when in Local mode
/// so the local server serves `/v1/polish` with identical settings.
/// </summary>
public sealed class Preferences
{
    public const int DefaultPort = 8008;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public ConnectionMode Connection { get; set; } = ConnectionMode.Local;
    public string RemoteUrl { get; set; } = "";
    public string RemoteToken { get; set; } = "";

    public int LocalPort { get; set; } = DefaultPort;
    public string Model { get; set; } = SpeechModels.Qwen06B;
    public bool LivePreview { get; set; } = false;
    public bool ShareServer { get; set; } = false;
    public string ShareToken { get; set; } = "";
    public string LocalDevice { get; set; } = "auto";

    public TriggerKeyOption TriggerKey { get; set; } = TriggerKeyOption.RightCtrl;
    public bool TapToToggle { get; set; } = false;
    public string MicrophoneId { get; set; } = "";
    public bool MicAlwaysOn { get; set; } = false;
    public PunctuationMode Punctuation { get; set; } = PunctuationMode.DropTrailing;
    public bool CopyToClipboard { get; set; } = true;

    public bool SmartSummaryEnabled { get; set; } = false;
    public PolishMode SmartSummaryMode { get; set; } = PolishMode.Local;
    public int SmartSummaryMinSeconds { get; set; } = 5;
    public string SmartSummaryUrl { get; set; } = "";
    public string SmartSummaryApiKey { get; set; } = "";
    public string SmartSummaryModel { get; set; } = "";
    public string SmartSummaryPrompt { get; set; } = "";
    public string SmartSummaryFastUrl { get; set; } = "";
    public string SmartSummaryFastApiKey { get; set; } = "";
    public string SmartSummaryFastModel { get; set; } = "";
    public bool SmartSummaryFastRequireLoaded { get; set; } = true;

    public bool Onboarded { get; set; } = false;
    public bool DownloadApproved { get; set; } = false;

    [JsonIgnore]
    public int EffectivePort => ValidPort(LocalPort) ? LocalPort : DefaultPort;

    [JsonIgnore]
    public string LocalServerUrl => $"http://127.0.0.1:{EffectivePort}";

    [JsonIgnore]
    public string EffectiveServerUrl
    {
        get
        {
            if (Connection == ConnectionMode.Local)
            {
                return LocalServerUrl;
            }
            string raw = RemoteUrl.Trim().TrimEnd('/');
            if (raw.Length == 0)
            {
                return "";
            }
            return raw.Contains("://", StringComparison.Ordinal) ? raw : "http://" + raw;
        }
    }

    [JsonIgnore]
    public string EffectiveToken => Connection == ConnectionMode.Remote ? RemoteToken.Trim() : "";

    [JsonIgnore]
    public bool SmartSummaryLocalActive =>
        SmartSummaryEnabled
        && SmartSummaryMode == PolishMode.Local
        && (MainPolishConfig().IsConfigured || FastPolishConfig() is { IsConfigured: true });

    [JsonIgnore]
    public bool SmartSummaryRemoteActive =>
        SmartSummaryEnabled
        && SmartSummaryMode == PolishMode.Remote
        && Connection == ConnectionMode.Remote
        && !string.IsNullOrWhiteSpace(EffectiveServerUrl);

    [JsonIgnore]
    public bool SmartSummaryActive => SmartSummaryLocalActive || SmartSummaryRemoteActive;

    public static bool ValidPort(int port) => port is >= 1024 and <= 65535;

    public string EnsureShareToken()
    {
        if (!string.IsNullOrWhiteSpace(ShareToken))
        {
            return ShareToken.Trim();
        }
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        ShareToken = Convert.ToHexString(bytes).ToLowerInvariant();
        return ShareToken;
    }

    public PolishGatewayConfig MainPolishConfig()
    {
        string custom = SmartSummaryPrompt.Trim();
        return new PolishGatewayConfig(
            SmartSummaryUrl.Trim(),
            SmartSummaryApiKey.Trim(),
            SmartSummaryModel.Trim(),
            custom.Length == 0 ? TextPolisher.DefaultPrompt : custom);
    }

    public PolishGatewayConfig? FastPolishConfig()
    {
        string url = SmartSummaryFastUrl.Trim();
        string model = SmartSummaryFastModel.Trim();
        if (url.Length == 0 || model.Length == 0)
        {
            return null;
        }
        string custom = SmartSummaryPrompt.Trim();
        return new PolishGatewayConfig(
            url,
            SmartSummaryFastApiKey.Trim(),
            model,
            custom.Length == 0 ? TextPolisher.DefaultPrompt : custom);
    }

    public bool ShouldPolishLocally(double durationSeconds)
    {
        if (!SmartSummaryLocalActive)
        {
            return false;
        }
        int min = Math.Clamp(SmartSummaryMinSeconds, 0, 30);
        return min == 0 || durationSeconds >= min;
    }

    public static string DefaultConfigDir()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            return Path.Combine(appData, "Sottovoce");
        }
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config", "sottovoce");
    }

    public static string SettingsPath(string? configDir = null) =>
        Path.Combine(configDir ?? DefaultConfigDir(), "settings.json");

    public static string PolishConfigPath(string? configDir = null) =>
        Path.Combine(configDir ?? DefaultConfigDir(), "polish.json");

    public static Preferences Load(string? configDir = null)
    {
        string path = SettingsPath(configDir);
        if (!File.Exists(path))
        {
            return new Preferences();
        }
        try
        {
            string raw = File.ReadAllText(path);
            return JsonSerializer.Deserialize<Preferences>(raw, JsonOptions) ?? new Preferences();
        }
        catch
        {
            return new Preferences();
        }
    }

    public void Save(string? configDir = null)
    {
        string dir = configDir ?? DefaultConfigDir();
        Directory.CreateDirectory(dir);
        AtomicWrite(SettingsPath(dir), JsonSerializer.Serialize(this, JsonOptions));
        SyncPolishConfigToDisk(dir);
    }

    /// <summary>
    /// Mirror local Smart Summary settings to `polish.json` so the local Sottovoce server can serve `/v1/polish`.
    /// Never overwrites `polish.json` in Remote mode (remote server owns its own polish config).
    /// </summary>
    public void SyncPolishConfigToDisk(string? configDir = null)
    {
        if (Connection != ConnectionMode.Local || SmartSummaryMode != PolishMode.Local)
        {
            return;
        }
        string dir = configDir ?? DefaultConfigDir();
        Directory.CreateDirectory(dir);
        string custom = SmartSummaryPrompt.Trim();
        bool isCustom = custom.Length > 0 && custom != TextPolisher.DefaultPrompt;
        var payload = new
        {
            enabled = SmartSummaryEnabled,
            min_seconds = Math.Clamp(SmartSummaryMinSeconds, 0, 30),
            url = SmartSummaryUrl.Trim(),
            api_key = SmartSummaryApiKey.Trim(),
            model = SmartSummaryModel.Trim(),
            prompt = isCustom ? custom : TextPolisher.DefaultPrompt,
            custom_prompt = isCustom,
            fast_url = SmartSummaryFastUrl.Trim(),
            fast_api_key = SmartSummaryFastApiKey.Trim(),
            fast_model = SmartSummaryFastModel.Trim(),
            fast_require_loaded = SmartSummaryFastRequireLoaded,
        };
        AtomicWrite(PolishConfigPath(dir), JsonSerializer.Serialize(payload, JsonOptions));
    }

    internal static void AtomicWrite(string path, string content)
    {
        string tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
