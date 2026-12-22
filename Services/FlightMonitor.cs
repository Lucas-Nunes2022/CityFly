using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.RateLimiting;

namespace CityFly.Services;

public sealed class FlightMonitor : BackgroundService
{
    private readonly ConcurrentDictionary<string, Watch> watches = new();
    private readonly FlightStore store;
    private readonly PublicData source;
    private readonly ILogger<FlightMonitor> logger;
    private readonly object registration = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly TimeSpan requestInterval;
    public City DefaultCity { get; }

    public FlightMonitor(IWebHostEnvironment environment, IConfiguration config, PublicData source,
        ILogger<FlightMonitor> logger)
    {
        this.source = source;
        this.logger = logger;
        var budget = config.GetValue<int?>("Tracking:DailyRequests") ?? (source.UsesFlyItaly ? 8400
            : string.IsNullOrWhiteSpace(config["Sources:AdsbLolKey"]) ? 450 : 900);
        budget = Math.Clamp(budget, 1, 43200);
        BurstSize = Math.Min(4, Math.Max(1, budget / 4));
        requestInterval = TimeSpan.FromSeconds(86400d / (budget - BurstSize + 1));
        store = new(environment, config);
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(environment.ContentRootPath, "Data", "sao-roque.json")));
        DefaultCity = City.Parse(document.RootElement[0]);
        foreach (var (city, started) in store.LoadRecentCities())
            watches[city.Id] = new(city, started, store.LoadFlights(city.Id));
        Register(DefaultCity);
    }

    public City? FindCity(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        if (watches.TryGetValue(id, out var watch))
            return watch.City;
        return store.FindCity(id)?.City;
    }

    public void Register(City city)
    {
        lock (registration)
        {
            if (watches.TryGetValue(city.Id, out var existing))
            {
                Interlocked.Exchange(ref existing.RequestedAt, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                return;
            }
            var saved = store.FindCity(city.Id);
            var started = saved?.Started ?? DateTimeOffset.UtcNow;
            if (saved is null)
                store.Register(city, started);
            var watch = new Watch(city, started, store.LoadFlights(city.Id));
            Interlocked.Exchange(ref watch.RequestedAt, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            watches[city.Id] = watch;
            if (wake.CurrentCount == 0)
                wake.Release();
        }
    }

    private Watch GetWatch(City city)
    {
        if (!watches.TryGetValue(city.Id, out var watch))
        {
            Register(city);
            watch = watches[city.Id];
        }
        return watch;
    }

    public LastOverflight? LastNear(City city, Point address)
    {
        var watch = GetWatch(city);
        LastOverflight? last = null;
        lock (watch.Sync)
        {
            foreach (var flight in watch.History.Values)
            {
                if (flight.Points[^1].Time < DateTimeOffset.UtcNow.AddHours(-48)
                    || flight.Points[^1].Time < last?.Point.Time)
                    continue;
                for (var i = 0; i < flight.Points.Count; i++)
                {
                    var point = flight.Points[i];
                    var distance = Geography.Distance(point.Position, address);
                    var estimated = flight.Interpolated;
                    if (distance > 0.5 && i > 0
                        && Geography.NearestOnSegment(address, flight.Points[i - 1], point) is { } nearest)
                    {
                        point = nearest;
                        distance = Geography.Distance(nearest.Position, address);
                        estimated = true;
                    }
                    if (distance <= 0.5 && (last is null || point.Time > last.Point.Time))
                        last = new(flight, point, distance, estimated);
                }
            }
        }
        return last;
    }

    public CityView View(City city)
    {
        var watch = GetWatch(city);
        lock (watch.Sync)
        {
            var now = DateTimeOffset.UtcNow;
            var today = TimeZoneInfo.ConvertTime(now, watch.Zone).Date;
            var current = watch.Updated is { } last && (now - last).TotalSeconds <= 70 ? watch.Current : [];
            var upcoming = watch.Updated is { } updated && (now - updated).TotalMinutes <= 4 && !watch.Unavailable
                ? watch.Upcoming.Where(row => row.EventTime > now && TimeZoneInfo.ConvertTime(row.EventTime, watch.Zone).Date == today)
                : [];
            var currentIds = current.Select(row => row.Id).ToHashSet();
            var history = watch.History.Values.Where(row => !currentIds.Contains(row.Id)
                && TimeZoneInfo.ConvertTime(row.Points[^1].Time, watch.Zone).Date == today)
                .Select(row => ForToday(row, watch.Zone, today)).OrderByDescending(row => row.EventTime);
            return new(watch.Started, watch.Updated, watch.Unavailable,
                [.. current.Select(row => ForToday(row, watch.Zone, today)), .. upcoming, .. history]);
        }
    }

    private static FlightRow ForToday(FlightRow row, TimeZoneInfo zone, DateTime today)
    {
        if (TimeZoneInfo.ConvertTime(row.EventTime, zone).Date == today)
            return row;
        var points = row.Points.Where(p => TimeZoneInfo.ConvertTime(p.Time, zone).Date == today).ToArray();
        return points.Length == 0 ? row : row with { EventTime = points[0].Time, Points = points };
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var limit = new TokenBucketRateLimiter(new()
        {
            TokenLimit = BurstSize,
            TokensPerPeriod = 1,
            ReplenishmentPeriod = requestInterval,
            QueueLimit = 1,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            AutoReplenishment = true
        });
        wake.Wait(0);
        var nextCleanup = DateTimeOffset.MinValue;
        while (!token.IsCancellationRequested)
        {
            using var permit = await limit.AcquireAsync(1, token);
            if (!permit.IsAcquired)
                continue;
            if (DateTimeOffset.UtcNow >= nextCleanup)
            {
                store.Prune();
                EvictIdleWatches();
                nextCleanup = DateTimeOffset.UtcNow.AddHours(3);
            }

            var since = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();
            var active = watches.Values.Where(w => w.City.Id == DefaultCity.Id || Interlocked.Read(ref w.RequestedAt) >= since);
            var group = active.GroupBy(w => new Point(Math.Round(w.City.Center.Lat / 2) * 2, Math.Round(w.City.Center.Lon / 2) * 2))
                .OrderBy(g => g.Min(w => w.LastAttempt)).First();
            foreach (var watch in group)
                watch.LastAttempt = DateTimeOffset.UtcNow;
            var radiusKm = group.Max(w => Geography.Distance(group.Key, w.City.Center) + w.Extent + 260);
            var radius = Math.Clamp((int)Math.Ceiling(radiusKm / 1.852), 1, 250);
            try
            {
                var aircraft = await source.AircraftAsync(group.Key, radius, token);
                foreach (var watch in group)
                    Update(watch, aircraft, DateTimeOffset.UtcNow);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Falha ao atualizar a região de {Latitude}, {Longitude}.", group.Key.Lat, group.Key.Lon);
                foreach (var watch in group)
                    lock (watch.Sync)
                        watch.Unavailable = true;
            }

            await wake.WaitAsync(requestInterval, token);
        }
    }

    private void EvictIdleWatches()
    {
        var staleThreshold = DateTimeOffset.UtcNow.AddHours(-6).ToUnixTimeSeconds();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-2);
        lock (registration)
        {
            foreach (var (id, watch) in watches)
            {
                if (id == DefaultCity.Id || Interlocked.Read(ref watch.RequestedAt) >= staleThreshold)
                    continue;
                bool hasRecent;
                lock (watch.Sync)
                {
                    foreach (var row in watch.History.Values.Where(r => r.Points[^1].Time < cutoff).ToArray())
                    {
                        watch.History.Remove(row.Id);
                        if (watch.Latest.TryGetValue(row.Aircraft.Hex, out var latest) && latest.Id == row.Id)
                            watch.Latest.Remove(row.Aircraft.Hex);
                    }
                    hasRecent = watch.History.Count > 0;
                }
                if (!hasRecent)
                    watches.TryRemove(id, out _);
            }
        }
    }

    private int BurstSize { get; }

    private void Update(Watch watch, Aircraft[] aircraft, DateTimeOffset now)
    {
        lock (watch.Sync)
        {
            var current = new List<FlightRow>();
            var upcoming = new List<FlightRow>();
            var changes = new List<FlightRow>();
            foreach (var plane in aircraft.DistinctBy(a => a.Hex))
            {
                var point = plane.Track;
                var inside = watch.City.Contains(point.Position);
                TrackPoint? crossing = null;
                if (!inside && watch.Previous.TryGetValue(plane.Hex, out var previous)
                    && !watch.City.Contains(previous.Position)
                    && Geography.Distance(watch.City.Center, point.Position) <= watch.Extent + 18)
                {
                    crossing = Geography.InterpolateCrossing(watch.City, previous, point);
                }

                if (inside || crossing is not null)
                {
                    var detected = crossing ?? point;
                    watch.Latest.TryGetValue(plane.Hex, out var last);
                    var samePassage = last is not null
                        && detected.Time - last.Points[^1].Time <= TimeSpan.FromMinutes(5)
                        && (last.Aircraft.Callsign is null || plane.Callsign is null || last.Aircraft.Callsign == plane.Callsign);
                    FlightRow row;
                    if (samePassage)
                    {
                        row = last!;
                        if (detected.Time > row.Points[^1].Time.AddSeconds(1))
                        {
                            var known = plane with { Callsign = plane.Callsign ?? row.Aircraft.Callsign,
                                Registration = plane.Registration ?? row.Aircraft.Registration,
                                Type = plane.Type ?? row.Aircraft.Type, Model = plane.Model ?? row.Aircraft.Model,
                                IsHelicopter = plane.IsHelicopter || row.Aircraft.IsHelicopter,
                                Category = plane.Category ?? row.Aircraft.Category };
                            row = row with { Aircraft = known, Points = [.. row.Points, detected],
                                Interpolated = row.Interpolated && crossing is not null };
                            changes.Add(row);
                        }
                    }
                    else
                    {
                        row = new($"{plane.Hex}-{detected.Time.ToUnixTimeMilliseconds()}", plane,
                            FlightStatus.Passed, detected.Time, [detected], crossing is not null);
                        changes.Add(row);
                    }
                    if (inside)
                        current.Add(row with { Status = FlightStatus.Overhead });
                }
                else if (Geography.Predict(watch.City, plane, watch.Extent) is { } arrival && arrival.Time > now)
                {
                    upcoming.Add(new("next-" + plane.Hex, plane, FlightStatus.Approaching, arrival.Time, [point, arrival]));
                }
            }

            store.Save(watch.City.Id, changes);
            foreach (var row in changes)
            {
                watch.Latest[row.Aircraft.Hex] = row;
                watch.History[row.Id] = row;
            }
            foreach (var row in watch.History.Values.Where(r => r.Points[^1].Time < now.AddDays(-2)).ToArray())
            {
                watch.History.Remove(row.Id);
                if (watch.Latest.TryGetValue(row.Aircraft.Hex, out var latest) && latest.Id == row.Id)
                    watch.Latest.Remove(row.Aircraft.Hex);
            }
            watch.Previous = aircraft.DistinctBy(a => a.Hex).ToDictionary(a => a.Hex, a => a.Track);
            watch.Current = current;
            watch.Upcoming = upcoming.OrderBy(row => row.EventTime).ToArray();
            watch.Updated = now;
            watch.Unavailable = false;
        }
    }

    public IEnumerable<object> Export()
    {
        foreach (var watch in watches.Values.OrderBy(w => w.City.Name))
        {
            FlightRow[] rows;
            lock (watch.Sync)
                rows = watch.History.Values.Where(row => row.Points[^1].Time >= DateTimeOffset.UtcNow.AddHours(-48)).ToArray();
            if (rows.Length > 0)
                yield return new { city = watch.City.Label, flights = rows };
        }
    }

    private sealed class Watch(City city, DateTimeOffset started, List<FlightRow> history)
    {
        public readonly object Sync = new();
        public readonly City City = city;
        public readonly double Extent = city.Extent;
        public readonly TimeZoneInfo Zone = city.TimeZone;
        public readonly DateTimeOffset Started = started;
        public readonly Dictionary<string, FlightRow> History = history.ToDictionary(r => r.Id);
        public readonly Dictionary<string, FlightRow> Latest = history.GroupBy(r => r.Aircraft.Hex)
            .ToDictionary(group => group.Key, group => group.MaxBy(r => r.Points[^1].Time)!);
        public Dictionary<string, TrackPoint> Previous = [];
        public IReadOnlyList<FlightRow> Current = [];
        public IReadOnlyList<FlightRow> Upcoming = [];
        public DateTimeOffset? Updated;
        public bool Unavailable;
        public long RequestedAt;
        public DateTimeOffset LastAttempt;
    }
}
