using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace CatStream.Api;

public sealed record EntraJwtSettings(
    bool Enabled,
    string? TenantId,
    string? Audience,
    string? ApiClientId,
    string RequiredScope)
{
    public const string DefaultScope = "CatStream.Access";

    public static EntraJwtSettings Disabled { get; } = new(false, null, null, null, DefaultScope);
}

public static class EntraBearer
{
    public const string Scheme = "EntraBearer";
    public const string MetadataHost = "https://login.microsoftonline.com/";

    public static EntraJwtSettings Load(IConfiguration configuration)
    {
        var tenant = Pick(configuration, "CATSTREAM_ENTRA_TENANT_ID", "CatStream:EntraTenantId");
        var audience = Pick(configuration, "CATSTREAM_ENTRA_API_AUDIENCE", "CatStream:EntraApiAudience");
        var scope = Pick(configuration, "CATSTREAM_ENTRA_REQUIRED_SCOPE", "CatStream:EntraRequiredScope");
        if (!TryEnable(tenant, audience, scope, out var settings))
        {
            return EntraJwtSettings.Disabled;
        }

        return settings;
    }

    public static bool TryEnable(string? tenant, string? audience, string? scope, out EntraJwtSettings settings)
    {
        settings = EntraJwtSettings.Disabled;
        if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(audience))
        {
            return false;
        }

        var tenantId = tenant.Trim();
        if (!Guid.TryParseExact(tenantId, "D", out _))
        {
            return false;
        }

        var aud = audience.Trim();
        const string prefix = "api://";
        var clientId = aud.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? aud[prefix.Length..].Trim().TrimEnd('/')
            : aud;
        if (clientId.Length == 0 || clientId.Contains('/') || clientId.Contains(' '))
        {
            return false;
        }

        var required = string.IsNullOrWhiteSpace(scope) ? EntraJwtSettings.DefaultScope : scope.Trim().TrimEnd('/');
        var slash = required.LastIndexOf('/');
        if (slash >= 0)
        {
            required = required[(slash + 1)..];
        }

        if (required.Length == 0 || required.Contains(' ') || required.Any(char.IsControl))
        {
            return false;
        }

        settings = new EntraJwtSettings(true, tenantId, aud, clientId, required);
        return true;
    }

    public static string Authority(EntraJwtSettings settings)
    {
        return MetadataHost + settings.TenantId + "/v2.0";
    }

    public static void Add(AuthenticationBuilder builder, EntraJwtSettings settings)
    {
        var authority = Authority(settings);
        builder.AddJwtBearer(Scheme, options =>
        {
            options.Authority = authority;
            options.MetadataAddress = authority + "/.well-known/openid-configuration";
            options.RequireHttpsMetadata = true;
            options.MapInboundClaims = false;
            options.IncludeErrorDetails = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = authority,
                ValidateAudience = true,
                ValidAudiences = [settings.Audience!, settings.ApiClientId!],
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                NameClaimType = "sub",
                ClockSkew = TimeSpan.FromMinutes(2),
            };
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    if (context.Request.Headers.ContainsKey("Authorization"))
                    {
                        return Task.CompletedTask;
                    }

                    if (!QueryTokens.AllowsAccessToken(context.Request.Path))
                    {
                        return Task.CompletedTask;
                    }

                    if (!context.Request.Query.TryGetValue(QueryTokens.AccessToken, out var values) || values.Count != 1)
                    {
                        return Task.CompletedTask;
                    }

                    var token = values.ToString();
                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        context.Token = token;
                        context.HttpContext.Items[QueryTokens.AuthorizedItem] = false;
                    }

                    return Task.CompletedTask;
                },
                OnAuthenticationFailed = context =>
                {
                    ApiAuth.SetReason(context.HttpContext, ApiAuth.ReasonFor(context.Exception));
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    if (!HasScope(context.Principal, settings.RequiredScope))
                    {
                        ApiAuth.SetReason(context.HttpContext, "missing scope");
                        context.Fail("missing scope");
                        return Task.CompletedTask;
                    }

                    if (context.HttpContext.Items[QueryTokens.AuthorizedItem] is false)
                    {
                        context.HttpContext.Items[QueryTokens.AuthorizedItem] = true;
                    }

                    return Task.CompletedTask;
                },
                OnChallenge = async context =>
                {
                    context.HandleResponse();
                    if (context.HttpContext.Items[ApiAuth.ReasonItem] is not string)
                    {
                        var hasHeader = context.Request.Headers.ContainsKey("Authorization");
                        ApiAuth.SetReason(context.HttpContext, hasHeader ? "invalid token" : "no header");
                    }

                    await ApiAuth.WriteUnauthorizedAsync(
                        context.HttpContext,
                        context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>());
                },
            };
        });
    }

    public static bool HasScope(ClaimsPrincipal? principal, string required)
    {
        if (principal is null)
        {
            return false;
        }

        foreach (var claim in principal.Claims)
        {
            if (claim.Type is not ("scp" or "http://schemas.microsoft.com/identity/claims/scope"))
            {
                continue;
            }

            foreach (var part in claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(part, required, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? Pick(IConfiguration configuration, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = configuration[key];
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var trimmed = value.Trim();
            if (trimmed.StartsWith('<') && trimmed.EndsWith('>'))
            {
                continue;
            }

            return trimmed;
        }

        return null;
    }
}
