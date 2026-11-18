using System.Text.Json;

namespace Server.Configuration;

/// <summary>HTTPS certificate settings. See docs/server-spec.md, "HTTPS certificate".</summary>
internal sealed record TlsSettings(string PfxPath, IReadOnlyList<string> Names, int ValidYears);

/// <summary>Validated server configuration. See docs/server-spec.md, "Config".</summary>
internal sealed record ServerConfig(
    string DataDir,
    string IndexDbPath,
    string TempDir,
    string UploadsDir,
    int RawUploadsToKeep,
    string LogPath,
    long MaxUploadBytes,
    string PublicBaseUrl,
    int HttpsPort,
    TlsSettings Tls,
    bool PinServerKey,
    double EnrollmentTokenHours,
    double DefaultScanIntervalMinutes)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Finds the config: an explicit path, else server-config.json in the working directory,
    /// else next to the build output (the project copies it there).
    /// </summary>
    public static string Locate(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return explicitPath;
        }

        const string name = "server-config.json";
        var besideBuild = Path.Combine(AppContext.BaseDirectory, name);
        return File.Exists(name) || !File.Exists(besideBuild) ? name : besideBuild;
    }

    public static ServerConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                $"Config not found: {Path.GetFullPath(path)}. Copy Server/server-config.example.json to Server/server-config.json.");
        }

        var raw = JsonSerializer.Deserialize<RawConfig>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidOperationException("Config is empty");

        static string Required(string? value, string name) =>
            string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{name} is required") : value;

        var publicBaseUrl = Required(raw.PublicBaseUrl, "publicBaseUrl").TrimEnd('/');
        if (!publicBaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("publicBaseUrl must be HTTPS");
        }

        var tls = raw.Tls ?? throw new InvalidOperationException("tls is required");
        if (tls.Names is null || tls.Names.Count == 0 || tls.Names.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("tls.names needs at least one hostname or IP");
        }

        var config = new ServerConfig(
            Required(raw.DataDir, "dataDir"),
            Required(raw.IndexDbPath, "indexDbPath"),
            Required(raw.TempDir, "tempDir"),
            Required(raw.UploadsDir, "uploadsDir"),
            raw.RawUploadsToKeep ?? 2,
            Required(raw.LogPath, "logPath"),
            raw.MaxUploadBytes ?? 524_288_000,
            publicBaseUrl,
            raw.HttpsPort ?? 443,
            new TlsSettings(Required(tls.PfxPath, "tls.pfxPath"), tls.Names!, tls.ValidYears ?? 2),
            raw.PinServerKey ?? true,
            raw.EnrollmentTokenHours ?? 24,
            raw.DefaultScanIntervalMinutes ?? 360);

        if (config.RawUploadsToKeep < 1)
        {
            throw new InvalidOperationException("rawUploadsToKeep must be at least 1");
        }

        if (config.MaxUploadBytes <= 0 || config.EnrollmentTokenHours <= 0 || config.DefaultScanIntervalMinutes <= 0)
        {
            throw new InvalidOperationException("maxUploadBytes, enrollmentTokenHours and defaultScanIntervalMinutes must be greater than 0");
        }

        if (config.HttpsPort is < 1 or > 65535 || config.Tls.ValidYears < 1)
        {
            throw new InvalidOperationException("httpsPort or tls.validYears is out of range");
        }

        Directory.CreateDirectory(config.DataDir);
        Directory.CreateDirectory(config.TempDir);
        Directory.CreateDirectory(config.UploadsDir);
        return config;
    }

    private sealed record RawTls(string? PfxPath, List<string>? Names, int? ValidYears);

    private sealed record RawConfig(
        string? DataDir,
        string? IndexDbPath,
        string? TempDir,
        string? UploadsDir,
        int? RawUploadsToKeep,
        string? LogPath,
        long? MaxUploadBytes,
        string? PublicBaseUrl,
        int? HttpsPort,
        RawTls? Tls,
        bool? PinServerKey,
        double? EnrollmentTokenHours,
        double? DefaultScanIntervalMinutes);
}
