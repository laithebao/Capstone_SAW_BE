using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAW.Domain.Common;
using SAW.Infrastructure.Maps;

namespace SAW.API.Controllers;

[ApiController]
[Route("api/maps")]
[Authorize(Roles = "DISTRIBUTOR")]
public sealed class MapsController(VietMapGeocoder geocoder) : ControllerBase
{
    [HttpGet("config")]
    public IActionResult Config() => Ok(ApiResponse<MapConfiguration>.Success(geocoder.GetConfiguration()));

    [HttpGet("places")]
    public Task<IActionResult> Search([FromQuery] string? query, CancellationToken ct) => Lookup(() => geocoder.SearchAsync(query, ct), ct);

    [HttpGet("place")]
    public Task<IActionResult> Place([FromQuery] string? referenceId, CancellationToken ct) => Lookup(() => geocoder.PlaceAsync(referenceId, ct), ct);

    [HttpGet("reverse")]
    public Task<IActionResult> Reverse([FromQuery] double? latitude, [FromQuery] double? longitude, CancellationToken ct)
        => Lookup(() => geocoder.ReverseAsync(latitude ?? double.NaN, longitude ?? double.NaN, ct), ct);

    private async Task<IActionResult> Lookup<T>(Func<Task<T>> load, CancellationToken ct)
    {
        try { return Ok(ApiResponse<T>.Success(await load())); }
        catch (MapNotConfiguredException error)
        { return StatusCode(503, new { isSuccess = false, statusCode = 503, message = error.Message }); }
        catch (Exception error) when (error is HttpRequestException or JsonException || error is OperationCanceledException && !ct.IsCancellationRequested)
        { return StatusCode(503, new { isSuccess = false, statusCode = 503, message = "Chưa lấy được địa chỉ từ bản đồ. Vui lòng thử lại hoặc nhập địa chỉ trực tiếp." }); }
    }
}
