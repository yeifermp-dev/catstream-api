using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;

namespace CatStream.Api;

internal static class CatStreamPipeline
{
    public static void Use(WebApplication app, CatStreamSettings settings)
    {
        app.Use(async (context, next) =>
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                await next();
            }
            finally
            {
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("CatStream.Request");
                logger.LogInformation(
                    "request {Method} {Path} {StatusCode} {ElapsedMs}",
                    context.Request.Method,
                    context.Request.Path.Value,
                    context.Response.StatusCode,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        });

        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            ExceptionHandler = async context =>
            {
                if (context.Response.HasStarted)
                {
                    return;
                }

                var feature = context.Features.Get<IExceptionHandlerFeature>();
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("CatStream");
                logger.LogError(feature?.Error, "request failed");
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsJsonAsync(new { error = "internal error" });
            },
        });

        app.UseJsonApiErrors();
        if (settings.CorsOrigins.Count > 0)
        {
            app.UseCors();
        }

        // The shell is anonymous so the browser can load it before sign-in.
        app.UseCatStreamWeb(settings);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapCatStream();
    }
}
