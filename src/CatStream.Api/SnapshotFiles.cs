using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CatStream.Api;

public static class SnapshotFiles
{
    public enum OpenStatus
    {
        Opened,
        Missing,
        Rejected,
        Denied,
        Removed,
    }

    public readonly record struct OpenResult(OpenStatus Status, Stream? Stream);

    public static OpenResult Open(string snapshotDir, string? relativePath)
    {
        if (!TryResolveInside(snapshotDir, relativePath, out var fullPath, out var status))
        {
            return new OpenResult(status, null);
        }

        return TryOpenFile(fullPath);
    }

    public static OpenStatus Remove(string snapshotDir, string? relativePath)
    {
        if (!TryResolveInside(snapshotDir, relativePath, out var fullPath, out var status))
        {
            return status;
        }

        try
        {
            File.Delete(fullPath);
            return OpenStatus.Removed;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return OpenStatus.Missing;
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            return OpenStatus.Denied;
        }
        catch (IOException)
        {
            return OpenStatus.Denied;
        }
    }

    private static bool TryResolveInside(string snapshotDir, string? relativePath, out string fullPath, out OpenStatus status)
    {
        fullPath = "";
        if (!TryLexicalRelative(relativePath, out var segments))
        {
            status = OpenStatus.Rejected;
            return false;
        }

        if (!TryRealDirectory(snapshotDir, out var root, out status))
        {
            return false;
        }

        var current = root;
        foreach (var segment in segments)
        {
            if (!TryCombine(current, segment, out var next))
            {
                status = OpenStatus.Rejected;
                return false;
            }

            if (!IsInside(root, next))
            {
                status = OpenStatus.Rejected;
                return false;
            }

            if (!TryResolveEntry(next, root, out current, out status))
            {
                return false;
            }
        }

        if (!IsFileInside(root, current))
        {
            status = OpenStatus.Rejected;
            return false;
        }

        fullPath = current;
        status = OpenStatus.Opened;
        return true;
    }

    private static bool TryLexicalRelative(string? relative, out string[] segments)
    {
        segments = [];
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 512)
        {
            return false;
        }

        if (relative.Contains('\0') || relative.Contains('\\') || relative.IndexOf(':') >= 0)
        {
            return false;
        }

        if (relative[0] == '/' || Path.IsPathRooted(relative))
        {
            return false;
        }

        var parts = relative.Split('/');
        if (parts.Length is 0 or > 16)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (part.Length is 0 or > 255 || part is "." or "..")
            {
                return false;
            }

