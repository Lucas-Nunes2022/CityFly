using System.Net;
using System.Text;
using CityFly.Services;
using Microsoft.Extensions.Configuration;

namespace CityFly.Tests;

public sealed class HistoricalFlightsTests
{
    [Fact]
    public void SpatialFilter_GeneratesMortonConditionForCityAndAddress()
    {
        var filterAddress = HistoricalFlights.SpatialFilter(new Point(-19.898, -41.057), 0.005);
        Assert.Contains("mortonEncode(mercator_x, mercator_y)", filterAddress);

        var approxCity = new City("approx", "Laranja", "Laranja", new Point(-19.898, -41.057), "America/Sao_Paulo", []);
        var filterCity = HistoricalFlights.SpatialFilter(approxCity);
        Assert.Contains("mercator_x BETWEEN", filterCity);
        Assert.Contains("mercator_y BETWEEN", filterCity);
    }

    [Fact]
    public async Task FindInCityAsync_FiltersOutsidePolygon_AndEnrichesMissingCallsign()
    {
        var sqlLog = new List<string>();
        var stamp = new DateTimeOffset(2026, 12, 20, 19, 15, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var nearbyStamp = new DateTimeOffset(2026, 12, 20, 19, 20, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var city = new City("es-laranja", "Laranja da Terra", "Laranja da Terra, ES",
            new Point(-19.90, -41.06), "America/Sao_Paulo",
            [[[
                new Point(-19.95, -41.12),
                new Point(-19.95, -41.00),
                new Point(-19.85, -41.00),
                new Point(-19.85, -41.12),
                new Point(-19.95, -41.12)
            ]]]);

        using var publicData = PublicDataTests.CreatePublicData(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var factory = new PublicDataTests.StubHttpClientFactory(request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            sqlLog.Add(body);

            if (sqlLog.Count == 1)
            {
                var json = $$"""
                {
                  "data": [
                    {
                      "stamp": {{stamp}},
                      "icao": "e48c11",
                      "registration": "PR-TYK",
                      "type": "A320",
                      "model": "",
                      "callsign": "",
                      "category": "A3",
                      "first_hit": [-19.90, -41.06, 35000, {{stamp}}],
                      "closest_hit": [-19.90, -41.06, 35000, {{stamp}}],
                      "last_hit": [-19.90, -41.06, 35000, {{stamp}}]
                    },
                    {
                      "stamp": {{stamp}},
                      "icao": "e48c99",
                      "registration": "PR-OUT",
                      "type": "B738",
                      "model": "",
                      "callsign": "GLO1111",
                      "category": "A3",
                      "first_hit": [-19.70, -41.06, 35000, {{stamp}}],
                      "closest_hit": [-19.70, -41.06, 35000, {{stamp}}],
                      "last_hit": [-19.70, -41.06, 35000, {{stamp}}]
                    }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            var closerStamp = new DateTimeOffset(2026, 12, 20, 19, 16, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var enrichJson = $$"""
            {
              "data": [
                {
                  "icao": "e48c11",
                  "stamp": {{closerStamp}},
                  "callsign": "",
                  "registration": "PR-TYK",
                  "type": "A320",
                  "model": "AIRBUS A-320"
                },
                {
                  "icao": "e48c11",
                  "stamp": {{nearbyStamp}},
                  "callsign": "TAM4693",
                  "registration": "PR-TYK",
                  "type": "A320",
                  "model": "AIRBUS A-320"
                }
              ]
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(enrichJson, Encoding.UTF8, "application/json")
            };
        });

        using var archive = new HistoricalFlights(factory, publicData, config);
        var start = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

        var results = await archive.FindInCityAsync(city, start, end, CancellationToken.None);

        Assert.Equal(2, sqlLog.Count);
        Assert.Contains("trimBoth(aircraft_flight) != ''", sqlLog[0]);
        Assert.Single(results);
        Assert.Equal("TAM4693", results[0].Flight.Aircraft.Callsign);
        Assert.Equal("TAM4693", results[0].Flight.Aircraft.Name);
        Assert.Equal("PR-TYK", results[0].Flight.Aircraft.Registration);
    }

    [Fact]
    public async Task FindInCityAsync_KeepsPrimaryResultsWhenEnrichmentFails()
    {
        var call = 0;
        var stamp = new DateTimeOffset(2026, 12, 20, 19, 15, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var city = new City("es-approx", "Laranja", "Laranja", new Point(-19.90, -41.06), "America/Sao_Paulo", []);

        using var publicData = PublicDataTests.CreatePublicData(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var factory = new PublicDataTests.StubHttpClientFactory(_ =>
        {
            call++;
            if (call == 1)
            {
                var json = $$"""
                {
                  "data": [
                    {
                      "stamp": {{stamp}},
                      "icao": "e4a54f",
                      "registration": "",
                      "type": "",
                      "model": "",
                      "callsign": "",
                      "category": "",
                      "first_hit": [-19.90, -41.06, 12000, {{stamp}}],
                      "closest_hit": [-19.90, -41.06, 12000, {{stamp}}],
                      "last_hit": [-19.90, -41.06, 12000, {{stamp}}]
                    }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        using var archive = new HistoricalFlights(factory, publicData, config);
        var results = await archive.FindInCityAsync(city,
            new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero),
            CancellationToken.None);

        Assert.Single(results);
        Assert.Equal("E4A54F", results[0].Flight.Aircraft.Name);
    }
}
