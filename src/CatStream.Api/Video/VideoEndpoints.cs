namespace CatStream.Api;

public static class VideoEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/video/{cameraId}/{**path}", async (
            string cameraId,
            string path,
            HttpContext context,
            VideoProxy proxy,
            CancellationToken cancellationToken) =>
        {
            await proxy.ForwardAsync(cameraId, path, context, cancellationToken);
        });
    }
}
