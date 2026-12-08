using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.Picking;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.Repositories;

internal static class WeightOrderWorkflow
{
    internal static async Task CancelLineAsync(AppDbContext db, OrderDetail line, long adjustmentId, int actor, string reason, CancellationToken ct)
    {
        if (line.IsCancelled) return;
        var holds = await db.InventoryReservations.Where(r => r.OrderDetailId == line.OrderDetailId && r.ReleasedAt == null
            && PickingRules.ActiveReservations.Contains(r.ReservationStatus)).ToListAsync(ct);
        foreach (var hold in holds) {
            hold.PickingHistoryBaselineId = await db.PickingHistories.Where(h => h.InventoryReservationId == hold.InventoryReservationId)
                .MaxAsync(h => (long?)h.PickingHistoryId, ct) ?? hold.PickingHistoryBaselineId;
            hold.PickedQuantity = 0; hold.ReservationStatus = "RELEASED"; hold.ReleasedAt = DateTime.UtcNow;
        }
        line.IsCancelled = true; line.CancelledAt = DateTime.UtcNow; line.CancellationReason = reason.Length > 1000 ? reason[..1000] : reason;
        await InvalidateDraftsAsync(db, line.PurchaseOrderId, adjustmentId, actor, reason, ct);
    }

    internal static async Task RecalculateAsync(AppDbContext db, PurchaseOrder order, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        var lines = await db.OrderDetails.Where(l => l.PurchaseOrderId == order.PurchaseOrderId && !l.IsCancelled).ToListAsync(ct);
        order.SubtotalAmount = lines.Sum(l => l.AgreedPricePer100Kg != null ? l.UnitPrice : l.RequestedQuantity * l.UnitPrice);
        order.TaxAmount = lines.Sum(l => l.TaxAmount); order.TotalAmount = order.SubtotalAmount + order.TaxAmount;
        order.UpdatedAt = DateTime.UtcNow;
    }

    internal static async Task RefreshProcessingStateAsync(AppDbContext db, PurchaseOrder order, CancellationToken ct)
    {
        if (order.ApprovedAt == null || order.OrderStatus == "CANCELLED") return;
        var lines = await db.OrderDetails.AsNoTracking().Where(l => l.PurchaseOrderId == order.PurchaseOrderId && !l.IsCancelled)
            .Select(l => new { l.ApprovedWeightKg, Reserved = l.InventoryReservations.Where(r => r.ReleasedAt == null && PickingRules.ActiveReservations.Contains(r.ReservationStatus)).Sum(r => (decimal?)r.ReservedQuantity) ?? 0,
                Picked = l.InventoryReservations.Where(r => r.ReleasedAt == null && PickingRules.ActiveReservations.Contains(r.ReservationStatus)).Sum(r => (decimal?)r.PickedQuantity) ?? 0 }).ToListAsync(ct);
        if (lines.Count == 0) return;
        order.OrderStatus = lines.Any(l => l.Reserved != l.ApprovedWeightKg || l.ApprovedWeightKg <= 0) ? "APPROVED"
            : lines.All(l => l.Picked == l.Reserved) ? "PICKED" : lines.Any(l => l.Picked > 0) ? "PARTIALLY_PICKED" : "RESERVED";
    }
    internal static async Task NotifyAsync(AppDbContext db, long orderId, string key, string title, string message, CancellationToken ct)
    {
        var account = await db.PurchaseOrders.Where(o => o.PurchaseOrderId == orderId).Select(o => o.Distributor.AccountId).SingleAsync(ct);
        db.Notifications.Add(new Notification { AccountId = account, NotificationType = "WEIGHT_ORDER", Priority = "HIGH", Title = title,
            Message = message, RelatedEntityType = "PURCHASE_ORDER", RelatedEntityId = orderId.ToString(), CreatedAt = DateTime.UtcNow });
        await db.QueueBusinessEmailAsync(account, key, title, message, ct);
    }

    internal static async Task InvalidateDraftsAsync(AppDbContext db, long orderId, long adjustmentId, int actor, string reason, CancellationToken ct)
    {
        var ids = await db.GoodsIssues.Where(g => g.PurchaseOrderId == orderId && g.IssueStatus == "DRAFT"
            && !db.GoodsIssueInvalidations.Any(i => i.GoodsIssueId == g.GoodsIssueId)).Select(g => g.GoodsIssueId).ToListAsync(ct);
        foreach (var id in ids) db.GoodsIssueInvalidations.Add(new GoodsIssueInvalidation { GoodsIssueId = id,
            StockAdjustmentId = adjustmentId, AccountId = actor, InvalidatedAt = DateTime.UtcNow, Reason = reason });
    }

    internal static async Task CancelAsync(AppDbContext db, long orderId, long adjustmentId, int actor, string reason, CancellationToken ct)
    {
        var order = await db.PurchaseOrders.SingleAsync(o => o.PurchaseOrderId == orderId, ct);
        if (order.OrderStatus == "CANCELLED") return;
        if (await db.GoodsIssues.AnyAsync(g => g.PurchaseOrderId == orderId && g.IssueStatus == "COMMITTED", ct))
            throw new ConflictException("Không được hủy nghĩa vụ đã xuất kho.");
        var holds = await db.InventoryReservations.Where(r => r.OrderDetail.PurchaseOrderId == orderId
            && PickingRules.ActiveReservations.Contains(r.ReservationStatus)).ToListAsync(ct);
        foreach (var hold in holds)
        {
            hold.PickingHistoryBaselineId = await db.PickingHistories.Where(h => h.InventoryReservationId == hold.InventoryReservationId)
                .MaxAsync(h => (long?)h.PickingHistoryId, ct) ?? hold.PickingHistoryBaselineId;
            hold.PickedQuantity = 0; hold.ReservationStatus = "RELEASED"; hold.ReleasedAt = DateTime.UtcNow;
        }
        await InvalidateDraftsAsync(db, orderId, adjustmentId, actor, reason, ct);
        foreach (var pending in await db.WeightOrderAmendments.Where(m => m.OrderDetail.PurchaseOrderId == orderId && m.State == "PENDING_CUSTOMER").ToListAsync(ct))
        { if (pending.State != "PENDING_CUSTOMER") continue; pending.State = "SUPERSEDED"; pending.RespondedAt = DateTime.UtcNow; pending.ResponseReason = reason; }
        order.OrderStatus = "CANCELLED"; order.CancellationReason = reason.Length > 1000 ? reason[..1000] : reason; order.UpdatedAt = DateTime.UtcNow;
        await NotifyAsync(db, orderId, $"WEIGHT:CANCEL:{orderId}:{adjustmentId}", "SAW xin lỗi — đơn hàng không thể tiếp tục", reason, ct);
    }
}
