namespace CatStream.Api;

internal static class ApiResults
{
    public static IResult DatabaseUnavailable()
    {
        return Results.Json(new { error = "database unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    public static IResult LabelsUnavailable(ILoggerFactory loggerFactory, LabelCatalog.LoadResult loaded)
    {
        var logger = loggerFactory.CreateLogger("CatStream.Labels");
        if (loaded.Path is null)
        {
            logger.LogWarning("labels file is unavailable: {Reason}", loaded.Reason);
        }
        else
        {
            logger.LogWarning("labels file is unavailable: {Reason} {Path}", loaded.Reason, loaded.Path);
        }

        return Results.Json(new { error = "labels are unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}
