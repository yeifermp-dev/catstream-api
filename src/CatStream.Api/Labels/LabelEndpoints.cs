namespace CatStream.Api;

public static class LabelEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/labels", (CatStreamSettings settings, ILoggerFactory loggerFactory) =>
        {
            var loaded = LabelCatalog.Load(settings.LabelsPath);
            if (!loaded.Succeeded)
            {
                return ApiResults.LabelsUnavailable(loggerFactory, loaded);
            }

            return Results.Ok(new LabelsResponse(loaded.Labels));
        });
    }
}
