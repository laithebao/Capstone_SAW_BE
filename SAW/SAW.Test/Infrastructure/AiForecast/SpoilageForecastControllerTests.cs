using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using SAW.API.Controllers;
using SAW.Application.Features.SpoilageForecast;
using SAW.Domain.Common;

namespace SAW.Test.Infrastructure.AiForecast;

public sealed class SpoilageForecastControllerTests
{
    private static SpoilageForecastController Controller(ISpoilageForecastService service, string? actor = "7") => new(service)
    { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(actor is null ? [] : [new Claim("account_id", actor)], "Test")) } } };

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    [InlineData(5, 5)]
    [InlineData(21, 20)]
    public async Task HistoryRequestClampsCountBeforeCallingService(int requested, int expected)
    {
        var service = new Mock<ISpoilageForecastService>(MockBehavior.Strict);
        service.Setup(s => s.GetForecastHistoryAsync(10, expected, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Assert.IsType<OkObjectResult>(await Controller(service.Object).GetForecastHistory(10, requested)); service.VerifyAll();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public async Task InvalidBatchDoesNotQueryHistoryOrLatest(long id)
    {
        var service = new Mock<ISpoilageForecastService>(MockBehavior.Strict); var controller = Controller(service.Object);
        Assert.IsType<BadRequestObjectResult>(await controller.GetLatestForecast(id, default));
        Assert.IsType<BadRequestObjectResult>(await controller.GetForecastHistory(id)); service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MissingLatestForecastReturnsNotFound()
    {
        var service = new Mock<ISpoilageForecastService>(MockBehavior.Strict);
        service.Setup(s => s.GetLatestForecastAsync(10, It.IsAny<CancellationToken>())).ReturnsAsync((SpoilageForecastResponse?)null);
        var response = Assert.IsType<NotFoundObjectResult>(await Controller(service.Object).GetLatestForecast(10, default));
        Assert.Equal(404, Assert.IsType<ApiResponse<object>>(response.Value).StatusCode);
    }

    [Theory]
    [InlineData(null, 200)]
    [InlineData("Provider unavailable", 502)]
    public async Task GenerationMapsProviderFailureToBadGatewayAndEnvelopeToOk(string? error, int expected)
    {
        var envelope = error is null ? new SpoilageForecastEnvelope(2, 2, 0, DateTimeOffset.UtcNow, []) : null;
        var service = new Mock<ISpoilageForecastService>(MockBehavior.Strict);
        service.Setup(s => s.GenerateForecastsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((envelope, error));
        var response = Assert.IsAssignableFrom<ObjectResult>(await Controller(service.Object).GenerateForecasts(default)); Assert.Equal(expected, response.StatusCode);
        if (error is not null) { var body = Assert.IsType<ApiResponse<object>>(response.Value); Assert.False(body.IsSuccess); Assert.Equal(error, body.Message); }
        else Assert.Same(envelope, Assert.IsType<ApiResponse<SpoilageForecastEnvelope>>(response.Value).Data);
    }

    [Fact]
    public async Task GetLatestReturnsStoredEnvelopeWithoutCallingModel()
    {
        var envelope = new SpoilageForecastEnvelope(3, 1, 2, null, []);
        var service = new Mock<ISpoilageForecastService>(MockBehavior.Strict);
        service.Setup(s => s.GetLatestForecastsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(envelope);
        var response = Assert.IsType<OkObjectResult>(await Controller(service.Object).GetLatestForecasts(default));
        Assert.Same(envelope, Assert.IsType<ApiResponse<SpoilageForecastEnvelope>>(response.Value).Data);
        service.Verify(s => s.GenerateForecastsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ControllerExposesNoHighRiskEndpoint() =>
        Assert.Null(typeof(SpoilageForecastController).GetMethod("GetHighRiskBatches"));

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("invalid")]
    public async Task MissingIdentityCannotTriggerModelGeneration(string? actor)
    {
        var service = new Mock<ISpoilageForecastService>(MockBehavior.Strict);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Controller(service.Object, actor).GenerateForecasts(default)); service.VerifyNoOtherCalls();
    }
}
