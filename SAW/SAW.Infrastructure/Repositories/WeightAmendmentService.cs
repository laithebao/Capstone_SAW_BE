using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;
using SAW.Application.Features.StockAdjustments;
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
    public async Task<OrderAdjustmentReview> ReviewAsync(long orderId, int actor, CancellationToken ct)
    {
        await using var db = new AppDbContext(options, accessor);
        await AccessAsync(db, orderId, actor, false, ct);
        var order = await db.PurchaseOrders.AsNoTracking().SingleAsync(o => o.PurchaseOrderId == orderId, ct);
        var lines = await db.OrderDetails.AsNoTracking().Include(l => l.RequestedProductBatch).Where(l => l.PurchaseOrderId == orderId).OrderBy(l => l.OrderDetailId).ToListAsync(ct);
        var pending = await db.WeightOrderAmendments.AsNoTracking().Where(m => m.OrderDetail.PurchaseOrderId == orderId && m.State == "PENDING_CUSTOMER").ToListAsync(ct);
        var accepted = await db.WeightOrderAmendments.AsNoTracking().Where(m => m.OrderDetail.PurchaseOrderId == orderId && m.State == "ACCEPTED").OrderByDescending(m => m.Id).ToListAsync(ct);
        var view = lines.Select(l => {
            var change = pending.SingleOrDefault(m => m.OrderDetailId == l.OrderDetailId);
            return new OrderAdjustmentLine(l.OrderDetailId, l.RequestedProductBatch?.ProductName ?? "Nông sản", l.OriginalAgreedWeightKg ?? l.RequestedWeightKg,
                l.IsCancelled ? 0 : change?.FulfillableWeightKg ?? accepted.FirstOrDefault(m => m.OrderDetailId == l.OrderDetailId)?.FulfillableWeightKg ?? (l.ApprovedWeightKg > 0 ? l.ApprovedWeightKg : l.RequestedWeightKg),
                l.AgreedPricePer100Kg ?? 0, l.IsCancelled ? 0 : change?.ProposedLineTotal ?? l.UnitPrice, l.IsCancelled,
                l.CancellationReason ?? change?.Reason, change?.Id);
        }).ToList();
        return new(order.AdjustmentVersion, order.OrderStatus != "CANCELLED" && (order.AdjustmentVersion != order.ConfirmedAdjustmentVersion || pending.Count > 0),
            order.OrderStatus, view.Sum(l => l.LineTotal) + lines.Where(l => !l.IsCancelled).Sum(l => l.TaxAmount), view);
    }

    // Compatibility: a single old proposal can still be answered, but a multi-line change requires the grouped review.
    public async Task RespondAsync(long orderId, long amendmentId, WeightAmendmentResponse request, int actor, CancellationToken ct)
    {
        if (request.Decision is not ("ACCEPT" or "DECLINE")) throw new BadRequestException("Phản hồi không hợp lệ.");
        var rows = await ListAsync(orderId, actor, ct);
        var proposal = rows.SingleOrDefault(m => m.Id == amendmentId) ?? throw new NotFoundException("Không tìm thấy đề xuất.");
        if (proposal.FulfillableWeightKg != request.ExpectedWeightKg) throw new ConflictException("Đề xuất đã thay đổi.");
        await using (var replayDb = new AppDbContext(options, accessor)) {
            var receipt = await replayDb.AuditLogs.AsNoTracking().SingleOrDefaultAsync(a => a.ActionType == "RESPOND_ORDER_ADJUSTMENT" && a.Description == request.RequestId.ToString(), ct);
            if (receipt != null) {
                var data = JsonSerializer.Deserialize<GroupResponseReceipt>(receipt.NewDataJson!);
                var response = data?.Request;
                if (receipt.AccountId != actor || data?.OrderId != orderId || response == null || response.CancelOrder
                    || response.Reason != request.Reason || response.Lines.SingleOrDefault(l => l.LineId == proposal.OrderDetailId)?.Decision != (request.Decision == "ACCEPT" ? "KEEP" : "REMOVE"))
                    throw new ConflictException("Mã thao tác đã được dùng với nội dung khác.");
                return;
            }
        }
        var view = await ReviewAsync(orderId, actor, ct);
        if (view.Lines.Count != 1 || rows.Count(m => m.State == "PENDING_CUSTOMER") != 1 || proposal.State != "PENDING_CUSTOMER")
            throw new ConflictException("Vui lòng xem và xác nhận tất cả thay đổi của đơn một lần.");
        await RespondOrderAsync(orderId, new(request.RequestId, view.Version, false, view.Lines.Where(l => !l.IsCancelled)
            .Select(l => new OrderAdjustmentChoice(l.LineId, l.LineId == proposal.OrderDetailId && request.Decision == "DECLINE" ? "REMOVE" : "KEEP")).ToList(), request.Reason), actor, ct);
    }

    public async Task RespondOrderAsync(long orderId, OrderAdjustmentResponse request, int actor, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.ExpectedVersion < 0 || request.Lines == null || request.Lines.Count > 100
            || request.Lines.Any(l => l.Decision is not ("KEEP" or "REMOVE")) || request.Lines.Select(l => l.LineId).Distinct().Count() != request.Lines.Count
            || request.Reason?.Length > 1000 || (request.CancelOrder || request.Lines.Any(l => l.Decision == "REMOVE")) && string.IsNullOrWhiteSpace(request.Reason))
            throw new BadRequestException("Kiểm tra lựa chọn và lý do điều chỉnh đơn.");
        await WarehouseOperationTransaction.ExecuteAsync(options, accessor, actor, async db => {
            await AccessAsync(db, orderId, actor, true, ct);
            var marker = request.RequestId.ToString();
            var payload = JsonSerializer.Serialize(new { orderId, request.ExpectedVersion, request.CancelOrder, Lines = request.Lines.OrderBy(l => l.LineId), request.Reason });
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
            var receipt = await db.AuditLogs.AsNoTracking().SingleOrDefaultAsync(a => a.ActionType == "RESPOND_ORDER_ADJUSTMENT" && a.Description == marker, ct);
            if (receipt != null) {
                if (receipt.AccountId != actor || JsonSerializer.Deserialize<GroupResponseReceipt>(receipt.NewDataJson!)?.PayloadHash != hash) throw new ConflictException("Mã thao tác đã dùng với dữ liệu khác.");
                return true;
            }
            var order = await db.PurchaseOrders.SingleAsync(o => o.PurchaseOrderId == orderId, ct);
            if (order.OrderStatus is "CANCELLED" or "REJECTED" || await db.GoodsIssues.AnyAsync(g => g.PurchaseOrderId == orderId && g.IssueStatus == "COMMITTED", ct))
                throw new ConflictException("Đơn đã kết thúc hoặc đã xuất kho.");
            var pending = await db.WeightOrderAmendments.Include(m => m.OrderDetail).Where(m => m.OrderDetail.PurchaseOrderId == orderId && m.State == "PENDING_CUSTOMER").ToListAsync(ct);
            if (request.ExpectedVersion != order.AdjustmentVersion || pending.Count == 0 && order.AdjustmentVersion == order.ConfirmedAdjustmentVersion)
                throw new ConflictException("Điều chỉnh đã thay đổi hoặc đã được xác nhận; vui lòng tải lại.");
            if (await db.StockAdjustments.AnyAsync(a => a.ScopeType == "ORDER" && a.AdjustmentStatus == "PENDING" && db.OrderDetails.Any(l => l.OrderDetailId == a.ScopeOrderDetailId && l.PurchaseOrderId == orderId), ct))
                throw new ConflictException("Kho đang có báo cáo mới chưa duyệt; chờ kết quả trước khi xác nhận.");
            var lines = await db.OrderDetails.Where(l => l.PurchaseOrderId == orderId && !l.IsCancelled).ToListAsync(ct);
            if (request.Lines.Any(choice => !lines.Any(line => line.OrderDetailId == choice.LineId))) throw new ConflictException("Lựa chọn không thuộc các dòng còn lại của đơn.");
            if (!request.CancelOrder && !lines.Select(l => l.OrderDetailId).Order().SequenceEqual(request.Lines.Select(l => l.LineId).Order()))
                throw new ConflictException("Cần xác nhận đầy đủ các dòng còn lại của đơn.");
            var adjustmentId = pending.FirstOrDefault()?.StockAdjustmentId ?? await db.WeightOrderAmendments.Where(m => m.OrderDetail.PurchaseOrderId == orderId).MaxAsync(m => m.StockAdjustmentId, ct);
            foreach (var line in lines) {
                var remove = request.CancelOrder || request.Lines.Single(l => l.LineId == line.OrderDetailId).Decision == "REMOVE";
                var proposal = pending.SingleOrDefault(m => m.OrderDetailId == line.OrderDetailId);
                if (proposal != null) {
                    proposal.State = remove ? "DECLINED" : "ACCEPTED"; proposal.RespondedAt = DateTime.UtcNow;
                    proposal.RespondedByAccountId = actor; proposal.ResponseReason = request.Reason?.Trim();
                    if (!remove) {
                        var held = await db.InventoryReservations.Where(r => r.OrderDetailId == line.OrderDetailId && r.ReleasedAt == null && (r.ReservationStatus == "RESERVED" || r.ReservationStatus == "PARTIALLY_PICKED" || r.ReservationStatus == "PICKED")).SumAsync(r => (decimal?)r.ReservedQuantity, ct) ?? 0;
                        if (held != proposal.FulfillableWeightKg || !WeightLossPricing.ValidAmount(proposal.ProposedLineTotal))
                            throw new ConflictException("Phần giữ hàng không còn khớp đề xuất đã xem.");
                        await db.SaveChangesAsync(ct); // Persist immutable acceptance before the SQL price guard observes the line update.
                        if (order.ApprovedAt != null) { line.ApprovedQuantity = held; line.ApprovedWeightKg = held; }
                        line.UnitPrice = proposal.ProposedLineTotal;
                    }
                }
                if (remove) await WeightOrderWorkflow.CancelLineAsync(db, line, adjustmentId, actor, "Khách bỏ dòng hàng sau điều chỉnh. " + request.Reason?.Trim(), ct);
            }
            await WeightOrderWorkflow.RecalculateAsync(db, order, ct);
            if (request.CancelOrder || !lines.Any(l => !l.IsCancelled))
                await WeightOrderWorkflow.CancelAsync(db, orderId, adjustmentId, actor, "Khách xác nhận hủy các dòng còn lại. " + request.Reason?.Trim(), ct);
            await WeightOrderWorkflow.RefreshProcessingStateAsync(db, order, ct);
            order.ConfirmedAdjustmentVersion = order.AdjustmentVersion;
            await WeightOrderWorkflow.NotifyAsync(db, orderId, $"WEIGHT:RESPONSE:{request.RequestId}", "Đã ghi nhận xác nhận điều chỉnh đơn",
                "Đã cập nhật các dòng hàng và tổng tiền theo lựa chọn. Các bên đối soát thanh toán bên ngoài hệ thống.", ct);
            db.AuditLogs.Add(new AuditLog { AccountId = actor, EntityName = "PURCHASE_ORDER", EntityId = orderId.ToString(), ActionType = "RESPOND_ORDER_ADJUSTMENT", Description = marker, NewDataJson = JsonSerializer.Serialize(new GroupResponseReceipt(hash, orderId, request)), CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync(ct); return true;
        }, ct);
    }
    private sealed record GroupResponseReceipt(string PayloadHash, long OrderId, OrderAdjustmentResponse Request);
}
