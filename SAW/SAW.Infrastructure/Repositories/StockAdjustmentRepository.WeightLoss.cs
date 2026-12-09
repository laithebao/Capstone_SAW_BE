using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;
using SAW.Application.Features.Picking;
using SAW.Application.Features.StockAdjustments;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.Repositories;

public sealed partial class StockAdjustmentRepository
{
    private static readonly string[] UnissuedWeightStates = ["PENDING", "APPROVED", "RESERVED", "PARTIALLY_PICKED", "PICKED", "PREPARED"];
    private sealed record WeightLossPlan(List<OrderDetail> Lines, IReadOnlyList<LossAllocation> Allocations, List<WeightLossImpact> Impacts);
    private static Task<bool> UsesWeightPolicyAsync(AppDbContext db, long batchId, CancellationToken ct) =>
        db.BatchSaleOffers.AnyAsync(o => o.ProductBatchId == batchId && o.PricingMode == WeightPurchasePolicy.Version, ct);

    private static async Task<WeightLossPlan> WeightPlanAsync(AppDbContext db, StockAdjustment adjustment, List<Inventory> stocks, CancellationToken ct)
    {
        var batchId = stocks.First().ProductBatchId;
        var lines = await db.OrderDetails.Include(l => l.PurchaseOrder).Include(l => l.InventoryReservations)
            .Where(l => !l.IsCancelled && (adjustment.ScopeType != "ORDER" || l.OrderDetailId == adjustment.ScopeOrderDetailId) && l.RequestedProductBatchId == batchId && l.PurchaseOrder.PurchasingPolicy == WeightPurchasePolicy.Version
                && UnissuedWeightStates.Contains(l.PurchaseOrder.OrderStatus)).ToListAsync(ct);
        if (await db.GoodsIssues.AnyAsync(g => lines.Select(l => l.PurchaseOrderId).Contains(g.PurchaseOrderId) && g.IssueStatus == "COMMITTED", ct))
            throw new ConflictException("Đơn đã xuất kho phải được rà soát riêng; không được hủy nghĩa vụ đã giao.");
        var obligations = new List<LossObligation>();
        var currentAmounts = new Dictionary<long, decimal>();
        foreach (var line in lines)
        {
            var pending = await db.WeightOrderAmendments.Where(a => a.OrderDetailId == line.OrderDetailId && a.State == "PENDING_CUSTOMER")
                .OrderByDescending(a => a.Id).FirstOrDefaultAsync(ct);
            var accepted = await db.WeightOrderAmendments.Where(a => a.OrderDetailId == line.OrderDetailId && a.State == "ACCEPTED")
                .OrderByDescending(a => a.Id).Select(a => (decimal?)a.FulfillableWeightKg).FirstOrDefaultAsync(ct);
            currentAmounts[line.OrderDetailId] = pending?.ProposedLineTotal ?? line.UnitPrice;
            var target = pending?.FulfillableWeightKg ?? accepted ?? (line.ApprovedWeightKg > 0 ? line.ApprovedWeightKg : line.RequestedWeightKg);
            obligations.Add(new(line.PurchaseOrderId, line.OrderDetailId, line.PurchaseOrder.CreatedAt,
                line.OriginalAgreedWeightKg ?? line.RequestedWeightKg, target,
                line.InventoryReservations.Where(r => r.ReleasedAt == null && PickingRules.ActiveReservations.Contains(r.ReservationStatus))
                    .Select(r => new LossHold(r.InventoryId, r.ReservedQuantity)).ToList()));
        }
        var physical = stocks.Select(s => new LossStock(s.InventoryId, adjustment.RequestKind == "DISPOSAL" ? 0
            : s.InventoryId == adjustment.InventoryId ? adjustment.ActualQuantity - s.QuarantinedQuantity : s.QuantityOnHand - s.QuarantinedQuantity)).ToList();
        IReadOnlyList<LossAllocation> allocation;
        if (adjustment.ScopeType == "ORDER") {
            var own = obligations.Single(); var good = own.CurrentKg - (adjustment.SystemQuantity - adjustment.ActualQuantity);
            if (good < 0) throw new ConflictException("Khối lượng đơn đã thay đổi; cần kiểm đếm lại.");
            var cancel = WeightPurchasePolicy.MustCancel(own.OriginalKg, good);
            allocation = [new(own.OrderId, own.LineId, good, cancel, cancel ? [] : own.Holds.Select(h => h.InventoryId == adjustment.InventoryId
                ? h with { WeightKg = h.WeightKg - (adjustment.SystemQuantity - adjustment.ActualQuantity) } : h).Where(h => h.WeightKg > 0).ToList())];
        } else allocation = WeightLossAllocation.Allocate(physical, obligations);
        var impacts = allocation.Select(a => {
            var line = lines.Single(l => l.OrderDetailId == a.LineId);
            var obligation = obligations.Single(o => o.LineId == a.LineId);
            var rate = line.AgreedPricePer100Kg ?? throw new ConflictException("Đơn theo kg thiếu giá đã thỏa thuận.");
            return new WeightLossImpact(a.OrderId, a.LineId, line.PurchaseOrder.OrderCode, line.PurchaseOrder.OrderStatus,
                obligation.OriginalKg, obligation.CurrentKg, a.FulfillableKg, WeightPurchasePolicy.LossPercent(obligation.OriginalKg, a.FulfillableKg),
                rate, currentAmounts[line.OrderDetailId], !a.CancelLine && a.FulfillableKg == obligation.CurrentKg ? currentAmounts[line.OrderDetailId] : 0,
                a.CancelLine ? "CANCEL_LINE" : a.FulfillableKg < obligation.CurrentKg ? "PROPOSE" : "NO_CHANGE") { RequiresManagerPrice = !a.CancelLine && a.FulfillableKg < obligation.CurrentKg };
        }).ToList();
        var orderIds = lines.Select(l => l.PurchaseOrderId).Distinct().ToList();
        var orderAmounts = await db.OrderDetails.AsNoTracking().Where(l => orderIds.Contains(l.PurchaseOrderId) && !l.IsCancelled)
            .Select(l => new { l.PurchaseOrderId, l.OrderDetailId, l.UnitPrice, l.TaxAmount,
                PendingAmount = db.WeightOrderAmendments.Where(m => m.OrderDetailId == l.OrderDetailId && m.State == "PENDING_CUSTOMER")
                    .OrderByDescending(m => m.Id).Select(m => (decimal?)m.ProposedLineTotal).FirstOrDefault() }).ToListAsync(ct);
        impacts = impacts.Select(impact => impact with {
            PreviousOrderTotal = lines.First(l => l.PurchaseOrderId == impact.OrderId).PurchaseOrder.TotalAmount,
            ProposedOrderTotal = orderAmounts.Where(l => l.PurchaseOrderId == impact.OrderId).Sum(l =>
                    (impacts.FirstOrDefault(i => i.LineId == l.OrderDetailId) is { } change ? change.Action == "CANCEL_LINE" ? 0 : change.ProposedLineTotal + l.TaxAmount : (l.PendingAmount ?? l.UnitPrice) + l.TaxAmount))
        }).ToList();
        return new(lines, allocation, impacts);
    }

