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
    public async Task<AdjustmentScope> OrderScopeAsync(long batchId, string kind, long? inventoryId, long orderId, long lineId, CancellationToken ct)
    {
        await using var db = Context();
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () => {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            await db.Database.ExecuteSqlRawAsync("SELECT COUNT_BIG(*) FROM INVENTORY WITH (TABLOCK,HOLDLOCK)", ct);
            var result = await ReadOrderScopeAsync(db, batchId, kind, inventoryId, orderId, lineId, ct);
            await tx.CommitAsync(ct); return result;
        });
    }

    private static async Task<AdjustmentScope> ReadOrderScopeAsync(AppDbContext db, long batchId, string kind, long? inventoryId,
        long orderId, long lineId, CancellationToken ct)
    {
        var line = await db.OrderDetails.AsNoTracking().Include(l => l.PurchaseOrder).Include(l => l.RequestedProductBatch)
            .Include(l => l.InventoryReservations).ThenInclude(r => r.Inventory).ThenInclude(i => i.WarehouseLocation)
            .SingleOrDefaultAsync(l => l.OrderDetailId == lineId && l.PurchaseOrderId == orderId && l.RequestedProductBatchId == batchId && !l.IsCancelled, ct)
            ?? throw new NotFoundException("Không tìm thấy dòng hàng thuộc đơn và lô đã chọn.");
        if (line.PurchaseOrder.PurchasingPolicy != WeightPurchasePolicy.Version)
            throw new ConflictException("Phạm vi theo kg chỉ áp dụng cho đơn mua theo khối lượng.");
        var holds = line.InventoryReservations.Where(r => r.ReleasedAt == null && PickingRules.ActiveReservations.Contains(r.ReservationStatus)).OrderBy(r => r.InventoryId).ToList();
        var selected = holds.Where(r => inventoryId == null || r.InventoryId == inventoryId).ToList();
        if (selected.Count == 0) throw new ConflictException("Dòng hàng không còn phần giữ tại vị trí này. Vui lòng tải lại đơn.");
        var blocked = !UnissuedWeightStates.Contains(line.PurchaseOrder.OrderStatus) || line.PurchaseOrder.ApprovedAt == null
            ? "Đơn chưa được duyệt hoặc đã kết thúc." : selected.Any(r => r.PickedQuantity > 0) ? "Phần này đã soạn; cần kiểm tra lại trước khi báo cáo."
            : selected.Any(r => r.Inventory.Unit != "kg" || r.Inventory.WarehouseLocation.LocationStatus != "ACTIVE") ? "Vị trí kho không hoạt động."
            : await db.StockAdjustments.AnyAsync(a => a.ScopeOrderDetailId == lineId && a.ScopeType == "ORDER" && a.AdjustmentStatus == "PENDING", ct)
                ? "Dòng hàng đang có báo cáo chờ duyệt."
            : await BatchHandlingEligibility.HandlingReasonAsync(db, batchId, ct);
        if (await db.GoodsIssues.AnyAsync(g => g.PurchaseOrderId == orderId && g.IssueStatus == "COMMITTED", ct)) blocked = "Đơn đã xuất kho.";
        var snapshot = Hash(JsonSerializer.Serialize(new { kind, orderId, lineId, inventoryId, line.IsCancelled, line.PurchaseOrder.OrderStatus,
            line.PurchaseOrder.AdjustmentVersion, Holds = holds.Select(r => new { r.InventoryReservationId, r.InventoryId, r.ReservedQuantity,
                r.PickedQuantity, r.ReservationStatus, r.Inventory.QuantityOnHand, WarehouseReservedQuantity = r.Inventory.ReservedQuantity, r.Inventory.QuarantinedQuantity, r.Inventory.LastUpdatedAt }) }));
        return new(new(batchId, line.RequestedProductBatch!.BatchCode, line.RequestedProductBatch.ProductName, line.RequestedProductBatch.ExpiryDate,
                holds.Select(r => r.Inventory).DistinctBy(i => i.InventoryId).Sum(i => i.QuantityOnHand)),
            selected.Select(r => new AdjustmentStock(r.InventoryId, r.Inventory.WarehouseLocationId, r.Inventory.WarehouseLocation.LocationCode,
                r.Inventory.WarehouseLocation.LocationStatus, r.ReservedQuantity, r.ReservedQuantity, r.Inventory.LastUpdatedAt)).ToList(), snapshot, blocked == null, blocked)
        { OrderContext = new(orderId, lineId, line.PurchaseOrder.OrderCode, holds.Sum(r => r.ReservedQuantity), holds.Select(r => r.Inventory).DistinctBy(i => i.InventoryId).Sum(i => i.QuantityOnHand)),
            IsRecount = await db.StockAdjustments.AnyAsync(a => a.ScopeType == "ORDER" && a.ScopeOrderDetailId == lineId && a.AdjustmentStatus == "REJECTED"
                && !db.StockAdjustments.Any(next => next.ScopeType == "ORDER" && next.FollowUpOfAdjustmentId == a.StockAdjustmentId), ct) };
    }

    private static async Task<long> CreateOrderCountAsync(AppDbContext db, CreateStockAdjustmentRequest request, int actor, string payloadHash, CancellationToken ct)
    {
        var scope = await ReadOrderScopeAsync(db, request.ProductBatchId, request.RequestKind, request.InventoryId, request.OrderId!.Value, request.OrderDetailId!.Value, ct);
        if (!scope.CanRequest) throw new ConflictException(scope.LockReason!);
        if (request.ExpectedSnapshot != scope.Snapshot) throw new ConflictException("Phần giữ hàng đã thay đổi; vui lòng tải lại và kiểm đếm lại.");
        var stock = await db.Inventories.Include(i => i.WarehouseLocation).SingleAsync(i => i.InventoryId == request.InventoryId, ct);
        var system = scope.Stocks.Single().SystemQuantityKg;
        var actual = request.RequestKind == "DISPOSAL" ? 0 : request.ActualQuantityKg!.Value;
        var correctingRejected = await db.StockAdjustments.AnyAsync(a => a.ScopeType == "ORDER" && a.ScopeOrderDetailId == request.OrderDetailId && a.AdjustmentStatus == "REJECTED"
            && !db.StockAdjustments.Any(next => next.ScopeType == "ORDER" && next.FollowUpOfAdjustmentId == a.StockAdjustmentId), ct);
        if (actual > system || actual < 0 || actual == system && request.OutsideDamagedQuantityKg == 0 && !correctingRejected)
            throw new BadRequestException("Lượng tốt phải nằm trong phần hàng của đơn; chỉ gửi khi có chênh lệch hoặc hàng hỏng ngoài đơn.");
        var free = stock.QuantityOnHand - stock.ReservedQuantity - stock.QuarantinedQuantity;
        if (request.OutsideDamagedQuantityKg > free) throw new ConflictException("Phần hỏng ngoài đơn vượt tồn chưa giữ. Cần kiểm đếm toàn kho để phối hợp các đơn khác.");
        var images = await db.StockAdjustmentImages.Where(i => request.ImageIds.Contains(i.StockAdjustmentImageId)).ToListAsync(ct);
        if (images.Count != request.ImageIds.Count || images.Any(i => i.UploadedByAccountId != actor || i.StockAdjustmentId != null || i.DeletePending))
            throw new ConflictException("Ảnh bằng chứng không hợp lệ hoặc đã được dùng.");
        StockAdjustment Make(string scopeType, decimal expected, decimal counted) => new() {
            ScopeType = scopeType, ScopeOrderDetailId = scopeType == "ORDER" ? request.OrderDetailId : null,
            InventoryId = stock.InventoryId, AdjustmentCode = "SA-" + Guid.NewGuid().ToString("N").ToUpperInvariant(), RequestKind = scopeType == "REMAINDER" ? "COUNT" : request.RequestKind,
            RequestId = scopeType == "ORDER" ? request.RequestId : Guid.NewGuid(), RequestPayloadHash = payloadHash, InventorySnapshotJson = scope.Snapshot,
            SystemQuantity = expected, ActualQuantity = counted, AdjustmentType = request.AdjustmentType, Reason = request.Reason,
            CreatedByAccountId = actor, CreatedAt = DateTime.UtcNow, AdjustmentStatus = "PENDING",
            Lines = [new StockAdjustmentLine { InventoryId = stock.InventoryId, SystemQuantity = expected, ActualQuantity = counted,
                ReservedQuantity = system, InventoryUpdatedAt = stock.LastUpdatedAt, Unit = "kg", LocationCode = stock.WarehouseLocation.LocationCode }] };
        var parent = Make("ORDER", system, actual); parent.Images = images;
        // A new count can replace rejected scoped evidence; the original remains immutable.
        parent.FollowUpOfAdjustmentId = await db.StockAdjustments.Where(a => a.ScopeType == "ORDER" && a.ScopeOrderDetailId == request.OrderDetailId && a.AdjustmentStatus == "REJECTED")
            .OrderByDescending(a => a.StockAdjustmentId).Select(a => (long?)a.StockAdjustmentId).FirstOrDefaultAsync(ct);
        db.StockAdjustments.Add(parent); await db.SaveChangesAsync(ct);
        if (request.OutsideDamagedQuantityKg > 0) {
            var followUp = Make("REMAINDER", request.OutsideDamagedQuantityKg, 0); followUp.FollowUpOfAdjustmentId = parent.StockAdjustmentId;
            db.StockAdjustments.Add(followUp); stock.QuarantinedQuantity += request.OutsideDamagedQuantityKg;
        }
        db.AuditLogs.Add(new AuditLog { AccountId = actor, EntityName = "STOCK_ADJUSTMENT", EntityId = parent.StockAdjustmentId.ToString(),
            ActionType = "CREATE_ORDER_COUNT", Description = "Kiểm đếm phần giữ của đơn; phần ngoài đơn nghi hỏng được cách ly riêng.",
            CreatedAt = DateTime.UtcNow, NewDataJson = JsonSerializer.Serialize(new { request, scope.OrderContext, system, actual }) });
        await db.SaveChangesAsync(ct); return parent.StockAdjustmentId;
    }

    private static async Task<AdjustmentReviewDetail> ReadScopedReviewAsync(AppDbContext db, StockAdjustment a, CancellationToken ct)
    {
        var stock = await db.Inventories.AsNoTracking().Include(i => i.WarehouseLocation).SingleAsync(i => i.InventoryId == a.InventoryId, ct);
        WeightLossPlan? plan = null;
        string? reason = a.AdjustmentStatus != "PENDING" ? "Phiếu đã được xử lý." : null;
        if (a.ScopeType == "ORDER") {
            var line = await db.OrderDetails.AsNoTracking().Include(l => l.PurchaseOrder).SingleAsync(l => l.OrderDetailId == a.ScopeOrderDetailId, ct);
            var held = await db.InventoryReservations.AsNoTracking().Where(r => r.OrderDetailId == line.OrderDetailId && r.InventoryId == a.InventoryId && r.ReleasedAt == null && PickingRules.ActiveReservations.Contains(r.ReservationStatus)).SumAsync(r => (decimal?)r.ReservedQuantity, ct) ?? 0;
            if (line.IsCancelled || held != a.SystemQuantity) reason = "Phần giữ hàng không còn khớp báo cáo; cần kiểm đếm lại.";
            if (!UnissuedWeightStates.Contains(line.PurchaseOrder.OrderStatus)) reason = "Đơn đã kết thúc; không thể áp dụng báo cáo này.";
            if (reason == null) plan = await WeightPlanAsync(db, a, [stock], ct);
        } else if (stock.QuarantinedQuantity < a.SystemQuantity) reason = "Phần cách ly không còn khớp báo cáo.";
        if (stock.QuantityOnHand < a.SystemQuantity - a.ActualQuantity) reason = "Tồn kho không đủ để áp dụng chênh lệch.";
        var impacts = plan?.Impacts ?? [];
        if (a.AdjustmentStatus != "PENDING") {
            var audit = await db.AuditLogs.AsNoTracking().Where(l => l.EntityName == "STOCK_ADJUSTMENT" && l.EntityId == a.StockAdjustmentId.ToString() && l.ActionType == "APPLY_WEIGHT_LOSS")
                .OrderByDescending(l => l.AuditLogId).Select(l => l.NewDataJson).FirstOrDefaultAsync(ct);
            if (audit != null) { using var saved = JsonDocument.Parse(audit); impacts = saved.RootElement.GetProperty("Impacts").Deserialize<List<WeightLossImpact>>() ?? []; }
        }
        var token = Hash(JsonSerializer.Serialize(new { a.StockAdjustmentId, a.ScopeType, a.ScopeOrderDetailId, a.SystemQuantity, a.ActualQuantity, a.AdjustmentStatus,
            stock.QuantityOnHand, stock.ReservedQuantity, stock.QuarantinedQuantity, stock.LastUpdatedAt, Impacts = plan?.Impacts, Allocations = plan?.Allocations }));
        return new(await ReadDetailAsync(db, a.StockAdjustmentId, ct), a.Inventory.ProductBatch.BatchStatus,
            [new(stock.InventoryId, stock.WarehouseLocationId, stock.WarehouseLocation.LocationCode, stock.WarehouseLocation.LocationStatus, stock.QuantityOnHand, stock.ReservedQuantity, stock.LastUpdatedAt)],
            [], token, reason == null, reason, a.AdjustmentStatus == "PENDING", true) { UsesWeightPolicy = true, WeightImpacts = impacts };
    }

    private static async Task ApplyScopedReviewAsync(AppDbContext db, StockAdjustment a, List<Inventory> stocks, AdjustmentReviewDetail view,
        ReviewStockAdjustmentRequest request, int actor, CancellationToken ct)
    {
        if (request.Decision == "APPROVE") {
            if (!view.CanApprove) throw new ConflictException(view.ApprovalLockReason!);
            if (a.ScopeType == "ORDER") await ApplyWeightLossAsync(db, a, await db.ProductBatches.SingleAsync(b => b.ProductBatchId == stocks.First().ProductBatchId, ct), stocks, null, request.LinePrices, actor, ct);
            else {
                var stock = stocks.Single(i => i.InventoryId == a.InventoryId);
                var delta = a.SystemQuantity - a.ActualQuantity;
                stock.QuarantinedQuantity -= a.SystemQuantity; stock.QuantityOnHand -= delta; stock.LastUpdatedAt = DateTime.UtcNow;
            }
        }
        // Rejected remainder stays quarantined until a verified recount; rejection never makes it saleable.
        a.AdjustmentStatus = request.Decision == "APPROVE" ? "APPROVED" : "REJECTED";
        a.ReviewedAt = DateTime.UtcNow; a.ReviewedByAccountId = actor; a.ReviewNote = request.ReviewNote;
    }

    public async Task<AdjustmentScope> QuarantineScopeAsync(long adjustmentId, CancellationToken ct)
    { await using var db=Context(); return await ReadQuarantineScopeAsync(db, adjustmentId, ct); }

    private static async Task<AdjustmentScope> ReadQuarantineScopeAsync(AppDbContext db, long id, CancellationToken ct)
    {
        var a=await db.StockAdjustments.AsNoTracking().Include(a=>a.Inventory).ThenInclude(i=>i.ProductBatch)
            .Include(a=>a.Inventory).ThenInclude(i=>i.WarehouseLocation).SingleOrDefaultAsync(a=>a.StockAdjustmentId==id&&a.ScopeType=="REMAINDER",ct)
            ?? throw new NotFoundException("Không tìm thấy phần hàng cách ly.");
        var stock=a.Inventory;
        var reason=a.AdjustmentStatus!="REJECTED" ? "Chỉ kiểm đếm lại phần cách ly đã bị từ chối."
            : await db.StockAdjustments.AnyAsync(x=>x.ScopeType=="REMAINDER"&&x.FollowUpOfAdjustmentId==id,ct) ? "Đã có phiếu kiểm đếm thay thế." : null;
        if(stock.QuarantinedQuantity<a.SystemQuantity)reason="Phần cách ly không còn khớp phiếu.";
        var token=Hash(JsonSerializer.Serialize(new { id,a.AdjustmentStatus,a.SystemQuantity,stock.QuantityOnHand,stock.ReservedQuantity,stock.QuarantinedQuantity,stock.LastUpdatedAt }));
        return new(new(stock.ProductBatchId,stock.ProductBatch.BatchCode,stock.ProductBatch.ProductName,stock.ProductBatch.ExpiryDate,stock.QuantityOnHand),
            [new(stock.InventoryId,stock.WarehouseLocationId,stock.WarehouseLocation.LocationCode,stock.WarehouseLocation.LocationStatus,a.SystemQuantity,0,stock.LastUpdatedAt)],token,reason==null,reason)
            { QuarantineAdjustmentId=id };
    }

    private static async Task<long> CreateQuarantineRecountAsync(AppDbContext db, CreateStockAdjustmentRequest request, long oldId, int actor, string hash, CancellationToken ct)
    {
        var scope=await ReadQuarantineScopeAsync(db,oldId,ct);
        if(!scope.CanRequest||scope.Snapshot!=request.ExpectedSnapshot)throw new ConflictException(scope.LockReason??"Phần cách ly đã thay đổi; vui lòng kiểm tra lại.");
        var stock=scope.Stocks.Single();
        if(request.ProductBatchId!=scope.Batch.Id||request.InventoryId!=stock.InventoryId||request.RequestKind!="COUNT"||request.ActualQuantityKg>stock.SystemQuantityKg)
            throw new BadRequestException("Số lượng tốt phải nằm trong phần hàng cách ly đã chọn.");
        var images=await db.StockAdjustmentImages.Where(i=>request.ImageIds.Contains(i.StockAdjustmentImageId)).ToListAsync(ct);
        if(images.Count!=request.ImageIds.Count||images.Any(i=>i.UploadedByAccountId!=actor||i.StockAdjustmentId!=null||i.DeletePending))throw new ConflictException("Ảnh bằng chứng không hợp lệ.");
        var a=new StockAdjustment { ScopeType="REMAINDER",FollowUpOfAdjustmentId=oldId,InventoryId=stock.InventoryId,RequestKind="COUNT",RequestId=request.RequestId,
            RequestPayloadHash=hash,InventorySnapshotJson=scope.Snapshot,AdjustmentCode="SA-"+Guid.NewGuid().ToString("N").ToUpperInvariant(),
            SystemQuantity=stock.SystemQuantityKg,ActualQuantity=request.ActualQuantityKg!.Value,AdjustmentType=request.AdjustmentType,Reason=request.Reason,CreatedByAccountId=actor,CreatedAt=DateTime.UtcNow,
            Lines=[new() {InventoryId=stock.InventoryId,SystemQuantity=stock.SystemQuantityKg,ActualQuantity=request.ActualQuantityKg.Value,ReservedQuantity=0,InventoryUpdatedAt=stock.LastUpdatedAt,Unit="kg",LocationCode=stock.LocationCode}], Images=images };
        db.StockAdjustments.Add(a);await db.SaveChangesAsync(ct);return a.StockAdjustmentId;
    }
}
