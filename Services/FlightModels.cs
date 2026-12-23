using System.Text.Json;
using System.Text.Json.Serialization;

namespace CityFly.Services;

public readonly record struct Point(double Lat, double Lon);
public record TrackPoint(Point Position, DateTimeOffset Time, int? Altitude);
public record Aircraft(string Hex, string? Callsign, string? Registration, string? Type,
    string? Model, TrackPoint Track, double? Speed, double? Heading, bool IsHelicopter = false,
    string? Category = null, string Source = "ADS-B.lol")
{
    public string Name => Callsign ?? Registration ?? Hex.ToUpperInvariant();
    public bool IsRotorcraft => IsHelicopter || Category == "A7";
}

public record City(string Id, string Name, string Label, Point Center, string TimeZoneId, Point[][][] Borders)
{
    [JsonIgnore] public TimeZoneInfo TimeZone => TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);
    public bool Approximate => Borders.Length == 0;

    public bool Contains(Point point)
    {
        if (Approximate)
            return Geography.Distance(Center, point) <= 10;

        return Borders.Any(polygon => Geography.InRing(point, polygon[0])
            && !polygon.Skip(1).Any(hole => Geography.InRing(point, hole)));
    }

    public double Extent => Approximate ? 10 : Borders.SelectMany(p => p[0])
        .Max(point => Geography.Distance(Center, point));

    public static City Parse(JsonElement item)
    {
        var center = new Point(item.Number("lat")!.Value, item.Number("lon")!.Value);
        var shape = item.GetProperty("geojson");
        var coordinates = shape.GetProperty("coordinates");
        var borders = shape.String("type") switch
        {
            "Polygon" => [ParsePolygon(coordinates)],
            "MultiPolygon" => coordinates.EnumerateArray().Select(ParsePolygon).ToArray(),
            _ => Array.Empty<Point[][]>()
        };

        return new City(item.String("osm_type") + item.GetProperty("osm_id").GetInt64(),
            item.String("name") ?? item.String("display_name")!, item.String("display_name")!,
            center, GeoTimeZone.TimeZoneLookup.GetTimeZone(center.Lat, center.Lon).Result, borders);
    }

    private static Point[][] ParsePolygon(JsonElement polygon) => polygon.EnumerateArray()
        .Select(ring => ring.EnumerateArray().Select(p => new Point(p[1].GetDouble(), p[0].GetDouble())).ToArray())
        .Where(ring => ring.Length >= 4).ToArray();
}

public enum FlightStatus { Approaching, Overhead, Passed }

public record FlightRow(string Id, Aircraft Aircraft, FlightStatus Status, DateTimeOffset EventTime,
    IReadOnlyList<TrackPoint> Points, bool Interpolated = false);

public record CityView(DateTimeOffset Started, DateTimeOffset? Updated, bool FeedUnavailable,
    IReadOnlyList<FlightRow> Flights);

public record Airport(string Code, string? City, Point? Position = null)
{
    public override string ToString() => string.IsNullOrWhiteSpace(City) ? Code : $"{City} ({Code})";
}

public record FlightRoute(Airport? Origin, Airport Destination, IReadOnlyList<Airport>? Stops = null)
{
    public FlightRoute? MatchFor(Point position)
    {
        IReadOnlyList<Airport> airports = Stops is { Count: >= 2 } ? Stops
            : Origin is not null ? [Origin, Destination]
            : [Destination];
        if (airports.Count < 2 || airports.Any(airport => airport.Position is null))
            return this;

        (Airport From, Airport To, double Detour, double Direct)? best = null;
        for (var i = 0; i < airports.Count - 1; i++)
        {
            var from = airports[i];
            var to = airports[i + 1];
            var direct = Geography.Distance(from.Position!.Value, to.Position!.Value);
            var detour = Geography.Distance(from.Position.Value, position)
                + Geography.Distance(position, to.Position.Value) - direct;
            if (best is null || detour < best.Value.Detour)
                best = (from, to, detour, direct);
        }

        if (best is null)
            return this;

        var maxDetour = Math.Max(450, best.Value.Direct * 0.35);
        return best.Value.Detour <= maxDetour
            ? new FlightRoute(best.Value.From, best.Value.To, Stops)
            : null;
    }
}
public record GroundAddress(string? Neighborhood, string? Road, string? Locality);
public record AddressMatch(string Label, Point Position, string CityQuery, string CityName, string Country);
public record LastOverflight(FlightRow Flight, TrackPoint Point, double DistanceKm, bool Estimated);