    private static async Task ApplyWeightLossAsync(AppDbContext db, StockAdjustment a, ProductBatch batch,
        List<Inventory> stocks, StockAdjustmentResolution? resolution, IReadOnlyList<AdjustmentLinePrice> prices, int actor, CancellationToken ct)
    {
        var plan = await WeightPlanAsync(db, a, stocks, ct);
        plan = plan with { Impacts = WeightLossPricing.Apply(plan.Impacts, prices) };
        var now = DateTime.UtcNow;
        var cancelledLines = plan.Allocations.Where(x => x.CancelLine).Select(x => x.LineId).ToHashSet();
        var changedOrders = plan.Impacts.Where(i => i.Action != "NO_CHANGE").Select(i => i.OrderId).ToHashSet();
        foreach (var allocation in plan.Allocations)
        {
            var line = plan.Lines.Single(l => l.OrderDetailId == allocation.LineId);
            var held = line.InventoryReservations.Where(r => r.ReleasedAt == null && PickingRules.ActiveReservations.Contains(r.ReservationStatus)).ToList();
            var unchanged = !allocation.CancelLine && held.Count == allocation.Holds.Count
                && held.All(r => allocation.Holds.Any(h => h.InventoryId == r.InventoryId && h.WeightKg == r.ReservedQuantity));
            if (unchanged) continue;
            changedOrders.Add(line.PurchaseOrderId);
            foreach (var row in held)
            {
                row.PickingHistoryBaselineId = await db.PickingHistories.Where(h => h.InventoryReservationId == row.InventoryReservationId)
                    .MaxAsync(h => (long?)h.PickingHistoryId, ct) ?? row.PickingHistoryBaselineId;
                row.PickedQuantity = 0; row.ReservationStatus = "RELEASED"; row.ReleasedAt = now;
            }
        }
        foreach (var lineId in cancelledLines) await WeightOrderWorkflow.CancelLineAsync(db, plan.Lines.Single(l => l.OrderDetailId == lineId), a.StockAdjustmentId, actor,
            "Dòng hàng bị hủy vì hao hụt đạt ngưỡng 50% khối lượng đã thỏa thuận. Các dòng khác được giữ nguyên.", ct);
        await db.SaveChangesAsync(ct); // Reservation triggers release counters before the physical count is reduced.
        foreach (var stock in stocks)
        {
            await db.Entry(stock).ReloadAsync(ct);
            if (a.ScopeType == "ORDER") {
                if (stock.InventoryId == a.InventoryId) { stock.QuantityOnHand -= a.SystemQuantity - a.ActualQuantity; stock.LastUpdatedAt = now; }
            } else if (a.RequestKind == "DISPOSAL" || stock.InventoryId == a.InventoryId)
            { stock.QuantityOnHand = a.RequestKind == "DISPOSAL" ? 0 : a.ActualQuantity; stock.LastUpdatedAt = now; }
        }
        var oldBatchStatus = batch.BatchStatus;
        var historyBaseline = await db.BatchStatusHistories.Where(h => h.ProductBatchId == batch.ProductBatchId).MaxAsync(h => (long?)h.BatchStatusHistoryId,ct) ?? 0;
        if (a.ScopeType == "BATCH" && a.RequestKind == "DISPOSAL") {
            batch.BatchStatus = "DISPOSED"; batch.UpdatedAt = now;
            var offer = await db.BatchSaleOffers.SingleOrDefaultAsync(o => o.ProductBatchId == batch.ProductBatchId,ct);
            if (offer != null) { offer.IsPublished=false;offer.UpdatedAt=now; }
        }
        await db.SaveChangesAsync(ct);
        if (a.ScopeType == "BATCH" && a.RequestKind == "DISPOSAL" && !await db.BatchStatusHistories.AnyAsync(h => h.ProductBatchId == batch.ProductBatchId && h.BatchStatusHistoryId > historyBaseline && h.NewStatus == "DISPOSED",ct))
            db.BatchStatusHistories.Add(new BatchStatusHistory { ProductBatchId=batch.ProductBatchId,OldStatus=oldBatchStatus,NewStatus="DISPOSED",ChangedAt=now,ChangedByAccountId=actor,ChangeReason="Duyệt loại bỏ "+a.AdjustmentCode });
        foreach (var allocation in plan.Allocations.Where(x => !x.CancelLine && changedOrders.Contains(x.OrderId)))
        {
            var line = plan.Lines.Single(l => l.OrderDetailId == allocation.LineId);
            foreach (var hold in allocation.Holds)
            {
                var row = line.InventoryReservations.SingleOrDefault(r => r.InventoryId == hold.InventoryId);
                // A sibling line can change while this line's reservations remain intact.
                if (row is { ReleasedAt: null } && PickingRules.ActiveReservations.Contains(row.ReservationStatus)) continue;
                if (row == null) { row = new InventoryReservation { OrderDetailId = line.OrderDetailId, InventoryId = hold.InventoryId }; db.InventoryReservations.Add(row); }
                row.ReservedQuantity = hold.WeightKg; row.PickedQuantity = 0; row.ReservationStatus = "RESERVED"; row.ReleasedAt = null; row.ReservedAt = now;
            }
        }
        foreach (var orderId in changedOrders)
        {
            await WeightOrderWorkflow.InvalidateDraftsAsync(db, orderId, a.StockAdjustmentId, actor, "Đã kiểm đếm lại phần giữ hàng; cần kiểm tra và soạn lại trước khi xuất.", ct);
            var order = plan.Lines.First(l => l.PurchaseOrderId == orderId).PurchaseOrder;
            if (order.ApprovedAt != null) order.OrderStatus = "RESERVED";
            order.UpdatedAt = now;
        }
        foreach (var impact in plan.Impacts.Where(i => i.Action != "NO_CHANGE"))
        {
            foreach (var old in await db.WeightOrderAmendments.Where(m => m.OrderDetailId == impact.LineId && m.State == "PENDING_CUSTOMER").ToListAsync(ct))
            { old.State = "SUPERSEDED"; old.RespondedAt = now; old.ResponseReason = "Thay bằng kết quả kiểm đếm đã duyệt mới hơn."; }
            db.WeightOrderAmendments.Add(new WeightOrderAmendment { StockAdjustmentId = a.StockAdjustmentId, OrderDetailId = impact.LineId,
                OriginalAgreedWeightKg = impact.OriginalWeightKg, PreviousWeightKg = impact.PreviousWeightKg, FulfillableWeightKg = impact.FulfillableWeightKg,
                AgreedPricePer100Kg = impact.AgreedPricePer100Kg, PreviousLineTotal = impact.PreviousLineTotal, ProposedLineTotal = impact.ProposedLineTotal,
                CancellationThresholdPercent = WeightPurchasePolicy.CancellationLossPercent, State = impact.Action.StartsWith("CANCEL",StringComparison.Ordinal) ? "AUTO_CANCELLED" : "PENDING_CUSTOMER",
                Reason = a.Reason, CreatedAt = now });
            if (impact.Action == "PROPOSE") await WeightOrderWorkflow.NotifyAsync(db, impact.OrderId, $"WEIGHT:{a.StockAdjustmentId}:{impact.LineId}",
                "Đề xuất điều chỉnh khối lượng đơn hàng", $"Kho đã duyệt kiểm đếm. Dòng hàng còn {impact.FulfillableWeightKg:0.###} kg, thành tiền kho đề xuất {impact.ProposedLineTotal:0.##} đ. Vui lòng mở đơn để đồng ý hoặc từ chối; chưa tiếp tục soạn/xuất trước phản hồi.", ct);
        }
        await db.SaveChangesAsync(ct);
        foreach (var orderId in plan.Impacts.Where(i => i.Action != "NO_CHANGE").Select(i => i.OrderId).Distinct()) {
            var order = plan.Lines.First(l => l.PurchaseOrderId == orderId).PurchaseOrder;
            order.AdjustmentVersion++;
            await WeightOrderWorkflow.RecalculateAsync(db, order, ct);
            if (!await db.OrderDetails.AnyAsync(l => l.PurchaseOrderId == orderId && !l.IsCancelled, ct)) {
                await WeightOrderWorkflow.CancelAsync(db, orderId, a.StockAdjustmentId, actor, "Không còn dòng hàng đủ điều kiện sau kiểm đếm.", ct);
                order.ConfirmedAdjustmentVersion = order.AdjustmentVersion;
            } else await WeightOrderWorkflow.NotifyAsync(db, orderId, $"WEIGHT:REVIEW:{orderId}:{a.StockAdjustmentId}", "Xác nhận các lô còn lại của đơn",
                "Kho đã cập nhật từng lô bị ảnh hưởng. Các lô khác và lịch sử soạn được giữ nguyên. Vui lòng xem toàn đơn và xác nhận một lần trước khi tiếp tục.", ct);
        }
        if (resolution != null) { resolution.State = "RESOLVED"; resolution.Version++; resolution.UpdatedAt = now; resolution.ResolvedBatchWeightKg = stocks.Sum(s => s.QuantityOnHand); }
        db.AuditLogs.Add(new AuditLog { AccountId = actor, EntityName = "STOCK_ADJUSTMENT", EntityId = a.StockAdjustmentId.ToString(),
            ActionType = "APPLY_WEIGHT_LOSS", CreatedAt = now, Description = "Phân bổ theo thứ tự đặt hàng; dùng phần chưa giữ trước, chỉ điều chỉnh đúng đơn bị thiếu. Lưu lịch sử soạn và đặt mốc kiểm đếm lại.",
            NewDataJson = JsonSerializer.Serialize(new { plan.Impacts, plan.Allocations, ResetOrders = changedOrders.Order().ToArray() }) });
        await db.SaveChangesAsync(ct);
    }
}
