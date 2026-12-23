using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace CityFly.Services;

public sealed class PublicData(IHttpClientFactory clients, IConfiguration config, IWebHostEnvironment environment) : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private readonly RequestSpacing geocoding = new(TimeSpan.FromSeconds(1.1));
    private readonly RequestSpacing live = new(TimeSpan.FromSeconds(1.1));
    private readonly RequestSpacing metadata = new(TimeSpan.FromMilliseconds(500));
    private readonly Dictionary<string, ModelInfo> models = JsonSerializer.Deserialize<Dictionary<string, ModelInfo>>(
        File.ReadAllText(Path.Combine(environment.ContentRootPath, "Data", "aircraft-models.json")),
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private string Geocoder => (config["Sources:Nominatim"] ?? "https://nominatim.openstreetmap.org").TrimEnd('/');
    private string AdsbLol => (config["Sources:AdsbLol"] ?? "https://api.adsb.lol").TrimEnd('/');
    private string FlyItaly => (config["Sources:FlyItaly"] ?? "https://api.flyitalyadsb.com/v2").TrimEnd('/');
    private string RoutesUrl => (config["Sources:Routes"] ?? "https://vrs-standing-data.adsb.lol").TrimEnd('/');
    public bool UsesFlyItaly => !string.IsNullOrWhiteSpace(config["Sources:FlyItalyKey"]);

    public async Task<City[]> SearchAsync(string query, string country, CancellationToken token)
    {
        var key = "search:" + country + ":" + query.ToUpperInvariant();
        if (cache.TryGetValue<City[]>(key, out var cached))
            return cached!;

        var url = $"{Geocoder}/search?q={Uri.EscapeDataString(query)}&countrycodes={Uri.EscapeDataString(country)}&format=jsonv2"
            + "&featureType=settlement&polygon_geojson=1&polygon_threshold=0.0002&accept-language=local&limit=8";
        using var data = await GetAsync(url, geocoding, token);
        var found = data!.RootElement.EnumerateArray()
            .Where(item => item.String("addresstype") is "city" or "town" or "village" or "municipality")
            .OrderByDescending(item => item.GetProperty("geojson").String("type") is "Polygon" or "MultiPolygon")
            .Select(City.Parse).DistinctBy(city => city.Label).ToArray();
        cache.Set(key, found, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1), Size = 1 });
        return found;
    }

    public async Task<GroundAddress?> AddressAsync(Point point, bool english, CancellationToken token)
    {
        var lat = point.Lat.ToString("F4", CultureInfo.InvariantCulture);
        var lon = point.Lon.ToString("F4", CultureInfo.InvariantCulture);
        var language = english ? "en" : "pt-BR";
        var key = $"address:{language}:{lat},{lon}";
        if (cache.TryGetValue<GroundAddress>(key, out var cached))
            return cached;

        using var data = await GetAsync($"{Geocoder}/reverse?lat={lat}&lon={lon}&format=jsonv2&zoom=17&accept-language={language}",
            geocoding, token, missingAllowed: true);
        GroundAddress? result = null;
        if (data is not null && data.RootElement.TryGetProperty("address", out var address))
        {
            result = new GroundAddress(
                address.String("neighbourhood") ?? address.String("suburb") ?? address.String("quarter") ?? address.String("city_district"),
                address.String("road") ?? address.String("pedestrian") ?? address.String("residential"),
                address.String("town") ?? address.String("city") ?? address.String("municipality") ?? address.String("village"));
        }
        cache.Set(key, result, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1), Size = 1 });
        return result;
    }

    public async Task<AddressMatch[]> FindAddressAsync(string query, string country, CancellationToken token)
    {
        var key = "find-address:" + country + ":" + query.ToUpperInvariant();
        if (cache.TryGetValue<AddressMatch[]>(key, out var cached))
            return cached!;
        using var data = await GetAsync($"{Geocoder}/search?q={Uri.EscapeDataString(query)}&countrycodes={Uri.EscapeDataString(country)}"
            + "&format=jsonv2&addressdetails=1&limit=5", geocoding, token);
        var matches = new List<AddressMatch>();
        foreach (var item in data!.RootElement.EnumerateArray())
        {
            if (item.String("addresstype") is "municipality" or "city" or "town" or "state" or "country"
                || !item.TryGetProperty("address", out var address))
                continue;
            var locality = address.String("city") ?? address.String("town") ?? address.String("municipality")
                ?? address.String("village") ?? address.String("hamlet");
            if (locality is null)
                continue;
            var state = address.String("state");
            matches.Add(new(item.String("display_name")!, new(item.Number("lat")!.Value, item.Number("lon")!.Value),
                state is null ? locality : $"{locality}, {state}", locality, country));
        }
        var result = matches.DistinctBy(match => match.Label).ToArray();
        cache.Set(key, result, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1), Size = 1 });
        return result;
    }

    public async Task<Aircraft[]> AircraftAsync(Point center, int nauticalMiles, CancellationToken token)
    {
        var url = UsesFlyItaly
            ? FormattableString.Invariant($"{FlyItaly}/lat/{center.Lat:F3}/lon/{center.Lon:F3}/dist/{(int)Math.Ceiling(nauticalMiles * 1.852)}")
            : FormattableString.Invariant($"{AdsbLol}/v2/point/{center.Lat:F3}/{center.Lon:F3}/{nauticalMiles}");
        var key = config[UsesFlyItaly ? "Sources:FlyItalyKey" : "Sources:AdsbLolKey"];
        using var data = await GetAsync(url, live, token, apiKey: key);
        var root = data!.RootElement;
        var now = DateTimeOffset.UtcNow;
        var feedTime = root.Number("now") is { } epoch
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(epoch < 10_000_000_000 ? epoch * 1000 : epoch))
            : now;
        if (Math.Abs((now - feedTime).TotalSeconds) > 90)
            throw new IOException("A fonte ADS-B retornou um relatório desatualizado.");

        var result = new List<Aircraft>();
        foreach (var plane in root.GetProperty("ac").EnumerateArray())
        {
            if (plane.String("hex") is not { } hex || plane.Number("lat") is not { } lat
                || plane.Number("lon") is not { } lon || plane.String("alt_baro") == "ground"
                || plane.Number("seen_pos") is not (>= 0 and <= 30)
                || plane.String("category") is "C1" or "C2" or "C3")
                continue;

            var type = plane.String("t");
            var modelInfo = type is null ? null : models.GetValueOrDefault(type);
            var category = plane.String("category");
            var rotorcraft = category == "A7" || modelInfo?.Helicopter == true;
            var altitude = plane.Number("alt_baro") ?? plane.Number("alt_geom");
            var speed = plane.Number("gs");
            if (altitude is null && (speed ?? 0) < (rotorcraft ? 10 : 25))
                continue;

            var point = new TrackPoint(new Point(lat, lon), feedTime.AddSeconds(-plane.Number("seen_pos")!.Value),
                (int?)altitude);
            result.Add(DescribeAircraft(hex, plane.String("flight"), plane.String("r"), type,
                plane.String("desc"), point, speed, plane.Number("track"), category, UsesFlyItaly ? "FlyItalyADSB" : "ADS-B.lol"));
        }
        return result.ToArray();
    }

    internal Aircraft DescribeAircraft(string hex, string? callsign, string? registration, string? type,
        string? description, TrackPoint point, double? speed, double? heading, string? category, string source)
    {
        var model = type is null ? null : models.GetValueOrDefault(type);
        return new(hex, callsign, registration, type, description ?? model?.Label, point,
            speed, heading, model?.Helicopter == true, category, source);
    }

    public bool TryRoute(string? callsign, out FlightRoute? route)
    {
        route = null;
        return !HasFlightNumber(callsign) || cache.TryGetValue("route:" + callsign, out route);
    }

    public async Task<FlightRoute?> RouteAsync(string? callsign, CancellationToken token)
    {
        if (TryRoute(callsign, out var route))
            return route;

        foreach (var candidate in RouteCandidates(callsign!))
        {
            using var data = await GetAsync($"{RoutesUrl}/routes/{candidate[..2]}/{candidate}.json",
                metadata, token, missingAllowed: true);
            if (data is not null && data.RootElement.TryGetProperty("_airports", out var airports)
                && airports.GetArrayLength() >= 2)
            {
                var stops = airports.EnumerateArray().Select(ParseAirport).OfType<Airport>().ToArray();
                if (stops.Length >= 2)
                {
                    route = new(stops[0], stops[^1], stops);
                    break;
                }
            }
        }

        cache.Set("route:" + callsign, route, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(route is null ? 45 : 180),
            Size = 1
        });
        return route;
    }

    internal static IEnumerable<string> RouteCandidates(string callsign)
    {
        yield return callsign;
        var match = Regex.Match(callsign, "^([A-Z]{3})(0+)([1-9][0-9A-Z]*)$");
        if (match.Success)
        {
            yield return match.Groups[1].Value + match.Groups[3].Value;
            yield break;
        }

        var digitsOnly = Regex.Match(callsign, "^([A-Z]{3})([1-9][0-9]{0,2})$");
        if (digitsOnly.Success && digitsOnly.Groups[2].Value.Length < 3)
            yield return digitsOnly.Groups[1].Value + digitsOnly.Groups[2].Value.PadLeft(3, '0');
    }

    private static bool HasFlightNumber(string? callsign) =>
        callsign is not null && Regex.IsMatch(callsign, "^[A-Z]{3}[0-9][A-Z0-9]{0,4}$");

    private static Airport? ParseAirport(JsonElement item)
    {
        var code = item.String("iata") ?? item.String("icao");
        if (code is null)
            return null;
        Point? position = item.Number("lat") is { } lat && item.Number("lon") is { } lon
            ? new Point(lat, lon)
            : null;
        return new(code, item.String("location"), position);
    }

    private async Task<JsonDocument?> GetAsync(string url, RequestSpacing spacing, CancellationToken token,
        bool missingAllowed = false, string? apiKey = null)
    {
        await spacing.WaitAsync(token);
        using var client = clients.CreateClient("public");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Add("X-Api-Key", apiKey);
        using var response = await client.SendAsync(request, token);
        if (missingAllowed && response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        }
        catch (JsonException ex)
        {
            throw new IOException("A fonte pública retornou uma resposta inválida.", ex);
        }
    }

    private sealed class RequestSpacing(TimeSpan interval)
    {
        private readonly SemaphoreSlim gate = new(1);
        private DateTimeOffset next;
        private int waiting;

        public async Task WaitAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref waiting) > 30)
            {
                Interlocked.Decrement(ref waiting);
                throw new HttpRequestException("A fila de consultas da fonte pública está cheia.");
            }
            try
            {
                await gate.WaitAsync(token);
                try
                {
                    var delay = next - DateTimeOffset.UtcNow;
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, token);
                    next = DateTimeOffset.UtcNow + interval;
                }
                finally
                {
                    gate.Release();
                }
            }
            finally
            {
                Interlocked.Decrement(ref waiting);
            }
        }
    }
    private sealed record ModelInfo(string Label, bool Helicopter);
    public void Dispose() => cache.Dispose();
}
