using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAW.Application.Features.DistributorOrders;
using SAW.Domain.Common;

namespace SAW.API.Controllers;

[ApiController]
[Route("api/orders/{orderId:long}/weight-amendments")]
[Authorize(Roles = "DISTRIBUTOR,WAREHOUSE_MANAGER,ADMINISTRATOR")]
public sealed class WeightAmendmentsController(IWeightAmendmentService service) : ControllerBase
{
    private int Actor => int.TryParse(User.FindFirstValue("account_id") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id > 0 ? id : throw new UnauthorizedAccessException();
    [HttpGet]
    public async Task<IActionResult> List(long orderId, CancellationToken ct) => Ok(ApiResponse<IReadOnlyList<WeightAmendmentInfo>>.Success(await service.ListAsync(orderId, Actor, ct)));
    [HttpPost("{id:long}/respond")]
    [Authorize(Roles = "DISTRIBUTOR")]
    public async Task<IActionResult> Respond(long orderId, long id, WeightAmendmentResponse request, CancellationToken ct)
    {
        await service.RespondAsync(orderId, id, request, Actor, ct);
        return Ok(ApiResponse<IReadOnlyList<WeightAmendmentInfo>>.Success(await service.ListAsync(orderId, Actor, ct)));
    }
    [HttpGet("review")]
    public async Task<IActionResult> Review(long orderId, CancellationToken ct) => Ok(ApiResponse<OrderAdjustmentReview>.Success(await service.ReviewAsync(orderId, Actor, ct)));
    [HttpPost("respond")]
    [Authorize(Roles = "DISTRIBUTOR")]
    public async Task<IActionResult> RespondOrder(long orderId, OrderAdjustmentResponse request, CancellationToken ct)
    {
        await service.RespondOrderAsync(orderId, request, Actor, ct);
        return Ok(ApiResponse<OrderAdjustmentReview>.Success(await service.ReviewAsync(orderId, Actor, ct)));
    }
}
