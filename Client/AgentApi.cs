using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Client;

internal sealed record AgentInfo(string ClientVersion, string Hostname, string Os, double ScanIntervalMinutes, IReadOnlyList<string> Directories);

/// <summary>The upload's metadata part: only what the server can't work out itself (docs/api-contract.md).</summary>
internal sealed record ScanMetadata(int SchemaVersion, long ScanStartedAt, long ScanFinishedAt, int FoldersScanned, AgentInfo Agent);

/// <summary>
/// Talks to the server: enrollment and scan upload, over HTTPS with the server's public key
/// pinned. See docs/client-spec.md, "Enrollment and the API key" and "Upload".
/// </summary>
internal sealed class AgentApi : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];

    private readonly ApiSettings _settings;
    private readonly FileLogger _log;
    private readonly HttpClient _http;

    public AgentApi(ApiSettings settings, FileLogger log)
    {
        _settings = settings;
        _log = log;
        var handler = new SocketsHttpHandler();
        if (settings.ServerKeySha256 is { } pin)
        {
            // Pinned: accept the server only if its certificate carries the pinned public key.
            // Name and issuer errors are ignored on purpose: the key pin is the trust decision, and
            // it survives the server reissuing its self-signed certificate with the same key.
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) => MatchesPin(cert, pin);
        }

        _http = new HttpClient(handler) { BaseAddress = settings.BaseUrl, Timeout = TimeSpan.FromMinutes(10) };
    }

    public static string ClientVersion { get; } = ReadClientVersion();

    public static bool MatchesPin(X509Certificate? cert, string pin)
    {
        if (cert is null)
        {
            return false;
        }

        using var cert2 = new X509Certificate2(cert);
        var actual = SHA256.HashData(cert2.PublicKey.ExportSubjectPublicKeyInfo());
        return CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(pin));
    }

    /// <summary>Uploads one scan. Returns true when the server merged it (or already had it).</summary>
    public async Task<bool> UploadAsync(string dbPath, ScanMetadata metadata, CancellationToken ct)
    {
        var apiKey = await GetOrEnrollApiKeyAsync(ct);
        if (apiKey is null)
        {
            return false;   // not enrolled yet; scanning carries on
        }

        // Retry only transient failures (network errors, timeouts, 5xx). A 4xx won't change on a resend.
        for (var attempt = 1; attempt <= RetryDelays.Length + 1; attempt++)
        {
            try
            {
                using var content = new MultipartFormDataContent();
                // No clientId field: the server takes the client's identity from the API key
                content.Add(JsonContent.Create(metadata, options: Json), "metadata");
                await using var db = File.OpenRead(dbPath);
                var file = new StreamContent(db);
                file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.sqlite3");
                content.Add(file, "scanDb", Path.GetFileName(dbPath));

                using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/scans") { Content = content };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                using var response = await _http.SendAsync(request, ct);

                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadFromJsonAsync<UploadResponse>(Json, ct);
                    var c = body?.Counts;
                    _log.Info(c is null
                        ? "Upload merged."
                        : $"Upload merged{(body!.AlreadyMerged ? " (already merged)" : "")}: {c.FilesFound} found, {c.New} new, {c.Changed} changed, " +
                          $"{c.Deleted} deleted, {c.Unmonitored} no longer monitored, {c.Errors} errors.");
                    return true;
                }

                var problem = await ReadProblemAsync(response, ct);
                _log.Warn($"Upload rejected ({(int)response.StatusCode} {problem.Code}): {problem.Detail ?? problem.Title}");
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    _log.Error("API key rejected (revoked or replaced). Deploy a new config for this machine.");
                }
                else if (response.StatusCode == HttpStatusCode.Conflict)
                {
                    _log.Error("Server has a newer scan than this one; check this machine's clock.");
                }

                if ((int)response.StatusCode < 500)
                {
                    return false;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _log.Warn($"Upload attempt {attempt} failed: {e.Message}");
            }

            if (attempt <= RetryDelays.Length)
            {
                await Task.Delay(RetryDelays[attempt - 1], ct);   // no wait after the last try
            }
        }

        return false;
    }

    private async Task<string?> GetOrEnrollApiKeyAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            _log.Error("FileGuard clients run on Windows only; the API key store needs Windows DPAPI.");
            return null;
        }

        try
        {
            var stored = CredentialStore.Read(_settings.CredentialPath);
            if (stored is not null)
            {
                return stored;
            }
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _log.Error($"Could not read the API key at {_settings.CredentialPath}: {e.Message}. Deploy a new config for this machine.");
            return null;
        }

        if (_settings.EnrollmentToken is null)
        {
            _log.Error($"No API key at {_settings.CredentialPath} and no enrollmentToken in the config.");
            return null;
        }

        try
        {
            using var response = await _http.PostAsJsonAsync("api/v1/agent/enroll", new
            {
                enrollmentToken = _settings.EnrollmentToken,
                hostname = Environment.MachineName,
                os = RuntimeInformation.OSDescription,
                clientVersion = ClientVersion,
            }, Json, ct);

            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadFromJsonAsync<EnrollResponse>(Json, ct);
                if (body?.ApiKey is null)
                {
                    _log.Warn("Enrollment response had no API key; will try again before the next upload.");
                    return null;
                }

                CredentialStore.Write(_settings.CredentialPath, body.ApiKey);   // never logged
                _log.Info($"Enrolled as {body.ClientId}; API key stored at {_settings.CredentialPath}.");
                return body.ApiKey;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _log.Error("Enrollment token rejected (used, expired or revoked). Deploy a new config.");
            }
            else
            {
                var problem = await ReadProblemAsync(response, ct);
                _log.Warn($"Enrollment failed ({(int)response.StatusCode} {problem.Code}); will try again before the next upload.");
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.Warn($"Enrollment failed: {e.Message}; will try again before the next upload.");
        }

        return null;
    }

    private static async Task<Problem> ReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<Problem>(Json, ct) ?? new Problem(null, null, null);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            return new Problem(null, response.ReasonPhrase, null);
        }
    }

    // "1.0.0+<commit>" -> "1.0.0" (the server allows 32 characters)
    private static string ReadClientVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        version = plus >= 0 ? version[..plus] : version;
        return version.Length > 32 ? version[..32] : version;
    }

    public void Dispose() => _http.Dispose();

    private sealed record Problem(string? Code, string? Title, string? Detail);

    private sealed record EnrollResponse(string? ClientId, string? ApiKey);

    private sealed record UploadCounts(int FilesFound, int Errors, int New, int Changed, int Deleted, int Unmonitored);

    private sealed record UploadResponse(long ScanId, bool AlreadyMerged, UploadCounts? Counts);
}
