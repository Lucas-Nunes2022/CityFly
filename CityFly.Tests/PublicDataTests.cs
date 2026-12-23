using System.Net;
using System.Text;
using CityFly.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;

namespace CityFly.Tests;

public sealed class PublicDataTests
{
    [Theory]
    [InlineData("TAP078", new[] { "TAP078", "TAP78" })]
    [InlineData("GLO0042", new[] { "GLO0042", "GLO42" })]
    [InlineData("TAP78", new[] { "TAP78", "TAP078" })]
    [InlineData("GLO2033", new[] { "GLO2033" })]
    public void RouteCandidates_GeneratesExpectedLeadingZeroVariants(string callsign, string[] expected)
    {
        var actual = PublicData.RouteCandidates(callsign).ToArray();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task RouteAsync_FallsBackFromLeadingZeroCallsign_AndSupportsMultiLegRoutes()
    {
        var requested = new List<string>();
        using var data = CreatePublicData(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requested.Add(path);

            if (path.EndsWith("/routes/TA/TAP078.json"))
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            if (path.EndsWith("/routes/TA/TAP78.json"))
            {
                const string json = """
                    {
                      "_airports": [
                        { "iata": "GIG", "location": "Rio De Janeiro" },
                        { "iata": "REC", "location": "Recife" },
                        { "iata": "LIS", "location": "Lisbon" }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var route = await data.RouteAsync("TAP078", CancellationToken.None);

        Assert.NotNull(route);
        Assert.Equal("Rio De Janeiro (GIG)", route.Origin?.ToString());
        Assert.Equal("Lisbon (LIS)", route.Destination.ToString());
        Assert.Contains("/routes/TA/TAP078.json", requested);
        Assert.Contains("/routes/TA/TAP78.json", requested);
    }

    [Fact]
    public async Task AddressAsync_RespectsRequestedLanguage()
    {
        var queries = new List<string>();
        using var data = CreatePublicData(request =>
        {
            queries.Add(request.RequestUri!.Query);
            const string json = """
                {
                  "address": {
                    "neighbourhood": "Centro",
                    "road": "Rua A",
                    "city": "Laranja da Terra"
                  }
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var pt = await data.AddressAsync(new Point(-19.898, -41.057), english: false, CancellationToken.None);
        var en = await data.AddressAsync(new Point(-19.898, -41.057), english: true, CancellationToken.None);

        Assert.NotNull(pt);
        Assert.NotNull(en);
        Assert.Contains(queries, q => q.Contains("accept-language=pt-BR"));
        Assert.Contains(queries, q => q.Contains("accept-language=en"));
    }

    internal static PublicData CreatePublicData(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var env = new TestWebHostEnvironment(root);
        return new PublicData(new StubHttpClientFactory(responder), config, env);
    }

    internal sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(responder), disposeHandler: true);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    internal sealed class TestWebHostEnvironment(string rootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "CityFly";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = rootPath;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = rootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
