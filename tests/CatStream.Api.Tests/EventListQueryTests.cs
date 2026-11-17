using System.Globalization;
using CatStream.Api;
using Microsoft.AspNetCore.Http;

namespace CatStream.Api.Tests;

public class EventListQueryTests
{
    [Fact]
    public void MissingLimitUsesTheDefault()
    {
        var request = new DefaultHttpContext().Request;
        Assert.True(EventListQuery.TryRead(request, out var limit, out var cameraId, out var beforeUtc, out var error));
        Assert.Equal(EventListQuery.DefaultLimit, limit);
        Assert.Null(cameraId);
        Assert.Null(beforeUtc);
        Assert.Equal("", error);
    }

    [Fact]
    public void RejectsALimitOutsideTheAllowedRange()
    {
        var request = new DefaultHttpContext().Request;
        request.QueryString = new QueryString("?limit=0");
        Assert.False(EventListQuery.TryRead(request, out _, out _, out _, out var error));
        Assert.Equal("limit must be between 1 and 200", error);

        request.QueryString = new QueryString("?limit=201");
        Assert.False(EventListQuery.TryRead(request, out _, out _, out _, out error));
        Assert.Equal("limit must be between 1 and 200", error);
    }

    [Fact]
    public void ReadsACameraAndABeforeTimestamp()
    {
        var request = new DefaultHttpContext().Request;
        request.QueryString = new QueryString("?cameraId=cam1&before=2026-11-04T12:00:00Z&limit=2");
        Assert.True(EventListQuery.TryRead(request, out var limit, out var cameraId, out var beforeUtc, out var error));
        Assert.Equal(2, limit);
        Assert.Equal("cam1", cameraId);
        Assert.Equal(new DateTime(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc), beforeUtc);
        Assert.Equal("", error);
    }

    [Fact]
    public void RejectsAnInvalidCameraAndAnInvalidTimestamp()
    {
        var request = new DefaultHttpContext().Request;
        request.QueryString = new QueryString("?cameraId=bad id");
        Assert.False(EventListQuery.TryRead(request, out _, out _, out _, out var error));
        Assert.Equal("cameraId is invalid", error);

        request.QueryString = new QueryString("?before=yesterday");
        Assert.False(EventListQuery.TryRead(request, out _, out _, out _, out error));
        Assert.Equal("before must be an ISO-8601 timestamp", error);
    }
}

public class LocalDayTests
{
    [Fact]
    public void ConvertsAUtcCalendarDay()
    {
        Assert.True(LocalDay.TryGetUtcRange(new DateOnly(2026, 11, 4), "UTC", out var start, out var end, out var error));
        Assert.Equal("", error);
        Assert.Equal(new DateTime(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc), start);
        Assert.Equal(new DateTime(2026, 11, 5, 0, 0, 0, DateTimeKind.Utc), end);
    }

    [Fact]
    public void RejectsAnUnknownZone()
    {
        Assert.False(LocalDay.TryGetUtcRange(new DateOnly(2026, 11, 4), "Not/AZone", out _, out _, out var error));
        Assert.Equal("tz must be an IANA timezone id", error);
        Assert.False(LocalDay.TryGetUtcRange(new DateOnly(2026, 11, 4), "bad zone", out _, out _, out error));
        Assert.Equal("tz must be an IANA timezone id", error);
    }
}
