using System.Text.Json;

namespace Server.Ingest;

internal sealed record AgentInfo(string ClientVersion, string Hostname, string Os, double ScanIntervalMinutes, IReadOnlyList<string> Directories);

/// <summary>The upload's <c>metadata</c> part (schemaVersion 1). See docs/api-contract.md.</summary>
internal sealed record ScanMetadata(int SchemaVersion, long ScanStartedAt, long ScanFinishedAt, int FoldersScanned, AgentInfo Agent)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Parses and validates the metadata JSON; returns the reason when it isn't valid.</summary>
    public static ScanMetadata? Parse(string? json, out string error)
    {
        error = string.Empty;
        RawMetadata? raw;
        try
        {
            raw = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<RawMetadata>(json, JsonOptions);
        }
        catch (JsonException)
        {
            raw = null;
        }

        var agent = raw?.Agent;
        if (raw is null || agent is null)
        {
            error = "metadata is missing or not valid JSON";
        }
        else if (raw.SchemaVersion != 1)
        {
            error = "schemaVersion must be 1";
        }
        else if (raw.ScanStartedAt is not > 0 || raw.ScanFinishedAt is null || raw.ScanFinishedAt < raw.ScanStartedAt)
        {
            error = "scanStartedAt must be > 0 and scanFinishedAt >= scanStartedAt";
        }
        else if (raw.FoldersScanned is not >= 0)
        {
            error = "foldersScanned must be >= 0";
        }
        else if (agent.ScanIntervalMinutes is not > 0)
        {
            error = "agent.scanIntervalMinutes must be > 0";
        }
        else if (agent.Directories is not { Count: >= 1 and <= 1000 } || agent.Directories.Any(string.IsNullOrWhiteSpace))
        {
            error = "agent.directories needs 1 to 1000 non-blank entries";
        }
        else if (string.IsNullOrWhiteSpace(agent.ClientVersion) || agent.ClientVersion.Length > 32
                 || string.IsNullOrWhiteSpace(agent.Hostname) || agent.Hostname.Length > 255
                 || string.IsNullOrWhiteSpace(agent.Os) || agent.Os.Length > 255)
        {
            error = "agent.clientVersion (<= 32), hostname and os (<= 255) are required";
        }

        if (error.Length > 0)
        {
            return null;
        }

        return new ScanMetadata(1, raw!.ScanStartedAt!.Value, raw.ScanFinishedAt!.Value, raw.FoldersScanned!.Value,
            new AgentInfo(agent!.ClientVersion!, agent.Hostname!, agent.Os!, agent.ScanIntervalMinutes!.Value, agent.Directories!.Select(d => d!).ToList()));
    }

    private sealed record RawAgent(string? ClientVersion, string? Hostname, string? Os, double? ScanIntervalMinutes, List<string?>? Directories);

    private sealed record RawMetadata(int? SchemaVersion, long? ScanStartedAt, long? ScanFinishedAt, int? FoldersScanned, RawAgent? Agent);
}
