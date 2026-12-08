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
        var severity = terms.Classify(contract.DeliveryQuantityKg, weight);
        if (!receiving && severity is ("SHORTFALL" or "SEVERE") && report is null)
            throw new ConflictException("Sản lượng ngoài dung sai. Hãy gửi báo cáo sự cố và bằng chứng tại chi tiết hợp đồng trước khi khai báo lô.");
        if (receiving && severity == "SEVERE" && (report?.AcceptRemaining != true || report.PermittedDeliveryKg != weight))
            throw new ConflictException("Sản lượng cân thực tế dưới ngưỡng nghiêm trọng hoặc khác quyết định trước đó. Cần báo cáo và quyết định tiếp nhận riêng của quản lý kho cho đúng khối lượng này.");
        if (report?.AcceptRemaining == false && report.ReviewedAt != null)
            throw new ConflictException("Quản lý kho chưa chấp thuận tiếp nhận phần hàng này. Xem lý do trong báo cáo sự cố và bổ sung/khắc phục.");
        if (receiving && report?.ReviewedAt != null && report.AcceptRemaining == true && report.PermittedDeliveryKg != weight)
            throw new ConflictException("Khối lượng cân thực tế khác lượng đã được quyết định tiếp nhận trong báo cáo. Cần xem xét lại cho đúng khối lượng; không tự mở rộng phạm vi chấp thuận.");
        if (receiving && severity == "SHORTFALL" && report is null)
            throw new ConflictException("Kiểm nhận phát hiện thiếu ngoài dung sai. Cần nhà cung cấp báo cáo sự cố và bằng chứng; báo cáo đang chờ không tự động bị từ chối.");
        if (receiving && report?.WaiveShortfall == true && weight < contract.DeliveryQuantityKg - report.WaivedQuantityKg)
            throw new ConflictException("Khối lượng thực tế thấp hơn lượng đã được chấp thuận khi miễn phần thiếu. Cần xem xét lại nghĩa vụ; không tự miễn thêm.");
    }
}
