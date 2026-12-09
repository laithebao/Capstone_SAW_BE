using System.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;
using SAW.Infrastructure.Repositories.Suppliers;

namespace SAW.Infrastructure.Repositories;

public sealed class DistributorOrderRepository(DbContextOptions<AppDbContext> options,
    IHttpContextAccessor accessor, TimeProvider? timeProvider = null) : IDistributorOrderRepository
{
    private AppDbContext Context() => new(options, accessor);
    public async Task<DistributorDashboard> DashboardAsync(int accountId, CancellationToken ct)
    {
        await using var db = Context();
        var owner = await OwnerAsync(db, accountId, ct);
        var rows = db.PurchaseOrders.AsNoTracking().Where(o => o.DistributorId == owner.DistributorId);
        // Aggregate all owned orders, independently of list pagination. Receipt confirmation defines success.
        var totals = await rows.GroupBy(o => o.DistributorId).Select(g => new
        {
            Pending = g.Count(o => o.OrderStatus == "PENDING"),
            Successful = g.Count(o => o.OrderStatus == "DELIVERED"
                || o.OrderStatus == DeliveryRefusalRules.PartialStatus && o.ReceivedAt != null),
            Cancelled = g.Count(o => o.OrderStatus == "CANCELLED"),
            Spent = g.Sum(o => o.OrderStatus == "DELIVERED" ? o.TotalAmount : 0m)
        }).SingleOrDefaultAsync(ct);
        var acceptedPartialValue = await db.OrderDetails.Where(l => !l.IsCancelled && l.PurchaseOrder.DistributorId == owner.DistributorId
            && l.PurchaseOrder.OrderStatus == DeliveryRefusalRules.PartialStatus && l.PurchaseOrder.ReceivedAt != null
            && !db.OrderDeliveryRefusalLots.Any(r => r.OrderDetailId == l.OrderDetailId))
            .SumAsync(l => (decimal?)(l.UnitPrice + l.TaxAmount), ct) ?? 0m;
        var recent = await rows.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.PurchaseOrderId).Take(4)
            .Select(o => new DistributorOrderSummary(o.PurchaseOrderId, o.OrderCode, o.OrderStatus,
                o.OrderDetails.Count(l => !l.IsCancelled), o.TotalAmount, o.CreatedAt, o.ExpectedDeliveryDate, o.AdjustmentVersion != o.ConfirmedAdjustmentVersion || db.WeightOrderAmendments.Any(a => a.OrderDetail.PurchaseOrderId == o.PurchaseOrderId && a.State == "PENDING_CUSTOMER") ? "PENDING_CUSTOMER" : db.StockAdjustmentResolutions.Where(r => r.PurchaseOrderId == o.PurchaseOrderId && r.State != "RESOLVED" && r.State != "CLEARED" && r.State != "REPLACED").OrderByDescending(r => r.StockAdjustmentId).Select(r => r.State).FirstOrDefault())).ToListAsync(ct);
        return new(totals?.Pending ?? 0, totals?.Successful ?? 0, totals?.Cancelled ?? 0, (totals?.Spent ?? 0m) + acceptedPartialValue, recent);
    }
    private static async Task<Distributor> OwnerAsync(AppDbContext db, int accountId, CancellationToken ct) =>
        await db.Distributors.AsNoTracking().SingleOrDefaultAsync(d => d.AccountId == accountId
            && d.ProfileStatus == "ACTIVE" && d.Account.AccountStatus == "ACTIVE", ct)
        ?? throw new ForbiddenException("Hồ sơ nhà phân phối chưa hoạt động.");

    private static IQueryable<BatchSaleOffer> Saleable(AppDbContext db)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
        return db.BatchSaleOffers.AsNoTracking().Where(o => o.IsPublished && o.PricingMode == WeightPurchasePolicy.Version && o.PricePer100Kg > 0
            && !BatchHandlingEligibility.PendingHandlingBatches(db).Contains(o.ProductBatchId)
            && o.ProductBatch.BatchStatus == "IN_STOCK"
            && o.ProductBatch.CropType.IsActive
            && (o.ProductBatch.ExpiryDate == null || o.ProductBatch.ExpiryDate >= today)
            && o.ProductBatch.VerifiedWeightInKg > 0
            && db.Inventories.Any(i => i.ProductBatchId == o.ProductBatchId)
            && !db.Inventories.Any(i => i.ProductBatchId == o.ProductBatchId
                && (i.Unit != "kg" || i.WarehouseLocation.LocationStatus != "ACTIVE"))
            && db.Inventories.Where(i => i.ProductBatchId == o.ProductBatchId).Sum(i => i.AvailableQuantity) > 0
            // Unreserved pending legacy purchases must retain their original whole-lot obligation.
            && !db.OrderDetails.Any(l => l.RequestedProductBatchId == o.ProductBatchId
                && l.PurchaseOrder.PurchasingPolicy == "LEGACY_WHOLE_LOT"
                && l.PurchaseOrder.OrderStatus != "REJECTED" && l.PurchaseOrder.OrderStatus != "CANCELLED"
                && l.PurchaseOrder.OrderStatus != "DELIVERED" && l.PurchaseOrder.OrderStatus != "ISSUED")
            && db.QcInspections.Where(q => q.ProductBatchId == o.ProductBatchId)
                .OrderByDescending(q => q.StartedAt).ThenByDescending(q => q.QcInspectionId).Take(1)
                .Any(q => q.InspectionStatus == "COMPLETED" && q.CompletedAt >= q.StartedAt && q.QcResult == "PASS"
                    && q.QualityGrade == o.ProductBatch.QualityGrade
                    && (q.QualityGrade == "A" || q.QualityGrade == "B" || q.QualityGrade == "C" || q.QualityGrade == "D" || q.QualityGrade == "E")));
    }

    public async Task<DistributorPage<PublicCatalogLot>> PublicCatalogAsync(DistributorQuery query, CancellationToken ct)
    {
        await using var db = Context();
        var rows = Saleable(db);
        if (!string.IsNullOrWhiteSpace(query.Search)) rows = rows.Where(o => o.ProductBatch.BatchCode.Contains(query.Search)
            || o.ProductBatch.ProductName.Contains(query.Search) || o.ProductBatch.CropType.CropName.Contains(query.Search));
        var total = await rows.CountAsync(ct);
        var items = await rows.OrderByDescending(o => o.UpdatedAt).ThenByDescending(o => o.ProductBatchId)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(o => new PublicCatalogLot(o.ProductBatchId, o.ProductBatch.BatchCode, o.ProductBatch.ProductName,
                o.ProductBatch.CropType.CropName, o.ProductBatch.QualityGrade, o.ProductBatch.ExpiryDate,
                o.ProductBatch.Inventories.Sum(i => i.AvailableQuantity), 0m, null)
                { PricePer100Kg = o.PricePer100Kg, PricingMode = o.PricingMode }).ToListAsync(ct);
        var images = await SupplierFileLinks.CatalogImageUrls(db, items.Select(lot => lot.BatchId), ct);
        items = items.Select(lot => lot with { ImageUrl = images.GetValueOrDefault(lot.BatchId) }).ToList();
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<DistributorPage<CatalogLot>> CatalogAsync(int accountId, DistributorQuery query, CancellationToken ct,
        CatalogSort sort = CatalogSort.Newest)
    {
        await using var db = Context();
        await OwnerAsync(db, accountId, ct);
        var rows = Saleable(db);
        if (!string.IsNullOrWhiteSpace(query.Search)) rows = rows.Where(o => o.ProductBatch.BatchCode.Contains(query.Search)
            || o.ProductBatch.ProductName.Contains(query.Search) || o.ProductBatch.CropType.CropName.Contains(query.Search));
        var total = await rows.CountAsync(ct);
        var sorted = sort switch
        {
            CatalogSort.PriceAscending => rows.OrderBy(o => o.PricePer100Kg),
            CatalogSort.PriceDescending => rows.OrderByDescending(o => o.PricePer100Kg),
            _ => rows.OrderByDescending(o => o.UpdatedAt)
        };
        var items = await sorted.ThenByDescending(o => o.ProductBatchId)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(o => new CatalogLot(o.ProductBatchId, o.ProductBatch.BatchCode, o.ProductBatch.ProductName,
                o.ProductBatch.CropType.CropName, o.ProductBatch.Supplier.SupplierName, o.ProductBatch.GrowingArea.AreaName,
                o.ProductBatch.QualityGrade, o.ProductBatch.HarvestDate, o.ProductBatch.ExpiryDate,
                o.ProductBatch.Inventories.Sum(i => i.AvailableQuantity), 0m, null)
                { PricePer100Kg = o.PricePer100Kg, PricingMode = o.PricingMode }).ToListAsync(ct);
        var images = await SupplierFileLinks.CatalogImageUrls(db, items.Select(lot => lot.BatchId), ct);
        items = items.Select(lot => lot with { ImageUrl = images.GetValueOrDefault(lot.BatchId) }).ToList();
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<DistributorLotDetail> LotAsync(int accountId, long id, CancellationToken ct)
    {
        await using var db = Context();
        var owner = await OwnerAsync(db, accountId, ct);
        var saleable = await Saleable(db).AnyAsync(o => o.ProductBatchId == id, ct);
        // An ordered lot remains readable by its buyer after reservation/issue, but never becomes purchasable again.
        if (!saleable && !await db.OrderDetails.AnyAsync(l => l.RequestedProductBatchId == id
                && l.PurchaseOrder.DistributorId == owner.DistributorId, ct))
            throw new NotFoundException("Lô hàng không còn được chào bán hoặc không thuộc đơn hàng của bạn.");
        var lot = await db.ProductBatches.AsNoTracking().Include(b => b.CropType).Include(b => b.Supplier)
            .Include(b => b.GrowingArea).SingleOrDefaultAsync(b => b.ProductBatchId == id, ct)
            ?? throw new NotFoundException("Không tìm thấy lô hàng.");
        var offer = await db.BatchSaleOffers.AsNoTracking().SingleOrDefaultAsync(o => o.ProductBatchId == id, ct);
        var price = offer?.PricingMode == "LEGACY_WHOLE_LOT" ? offer.WholeLotPrice : (decimal?)null;
        var available = await db.Inventories.Where(i => i.ProductBatchId == id && i.Unit == "kg" && i.WarehouseLocation.LocationStatus == "ACTIVE").SumAsync(i => (decimal?)i.AvailableQuantity, ct) ?? 0m;
        var qc = await db.QcInspections.AsNoTracking()
            .Include(q => q.InspectionStandardVersion).ThenInclude(v => v.InspectionStandardSet)
            .Where(q => q.ProductBatchId == id)
            .OrderByDescending(q => q.StartedAt).ThenByDescending(q => q.QcInspectionId).FirstOrDefaultAsync(ct);
        var images = await SupplierFileLinks.CatalogImageUrls(db, [id], ct);
        return new DistributorLotDetail(lot.ProductBatchId, lot.BatchCode, lot.ProductName, lot.CropType.CropName, lot.CropType.CategoryName,
            lot.Supplier.SupplierName, lot.GrowingArea.AreaName, lot.GrowingArea.Province ?? "", lot.GrowingArea.District ?? "", lot.GrowingArea.Ward ?? "",
            lot.QualityGrade, lot.HarvestDate, lot.ExpiryDate, available, price, lot.BatchStatus,
            saleable, lot.VerifiedPackagingType ?? lot.PackagingType, lot.VerifiedPackageCount ?? lot.PackageCount,
            lot.VerifiedPackageUnitWeightKg ?? lot.PackageUnitWeightKg, lot.ExpectedMinTempC, lot.ExpectedMaxTempC,
            lot.ExpectedMinHumidityPct, lot.ExpectedMaxHumidityPct, qc?.QcResult,
            qc?.CompletedAt is { } completed ? Utc(completed) : null,
            qc?.InspectionStandardVersion.InspectionStandardSet.StandardName,
            qc?.InspectionStandardVersion.VersionNo, images.GetValueOrDefault(id)) { PricePer100Kg = offer?.PricePer100Kg, PricingMode = offer?.PricingMode ?? "LEGACY_WHOLE_LOT" };
    }

    public async Task<bool> CanViewLotAsync(int accountId, long id, CancellationToken ct)
    {
        await using var db = Context();
        var owner = await OwnerAsync(db, accountId, ct);
        return await Saleable(db).AnyAsync(o => o.ProductBatchId == id, ct)
            || await db.OrderDetails.AnyAsync(l => l.RequestedProductBatchId == id
                && l.PurchaseOrder.DistributorId == owner.DistributorId, ct);
    }

    public async Task<DistributorPage<DistributorOrderSummary>> ListAsync(int accountId, DistributorQuery query, CancellationToken ct)
    {
        await using var db = Context();
        var owner = await OwnerAsync(db, accountId, ct);
        var rows = db.PurchaseOrders.AsNoTracking().Where(o => o.DistributorId == owner.DistributorId);
        if (!string.IsNullOrWhiteSpace(query.Search)) rows = rows.Where(o => o.OrderCode.Contains(query.Search)
            || o.OrderDetails.Any(l => l.RequestedProductBatch != null &&
                (l.RequestedProductBatch.BatchCode.Contains(query.Search) || l.RequestedProductBatch.ProductName.Contains(query.Search))));
        if (!string.IsNullOrEmpty(query.Status)) rows = rows.Where(o => o.OrderStatus == query.Status);
        // Orders are written in UTC; calendar filters use Vietnam local dates.
        if (query.FromDate is { } from) { var start = from.ToDateTime(TimeOnly.MinValue).AddHours(-7); rows = rows.Where(o => o.CreatedAt >= start); }
        if (query.ToDate is { } to) { var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue).AddHours(-7); rows = rows.Where(o => o.CreatedAt < end); }
        var total = await rows.CountAsync(ct);
        var items = await rows.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.PurchaseOrderId)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(o => new DistributorOrderSummary(o.PurchaseOrderId, o.OrderCode, o.OrderStatus,
                o.OrderDetails.Count(l => !l.IsCancelled), o.TotalAmount, o.CreatedAt, o.ExpectedDeliveryDate, o.AdjustmentVersion != o.ConfirmedAdjustmentVersion || db.WeightOrderAmendments.Any(a => a.OrderDetail.PurchaseOrderId == o.PurchaseOrderId && a.State == "PENDING_CUSTOMER") ? "PENDING_CUSTOMER" : db.StockAdjustmentResolutions.Where(r => r.PurchaseOrderId == o.PurchaseOrderId && r.State != "RESOLVED" && r.State != "CLEARED" && r.State != "REPLACED").OrderByDescending(r => r.StockAdjustmentId).Select(r => r.State).FirstOrDefault())).ToListAsync(ct);
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<DistributorOrderDetail> GetAsync(int accountId, long id, CancellationToken ct)
    {
        await using var db = Context();
        var owner = await OwnerAsync(db, accountId, ct);
        var order = await db.PurchaseOrders.AsNoTracking().Include(o => o.OrderDetails).ThenInclude(l => l.RequestedProductBatch)
            .Include(o => o.StatusHistories).AsSplitQuery()
            .SingleOrDefaultAsync(o => o.PurchaseOrderId == id && o.DistributorId == owner.DistributorId, ct)
            ?? throw new NotFoundException("Không tìm thấy đơn hàng của bạn.");
        var refusedLines = (await db.OrderDeliveryRefusalLots.Where(r => r.OrderDetail.PurchaseOrderId == id)
            .Select(r => r.OrderDetailId).ToListAsync(ct)).ToHashSet();
        var cancel = order.OrderStatus == "PENDING" && !await HasProcessingAsync(db, id, ct) && !await BatchHandlingEligibility.OrderHeldAsync(db, id, ct);
        var receipt = await CanReceiveAsync(db, order, ct);
        var accepted = await db.WeightOrderAmendments.Where(a => a.OrderDetail.PurchaseOrderId == id && a.State == "ACCEPTED")
            .OrderByDescending(a => a.Id).ToListAsync(ct);
        return new(order.PurchaseOrderId, order.OrderCode, order.OrderStatus, order.DeliveryAddress, order.ContactPhone,
            order.ExpectedDeliveryDate, order.OrderNote, order.TotalAmount, Utc(order.CreatedAt),
            order.ApprovedAt is { } at ? Utc(at) : null, order.RejectionReason, order.CancellationReason,
            order.ReceivedAt is { } received ? Utc(received) : null, cancel, receipt,
            order.OrderDetails.OrderBy(l => l.OrderDetailId).Select(l => new DistributorOrderLine(
                l.RequestedProductBatchId ?? 0, l.RequestedProductBatch?.BatchCode ?? "", l.RequestedProductBatch?.ProductName ?? "",
                l.IsCancelled ? 0 : l.ApprovedWeightKg > 0 ? l.ApprovedWeightKg : accepted.FirstOrDefault(a => a.OrderDetailId == l.OrderDetailId)?.FulfillableWeightKg ?? l.RequestedWeightKg, l.IsCancelled ? 0 : l.UnitPrice, l.RequestedWeightKg,
                l.AgreedPricePer100Kg is { } rate ? WeightPurchasePolicy.Total(l.OriginalAgreedWeightKg ?? l.RequestedWeightKg, rate)
                    : db.OrderAmendments.Where(a => a.OrderDetailId == l.OrderDetailId).OrderBy(a => a.OrderAmendmentId).Select(a => (decimal?)a.PreviousWholeLotPrice).FirstOrDefault() ?? l.UnitPrice,
                refusedLines.Contains(l.OrderDetailId)) { AgreedPricePer100Kg = l.AgreedPricePer100Kg, IsCancelled = l.IsCancelled, CancellationReason = l.CancellationReason }).ToList(),
            order.StatusHistories.OrderBy(h => h.ChangedAt).ThenBy(h => h.OrderStatusHistoryId)
                .Select(h => new DistributorOrderEvent(h.OldStatus, h.NewStatus, Utc(h.ChangedAt), h.ChangeReason)).ToList());
    }

    public async Task<DistributorOrderDetail> CreateAsync(int accountId, CreateDistributorOrderRequest request, CancellationToken ct)
    {
        if (request.AcceptedPolicyVersion != WeightPurchasePolicy.Version)
            throw new BadRequestException("Cần đọc và chấp thuận chính sách mua theo kg, xử lý hao hụt và giao đủ các dòng hàng trước khi đặt.");
        var payloadHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            System.Text.Json.JsonSerializer.Serialize(new { Lots = request.Lots.OrderBy(l => l.BatchId), request.DeliveryAddress, request.ContactPhone, request.ExpectedDeliveryDate, request.Note, request.AcceptedPolicyVersion }))));
        var id = await TransactionAsync(accountId, async db =>
        {
            var owner = await OwnerAsync(db, accountId, ct);
            var existing = await db.PurchaseOrders.SingleOrDefaultAsync(o => o.RequestId == request.RequestId && o.DistributorId == owner.DistributorId, ct);
            if (existing is not null)
            {
                if (existing.RequestPayloadHash != payloadHash) throw new ConflictException("Mã yêu cầu đã được dùng với nội dung khác.");
                return existing.PurchaseOrderId;
            }
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var order = new PurchaseOrder { RequestId = request.RequestId, DistributorId = owner.DistributorId, OrderStatus = "PENDING",
                PurchasingPolicy = WeightPurchasePolicy.Version, RequestPayloadHash = payloadHash,
                DeliveryAddress = request.DeliveryAddress, ContactPhone = request.ContactPhone,
                ExpectedDeliveryDate = request.ExpectedDeliveryDate, OrderNote = request.Note, CreatedAt = now.UtcDateTime };
            foreach (var selected in request.Lots.OrderBy(l => l.BatchId))
            {
                // Lock all selected lots in stable order; price, eligibility and reservation share one transaction.
                await db.BatchSaleOffers.FromSqlInterpolated($"SELECT * FROM BATCH_SALE_OFFER WITH (UPDLOCK, HOLDLOCK) WHERE ProductBatchID={selected.BatchId}").LoadAsync(ct);
                var stock = await db.Inventories.FromSqlInterpolated($"SELECT * FROM INVENTORY WITH (UPDLOCK, HOLDLOCK) WHERE ProductBatchID={selected.BatchId}").OrderBy(i => i.InventoryId).ToListAsync(ct);
                var lot = await Saleable(db).Include(o => o.ProductBatch).SingleOrDefaultAsync(o => o.ProductBatchId == selected.BatchId, ct)
                    ?? throw new ConflictException("Một lô đã hết khả dụng, hết hạn hoặc ngừng bán. Vui lòng chọn lại lô.");
                var available = stock.Sum(i => i.QuantityOnHand - i.ReservedQuantity - i.QuarantinedQuantity);
                if (lot.PricePer100Kg != selected.ExpectedPricePer100Kg || available != selected.ExpectedWeightKg)
                    throw new ConflictException($"Giá hoặc khối lượng lô {lot.ProductBatch.BatchCode} đã thay đổi. Vui lòng tải lại danh sách.");
                if (selected.RequestedWeightKg is not { } requested || !WeightPurchasePolicy.ValidQuantity(requested, available))
                    throw new ConflictException("Chọn bội số 100 kg hoặc mua MAX toàn bộ tồn khả dụng hiện tại.");
                var line = new OrderDetail { CropTypeId = lot.ProductBatch.CropTypeId,
                    RequestedProductBatchId = selected.BatchId, RequestedQuantity = requested, Unit = "kg",
                    RequestedWeightKg = requested, OriginalAgreedWeightKg = requested, AgreedPricePer100Kg = lot.PricePer100Kg,
                    UnitPrice = WeightPurchasePolicy.Total(requested, lot.PricePer100Kg!.Value) };
                order.OrderDetails.Add(line);
                var remaining = requested;
                foreach (var position in stock)
                {
                    var take = Math.Min(remaining, position.QuantityOnHand - position.ReservedQuantity - position.QuarantinedQuantity);
                    if (take <= 0) continue;
                    line.InventoryReservations.Add(new InventoryReservation { InventoryId = position.InventoryId,
                        ReservedQuantity = take, PickedQuantity = 0, ReservationStatus = "RESERVED", ReservedAt = now.UtcDateTime });
                    remaining -= take;
                    if (remaining == 0) break;
                }
                if (remaining != 0) throw new ConflictException("Tồn kho thay đổi; vui lòng chọn lại khối lượng.");
            }
            order.SubtotalAmount = order.OrderDetails.Sum(l => l.UnitPrice);
            if (order.SubtotalAmount > 9999999999999999.99m) throw new BadRequestException("Tổng giá trị đơn vượt giới hạn lưu trữ.");
            order.TotalAmount = order.SubtotalAmount; // No online payment or tax calculation in these UCs.
            order.OrderCode = await NextOrderCodeAsync(db, DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(7)).DateTime), ct);
            db.PurchaseOrders.Add(order);
            await db.SaveChangesAsync(ct);
            await EnsureHistoryAsync(db, order.PurchaseOrderId, null, "PENDING", accountId, "Đặt mua theo kg, giữ hàng chờ duyệt. Dòng hàng hao hụt từ 50% sẽ bị hủy riêng; hao hụt trên 0% và dưới 50% sẽ được đề xuất điều chỉnh khối lượng và thành tiền, giữ nguyên đơn giá. Khách hàng xác nhận các dòng hàng còn lại. Đơn hàng tự động bị hủy nếu không còn dòng hàng hợp lệ.", ct);
            return order.PurchaseOrderId;
        }, ct);
        return await GetAsync(accountId, id, ct);
    }

    private static async Task<string> NextOrderCodeAsync(AppDbContext db, DateOnly date, CancellationToken ct)
    {
        // Date row/range lock is held until the order commits. Failed orders roll back the counter too.
        var numbers = await db.Database.SqlQuery<int>($"""
            DECLARE @number int;
            SELECT @number = LastNumber FROM dbo.PURCHASE_ORDER_DAILY_COUNTER WITH (UPDLOCK,HOLDLOCK) WHERE CodeDate={date};
            IF @number IS NULL
            BEGIN
                SET @number=1;
                INSERT dbo.PURCHASE_ORDER_DAILY_COUNTER (CodeDate,LastNumber) VALUES ({date},@number);
            END
            ELSE
            BEGIN
                IF @number=2147483647 THROW 50310,'Daily purchase order counter exhausted.',1;
                SET @number=@number+1;
                UPDATE dbo.PURCHASE_ORDER_DAILY_COUNTER SET LastNumber=@number WHERE CodeDate={date};
            END;
            SELECT @number AS [Value];
            """).ToListAsync(ct);
        return $"PO-{date:yyyyMMdd}-{numbers.Single():D2}";
    }

    public async Task<DistributorOrderDetail> CancelAsync(int accountId, long id, CancellationToken ct)
    {
        await TransactionAsync(accountId, async db =>
        {
            var order = await LockOwnedAsync(db, accountId, id, ct);
            if (order.OrderStatus == "CANCELLED") return true;
            if (await BatchHandlingEligibility.OrderHeldAsync(db, id, ct)) throw new ConflictException("Đơn đang chờ xử lý điều chỉnh tồn; vui lòng phản hồi đề xuất trên đơn.");
            if (order.OrderStatus != "PENDING" || await HasProcessingAsync(db, id, ct))
                throw new ConflictException("Chỉ được hủy đơn chờ duyệt và chưa được xử lý. Vui lòng tải lại đơn.");
            var holds = await db.InventoryReservations.Where(r => r.OrderDetail.PurchaseOrderId == id && r.ReleasedAt == null
                && (r.ReservationStatus == "RESERVED" || r.ReservationStatus == "PARTIALLY_PICKED" || r.ReservationStatus == "PICKED")).ToListAsync(ct);
            foreach (var hold in holds) { hold.ReservationStatus = "RELEASED"; hold.ReleasedAt = DateTime.UtcNow; }
            order.OrderStatus = "CANCELLED"; order.CancellationReason = null; order.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await EnsureHistoryAsync(db, id, "PENDING", "CANCELLED", accountId, null, ct);
            return true;
        }, ct);
        return await GetAsync(accountId, id, ct);
    }

    public async Task<DistributorOrderDetail> ConfirmReceiptAsync(int accountId, long id, CancellationToken ct)
    {
        await TransactionAsync(accountId, async db =>
        {
            var order = await LockOwnedAsync(db, accountId, id, ct);
            if ((order.OrderStatus is "DELIVERED" or DeliveryRefusalRules.PartialStatus) && order.ReceivedAt is not null) return true;
            if (!await CanReceiveAsync(db, order, ct))
                throw new ConflictException("Chỉ được xác nhận nhận hàng khi đơn đã xuất đủ hàng hoặc đang giao.");
            var old = order.OrderStatus;
            order.OrderStatus = old == DeliveryRefusalRules.PartialStatus ? DeliveryRefusalRules.PartialStatus : "DELIVERED";
            order.ReceivedAt = DateTime.UtcNow;
            order.ReceivedByAccountId = accountId; order.UpdatedAt = order.ReceivedAt;
            await db.SaveChangesAsync(ct);
            if (old == DeliveryRefusalRules.PartialStatus)
            {
                db.OrderStatusHistories.Add(new OrderStatusHistory { PurchaseOrderId = id, OldStatus = old, NewStatus = order.OrderStatus,
                    ChangedByAccountId = accountId, ChangedAt = order.ReceivedAt.Value, ChangeReason = "Nhà phân phối xác nhận nhận các lô còn lại; các lô đã từ chối giữ nguyên." });
                await db.SaveChangesAsync(ct);
            }
            else await EnsureHistoryAsync(db, id, old, "DELIVERED", accountId, "Nhà phân phối xác nhận đã nhận đủ hàng.", ct);
            return true;
        }, ct);
        return await GetAsync(accountId, id, ct);
    }

    private static Task<bool> HasProcessingAsync(AppDbContext db, long id, CancellationToken ct) => db.PurchaseOrders
        .Where(o => o.PurchaseOrderId == id).AnyAsync(o => o.ApprovedAt != null || o.GoodsIssues.Any()
            || o.OrderDetails.Any(l => l.ApprovedQuantity > 0 || l.ApprovedWeightKg > 0 || o.PurchasingPolicy == "LEGACY_WHOLE_LOT" && l.InventoryReservations.Any()), ct);

    private static async Task<bool> CanReceiveAsync(AppDbContext db, PurchaseOrder order, CancellationToken ct)
    {
        if (order.OrderStatus is not ("ISSUED" or "DISPATCHED" or DeliveryRefusalRules.PartialStatus) || order.ReceivedAt is not null) return false;
        var lines = db.OrderDetails.Where(l => !l.IsCancelled && l.PurchaseOrderId == order.PurchaseOrderId
            && !db.OrderDeliveryRefusalLots.Any(r => r.OrderDetailId == l.OrderDetailId));
        return await lines.AnyAsync(ct) && !await lines.AnyAsync(l => l.ApprovedWeightKg <= 0
            || l.ApprovedWeightKg != l.RequestedWeightKg && !db.OrderAmendments.Any(a => a.OrderDetailId == l.OrderDetailId && a.EffectiveWeightKg == l.ApprovedWeightKg && a.EffectiveWholeLotPrice == l.UnitPrice)
                && !db.WeightOrderAmendments.Any(a => a.OrderDetailId == l.OrderDetailId && a.State == "ACCEPTED" && a.FulfillableWeightKg == l.ApprovedWeightKg && a.ProposedLineTotal == l.UnitPrice)
            || (l.GoodsIssueDetails.Where(i => i.GoodsIssue.IssueStatus == "COMMITTED").Sum(i => (decimal?)i.WeightInKg) ?? 0) != l.ApprovedWeightKg, ct);
    }

    private static async Task<PurchaseOrder> LockOwnedAsync(AppDbContext db, int accountId, long id, CancellationToken ct)
    {
        var owner = await OwnerAsync(db, accountId, ct);
        return await db.PurchaseOrders.FromSqlInterpolated($"SELECT * FROM PURCHASE_ORDER WITH (UPDLOCK, HOLDLOCK) WHERE PurchaseOrderID={id} AND DistributorID={owner.DistributorId}")
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Không tìm thấy đơn hàng của bạn.");
    }

    private static async Task EnsureHistoryAsync(AppDbContext db, long id, string? old, string status, int actor, string? reason, CancellationToken ct)
    {
        // Production DB already records transitions in a trigger. Do not duplicate its rows.
        if (!await db.OrderStatusHistories.AnyAsync(h => h.PurchaseOrderId == id && h.NewStatus == status, ct))
        {
            db.OrderStatusHistories.Add(new OrderStatusHistory { PurchaseOrderId = id, OldStatus = old,
                NewStatus = status, ChangedByAccountId = actor, ChangedAt = DateTime.UtcNow, ChangeReason = reason });
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task<T> TransactionAsync<T>(int actorId, Func<AppDbContext, Task<T>> action, CancellationToken ct)
    {
        await using var strategyContext = Context();
        return await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var db = Context();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"EXEC sys.sp_set_session_context @key=N'AccountID', @value={actorId}", ct);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await db.Database.ExecuteSqlRawAsync("SELECT COUNT_BIG(*) FROM INVENTORY WITH (TABLOCKX,HOLDLOCK)", ct);
                var result = await action(db);
                await tx.CommitAsync(ct);
                return result;
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_set_session_context @key=N'AccountID', @value=NULL", CancellationToken.None);
                await db.Database.CloseConnectionAsync();
            }
        });
    }
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
