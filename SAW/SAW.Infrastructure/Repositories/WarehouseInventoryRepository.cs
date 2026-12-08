using Microsoft.EntityFrameworkCore;
using SAW.Application.Features.WarehouseInventory;
using SAW.Application.Exceptions;
using SAW.Infrastructure.Persistence;
using SAW.Domain.Entities;
using System.Data;
using SAW.Application.Features.Picking;

namespace SAW.Infrastructure.Repositories;

public sealed class WarehouseInventoryRepository(AppDbContext db, IOrderReservationAllocator allocator) : IWarehouseInventoryRepository
{
    public async Task<WarehouseSaleOfferPage> GetSaleOffersAsync(
        string? search, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = db.ProductBatches.AsNoTracking().Where(batch => batch.Inventories.Any());
        if (!string.IsNullOrWhiteSpace(search))
        {
            var keyword = search.Trim();
            query = query.Where(batch => batch.BatchCode.Contains(keyword)
                || batch.ProductName.Contains(keyword)
                || batch.CropType.CropName.Contains(keyword));
        }

        var total = await query.CountAsync(ct);
        var batchIds = await query
            .OrderByDescending(batch => batch.UpdatedAt ?? batch.CreatedAt)
            .ThenByDescending(batch => batch.ProductBatchId)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(batch => batch.ProductBatchId)
            .ToListAsync(ct);
        var items = new List<WarehouseSaleOfferItem>(batchIds.Count);
        foreach (var batchId in batchIds)
            items.Add(await GetSaleOfferItemAsync(db, batchId, ct));
        return new(items, total, page, pageSize);
    }

    public async Task<WarehouseSaleOfferItem> UpdateSaleOfferAsync(
        long batchId, WarehouseSaleOfferUpdateRequest request, CancellationToken ct)
    {
        if (request.PricePer100Kg is null or <= 0 or > 9999999999999999.99m || decimal.Round(request.PricePer100Kg.Value, 2) != request.PricePer100Kg.Value)
            throw new ConflictException("Cần thiết lập giá bán trên 100 kg hợp lệ; không dùng giá nguyên lô cũ làm đơn giá mới.");
        var strategy = db.Database.CreateExecutionStrategy();
        var firstAttempt = true;
        return await strategy.ExecuteAsync(async () => {
        if (!firstAttempt) db.ChangeTracker.Clear(); firstAttempt = false;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await db.Database.ExecuteSqlRawAsync("SELECT COUNT_BIG(*) FROM INVENTORY WITH (TABLOCKX,HOLDLOCK)", ct);
        var current = await GetSaleOfferItemAsync(db, batchId, ct);
        if (current.BatchStatus == "DISPOSED")
            throw new ConflictException("Lô hàng đã loại bỏ, không thể thay đổi giá hoặc công bố bán.");
        if ((current.RequiresRepricing || request.ExpectedSnapshot != null) && request.ExpectedSnapshot != current.PublicationSnapshot)
            throw new ConflictException("Lô hoặc giá đã thay đổi. Tải lại và xác nhận giá cho phần tồn đã được kiểm đếm.");
        if (current.IsPendingApproval)
            throw new ConflictException("Lô hàng đang chờ duyệt đơn mua, không thể thay đổi giá hoặc trạng thái bán.");
        if (current.IsSold)
            throw new ConflictException("Lô hàng đã được nhà phân phối mua, không thể thay đổi giá hoặc trạng thái bán.");
        if (request.IsPublished && !current.CanPublish)
            throw new ConflictException(current.IneligibilityReason ?? "Lô hàng chưa đủ điều kiện công bố bán.");

        var offer = await db.BatchSaleOffers.SingleOrDefaultAsync(x => x.ProductBatchId == batchId, ct);
        if (offer is null)
        {
            offer = new BatchSaleOffer { ProductBatchId = batchId };
            db.BatchSaleOffers.Add(offer);
        }
        var source = await db.StockAdjustmentResolutions.AsNoTracking().Where(r => r.State == "RESOLVED" && r.ResolvedBatchWeightKg > 0 && r.StockAdjustment.Inventory.ProductBatchId == batchId)
            .OrderByDescending(r => r.StockAdjustmentId).FirstOrDefaultAsync(ct);
        if (source != null) { offer.SourceStockAdjustmentId = source.StockAdjustmentId; offer.ApprovedRemainderWeightKg = source.ResolvedBatchWeightKg; }
        if (offer.SourceStockAdjustmentId != null) offer.RepricedForAdjustmentId = offer.SourceStockAdjustmentId;
        offer.PricePer100Kg = request.PricePer100Kg;
        offer.PricingMode = SAW.Application.Features.DistributorOrders.WeightPurchasePolicy.Version;
        offer.IsPublished = request.IsPublished;
        offer.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetSaleOfferItemAsync(db, batchId, ct);
        });
    }

