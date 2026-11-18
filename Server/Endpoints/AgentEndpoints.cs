using Microsoft.AspNetCore.Http.Features;

using Server.Configuration;
using Server.Data;
using Server.Http;
using Server.Ingest;
using Server.Security;

namespace Server.Endpoints;

internal sealed record EnrollRequest(string? EnrollmentToken, string? Hostname, string? Os, string? ClientVersion);

/// <summary>Agent API: enrollment and scan upload. See docs/api-contract.md, "Agent API".</summary>
internal static class AgentEndpoints
{
    public static void MapAgentEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/agent/enroll", EnrollAsync).RequireRateLimiting("enroll");
        app.MapPost("/api/v1/scans", UploadAsync).RequireAuthorization(PortalAuth.AgentPolicy);
    }

    private static async Task<IResult> EnrollAsync(EnrollRequest request, IndexDb index, HttpContext http, ILoggerFactory logs)
    {
        if (string.IsNullOrWhiteSpace(request.EnrollmentToken) || string.IsNullOrWhiteSpace(request.Hostname) || request.Hostname.Length > 255
            || string.IsNullOrWhiteSpace(request.Os) || request.Os.Length > 255
            || string.IsNullOrWhiteSpace(request.ClientVersion) || request.ClientVersion.Length > 32)
        {
            return Problems.BadRequest("enrollmentToken, hostname (<= 255), os (<= 255) and clientVersion (<= 32) are required");
        }

        var ip = http.Connection.RemoteIpAddress?.ToString();
        var result = await index.EnrollAsync(request.EnrollmentToken, request.Hostname, request.Os, request.ClientVersion);
        if (result is null)
        {
            await index.AuditAsync(null, "enroll", null, "rejected", ip);
            return Problems.Of(401, "enrollment_invalid", "Enrollment token is not valid");   // same text for every reason
        }

        await index.AuditAsync(null, "enroll", result.ClientId, "ok", ip);
        logs.CreateLogger("Enroll").LogInformation("Client {ClientId} enrolled from {Hostname}", result.ClientId, request.Hostname);
        return Results.Ok(new { clientId = result.ClientId, apiKey = result.ApiKey });
    }

    private static async Task<IResult> UploadAsync(
        HttpContext http, IndexDb index, ClientDatabases databases, ClientLocks locks, ServerConfig config, ILoggerFactory logs)
    {
        var log = logs.CreateLogger("Upload");

        // The only source of the client ID: the API key
        var clientId = http.User.FindFirst("clientId")!.Value;
        var client = await index.GetClientAsync(clientId);
        if (client is null)
        {
            return Problems.Of(401, "unauthorized", "Unauthorized");
        }

        if (!http.Request.HasFormContentType)
        {
            return Problems.Of(400, "invalid_upload", "Invalid upload", "Expected multipart/form-data with metadata and scanDb");
        }

        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = config.MaxUploadBytes });
        }
        catch (Exception e) when (e is InvalidDataException or BadHttpRequestException)
        {
            return Problems.Of(413, "upload_too_large", "Upload too large", $"Uploads are limited to {config.MaxUploadBytes} bytes");
        }

        var metadataJson = form["metadata"].ToString();
        if (string.IsNullOrEmpty(metadataJson) && form.Files["metadata"] is { } metadataFile)
        {
            using var reader = new StreamReader(metadataFile.OpenReadStream());
            metadataJson = await reader.ReadToEndAsync();
        }

        var meta = ScanMetadata.Parse(metadataJson, out var metadataError);
        if (meta is null)
        {
            return Problems.Of(400, "invalid_metadata", "Invalid metadata", metadataError);
        }

        var file = form.Files["scanDb"];
        if (file is null)
        {
            return Problems.Of(400, "invalid_upload", "Invalid upload", "scanDb is required");
        }

        // Save under a name the server chooses; never the uploaded file name
        var tempPath = Path.Combine(config.TempDir, Guid.NewGuid().ToString("N") + ".db");
        var kept = false;
        try
        {
            await using (var target = File.Create(tempPath))
            {
                await file.CopyToAsync(target);
            }

            var (rows, error) = await UploadValidator.ReadAsync(tempPath);
            if (rows is null)
            {
                return Problems.Of(400, "invalid_upload", "Invalid upload", error);
            }

            MergeResult result;
            var gate = locks.For(clientId);
            await gate.WaitAsync();
            try
            {
                await using var connection = await databases.OpenForWriteAsync(client);
                result = await Merger.MergeAsync(connection, meta, rows);
                if (!result.AlreadyMerged)
                {
                    await index.UpdateAfterUploadAsync(clientId, meta);
                    RawUploads.Keep(config.UploadsDir, clientId, meta.ScanStartedAt, tempPath, config.RawUploadsToKeep, log);
                    kept = true;
                }
            }
            finally
            {
                gate.Release();
            }

            var c = result.Counts;
            log.LogInformation(
                "{ClientId} scan {Started}: {Found} found, {New} new, {Changed} changed, {Deleted} deleted, {Unmonitored} unmonitored, {Errors} errors{Repeat}",
                clientId, meta.ScanStartedAt, c.FilesFound, c.New, c.Changed, c.Deleted, c.Unmonitored, c.Errors, result.AlreadyMerged ? " (already merged)" : "");
            return Results.Ok(new
            {
                scanId = result.ScanId,
                alreadyMerged = result.AlreadyMerged,
                counts = new
                {
                    filesFound = c.FilesFound,
                    hashed = c.Hashed,
                    errors = c.Errors,
                    @new = c.New,
                    changed = c.Changed,
                    deleted = c.Deleted,
                    unmonitored = c.Unmonitored,
                    unchanged = c.Unchanged,
                },
            });
        }
        catch (OutOfOrderScanException e)
        {
            // Old data never overwrites newer data. Usually the client's clock went backwards.
            log.LogWarning("{ClientId}: rejected out-of-order scan {Started} (latest merged {Latest}); check the client's clock",
                clientId, meta.ScanStartedAt, e.LatestStartedAt);
            await index.RaiseAlertAsync(clientId, "scan_out_of_order",
                $"Rejected a scan started at {meta.ScanStartedAt}; the latest merged scan started at {e.LatestStartedAt}. Check the client's clock.");
            return Problems.Of(409, "scan_out_of_order", "Scan out of order",
                $"A scan started at {e.LatestStartedAt} or later was already merged for this client.");
        }
        finally
        {
            if (!kept)
            {
                File.Delete(tempPath);   // rejected uploads and repeats aren't kept
            }
        }
    }
}
