using System.Net;
using System.Text.Json;
using CatStream.Api;

namespace CatStream.Api.Tests;

public class LabelsTests
{
    [Fact]
    public void WorkerClassesFileKeepsOrderAndIgnoresOtherFields()
    {
        var root = Directory.CreateTempSubdirectory("labels-");
        try
        {
            var path = Path.Combine(root.FullName, "labels.json");
            File.WriteAllText(path, """
                {
                  "classes": ["label-0", "label-1", "label-2", "label-3", "label-4", "label-5", "label-6"],
                  "input_size": 224,
                  "mean": [0.485, 0.456, 0.406],
                  "std": [0.229, 0.224, 0.225]
                }
                """);
            var loaded = LabelCatalog.Load(path);
            Assert.True(loaded.Succeeded);
            Assert.Equal(path, loaded.Path);
            Assert.Equal(
                ["label-0", "label-1", "label-2", "label-3", "label-4", "label-5", "label-6"],
                loaded.Labels);
        }
        finally
        {
            Directory.Delete(root.FullName, true);
        }
    }

    [Fact]
    public void EachLabelsFailureHasItsOwnReason()
    {
        Assert.Equal(LabelCatalog.NotConfigured, LabelCatalog.Load(null).Reason);
        Assert.Equal(LabelCatalog.NotConfigured, LabelCatalog.Load("   ").Reason);
        Assert.Null(LabelCatalog.Load(null).Path);

        var missing = LabelCatalog.Load("missing-labels.json");
        Assert.Equal(LabelCatalog.NotFound, missing.Reason);
        Assert.Equal(Path.GetFullPath("missing-labels.json"), missing.Path);

        var root = Directory.CreateTempSubdirectory("labels-fail-");
        var path = Path.Combine(root.FullName, "labels.json");
        try
        {
            File.WriteAllText(path, "PAYLOAD_MARKER_NOT_A_LABEL");
            var invalid = LabelCatalog.Load(path);
            Assert.Equal(LabelCatalog.InvalidJson, invalid.Reason);
            Assert.Equal(path, invalid.Path);
            Assert.DoesNotContain("PAYLOAD_MARKER_NOT_A_LABEL", invalid.Reason, StringComparison.Ordinal);

            File.WriteAllText(path, "");
            Assert.Equal(LabelCatalog.InvalidJson, LabelCatalog.Load(path).Reason);

            File.WriteAllText(path, """{"input_size":224,"mean":[0.1],"std":[0.2]}""");
            Assert.Equal(LabelCatalog.WrongShape, LabelCatalog.Load(path).Reason);

            File.WriteAllText(path, """{"classes":[]}""");
            Assert.Equal(LabelCatalog.WrongShape, LabelCatalog.Load(path).Reason);

            File.WriteAllText(path, """{"classes":[1,2]}""");
            Assert.Equal(LabelCatalog.WrongShape, LabelCatalog.Load(path).Reason);

            File.WriteAllText(path, "[]");
            Assert.Equal(LabelCatalog.WrongShape, LabelCatalog.Load(path).Reason);

            File.WriteAllText(path, new string(' ', LabelCatalog.MaxBytes + 1));
            Assert.Equal(LabelCatalog.TooLarge, LabelCatalog.Load(path).Reason);

            File.WriteAllText(path, """{"classes":["label-0"]}""");
            SnapshotPathTests.UnixModes.Set(path, UnixFileMode.None);
            var denied = LabelCatalog.Load(path);
            Assert.Equal(LabelCatalog.PermissionDenied, denied.Reason);
            Assert.Equal(path, denied.Path);
        }
        finally
        {
            SnapshotPathTests.UnixModes.Set(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Directory.Delete(root.FullName, true);
        }
    }

    [Fact]
    public async Task LabelsEndpointReturnsWorkerClassesAndLogsTheFailureReason()
    {
        var root = Directory.CreateTempSubdirectory("labels-api-");
        var path = Path.Combine(root.FullName, "labels.json");
        var warnings = new List<string>();
        try
        {
            await File.WriteAllTextAsync(path, """
                {"classes":["label-b","label-a"],"input_size":224,"mean":[0.1],"std":[0.2]}
                """);
            await using (var factory = Factory(path, warnings))
            {
                using var client = factory.CreateClient();
                var response = await client.GetAsync("/api/labels");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = await response.Content.ReadAsStringAsync();
                using var document = JsonDocument.Parse(body);
                var names = document.RootElement.GetProperty("labels").EnumerateArray().Select(item => item.GetString()).ToArray();
                Assert.Equal("label-b", names[0]);
                Assert.Equal("label-a", names[1]);
                Assert.Empty(warnings);
            }

            warnings.Clear();
            await File.WriteAllTextAsync(path, "{\"classes\":[],\"note\":\"PAYLOAD_MARKER_NOT_A_LABEL\"}");
            await using (var factory = Factory(path, warnings))
            {
                using var client = factory.CreateClient();
                var response = await client.GetAsync("/api/labels");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                var body = await response.Content.ReadAsStringAsync();
                Assert.Equal("labels are unavailable", JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
                Assert.DoesNotContain(path, body, StringComparison.Ordinal);
                Assert.DoesNotContain("PAYLOAD_MARKER_NOT_A_LABEL", body, StringComparison.Ordinal);
                var warning = Assert.Single(warnings);
                Assert.Contains(LabelCatalog.WrongShape, warning, StringComparison.Ordinal);
                Assert.Contains(path, warning, StringComparison.Ordinal);
                Assert.DoesNotContain("PAYLOAD_MARKER_NOT_A_LABEL", warning, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(root.FullName, true);
        }
    }

    private static ApiFactory Factory(string labelsPath, List<string> warnings)
    {
        return new ApiFactory(new Dictionary<string, string?>
        {
            ["CATSTREAM_LABELS_PATH"] = labelsPath,
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
        }, warnings: warnings);
    }
}
