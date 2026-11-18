using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Server.Configuration;
using Server.Data;
using Server.Http;
using Server.Portal;
using Server.Security;

namespace Server.Endpoints;

internal sealed record DeployRequest(string? DisplayName, double? ScanIntervalMinutes, List<string>? Directories, string? Notes);

internal sealed record EditClientRequest(string? DisplayName, string? Notes);

internal sealed record CreateUserRequest(string? Username, string? Password, string? Role);

internal sealed record EditUserRequest(string? Role, string? Password, bool? Disabled);

/// <summary>The server's HTTPS public-key pin, written into generated client configs.</summary>
internal sealed record ServerKeyPin(string Value);

/// <summary>Admin API: deploy agents, enrollments, revoke, users, alerts. See docs/api-contract.md, "Admin API".</summary>
internal static partial class AdminEndpoints
{
    public const int MinPasswordLength = 12;

    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [GeneratedRegex("^[A-Za-z0-9._-]{3,32}$")]
    private static partial Regex UsernamePattern();

    public static void MapAdminEndpoints(this WebApplication app)
    {
        var admin = app.MapGroup("/api/v1/portal").RequireAuthorization(PortalAuth.AdminPolicy).AddEndpointFilter<CsrfFilter>();
        admin.MapPost("/agents", DeployAsync);
        admin.MapPost("/clients/{clientId}/enrollment", NewEnrollmentAsync);
        admin.MapPost("/clients/{clientId}/revoke", RevokeAsync);
        admin.MapPatch("/clients/{clientId}", EditClientAsync);
        admin.MapPost("/alerts/{alertId:long}/acknowledge", AcknowledgeAsync);
        admin.MapGet("/users", ListUsersAsync);
        admin.MapPost("/users", CreateUserAsync);
        admin.MapPatch("/users/{username}", EditUserAsync);
    }

    private static string User(HttpContext http) => http.User.Identity!.Name!;

    private static string? Ip(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    private static async Task<IResult> DeployAsync(DeployRequest request, IndexDb index, ServerConfig config, ServerKeyPin pin, HttpContext http)
    {
        var name = request.DisplayName?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 64)
        {
            return Problems.BadRequest("displayName is required (1 to 64 characters)");
        }

        if (request.ScanIntervalMinutes is <= 0 || (request.Notes?.Length ?? 0) > 500
            || request.Directories is { Count: > 1000 } || request.Directories?.Any(string.IsNullOrWhiteSpace) == true)
        {
            return Problems.BadRequest("scanIntervalMinutes must be > 0, notes <= 500 characters, directories <= 1000 non-blank entries");
        }

        var (clientId, token) = await index.CreateClientAsync(name, NullIfBlank(request.Notes), User(http), config.EnrollmentTokenHours);
        await index.AuditAsync(User(http), "deploy_agent", clientId, null, Ip(http));
        return ConfigFile(http, BuildConfig(config, pin, clientId, request.ScanIntervalMinutes ?? config.DefaultScanIntervalMinutes,
            request.Directories ?? [], token));
    }

    private static async Task<IResult> NewEnrollmentAsync(string clientId, IndexDb index, ServerConfig config, ServerKeyPin pin, HttpContext http)
    {
        var client = ClientIds.IsValid(clientId) ? await index.GetClientAsync(clientId) : null;
        if (client is null)
        {
            return Problems.NotFound("Unknown client");
        }

        if (client.Status == "revoked")
        {
            return Problems.Of(409, "conflict", "Client is revoked", "A revoked client can't be enrolled again");
        }

        var token = await index.NewEnrollmentAsync(clientId, User(http), config.EnrollmentTokenHours);
        await index.AuditAsync(User(http), "new_enrollment", clientId, null, Ip(http));
        return ConfigFile(http, BuildConfig(config, pin, clientId, client.ScanIntervalMinutes ?? config.DefaultScanIntervalMinutes,
            PortalQueries.Directories(client), token));
    }

    private static async Task<IResult> RevokeAsync(string clientId, IndexDb index, HttpContext http)
    {
        if (!ClientIds.IsValid(clientId) || await index.GetClientAsync(clientId) is null)
        {
            return Problems.NotFound("Unknown client");
        }

        await index.RevokeClientAsync(clientId);
        await index.AuditAsync(User(http), "revoke", clientId, null, Ip(http));
        return Results.NoContent();
    }

