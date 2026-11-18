using System.Text.Json;
using System.Text.RegularExpressions;

namespace Client;

/// <summary>Validated client configuration. See docs/client-spec.md, "Config file".</summary>
internal sealed partial record ClientConfig(
    string ClientId,
    double ScanIntervalMinutes,
    IReadOnlyList<string> Directories,
    string OutputDir,
    string LogPath,
    ApiSettings Api)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // Same rule as the server: the client ID becomes part of file names
    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex ClientIdPattern();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex KeyPinPattern();

    public static async Task<ClientConfig> LoadAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path))
        {
            throw new ClientConfigException($"Config not found: {Path.GetFullPath(path)}");
        }

        RawConfig? raw;
        await using (var stream = File.OpenRead(path))
        {
            try
            {
                raw = await JsonSerializer.DeserializeAsync<RawConfig>(stream, JsonOptions, ct);
            }
            catch (JsonException e)
            {
                throw new ClientConfigException($"Config is not valid JSON: {e.Message}");
            }
        }

        if (raw is null)
        {
            throw new ClientConfigException("Config is empty");
        }

        if (raw.ClientId is null || raw.ClientId is "." or ".." || !ClientIdPattern().IsMatch(raw.ClientId))
        {
            throw new ClientConfigException("clientId is missing or invalid (1 to 64 letters, digits, dots, dashes or underscores)");
        }

        if (raw.ScanIntervalMinutes is not > 0)
        {
            throw new ClientConfigException("scanIntervalMinutes must be greater than 0");
        }

        if (raw.Directories is null || raw.Directories.Count == 0)
        {
            throw new ClientConfigException("add at least one folder to directories");
        }

        if (raw.Directories.Any(string.IsNullOrWhiteSpace))
        {
            throw new ClientConfigException("directories can't contain blank entries");
        }

        if (string.IsNullOrWhiteSpace(raw.OutputDir))
        {
            throw new ClientConfigException("outputDir is required");
        }

        if (string.IsNullOrWhiteSpace(raw.LogPath))
        {
            throw new ClientConfigException("logPath is required");
        }

        var api = raw.Api ?? throw new ClientConfigException("api is required");
        if (api.BaseUrl is null || !Uri.TryCreate(api.BaseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ClientConfigException("api.baseUrl must be an https:// URL");
        }

        if (string.IsNullOrWhiteSpace(api.CredentialPath))
        {
            throw new ClientConfigException("api.credentialPath is required");
        }

        var pin = string.IsNullOrWhiteSpace(api.ServerKeySha256) ? null : api.ServerKeySha256.Trim().ToLowerInvariant();
        if (pin is not null && !KeyPinPattern().IsMatch(pin))
        {
            throw new ClientConfigException("api.serverKeySha256 must be 64 hex characters");
        }

        // Normalize and de-duplicate the roots so overlapping entries aren't scanned twice
        var directories = raw.Directories
            .Select(d => PathNormalizer.Normalize(d!))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new ClientConfig(
            raw.ClientId,
            raw.ScanIntervalMinutes.Value,
            directories,
            raw.OutputDir,
            raw.LogPath,
            new ApiSettings(baseUri, string.IsNullOrWhiteSpace(api.EnrollmentToken) ? null : api.EnrollmentToken.Trim(), api.CredentialPath, pin));
    }

    private sealed record RawApi(string? BaseUrl, string? EnrollmentToken, string? CredentialPath, string? ServerKeySha256);

    private sealed record RawConfig(
        string? ClientId,
        double? ScanIntervalMinutes,
        List<string?>? Directories,
        string? OutputDir,
        string? LogPath,
        RawApi? Api);
}

/// <summary>
/// How the client reaches the server (docs/api-contract.md). No long-lived secret lives here:
/// the enrollment token is single-use and the API key is stored at <see cref="CredentialPath"/>.
/// </summary>
internal sealed record ApiSettings(Uri BaseUrl, string? EnrollmentToken, string CredentialPath, string? ServerKeySha256);

internal sealed class ClientConfigException(string message) : Exception(message);
