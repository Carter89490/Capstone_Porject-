using System.Globalization;
using System.Text;

using Server.Data;

namespace Server.Portal;

internal sealed record ReportItem(string? Type, string? ClientId, long? From, long? To, string? Path, string? Measure);

internal sealed record ReportExportRequest(string? Title, List<ReportItem>? Items, string? TimeZone, int? UtcOffsetMinutes);

/// <summary>
/// Renders the report tray as one self-contained HTML file. Every item is re-queried from the
/// databases; nothing the browser held is trusted, and nothing is saved.
/// </summary>
internal sealed class ReportRenderer(IndexDb index, PortalQueries queries)
{
    private static readonly string[] SeriesColors = ["#E95420", "#772953", "#2E7D32", "#1565C0", "#B45309", "#6A1B9A"];

    private TimeSpan _offset;
    private string _zoneLabel = "UTC";

    public async Task<string> RenderAsync(ReportExportRequest request, string generatedBy)
    {
        if (request.TimeZone == "local" && request.UtcOffsetMinutes is { } minutes and >= -14 * 60 and <= 14 * 60)
        {
            _offset = TimeSpan.FromMinutes(minutes);
            _zoneLabel = "UTC" + (minutes >= 0 ? "+" : "-") + _offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        }

        var title = string.IsNullOrWhiteSpace(request.Title) ? "FileGuard report" : request.Title.Trim();
        var body = new StringBuilder();
        foreach (var item in request.Items ?? [])
        {
            body.Append("<section>").Append(await RenderItemAsync(item)).Append("</section>");
        }

        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><title>{{E(title)}}</title>
            <style>
              body { font-family: "Segoe UI", system-ui, sans-serif; color: #2B2B2B; margin: 32px; font-size: 14px; }
              h1 { color: #2C001E; margin: 0 0 4px; } h2 { color: #2C001E; border-bottom: 3px solid #E95420; padding-bottom: 4px; margin-top: 32px; }
              .meta { color: #6A6460; margin-bottom: 8px; }
              table { border-collapse: collapse; width: 100%; margin: 8px 0 16px; }
              th, td { text-align: left; padding: 6px 10px; border-bottom: 1px solid #E2DEDA; vertical-align: top; }
              th { background: #FAF8F7; color: #5E2750; font-weight: 600; } td.num, th.num { text-align: right; }
              dl { display: grid; grid-template-columns: 180px 1fr; gap: 4px 12px; } dt { color: #6A6460; } dd { margin: 0; word-break: break-all; }
              .mono { font-family: Consolas, monospace; font-size: 12px; word-break: break-all; }
              .note { color: #B3261E; }
              section { page-break-inside: avoid; }
            </style></head>
            <body>
            <h1>{{E(title)}}</h1>
            <div class="meta">Generated {{Time(Clock.UnixNow())}} by {{E(generatedBy)}}. Times in {{_zoneLabel}}.</div>
            {{body}}
            </body></html>
            """;
    }

    private async Task<string> RenderItemAsync(ReportItem item)
    {
        ClientRow? client = null;
        if (item.ClientId is not null)
        {
            client = ClientIds.IsValid(item.ClientId) ? await index.GetClientAsync(item.ClientId) : null;
            if (client is null)
            {
                return $"<h2>Client {E(item.ClientId)}</h2><p class=\"note\">Client not found.</p>";
            }
        }

        switch (item.Type)
        {
            case "scanTable":
                return await ScanTableAsync(client, item.From, item.To);
            case "clientDetails" when client is not null:
                return await ClientDetailsAsync(client);
            case "folder" when client is not null && item.Path is not null:
                return await FolderAsync(client, item.Path);
            case "file" when client is not null && item.Path is not null:
                return await FileAsync(client, item.Path);
            case "trend" when item.Measure is not null && PortalQueries.TrendColumns.ContainsKey(item.Measure):
                return await TrendAsync(item.Measure, client, item.From, item.To);
            default:
                return $"<p class=\"note\">Unsupported report item: {E(item.Type ?? "(none)")}</p>";
        }
    }

    private async Task<string> ScanTableAsync(ClientRow? client, long? from, long? to)
    {
        var page = await queries.GetScansAsync(client?.ClientId, from, to, 1, 1000);
        var sb = new StringBuilder($"<h2>Scan imports: {E(client?.DisplayName ?? "all clients")}</h2>");
        if (page.TotalCount > page.Items.Count)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<p class=\"note\">Showing the newest {page.Items.Count} of {page.TotalCount} scans.</p>");
        }

        sb.Append("<table><tr><th>Client</th><th>Scan started</th><th class=\"num\">Duration (s)</th><th class=\"num\">Folders</th>")
          .Append("<th class=\"num\">Found</th><th class=\"num\">Hashed</th><th class=\"num\">Failed</th><th class=\"num\">New</th>")
          .Append("<th class=\"num\">Changed</th><th class=\"num\">Deleted</th><th class=\"num\">No longer monitored</th></tr>");
        foreach (var s in page.Items)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"<tr><td>{E(s.DisplayName)}</td><td>{Time(s.ScanStartedAt)}</td><td class=\"num\">{s.DurationSeconds}</td><td class=\"num\">{s.FoldersScanned}</td>" +
                $"<td class=\"num\">{s.FilesFound}</td><td class=\"num\">{s.Hashed}</td><td class=\"num\">{s.Errors}</td><td class=\"num\">{s.New}</td>" +
                $"<td class=\"num\">{s.Changed}</td><td class=\"num\">{s.Deleted}</td><td class=\"num\">{s.Unmonitored}</td></tr>");
        }

        return sb.Append("</table>").ToString();
    }

    private async Task<string> ClientDetailsAsync(ClientRow client)
    {
        var c = await queries.GetClientAsync(client, withLatest: true);
        var interval = c.ScanIntervalMinutes is { } m ? m.ToString("0.##", CultureInfo.InvariantCulture) + " minutes" : "";
        var latest = c.LatestScan is { } l
            ? string.Create(CultureInfo.InvariantCulture, $"#{l.ScanId}: {l.FilesFound} found, {l.Hashed} hashed, {l.Errors} failed")
            : "No scans yet";
        return $"<h2>Client: {E(c.DisplayName)}</h2><dl>" +
            Prop("Client ID", c.ClientId) + Prop("Status", c.Status) + Prop("Notes", c.Notes) + Prop("Hostname", c.Hostname) +
            Prop("Operating system", c.Os) + Prop("Client version", c.ClientVersion) + Prop("Scan interval", interval) +
            $"<dt>Monitored roots</dt><dd class=\"mono\">{string.Join("<br>", c.Directories.Select(E))}</dd>" +
            Prop("Last upload", Time(c.LastUploadAt)) + Prop("Current files", c.CurrentFileCount.ToString(CultureInfo.InvariantCulture)) +
            Prop("Latest scan", latest) + "</dl>";
    }

    private async Task<string> FolderAsync(ClientRow client, string path)
    {
        var level = await queries.GetTreeAsync(client, path);
        if (level is null)
        {
            return $"<h2>Folder {E(path)}</h2><p class=\"note\">Not under this client's monitored roots.</p>";
        }

        var sb = new StringBuilder($"<h2>Folder: {E(path)} ({E(client.DisplayName)})</h2><table><tr><th>Name</th><th class=\"num\">Size (KiB)</th><th>Status</th><th>SHA-256</th></tr>");
        foreach (var f in level.Folders)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<tr><td>{E(f.Name)}/</td><td class=\"num\"></td><td>{E(f.Error ?? (f.NeedsAttention ? "Needs attention" : "OK"))}</td><td></td></tr>");
        }

        foreach (var f in level.Files)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<tr><td>{E(f.Name)}</td><td class=\"num\">{f.FileSize}</td><td>{E(StatusLabel(f.Status))}</td><td class=\"mono\">{E(f.Hash)}</td></tr>");
        }

        return sb.Append("</table>").ToString();
    }

    private async Task<string> FileAsync(ClientRow client, string path)
    {
        var f = await queries.GetFileAsync(client, path);
        if (f is null)
        {
            return $"<h2>File {E(path)}</h2><p class=\"note\">No history for this path.</p>";
        }

        var sb = new StringBuilder($"<h2>File: {E(f.Name)} ({E(client.DisplayName)})</h2><dl>" +
            Prop("Path", f.Path) + Prop("Status", StatusLabel(f.Status)) + Prop("Size (KiB)", f.FileSize?.ToString(CultureInfo.InvariantCulture)) +
            Prop("Current SHA-256", f.CurrentHash) + Prop("First seen", Time(f.FirstSeen)) + Prop("Last hash change", Time(f.LastChanged)) +
            Prop("Last checked", Time(f.LastChecked)) + "</dl><table><tr><th>Scan</th><th>Event</th><th>Hash or error code</th><th>Size (KiB)</th></tr>");
        foreach (var h in f.History)
        {
            var label = h.ChangeType == "ERROR" && h.SeenCount is > 1
                ? $"ERROR ({h.SeenCount} scans, until {Time(h.LastSeenAt)})"
                : StatusLabel(h.ChangeType);
            sb.Append(CultureInfo.InvariantCulture, $"<tr><td>{Time(h.ScanStartedAt)}</td><td>{E(label)}</td><td class=\"mono\">{E(h.Hash)}</td><td>{h.FileSize}</td></tr>");
        }

        return sb.Append("</table>").ToString();
    }

    private async Task<string> TrendAsync(string measure, ClientRow? client, long? from, long? to)
    {
        var series = await queries.GetTrendsAsync(measure, client?.ClientId, from, to);
        const int w = 760, h = 300, ml = 48, mr = 20, mt = 16, mb = 40;
        var maxPoints = Math.Max(1, series.Select(s => s.Points.Count).DefaultIfEmpty(0).Max());
        var maxValue = Math.Max(1, series.SelectMany(s => s.Points).Select(p => p.Value).DefaultIfEmpty(0).Max());
        double X(int i) => ml + (maxPoints == 1 ? (w - ml - mr) / 2.0 : i * (w - ml - mr) / (double)(maxPoints - 1));
        double Y(long v) => mt + (h - mt - mb) - (v / (double)maxValue * (h - mt - mb));

        var svg = new StringBuilder();
        svg.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {w} {h}\" width=\"100%\">");
        svg.Append(CultureInfo.InvariantCulture, $"<line x1=\"{ml}\" x2=\"{w - mr}\" y1=\"{Y(0):0.#}\" y2=\"{Y(0):0.#}\" stroke=\"#AEA79F\"/>");
        svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{ml - 6}\" y=\"{Y(maxValue) + 4:0.#}\" text-anchor=\"end\" font-size=\"12\" fill=\"#6A6460\">{maxValue}</text>");
        svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{ml - 6}\" y=\"{Y(0) + 4:0.#}\" text-anchor=\"end\" font-size=\"12\" fill=\"#6A6460\">0</text>");
        var legend = new StringBuilder();
        for (var s = 0; s < series.Count; s++)
        {
            var color = SeriesColors[s % SeriesColors.Length];
            var points = string.Join(" ", series[s].Points.Select((p, i) => string.Create(CultureInfo.InvariantCulture, $"{X(i):0.#},{Y(p.Value):0.#}")));
            svg.Append(CultureInfo.InvariantCulture, $"<polyline points=\"{points}\" fill=\"none\" stroke=\"{color}\" stroke-width=\"2.5\"/>");
            legend.Append(CultureInfo.InvariantCulture, $"<span style=\"margin-right:16px\"><span style=\"display:inline-block;width:16px;height:3px;background:{color};vertical-align:middle\"></span> {E(series[s].DisplayName)}</span>");
        }

        svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{(ml + w - mr) / 2}\" y=\"{h - 10}\" text-anchor=\"middle\" font-size=\"12\" fill=\"#5E2750\">Scans, oldest to newest</text></svg>");
        return $"<h2>Trend: {E(measure)} per scan ({E(client?.DisplayName ?? "all clients")})</h2><div>{legend}</div>{svg}";
    }

    private static string StatusLabel(string status) => status == "UNMONITORED" ? "No longer monitored" : status;

    private static string Prop(string name, string? value) => $"<dt>{E(name)}</dt><dd>{E(value)}</dd>";

    private string Time(long? unix) => unix is null
        ? ""
        : DateTimeOffset.FromUnixTimeSeconds(unix.Value).ToOffset(_offset).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string E(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
}
