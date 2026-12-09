using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;
using SAW.Application.Features.WarehouseInventory;
using SAW.Application.Features.Picking;
using SAW.Application.Features.GoodsIssues;
using SAW.Domain.Entities;
using SAW.Infrastructure.Repositories;
using SAW.Infrastructure.Persistence;
using SAW.Test.Infrastructure.ProductBatches;
using SAW.Application.Features.QrCodes.Dtos;
using SAW.Infrastructure.QrCodes;

namespace SAW.Test.Infrastructure.DistributorOrders;

[Xunit.Sdk.TraitDiscoverer("SAW.Test.BrowserTraitDiscoverer", "SAW.Test")]
public sealed class DistributorBrowserFactAttribute : FactAttribute, Xunit.Sdk.ITraitAttribute
{
    public DistributorBrowserFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SAW_TEST_SQL_CONNECTION"))
            || Environment.GetEnvironmentVariable("SAW_TEST_BROWSER") != "1")
            Skip = "Set SAW_TEST_SQL_CONNECTION and SAW_TEST_BROWSER=1 for the isolated Distributor browser flow.";
    }
}

// Opt-in SQL tests create/drop an isolated GUID database; no changes to the user's warehouse.
public sealed class DistributorOrderSqlTests : IClassFixture<DistributorSqlFixture>
{
    private readonly ReceivingSqlFixture fixture;
    public DistributorOrderSqlTests(DistributorSqlFixture fixture) => this.fixture = fixture.Database;
    private DistributorOrderRepository Repository(TimeProvider? clock = null)
    {
        var options = new DbContextOptionsBuilder<SAW.Infrastructure.Persistence.AppDbContext>()
            .UseSqlServer(fixture.ConnectionString, sql => sql.EnableRetryOnFailure()).Options;
        return new(options, new HttpContextAccessor(), clock);
    }

    private async Task<int> BuyerAsync()
    {
        await using var db = fixture.Context();
        var role = await db.Roles.SingleOrDefaultAsync(r => r.RoleCode == "DISTRIBUTOR");
        if (role == null) { role = new Role { RoleCode = "DISTRIBUTOR", RoleName = "Fixture Distributor", IsActive = true }; db.Roles.Add(role); await db.SaveChangesAsync(); }
        var roleId = role.RoleId;
        var key = Guid.NewGuid().ToString("N");
        var account = new Account { RoleId = roleId, Username = key, Email = key + "@test.invalid", FullName = "Distributor test",
            PasswordHash = "test-only", AccountStatus = "ACTIVE", PhoneNumber = "0919999999" };
        db.Distributors.Add(new Distributor { Account = account, DistributorCode = "D-" + key[..20], DistributorName = "Test",
            TaxCode = key[..20], ProfileStatus = "ACTIVE", PhoneNumber = "0901234567" });
        await db.SaveChangesAsync();
        return account.AccountId;
    }

    private async Task<CatalogLot> LotAsync(decimal price = 1500000m)
    {
        var batch = await fixture.BatchAsync();
        await using var db = fixture.Context();
        var entity = await db.ProductBatches.FindAsync(batch.ProductBatchId);
        entity!.BatchStatus = "IN_STOCK"; entity.QualityGrade = "A";
        var qc = fixture.Inspection(batch.ProductBatchId, "COMPLETED");
        qc.QcResult = "PASS"; qc.QualityGrade = "A"; qc.CompletedAt = qc.StartedAt.AddSeconds(1);
        db.QcInspections.Add(qc);
        var location = new WarehouseLocation { LocationCode = Guid.NewGuid().ToString("N")[..20], ZoneName = "Test storage", LocationStatus = "ACTIVE" };
        db.Inventories.Add(new Inventory { ProductBatchId = batch.ProductBatchId, WarehouseLocation = location, QuantityOnHand = 100, Unit = "kg" });
        db.BatchSaleOffers.Add(new BatchSaleOffer { ProductBatchId = batch.ProductBatchId, WholeLotPrice = price+123m, PricePer100Kg=price, PricingMode=WeightPurchasePolicy.Version, IsPublished = true, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return new(batch.ProductBatchId, batch.BatchCode, batch.ProductName, "", "", "", "A", batch.HarvestDate, null, 100, 0){PricePer100Kg=price,PricingMode=WeightPurchasePolicy.Version};
    }

    private static CreateDistributorOrderRequest Request(params CatalogLot[] lots) => new(Guid.NewGuid(),
        lots.Select(l => new SelectedLot(l.BatchId, 0, l.WeightKg){RequestedWeightKg=l.WeightKg,ExpectedPricePer100Kg=l.PricePer100Kg}).ToList(),
        "Đà Nẵng", "0901234567", DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)).AddDays(1), null){AcceptedPolicyVersion=WeightPurchasePolicy.Version};

