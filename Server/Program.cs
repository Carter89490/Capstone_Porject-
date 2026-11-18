using System.Security.Authentication;
using System.Threading.RateLimiting;

using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Features;

using Server.Configuration;
using Server.Data;
using Server.Endpoints;
using Server.Http;
using Server.Ingest;
using Server.Portal;
using Server.Security;

// Positional argument: the config path. Only "--key=value" style arguments go to ASP.NET configuration.
var configPath = ServerConfig.Locate(args.FirstOrDefault(a => !a.StartsWith('-')));
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args.Where(a => a.StartsWith('-')).ToArray() });
var config = ServerConfig.Load(configPath);

using var fileLogs = new FileLoggerProvider(config.LogPath);
builder.Logging.AddProvider(fileLogs);
using var startupLogs = LoggerFactory.Create(l => l.AddConsole().AddProvider(fileLogs));
var startupLog = startupLogs.CreateLogger("Startup");

// Secrets come from environment variables, or appsettings.Development.json when testing from the IDE
var certificate = ServerCertificate.Ensure(config.Tls, builder.Configuration["FIM_CERT_PASSWORD"] ?? "", startupLog);

// HTTPS only, TLS 1.2+. No plain HTTP listener at all.
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenAnyIP(config.HttpsPort, l => l.UseHttps(certificate, https => https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13));
    k.Limits.MaxRequestBodySize = config.MaxUploadBytes;
});

builder.Services.AddSingleton(config);
builder.Services.AddSingleton(new ServerKeyPin(ServerCertificate.KeyPin(certificate)));
builder.Services.AddSingleton(new IndexDb(config.IndexDbPath));
builder.Services.AddSingleton(new ClientDatabases(config.DataDir));
builder.Services.AddSingleton<ClientLocks>();
builder.Services.AddSingleton<PortalQueries>();
builder.Services.AddTransient<ReportRenderer>();
builder.Services.AddFileGuardAuth();
builder.Services.AddHsts(o => o.MaxAge = TimeSpan.FromDays(180));
builder.Services.AddRateLimiter(o =>
{
    o.OnRejected = async (ctx, _) =>
    {
        ctx.HttpContext.Response.Headers.RetryAfter = "60";
        await Problems.WriteAsync(ctx.HttpContext, 429, "rate_limited", "Too many requests", "Try again in a minute");
    };
    o.AddPolicy("enroll", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
    o.AddPolicy("login", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();

var index = app.Services.GetRequiredService<IndexDb>();
await index.InitializeAsync();
if (!await index.AnyUsersAsync())
{
    // First admin from FIM_ADMIN_PASSWORD. Short test passwords are allowed only in Development.
    var password = app.Configuration["FIM_ADMIN_PASSWORD"];
    if (string.IsNullOrEmpty(password))
    {
        throw new InvalidOperationException("No portal users exist. Set FIM_ADMIN_PASSWORD to create the first admin.");
    }

    if (password.Length < AdminEndpoints.MinPasswordLength && !app.Environment.IsDevelopment())
    {
        throw new InvalidOperationException($"FIM_ADMIN_PASSWORD must be at least {AdminEndpoints.MinPasswordLength} characters");
    }

    await index.EnsureFirstAdminAsync(PasswordHasher.Hash(password));
    startupLog.LogWarning("Created the first portal admin 'admin'{Note}", password.Length < AdminEndpoints.MinPasswordLength
        ? " with a short Development-only password" : "");
}

// Malformed requests stay 400 (or 413 for an oversized body); anything else is a 500
app.UseExceptionHandler(e => e.Run(ctx => ctx.Features.Get<IExceptionHandlerFeature>()?.Error is BadHttpRequestException bad
    ? bad.StatusCode == StatusCodes.Status413PayloadTooLarge
        ? Problems.WriteAsync(ctx, 413, "upload_too_large", "Request too large")
        : Problems.WriteAsync(ctx, 400, "invalid_request", "Invalid request", "The request body is missing or malformed")
    : Problems.WriteAsync(ctx, 500, "server_error", "Server error")));
app.UseHsts();

// JSON bodies are small; only the scan upload may be large
app.Use((ctx, next) =>
{
    if (!ctx.Request.Path.StartsWithSegments("/api/v1/scans", StringComparison.Ordinal)
        && ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
    {
        limit.MaxRequestBodySize = 1024 * 1024;
    }

    return next(ctx);
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapAgentEndpoints();
app.MapAuthEndpoints();
app.MapPortalEndpoints();
app.MapAdminEndpoints();

startupLog.LogInformation("FileGuard server listening on https port {Port}; clients use {Url}", config.HttpsPort, config.PublicBaseUrl);
await app.RunAsync();
