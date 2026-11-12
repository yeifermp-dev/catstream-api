using System.Diagnostics;
using System.Net;
using System.Text.Json;
using CatStream.Api;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Identity.Web;
using Npgsql;

BindAddress.ApplyProcessDefault();

var builder = WebApplication.CreateBuilder(args.Where(arg => !string.Equals(arg, "migrate", StringComparison.OrdinalIgnoreCase)).ToArray());
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = false;
    options.UseUtcTimestamp = true;
    options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
    options.JsonWriterOptions = new JsonWriterOptions { Indented = false };
});

var settings = CatStreamSettings.Load(builder.Configuration);
if (PushSchema.IsMigrateCommand(args) || settings.MigrateOnStartup)
{
    if (settings.ConnectionString is null)
    {
        throw new InvalidOperationException("DATABASE_URL is required to migrate.");
    }

    await using (var migrateSource = NpgsqlDataSource.Create(settings.ConnectionString))
    {
        await PushSchema.ApplyAsync(migrateSource);
    }

    if (PushSchema.IsMigrateCommand(args))
    {
        return;
    }
}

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
builder.Services.AddHttpClient("cloudflare-access", client => client.Timeout = TimeSpan.FromSeconds(5));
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
builder.Services.AddSingleton(sp => new CloudflareAccessValidator(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("cloudflare-access"),
    sp.GetRequiredService<CatStreamSettings>().Auth,
    sp.GetRequiredService<ILogger<CloudflareAccessValidator>>()));

if (settings.CorsOrigins.Count > 0)
{
    builder.Services.AddCors(options =>
    {
        options.AddDefaultPolicy(policy =>
            policy.WithOrigins([.. settings.CorsOrigins])
                .WithHeaders(
                    "authorization",
                    "cf-access-token",
                    "CF-Access-Client-Id",
                    "CF-Access-Client-Secret")
                .AllowAnyMethod()
                .AllowCredentials());
    });
}

if (settings.EntraJwt.Enabled)
{
    var authentication = builder.Services.AddAuthentication();
    EntraBearer.Add(authentication, settings.EntraJwt);
    if (settings.Auth.CloudflareEnabled)
    {
        authentication.AddScheme<AuthenticationSchemeOptions, CloudflareAccessHandler>(CloudflareAccessHandler.SchemeName, _ => { });
    }
}
else if (settings.Auth.EntraEnabled)
{
    builder.Configuration["AzureAd:Instance"] = "https://login.microsoftonline.com/";
    builder.Configuration["AzureAd:TenantId"] = settings.Auth.TenantId;
    builder.Configuration["AzureAd:ClientId"] = settings.Auth.ClientId ?? settings.Auth.Audience;
    builder.Configuration["AzureAd:Audience"] = settings.Auth.Audience;
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddMicrosoftIdentityWebApi(builder.Configuration.GetSection("AzureAd"));
    builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
    {
        options.Events ??= new JwtBearerEvents();
        options.Events.OnChallenge = async context =>
        {
            context.HandleResponse();
            if (context.HttpContext.Items[ApiAuth.ReasonItem] is not string)
            {
                ApiAuth.SetReason(context.HttpContext, context.Request.Headers.ContainsKey("Authorization") ? "invalid token" : "no header");
            }

            await ApiAuth.WriteUnauthorizedAsync(context.HttpContext, context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>());
        };
        options.Events.OnForbidden = async context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "unauthorized" }, context.HttpContext.RequestAborted);
        };
    });
}

builder.Services.AddAuthorization(options =>
{
    if (settings.EntraJwt.Enabled)
    {
        var schemes = new List<string> { EntraBearer.Scheme };
        if (settings.Auth.CloudflareEnabled)
        {
            schemes.Add(CloudflareAccessHandler.SchemeName);
        }

        options.FallbackPolicy = new AuthorizationPolicyBuilder([.. schemes])
            .RequireAuthenticatedUser()
            .Build();
    }
    else if (settings.Auth.EntraEnabled)
    {
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();
    }
});

builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

var app = builder.Build();
app.Logger.LogInformation(
    "auth modes: entra bearer {EntraBearer}, cloudflare access {CloudflareAccess}, legacy entra {LegacyEntra}, push {Push}, webpush {WebPush}",
    settings.EntraJwt.Enabled ? "on" : "off",
    settings.Auth.CloudflareEnabled ? "on" : "off",
    settings.Auth.EntraEnabled ? "on" : "off",
    settings.Push.Enabled ? "on" : "off",
    settings.WebPush.Enabled ? "on" : "off");
if (!settings.EntraJwt.Enabled)
{
    app.Logger.LogInformation("entra bearer auth disabled");
}

if (settings.EntraJwt.Enabled && !settings.Auth.CloudflareEnabled)
{
    app.Logger.LogWarning(
        "entra bearer is on but cloudflare access is not configured; set CATSTREAM_CF_ACCESS_TEAM and CATSTREAM_CF_ACCESS_AUD");
}

if (settings.ConnectionString is not null)
{
    await PushSchema.EnsureCorrectionsAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), app.Logger);
}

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

// The shell is anonymous. Cloudflare Access already gates the hostname, and the
// browser has to load it before the app can sign in and call /api.
app.UseCatStreamWeb(settings);

if (settings.EntraJwt.Enabled || settings.Auth.EntraEnabled)
{
    app.UseAuthentication();
}

if (settings.Auth.CloudflareEnabled && !settings.EntraJwt.Enabled)
{
    app.Use(async (context, next) =>
    {
        if (HttpMethods.IsOptions(context.Request.Method) || context.Request.Path.StartsWithSegments("/health"))
        {
            await next();
            return;
        }

        var validator = context.RequestServices.GetRequiredService<CloudflareAccessValidator>();
        var token = AccessToken.Read(context.Request.Headers);
        if (!await validator.IsValidAsync(token, context.RequestAborted))
        {
            ApiAuth.SetReason(context, string.IsNullOrWhiteSpace(token) ? "no header" : "invalid token");
            await ApiAuth.WriteUnauthorizedAsync(context, context.RequestServices.GetRequiredService<ILoggerFactory>());
            return;
        }

        await next();
    });
}

app.UseAuthorization();
app.MapCatStream();
app.Run();

public partial class Program;
