using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;

using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

using Server.Data;
using Server.Http;

namespace Server.Security;

/// <summary>Scheme and policy names, and the session cookie setup. See docs/api-contract.md, "Portal authentication".</summary>
internal static class PortalAuth
{
    public const string PortalScheme = "Portal";
    public const string AgentPolicy = "Agent";
    public const string ViewerPolicy = "Viewer";
    public const string AdminPolicy = "Admin";
    public const string IssuedAtClaim = "fg_iat";

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan AbsoluteLimit = TimeSpan.FromHours(8);

    public static void AddFileGuardAuth(this IServiceCollection services)
    {
        services.AddAuthentication(PortalScheme)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null)
            .AddCookie(PortalScheme, o =>
            {
                o.Cookie.Name = "fg_session";
                o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.Path = "/";
                o.SlidingExpiration = true;
                o.ExpireTimeSpan = IdleTimeout;
                // API routes answer 401 / 403 instead of redirecting to a login page
                o.Events.OnRedirectToLogin = ctx => Problems.WriteAsync(ctx.HttpContext, 401, "unauthorized", "Not signed in");
                o.Events.OnRedirectToAccessDenied = ctx => Problems.WriteAsync(ctx.HttpContext, 403, "forbidden", "Not allowed");
                o.Events.OnValidatePrincipal = ValidateSessionAsync;
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(AgentPolicy, p => p.AddAuthenticationSchemes(ApiKeyAuthenticationHandler.SchemeName).RequireClaim("clientId"))
            .AddPolicy(ViewerPolicy, p => p.AddAuthenticationSchemes(PortalScheme).RequireRole("viewer", "admin"))
            .AddPolicy(AdminPolicy, p => p.AddAuthenticationSchemes(PortalScheme).RequireRole("admin"));

        services.AddAntiforgery(o =>
        {
            o.HeaderName = "X-CSRF-TOKEN";
            o.Cookie.Name = "fg_csrf";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
        });
    }

    public static ClaimsPrincipal Principal(string username, string role) => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, username),
            new Claim(ClaimTypes.Role, role),
            new Claim(IssuedAtClaim, Clock.UnixNow().ToString(CultureInfo.InvariantCulture)),
        ],
        PortalScheme));

    // Sessions end after 8 hours in total, or as soon as the user is disabled
    private static async Task ValidateSessionAsync(CookieValidatePrincipalContext ctx)
    {
        var issued = ctx.Principal?.FindFirst(IssuedAtClaim)?.Value;
        var name = ctx.Principal?.Identity?.Name;
        var tooOld = !long.TryParse(issued, NumberStyles.None, CultureInfo.InvariantCulture, out var at)
            || Clock.UnixNow() - at > (long)AbsoluteLimit.TotalSeconds;
        var user = name is null ? null : await ctx.HttpContext.RequestServices.GetRequiredService<IndexDb>().GetUserAsync(name);
        if (tooOld || user is null || user.Disabled)
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(PortalScheme);
        }
    }
}

/// <summary>Agents: <c>Authorization: Bearer fgk_...</c> → claim <c>clientId</c>. 401 problem+json otherwise.</summary>
internal sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IndexDb index)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }

        var clientId = await index.AuthenticateApiKeyAsync(header["Bearer ".Length..]);
        if (clientId is null)
        {
            return AuthenticateResult.Fail("API key missing, unknown or revoked");
        }

        var identity = new ClaimsIdentity([new Claim("clientId", clientId)], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        Problems.WriteAsync(Context, 401, "unauthorized", "Unauthorized", "API key missing, unknown or revoked");
}

/// <summary>Portal POST/PATCH/DELETE must carry the X-CSRF-TOKEN header from login or /auth/me.</summary>
internal sealed class CsrfFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPatch(http.Request.Method) || HttpMethods.IsDelete(http.Request.Method))
        {
            try
            {
                await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http);
            }
            catch (AntiforgeryValidationException)
            {
                return Problems.Of(403, "csrf_failed", "CSRF check failed", "Send the X-CSRF-TOKEN header from login or /auth/me");
            }
        }

        return await next(context);
    }
}