internal static class Geography
{
    private const double EarthKm = 6371;
    private const double Radians = Math.PI / 180;

    public static double Distance(Point a, Point b)
    {
        var lat = Math.Sin((b.Lat - a.Lat) * Radians / 2);
        var lon = Math.Sin((b.Lon - a.Lon) * Radians / 2);
        var h = lat * lat + Math.Cos(a.Lat * Radians) * Math.Cos(b.Lat * Radians) * lon * lon;
        return 2 * EarthKm * Math.Asin(Math.Sqrt(Math.Clamp(h, 0, 1)));
    }

    public static Point Move(Point start, double heading, double km)
    {
        var lat = start.Lat * Radians;
        var bearing = heading * Radians;
        var arc = km / EarthKm;
        var nextLat = Math.Asin(Math.Sin(lat) * Math.Cos(arc) + Math.Cos(lat) * Math.Sin(arc) * Math.Cos(bearing));
        var offset = Math.Atan2(Math.Sin(bearing) * Math.Sin(arc) * Math.Cos(lat),
            Math.Cos(arc) - Math.Sin(lat) * Math.Sin(nextLat));
        return new(nextLat / Radians, (start.Lon + offset / Radians + 540) % 360 - 180);
    }

    public static bool InRing(Point point, Point[] ring)
    {
        bool inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            var a = ring[i];
            var b = ring[j];
            if ((a.Lat > point.Lat) != (b.Lat > point.Lat)
                && point.Lon < (b.Lon - a.Lon) * (point.Lat - a.Lat) / (b.Lat - a.Lat) + a.Lon)
                inside = !inside;
        }
        return inside;
    }

    public static TrackPoint? InterpolateCrossing(City city, TrackPoint a, TrackPoint b)
    {
        var elapsed = b.Time - a.Time;
        if (elapsed.TotalSeconds is <= 0 or > 45)
            return null;

        var distance = Distance(a.Position, b.Position);
        if (distance > elapsed.TotalSeconds * 0.4 + 0.3)
            return null;

        var steps = (int)Math.Ceiling(distance / 0.25);
        for (var i = 1; i < steps; i++)
        {
            var fraction = (double)i / steps;
            var point = new Point(a.Position.Lat + (b.Position.Lat - a.Position.Lat) * fraction,
                a.Position.Lon + (b.Position.Lon - a.Position.Lon) * fraction);
            if (city.Contains(point))
                return new(point, a.Time + elapsed * fraction, b.Altitude);
        }
        return null;
    }

    public static TrackPoint? Predict(City city, Aircraft aircraft, double extent)
    {
        var minimumSpeed = aircraft.IsRotorcraft ? 10 : 25;
        if (aircraft.Speed is not { } speed || speed < minimumSpeed || speed > 750
            || aircraft.Heading is not (>= 0 and <= 360))
            return null;

        var rate = aircraft.Speed.Value * 1.852 / 3600;
        if (Distance(city.Center, aircraft.Track.Position) > extent + rate * 1500)
            return null;

        for (var seconds = 10; seconds <= 1500; seconds += 10)
        {
            var point = Move(aircraft.Track.Position, aircraft.Heading.Value, rate * seconds);
            if (city.Contains(point))
                return new(point, aircraft.Track.Time.AddSeconds(seconds), null);
        }
        return null;
    }

    public static TrackPoint? NearestOnSegment(Point target, TrackPoint a, TrackPoint b)
    {
        var elapsed = b.Time - a.Time;
        if (elapsed.TotalSeconds is <= 0 or > 45
            || Distance(a.Position, b.Position) > elapsed.TotalSeconds * 0.4 + 0.3)
            return null;

        var scale = Math.Cos(target.Lat * Radians);
        var dx = (b.Position.Lon - a.Position.Lon) * scale;
        var dy = b.Position.Lat - a.Position.Lat;
        var length = dx * dx + dy * dy;
        if (length == 0)
            return null;
        var projection = ((target.Lon - a.Position.Lon) * scale * dx + (target.Lat - a.Position.Lat) * dy) / length;
        if (projection is <= 0 or >= 1)
            return null;
        var point = new Point(a.Position.Lat + dy * projection,
            a.Position.Lon + (b.Position.Lon - a.Position.Lon) * projection);
        return new(point, a.Time + elapsed * projection, null);
    }
}

internal static class JsonFields
{
    public static string? String(this JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;

    public static double? Number(this JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
            return null;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            return number;

        return value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(),
            System.Globalization.CultureInfo.InvariantCulture, out number) ? number : null;
    }
}
