using CityFly.Services;
using Microsoft.Extensions.Configuration;

namespace CityFly.Tests;

public sealed class FlightStoreAndLanguageTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "cityfly-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void FlightStore_PersistsCitiesAndPassages_AndPrunesOldRecords()
    {
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.db");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tracking:Database"] = dbPath })
            .Build();
        var store = new FlightStore(new PublicDataTests.TestWebHostEnvironment(tempDir), config);

        var city = new City("c1", "São Roque", "São Roque, SP", new Point(-23.53, -47.13), "America/Sao_Paulo", []);
        var started = DateTimeOffset.UtcNow.AddHours(-5);
        store.Register(city, started);

        var recentTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        var oldTime = DateTimeOffset.UtcNow.AddDays(-3);
        var recentFlight = MakeFlight("f-recent", recentTime);
        var oldFlight = MakeFlight("f-old", oldTime);
        store.Save(city.Id, [recentFlight, oldFlight]);

        Assert.NotNull(store.FindCity(city.Id));
        Assert.Single(store.LoadRecentCities());
        Assert.Single(store.LoadFlights(city.Id));

        store.Prune();
        var loaded = store.LoadFlights(city.Id);
        Assert.Single(loaded);
        Assert.Equal("f-recent", loaded[0].Id);
    }

    [Fact]
    public void LanguageState_SwitchesAndNotifiesSubscribers()
    {
        var state = new LanguageState();
        var notifications = 0;
        state.Changed += () => notifications++;

        Assert.False(state.English);
        Assert.Equal("pt-BR", state.Code);
        Assert.Equal("Olá", state.T("Olá", "Hello"));

        state.Set(true);
        Assert.True(state.English);
        Assert.Equal("en", state.Code);
        Assert.Equal("Hello", state.T("Olá", "Hello"));
        Assert.Equal(1, notifications);

        state.Set(true); // no-op should not notify
        Assert.Equal(1, notifications);
    }

    private static FlightRow MakeFlight(string id, DateTimeOffset time)
    {
        var track = new TrackPoint(new Point(-23.53, -47.13), time, 10000);
        var aircraft = new Aircraft("e48001", "GLO2033", "PR-GUC", "B738", "Boeing 737-800", track, 400, 90);
        return new FlightRow(id, aircraft, FlightStatus.Passed, time, [track]);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }
}