    private static async Task<IResult> EditClientAsync(string clientId, EditClientRequest request, IndexDb index, HttpContext http)
    {
        if (!ClientIds.IsValid(clientId) || await index.GetClientAsync(clientId) is null)
        {
            return Problems.NotFound("Unknown client");
        }

        var name = request.DisplayName?.Trim();
        if (name is { Length: 0 or > 64 } || (request.Notes?.Length ?? 0) > 500)
        {
            return Problems.BadRequest("displayName must be 1 to 64 characters and notes <= 500");
        }

        await index.EditClientAsync(clientId, name, request.Notes);
        await index.AuditAsync(User(http), "edit_client", clientId, null, Ip(http));
        return Results.NoContent();
    }

    private static async Task<IResult> AcknowledgeAsync(long alertId, IndexDb index, HttpContext http)
    {
        if (!await index.AcknowledgeAlertAsync(alertId, User(http)))
        {
            return Problems.NotFound("No open alert with that id");
        }

        await index.AuditAsync(User(http), "ack_alert", alertId.ToString(System.Globalization.CultureInfo.InvariantCulture), null, Ip(http));
        return Results.NoContent();
    }

    private static async Task<IResult> ListUsersAsync(IndexDb index) =>
        Results.Ok((await index.ListUsersAsync()).Select(u => new { u.Username, u.Role, u.Disabled, u.CreatedAt, u.LastLoginAt }));

    private static async Task<IResult> CreateUserAsync(CreateUserRequest request, IndexDb index, HttpContext http)
    {
        if (request.Username is null || !UsernamePattern().IsMatch(request.Username))
        {
            return Problems.BadRequest("username must be 3 to 32 letters, digits, dots, dashes or underscores");
        }

        if (request.Role is not ("admin" or "viewer"))
        {
            return Problems.BadRequest("role must be admin or viewer");
        }

        if ((request.Password?.Length ?? 0) < MinPasswordLength)
        {
            return Problems.BadRequest($"password must be at least {MinPasswordLength} characters");
        }

        if (!await index.CreateUserAsync(request.Username, PasswordHasher.Hash(request.Password!), request.Role))
        {
            return Problems.Of(409, "conflict", "Username taken");
        }

        await index.AuditAsync(User(http), "user_change", request.Username, "created " + request.Role, Ip(http));
        return Results.Created($"/api/v1/portal/users/{request.Username}", new { username = request.Username, role = request.Role });
    }

    private static async Task<IResult> EditUserAsync(string username, EditUserRequest request, IndexDb index, HttpContext http)
    {
        if (await index.GetUserAsync(username) is null)
        {
            return Problems.NotFound("Unknown user");
        }

        if (request.Role is not (null or "admin" or "viewer"))
        {
            return Problems.BadRequest("role must be admin or viewer");
        }

        if (request.Password is not null && request.Password.Length < MinPasswordLength)
        {
            return Problems.BadRequest($"password must be at least {MinPasswordLength} characters");
        }

        if (username == User(http) && (request.Disabled == true || request.Role == "viewer"))
        {
            return Problems.BadRequest("You can't disable or demote yourself");
        }

        await index.UpdateUserAsync(username, request.Role, request.Password is null ? null : PasswordHasher.Hash(request.Password), request.Disabled);
        await index.AuditAsync(User(http), "user_change", username, "edited", Ip(http));
        return Results.NoContent();
    }

    // Clients are Windows only, so the paths are fixed defaults (editable on the machine)
    private static object BuildConfig(ServerConfig config, ServerKeyPin pin, string clientId, double interval, IReadOnlyList<string> directories, string token) => new
    {
        clientId,
        scanIntervalMinutes = interval,
        directories,
        outputDir = @"C:\FIM\scans",
        logPath = @"C:\FIM\client.log",
        api = new
        {
            baseUrl = config.PublicBaseUrl,
            enrollmentToken = token,
            credentialPath = @"C:\FIM\agent.key",
            serverKeySha256 = config.PinServerKey ? pin.Value : null,
        },
    };

    private static IResult ConfigFile(HttpContext http, object config)
    {
        http.Response.Headers.ContentDisposition = "attachment; filename=\"client-config.json\"";
        return Results.Text(JsonSerializer.Serialize(config, ConfigJson), "application/json", Encoding.UTF8, StatusCodes.Status201Created);
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
