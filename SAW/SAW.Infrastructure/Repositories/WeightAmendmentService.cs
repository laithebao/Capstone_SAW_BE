using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.Repositories;

public sealed class WeightAmendmentService(DbContextOptions<AppDbContext> options, IHttpContextAccessor accessor) : IWeightAmendmentService
{
    private static async Task AccessAsync(AppDbContext db, long orderId, int actor, bool write, CancellationToken ct)
    {
        var role = await db.Accounts.Where(a => a.AccountId == actor && a.AccountStatus == "ACTIVE" && a.Role.IsActive)
            .Select(a => a.Role.RoleCode).SingleOrDefaultAsync(ct);
        if (role == "DISTRIBUTOR" && await db.PurchaseOrders.AnyAsync(o => o.PurchaseOrderId == orderId && o.Distributor.AccountId == actor, ct)) return;
        if (!write && role is "WAREHOUSE_MANAGER" or "ADMINISTRATOR" && await db.PurchaseOrders.AnyAsync(o => o.PurchaseOrderId == orderId, ct)) return;
        throw new NotFoundException("Không tìm thấy đơn hàng thuộc quyền truy cập.");
    }
    public async Task<IReadOnlyList<WeightAmendmentInfo>> ListAsync(long orderId, int actor, CancellationToken ct)
    {
        await using var db = new AppDbContext(options, accessor);
        await AccessAsync(db, orderId, actor, false, ct);
        var rows = await db.WeightOrderAmendments.AsNoTracking().Include(m => m.OrderDetail).ThenInclude(l => l.RequestedProductBatch)
            .Where(m => m.OrderDetail.PurchaseOrderId == orderId).OrderByDescending(m => m.Id).ToListAsync(ct);
        return rows.Select(m => new WeightAmendmentInfo(m.Id, m.StockAdjustmentId, m.OrderDetailId, m.OrderDetail.RequestedProductBatch?.ProductName ?? "Nông sản",
            m.OriginalAgreedWeightKg, m.PreviousWeightKg, m.FulfillableWeightKg, m.AgreedPricePer100Kg, m.PreviousLineTotal, m.ProposedLineTotal,
            WeightPurchasePolicy.LossPercent(m.OriginalAgreedWeightKg, m.FulfillableWeightKg), m.State, m.Reason, m.CreatedAt, m.RespondedAt, m.ResponseReason)).ToList();
    }
    public async Task RespondAsync(long orderId, long amendmentId, WeightAmendmentResponse request, int actor, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.Decision is not ("ACCEPT" or "DECLINE") || request.Reason?.Length > 1000
            || request.Decision == "DECLINE" && string.IsNullOrWhiteSpace(request.Reason)) throw new BadRequestException("Phản hồi hoặc lý do chưa hợp lệ.");
        await WarehouseOperationTransaction.ExecuteAsync(options, accessor, actor, async db => {
            await AccessAsync(db, orderId, actor, true, ct);
            var key = "weight-response:" + request.RequestId;
            var gate = await db.Database.SqlQuery<int>($"DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource={key},@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r AS Value;").ToListAsync(ct);
            if (gate.Single() < 0) throw new ConflictException("Phản hồi đang được xử lý.");
            var marker = request.RequestId.ToString();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { orderId, amendmentId, request }))));
            var receipt = await db.AuditLogs.AsNoTracking().Where(a => a.ActionType == "RESPOND_WEIGHT_AMENDMENT" && a.Description == marker).SingleOrDefaultAsync(ct);
            if (receipt != null) {
                if (receipt.AccountId != actor || receipt.NewDataJson != JsonSerializer.Serialize(new { PayloadHash = hash })) throw new ConflictException("Mã thao tác đã dùng với dữ liệu khác.");
                return true;
            }
            var proposal = await db.WeightOrderAmendments.Include(m => m.OrderDetail).ThenInclude(l => l.PurchaseOrder)
                .SingleOrDefaultAsync(m => m.Id == amendmentId && m.OrderDetail.PurchaseOrderId == orderId, ct) ?? throw new NotFoundException("Không tìm thấy đề xuất.");
            if (proposal.State != "PENDING_CUSTOMER" || proposal.FulfillableWeightKg != request.ExpectedWeightKg)
                throw new ConflictException("Đề xuất đã đổi hoặc đã được phản hồi. Vui lòng tải lại.");
            var line = proposal.OrderDetail; var order = line.PurchaseOrder;
            if (order.OrderStatus is "CANCELLED" or "REJECTED" || await db.GoodsIssues.AnyAsync(g => g.PurchaseOrderId == orderId && g.IssueStatus == "COMMITTED", ct))
                throw new ConflictException("Đơn đã kết thúc hoặc đã xuất kho; đề xuất không còn hiệu lực.");
            proposal.State = request.Decision == "ACCEPT" ? "ACCEPTED" : "DECLINED";
            proposal.RespondedAt = DateTime.UtcNow; proposal.RespondedByAccountId = actor; proposal.ResponseReason = request.Reason?.Trim();
            if (request.Decision == "DECLINE")
                await WeightOrderWorkflow.CancelAsync(db, orderId, proposal.StockAdjustmentId, actor, "Khách từ chối điều chỉnh sau hao hụt. Toàn đơn chưa xuất được hủy theo chính sách đã xác nhận. " + request.Reason?.Trim(), ct);
            else {
                var held = await db.InventoryReservations.Where(r => r.OrderDetailId == line.OrderDetailId && r.ReleasedAt == null
                    && (r.ReservationStatus == "RESERVED" || r.ReservationStatus == "PARTIALLY_PICKED" || r.ReservationStatus == "PICKED"))
                    .SumAsync(r => (decimal?)r.ReservedQuantity, ct) ?? 0;
                if (held != proposal.FulfillableWeightKg || proposal.ProposedLineTotal != WeightPurchasePolicy.Total(held, proposal.AgreedPricePer100Kg))
                    throw new ConflictException("Phần giữ hàng không còn khớp đề xuất đã xem.");
                await db.SaveChangesAsync(ct); // Immutable customer acceptance must exist before the SQL line-price guard sees the update.
                if (order.ApprovedAt != null) { line.ApprovedWeightKg = held; line.ApprovedQuantity = held; }
                line.UnitPrice = proposal.ProposedLineTotal;
                await db.SaveChangesAsync(ct);
                order.SubtotalAmount = await db.OrderDetails.Where(l => l.PurchaseOrderId == orderId).SumAsync(l => l.UnitPrice, ct);
                order.TotalAmount = order.SubtotalAmount + order.TaxAmount; order.UpdatedAt = DateTime.UtcNow;
                await WeightOrderWorkflow.NotifyAsync(db, orderId, $"WEIGHT:ACCEPT:{amendmentId}", "Đã ghi nhận đồng ý điều chỉnh khối lượng", "Giữ nguyên đơn giá đã thỏa thuận; chỉ cập nhật khối lượng và thành tiền. Thanh toán được đối soát bên ngoài hệ thống.", ct);
            }
            db.AuditLogs.Add(new AuditLog { AccountId = actor, EntityName = "WEIGHT_ORDER_AMENDMENT", EntityId = amendmentId.ToString(),
                ActionType = "RESPOND_WEIGHT_AMENDMENT", Description = marker, NewDataJson = JsonSerializer.Serialize(new { PayloadHash = hash }), CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync(ct); return true;
        }, ct);
    }
}
