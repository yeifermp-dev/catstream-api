using System.Diagnostics;
using System.Net;
using System.Text.Json;
using CatStream.Api;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Identity.Web;
using Npgsql;

BindAddress.ApplyProcessDefault();

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = false;
    options.UseUtcTimestamp = true;
    options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
    options.JsonWriterOptions = new JsonWriterOptions { Indented = false };
});

var settings = CatStreamSettings.Load(builder.Configuration);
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
    AutomaticDecompression = DecompressionMethods.None,
});
builder.Services.AddHttpClient("cloudflare-access", client => client.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddSingleton(sp => new CloudflareAccessValidator(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("cloudflare-access"),
    sp.GetRequiredService<CatStreamSettings>().Auth,
    sp.GetRequiredService<ILogger<CloudflareAccessValidator>>()));

if (settings.CorsOrigins.Count > 0)
{
    builder.Services.AddCors(options =>
    {
        options.AddPolicy(CatStreamCors.PolicyName, policy =>
            policy.WithOrigins([.. settings.CorsOrigins])
                .AllowCredentials()
                .WithMethods(HttpMethods.Get, HttpMethods.Head, HttpMethods.Options)
                .WithHeaders(CatStreamCors.RequestHeaders));
    });
}

builder.Services.AddAuthorization(options =>
{
    if (!settings.Auth.EntraEnabled)
    {
        return;
    }

    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

if (settings.Auth.EntraEnabled)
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
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "unauthorized" });
        };
    });
}

builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

var app = builder.Build();
app.Logger.LogInformation(
    "auth entra {EntraEnabled} cloudflare {CloudflareEnabled}",
    settings.Auth.EntraEnabled,
    settings.Auth.CloudflareEnabled);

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

app.UseStatusCodePages(async statusContext =>
{
    var response = statusContext.HttpContext.Response;
    if (response.HasStarted || response.StatusCode is not (StatusCodes.Status400BadRequest or StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound))
    {
        return;
    }

    var error = response.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden
        ? "unauthorized"
        : response.StatusCode == StatusCodes.Status404NotFound
            ? "not found"
            : "bad request";
    await response.WriteAsJsonAsync(new { error });
});

if (settings.CorsOrigins.Count > 0)
{
    app.UseCors();
}
if (settings.Auth.EntraEnabled)
{
    app.UseAuthentication();
}

if (settings.Auth.CloudflareEnabled)
{
    app.Use(async (context, next) =>
    {
        if (HttpMethods.IsOptions(context.Request.Method) || context.Request.Path.StartsWithSegments("/health"))
        {
            await next();
            return;
        }

        var validator = context.RequestServices.GetRequiredService<CloudflareAccessValidator>();
        var token = CloudflareAccessValidator.SelectToken(
            context.Request.Headers["Cf-Access-Jwt-Assertion"].FirstOrDefault(),
            context.Request.Headers["cf-access-token"].FirstOrDefault());
        if (!await validator.IsValidAsync(token, context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "unauthorized" });
            return;
        }

        await next();
    });
}

app.UseAuthorization();
app.MapCatStream();
app.Run();

public partial class Program;
