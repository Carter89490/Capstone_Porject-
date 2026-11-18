using System.Text.Json;

namespace Server.Http;

/// <summary>
/// Every error is application/problem+json with a machine-readable <c>code</c>.
/// See docs/api-contract.md, "Errors".
/// </summary>
internal static class Problems
{
    public static IResult Of(int status, string code, string title, string? detail = null) =>
        Results.Json(Body(status, code, title, detail), contentType: "application/problem+json", statusCode: status);

    public static Task WriteAsync(HttpContext context, int status, string code, string title, string? detail = null)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(Body(status, code, title, detail), JsonSerializerOptions.Web));
    }

    public static IResult BadRequest(string detail) => Of(400, "invalid_request", "Invalid request", detail);

    public static IResult NotFound(string detail = "Not found") => Of(404, "not_found", "Not found", detail);

    private static object Body(int status, string code, string title, string? detail) =>
        new { type = "about:blank", title, status, code, detail };
}
