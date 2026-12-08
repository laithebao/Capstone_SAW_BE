using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAW.Application.Features.SupplyContracts;
using SAW.Domain.Common;
using SAW.Infrastructure.Contracts;

namespace SAW.API.Controllers;

[ApiController, Route("api/supply-contracts/{id:long}/consent"), Authorize(Roles = "WAREHOUSE_MANAGER,SUPPLIER")]
public sealed class ContractConsentController(ContractConsentService consent, ISupplyContractService contracts) : ControllerBase
{
    private int Actor => int.TryParse(User.FindFirstValue("account_id") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id > 0 ? id : throw new UnauthorizedAccessException();
    private string Role => User.FindFirstValue(ClaimTypes.Role) ?? "";
    [HttpPost("verify-email")]
    public async Task<IActionResult> VerifyEmail(long id, CancellationToken ct)
    {
        await consent.SendEmailVerificationAsync(id, Actor, Role, ct);
        return Ok(ApiResponse<object>.Success(new { }, "Đã gửi liên kết xác thực tới email hiện tại. Mở liên kết rồi quay lại hợp đồng để xác nhận OTP."));
    }
    [HttpPost("send")]
    public async Task<IActionResult> Send(long id, ContractOtpSendRequest request, CancellationToken ct) =>
        Ok(ApiResponse<ContractOtpReceipt>.Success(await consent.SendAsync(id, Actor, Role, request, ct)));
    [HttpPost("verify")]
    public async Task<IActionResult> Verify(long id, ContractOtpVerifyRequest request, CancellationToken ct)
    {
        await consent.VerifyAsync(id, Actor, Role, request, ct);
        return Ok(ApiResponse<SupplyContractDetail>.Success(await contracts.GetAsync(Actor, Role, id, ct), "Đã xác nhận điện tử hợp đồng."));
    }
}
