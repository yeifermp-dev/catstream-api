using CatStream.Api;
using Microsoft.Extensions.Configuration;

namespace CatStream.Api.Tests;

public class SnapshotPathTests
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xD9];
    private static readonly byte[] Secret = [9, 8, 7, 6, 5, 4, 3];

    [Fact]
    public void SnapshotDirectoryDefaultsToTheWorkerPath()
    {
        var settings = CatStreamSettings.Load(new ConfigurationBuilder().AddInMemoryCollection().Build());
        Assert.Equal("/opt/catstream-vision-worker/data/snapshots", settings.SnapshotDir);
        Assert.Null(settings.LabelsPath);

        var configured = CatStreamSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CATSTREAM_SNAPSHOT_DIR"] = "/tmp/snapshots",
            ["CatStream:LabelsPath"] = "/tmp/labels.json",
        }).Build());
        Assert.Equal("/tmp/snapshots", configured.SnapshotDir);
        Assert.Equal("/tmp/labels.json", configured.LabelsPath);

        var placeholders = CatStreamSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CATSTREAM_SNAPSHOT_DIR"] = "<SNAPSHOT_DIR>",
            ["CATSTREAM_LABELS_PATH"] = "<LABELS_PATH>",
        }).Build());
        Assert.Equal(CatStreamSettings.DefaultSnapshotDir, placeholders.SnapshotDir);
        Assert.Null(placeholders.LabelsPath);
    }

    [Fact]
    public void LabelsKeepFileOrderAndRejectABadFile()
    {
        var root = Directory.CreateTempSubdirectory("labels-");
        try
        {
            var path = Path.Combine(root.FullName, "labels.json");
            File.WriteAllText(path, "[\"z-label\",\"a-label\",\"m-label\"]");
            Assert.True(LabelCatalog.TryLoad(path, out var labels));
            Assert.Equal(["z-label", "a-label", "m-label"], labels);

            File.WriteAllText(path, "{\"labels\":[\"second\",\"first\"]}");
            Assert.True(LabelCatalog.TryLoad(path, out var wrapped));
            Assert.Equal(["second", "first"], wrapped);

            File.WriteAllText(path, "[1,2]");
            Assert.False(LabelCatalog.TryLoad(path, out _));
            Assert.False(LabelCatalog.TryLoad(Path.Combine(root.FullName, "missing.json"), out _));
            Assert.False(LabelCatalog.TryLoad(null, out _));
        }
        finally
        {
            Directory.Delete(root.FullName, true);
        }
    }

    [Fact]
    public void ContainedFileIsOpenedAndTraversalIsRejected()
    {
        var root = Directory.CreateTempSubdirectory("snap-");
        var outside = Directory.CreateTempSubdirectory("out-");
        try
        {
            var relative = "cam1/2026-11-04/frame.jpg";
            var file = Path.Combine(root.FullName, "cam1", "2026-11-04", "frame.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, Jpeg);
            var outsideFile = Path.Combine(outside.FullName, "secret.jpg");
            File.WriteAllBytes(outsideFile, Secret);

            var opened = SnapshotFiles.Open(root.FullName, relative);
            Assert.Equal(SnapshotFiles.OpenStatus.Opened, opened.Status);
            Assert.Equal(Jpeg, ReadAll(opened));

            Assert.Equal(SnapshotFiles.OpenStatus.Missing, SnapshotFiles.Open(root.FullName, "cam1/missing.jpg").Status);
            Assert.Equal(SnapshotFiles.OpenStatus.Missing, SnapshotFiles.Open(Path.Combine(root.FullName, "absent"), relative).Status);
            Assert.Equal(SnapshotFiles.OpenStatus.Rejected, SnapshotFiles.Open(root.FullName, "../secret.jpg").Status);
            Assert.Equal(SnapshotFiles.OpenStatus.Rejected, SnapshotFiles.Open(root.FullName, "cam1/../../secret.jpg").Status);
            Assert.Equal(SnapshotFiles.OpenStatus.Rejected, SnapshotFiles.Open(root.FullName, outsideFile).Status);
            Assert.Equal(SnapshotFiles.OpenStatus.Rejected, SnapshotFiles.Open(root.FullName, "cam1/./frame.jpg").Status);
            Assert.Equal(SnapshotFiles.OpenStatus.Rejected, SnapshotFiles.Open(root.FullName, "cam1//frame.jpg").Status);
            Assert.Equal(SnapshotFiles.OpenStatus.Rejected, SnapshotFiles.Open(root.FullName, "a\\b.jpg").Status);
            Assert.Equal(SnapshotFiles.OpenStatus.Rejected, SnapshotFiles.Open(root.FullName, "a\0b.jpg").Status);
            Assert.Equal(SnapshotFiles.OpenStatus.Missing, SnapshotFiles.Open(root.FullName, "cam1/%2e%2e/secret.jpg").Status);

            var sibling = Path.Combine(Path.GetDirectoryName(root.FullName)!, root.Name + "-evil");
            Directory.CreateDirectory(sibling);
            File.WriteAllBytes(Path.Combine(sibling, "secret.jpg"), Secret);
            Directory.CreateSymbolicLink(Path.Combine(root.FullName, "escape"), sibling);
            var escaped = SnapshotFiles.Open(root.FullName, "escape/secret.jpg");
            Assert.Equal(SnapshotFiles.OpenStatus.Rejected, escaped.Status);
            Assert.Null(escaped.Stream);

            File.CreateSymbolicLink(Path.Combine(root.FullName, "rel.jpg"), "../" + Path.GetFileName(outsideFile));
            Assert.Equal(SnapshotFiles.OpenStatus.Rejected, SnapshotFiles.Open(root.FullName, "rel.jpg").Status);

            File.CreateSymbolicLink(Path.Combine(root.FullName, "link.jpg"), "cam1/2026-11-04/frame.jpg");
            var linked = SnapshotFiles.Open(root.FullName, "link.jpg");
            Assert.Equal(SnapshotFiles.OpenStatus.Opened, linked.Status);
            Assert.Equal(Jpeg, ReadAll(linked));

            var viaRootLink = Path.Combine(Path.GetTempPath(), "snap-link-" + Guid.NewGuid().ToString("N"));
            Directory.CreateSymbolicLink(viaRootLink, root.FullName);
            try
            {
                var through = SnapshotFiles.Open(viaRootLink, relative);
                Assert.Equal(SnapshotFiles.OpenStatus.Opened, through.Status);
                Assert.Equal(Jpeg, ReadAll(through));
            }
            finally
            {
                File.Delete(viaRootLink);
            }
        }
        finally
        {
            Directory.Delete(root.FullName, true);
            Directory.Delete(outside.FullName, true);
            var sibling = Path.Combine(Path.GetDirectoryName(root.FullName)!, root.Name + "-evil");
            if (Directory.Exists(sibling))
            {
                Directory.Delete(sibling, true);
            }
        }
    }

    [Fact]
    public void PermissionDeniedIsReportedWithoutThrowing()
    {
        var root = Directory.CreateTempSubdirectory("snap-deny-");
        var file = Path.Combine(root.FullName, "cam1", "frame.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, Jpeg);
        try
        {
            UnixModes.Set(file, UnixFileMode.None);
            var denied = SnapshotFiles.Open(root.FullName, "cam1/frame.jpg");
            Assert.Equal(SnapshotFiles.OpenStatus.Denied, denied.Status);
            Assert.Null(denied.Stream);

            UnixModes.Set(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            UnixModes.Set(Path.GetDirectoryName(file)!, UnixFileMode.None);
            var directory = SnapshotFiles.Open(root.FullName, "cam1/frame.jpg");
            Assert.Equal(SnapshotFiles.OpenStatus.Denied, directory.Status);
        }
        finally
        {
            UnixModes.Set(Path.GetDirectoryName(file)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            UnixModes.Set(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Directory.Delete(root.FullName, true);
        }
    }

    internal static class UnixModes
    {
        public static void Set(string path, UnixFileMode mode)
        {
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(path, mode);
            }
        }
    }

    private static byte[] ReadAll(SnapshotFiles.OpenResult result)
    {
        Assert.NotNull(result.Stream);
        using var stream = result.Stream;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