    internal static async Task<WarehouseSaleOfferItem> GetSaleOfferItemAsync(AppDbContext db, long batchId, CancellationToken ct)
    {
        var batch = await db.ProductBatches.AsNoTracking()
            .Include(x => x.CropType)
            .Include(x => x.Inventories).ThenInclude(x => x.WarehouseLocation)
            .SingleOrDefaultAsync(x => x.ProductBatchId == batchId, ct)
            ?? throw new NotFoundException("Không tìm thấy lô hàng.");
        var offer = await db.BatchSaleOffers.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ProductBatchId == batchId, ct);
        var latestQc = await db.QcInspections.AsNoTracking()
            .Where(x => x.ProductBatchId == batchId)
            .OrderByDescending(x => x.StartedAt)
            .ThenByDescending(x => x.QcInspectionId)
            .Select(x => new { x.InspectionStatus, x.QcResult, x.QualityGrade, x.StartedAt, x.CompletedAt })
            .FirstOrDefaultAsync(ct);
        var saleOrder = await db.OrderDetails.Where(activeLine => !activeLine.IsCancelled).AsNoTracking()
            .Where(line =>
            line.RequestedProductBatchId == batchId
            && line.PurchaseOrder.PurchasingPolicy == "LEGACY_WHOLE_LOT"
            && line.PurchaseOrder.OrderStatus != "REJECTED"
            && line.PurchaseOrder.OrderStatus != "CANCELLED")
            .OrderByDescending(line => line.PurchaseOrder.CreatedAt)
            .ThenByDescending(line => line.OrderDetailId)
            .Select(line => new { line.PurchaseOrder.OrderStatus, line.UnitPrice })
            .FirstOrDefaultAsync(ct);
        var saleOrderStatus = saleOrder?.OrderStatus;
        var isPendingApproval = saleOrderStatus == "PENDING";
        var isSold = saleOrderStatus is not null && !isPendingApproval;
        var hasCommittedIssue = await db.GoodsIssueDetails.AsNoTracking().AnyAsync(line =>
            line.Inventory.ProductBatchId == batchId && line.GoodsIssue.IssueStatus == "COMMITTED", ct);

