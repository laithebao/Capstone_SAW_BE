using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.SupplyContracts;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.Contracts;

internal static class ProcurementFulfillment
{
    internal static async Task ValidateAsync(AppDbContext db, ProductBatch batch, decimal weight, bool receiving, CancellationToken ct)
    {
        if (batch.SupplyContractId is not { } id) return;
        var contract = await db.SupplyContracts.FromSqlInterpolated($"SELECT * FROM SUPPLY_CONTRACT WITH (UPDLOCK,HOLDLOCK) WHERE SupplyContractID={id}").SingleAsync(ct);
        if (contract.ContractMode != "PREHARVEST_V2") return;
        if (contract.ContractStatus is not ("APPROVED" or "CANCELLATION_REJECTED")) throw new ConflictException("Hợp đồng chưa có hiệu lực thực hiện.");
        var terms = JsonSerializer.Deserialize<ProcurementTerms>(contract.ProcurementTermsJson!)!;
        if (await db.ProductBatches.AnyAsync(b => b.SupplyContractId == id && b.ProductBatchId != batch.ProductBatchId
            && b.BatchStatus != "CANCELLED" && b.BatchStatus != "REJECTED" && b.BatchStatus != "DELETED", ct))
            throw new ConflictException("Hợp đồng thu mua một lần đã có lô đang thực hiện hoặc đã nghiệm thu. Bao/thùng là bao bì của một lô, không khai báo thành nhiều lô.");
        if (terms.GrowingAreaId is { } area && batch.GrowingAreaId != area) throw new ConflictException("Vùng trồng không khớp hợp đồng.");
        if (weight > contract.DeliveryQuantityKg) throw new ConflictException("Phần vượt cam kết cần thỏa thuận sửa đổi được hai bên xác nhận.");
        var report = await db.ContractIssueRequests.AsNoTracking().Where(r => r.SupplyContractId == id)
            .OrderByDescending(r => r.Id).FirstOrDefaultAsync(ct);
        if (report?.State == "APPROVED" && report.PermittedDeliveryKg is { } approvedQuantity && approvedQuantity != weight)
            throw new ConflictException($"Sản lượng phải khớp {approvedQuantity:0.###} kg đã được duyệt. Nếu sản lượng thực tế thay đổi, hãy cập nhật bằng chứng trước khi chuyển kiểm định chất lượng.");
        var severity = terms.Classify(contract.DeliveryQuantityKg, weight);
        if (severity is "SHORTFALL" or "SEVERE")
        {
            if (report?.State != "APPROVED" || report.AcceptRemaining != true || report.PermittedDeliveryKg is not > 0
                || !await db.ContractIssueEvidence.AnyAsync(e => e.ContractIssueRequestId == report.Id, ct))
                throw new ConflictException("Sản lượng thiếu ngoài dung sai. Bằng chứng phải được quản lý kho chấp thuận trước khi gửi lô; báo cáo đang chờ hoặc bị từ chối chưa cho phép giao hàng.");
        }
    }
}
