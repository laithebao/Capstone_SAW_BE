using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAW.Application.Features.SpoilageForecast;
using SAW.Domain.Common;

namespace SAW.API.Controllers;

/// <summary>
/// AI phân tích lô có nguy cơ hao hụt. Route giữ tên cũ để không làm vỡ giao diện;
/// chức năng không còn dự báo tỷ lệ hao hụt hay xếp mức rủi ro.
/// </summary>
[ApiController]
[Route("api/warehouse/spoilage-forecast")]
[Authorize(Roles = "WAREHOUSE_MANAGER,ADMINISTRATOR")]
public sealed class SpoilageForecastController(ISpoilageForecastService forecastService) : ControllerBase
{
    /// <summary>
    /// POST api/warehouse/spoilage-forecast
    /// Cho AI phân tích toàn bộ lô IN_STOCK còn tồn dựa trên dữ liệu hệ thống và tài liệu kiến thức.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> GenerateForecasts(CancellationToken ct)
    {
        ActorId();
        var (result, error) = await forecastService.GenerateForecastsAsync(ct);
        return error is null
            ? Ok(ApiResponse.Success(result))
            : StatusCode(StatusCodes.Status502BadGateway,
                ApiResponse<object>.Failure(StatusCodes.Status502BadGateway, error));
    }

    /// <summary>GET api/warehouse/spoilage-forecast — kết quả gần nhất đã lưu (không gọi lại AI).</summary>
    [HttpGet]
    public async Task<IActionResult> GetLatestForecasts(CancellationToken ct)
    {
        var result = await forecastService.GetLatestForecastsAsync(ct);
        return Ok(ApiResponse.Success(result));
    }

    /// <summary>
    /// GET api/warehouse/spoilage-forecast/{batchId:long}/latest
    /// Lấy nhận định gần nhất đã lưu của lô.
    /// </summary>
    [HttpGet("{batchId:long}/latest")]
    public async Task<IActionResult> GetLatestForecast(long batchId, CancellationToken ct)
    {
        if (batchId <= 0)
        {
            return BadRequest(ApiResponse.BadRequest("Mã định danh lô hàng không hợp lệ."));
        }

        var response = await forecastService.GetLatestForecastAsync(batchId, ct);
        if (response == null)
        {
            return NotFound(ApiResponse.NotFound("Chưa có nhận định của AI cho lô hàng này."));
        }

        return Ok(ApiResponse<SpoilageForecastResponse>.Success(response));
    }

    /// <summary>
    /// GET api/warehouse/spoilage-forecast/{batchId:long}/history
    /// Lịch sử các lần AI phân tích lô hàng.
    /// </summary>
    [HttpGet("{batchId:long}/history")]
    public async Task<IActionResult> GetForecastHistory(long batchId, [FromQuery] int count = 5, CancellationToken ct = default)
    {
        if (batchId <= 0)
        {
            return BadRequest(ApiResponse.BadRequest("Mã định danh lô hàng không hợp lệ."));
        }

        var response = await forecastService.GetForecastHistoryAsync(batchId, Math.Clamp(count, 1, 20), ct);
        return Ok(ApiResponse<IReadOnlyList<SpoilageForecastResponse>>.Success(response));
    }

    private int ActorId() =>
        int.TryParse(User.FindFirstValue("account_id") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
        && id > 0 ? id : throw new UnauthorizedAccessException();
}
