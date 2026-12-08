using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.GoodsReceipts;
using SAW.Application.Features.Picking;
using SAW.Application.Features.StockAdjustments;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.Repositories;

public sealed partial class StockAdjustmentRepository
{
    public async Task<AdjustmentReviewDetail> GetReviewAsync(long id, CancellationToken ct)
    {
        await using var db = Context();
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () => {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            await db.Database.ExecuteSqlRawAsync("SELECT COUNT_BIG(*) FROM INVENTORY WITH (TABLOCK,HOLDLOCK)", ct);
            var state = await ReadReviewAsync(db, id, ct); await tx.CommitAsync(ct); return state;
        });
    }

    private static async Task<AdjustmentReviewDetail> ReadReviewAsync(AppDbContext db, long id, CancellationToken ct)
    {
        var a = await Details(db).SingleOrDefaultAsync(a => a.StockAdjustmentId == id, ct)
            ?? throw new NotFoundException("Không tìm thấy phiếu điều chỉnh.");
        if (a.ScopeType != "BATCH") return await ReadScopedReviewAsync(db, a, ct);
        var batch = a.Inventory.ProductBatch;
        var weightPolicy = await UsesWeightPolicyAsync(db, batch.ProductBatchId, ct);
        var all = await db.Inventories.AsNoTracking().Include(i => i.WarehouseLocation)
            .Where(i => i.ProductBatchId == batch.ProductBatchId).OrderBy(i => i.InventoryId).ToListAsync(ct);
        var scope = a.RequestKind == "DISPOSAL" ? all : all.Where(i => i.InventoryId == a.InventoryId).ToList();
        var ids = scope.Select(i => i.InventoryId).ToArray();
        var linkedOrder = await db.StockAdjustmentResolutions.Where(r => r.StockAdjustmentId == id).Select(r => r.PurchaseOrderId).SingleOrDefaultAsync(ct);
        var reservations = await db.InventoryReservations.AsNoTracking().Where(r => ids.Contains(r.InventoryId) || r.OrderDetail.PurchaseOrderId == linkedOrder && PickingRules.ActiveReservations.Contains(r.ReservationStatus))
            .OrderBy(r => r.InventoryReservationId).Select(r => new AdjustmentReservation(r.InventoryReservationId,
                r.OrderDetail.PurchaseOrder.OrderCode, r.ReservationStatus, r.ReservedQuantity, r.PickedQuantity, r.Inventory.ProductBatch.BatchCode, r.Inventory.WarehouseLocation.LocationCode)).ToListAsync(ct);
        var currentJson = await SnapshotJsonAsync(db, batch, scope, ct);
        var resolution = await db.StockAdjustmentResolutions.AsNoTracking().SingleOrDefaultAsync(r => r.StockAdjustmentId == id, ct);
        if (resolution != null) resolution.StockAdjustment = a;
        var countScope = resolution == null ? new List<StockAdjustmentResolution>() : await CountScopeAsync(db, resolution, ct);
        var linked = resolution?.PurchaseOrderId != null;
        var accepted = resolution?.State == "CUSTOMER_ACCEPTED";
        var orderCancelled = resolution?.PurchaseOrderId is { } cancelledOrder && await db.PurchaseOrders.AnyAsync(o => o.PurchaseOrderId == cancelledOrder && o.OrderStatus == "CANCELLED", ct);
        var expectedEvidence = resolution?.ExpectedInventorySnapshotJson ?? a.InventorySnapshotJson;
        var hasSnapshot = a.InventorySnapshotJson != null;
        var scopeMatches = a.RequestKind == "COUNT"
            ? scope.Count == 1 && ((a.Lines.Count == 1 && a.Lines.Single().InventoryId == a.InventoryId
                && a.Lines.Single().SystemQuantity == a.SystemQuantity && a.Lines.Single().ActualQuantity == a.ActualQuantity)
                || (!hasSnapshot && a.RequestId == null && a.Lines.Count == 0))
            : a.RequestKind == "DISPOSAL" && a.Lines.Count == all.Count && a.Lines.Select(l => l.InventoryId).Order().SequenceEqual(all.Select(i => i.InventoryId));
        var resolutionCurrentJson = linked ? await SnapshotJsonAsync(db, batch, all, ct) : currentJson;
        var evidenceMatches = scopeMatches && a.SystemQuantity == scope.Sum(i => i.QuantityOnHand)
            && (hasSnapshot ? Hash(expectedEvidence!) == Hash(resolutionCurrentJson) : a.RequestKind == "COUNT");
        var draftIssues = await db.GoodsIssues.AsNoTracking().Where(g => (g.PurchaseOrderId == linkedOrder || g.GoodsIssueDetails.Any(d => ids.Contains(d.InventoryId)))
            && g.IssueStatus == "DRAFT" && !db.GoodsIssueInvalidations.Any(v => v.GoodsIssueId == g.GoodsIssueId))
            .Select(g => g.GoodsIssueId).Distinct().OrderBy(v => v).ToListAsync(ct);
        var openTransfers = await db.StockTransfers.AsNoTracking().Where(t => t.ProductBatchId == batch.ProductBatchId
                && t.TransferStatus != "COMPLETED" && t.TransferStatus != "CANCELLED" && t.TransferStatus != "REJECTED")
            .OrderBy(t => t.StockTransferId).Select(t => t.StockTransferId).ToListAsync(ct);
        var draftReceipts = await db.GoodsReceipts.AsNoTracking().Where(r => r.ProductBatchId == batch.ProductBatchId && r.ReceiptStatus == "DRAFT")
            .OrderBy(r => r.GoodsReceiptId).Select(r => r.GoodsReceiptId).ToListAsync(ct);
        var active = await db.InventoryReservations.AsNoTracking().AnyAsync(r => ids.Contains(r.InventoryId)
            && PickingRules.ActiveReservations.Contains(r.ReservationStatus), ct);
        var reason = a.AdjustmentStatus != "PENDING" ? "Yêu cầu đã được xử lý; chỉ được xem."
            : string.IsNullOrWhiteSpace(a.Reason) || a.Reason.Trim().Length > 1000 ? "Phiếu thiếu lý do hợp lệ; cần rà soát hồ sơ."
            : batch.BatchStatus is "DISPOSED" or "CANCELLED" or "DELETED" ? "Lô đã loại bỏ hoặc bị hủy; không thể duyệt điều chỉnh."
            : !evidenceMatches ? "Tồn kho, phần giữ hàng hoặc phạm vi vị trí đã thay đổi so với lúc lập phiếu. Không thể dùng snapshot cũ để duyệt; cần từ chối phiếu cũ và lập phiếu mới sau khi rà soát."
            : scope.Count == 0 || scope.Any(i => i.Unit != "kg") ? "Phạm vi tồn kho hoặc đơn vị kg không hợp lệ."
            : a.RequestKind == "COUNT" && scope.Any(i => i.WarehouseLocation.LocationStatus != "ACTIVE") ? "Vị trí kiểm đếm không còn hoạt động."
            : !PickingRules.Amount(a.ActualQuantity, true) || a.ActualQuantity == a.SystemQuantity ? "Lượng thực đếm hoặc chênh lệch không hợp lệ."
            : !weightPolicy && a.RequestKind == "COUNT" && a.ActualQuantity < scope.Single().ReservedQuantity && !accepted ? "Không thể giảm tồn dưới lượng đang được giữ. Cần xử lý lại đơn và phần giữ hàng liên quan trước; không tự giảm khối lượng khách đã đặt."
            : a.RequestKind == "DISPOSAL" && (a.SystemQuantity <= 0 || a.ActualQuantity != 0 || a.Lines.Any(l => l.ActualQuantity != 0)) ? "Hồ sơ loại bỏ không bao phủ đúng toàn bộ tồn lô."
            : !weightPolicy && a.RequestKind == "DISPOSAL" && (active || scope.Any(i => i.ReservedQuantity != 0)) && !linked ? "Lô còn reservation hiệu lực. Cần xử lý giữ hàng/đơn liên quan trước khi duyệt loại bỏ."
            : ((a.RequestKind == "DISPOSAL" && draftIssues.Count > 0 && !linked && !weightPolicy) || openTransfers.Count > 0 || draftReceipts.Count > 0) ? "Lô còn phiếu nhập/xuất nháp hoặc giao dịch chuyển kho chưa hoàn tất. Cần xử lý trước khi điều chỉnh."
            : null;
        if (resolution?.CoordinatingStockAdjustmentId is { } parentId && parentId != id)
            reason = "Mở phiếu đầu mối #" + parentId + " để quyết định toàn bộ phạm vi kiểm đếm.";
        if (reason == null && resolution != null) {
            if (linked && !orderCancelled && a.RequestKind == "COUNT" && resolution.State != "CUSTOMER_ACCEPTED" && resolution.State != "CUSTOMER_DECLINED" && resolution.State != "ORDER_CANCELLED")
                reason = "Cần gửi đề xuất và nhận phản hồi khách hàng trước khi duyệt hao hụt liên quan đơn.";
            else {
                var related = await RelatedOrdersAsync(db, batch.ProductBatchId, ct);
                reason = await OrderScopeReasonAsync(db, batch.ProductBatchId, related, ct);
                if (resolution.PurchaseOrderId is { } oid && resolution.ExpectedOrderSnapshotJson != await OrderSnapshotAsync(db, oid, ct))
                    reason = "Đơn hoặc phần giữ hàng đã thay đổi so với hồ sơ xử lý.";
            }
        }
        if (reason == null && accepted) reason = await BatchHandlingEligibility.CompletedQcReasonAsync(db, batch.ProductBatchId, batch.QualityGrade, ct);
        if (reason == null && linked && a.RequestKind == "COUNT") {
            try { await EnsureCountScopeAsync(db, resolution!, null, ct); }
            catch (ConflictException e) { reason = e.Message; }
        }
        if (reason == null && a.RequestKind == "COUNT" && a.ActualQuantity > a.SystemQuantity)
        {
            try { await EnsureCountCapacityAsync(db, scope.Single(), a.ActualQuantity - a.SystemQuantity, ct); }
            catch (ConflictException e) { reason = e.Message; }
        }
        var detail = await ReadDetailAsync(db, id, ct);
        var version = await db.AuditLogs.AsNoTracking().Where(l => l.EntityName == "STOCK_ADJUSTMENT" && l.EntityId == id.ToString())
            .MaxAsync(l => (long?)l.AuditLogId, ct);
        var weightPlan = weightPolicy ? await WeightPlanAsync(db, a, all, ct) : null;
        if (weightPlan != null && a.AdjustmentStatus != "PENDING") {
            var audit = await db.AuditLogs.AsNoTracking().Where(l => l.EntityName == "STOCK_ADJUSTMENT" && l.EntityId == id.ToString() && l.ActionType == "APPLY_WEIGHT_LOSS")
                .OrderByDescending(l => l.AuditLogId).Select(l => l.NewDataJson).FirstOrDefaultAsync(ct);
            if (audit != null) { using var saved = JsonDocument.Parse(audit); weightPlan = weightPlan with { Impacts = saved.RootElement.GetProperty("Impacts").Deserialize<List<WeightLossImpact>>() ?? [] }; }
        }
        var token = Hash(JsonSerializer.Serialize(new { WeightImpacts = weightPlan?.Impacts, WeightAllocations = weightPlan?.Allocations, AllStocks = weightPolicy ? all.Select(s => new { s.InventoryId, s.QuantityOnHand, s.ReservedQuantity, s.LastUpdatedAt }).ToList() : null, a.StockAdjustmentId, a.AdjustmentCode, a.InventoryId, a.RequestKind,
            a.SystemQuantity, a.ActualQuantity, a.AdjustmentType, a.Reason, a.CreatedByAccountId, a.CreatedAt,
            a.InventorySnapshotJson, a.AdjustmentStatus, a.ReviewedByAccountId, a.ReviewedAt, a.ReviewNote,
            Lines = detail.Lines, Images = detail.Images, Current = currentJson, ResolutionCurrent = resolutionCurrentJson, DraftIssues = draftIssues,
            OpenTransfers = openTransfers, DraftReceipts = draftReceipts, Counts = CountValues(countScope), CountStatuses = countScope.Select(x => new { x.StockAdjustmentId, x.State, x.Version, x.StockAdjustment.AdjustmentStatus }).ToList(), Version = version, ResolutionVersion = resolution?.Version, Order = resolution?.ExpectedOrderSnapshotJson }));
        return new(detail, batch.BatchStatus, scope.Select(i => new AdjustmentStock(i.InventoryId, i.WarehouseLocationId,
            i.WarehouseLocation.LocationCode, i.WarehouseLocation.LocationStatus, i.QuantityOnHand, i.ReservedQuantity, i.LastUpdatedAt)).ToList(),
            reservations, token, reason == null, reason, a.AdjustmentStatus == "PENDING" && (resolution?.CoordinatingStockAdjustmentId == null || resolution.CoordinatingStockAdjustmentId == id), hasSnapshot, draftIssues)
            { UsesWeightPolicy = weightPolicy, WeightImpacts = weightPlan?.Impacts ?? [] };
    }

    private static async Task EnsureCountCapacityAsync(AppDbContext db, Inventory stock, decimal increase, CancellationToken ct)
    {
        if (await db.Inventories.AnyAsync(i => i.WarehouseLocationId == stock.WarehouseLocationId && i.Unit != "kg", ct)) throw new ConflictException("Tồn kho có đơn vị không tương thích với kg.");
        var local = await db.Inventories.Where(i => i.WarehouseLocationId == stock.WarehouseLocationId).SumAsync(i => (decimal?)i.QuantityOnHand, ct) ?? 0;
        GoodsReceiptRules.EnsureCapacity(local, increase, stock.WarehouseLocation.MaxWeightKg, "Vị trí kho");
    }
}