        var approvedRemainder = offer?.SourceStockAdjustmentId is { } source && await db.StockAdjustments.AnyAsync(a => a.StockAdjustmentId == source
            && a.RequestKind == "COUNT" && a.AdjustmentStatus == "APPROVED" && a.Inventory.ProductBatchId == batchId, ct) ? offer.ApprovedRemainderWeightKg : null;
        if (approvedRemainder == null) approvedRemainder = await db.StockAdjustmentResolutions.AsNoTracking().Where(r => r.State == "RESOLVED"
            && r.ResolvedBatchWeightKg > 0 && r.StockAdjustment.Inventory.ProductBatchId == batchId).OrderByDescending(r => r.StockAdjustmentId).Select(r => r.ResolvedBatchWeightKg).FirstOrDefaultAsync(ct);
        var available = batch.Inventories.Sum(x => x.AvailableQuantity);
        var reason = SaleIneligibilityReason(batch, latestQc?.InspectionStatus, latestQc?.QcResult,
            latestQc?.QualityGrade, latestQc?.StartedAt, latestQc?.CompletedAt,
            isPendingApproval, isSold, hasCommittedIssue, approvedRemainder);
        reason = await BatchHandlingEligibility.HandlingReasonAsync(db, batchId, ct) ?? reason;
        var publicationSnapshot = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new {
            batch.ProductBatchId, batch.BatchStatus, batch.ExpiryDate, approvedRemainder,
            offer?.WholeLotPrice, offer?.PricePer100Kg, offer?.PricingMode, offer?.IsPublished, offer?.UpdatedAt, offer?.SourceStockAdjustmentId, offer?.RepricedForAdjustmentId,
            Stocks = batch.Inventories.OrderBy(i => i.InventoryId).Select(i => new { i.InventoryId, i.QuantityOnHand, i.ReservedQuantity, i.LastUpdatedAt, i.WarehouseLocation.LocationStatus }),
            Latest = latestQc, Reason = reason }))));
        return new WarehouseSaleOfferItem(
            batch.ProductBatchId, batch.BatchCode, batch.ProductName, batch.CropType.CropName,
            batch.QualityGrade, batch.BatchStatus, approvedRemainder ?? batch.VerifiedWeightInKg ?? batch.WeightInKg,
            available, isSold ? saleOrder!.UnitPrice : offer?.WholeLotPrice, offer?.IsPublished ?? false, reason is null, reason,
            offer?.UpdatedAt, isSold, isPendingApproval, offer?.PricingMode != SAW.Application.Features.DistributorOrders.WeightPurchasePolicy.Version, publicationSnapshot)
        {
            PricePer100Kg = offer?.PricePer100Kg, PricingMode = offer?.PricingMode ?? "LEGACY_WHOLE_LOT",
            OnHandWeightKg = batch.Inventories.Sum(i => i.QuantityOnHand), ReservedWeightKg = batch.Inventories.Sum(i => i.ReservedQuantity),
            IssuedWeightKg = await db.GoodsIssueDetails.Where(d => d.Inventory.ProductBatchId == batchId && d.GoodsIssue.IssueStatus == "COMMITTED").SumAsync(d => (decimal?)d.WeightInKg, ct) ?? 0m
        };
    }

    private static string? SaleIneligibilityReason(
        ProductBatch batch, string? inspectionStatus, string? qcResult, string? qcGrade,
        DateTime? startedAt, DateTime? completedAt, bool isPendingApproval, bool isSold,
        bool hasCommittedIssue, decimal? approvedRemainder = null)
    {
        if (batch.BatchStatus == "DISPOSED") return "Lô hàng đã loại bỏ.";
        if (batch.BatchStatus != "IN_STOCK") return "Lô hàng chưa ở trạng thái đã nhập kho.";
        if (!batch.CropType.IsActive) return "Loại nông sản của lô đang ngừng hoạt động.";
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
        if (batch.ExpiryDate is { } expiry && expiry < today) return "Lô hàng đã hết hạn sử dụng.";
        if (batch.VerifiedWeightInKg is null or <= 0) return "Lô hàng chưa có khối lượng nhập kho hợp lệ.";
        if (batch.Inventories.Count == 0) return "Lô hàng chưa có tồn kho.";
        if (batch.Inventories.Any(x => x.Unit != "kg")) return "Đơn vị tồn kho của lô phải là kg.";
        if (batch.Inventories.Any(x => x.WarehouseLocation.LocationStatus != "ACTIVE")) return "Vị trí chứa lô không hoạt động.";
        if (batch.Inventories.Sum(x => x.AvailableQuantity) <= 0) return "Lô hàng chưa còn tồn khả dụng để chào bán.";
        if (isPendingApproval) return "Lô hàng đang chờ duyệt đơn mua.";
        if (isSold) return "Lô hàng đã được nhà phân phối mua.";
        if (inspectionStatus != "COMPLETED" || completedAt < startedAt || qcResult != "PASS")
            return "Lô hàng chưa hoàn tất kiểm định đạt yêu cầu.";
        if (qcGrade != batch.QualityGrade || qcGrade is not ("A" or "B" or "C" or "D" or "E"))
            return "Hạng chất lượng của lô không đủ điều kiện bán.";
        return null;
    }

    public async Task<WarehouseDistributorOrderPage> GetDistributorOrdersAsync(string? status, int page, int pageSize, CancellationToken ct, string? search = null)
    {
        page = Math.Clamp(page, 1, 1000); pageSize = Math.Clamp(pageSize, 1, 100);
        var query = db.PurchaseOrders.AsNoTracking().Include(o => o.Distributor).Include(o => o.OrderDetails.Where(activeLine => !activeLine.IsCancelled)).ThenInclude(d => d.CropType).AsQueryable();
        var normalizedStatus = status?.Trim().ToUpperInvariant();
        if (normalizedStatus == "HISTORY") query = query.Where(o => o.OrderStatus != "PENDING");
        else if (!string.IsNullOrEmpty(normalizedStatus)) query = query.Where(o => o.OrderStatus == normalizedStatus);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(o => o.OrderCode.Contains(term) || o.Distributor.DistributorName.Contains(term));
        }
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.PurchaseOrderId).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var items = new List<WarehouseDistributorOrderSummary>(rows.Count);
        foreach (var order in rows)
        {
            var detail = await ToOrderDetail(order, ct);
            items.Add(new WarehouseDistributorOrderSummary(order.PurchaseOrderId, order.OrderCode, order.OrderStatus,
                order.Distributor.DistributorName, order.OrderDetails.Where(activeLine => !activeLine.IsCancelled).Count(), order.TotalAmount, order.CreatedAt,
                detail.StockAvailable));
        }
        return new(items, total, page, pageSize);
    }

    public async Task<WarehouseDistributorOrderDetail> GetDistributorOrderAsync(long id, CancellationToken ct)
    {
        var order = await db.PurchaseOrders.AsNoTracking().Include(o => o.Distributor).ThenInclude(d => d.Account).Include(o => o.OrderDetails.Where(activeLine => !activeLine.IsCancelled)).ThenInclude(d => d.CropType).Include(o => o.OrderDetails.Where(activeLine => !activeLine.IsCancelled)).ThenInclude(d => d.RequestedProductBatch).SingleOrDefaultAsync(o => o.PurchaseOrderId == id, ct)
            ?? throw new NotFoundException("Không tìm thấy đơn nhà phân phối.");
        var history = await db.OrderStatusHistories.AsNoTracking().Where(h => h.PurchaseOrderId == id)
            .OrderBy(h => h.ChangedAt).ThenBy(h => h.OrderStatusHistoryId)
            .Select(h => new WarehouseOrderEvent(h.OldStatus, h.NewStatus, h.ChangedAt, h.ChangeReason,
                h.ChangedByAccount == null ? null : h.ChangedByAccount.FullName)).ToListAsync(ct);
        return (await ToOrderDetail(order, ct)) with
        {
            DistributorCode = order.Distributor.DistributorCode,
            ReceiverName = new[] { order.Distributor.ContactPerson, order.Distributor.Account?.FullName, order.Distributor.DistributorName }
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim(),
            ApprovedAt = order.ApprovedAt, ReceivedAt = order.ReceivedAt,
            RejectionReason = order.RejectionReason, History = history
        };
    }

    public async Task<WarehouseDistributorOrderDetail> ApproveDistributorOrderAsync(int actorAccountId, long id, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        var firstAttempt = true;
        await strategy.ExecuteAsync(async () =>
        {
        if (!firstAttempt) db.ChangeTracker.Clear(); firstAttempt = false;
        // Serialize rejection with approval so a pending order can transition only once.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"EXEC sys.sp_set_session_context @key=N'AccountID', @value={actorAccountId}", ct);
        try
        {
        await db.Database.ExecuteSqlRawAsync("SELECT COUNT_BIG(*) FROM INVENTORY WITH (TABLOCKX,HOLDLOCK)", ct);
        var order = await db.PurchaseOrders.Include(o => o.Distributor).Include(o => o.OrderDetails.Where(activeLine => !activeLine.IsCancelled)).ThenInclude(d => d.CropType).Include(o => o.OrderDetails.Where(activeLine => !activeLine.IsCancelled)).ThenInclude(d => d.RequestedProductBatch).SingleOrDefaultAsync(o => o.PurchaseOrderId == id, ct)
            ?? throw new NotFoundException("Không tìm thấy đơn nhà phân phối.");
        if (await BatchHandlingEligibility.OrderHeldAsync(db, id, ct)) throw new ConflictException("Đơn đang tạm dừng xử lý điều chỉnh tồn.");
        if (order.OrderStatus != "PENDING") throw new ConflictException("Đơn đã được xử lý hoặc đã bị hủy, không thể duyệt lại.");
        if (order.Distributor.HasOverdueBalance) throw new ConflictException("Không thể duyệt đơn của nhà phân phối đang có công nợ quá hạn.");
        var detail = await ToOrderDetail(order, ct);
        if (!detail.StockAvailable) throw new ConflictException("Tồn kho đủ điều kiện hiện tại không đủ để phê duyệt đơn.");

        if (order.OrderDetails.Where(activeLine => !activeLine.IsCancelled).Count() == 0 || order.OrderDetails.Where(activeLine => !activeLine.IsCancelled).Any(line => line.RequestedProductBatchId is null
                || (line.AgreedPricePer100Kg is null ? line.RequestedQuantity != 1 || line.Unit != "Lô" : line.RequestedQuantity != line.RequestedWeightKg || line.Unit != "kg")))
            throw new ConflictException("Chỉ có thể phê duyệt đơn mua nguyên lô hợp lệ.");

        foreach (var line in order.OrderDetails)
        {
            await BatchHandlingEligibility.ValidateAdjustedSaleAsync(db, line.RequestedProductBatchId!.Value, line.RequestedWeightKg, ct);
            var approvedWeight = line.AgreedPricePer100Kg != null
                ? await db.WeightOrderAmendments.Where(m => m.OrderDetailId == line.OrderDetailId && m.State == "ACCEPTED")
                    .OrderByDescending(m => m.Id).Select(m => (decimal?)m.FulfillableWeightKg).FirstOrDefaultAsync(ct) ?? line.RequestedWeightKg
                : line.RequestedWeightKg;
            if (approvedWeight <= 0) throw new ConflictException("Khối lượng lô phải lớn hơn 0.");
            if (line.UnitPrice <= 0) throw new ConflictException("Giá nguyên lô trong đơn không hợp lệ.");
            var available = detail.Lines.First(x => x.OrderDetailId == line.OrderDetailId).AvailableWeightKg;
            if (approvedWeight > available) throw new ConflictException("Khối lượng duyệt vượt tồn khả dụng.");
            line.ApprovedQuantity = line.AgreedPricePer100Kg != null ? approvedWeight : line.RequestedQuantity;
            line.ApprovedWeightKg = approvedWeight;
        }
        // UnitPrice is the whole-lot price captured when the order was submitted.
        // Approval keeps that price unchanged; weight is used only for stock validation.
        order.SubtotalAmount = order.OrderDetails.Where(activeLine => !activeLine.IsCancelled).Sum(line => line.UnitPrice);
        order.TotalAmount = order.SubtotalAmount + order.TaxAmount;
        order.OrderStatus = "APPROVED"; order.ApprovedAt = DateTime.UtcNow; order.ApprovedByAccountId = actorAccountId; order.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return await ToOrderDetail(order, ct);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_set_session_context @key=N'AccountID', @value=NULL", CancellationToken.None);
        }
        });
        // UC56 follows a committed approval. An unavailable allocation rolls back independently,
        // leaving APPROVED visible to staff as waiting for allocation, never a half-RESERVED order.
        await allocator.TryReserveAsync(id, actorAccountId, ct);
        return await GetDistributorOrderAsync(id, ct);
    }

    public async Task<WarehouseDistributorOrderDetail> RejectDistributorOrderAsync(int actorAccountId, long id, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ConflictException("Vui lòng nhập lý do từ chối đơn.");
        var strategy = db.Database.CreateExecutionStrategy();
        var firstAttempt = true;
        return await strategy.ExecuteAsync(async () =>
        {
        if (!firstAttempt) db.ChangeTracker.Clear(); firstAttempt = false;
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var order = await db.PurchaseOrders.Include(o => o.Distributor).Include(o => o.OrderDetails.Where(activeLine => !activeLine.IsCancelled)).ThenInclude(d => d.CropType).Include(o => o.OrderDetails.Where(activeLine => !activeLine.IsCancelled)).ThenInclude(d => d.RequestedProductBatch).SingleOrDefaultAsync(o => o.PurchaseOrderId == id, ct)
                ?? throw new NotFoundException("Không tìm thấy đơn nhà phân phối.");
            if (order.OrderStatus != "PENDING") throw new ConflictException("Đơn đã được xử lý, không thể từ chối lại.");
            var holds = await db.InventoryReservations.Where(r => r.OrderDetail.PurchaseOrderId == id && r.ReleasedAt == null
                && (r.ReservationStatus == "RESERVED" || r.ReservationStatus == "PARTIALLY_PICKED" || r.ReservationStatus == "PICKED")).ToListAsync(ct);
            foreach (var hold in holds) { hold.ReservationStatus = "RELEASED"; hold.ReleasedAt = DateTime.UtcNow; }
            order.OrderStatus = "REJECTED"; order.RejectedAt = DateTime.UtcNow; order.RejectionReason = reason.Trim(); order.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return await ToOrderDetail(order, ct);
        });
    }

    private async Task<WarehouseDistributorOrderDetail> ToOrderDetail(SAW.Domain.Entities.PurchaseOrder order, CancellationToken ct)
    {
        var cropIds = order.OrderDetails.Where(activeLine => !activeLine.IsCancelled).Where(d => d.RequestedProductBatchId == null).Select(d => d.CropTypeId).ToList();
        var batchIds = order.OrderDetails.Where(activeLine => !activeLine.IsCancelled).Where(d => d.RequestedProductBatchId != null).Select(d => d.RequestedProductBatchId!.Value).ToList();
        var today = SAW.Domain.Common.VietnamTime.Today;
        var stock = await db.Inventories.AsNoTracking().Where(i => !BatchHandlingEligibility.PendingHandlingBatches(db).Contains(i.ProductBatchId) && (batchIds.Contains(i.ProductBatchId) || cropIds.Contains(i.ProductBatch.CropTypeId)) && i.ProductBatch.BatchStatus == "IN_STOCK" && (i.ProductBatch.ExpiryDate == null || i.ProductBatch.ExpiryDate >= today)).GroupBy(i => new { i.ProductBatchId, i.ProductBatch.CropTypeId }).Select(g => new { g.Key.ProductBatchId, g.Key.CropTypeId, Available = g.Sum(i => i.AvailableQuantity) }).ToListAsync(ct);
        var ownHolds = await db.InventoryReservations.AsNoTracking().Where(r => r.OrderDetail.PurchaseOrderId == order.PurchaseOrderId
            && r.ReleasedAt == null && (r.ReservationStatus == "RESERVED" || r.ReservationStatus == "PARTIALLY_PICKED" || r.ReservationStatus == "PICKED"))
            .GroupBy(r => r.OrderDetailId).Select(g => new { Id = g.Key, Kg = g.Sum(r => r.ReservedQuantity) }).ToDictionaryAsync(x => x.Id, x => x.Kg, ct);
        var acceptedTargets = await db.WeightOrderAmendments.AsNoTracking().Where(m => m.OrderDetail.PurchaseOrderId == order.PurchaseOrderId && m.State == "ACCEPTED")
            .OrderByDescending(m => m.Id).ToListAsync(ct);
        var lines = order.OrderDetails.Where(activeLine => !activeLine.IsCancelled).Select(d => { var available = stock.Where(s => d.RequestedProductBatchId.HasValue ? s.ProductBatchId == d.RequestedProductBatchId : s.CropTypeId == d.CropTypeId).Sum(s => s.Available)
            + (d.AgreedPricePer100Kg != null ? ownHolds.GetValueOrDefault(d.OrderDetailId) : 0m);
            var effectiveWeight = acceptedTargets.FirstOrDefault(m => m.OrderDetailId == d.OrderDetailId)?.FulfillableWeightKg ?? d.RequestedWeightKg;
            return new WarehouseDistributorOrderLine(d.OrderDetailId, d.RequestedProductBatch?.ProductName ?? d.CropType.CropName, d.RequestedProductBatch?.BatchCode, effectiveWeight, available, d.UnitPrice, d.ApprovedWeightKg, available >= effectiveWeight)
                { AgreedPricePer100Kg = d.AgreedPricePer100Kg, ReservedWeightKg = ownHolds.GetValueOrDefault(d.OrderDetailId) }; }).ToList();
        var adjustments = await db.StockAdjustmentResolutions.AsNoTracking().Where(r => r.PurchaseOrderId == order.PurchaseOrderId).OrderByDescending(r => r.StockAdjustmentId).Select(r => new WarehouseOrderAdjustment(r.StockAdjustmentId, r.StockAdjustment.AdjustmentCode, r.State)).ToListAsync(ct);
        return new(order.PurchaseOrderId, order.OrderCode, order.OrderStatus, order.Distributor.DistributorName, order.TotalAmount, order.CreatedAt, order.ExpectedDeliveryDate, order.DeliveryAddress, order.ContactPhone, order.OrderNote, lines.All(l => l.StockAvailable), lines, order.CancellationReason, adjustments);
    }
    public async Task<WarehouseInventoryLevelChart> GetLevelChartAsync(CancellationToken ct)
    {
        var locations = await GetLocationLevelsAsync(ct);

        return new WarehouseInventoryLevelChart(
            locations.Sum(location => location.QuantityOnHandKg),
            locations.Sum(location => location.AvailableQuantityKg),
            locations.Sum(location => location.ReservedQuantityKg),
            locations.Count(location => location.LocationStatus == "ACTIVE"),
            locations.Sum(location => location.LowStockItemCount),
            DateTime.UtcNow,
            locations);
    }

    public async Task<WarehouseCapacityChart> GetCapacityChartAsync(CancellationToken ct)
    {
        var inventoryLocations = await GetLocationLevelsAsync(ct);
        var locations = inventoryLocations.Where(location => location.LocationStatus == "ACTIVE").Select(location =>
        {
            var available = location.MaxWeightKg.HasValue
                ? Math.Max(location.MaxWeightKg.Value - location.QuantityOnHandKg, 0)
                : (decimal?)null;
            var status = !location.MaxWeightKg.HasValue ? "UNCONFIGURED" : location.UtilizationPercent switch
            {
                > 100 => "OVERCROWDED",
                >= 90 => "NEAR_CAPACITY",
                _ => "AVAILABLE"
            };
            return new WarehouseCapacityLocation(
                location.LocationId,
                location.LocationCode,
                location.ZoneName,
                location.QuantityOnHandKg,
                location.MaxWeightKg,
                available,
                location.UtilizationPercent,
                status);
        }).ToList();

        var used = locations.Sum(location => location.UsedWeightKg);
        var configuredCapacity = locations.Sum(location => location.MaxWeightKg ?? 0);
        return new WarehouseCapacityChart(
            used,
            configuredCapacity,
            Math.Max(configuredCapacity - used, 0),
            configuredCapacity > 0 ? Math.Round(used / configuredCapacity * 100, 1) : 0,
            locations.Count(location => location.Status == "NEAR_CAPACITY"),
            locations.Count(location => location.Status == "OVERCROWDED"),
            DateTime.UtcNow,
            locations);
    }

    public async Task<ProductQualityDistributionChart> GetQualityDistributionChartAsync(CancellationToken ct)
    {
        var rawGrades = await db.Inventories
            .AsNoTracking()
            .Where(inventory => inventory.QuantityOnHand > 0)
            .GroupBy(inventory => inventory.ProductBatch.QualityGrade ?? "UNGRADED")
            .Select(group => new
            {
                Grade = group.Key,
                BatchCount = group.Select(inventory => inventory.ProductBatchId).Distinct().Count(),
                QuantityOnHandKg = group.Sum(inventory => inventory.QuantityOnHand)
            })
            .OrderByDescending(item => item.QuantityOnHandKg)
            .ToListAsync(ct);

        var totalBatchCount = await db.Inventories
            .AsNoTracking()
            .Where(inventory => inventory.QuantityOnHand > 0)
            .Select(inventory => inventory.ProductBatchId)
            .Distinct()
            .CountAsync(ct);
        var totalQuantity = rawGrades.Sum(item => item.QuantityOnHandKg);
        var grades = rawGrades.Select(item => new ProductQualityDistributionItem(
            item.Grade,
            item.BatchCount,
            item.QuantityOnHandKg,
            totalQuantity > 0 ? Math.Round(item.QuantityOnHandKg / totalQuantity * 100, 1) : 0)).ToList();
        var ungradedCount = rawGrades
            .Where(item => item.Grade == "UNGRADED")
            .Sum(item => item.BatchCount);

        return new ProductQualityDistributionChart(
            totalBatchCount,
            totalQuantity,
            Math.Max(totalBatchCount - ungradedCount, 0),
            ungradedCount,
            grades.FirstOrDefault(item => item.Grade != "UNGRADED")?.Grade,
            DateTime.UtcNow,
            grades);
    }

    private Task<List<InventoryLocationLevel>> GetLocationLevelsAsync(CancellationToken ct) =>
        db.WarehouseLocations
            .AsNoTracking()
            .OrderBy(location => location.LocationCode)
            .Select(location => new InventoryLocationLevel(
                location.WarehouseLocationId,
                location.LocationCode,
                location.ZoneName,
                location.RackName,
                location.BinName,
                location.LocationStatus,
                location.Inventories.Sum(inventory => (decimal?)inventory.QuantityOnHand) ?? 0,
                location.Inventories.Sum(inventory => (decimal?)inventory.ReservedQuantity) ?? 0,
                location.Inventories.Sum(inventory => (decimal?)inventory.AvailableQuantity) ?? 0,
                location.MaxWeightKg,
                location.MaxWeightKg.HasValue && location.MaxWeightKg.Value > 0
                    ? Math.Round(((location.Inventories.Sum(inventory => (decimal?)inventory.QuantityOnHand) ?? 0)
                        / location.MaxWeightKg.Value) * 100, 1)
                    : null,
                location.Inventories.Count(inventory => inventory.QuantityOnHand > 0),
                location.Inventories.Count(inventory =>
                    inventory.ProductBatch.CropType.SafetyStockLevelKg.HasValue &&
                    inventory.AvailableQuantity <= inventory.ProductBatch.CropType.SafetyStockLevelKg.Value),
                location.Inventories.Max(inventory => (DateTime?)inventory.LastUpdatedAt)))
            .ToListAsync(ct);
}
