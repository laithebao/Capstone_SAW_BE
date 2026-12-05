using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using SAW.API.Controllers;
using SAW.Application.Exceptions;
using SAW.Domain.Common;
using SAW.Infrastructure.Maps;

namespace SAW.Test.Infrastructure.Maps;

public sealed class VietMapGeocoderTests
{
    private const string Suggestion = """[{"ref_id":"auto:test","display":"Hồ Gươm, Hà Nội","boundaries":[{"type":0,"id":1}]}]""";
    private const string Place = """{"display":"Hồ Gươm, Hà Nội","lat":21.03,"lng":105.85,"city_id":1}""";
    private sealed class Handler(string payload = Suggestion, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Requests.Add(request.RequestUri!); return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(payload, Encoding.UTF8, "application/json") }); }
    }
    private static VietMapGeocoder Service(Handler handler, bool configured = true)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(VietMapGeocoder.ClientName)).Returns(() => new HttpClient(handler, false));
        return new(factory.Object, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Maps:VietMap:ApiKey"] = configured ? "server-test-key" : "",
            ["Maps:VietMap:BrowserKey"] = configured ? "browser-test-key" : "",
            ["Maps:GeocoderBaseUrl"] = "https://unwanted.invalid/",
            ["Maps:TileUrl"] = "https://unwanted.invalid/{z}/{x}/{y}.png"
        }).Build());
    }

    [Fact]
    public async Task ConcurrentSearchesAreCachedAndUserInputCannotChangeProviderOrParameters()
    {
        using var handler = new Handler(); using var service = Service(handler);
        var results = await Task.WhenAll(service.SearchAsync("Hà Nội &apikey=bad", default), service.SearchAsync("Hà Nội &apikey=bad", default));
        var uri = Assert.Single(handler.Requests);
        Assert.Equal("maps.vietmap.vn", uri.Host); Assert.Equal("/api/autocomplete/v4", uri.AbsolutePath);
        Assert.Contains("%26apikey%3Dbad", uri.Query); Assert.Contains("apikey=server-test-key", uri.Query);
        Assert.All(results, places => Assert.Equal("auto:test", Assert.Single(places).ReferenceId));
    }

    [Fact]
    public async Task InvalidInputsAreRejectedBeforeExternalCalls()
    {
        using var handler = new Handler(); using var service = Service(handler);
        foreach (var query in new[] { "", "ab", "abc\nxyz", new string('a', 201) })
            await Assert.ThrowsAsync<BadRequestException>(() => service.SearchAsync(query, default));
        foreach (var point in new[] { (double.NaN, 0d), (91d, 0d), (0d, 181d), (0d, double.PositiveInfinity), (48.85, 2.35), (1.35, 103.82) })
            await Assert.ThrowsAsync<BadRequestException>(() => service.ReverseAsync(point.Item1, point.Item2, default));
        foreach (var id in new[] { "", "\n", new string('a', 2049) })
            await Assert.ThrowsAsync<BadRequestException>(() => service.PlaceAsync(id, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SelectedSuggestionResolvesPlaceAndEscapesReferenceId()
    {
        using var handler = new Handler(Place); using var service = Service(handler);
        var result = Assert.Single(await service.PlaceAsync("auto:test&apikey=other", default));
        Assert.Equal(21.03, result.Latitude); Assert.Equal(105.85, result.Longitude);
        var uri = Assert.Single(handler.Requests);
        Assert.Equal("/api/place/v4", uri.AbsolutePath); Assert.Contains("refid=auto%3Atest%26apikey%3Dother", uri.Query);
    }

    [Fact]
    public async Task ReversePreservesLatitudeLongitudeOrder()
    {
        using var handler = new Handler("[" + Place + "]"); using var service = Service(handler);
        Assert.Single(await service.ReverseAsync(21.03, 105.85, default));
        var uri = Assert.Single(handler.Requests);
        Assert.Equal("/api/reverse/v4", uri.AbsolutePath); Assert.Contains("lat=21.030000&lng=105.850000", uri.Query);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Locked)]
    public async Task ProviderFailuresReturn503WithoutExposingKey(HttpStatusCode status)
    {
        using var handler = new Handler("{}", status); using var service = Service(handler);
        var controller = new MapsController(service);
        var result = Assert.IsType<ObjectResult>(await controller.Search("Hà Nội", default));
        Assert.Equal(503, result.StatusCode);
        Assert.DoesNotContain("server-test-key", JsonSerializer.Serialize(result.Value));
        Assert.Equal("DISTRIBUTOR", Assert.Single(typeof(MapsController).GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>()).Roles);
    }

    [Fact]
    public async Task MissingKeyDisablesMapWithoutFallbackOrAnyExternalCall()
    {
        using var handler = new Handler(); using var service = Service(handler, false);
        var config = service.GetConfiguration();
        Assert.False(config.Enabled); Assert.Null(config.StyleUrl); Assert.Equal("VIETMAP", config.Provider);
        await Assert.ThrowsAsync<MapNotConfiguredException>(() => service.SearchAsync("Hà Nội", default));
        var response = Assert.IsType<ObjectResult>(await new MapsController(service).Search("Hà Nội", default));
        Assert.Equal(503, response.StatusCode); Assert.Empty(handler.Requests);
    }

    [Fact]
    public void PublicConfigOnlyContainsBrowserKeyAndVietMapStyle()
    {
        using var handler = new Handler(); using var service = Service(handler);
        var response = Assert.IsType<OkObjectResult>(new MapsController(service).Config());
        var config = Assert.IsType<ApiResponse<MapConfiguration>>(response.Value).Data!;
        Assert.True(config.Enabled);
        Assert.Equal("https://maps.vietmap.vn/maps/styles/tm/style.json?apikey=browser-test-key", config.StyleUrl);
        Assert.DoesNotContain("server-test-key", JsonSerializer.Serialize(config));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"display\":\"Vietnam\",\"lat\":21,\"lng\":105}")]
    [InlineData("{\"display\":\"Paris\",\"lat\":48.85,\"lng\":2.35,\"city_id\":1}")]
    [InlineData("{\"display\":\"Bad\",\"lat\":\"21\",\"lng\":105,\"city_id\":1}")]
    [InlineData("{\"display\":\"Bad\",\"lat\":21,\"lng\":105,\"city_id\":\"1\"}")]
    public void MalformedOrForeignCoordinatesDoNotBecomeSelectable(string payload)
    {
        using var json = JsonDocument.Parse(payload); Assert.Null(VietMapGeocoder.ParsePlace(json.RootElement));
    }

    [Fact]
    public void ReverseUsesVietnamProvinceBoundaryAndSuggestionsRequireAdministration()
    {
        using var json = JsonDocument.Parse("""{"display":"Hà Nội","lat":21.03,"lng":105.85,"boundaries":[{"type":0,"id":1}]}""");
        Assert.NotNull(VietMapGeocoder.ParsePlace(json.RootElement));
        using var suggestions = JsonDocument.Parse("""[null,{"ref_id":"bad","display":"Vietnam"},{"ref_id":"ok","display":"Hà Nội","boundaries":[{"type":0,"id":1}]}]""");
        Assert.Equal("ok", Assert.Single(VietMapGeocoder.ParseSuggestions(suggestions.RootElement)).ReferenceId);
    }

    [Fact]
    public async Task SuccessfulHttpResponseWithErrorBodyIsNotTreatedAsEmptySearch()
    {
        using var handler = new Handler("{\"message\":\"quota\"}"); using var service = Service(handler);
        Assert.Equal(503, Assert.IsType<ObjectResult>(await new MapsController(service).Search("Hà Nội", default)).StatusCode);
    }
}
