using System.Text.Json;

namespace CatStream.Api;

public static class LabelCatalog
{
    public const int MaxBytes = 1024 * 1024;

    public static bool TryLoad(string? path, out IReadOnlyList<string> labels)
    {
        labels = [];
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(path);
            var info = new FileInfo(full);
            if (!info.Exists || info.Length is 0 or > MaxBytes)
            {
                return false;
            }

            using var stream = File.Open(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var document = JsonDocument.Parse(stream);
            return TryRead(document.RootElement, out labels);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool TryRead(JsonElement root, out IReadOnlyList<string> labels)
    {
        labels = [];
        JsonElement array;
        if (root.ValueKind == JsonValueKind.Array)
        {
            array = root;
        }
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("labels", out array) && array.ValueKind == JsonValueKind.Array)
        {
            // A wrapped list keeps the same order as the array in the file.
        }
        else
        {
            return false;
        }

        var list = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var label = item.GetString();
            if (string.IsNullOrEmpty(label))
            {
                return false;
            }

            list.Add(label);
        }

        labels = list;
        return true;
    }
}
