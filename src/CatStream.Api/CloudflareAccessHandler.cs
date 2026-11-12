using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace CatStream.Api;

public sealed class CloudflareAccessHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "CloudflareAccess";

    private readonly CloudflareAccessValidator _validator;

    public CloudflareAccessHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        CloudflareAccessValidator validator)
        : base(options, logger, encoder)
    {
        _validator = validator;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (HttpMethods.IsOptions(Request.Method) || Request.Path.StartsWithSegments("/health"))
        {
            return AuthenticateResult.NoResult();
        }

        var token = AccessToken.Read(Request.Headers);
        if (string.IsNullOrWhiteSpace(token))
        {
            return AuthenticateResult.NoResult();
        }

        if (!await _validator.IsValidAsync(token, Context.RequestAborted))
        {
            return AuthenticateResult.Fail("cloudflare access rejected");
        }

        var identity = new ClaimsIdentity(SchemeName);
        identity.AddClaim(new Claim("cf_access", "1"));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Context.Items[ApiAuth.ReasonItem] is not string)
        {
            var token = AccessToken.Read(Request.Headers);
            ApiAuth.SetReason(Context, string.IsNullOrWhiteSpace(token) ? "no header" : "invalid token");
        }

        return ApiAuth.WriteUnauthorizedAsync(Context, Context.RequestServices.GetRequiredService<ILoggerFactory>());
    }
}
