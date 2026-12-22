using CityFly.Components;
using CityFly.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient("public", client =>
{
    client.Timeout = TimeSpan.FromSeconds(12);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("CityFly/1.0");
    if (builder.Configuration["Sources:Contact"] is { Length: > 0 } contact)
        client.DefaultRequestHeaders.TryAddWithoutValidation("From", contact);
}).RemoveAllLoggers()
  .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<PublicData>();
builder.Services.AddSingleton<HistoricalFlights>();
builder.Services.AddSingleton<FlightMonitor>();
builder.Services.AddHostedService(services => services.GetRequiredService<FlightMonitor>());
builder.Services.AddScoped<LanguageState>();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseAntiforgery();

app.MapStaticAssets();
app.MapGet("/dados/voos", (FlightMonitor monitor) =>
{
    return Results.Json(new
    {
        sources = new[]
        {
            new { name = "ADS-B.lol", url = "https://www.adsb.lol/", license = "https://opendatacommons.org/licenses/odbl/1-0/" },
            new { name = "FlyItalyADSB", url = "https://flyitalyadsb.com/", license = "https://creativecommons.org/licenses/by-sa/4.0/" },
            new { name = "Virtual Radar Server", url = "https://github.com/vradarserver/standing-data", license = "https://creativecommons.org/publicdomain/zero/1.0/" }
        },
        cities = monitor.Export()
    });
});
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
