namespace CatStream.Api;

public static class ApiErrors
{
    public static string? NameFor(int statusCode)
    {
        return statusCode switch
        {
            StatusCodes.Status400BadRequest => "bad_request",
            StatusCodes.Status401Unauthorized => "unauthorized",
            StatusCodes.Status403Forbidden => "unauthorized",
            StatusCodes.Status404NotFound => "not_found",
            _ => null,
        };
    }

    public static void UseJsonApiErrors(this IApplicationBuilder app)
    {
        app.Use(async (context, next) =>
        {
            await next();
            if (!context.Request.Path.StartsWithSegments("/api"))
            {
                return;
            }

            var error = NameFor(context.Response.StatusCode);
            if (error is null
                || context.Response.HasStarted
                || context.Response.ContentLength is > 0
                || context.Response.ContentType is not null)
            {
                return;
            }

            await context.Response.WriteAsJsonAsync(new { error }, context.RequestAborted);
        });
    }
}