    [ReceivingSqlFact]
    public async Task UploadedBatchImageIsConsistentAcrossPublicDistributorAndDetailWithoutExposingOtherEvidence()
    {
        var buyer = await BuyerAsync(); var lot = await LotAsync(); var repo = Repository();
        await using var db = fixture.Context();
        var batch = await db.ProductBatches.Include(b => b.Supplier).SingleAsync(b => b.ProductBatchId == lot.BatchId);
        using var api = await fixture.ApiAsync();
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(batch.Supplier.AccountId, "SUPPLIER"));
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aX1kAAAAASUVORK5CYII=");
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(png); content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(content, "file", "produce.png");
        var uploaded = await api.PostAsync("/api/supplier-files?purpose=DOCUMENT", form);
        Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        using var uploadJson = System.Text.Json.JsonDocument.Parse(await uploaded.Content.ReadAsStringAsync());
        var imageId = uploadJson.RootElement.GetProperty("id").GetGuid();
        var documentUrl = uploadJson.RootElement.GetProperty("url").GetString()!;
        await SAW.Infrastructure.Repositories.Suppliers.SupplierFileLinks.ReplaceDocuments(db, batch.Supplier.AccountId, batch.SupplierId,
            batch.ProductBatchId, [documentUrl], default);
        db.AddRange(
            new SupplierFile { SupplierFileId = Guid.NewGuid(), AccountId = batch.Supplier.AccountId, SupplierId = batch.SupplierId,
                FileName = "profile.png", StorageName = "profile.png", Purpose = "DOCUMENT", ContentType = "image/png", ByteLength = 9, CreatedAt = DateTime.UtcNow.AddDays(-2) },
            new SupplierFile { SupplierFileId = Guid.NewGuid(), AccountId = batch.Supplier.AccountId, SupplierId = batch.SupplierId, ProductBatchId = batch.ProductBatchId,
                FileName = "evidence.pdf", StorageName = "evidence.pdf", Purpose = "DOCUMENT", ContentType = "application/pdf", ByteLength = 9, CreatedAt = DateTime.UtcNow.AddDays(-1) });
        await db.SaveChangesAsync();
        var expected = $"/api/supplier-files/batches/{lot.BatchId}/image?version={imageId:N}";
        Assert.Equal(expected, Assert.Single((await repo.PublicCatalogAsync(new(Search: lot.BatchCode), default)).Items).ImageUrl);
        Assert.Equal(expected, Assert.Single((await repo.CatalogAsync(buyer, new(Search: lot.BatchCode), default)).Items).ImageUrl);
        Assert.Equal(expected, (await repo.LotAsync(buyer, lot.BatchId, default)).ImageUrl);
        api.DefaultRequestHeaders.Authorization = null;
        var imageResponse = await api.GetAsync(expected);
        Assert.Equal(HttpStatusCode.OK, imageResponse.StatusCode);
        Assert.Equal("image/png", imageResponse.Content.Headers.ContentType!.MediaType);
        Assert.Equal(png, await imageResponse.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.GetAsync(documentUrl)).StatusCode);
        var offer = await db.BatchSaleOffers.SingleAsync(o => o.ProductBatchId == lot.BatchId);
        offer.IsPublished = false; await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync(expected)).StatusCode);
        offer.IsPublished = true; await db.SaveChangesAsync();
        var image = await db.Set<SupplierFile>().FindAsync(imageId); image!.SupplierId = null; image.ProductBatchId = null; await db.SaveChangesAsync();
        Assert.Null((await repo.LotAsync(buyer, lot.BatchId, default)).ImageUrl);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync(expected)).StatusCode);
    }

    [ReceivingSqlFact]
    public async Task Dashboard_AggregatesAllOwnedOrders_OnlyDeliveredSpending_AndRecentFour()
    {
        var buyer = await BuyerAsync(); var stranger = await BuyerAsync(); var repo = Repository();
        var empty = await repo.DashboardAsync(buyer, default);
        Assert.Equal(0, empty.PendingOrders); Assert.Equal(0m, empty.TotalSpent); Assert.Empty(empty.RecentOrders);
        await using var db = fixture.Context();
        var ownerId = await db.Distributors.Where(d => d.AccountId == buyer).Select(d => d.DistributorId).SingleAsync();
        var otherId = await db.Distributors.Where(d => d.AccountId == stranger).Select(d => d.DistributorId).SingleAsync();
        var statuses = Enumerable.Repeat("PENDING", 12).Concat(new[] { "DELIVERED", "DELIVERED", "CANCELLED", "APPROVED", "REJECTED", "DISPATCHED" }).ToArray();
        var now = DateTime.UtcNow;
        for (var i = 0; i < statuses.Length; i++)
            db.PurchaseOrders.Add(new PurchaseOrder { DistributorId = ownerId, OrderCode = Guid.NewGuid().ToString("N"),
                DeliveryAddress = "Test", OrderStatus = statuses[i], SubtotalAmount = (i + 1) * 100m,
                TotalAmount = (i + 1) * 100m, CreatedAt = now.AddMinutes(i) });
        db.PurchaseOrders.Add(new PurchaseOrder { DistributorId = otherId, OrderCode = Guid.NewGuid().ToString("N"),
            DeliveryAddress = "Other", OrderStatus = "DELIVERED", SubtotalAmount = 999999m, TotalAmount = 999999m, CreatedAt = now.AddDays(1) });
        await db.SaveChangesAsync();
        var dashboard = await repo.DashboardAsync(buyer, default);
        Assert.Equal(12, dashboard.PendingOrders); Assert.Equal(2, dashboard.SuccessfulOrders);
        Assert.Equal(1, dashboard.CancelledOrders); Assert.Equal(2700m, dashboard.TotalSpent);
        Assert.Equal(4, dashboard.RecentOrders.Count);
        Assert.Equal(new[] { "DISPATCHED", "REJECTED", "APPROVED", "CANCELLED" }, dashboard.RecentOrders.Select(o => o.Status));
        Assert.Equal(10, (await repo.ListAsync(buyer, new(), default)).Items.Count);
        var pendingId = await db.PurchaseOrders.Where(o => o.DistributorId == ownerId && o.OrderStatus == "PENDING").Select(o => o.PurchaseOrderId).FirstAsync();
        await repo.CancelAsync(buyer, pendingId, default);
        dashboard = await repo.DashboardAsync(buyer, default);
        Assert.Equal(11, dashboard.PendingOrders); Assert.Equal(2, dashboard.CancelledOrders);
        Assert.Equal(2700m, dashboard.TotalSpent);
    }

    [ReceivingSqlFact]
    public async Task WeightOrder_AgreedPriceSnapshots_Idempotency_AndPendingStockReservation()
    {
        var buyer = await BuyerAsync(); var lot = await LotAsync(); var other = await LotAsync(2000000m);
        var request = Request(lot, other); var repo = Repository();
        var order = await repo.CreateAsync(buyer, request, default);
        var repeat = await repo.CreateAsync(buyer, request, default);
        Assert.Equal(order.Id, repeat.Id); Assert.Equal(3500000m, order.TotalAmount);
        Assert.Equal(2, order.Lines.Count); Assert.True(order.CanCancel); Assert.False(order.CanConfirmReceipt);
        await using var db = fixture.Context();
        var lines = await db.OrderDetails.Where(l => l.PurchaseOrderId == order.Id).ToListAsync();
        Assert.All(lines, l => { Assert.Equal(100m, l.RequestedQuantity); Assert.Equal("kg", l.Unit); Assert.Equal(100m, l.RequestedWeightKg);Assert.Equal(100m,l.OriginalAgreedWeightKg);Assert.Equal(0,l.ApprovedWeightKg); });
        Assert.Equal(200,await db.InventoryReservations.Where(r => r.OrderDetail.PurchaseOrderId == order.Id).SumAsync(r=>r.ReservedQuantity));
        var offer = await db.BatchSaleOffers.FindAsync(lot.BatchId); offer!.PricePer100Kg += 10;
        await db.SaveChangesAsync();
        Assert.Equal(1500000m, (await repo.GetAsync(buyer, order.Id, default)).Lines.First().WholeLotPrice);
        await Assert.ThrowsAsync<ConflictException>(() => repo.CreateAsync(buyer, Request(lot), default));
    }

    [ReceivingSqlFact]
    public async Task OrderWithoutRequestedReceiptDate_PersistsAndReturnsNull()
    {
        var buyer = await BuyerAsync(); var lot = await LotAsync(); var repo = Repository();
        var order = await repo.CreateAsync(buyer, Request(lot) with { ExpectedDeliveryDate = null }, default);
        Assert.Null(order.ExpectedDeliveryDate);
        Assert.Null((await repo.ListAsync(buyer, new(), default)).Items.Single().ExpectedDeliveryDate);
        await using var db = fixture.Context();
        Assert.Null((await db.PurchaseOrders.FindAsync(order.Id))!.ExpectedDeliveryDate);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [ReceivingSqlFact]
    public async Task OrderNumber_UsesVietnamDate_AndResetsOnNextDay()
    {
        var buyer = await BuyerAsync(); var lot = await LotAsync();
        var firstRepo = Repository(new FixedClock(new DateTimeOffset(2031, 1, 1, 16, 59, 0, TimeSpan.Zero)));
        var first = await firstRepo.CreateAsync(buyer, Request(lot), default);
        var second = await firstRepo.CreateAsync(buyer, Request(await LotAsync()), default);
        Assert.Equal("PO-20310101-01", first.OrderCode);
        Assert.Equal("PO-20310101-02", second.OrderCode);
        var nextRepo = Repository(new FixedClock(new DateTimeOffset(2031, 1, 1, 17, 1, 0, TimeSpan.Zero)));
        Assert.Equal("PO-20310102-01", (await nextRepo.CreateAsync(buyer, Request(await LotAsync()), default)).OrderCode);
    }

    [ReceivingSqlFact]
    public async Task ConcurrentCreation_HasDistinctSequentialCodes_AndSameRequestDoesNotConsumeAnotherNumber()
    {
        var buyer = await BuyerAsync(); var buyer2 = await BuyerAsync(); var lot = await LotAsync(); var secondLot = await LotAsync();
        var clock = new FixedClock(new DateTimeOffset(2032, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var repo = Repository(clock);
        var created = await Task.WhenAll(repo.CreateAsync(buyer, Request(lot), default), repo.CreateAsync(buyer2, Request(secondLot), default));
        Assert.Equal(new[] { "PO-20320101-01", "PO-20320101-02" }, created.Select(o => o.OrderCode).OrderBy(c => c).ToArray());
        var request = Request(await LotAsync());
        var repeated = await Task.WhenAll(repo.CreateAsync(buyer, request, default), repo.CreateAsync(buyer, request, default));
        Assert.Equal(repeated[0].Id, repeated[1].Id);
        Assert.Equal("PO-20320101-03", repeated[0].OrderCode);
        await using var db = fixture.Context();
        Assert.Equal(3, (await db.PurchaseOrderDailyCounters.FindAsync(new DateOnly(2032, 1, 1)))!.LastNumber);
    }

    [ReceivingSqlFact]
    public async Task LotDetail_IsAvailableToCatalogBuyers_OrOwnOrderOwner_AndNeverLeaksUnlistedLots()
    {
        var buyer = await BuyerAsync(); var stranger = await BuyerAsync(); var lot = await LotAsync(); var repo = Repository();
        var detail = await repo.LotAsync(buyer, lot.BatchId, default);
        Assert.True(detail.CanPurchase); Assert.Equal(100m, detail.WeightKg); Assert.Equal(1500000m, detail.PricePer100Kg); Assert.Null(detail.WholeLotPrice);
        await repo.CreateAsync(buyer, Request(lot), default);
        await using (var db = fixture.Context())
        {
            var offer = await db.BatchSaleOffers.FindAsync(lot.BatchId); offer!.IsPublished = false;
            await db.SaveChangesAsync();
        }
        Assert.False((await repo.LotAsync(buyer, lot.BatchId, default)).CanPurchase);
        await Assert.ThrowsAsync<NotFoundException>(() => repo.LotAsync(stranger, lot.BatchId, default));
        await Assert.ThrowsAsync<NotFoundException>(() => repo.LotAsync(buyer, long.MaxValue, default));
    }

    [ReceivingSqlFact]
    public async Task LotDetail_UsesTheStandardVersionLinkedToItsLatestInspection_NotTheNewestPublishedVersion()
    {
        var buyer = await BuyerAsync(); var lot = await LotAsync(); var repo = Repository();
        string originalName;
        int originalVersion;
        await using (var db = fixture.Context())
        {
            var applied = await db.InspectionStandardVersions.Include(v => v.InspectionStandardSet)
                .SingleAsync(v => v.InspectionStandardVersionId == fixture.VersionId);
            originalName = applied.InspectionStandardSet.StandardName;
            originalVersion = applied.VersionNo;
            db.InspectionStandardVersions.Add(new InspectionStandardVersion { InspectionStandardSetId = applied.InspectionStandardSetId,
                VersionNo = applied.VersionNo + 100, VersionStatus = "PUBLISHED", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var detail = await repo.LotAsync(buyer, lot.BatchId, default);
        Assert.Equal(originalName, detail.InspectionStandardName);
        Assert.Equal(originalVersion, detail.InspectionStandardVersionNo);
        // A new inspection using a different set/version must change all displayed QC metadata together.
        await using (var db = fixture.Context())
        {
            var set = new InspectionStandardSet { CropTypeId = fixture.CropTypeId, StandardCode = Guid.NewGuid().ToString("N"),
                StandardName = "Different applied standard", IsActive = true, CreatedAt = DateTime.UtcNow };
            var version = new InspectionStandardVersion { InspectionStandardSet = set, VersionNo = 7, VersionStatus = "PUBLISHED", CreatedAt = DateTime.UtcNow };
            var inspection = fixture.Inspection(lot.BatchId, "COMPLETED");
            inspection.InspectionStandardVersionId = 0; inspection.InspectionStandardVersion = version;
            inspection.StartedAt = DateTime.UtcNow.AddMinutes(1); inspection.CompletedAt = inspection.StartedAt.AddMinutes(1);
            inspection.QcResult = "PASS"; inspection.QualityGrade = "A";
            db.QcInspections.Add(inspection);
            await db.SaveChangesAsync();
        }
        var latest = await repo.LotAsync(buyer, lot.BatchId, default);
        Assert.Equal("Different applied standard", latest.InspectionStandardName);
        Assert.Equal(7, latest.InspectionStandardVersionNo);
    }

    [ReceivingSqlFact]
    public async Task Catalog_ExcludesUnpublishedExpiredReservedPartialAndFailedQcLots()
    {
        var buyer = await BuyerAsync(); var lots = new List<CatalogLot>();
        for (var i = 0; i < 6; i++) lots.Add(await LotAsync());
        await using (var db = fixture.Context())
        {
            (await db.BatchSaleOffers.FindAsync(lots[0].BatchId))!.IsPublished = false;
            (await db.ProductBatches.FindAsync(lots[1].BatchId))!.ExpiryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)).AddDays(-1);
            (await db.Inventories.SingleAsync(i => i.ProductBatchId == lots[2].BatchId)).ReservedQuantity = 100;
            (await db.Inventories.SingleAsync(i => i.ProductBatchId == lots[3].BatchId)).QuantityOnHand = 50;
            var latest = fixture.Inspection(lots[4].BatchId, "DRAFT"); latest.StartedAt = DateTime.UtcNow.AddMinutes(1); db.QcInspections.Add(latest);
            await db.SaveChangesAsync();
        }
        var page = await Repository().CatalogAsync(buyer, new(PageSize: 50), default);
        Assert.Contains(page.Items, l => l.BatchId == lots[5].BatchId);
        Assert.Equal(50,Assert.Single(page.Items,l=>l.BatchId==lots[3].BatchId).WeightKg);
        Assert.All(lots.Take(5).Where((_,index)=>index!=3), l => Assert.DoesNotContain(page.Items, row => row.BatchId == l.BatchId));
        foreach (var lot in lots.Take(5)) await Assert.ThrowsAsync<ConflictException>(() => Repository().CreateAsync(buyer, Request(lot), default));
    }

    [ReceivingSqlFact]
    public async Task CanViewLot_AllowsOnlySaleableLotsOrLotsThisDistributorOrdered()
    {
        var buyer = await BuyerAsync(); var other = await BuyerAsync();
        var onSale = await LotAsync(); var ordered = await LotAsync(); var neverOnSale = await LotAsync();
        var repo = Repository();
        await repo.CreateAsync(buyer, Request(ordered), default);
        await using (var db = fixture.Context())
        {
            (await db.BatchSaleOffers.FindAsync(ordered.BatchId))!.IsPublished = false;
            (await db.BatchSaleOffers.FindAsync(neverOnSale.BatchId))!.IsPublished = false;
            await db.SaveChangesAsync();
        }

        Assert.True(await repo.CanViewLotAsync(buyer, onSale.BatchId, default));
        Assert.True(await repo.CanViewLotAsync(other, onSale.BatchId, default));
        Assert.True(await repo.CanViewLotAsync(buyer, ordered.BatchId, default));
        Assert.False(await repo.CanViewLotAsync(other, ordered.BatchId, default));
        Assert.False(await repo.CanViewLotAsync(buyer, neverOnSale.BatchId, default));
    }

    [ReceivingSqlFact]
    public async Task Catalog_PriceSortRanksAllMatchingSaleableLotsBeforePaging()
    {
        var buyer = await BuyerAsync();
        var expensive = await LotAsync(2_000_000m);
        var cheap = await LotAsync(1_000_000m);
        var unpublished = await LotAsync(3_000_000m);
        var otherProduct = await LotAsync(4_000_000m);
        await using (var db = fixture.Context())
        {
            foreach (var lot in new[] { expensive, cheap, unpublished })
                (await db.ProductBatches.FindAsync(lot.BatchId))!.ProductName = "Xoài thử sắp xếp";
            (await db.BatchSaleOffers.FindAsync(unpublished.BatchId))!.IsPublished = false;
            await db.SaveChangesAsync();
        }

        var repo = Repository();
        var query = new DistributorQuery(Search: "Xoài thử sắp xếp", PageSize: 1);
        var first = await repo.CatalogAsync(buyer, query, default, CatalogSort.PriceDescending);
        var second = await repo.CatalogAsync(buyer, query with { Page = 2 }, default, CatalogSort.PriceDescending);
        var lowest = await repo.CatalogAsync(buyer, query, default, CatalogSort.PriceAscending);

        Assert.Equal(2, first.TotalCount);
        Assert.Equal(expensive.BatchId, Assert.Single(first.Items).BatchId);
        Assert.Equal(cheap.BatchId, Assert.Single(second.Items).BatchId);
        Assert.Equal(cheap.BatchId, Assert.Single(lowest.Items).BatchId);
        Assert.Equal(otherProduct.BatchId, Assert.Single((await repo.CatalogAsync(buyer,
            new DistributorQuery(Search: otherProduct.BatchCode), default, CatalogSort.PriceDescending)).Items).BatchId);
    }

    [ReceivingSqlFact]
    public async Task WarehousePublishesReceivedLot_ThenDistributorCatalogShowsIt()
    {
        var buyer = await BuyerAsync();
        var lot = await LotAsync();
        await using (var setup = fixture.Context())
        {
            var oldOffer = await setup.BatchSaleOffers.FindAsync(lot.BatchId);
            setup.BatchSaleOffers.Remove(oldOffer!);
            await setup.SaveChangesAsync();
        }

        Assert.DoesNotContain((await Repository().CatalogAsync(buyer, new(PageSize: 50), default)).Items,
            row => row.BatchId == lot.BatchId);

        await using (var warehouseDb = fixture.Context())
        {
            var managerRole = await warehouseDb.Roles.SingleOrDefaultAsync(r => r.RoleCode == "WAREHOUSE_MANAGER")
                ?? new Role { RoleCode = "WAREHOUSE_MANAGER", RoleName = "Manager", IsActive = true };
            var managerKey = Guid.NewGuid().ToString("N");
            var manager = new Account { Role = managerRole, Username = managerKey, Email = managerKey + "@test.invalid",
                FullName = "Pricing manager", PasswordHash = "test", AccountStatus = "ACTIVE" };
            warehouseDb.Accounts.Add(manager); await warehouseDb.SaveChangesAsync();
            var warehouse = new WarehouseInventoryRepository(warehouseDb,
                new OrderReservationAllocator(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(fixture.ConnectionString).Options,
                    new HttpContextAccessor()));
            var candidate = Assert.Single((await warehouse.GetSaleOffersAsync(lot.BatchCode, 1, 20, default)).Items);
            Assert.True(candidate.CanPublish);
            var published = await warehouse.UpdateSaleOfferAsync(lot.BatchId,
                new WarehouseSaleOfferUpdateRequest(0m, true, candidate.PublicationSnapshot){PricePer100Kg=1_750_000m}, default);
            Assert.True(published.IsPublished);
            var firstNote = Assert.Single(await warehouseDb.Notifications.Where(n => n.AccountId == manager.AccountId
                && n.NotificationType == "SALE_PRICE_UPDATED" && n.RelatedEntityId == lot.BatchId.ToString()).ToListAsync());
            Assert.False(firstNote.IsRead); Assert.Equal("SALE_OFFER", firstNote.RelatedEntityType);
            Assert.Contains("1.750.000 đ", firstNote.Message);
            var changed = await warehouse.UpdateSaleOfferAsync(lot.BatchId,
                new WarehouseSaleOfferUpdateRequest(0m, true, published.PublicationSnapshot){PricePer100Kg=2_000_000m}, default);
            Assert.Equal(2, await warehouseDb.Notifications.CountAsync(n => n.AccountId == manager.AccountId
                && n.NotificationType == "SALE_PRICE_UPDATED" && n.RelatedEntityId == lot.BatchId.ToString()));
            var noteCount = await warehouseDb.Notifications.CountAsync();
            await warehouse.UpdateSaleOfferAsync(lot.BatchId,
                new WarehouseSaleOfferUpdateRequest(0m, true, changed.PublicationSnapshot){PricePer100Kg=2_000_000m}, default);
            Assert.Equal(noteCount, await warehouseDb.Notifications.CountAsync());
            await Assert.ThrowsAsync<ConflictException>(() => warehouse.UpdateSaleOfferAsync(lot.BatchId,
                new WarehouseSaleOfferUpdateRequest(0m, true, "stale snapshot"){PricePer100Kg=3_000_000m}, default));
            Assert.Equal(noteCount, await warehouseDb.Notifications.CountAsync());
            Assert.False(await warehouseDb.Notifications.AnyAsync(n => n.AccountId == buyer && n.NotificationType == "SALE_PRICE_UPDATED"));
        }

        var catalog = await Repository().CatalogAsync(buyer, new(PageSize: 50), default);
        var visible = Assert.Single(catalog.Items, row => row.BatchId == lot.BatchId);
        Assert.Equal(2_000_000m, visible.PricePer100Kg);Assert.Equal(0m,visible.WholeLotPrice);
    }

    [ReceivingSqlFact]
    public async Task Ownership_IsEnforcedOnListDetailCancelAndReceive()
    {
        var buyer = await BuyerAsync(); var stranger = await BuyerAsync();
        var repo = Repository(); var order = await repo.CreateAsync(buyer, Request(await LotAsync()), default);
        Assert.Empty((await repo.ListAsync(stranger, new(), default)).Items);
        await Assert.ThrowsAsync<NotFoundException>(() => repo.GetAsync(stranger, order.Id, default));
        await Assert.ThrowsAsync<NotFoundException>(() => repo.CancelAsync(stranger, order.Id, default));
        await Assert.ThrowsAsync<NotFoundException>(() => repo.ConfirmReceiptAsync(stranger, order.Id, default));
    }

    [ReceivingSqlFact]
    public async Task CancelPending_IsIdempotent_AndRejectsAlreadyApprovedOrder()
    {
        var buyer = await BuyerAsync(); var repo = Repository();
        var order = await repo.CreateAsync(buyer, Request(await LotAsync()), default);
        var cancelled = await repo.CancelAsync(buyer, order.Id, default);
        Assert.Equal("CANCELLED", cancelled.Status); Assert.False(cancelled.CanCancel);
        await repo.CancelAsync(buyer, order.Id, default);
        Assert.Single((await repo.GetAsync(buyer, order.Id, default)).History, h => h.NewStatus == "CANCELLED");
        var next = await repo.CreateAsync(buyer, Request(await LotAsync()), default);
        await using (var db = fixture.Context())
        {
            var entity = await db.PurchaseOrders.FindAsync(next.Id); entity!.OrderStatus = "APPROVED"; entity.ApprovedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ConflictException>(() => repo.CancelAsync(buyer, next.Id, default));
    }

    [ReceivingSqlFact]
    public async Task Receive_RequiresFullCommittedIssue_AndRecordsBuyerOnce()
    {
        var buyer = await BuyerAsync(); var lot = await LotAsync(); var repo = Repository();
        var order = await repo.CreateAsync(buyer, Request(lot), default);
        await Assert.ThrowsAsync<ConflictException>(() => repo.ConfirmReceiptAsync(buyer, order.Id, default));
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(fixture.ConnectionString,s=>s.EnableRetryOnFailure()).Options;
        var accessor = new HttpContextAccessor();
        await using (var db = fixture.Context())
        {
            var role=await db.Roles.SingleOrDefaultAsync(r=>r.RoleCode=="WAREHOUSE_MANAGER")??new Role{RoleCode="WAREHOUSE_MANAGER",RoleName="Isolated manager",IsActive=true};
            var key=Guid.NewGuid().ToString("N");var manager=new Account{Role=role,Username=key,Email=key+"@test.invalid",FullName="Isolated manager",PasswordHash="test-only",AccountStatus="ACTIVE"};db.Accounts.Add(manager);await db.SaveChangesAsync();
            await new WarehouseInventoryRepository(db,new OrderReservationAllocator(options,accessor)).ApproveDistributorOrderAsync(manager.AccountId,order.Id,default);
        }
        var picking=new PickingRepository(options,accessor);var line=Assert.Single((await picking.GetAsync(order.Id,default)).Lines);var reservation=Assert.Single(line.Reservations);
        await picking.ConfirmAsync(order.Id,new(Guid.NewGuid(),reservation.Id,line.Id,reservation.InventoryId,lot.BatchId,100,0,"Receipt regression"),fixture.ActorId,default);
        var issues=new GoodsIssueService(new GoodsIssueRepository(options,accessor));
        var draft=await issues.CreateAsync(new(Guid.NewGuid(),order.Id,DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)),null,null,[new(reservation.Id,100)]),fixture.ActorId,default);
        await Assert.ThrowsAsync<ConflictException>(() => repo.ConfirmReceiptAsync(buyer, order.Id, default));
        await issues.ConfirmAsync(draft.Summary.Id,new(Guid.NewGuid(),draft.Snapshot),fixture.ActorId,default);
        var received = await repo.ConfirmReceiptAsync(buyer, order.Id, default);
        Assert.Equal("DELIVERED", received.Status); Assert.NotNull(received.ReceivedAt); Assert.False(received.CanConfirmReceipt);
        await repo.ConfirmReceiptAsync(buyer, order.Id, default);
        Assert.Single((await repo.GetAsync(buyer, order.Id, default)).History, h => h.NewStatus == "DELIVERED");
        await using var verify = fixture.Context();
        Assert.Equal(buyer, (await verify.PurchaseOrders.FindAsync(order.Id))!.ReceivedByAccountId);
    }

    [ReceivingSqlFact]
    public async Task HttpEndpoints_RequireDistributorRole_AndDeserializeCreateAndQuery()
    {
        var buyer = await BuyerAsync(); var lot = await LotAsync();
        using var api = await fixture.ApiAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.GetAsync("/api/distributor/orders")).StatusCode);
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(buyer, "SUPPLIER"));
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/distributor/orders")).StatusCode);
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(buyer, "DISTRIBUTOR"));
        var list = await api.GetAsync("/api/distributor/orders?page=1&pageSize=10"); Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var created = await api.PostAsJsonAsync("/api/distributor/orders", Request(lot)); Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsJsonAsync("/api/distributor/orders", Request(await LotAsync()) with { ExpectedDeliveryDate = null })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsJsonAsync("/api/distributor/orders", Request(lot) with { ExpectedDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)).AddDays(-1) })).StatusCode);
        var lotDetail = await api.GetAsync($"/api/distributor/orders/catalog/{lot.BatchId}"); Assert.Equal(HttpStatusCode.OK, lotDetail.StatusCode);
        foreach (var phone in new[] { "090123456", "090123456a", "+84901234567" })
            Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsJsonAsync("/api/distributor/orders", Request(lot) with { ContactPhone = phone })).StatusCode);
        var invalid = await api.GetAsync("/api/distributor/orders?pageSize=100"); Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [DistributorBrowserFact]
    public async Task Browser_Catalog_Create_List_Detail_Cancel_AndRoleGuards()
    {
        var buyer = await BuyerAsync(); var lot = await LotAsync();
        var publicToken = new string('b', 32) + Guid.NewGuid().ToString("N");
        var traceabilityUrl = "https://saw.test.invalid/trace/" + publicToken;
        const string qrImageUrl = "https://assets.test.invalid/distributor-qr.png";
        await using (var db = fixture.Context()) {
            db.QrCodes.Add(new QrCode { ProductBatchId = lot.BatchId, PublicToken = publicToken,
                TraceabilityUrl = traceabilityUrl, QrImageUrl = qrImageUrl, IsActive = true, GeneratedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        using var api = await fixture.ApiAsync();
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "Capstone_SAW_FE"))) root = root.Parent;
        Assert.NotNull(root);
        var start = new System.Diagnostics.ProcessStartInfo("node") { WorkingDirectory = Path.Combine(root.FullName, "Capstone_SAW_FE"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("tests/distributor-orders-browser.mjs");
        start.Environment["SAW_TEST_API_URL"] = api.BaseAddress!.ToString();
        start.Environment["SAW_TEST_BATCH_CODE"] = lot.BatchCode;
        start.Environment["SAW_TEST_TOKEN"] = Token(buyer, "DISTRIBUTOR");
        start.Environment["SAW_TEST_QR_IMAGE"] = Convert.ToBase64String(new PngQrCodeRenderer().RenderPng(traceabilityUrl));
        start.Environment["SAW_TEST_TRACEABILITY_URL"] = traceabilityUrl;
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token); }
        catch { process.Kill(entireProcessTree: true); throw; }
        Assert.True(process.ExitCode == 0, await output + await error);
        var list = await Repository().ListAsync(buyer, new(), default);
        var order = Assert.Single(list.Items);
        Assert.Equal("CANCELLED", order.Status);
        Assert.Equal(1500000m, order.TotalAmount);
    }

    [ReceivingSqlFact]
    public async Task CatalogQr_UsesExistingQr_EnforcesLotVisibility_AndHidesDisabledQr()
    {
        var buyer = await BuyerAsync(); var stranger = await BuyerAsync(); var lot = await LotAsync();
        var publicToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var traceabilityUrl = "https://saw.test.invalid/trace/" + publicToken;
        const string qrImageUrl = "https://assets.test.invalid/existing-lot.png";
        await using var db = fixture.Context();
        db.QrCodes.Add(new QrCode { ProductBatchId = lot.BatchId, PublicToken = publicToken,
            TraceabilityUrl = traceabilityUrl, QrImageUrl = qrImageUrl, IsActive = true, GeneratedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        using var api = await fixture.ApiAsync();
        var url = $"/api/distributor/orders/catalog/{lot.BatchId}/qr-code";
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.GetAsync(url)).StatusCode);
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(buyer, "OPERATION_STAFF"));
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync(url)).StatusCode);
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(buyer, "DISTRIBUTOR"));
        var ready = (await api.GetFromJsonAsync<QrEnvelope>(url))!.Data;
        Assert.Equal("READY", ready.Status); Assert.Equal(lot.BatchId, ready.ProductBatchId);
        Assert.Equal(traceabilityUrl, ready.TraceabilityUrl); Assert.Equal(qrImageUrl, ready.QrImageUrl);
        Assert.Equal(publicToken, ready.PublicToken);
        // The distributor QR route must not open the internal operation endpoint to this role.
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync($"/api/operation/product-batches/{lot.BatchId}/qr-code")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync("/api/distributor/orders/catalog/9223372036854775807/qr-code")).StatusCode);
        await Repository().CreateAsync(buyer, Request(lot), default);
        await db.BatchSaleOffers.Where(o => o.ProductBatchId == lot.BatchId).ExecuteUpdateAsync(s => s.SetProperty(o => o.IsPublished, false));
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync(url)).StatusCode); // Buyer's own ordered lot remains readable.
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(stranger, "DISTRIBUTOR"));
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync(url)).StatusCode);
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(buyer, "DISTRIBUTOR"));
        await db.QrCodes.Where(q => q.ProductBatchId == lot.BatchId).ExecuteUpdateAsync(s => s.SetProperty(q => q.IsActive, false));
        var disabled = (await api.GetFromJsonAsync<QrEnvelope>(url))!.Data;
        Assert.Equal("UNAVAILABLE", disabled.Status); Assert.Null(disabled.QrImageUrl); Assert.Null(disabled.TraceabilityUrl); Assert.Null(disabled.PublicToken);
        await db.Distributors.Where(d => d.AccountId == buyer).ExecuteUpdateAsync(s => s.SetProperty(d => d.ProfileStatus, "PENDING_REVIEW"));
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync(url)).StatusCode);
        Assert.Equal(1, await db.QrCodes.CountAsync(q => q.ProductBatchId == lot.BatchId));
    }

    private sealed record QrEnvelope(ProductBatchQrCodeResponse Data);

    private static string Token(int account, string role) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        "uc28-test", "uc28-test", [new Claim("account_id", account.ToString()), new Claim(ClaimTypes.Role, role)],
        expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ReceivingSqlFixture.JwtKey)), SecurityAlgorithms.HmacSha256)));
}
