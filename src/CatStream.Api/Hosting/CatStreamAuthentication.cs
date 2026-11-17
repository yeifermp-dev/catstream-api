using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Identity.Web;

namespace CatStream.Api;

internal static class CatStreamAuthentication
{
    public static void Add(WebApplicationBuilder builder, CatStreamSettings settings)
    {
        if (settings.EntraJwt.Enabled)
        {
            var authentication = builder.Services.AddAuthentication(EntraBearer.Scheme);
            EntraBearer.Add(authentication, settings.EntraJwt);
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
        else
        {
            builder.Services.AddAuthentication(EntraBearer.Scheme)
                .AddScheme<AuthenticationSchemeOptions, ClosedAuthenticationHandler>(EntraBearer.Scheme, _ => { });
        }

        builder.Services.AddAuthorization(options =>
        {
            var policy = settings.EntraJwt.Enabled || !settings.Auth.EntraEnabled
                ? new AuthorizationPolicyBuilder(EntraBearer.Scheme)
                : new AuthorizationPolicyBuilder();
            options.FallbackPolicy = policy.RequireAuthenticatedUser().Build();
        });
    }

    public static void LogMode(WebApplication app, CatStreamSettings settings)
    {
        app.Logger.LogInformation(
            "auth mode: entra bearer is the only auth mode ({State}); push {Push}; webpush {WebPush}",
            settings.EntraJwt.Enabled ? "on" : "off",
            settings.Push.Enabled ? "on" : "off",
            settings.WebPush.Enabled ? "on" : "off");
        if (!settings.EntraJwt.Enabled && !settings.Auth.EntraEnabled)
        {
            app.Logger.LogInformation(
                "entra bearer is the only auth mode and it is not configured; protected routes return 401. Set CATSTREAM_ENTRA_TENANT_ID and CATSTREAM_ENTRA_API_AUDIENCE.");
        }
    }
}
