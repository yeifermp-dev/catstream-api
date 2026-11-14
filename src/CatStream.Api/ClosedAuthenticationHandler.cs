using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace CatStream.Api;

public sealed class ClosedAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public ClosedAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        return Task.FromResult(AuthenticateResult.NoResult());
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Context.Items[ApiAuth.ReasonItem] is not string)
        {
            var hasHeader = Request.Headers.ContainsKey("Authorization");
            ApiAuth.SetReason(Context, hasHeader ? "invalid token" : "no header");
        }

        return ApiAuth.WriteUnauthorizedAsync(Context, Context.RequestServices.GetRequiredService<ILoggerFactory>());
    }
}
