namespace CatStream.Api;

public sealed partial class CatStreamSettings
{
    private static bool TryUseWebRoot(string? configured, out string resolved)
    {
        resolved = "";
        if (configured is null)
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(configured);
            if (!Directory.Exists(full))
            {
                return false;
            }

            resolved = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return resolved.Length > 0;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> ParseOrigins(string? text)
    {
        if (text is null)
        {
            return [];
        }

        var origins = new List<string>();
        foreach (var origin in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https")
                || uri.AbsolutePath != "/"
                || !string.IsNullOrEmpty(uri.Query))
            {
                throw new InvalidOperationException("CATSTREAM_CORS_ORIGINS entries must be absolute http or https origins.");
            }

            origins.Add(uri.GetLeftPart(UriPartial.Authority));
        }

        return origins;
    }
}
