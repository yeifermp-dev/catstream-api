using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace CatStream.Api;

public sealed class CloudflareAccessValidator
{
    private readonly HttpClient _http;
    private readonly AuthSettings _auth;
    private readonly ILogger<CloudflareAccessValidator> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _cachedJwks;
    private DateTimeOffset _cachedAt;

    public CloudflareAccessValidator(HttpClient http, AuthSettings auth, ILogger<CloudflareAccessValidator> logger)
    {
        _http = http;
        _auth = auth;
        _logger = logger;
    }

    public async Task<bool> IsValidAsync(string? token, CancellationToken cancellationToken)
    {
        if (!_auth.CloudflareEnabled)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(token) || !IsCompactJwt(token))
        {
            return false;
        }

        IReadOnlyList<SecurityKey> keys;
        try
        {
            keys = await GetKeysAsync(force: false, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "cloudflare access certificate fetch failed");
            return false;
        }

        if (await ValidateAsync(token, keys))
        {
            return true;
        }

        try
        {
            keys = await GetKeysAsync(force: true, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "cloudflare access certificate refresh failed");
            return false;
        }

        return await ValidateAsync(token, keys);
    }

    private async Task<bool> ValidateAsync(string token, IReadOnlyList<SecurityKey> keys)
    {
        var handler = new JsonWebTokenHandler();
        var result = await handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = "https://" + _auth.CloudflareTeamHost,
            ValidAudience = _auth.CloudflareAudience,
            IssuerSigningKeys = keys,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ClockSkew = TimeSpan.FromMinutes(1),
        });
        return result.IsValid;
    }

    private static bool IsCompactJwt(string token)
    {
        if (token.Length is < 20 or > 32768)
        {
            return false;
        }

        var dots = 0;
        var current = 0;
        foreach (var c in token)
        {
            if (c == '.')
            {
                if (current == 0)
                {
                    return false;
                }

                dots++;
                current = 0;
                continue;
            }

            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '='))
            {
                return false;
            }

            current++;
        }

        return dots == 2 && current > 0;
    }

    private async Task<IReadOnlyList<SecurityKey>> GetKeysAsync(bool force, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!force && _cachedJwks is not null && DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromHours(1))
            {
                return new JsonWebKeySet(_cachedJwks).GetSigningKeys().ToList();
            }

            var url = "https://" + _auth.CloudflareTeamHost + "/cdn-cgi/access/certs";
            var json = await _http.GetStringAsync(url, cancellationToken);
            _ = new JsonWebKeySet(json);
            _cachedJwks = json;
            _cachedAt = DateTimeOffset.UtcNow;
            return new JsonWebKeySet(json).GetSigningKeys().ToList();
        }
        finally
        {
            _gate.Release();
        }
    }
}
