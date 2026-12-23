using CityFly.Services;

namespace CityFly.Tests;

public sealed class GeographyTests
{
    private static readonly Point[] Square =
    [
        new(-23.60, -47.20),
        new(-23.60, -47.00),
        new(-23.40, -47.00),
        new(-23.40, -47.20),
        new(-23.60, -47.20)
    ];

    private static readonly Point[] Hole =
    [
        new(-23.52, -47.12),
        new(-23.52, -47.08),
        new(-23.48, -47.08),
        new(-23.48, -47.12),
        new(-23.52, -47.12)
    ];

    [Fact]
    public void Distance_ZeroForSamePoint_AndAccurateForOneDegreeLatitude()
    {
        var a = new Point(-23.5, -47.1);
        Assert.Equal(0, Geography.Distance(a, a), precision: 6);

        var b = new Point(-22.5, -47.1);
        var km = Geography.Distance(a, b);
        Assert.InRange(km, 110.5, 112.0);
    }

    [Fact]
    public void Move_TravelsExpectedDistanceNorth()
    {
        var start = new Point(-23.5, -47.1);
        var moved = Geography.Move(start, heading: 0, km: 10);
        Assert.True(moved.Lat > start.Lat);
        Assert.InRange(Geography.Distance(start, moved), 9.95, 10.05);
    }

    [Fact]
    public void CityContains_RespectsPolygonAndHole()
    {
        var city = new City("test-poly", "Test", "Test, SP", new Point(-23.50, -47.10), "America/Sao_Paulo", [[Square, Hole]]);

        Assert.True(city.Contains(new Point(-23.55, -47.15)));
        Assert.False(city.Contains(new Point(-23.50, -47.10))); // inside hole
        Assert.False(city.Contains(new Point(-23.70, -47.10))); // outside outer ring
    }

    [Fact]
    public void CityContains_ApproximateUsesTenKilometerRadius()
    {
        var center = new Point(-23.50, -47.10);
        var city = new City("test-approx", "Approx", "Approx", center, "America/Sao_Paulo", []);

        Assert.True(city.Approximate);
        Assert.True(city.Contains(Geography.Move(center, 90, 9.5)));
        Assert.False(city.Contains(Geography.Move(center, 90, 10.5)));
    }

    [Fact]
    public void InterpolateCrossing_FindsEntryInsideCityWithin45Seconds()
    {
        var city = new City("test-cross", "Test", "Test", new Point(-23.50, -47.10), "America/Sao_Paulo", [[Square]]);
        var t0 = DateTimeOffset.UtcNow;
        var a = new TrackPoint(new Point(-23.62, -47.10), t0, 10000);
        var b = new TrackPoint(new Point(-23.58, -47.10), t0.AddSeconds(20), 10000);

        var crossing = Geography.InterpolateCrossing(city, a, b);
        Assert.NotNull(crossing);
        Assert.True(city.Contains(crossing.Position));
    }

    [Fact]
    public void Predict_FindsApproachingAircraftHeadingTowardCity()
    {
        var city = new City("test-pred", "Test", "Test", new Point(-23.50, -47.10), "America/Sao_Paulo", [[Square]]);
        var now = DateTimeOffset.UtcNow;
        var start = Geography.Move(city.Center, 180, 30); // 30 km south, heading north (0 deg)
        var aircraft = new Aircraft("e48001", "GLO2033", "PR-GUC", "B738", "Boeing 737-800",
            new TrackPoint(start, now, 25000), Speed: 400, Heading: 0);

        var predicted = Geography.Predict(city, aircraft, city.Extent);
        Assert.NotNull(predicted);
        Assert.True(city.Contains(predicted.Position));
        Assert.True(predicted.Time > now);
    }

    [Fact]
    public void NearestOnSegment_ProjectsPointInsideSegment()
    {
        var t0 = DateTimeOffset.UtcNow;
        var a = new TrackPoint(new Point(-23.50, -47.12), t0, 5000);
        var b = new TrackPoint(new Point(-23.50, -47.08), t0.AddSeconds(20), 5000);

        var nearest = Geography.NearestOnSegment(new Point(-23.502, -47.10), a, b);
        Assert.NotNull(nearest);
        Assert.InRange(nearest.Position.Lon, -47.105, -47.095);
    }
}
