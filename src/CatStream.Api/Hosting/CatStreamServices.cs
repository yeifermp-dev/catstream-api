using System.Net;
using System.Text.Json;
using Npgsql;

namespace CatStream.Api;

internal static class CatStreamServices
{
    public static void Add(WebApplicationBuilder builder, CatStreamSettings settings)
    {
        builder.Services.AddSingleton(settings);
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        });

        if (settings.ConnectionString is not null)
        {
            builder.Services.AddSingleton(NpgsqlDataSource.Create(settings.ConnectionString));
        }

        builder.Services.AddSingleton(sp => new StreamCatalog(sp.GetService<NpgsqlDataSource>()));
        builder.Services.AddHttpClient<VideoProxy>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
        });

        if (settings.Push.Enabled)
        {
            builder.Services.AddHttpClient<ExpoPushClient>(client =>
            {
                client.BaseAddress = new Uri(ExpoPushClient.BaseUrl);
                client.Timeout = TimeSpan.FromSeconds(20);
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
            });
        }

        if (settings.WebPush.Enabled)
        {
            builder.Services.AddHttpClient("web-push", client => client.Timeout = TimeSpan.FromSeconds(15))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    AutomaticDecompression = DecompressionMethods.None,
                });
            builder.Services.AddSingleton<IWebPushSender>(sp => new WebPushClientSender(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("web-push"),
                sp.GetRequiredService<CatStreamSettings>().WebPush));
        }

        if (settings.Push.Enabled || settings.WebPush.Enabled)
        {
            builder.Services.AddSingleton(sp => new PushNotifier(
                sp.GetService<NpgsqlDataSource>(),
                settings.Push.Enabled ? sp.GetRequiredService<ExpoPushClient>() : null,
                sp.GetRequiredService<CatStreamSettings>(),
                sp.GetRequiredService<ILogger<PushNotifier>>(),
                settings.WebPush.Enabled ? sp.GetRequiredService<IWebPushSender>() : null));
            builder.Services.AddHostedService<PushWorker>();
        }

        if (settings.CorsOrigins.Count > 0)
        {
            builder.Services.AddCors(options =>
            {
                options.AddDefaultPolicy(policy =>
                    policy.WithOrigins([.. settings.CorsOrigins])
                        .WithHeaders("authorization")
                        .AllowAnyMethod()
                        .AllowCredentials());
            });
        }
    }
}
