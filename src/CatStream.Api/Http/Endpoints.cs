namespace CatStream.Api;

public static class Endpoints
{
    public static WebApplication MapCatStream(this WebApplication app)
    {
        HealthEndpoints.Map(app);
        var api = app.MapGroup("/api");
        CameraEndpoints.Map(api);
        EventEndpoints.Map(api);
        LabelEndpoints.Map(api);
        StatsEndpoints.Map(api);
        PushEndpoints.Map(api);
        WebPushEndpoints.Map(api);
        VideoEndpoints.Map(api);
        return app;
    }
}
