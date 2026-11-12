using Microsoft.IdentityModel.Tokens;

namespace CatStream.Api;

public static class ApiAuth
{
    public const string ReasonItem = "CatStream.AuthFailure";
    public const string LoggedItem = "CatStream.AuthFailureLogged";

    public static void SetReason(HttpContext context, string reason)
    {
        if (context.Items[ReasonItem] is "missing scope")
        {
            return;
        }

        context.Items[ReasonItem] = reason;
    }

    public static string ReasonFor(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SecurityTokenInvalidAudienceException)
            {
                return "wrong audience";
            }
        }

        return "invalid token";
    }

    public static async Task WriteUnauthorizedAsync(HttpContext context, ILoggerFactory loggerFactory)
    {
        if (context.Items[LoggedItem] is not true)
        {
            context.Items[LoggedItem] = true;
            var reason = context.Items[ReasonItem] as string ?? "no header";
            loggerFactory.CreateLogger("CatStream.Auth").LogInformation("api auth rejected: {Reason}", reason);
        }

        if (context.Response.HasStarted)
        {
            return;
        }

        if (!context.Response.Headers.ContainsKey("WWW-Authenticate"))
        {
            context.Response.Headers.Append("WWW-Authenticate", "Bearer");
        }

        if (context.Response.StatusCode == StatusCodes.Status401Unauthorized && context.Response.ContentType is not null)
        {
            return;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { error = "unauthorized" }, context.RequestAborted);
    }
}
