using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace CityFly.Services;

public sealed class HistoricalFlights(IHttpClientFactory clients, PublicData publicData, IConfiguration config) : IDisposable
{
    public const int ResultLimit = 120;
    private readonly SemaphoreSlim requests = new(2);
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 256 });

    public async Task<IReadOnlyList<LastOverflight>> FindNearAsync(Point address, DateTimeOffset start,
        DateTimeOffset end, CancellationToken token)
    {
        if (start >= end || end - start > TimeSpan.FromDays(32)
            || !(address.Lat is >= -90 and <= 90 && address.Lon is >= -180 and <= 180))
            throw new ArgumentOutOfRangeException(nameof(start));

        var key = ("address", address, start, end);
        if (cache.TryGetValue<IReadOnlyList<LastOverflight>>(key, out var cached))
            return cached!;
        if (!await requests.WaitAsync(0, token))
            throw new HttpRequestException("A fonte de histórico já está atendendo outras consultas.");

        try
        {
            var bounds = SpatialFilter(address, 0.005);
            var sql = $$"""
                WITH samples AS (
                    SELECT time, icao, r, t, "desc", aircraft_flight, aircraft_category, lat, lon, altitude,
                        lagInFrame(time, 1, time) OVER (PARTITION BY icao ORDER BY time) AS previous
                    FROM planes_mercator
                    WHERE data_source = 'adsb.lol'
                        AND time >= fromUnixTimestamp64Milli({start:Int64})
                        AND time < fromUnixTimestamp64Milli({end:Int64})
                        AND ({{bounds}})
                        AND greatCircleDistance({lon:Float64}, {lat:Float64}, lon, lat) <= 500
                        AND altitude > -1000 AND altitude != 0
                        AND aircraft_category NOT IN ('C1', 'C2', 'C3')
                        AND bitAnd(flags, 1) = 0
                ), passages AS (
                    SELECT *, sum(time > previous + INTERVAL 5 MINUTE) OVER (PARTITION BY icao ORDER BY time) AS passage
                    FROM samples
                )
                SELECT toUnixTimestamp64Milli(max(time)) AS stamp, icao,
                    argMaxIf(trimBoth(r), time, trimBoth(r) != '') AS registration,
                    argMaxIf(trimBoth(t), time, trimBoth(t) != '') AS type,
                    argMaxIf(trimBoth("desc"), time, trimBoth("desc") != '') AS model,
                    argMaxIf(trimBoth(aircraft_flight), time, trimBoth(aircraft_flight) != '') AS callsign,
                    argMaxIf(toString(aircraft_category), time, toString(aircraft_category) != '') AS category,
                    argMax(tuple(lat, lon, altitude), time) AS hit
                FROM passages
                GROUP BY icao, passage
                ORDER BY stamp DESC, icao
                LIMIT {{ResultLimit + 1}}
                FORMAT JSON
                """;

            using var json = await QueryAsync(sql, address, start, end, null, token);
            var results = json.RootElement.GetProperty("data").EnumerateArray()
                .Select(row => ParsePassage(row, address)).ToList();
            await EnrichMissingMetadataAsync(results, address, token);
            var array = results.ToArray();
            var expiry = end >= DateTimeOffset.UtcNow.AddDays(-3) ? TimeSpan.FromMinutes(20) : TimeSpan.FromHours(12);
            cache.Set(key, array, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = expiry, Size = 1 });
            return array;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw new IOException("A fonte histórica retornou uma resposta inválida.", ex);
        }
        finally
        {
            requests.Release();
        }
    }

    public async Task<IReadOnlyList<LastOverflight>> FindInCityAsync(City city, DateTimeOffset start,
        DateTimeOffset end, CancellationToken token)
    {
        if (start >= end || end - start > TimeSpan.FromDays(32))
            throw new ArgumentOutOfRangeException(nameof(start));

        var key = ("city", city.Id, start, end);
        if (cache.TryGetValue<IReadOnlyList<LastOverflight>>(key, out var cached))
            return cached!;
        if (!await requests.WaitAsync(0, token))
            throw new HttpRequestException("A fonte de histórico já está atendendo outras consultas.");

        try
        {
            var bounds = SpatialFilter(city);
            var radiusMeters = Math.Ceiling(city.Extent * 1000) + 200;
            var fetchLimit = city.Approximate ? ResultLimit + 1 : ResultLimit * 3 + 1;
            var sql = $$"""
                WITH samples AS (
                    SELECT time, icao, r, t, "desc", aircraft_flight, aircraft_category, lat, lon, altitude,
                        lagInFrame(time, 1, time) OVER (PARTITION BY icao ORDER BY time) AS previous
                    FROM planes_mercator
                    WHERE data_source = 'adsb.lol'
                        AND time >= fromUnixTimestamp64Milli({start:Int64})
                        AND time < fromUnixTimestamp64Milli({end:Int64})
                        AND ({{bounds}})
                        AND greatCircleDistance({lon:Float64}, {lat:Float64}, lon, lat) <= {radius:Float64}
                        AND altitude > -1000 AND altitude != 0
                        AND aircraft_category NOT IN ('C1', 'C2', 'C3')
                        AND bitAnd(flags, 1) = 0
                ), passages AS (
                    SELECT *, sum(time > previous + INTERVAL 5 MINUTE) OVER (PARTITION BY icao ORDER BY time) AS passage
                    FROM samples
                )
                SELECT toUnixTimestamp64Milli(max(time)) AS stamp, icao,
                    argMaxIf(trimBoth(r), time, trimBoth(r) != '') AS registration,
                    argMaxIf(trimBoth(t), time, trimBoth(t) != '') AS type,
                    argMaxIf(trimBoth("desc"), time, trimBoth("desc") != '') AS model,
                    argMaxIf(trimBoth(aircraft_flight), time, trimBoth(aircraft_flight) != '') AS callsign,
                    argMaxIf(toString(aircraft_category), time, toString(aircraft_category) != '') AS category,
                    argMin(tuple(lat, lon, altitude, toUnixTimestamp64Milli(time)), time) AS first_hit,
                    argMin(tuple(lat, lon, altitude, toUnixTimestamp64Milli(time)), greatCircleDistance({lon:Float64}, {lat:Float64}, lon, lat)) AS closest_hit,
                    argMax(tuple(lat, lon, altitude, toUnixTimestamp64Milli(time)), time) AS last_hit
                FROM passages
                GROUP BY icao, passage
                ORDER BY stamp DESC, icao
                LIMIT {{fetchLimit}}
                FORMAT JSON
                """;

            using var json = await QueryAsync(sql, city.Center, start, end, radiusMeters, token);
            var results = new List<LastOverflight>();
            foreach (var row in json.RootElement.GetProperty("data").EnumerateArray())
            {
                if (ParseCityPassage(row, city) is { } hit)
                {
                    results.Add(hit);
                    if (results.Count > ResultLimit)
                        break;
                }
            }
            await EnrichMissingMetadataAsync(results, city.Center, token);
            var array = results.ToArray();
            var expiry = end >= DateTimeOffset.UtcNow.AddDays(-3) ? TimeSpan.FromMinutes(20) : TimeSpan.FromHours(12);
            cache.Set(key, array, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = expiry, Size = 1 });
            return array;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw new IOException("A fonte histórica retornou uma resposta inválida.", ex);
        }
        finally
        {
            requests.Release();
        }
    }

    private async Task EnrichMissingMetadataAsync(List<LastOverflight> results, Point center, CancellationToken token)
    {
        var targets = new List<(int Index, string Hex, DateTimeOffset Time)>();
        for (var i = 0; i < Math.Min(results.Count, ResultLimit) && targets.Count < 24; i++)
        {
            var aircraft = results[i].Flight.Aircraft;
            if ((aircraft.Callsign is null || aircraft.Type is null || aircraft.Registration is null)
                && Regex.IsMatch(aircraft.Hex, "^[0-9a-fA-F]{4,8}$"))
            {
                targets.Add((i, aircraft.Hex.ToLowerInvariant(), results[i].Point.Time));
            }
        }
        if (targets.Count == 0)
            return;

        try
        {
            var bounds = SpatialFilter(center, 0.5);
            var windows = string.Join(" OR ", targets.Select(t =>
            {
                var from = t.Time.AddMinutes(-15).ToUnixTimeMilliseconds();
                var to = t.Time.AddMinutes(15).ToUnixTimeMilliseconds();
                return FormattableString.Invariant(
                    $"(icao = '{t.Hex}' AND time >= fromUnixTimestamp64Milli({from}) AND time <= fromUnixTimestamp64Milli({to}))");
            }));

            var sql = $$"""
                SELECT icao,
                    toUnixTimestamp64Milli(max(time)) AS stamp,
                    argMaxIf(trimBoth(aircraft_flight), time, trimBoth(aircraft_flight) != '') AS callsign,
                    argMaxIf(trimBoth(r), time, trimBoth(r) != '') AS registration,
                    argMaxIf(trimBoth(t), time, trimBoth(t) != '') AS type,
                    argMaxIf(trimBoth("desc"), time, trimBoth("desc") != '') AS model
                FROM planes_mercator
                WHERE data_source = 'adsb.lol'
                    AND ({{bounds}})
                    AND ({{windows}})
                    AND (trimBoth(aircraft_flight) != '' OR trimBoth(r) != '' OR trimBoth(t) != '' OR trimBoth("desc") != '')
                GROUP BY icao, intDiv(toUnixTimestamp(time), 1800)
                LIMIT 100
                FORMAT JSON
                """;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var endpoint = config["Sources:HistoricalAdsb"] ?? "https://kvzqttvc2n.eu-west-1.aws.clickhouse-staging.com/";
            var url = QueryHelpers.AddQueryString(endpoint, new Dictionary<string, string?> { ["user"] = "website" });
            using var client = clients.CreateClient("public");
            using var response = await client.PostAsync(url, new StringContent(sql), timeout.Token);
            if (!response.IsSuccessStatusCode)
                return;

            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
            var buckets = json.RootElement.GetProperty("data").EnumerateArray()
                .Select(item => (
                    Hex: item.GetProperty("icao").GetString()!.ToLowerInvariant(),
                    Time: DateTimeOffset.FromUnixTimeMilliseconds(item.GetProperty("stamp").GetInt64()),
                    Callsign: item.String("callsign"),
                    Registration: item.String("registration"),
                    Type: item.String("type"),
                    Model: item.String("model")
                )).ToArray();

            foreach (var target in targets)
            {
                var nearby = buckets
                    .Where(b => b.Hex == target.Hex && Math.Abs((b.Time - target.Time).TotalMinutes) <= 25)
                    .OrderBy(b => Math.Abs((b.Time - target.Time).TotalSeconds))
                    .ToArray();
                if (nearby.Length == 0)
                    continue;

                var existing = results[target.Index];
                var old = existing.Flight.Aircraft;
                var updated = publicData.DescribeAircraft(
                    old.Hex,
                    old.Callsign ?? nearby.Select(b => b.Callsign).FirstOrDefault(v => v is not null),
                    old.Registration ?? nearby.Select(b => b.Registration).FirstOrDefault(v => v is not null),
                    old.Type ?? nearby.Select(b => b.Type).FirstOrDefault(v => v is not null),
                    old.Model ?? nearby.Select(b => b.Model).FirstOrDefault(v => v is not null),
                    old.Track,
                    old.Speed,
                    old.Heading,
                    old.Category,
                    old.Source);
                results[target.Index] = existing with { Flight = existing.Flight with { Aircraft = updated } };
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            // Enrichment is best-effort and must never fail the primary historical search.
        }
    }

    private async Task<JsonDocument> QueryAsync(string sql, Point center, DateTimeOffset start, DateTimeOffset end,
        double? radiusMeters, CancellationToken token)
    {
        var endpoint = config["Sources:HistoricalAdsb"] ?? "https://kvzqttvc2n.eu-west-1.aws.clickhouse-staging.com/";
        var parameters = new Dictionary<string, string?>
        {
            ["user"] = "website",
            ["param_lat"] = center.Lat.ToString("R", CultureInfo.InvariantCulture),
            ["param_lon"] = center.Lon.ToString("R", CultureInfo.InvariantCulture),
            ["param_start"] = start.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["param_end"] = end.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
        };
        if (radiusMeters is { } radius)
            parameters["param_radius"] = radius.ToString("R", CultureInfo.InvariantCulture);

        var url = QueryHelpers.AddQueryString(endpoint, parameters);
        using var client = clients.CreateClient("public");
        using var response = await client.PostAsync(url, new StringContent(sql), token);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
    }

    private LastOverflight ParsePassage(JsonElement item, Point address)
    {
        var time = DateTimeOffset.FromUnixTimeMilliseconds(item.GetProperty("stamp").GetInt64());
        var hit = item.GetProperty("hit");
        var point = new Point(hit[0].GetDouble(), hit[1].GetDouble());
        var track = new TrackPoint(point, time, hit[2].GetInt32());
        var aircraft = publicData.DescribeAircraft(item.GetProperty("icao").GetString()!, item.String("callsign"),
            item.String("registration"), item.String("type"), item.String("model"), track, null, null,
            item.String("category"), "ADS-B.lol");
        var flight = new FlightRow($"archive-{aircraft.Hex}-{time.ToUnixTimeMilliseconds()}",
            aircraft, FlightStatus.Passed, time, [track]);
        return new(flight, track, Geography.Distance(point, address), false);
    }

    private LastOverflight? ParseCityPassage(JsonElement item, City city)
    {
        var points = new[] { "first_hit", "closest_hit", "last_hit" }
            .Select(name => ParseTimedHit(item.GetProperty(name)))
            .Where(tp => city.Contains(tp.Position))
            .DistinctBy(tp => tp.Time)
            .OrderBy(tp => tp.Time)
            .ToArray();
        if (points.Length == 0)
            return null;

        var latest = points[^1];
        var aircraft = publicData.DescribeAircraft(item.GetProperty("icao").GetString()!, item.String("callsign"),
            item.String("registration"), item.String("type"), item.String("model"), latest, null, null,
            item.String("category"), "ADS-B.lol");
        var flight = new FlightRow($"archive-{aircraft.Hex}-{latest.Time.ToUnixTimeMilliseconds()}",
            aircraft, FlightStatus.Passed, latest.Time, points);
        return new(flight, latest, Geography.Distance(latest.Position, city.Center), false);
    }

    private static TrackPoint ParseTimedHit(JsonElement hit) =>
        new(new Point(hit[0].GetDouble(), hit[1].GetDouble()),
            DateTimeOffset.FromUnixTimeMilliseconds(hit[3].GetInt64()),
            hit[2].GetInt32());

    internal static string SpatialFilter(City city)
    {
        if (city.Approximate)
            return SpatialFilter(city.Center, 10.0 / 111.32 + 0.005);

        var outerPoints = city.Borders.SelectMany(polygon => polygon[0]).ToArray();
        if (outerPoints.Length == 0)
            return SpatialFilter(city.Center, 10.0 / 111.32 + 0.005);

        const double padding = 0.002;
        var south = Math.Max(-90, outerPoints.Min(p => p.Lat) - padding);
        var north = Math.Min(90, outerPoints.Max(p => p.Lat) + padding);
        var minLon = outerPoints.Min(p => p.Lon);
        var maxLon = outerPoints.Max(p => p.Lon);
        if (maxLon - minLon > 180)
            return SpatialFilter(city.Center, city.Extent / 111.32 + 0.005);

        var west = Math.Max(-180, minLon - padding);
        var east = Math.Min(180, maxLon + padding);
        return SpatialFilter(south, north, [(west, east)]);
    }

    internal static string SpatialFilter(Point center, double latitudePadding)
    {
        var south = Math.Max(-90, center.Lat - latitudePadding);
        var north = Math.Min(90, center.Lat + latitudePadding);
        var cosLat = Math.Cos(Math.Max(Math.Abs(south), Math.Abs(north)) * Math.PI / 180);
        var longitudePadding = cosLat <= 1e-6 ? 180 : Math.Min(180, latitudePadding / cosLat);
        var west = center.Lon - longitudePadding;
        var east = center.Lon + longitudePadding;
        (double West, double East)[] longitudeRanges = longitudePadding >= 180 ? [(-180, 180)]
            : west < -180 ? [(-180, east), (west + 360, 180)]
            : east > 180 ? [(west, 180), (-180, east - 360)]
            : [(west, east)];
        return SpatialFilter(south, north, longitudeRanges);
    }

    private static string SpatialFilter(double south, double north, (double West, double East)[] longitudeRanges)
    {
        var top = MercatorY(north);
        var bottom = MercatorY(south);
        var conditions = new List<string>();

        foreach (var (left, right) in longitudeRanges)
        {
            foreach (var (minX, maxX) in SplitAxis(MercatorX(left), MercatorX(right)))
            {
                foreach (var (minY, maxY) in SplitAxis(top, bottom))
                {
                    conditions.Add(FormattableString.Invariant(
                        $"(mercator_x BETWEEN {minX} AND {maxX} AND mercator_y BETWEEN {minY} AND {maxY} AND mortonEncode(mercator_x, mercator_y) BETWEEN mortonEncode(toUInt32({minX}), toUInt32({minY})) AND mortonEncode(toUInt32({maxX}), toUInt32({maxY})))"));
                }
            }
        }

        return string.Join(" OR ", conditions);
    }

    private static UInt32 MercatorX(double longitude) => (uint)(uint.MaxValue * ((longitude + 180) / 360));

    private static UInt32 MercatorY(double latitude)
    {
        // Outside standard Web Mercator, use the full corresponding edge when the radius crosses it.
        var fraction = 0.5 - Math.Log(Math.Tan((latitude + 90) / 360 * Math.PI)) / (2 * Math.PI);
        return (uint)(uint.MaxValue * Math.Clamp(fraction, 0, 1));
    }

    private static IEnumerable<(uint Min, uint Max)> SplitAxis(uint start, uint end)
    {
        const ulong tile = 1UL << 21;
        if ((ulong)end - start > 8 * tile)
        {
            yield return (start, end);
            yield break;
        }
        for (ulong first = start; first <= end;)
        {
            var last = Math.Min(end, (first / tile + 1) * tile - 1);
            yield return ((uint)first, (uint)last);
            first = last + 1;
        }
    }

    public void Dispose()
    {
        cache.Dispose();
        requests.Dispose();
    }
}
