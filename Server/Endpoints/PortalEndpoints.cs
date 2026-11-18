using System.Globalization;
using System.Text;

using Server.Data;
using Server.Http;
using Server.Portal;
using Server.Security;

namespace Server.Endpoints;

internal sealed record ChangesCsvRequest(List<string>? ClientIds, long? From, long? To, List<string>? ChangeTypes);

/// <summary>Read-only portal data API. See docs/api-contract.md, "Portal data API".</summary>
internal static class PortalEndpoints
{
    private static readonly HashSet<string> ChangeTypes = new(StringComparer.Ordinal) { "NEW", "CHANGED", "DELETED", "UNMONITORED", "ERROR" };

    public static void MapPortalEndpoints(this WebApplication app)
    {
        var portal = app.MapGroup("/api/v1/portal").RequireAuthorization(PortalAuth.ViewerPolicy).AddEndpointFilter<CsrfFilter>();
        portal.MapGet("/summary", (PortalQueries q) => q.GetSummaryAsync());
        portal.MapGet("/scans", GetScansAsync);
        portal.MapGet("/clients", GetClientsAsync);
        portal.MapGet("/clients/{clientId}", GetClientAsync);
        portal.MapGet("/clients/{clientId}/scans/{scanId:long}/changes", GetChangesAsync);
        portal.MapGet("/clients/{clientId}/tree", GetTreeAsync);
        portal.MapGet("/clients/{clientId}/file", GetFileAsync);
        portal.MapGet("/clients/{clientId}/files", GetFilesAsync);
        portal.MapGet("/trends", GetTrendsAsync);
        portal.MapGet("/alerts", GetAlertsAsync);
        portal.MapPost("/reports/export", ExportReportAsync);
        portal.MapPost("/reports/changes.csv", ExportCsvAsync);
    }

    /// <summary>Validates page / pageSize (1-based, pageSize 1..1000, default 100).</summary>
    public static bool TryPaging(int? page, int? pageSize, out int p, out int size, out IResult? error)
    {
        p = page ?? 1;
        size = pageSize ?? 100;
        error = p < 1 || size < 1 || size > 1000 ? Problems.BadRequest("page must be >= 1 and pageSize 1 to 1000") : null;
        return error is null;
    }

    private static async Task<(ClientRow? Client, IResult? Error)> FindClientAsync(IndexDb index, string clientId)
    {
        if (!ClientIds.IsValid(clientId))
        {
            return (null, Problems.BadRequest("Invalid clientId"));
        }

        var client = await index.GetClientAsync(clientId);
        return client is null ? (null, Problems.NotFound("Unknown client")) : (client, null);
    }

    private static async Task<IResult> GetScansAsync(string? clientId, long? from, long? to, int? page, int? pageSize, IndexDb index, PortalQueries q)
    {
        if (!TryPaging(page, pageSize, out var p, out var size, out var pagingError))
        {
            return pagingError!;
        }

        if (clientId is not null)
        {
            var (_, error) = await FindClientAsync(index, clientId);
            if (error is not null)
            {
                return error;
            }
        }

        return Results.Ok((await q.GetScansAsync(clientId, from, to, p, size)).ToJson());
    }

    private static async Task<IResult> GetClientsAsync(int? page, int? pageSize, IndexDb index, PortalQueries q)
    {
        if (!TryPaging(page, pageSize, out var p, out var size, out var pagingError))
        {
            return pagingError!;
        }

        var all = await index.ListClientsAsync();
        var items = new List<ClientSummary>();
        foreach (var client in all.Skip((p - 1) * size).Take(size))
        {
            items.Add(await q.GetClientAsync(client, withLatest: false));
        }

        return Results.Ok(new Page<ClientSummary>(items, p, size, all.Count).ToJson());
    }

    private static async Task<IResult> GetClientAsync(string clientId, IndexDb index, PortalQueries q)
    {
        var (client, error) = await FindClientAsync(index, clientId);
        return error ?? Results.Ok(await q.GetClientAsync(client!, withLatest: true));
    }

    private static async Task<IResult> GetChangesAsync(string clientId, long scanId, string? type, int? page, int? pageSize, IndexDb index, PortalQueries q)
    {
        var (client, error) = await FindClientAsync(index, clientId);
        if (error is not null)
        {
            return error;
        }

        if (type is not null && !ChangeTypes.Contains(type))
        {
            return Problems.BadRequest("type must be NEW, CHANGED, DELETED, UNMONITORED or ERROR");
        }

        return TryPaging(page, pageSize, out var p, out var size, out var pagingError)
            ? Results.Ok((await q.GetChangesAsync(client!, scanId, type, p, size)).ToJson())
            : pagingError!;
    }

    private static async Task<IResult> GetTreeAsync(string clientId, string? path, IndexDb index, PortalQueries q)
    {
        var (client, error) = await FindClientAsync(index, clientId);
        if (error is not null)
        {
            return error;
        }

        var level = await q.GetTreeAsync(client!, string.IsNullOrEmpty(path) ? null : path);
        return level is null ? Problems.NotFound("Path is not under this client's monitored roots") : Results.Ok(level);
    }

