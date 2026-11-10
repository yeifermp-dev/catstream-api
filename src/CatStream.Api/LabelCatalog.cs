using System.Text.Json;

namespace CatStream.Api;

public static class LabelCatalog
{
    public const int MaxBytes = 1024 * 1024;
    public const string NotConfigured = "not configured";
    public const string NotFound = "file not found";
    public const string PermissionDenied = "permission denied";
    public const string InvalidJson = "invalid JSON";
    public const string WrongShape = "wrong shape or empty";
    public const string TooLarge = "file is too large";

    public readonly record struct LoadResult(bool Succeeded, IReadOnlyList<string> Labels, string Reason, string? Path)
    {
        public static LoadResult Ok(IReadOnlyList<string> labels, string path)
        {
            return new LoadResult(true, labels, "", path);
        }

        public static LoadResult Fail(string reason, string? path)
        {
            return new LoadResult(false, [], reason, path);
        }
    }

    public static LoadResult Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return LoadResult.Fail(NotConfigured, null);
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return LoadResult.Fail(NotFound, path);
        }

        try
        {
            var attributes = File.GetAttributes(full);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                return LoadResult.Fail(NotFound, full);
            }

            var length = new FileInfo(full).Length;
            if (length == 0)
            {
                return LoadResult.Fail(InvalidJson, full);
            }

            if (length > MaxBytes)
            {
                return LoadResult.Fail(TooLarge, full);
            }

            using var stream = File.Open(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var document = JsonDocument.Parse(stream);
            if (!TryRead(document.RootElement, out var labels))
            {
                return LoadResult.Fail(WrongShape, full);
            }

            return LoadResult.Ok(labels, full);
        }
        catch (JsonException)
        {
            return LoadResult.Fail(InvalidJson, full);
        }
        catch (UnauthorizedAccessException)
        {
            return LoadResult.Fail(PermissionDenied, full);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return LoadResult.Fail(NotFound, full);
        }
        catch (IOException ex) when (IsAccessDenied(ex))
        {
            return LoadResult.Fail(PermissionDenied, full);
        }
        catch (IOException)
        {
            return LoadResult.Fail(NotFound, full);
        }
    }

    private static bool TryRead(JsonElement root, out IReadOnlyList<string> labels)
    {
        labels = [];
        if (root.ValueKind == JsonValueKind.Array)
        {
            return TryReadArray(root, out labels);
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("classes", out var classes))
            {
                return classes.ValueKind == JsonValueKind.Array && TryReadArray(classes, out labels);
            }

            if (root.TryGetProperty("labels", out var wrapped) && wrapped.ValueKind == JsonValueKind.Array)
            {
                return TryReadArray(wrapped, out labels);
            }
        }

        return false;
    }

    private static bool TryReadArray(JsonElement array, out IReadOnlyList<string> labels)
    {
        var list = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                labels = [];
                return false;
            }

            var label = item.GetString();
            if (string.IsNullOrEmpty(label))
            {
                labels = [];
                return false;
            }

            list.Add(label);
        }

        if (list.Count == 0)
        {
            labels = [];
            return false;
        }

        labels = list;
        return true;
    }

    private static bool IsAccessDenied(IOException ex)
    {
        var code = ex.HResult & 0xFFFF;
        if (code is 5 or 13)
        {
            return true;
        }

        return ex.Message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase);
    }
}
