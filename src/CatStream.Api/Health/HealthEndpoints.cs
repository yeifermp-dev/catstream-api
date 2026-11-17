namespace CatStream.Api;

public static class HealthEndpoints
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public static RouteHandlerBuilder Map(WebApplication app)
    {
        return app.MapGet("/health", async (StreamCatalog catalog, ILoggerFactory loggerFactory, CancellationToken cancellationToken) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            try
            {
                if (await catalog.CanConnectAsync(timeout.Token))
                {
                    return Results.Ok(new { status = "ok", database = "ok" });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                loggerFactory.CreateLogger("CatStream.Health").LogWarning(ex, "database health check failed");
            }

            return Results.Json(new { status = "degraded", database = "error" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();
    }
}