    private static async Task<IResult> GetFileAsync(string clientId, string? path, IndexDb index, PortalQueries q)
    {
        var (client, error) = await FindClientAsync(index, clientId);
        if (error is not null)
        {
            return error;
        }

        if (string.IsNullOrEmpty(path))
        {
            return Problems.BadRequest("path is required");
        }

        var file = await q.GetFileAsync(client!, path);
        return file is null ? Problems.NotFound("No history for this path") : Results.Ok(file);
    }

    private static async Task<IResult> GetFilesAsync(string clientId, string? pathPrefix, bool? includeInactive, int? page, int? pageSize, IndexDb index, PortalQueries q)
    {
        var (client, error) = await FindClientAsync(index, clientId);
        if (error is not null)
        {
            return error;
        }

        return TryPaging(page, pageSize, out var p, out var size, out var pagingError)
            ? Results.Ok((await q.GetFilesAsync(client!, string.IsNullOrEmpty(pathPrefix) ? null : pathPrefix, includeInactive ?? false, p, size)).ToJson())
            : pagingError!;
    }

    private static async Task<IResult> GetTrendsAsync(string? measure, string? clientId, long? from, long? to, IndexDb index, PortalQueries q)
    {
        if (measure is null || !PortalQueries.TrendColumns.ContainsKey(measure))
        {
            return Problems.BadRequest("measure must be one of: " + string.Join(", ", PortalQueries.TrendColumns.Keys));
        }

        if (clientId is not null)
        {
            var (_, error) = await FindClientAsync(index, clientId);
            if (error is not null)
            {
                return error;
            }
        }

        return Results.Ok(new { measure, series = await q.GetTrendsAsync(measure, clientId, from, to) });
    }

    private static async Task<IResult> GetAlertsAsync(bool? includeAcknowledged, int? page, int? pageSize, IndexDb index)
    {
        if (!TryPaging(page, pageSize, out var p, out var size, out var pagingError))
        {
            return pagingError!;
        }

        var (items, total) = await index.ListAlertsAsync(includeAcknowledged ?? false, p, size);
        return Results.Ok(new Page<AlertRow>(items, p, size, total).ToJson());
    }

    private static async Task<IResult> ExportReportAsync(ReportExportRequest request, ReportRenderer renderer, HttpContext http)
    {
        if (request.Items is not { Count: >= 1 and <= 50 })
        {
            return Problems.BadRequest("A report needs 1 to 50 items");
        }

        var html = await renderer.RenderAsync(request, http.User.Identity!.Name!);
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"fileguard-report-{Clock.UnixNow()}.html\"";
        return Results.Text(html, "text/html", Encoding.UTF8);
    }

    private static async Task<IResult> ExportCsvAsync(ChangesCsvRequest request, IndexDb index, ClientDatabases databases, HttpContext http)
    {
        var from = request.From ?? 0;
        var to = request.To ?? long.MaxValue;
        if (from > to)
        {
            return Problems.BadRequest("from must be before to");
        }

        var types = request.ChangeTypes is { Count: > 0 } ? request.ChangeTypes : [.. ChangeTypes];
        if (types.Any(t => !ChangeTypes.Contains(t)))
        {
            return Problems.BadRequest("changeTypes must be NEW, CHANGED, DELETED, UNMONITORED or ERROR");
        }

        var clients = new List<ClientRow>();
        if (request.ClientIds is { Count: > 0 })
        {
            foreach (var id in request.ClientIds)
            {
                var (client, error) = await FindClientAsync(index, id);
                if (error is not null)
                {
                    return error;
                }

                clients.Add(client!);
            }
        }
        else
        {
            clients = await index.ListClientsAsync();
        }

        http.Response.ContentType = "text/csv; charset=utf-8";
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"fileguard-changes-{Clock.UnixNow()}.csv\"";
        await http.Response.WriteAsync("clientId,scanId,scanStartedAt,changeType,filePath,oldHash,newHash,seenCount,lastSeenAt\r\n");
        var typeList = string.Join(", ", types.Select((_, i) => "$t" + i));
        var typeParams = types.Select((t, i) => ("$t" + i, (object?)t));
        foreach (var client in clients)
        {
            await using var db = await databases.OpenReadOnlyAsync(client);
            if (db is null)
            {
                continue;
            }

            // An ERROR row appears once, with its range, if it was going on at any point in [from, to]
            await using var command = db.Command(null,
                $"""
                SELECT s.scanId, s.scanStartedAt, c.changeType, c.filePath, c.oldHash, c.newHash, c.seenCount, l.scanStartedAt
                FROM Changes c JOIN Scans s ON s.scanId = c.scanId
                LEFT JOIN Scans l ON l.scanId = c.lastSeenScanId
                WHERE s.scanStartedAt <= $to AND COALESCE(l.scanStartedAt, s.scanStartedAt) >= $from
                  AND c.changeType IN ({typeList})
                ORDER BY s.scanStartedAt, c.filePath
                """,
                [("$from", from), ("$to", to), .. typeParams]);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var fields = new string?[] { client.ClientId };
                var values = Enumerable.Range(0, 8).Select(i => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture));
                await http.Response.WriteAsync(string.Join(",", fields.Concat(values).Select(Csv)) + "\r\n");
            }
        }

        return Results.Empty;
    }

    // CSV-escape; prefix cells starting with = + - @ so spreadsheets don't treat them as formulas
    private static string Csv(string? value)
    {
        var v = value ?? "";
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@')
        {
            v = "'" + v;
        }

        return v.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : v;
    }
}
