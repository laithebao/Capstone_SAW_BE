using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAW.Application.Exceptions;
using SAW.Application.Features.SupplyContracts;
using SAW.Domain.Common;
using SAW.Infrastructure.Contracts;

namespace SAW.API.Controllers;

[ApiController, Route("api/supply-contracts/{id:long}/issues"), Authorize(Roles = "SUPPLIER,WAREHOUSE_MANAGER,ADMINISTRATOR")]
public sealed class ContractIssuesController(ContractIssueService issues) : ControllerBase
{
    private int Actor => int.TryParse(User.FindFirstValue("account_id") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id > 0 ? id : throw new UnauthorizedAccessException();
    private string Role => User.FindFirstValue(ClaimTypes.Role) ?? "";

    [HttpGet]
    public async Task<IActionResult> List(long id, CancellationToken ct) =>
        Ok(ApiResponse<IReadOnlyList<ContractIssueInfo>>.Success(await issues.ListAsync(id, Actor, Role, ct)));

    [HttpPost, Authorize(Roles = "SUPPLIER"), RequestSizeLimit(130 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 130 * 1024 * 1024)]
    public async Task<IActionResult> Submit(long id, [FromForm] string payload, [FromForm] List<IFormFile> files, CancellationToken ct)
    {
        ContractIssueSubmission request;
        try { request = JsonSerializer.Deserialize<ContractIssueSubmission>(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new JsonException(); }
        catch (JsonException) { throw new BadRequestException("Nội dung báo cáo không hợp lệ."); }
        if (files.Count is < 1 or > ContractIssueService.MaxFiles || files.Any(f => f.Length <= 0 || f.Length > ContractIssueService.MaxFileBytes))
            throw new BadRequestException("Chọn từ 1 đến 6 bằng chứng, tối đa 20 MB/file.");
        var uploads = new List<ContractEvidenceUpload>();
        foreach (var file in files)
        {
            using var memory = new MemoryStream(); await file.CopyToAsync(memory, ct);
            uploads.Add(new(file.FileName, file.ContentType, memory.ToArray()));
        }
        var requestId = await issues.SubmitAsync(id, Actor, request, uploads, ct);
        return Ok(ApiResponse<object>.Success(new { id = requestId }, "Đã gửi báo cáo sự cố."));
    }

    [HttpPost("{requestId:long}/review"), Authorize(Roles = "WAREHOUSE_MANAGER")]
    public async Task<IActionResult> Review(long id, long requestId, ContractIssueReview request, CancellationToken ct)
    {
        await issues.ReviewAsync(id, requestId, Actor, request, ct);
        return Ok(ApiResponse<IReadOnlyList<ContractIssueInfo>>.Success(await issues.ListAsync(id, Actor, Role, ct), "Đã lưu kết quả xem xét."));
    }

    [HttpGet("evidence/{fileId:guid}")]
    public async Task<IActionResult> Evidence(long id, Guid fileId, CancellationToken ct)
    {
        var file = await issues.FileAsync(id, fileId, Actor, Role, ct);
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Cache-Control"] = "private, no-store";
        Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'";
        return PhysicalFile(file.Path, file.ContentType, file.FileName, enableRangeProcessing: true);
    }
}
