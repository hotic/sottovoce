using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Sottovoce.Core;

public sealed class TranscriberException(string message) : Exception(message);

public enum ServiceStatusKind
{
    Ready,
    Unauthorized,
    Unreachable,
}

public sealed record ServiceCheckResult(
    ServiceStatusKind Kind,
    bool HasPreview = false,
    string? ModelId = null,
    string? Backend = null,
    string? Device = null);

public sealed record HealthInfo(bool Ok, string Model, string? Backend, string? Device, string? InstanceId);

/// <summary>
/// HTTP client for Sottovoce's OpenAI-compatible transcription and health endpoints.
/// Uses a dedicated proxy-bypassing client for loopback / LAN / Tailscale hosts so system proxies never hijack local traffic.
/// </summary>
public sealed class Transcriber : IDisposable
{
    private readonly HttpClient _direct;
    private readonly HttpClient _default;

    public Transcriber()
    {
        _direct = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });
        _default = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });
    }

    public void Dispose()
    {
        _direct.Dispose();
        _default.Dispose();
    }

    public async Task<string> TranscribeAsync(
        byte[] wav,
        string server,
        string token,
        string? model = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        if (!TryBuildUrl(server, "/v1/audio/transcriptions", out Uri? uri))
        {
            throw new TranscriberException("Invalid server address");
        }

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("text"), "response_format");
        if (!string.IsNullOrWhiteSpace(model))
        {
            form.Add(new StringContent(model), "model");
        }
        var fileContent = new ByteArrayContent(wav);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "audio.wav");

        using var req = new HttpRequestMessage(HttpMethod.Post, uri) { Content = form };
        ApplyBearer(req, token);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));

        HttpResponseMessage resp;
        try
        {
            resp = await ClientFor(uri!).SendAsync(req, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            throw new TranscriberException("Can't reach the transcription service");
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new TranscriberException("Invalid token");
            }
            if (!resp.IsSuccessStatusCode)
            {
                throw new TranscriberException($"Transcription service returned {(int)resp.StatusCode}");
            }
            return await resp.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Probe `/v1/models` to verify both reachability, bearer token validity, and preview capability.</summary>
    public async Task<ServiceCheckResult> CheckAsync(string server, string token, CancellationToken ct = default)
    {
        if (!TryBuildUrl(server, "/v1/models", out Uri? uri))
        {
            return new ServiceCheckResult(ServiceStatusKind.Unreachable);
        }
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        ApplyBearer(req, token);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(3));

        try
        {
            using var resp = await ClientFor(uri!).SendAsync(req, linked.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                return new ServiceCheckResult(ServiceStatusKind.Unauthorized);
            }
            if (!resp.IsSuccessStatusCode)
            {
                return new ServiceCheckResult(ServiceStatusKind.Unreachable);
            }
            using var doc = await JsonDocument.ParseAsync(
                await resp.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false),
                cancellationToken: linked.Token).ConfigureAwait(false);

            if (!doc.RootElement.TryGetProperty("data", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
            {
                return new ServiceCheckResult(ServiceStatusKind.Unreachable);
            }
            bool hasPreview = false;
            string? mainModel = null;
            foreach (JsonElement item in list.EnumerateArray())
            {
                string? id = item.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() : null;
                if (id == "preview")
                {
                    hasPreview = true;
                }
                else if (mainModel == null && !string.IsNullOrEmpty(id))
                {
                    mainModel = id;
                }
            }
            HealthInfo? health = await ProbeHealthAsync(server, linked.Token).ConfigureAwait(false);
            return new ServiceCheckResult(
                ServiceStatusKind.Ready,
                hasPreview,
                health?.Model ?? mainModel,
                health?.Backend,
                health?.Device);
        }
        catch
        {
            return new ServiceCheckResult(ServiceStatusKind.Unreachable);
        }
    }

    public async Task<HealthInfo?> ProbeHealthAsync(string server, CancellationToken ct = default)
    {
        if (!TryBuildUrl(server, "/health", out Uri? uri))
        {
            return null;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var resp = await ClientFor(uri!).GetAsync(uri, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }
            using var doc = await JsonDocument.ParseAsync(
                await resp.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false),
                cancellationToken: linked.Token).ConfigureAwait(false);
            var root = doc.RootElement;
            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            string? model = root.TryGetProperty("model", out var mEl) ? mEl.GetString() : null;
            if (!ok || model == null)
            {
                return null;
            }
            string? backend = root.TryGetProperty("backend", out var bEl) ? bEl.GetString() : null;
            string? device = root.TryGetProperty("device", out var dEl) ? dEl.GetString() : null;
            string? instanceId = root.TryGetProperty("instance_id", out var iEl) ? iEl.GetString() : null;
            return new HealthInfo(true, model, backend, device, instanceId);
        }
        catch
        {
            return null;
        }
    }

    public static bool TryBuildUrl(string server, string path, out Uri? uri)
    {
        uri = null;
        string trimmed = server.Trim().TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return false;
        }
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "http://" + trimmed;
        }
        return Uri.TryCreate(trimmed + path, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    public static bool IsPrivateHost(string host)
    {
        string h = host.ToLowerInvariant().Trim('[', ']');
        if (h == "localhost"
            || h == "::1"
            || h.EndsWith(".local", StringComparison.Ordinal)
            || h.StartsWith("127.", StringComparison.Ordinal)
            || h.StartsWith("192.168.", StringComparison.Ordinal)
            || h.StartsWith("10.", StringComparison.Ordinal)
            || h.StartsWith("100.", StringComparison.Ordinal))
        {
            return true;
        }
        if (h.StartsWith("172.", StringComparison.Ordinal))
        {
            string[] parts = h.Split('.');
            if (parts.Length == 4 && int.TryParse(parts[1], out int second) && second is >= 16 and <= 31)
            {
                return true;
            }
        }
        return false;
    }

    private HttpClient ClientFor(Uri uri) => IsPrivateHost(uri.Host) ? _direct : _default;

    private static void ApplyBearer(HttpRequestMessage req, string token)
    {
        string t = token.Trim();
        if (t.Length > 0)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
        }
    }
}
