using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;

using Server.Data;
using Server.Http;
using Server.Security;

namespace Server.Endpoints;

internal sealed record LoginRequest(string? Username, string? Password);

/// <summary>Portal sign-in. See docs/api-contract.md, "Portal authentication".</summary>
internal static class AuthEndpoints
{
    // Checked when the username doesn't exist, so a wrong name takes as long as a wrong password
    private static readonly string DummyHash = PasswordHasher.Hash("not-a-real-password");

    public static void MapAuthEndpoints(this WebApplication app)
    {
        var auth = app.MapGroup("/api/v1/auth");
        auth.MapPost("/login", LoginAsync).RequireRateLimiting("login");
        auth.MapPost("/logout", (Delegate)LogoutAsync).RequireAuthorization(PortalAuth.ViewerPolicy).AddEndpointFilter<CsrfFilter>();
        auth.MapGet("/me", Me).RequireAuthorization(PortalAuth.ViewerPolicy);
    }

    private static async Task<IResult> LoginAsync(LoginRequest request, IndexDb index, IAntiforgery antiforgery, HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress?.ToString();
        var username = request.Username?.Trim() ?? "";
        var user = username.Length == 0 ? null : await index.GetUserAsync(username);

        if (user?.LockedUntil is { } until && until > Clock.UnixNow())
        {
            await index.AuditAsync(username, "login_failed", username, "locked", ip);
            return Problems.Of(423, "account_locked", "Account locked", "Too many failed sign-ins. Try again later.");
        }

        var passwordOk = PasswordHasher.Verify(request.Password ?? "", user?.PasswordHash ?? DummyHash);
        if (user is null || user.Disabled || !passwordOk)
        {
            if (user is not null)
            {
                await index.RecordFailedLoginAsync(user.Username);
            }

            await index.AuditAsync(username, "login_failed", username, null, ip);
            return Problems.Of(401, "login_failed", "Sign-in failed", "Wrong username or password");
        }

        await index.RecordLoginAsync(user.Username);
        await index.AuditAsync(user.Username, "login_ok", user.Username, null, ip);
        var principal = PortalAuth.Principal(user.Username, user.Role);
        await http.SignInAsync(PortalAuth.PortalScheme, principal);

        // The CSRF token is tied to the signed-in user, so issue it for the new principal
        http.User = principal;
        return Results.Ok(new { username = user.Username, role = user.Role, csrfToken = antiforgery.GetAndStoreTokens(http).RequestToken });
    }

    private static async Task<IResult> LogoutAsync(HttpContext http)
    {
        await http.SignOutAsync(PortalAuth.PortalScheme);
        return Results.NoContent();
    }

    private static IResult Me(HttpContext http, IAntiforgery antiforgery) => Results.Ok(new
    {
        username = http.User.Identity!.Name,
        role = http.User.IsInRole("admin") ? "admin" : "viewer",
        csrfToken = antiforgery.GetAndStoreTokens(http).RequestToken,
    });
}
