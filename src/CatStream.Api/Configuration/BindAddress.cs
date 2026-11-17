namespace CatStream.Api;

public static class BindAddress
{
    public const string DefaultUrl = "http://127.0.0.1:5080";

    public static void ApplyProcessDefault()
    {
        var resolved = Resolve(
            Environment.GetEnvironmentVariable("ASPNETCORE_URLS"),
            Environment.GetEnvironmentVariable("CATSTREAM_URLS"));
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", resolved);
    }

    public static string Resolve(string? aspnetcoreUrls, string? dedicatedUrls)
    {
        var chosen = Clean(aspnetcoreUrls) ?? Clean(dedicatedUrls) ?? DefaultUrl;
        if (!IsLoopbackOnly(chosen))
        {
            throw new InvalidOperationException("Refusing to listen outside localhost. Use http://127.0.0.1:5080.");
        }

        return chosen;
    }

    public static bool IsLoopbackOnly(string urls)
    {
        var any = false;
        foreach (var part in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            any = true;
            if (!Uri.TryCreate(part, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (uri.Scheme is not ("http" or "https"))
            {
                return false;
            }

            if (uri.AbsolutePath is not "/" || !string.IsNullOrEmpty(uri.Query))
            {
                return false;
            }

            if (!uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && uri.Host != "127.0.0.1")
            {
                return false;
            }
        }

        return any;
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith('<') && trimmed.EndsWith('>'))
        {
            return null;
        }

        return trimmed;
    }
}

