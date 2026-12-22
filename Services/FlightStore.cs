using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CityFly.Services;

internal sealed class FlightStore
{
    private readonly string connectionString;

    public FlightStore(IWebHostEnvironment environment, IConfiguration config)
    {
        var path = Path.GetFullPath(config["Tracking:Database"] ?? "App_Data/flights.db", environment.ContentRootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS Cities (Id TEXT PRIMARY KEY, City TEXT NOT NULL, Started INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS Passages (
              CityId TEXT NOT NULL, Id TEXT NOT NULL, LastSeen INTEGER NOT NULL, Row TEXT NOT NULL,
              PRIMARY KEY (CityId, Id)
            );
            CREATE INDEX IF NOT EXISTS PassagesLastSeen ON Passages (LastSeen);
            """;
        command.ExecuteNonQuery();
    }

    public (City City, DateTimeOffset Started)[] LoadRecentCities()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.City, c.Started
            FROM Cities c
            WHERE EXISTS (SELECT 1 FROM Passages p WHERE p.CityId = c.Id AND p.LastSeen >= $since)
            """;
        command.Parameters.AddWithValue("$since", DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds());
        using var reader = command.ExecuteReader();
        var rows = new List<(City, DateTimeOffset)>();
        while (reader.Read())
            rows.Add((JsonSerializer.Deserialize<City>(reader.GetString(0))!, DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1))));
        return rows.ToArray();
    }

    public (City City, DateTimeOffset Started)? FindCity(string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT City, Started FROM Cities WHERE Id = $id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return (JsonSerializer.Deserialize<City>(reader.GetString(0))!, DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1)));
    }

    public List<FlightRow> LoadFlights(string cityId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Row FROM Passages WHERE CityId = $city AND LastSeen >= $since";
        command.Parameters.AddWithValue("$city", cityId);
        command.Parameters.AddWithValue("$since", DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds());
        using var reader = command.ExecuteReader();
        var rows = new List<FlightRow>();
        while (reader.Read())
            rows.Add(JsonSerializer.Deserialize<FlightRow>(reader.GetString(0))!);
        return rows;
    }

    public void Register(City city, DateTimeOffset started)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO Cities VALUES ($id, $city, $started)";
        command.Parameters.AddWithValue("$id", city.Id);
        command.Parameters.AddWithValue("$city", JsonSerializer.Serialize(city));
        command.Parameters.AddWithValue("$started", started.ToUnixTimeSeconds());
        command.ExecuteNonQuery();
    }

    public void Save(string cityId, List<FlightRow> changes)
    {
        if (changes.Count == 0)
            return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Passages VALUES ($city, $id, $when, $row)
            ON CONFLICT (CityId, Id) DO UPDATE SET LastSeen = excluded.LastSeen, Row = excluded.Row
            """;
        command.Parameters.AddWithValue("$city", cityId);
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var time = command.Parameters.Add("$when", SqliteType.Integer);
        var data = command.Parameters.Add("$row", SqliteType.Text);
        foreach (var row in changes)
        {
            id.Value = row.Id;
            time.Value = row.Points[^1].Time.ToUnixTimeSeconds();
            data.Value = JsonSerializer.Serialize(row);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void Prune()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Passages WHERE LastSeen < $since";
        command.Parameters.AddWithValue("$since", DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds());
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout=5000;";
        command.ExecuteNonQuery();
        return connection;
    }
}
