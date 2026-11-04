using CatStream.Api;

namespace CatStream.Api.Tests;

public class WorkerMappingTests
{
    [Theory]
    [InlineData("food bowl", "food")]
    [InlineData("Food Bowl", "food")]
    [InlineData("water bowl", "water")]
    [InlineData("hallway", null)]
    [InlineData("food and water", "food")]
    [InlineData("water then food", "water")]
    public void KindComesFromLocation(string location, string? kind)
    {
        Assert.Equal(kind, WorkerMapping.MapKind(location));
    }

    [Fact]
    public void StaleHeartbeatIsOfflineAndAMissingRowIsUnknown()
    {
        var now = DateTimeOffset.Parse("2026-11-04T12:00:30Z");
        var fresh = DateTimeOffset.Parse("2026-11-04T12:00:10Z");
        var stale = DateTimeOffset.Parse("2026-11-04T12:00:00Z");
        var maxAge = TimeSpan.FromSeconds(20);

        Assert.Equal("online", WorkerMapping.MapStatus(true, fresh, now, maxAge));
        Assert.Equal("offline", WorkerMapping.MapStatus(false, fresh, now, maxAge));
        Assert.Equal("offline", WorkerMapping.MapStatus(true, stale, now, maxAge));
        Assert.Equal("unknown", WorkerMapping.MapStatus(null, null, now, maxAge));
        Assert.Equal("online", WorkerMapping.MapStatus(true, stale, now, null));
    }

    [Fact]
    public void LabelIsLowercaseCatAndActivity()
    {
        Assert.Equal("cata_eating", WorkerMapping.ToLabel("CatA", "eating"));
        Assert.Equal("catb_drinking", WorkerMapping.ToLabel("CatB", "drinking"));
    }
}