            foreach (var c in part)
            {
                if (char.IsControl(c))
                {
                    return false;
                }
            }
        }

        segments = parts;
        return true;
    }

    private static bool TryRealDirectory(string snapshotDir, out string realRoot, out OpenStatus failure)
    {
        realRoot = "";
        string full;
        try
        {
            full = Path.GetFullPath(snapshotDir);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            failure = OpenStatus.Rejected;
            return false;
        }

        if (!TryRealPath(full, out realRoot, out failure))
        {
            return false;
        }

        if (!TryAttributes(realRoot, out var attributes, out failure))
        {
            return false;
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            failure = OpenStatus.Missing;
            return false;
        }

        failure = OpenStatus.Opened;
        return true;
    }

    private static bool TryRealPath(string absolutePath, out string real, out OpenStatus failure)
    {
        real = "";
        var segments = absolutePath.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = Path.DirectorySeparatorChar.ToString();
        foreach (var segment in segments)
        {
            if (!TryCombine(current, segment, out var next))
            {
                failure = OpenStatus.Rejected;
                return false;
            }

            if (!TryResolveEntry(next, containingRoot: null, out current, out failure))
            {
                return false;
            }
        }

        real = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (real.Length == 0)
        {
            real = Path.DirectorySeparatorChar.ToString();
        }

        failure = OpenStatus.Opened;
        return true;
    }

    private static bool TryResolveEntry(string path, string? containingRoot, out string resolved, out OpenStatus failure)
    {
        resolved = Path.GetFullPath(path);
        for (var hop = 0; hop < 32; hop++)
        {
            if (!TryReadLink(resolved, out var raw, out failure))
            {
                return false;
            }

            if (raw is null)
            {
                if (!TryAttributes(resolved, out _, out failure))
                {
                    return false;
                }

                failure = OpenStatus.Opened;
                return true;
            }

            var target = AbsoluteLinkTarget(resolved, raw);
            if (containingRoot is not null && !IsInside(containingRoot, target))
            {
                failure = OpenStatus.Rejected;
                return false;
            }

            resolved = target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (resolved.Length == 0)
            {
                resolved = Path.DirectorySeparatorChar.ToString();
            }
        }

        failure = OpenStatus.Rejected;
        return false;
    }

    private static bool TryReadLink(string path, out string? raw, out OpenStatus failure)
    {
        try
        {
            raw = new FileInfo(path).LinkTarget ?? new DirectoryInfo(path).LinkTarget;
            failure = OpenStatus.Opened;
            return true;
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            raw = null;
            failure = OpenStatus.Denied;
            return false;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            raw = null;
            failure = OpenStatus.Missing;
            return false;
        }
        catch (IOException)
        {
            raw = null;
            failure = OpenStatus.Rejected;
            return false;
        }
    }

    private static string AbsoluteLinkTarget(string linkPath, string targetFullName)
    {
        if (Path.IsPathRooted(targetFullName))
        {
            return Path.GetFullPath(targetFullName);
        }

        var parent = Path.GetDirectoryName(Path.GetFullPath(linkPath)) ?? Path.DirectorySeparatorChar.ToString();
        return Path.GetFullPath(Path.Combine(parent, targetFullName));
    }

    private static OpenResult TryOpenFile(string path)
    {
        if (!TryAttributes(path, out var attributes, out var failure))
        {
            return new OpenResult(failure, null);
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            return new OpenResult(OpenStatus.Missing, null);
        }

        // Open the final path without following a symlink. The walk above already
        // resolved links that stay inside the snapshot directory.
        if (OperatingSystem.IsLinux())
        {
            return OpenNoFollow(path);
        }

        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return new OpenResult(OpenStatus.Opened, stream);
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            return new OpenResult(OpenStatus.Denied, null);
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return new OpenResult(OpenStatus.Missing, null);
        }
        catch (IOException)
        {
            return new OpenResult(OpenStatus.Rejected, null);
        }
    }

    private static OpenResult OpenNoFollow(string path)
    {
        const int oRdonly = 0;
        const int oNofollow = 0x20000;
        const int oCloexec = 0x80000;
        const int eacces = 13;
        const int enoent = 2;
        const int enotdir = 20;

        var fd = OpenNative(path, oRdonly | oNofollow | oCloexec);
        if (fd < 0)
        {
            var errno = Marshal.GetLastWin32Error();
            if (errno == eacces)
            {
                return new OpenResult(OpenStatus.Denied, null);
            }

            if (errno is enoent or enotdir)
            {
                return new OpenResult(OpenStatus.Missing, null);
            }

            return new OpenResult(OpenStatus.Rejected, null);
        }

        var handle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        try
        {
            return new OpenResult(OpenStatus.Opened, new FileStream(handle, FileAccess.Read, 4096, isAsync: false));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenNative(string pathname, int flags);

    private static bool TryCombine(string directory, string segment, out string combined)
    {
        combined = "";
        try
        {
            combined = Path.GetFullPath(Path.Combine(directory, segment));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool TryAttributes(string path, out FileAttributes attributes, out OpenStatus failure)
    {
        try
        {
            attributes = File.GetAttributes(path);
            failure = OpenStatus.Opened;
            return true;
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            attributes = default;
            failure = OpenStatus.Denied;
            return false;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            attributes = default;
            failure = OpenStatus.Missing;
            return false;
        }
        catch (IOException)
        {
            attributes = default;
            failure = OpenStatus.Rejected;
            return false;
        }
    }

    private static bool IsInside(string root, string candidate)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(candidate);
        if (full.Equals(rootFull, StringComparison.Ordinal))
        {
            return true;
        }

        var prefix = rootFull + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static bool IsFileInside(string root, string candidate)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(candidate);
        return full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool IsNotFound(Exception ex)
    {
        return ex is FileNotFoundException or DirectoryNotFoundException;
    }

    private static bool IsAccessDenied(Exception ex)
    {
        if (ex is UnauthorizedAccessException)
        {
            return true;
        }

        if (ex is IOException io && ex is not FileNotFoundException and not DirectoryNotFoundException)
        {
            var code = io.HResult & 0xFFFF;
            if (code is 5 or 13)
            {
                return true;
            }

            return io.Message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
