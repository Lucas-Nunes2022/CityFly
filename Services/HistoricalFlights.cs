using System.Globalization;
using System.Text.Json;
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

        var key = (address, start, end);
        if (cache.TryGetValue<IReadOnlyList<LastOverflight>>(key, out var cached))
            return cached!;
        if (!await requests.WaitAsync(0, token))
            throw new HttpRequestException("A fonte de histórico já está atendendo outras consultas.");

        try
        {
            var endpoint = config["Sources:HistoricalAdsb"] ?? "https://kvzqttvc2n.eu-west-1.aws.clickhouse-staging.com/";
            var bounds = SpatialFilter(address);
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
                    argMaxIf(r, time, r != '') AS registration,
                    argMaxIf(t, time, t != '') AS type,
                    argMaxIf("desc", time, "desc" != '') AS model,
                    argMaxIf(aircraft_flight, time, aircraft_flight != '') AS callsign,
                    argMaxIf(toString(aircraft_category), time, toString(aircraft_category) != '') AS category,
                    argMax(tuple(lat, lon, altitude), time) AS hit
                FROM passages
                GROUP BY icao, passage
                ORDER BY stamp DESC, icao
                LIMIT {{ResultLimit + 1}}
                FORMAT JSON
                """;

            var url = QueryHelpers.AddQueryString(endpoint, new Dictionary<string, string?>
            {
                ["user"] = "website",
                ["param_lat"] = address.Lat.ToString("R", CultureInfo.InvariantCulture),
                ["param_lon"] = address.Lon.ToString("R", CultureInfo.InvariantCulture),
                ["param_start"] = start.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                ["param_end"] = end.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
            });
            using var client = clients.CreateClient("public");
            using var response = await client.PostAsync(url, new StringContent(sql), token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
            var results = json.RootElement.GetProperty("data").EnumerateArray()
                .Select(row => ParsePassage(row, address)).ToArray();
            var expiry = end >= DateTimeOffset.UtcNow.AddDays(-3) ? TimeSpan.FromMinutes(20) : TimeSpan.FromHours(12);
            cache.Set(key, results, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = expiry, Size = 1 });
            return results;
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

    private static string SpatialFilter(Point address)
    {
        // Use a slightly wider rectangle for the index; the exact radius is applied to positions in SQL.
        const double latitudePadding = 0.005;
        var south = Math.Max(-90, address.Lat - latitudePadding);
        var north = Math.Min(90, address.Lat + latitudePadding);
        var longitudePadding = Math.Min(180, latitudePadding / Math.Cos(Math.Max(Math.Abs(south), Math.Abs(north)) * Math.PI / 180));
        var west = address.Lon - longitudePadding;
        var east = address.Lon + longitudePadding;
        (double West, double East)[] longitudeRanges = longitudePadding >= 180 ? [(-180, 180)]
            : west < -180 ? [(-180, east), (west + 360, 180)]
            : east > 180 ? [(west, 180), (-180, east - 360)]
            : [(west, east)];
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
