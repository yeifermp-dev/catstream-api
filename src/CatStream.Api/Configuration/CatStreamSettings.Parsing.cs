namespace CatStream.Api;

public sealed partial class CatStreamSettings
{
    private static bool ParseBool(string? text, bool fallback, string name)
    {
        if (text is null)
        {
            return fallback;
        }

        if (!bool.TryParse(text, out var value))
        {
            throw new InvalidOperationException(name + " must be true or false.");
        }

        return value;
    }

    private static int ParseSeconds(string? text, int fallback, string name, bool allowZero)
    {
        var raw = text ?? fallback.ToString();
        if (!int.TryParse(raw, out var seconds) || seconds < 0 || (!allowZero && seconds == 0))
        {
            throw new InvalidOperationException(allowZero
                ? name + " must be a non-negative number of seconds."
                : name + " must be a positive number of seconds.");
        }

        return seconds;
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
