namespace CatStream.Api;

internal static class SnapshotCleanup
{
    public static void Remove(string snapshotDir, IReadOnlyList<string> paths, ILoggerFactory loggerFactory)
    {
        var denied = 0;
        var rejected = 0;
        foreach (var path in paths)
        {
            var status = SnapshotFiles.Remove(snapshotDir, path);
            if (status == SnapshotFiles.OpenStatus.Denied)
            {
                denied++;
            }
            else if (status == SnapshotFiles.OpenStatus.Rejected)
            {
                rejected++;
            }
        }

        var logger = loggerFactory.CreateLogger("CatStream.Snapshot");
        if (denied > 0)
        {
            logger.LogWarning("snapshot delete was not permitted for {Count} file(s)", denied);
        }

        if (rejected > 0)
        {
            logger.LogWarning("snapshot delete skipped {Count} path(s) outside the snapshot directory", rejected);
        }
    }
}
