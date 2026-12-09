using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SAW.Application.Exceptions;
using SAW.Application.Features.GoodsReceipts.Dtos;
using SAW.Application.Features.GoodsReceipts.Services;
using SAW.Application.Features.QrCodes;
using SAW.Application.Features.QrCodes.Interfaces;
using SAW.Application.Features.QrCodes.Services;
using SAW.Application.Features.Traceability.Services;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;
using SAW.Infrastructure.Repositories;
using SAW.Infrastructure.QrCodes;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.GoodsReceipts;

[Xunit.Sdk.TraitDiscoverer("SAW.Test.BrowserTraitDiscoverer", "SAW.Test")]
public sealed class GoodsReceiptBrowserFactAttribute : FactAttribute, Xunit.Sdk.ITraitAttribute
{
    public GoodsReceiptBrowserFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SAW_TEST_SQL_CONNECTION"))
            || Environment.GetEnvironmentVariable("SAW_TEST_BROWSER") != "1")
            Skip = "Set SAW_TEST_SQL_CONNECTION and SAW_TEST_BROWSER=1 for Edge/API/SQL integration.";
    }
}

// Reuses the isolated database lifecycle, never writes to the supplied development database.
public sealed class GoodsReceiptSqlFixture : IAsyncLifetime
{
    public ReceivingSqlFixture Database { get; } = new();
    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        var source = Environment.GetEnvironmentVariable("SAW_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(source)) return;
        try
        {
            await using var db = Database.Context();
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE INVENTORY DROP COLUMN AvailableQuantity;
                ALTER TABLE INVENTORY ADD AvailableQuantity AS (QuantityOnHand - ReservedQuantity) PERSISTED;
                ALTER TABLE INVENTORY ADD CONSTRAINT CK_INVENTORY_Unit CHECK (Unit=N'kg');
                ALTER TABLE INVENTORY ADD CONSTRAINT CK_INVENTORY_Quantity CHECK (QuantityOnHand>=0 AND ReservedQuantity>=0 AND ReservedQuantity<=QuantityOnHand);
                ALTER TABLE GOODS_RECEIPT ADD CONSTRAINT CK_GOODS_RECEIPT_Status CHECK (ReceiptStatus IN ('DRAFT','COMMITTED'));
                ALTER TABLE GOODS_RECEIPT ADD CONSTRAINT CK_GOODS_RECEIPT_Quantity CHECK (ReceivedQuantity>0 AND WeightInKg>0);
                CREATE INDEX IX_GOODS_RECEIPT_Batch_Date ON GOODS_RECEIPT(ProductBatchID, ReceivedAt);
                """);
            await WarehouseWorkflowTestSchema.InstallAsync(db, "SAW.Test.Infrastructure.GoodsReceipts.GoodsReceiptSchema.sql");
        }
        catch (Exception error) { await Database.CleanupAfterInitializationFailureAsync(error); throw; }
    }
    public Task DisposeAsync() => Database.DisposeAsync();
}

public sealed class GoodsReceiptSqlTests(GoodsReceiptSqlFixture fixture) : IClassFixture<GoodsReceiptSqlFixture>
{
    private ReceivingSqlFixture F => fixture.Database;
    private IHttpContextAccessor Accessor => new HttpContextAccessor { HttpContext = new DefaultHttpContext
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("account_id", F.ActorId.ToString()), new Claim(ClaimTypes.Role, "OPERATION_STAFF")], "test"))
    } };
    private GoodsReceiptRepository Repository() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(F.ConnectionString, o => o.EnableRetryOnFailure(3)).Options, Accessor);
    private GoodsReceiptService Service(AppDbContext db) => new(new GoodsReceiptQueryRepository(db), Repository());
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
    private async Task ConfirmAsync(GoodsReceiptRepository repo, long id)
    {
        await using var db = F.Context();
        var r = await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.GoodsReceiptId == id);
        await repo.ConfirmAsync(id, new(r.WarehouseLocationId, r.ReceivedAt, r.Note), F.ActorId, default);
    }

    private async Task<(ProductBatch Batch, WarehouseLocation Location)> EligibleAsync(decimal weight = 1000, decimal? capacity = null,
        string grade = "B", string result = "PASS")
    {
        var batch = await F.BatchAsync();
        await using var db = F.Context();
        await db.ProductBatches.Where(b => b.ProductBatchId == batch.ProductBatchId).ExecuteUpdateAsync(s => s
            .SetProperty(b => b.BatchStatus, "APPROVED_FOR_STORAGE").SetProperty(b => b.QualityGrade, grade)
            .SetProperty(b => b.VerifiedQuantity, 100m).SetProperty(b => b.VerifiedWeightInKg, weight).SetProperty(b => b.Unit, "Bao"));
        var qc = F.Inspection(batch.ProductBatchId, "COMPLETED"); qc.CompletedAt = DateTime.UtcNow; qc.QcResult = result; qc.QualityGrade = grade;
        var location = new WarehouseLocation { LocationCode = Guid.NewGuid().ToString("N"), ZoneName = "Receipt test", LocationStatus = "ACTIVE", MaxWeightKg = capacity };
        db.AddRange(qc, location); await db.SaveChangesAsync();
        return (batch, location);
    }
    private async Task<long> DraftAsync(ProductBatch batch, WarehouseLocation location) => await Repository()
        .CreateAsync(new(batch.ProductBatchId, location.WarehouseLocationId, Today, "Test receipt"), F.ActorId, default);

    [ReceivingSqlFact]
    public async Task Create_options_include_only_suppliers_with_eligible_unreceived_batches_but_filters_keep_history()
    {
        var ready = await EligibleAsync(); var failed = await EligibleAsync(result: "FAIL");
        await using var db = F.Context();
        var roleId = await db.Accounts.Where(a => a.AccountId == F.ActorId).Select(a => a.RoleId).SingleAsync();
        Supplier Supplier(string name) => new() { SupplierCode = name, SupplierName = name, TaxCode = name,
            ContactPerson = "Test", Address = "Test", Account = new Account { RoleId = roleId, Username = name,
                Email = name + "@test.invalid", FullName = name, PasswordHash = "test-only", AccountStatus = "ACTIVE" } };
        var active = Supplier("Ready-" + Guid.NewGuid().ToString("N")[..12]);
        var inactive = Supplier("Fail-" + Guid.NewGuid().ToString("N")[..12]);
        db.AddRange(active, inactive); await db.SaveChangesAsync();
        await db.ProductBatches.Where(b => b.ProductBatchId == ready.Batch.ProductBatchId).ExecuteUpdateAsync(u => u.SetProperty(b => b.SupplierId, active.SupplierId));
        await db.ProductBatches.Where(b => b.ProductBatchId == failed.Batch.ProductBatchId).ExecuteUpdateAsync(u => u.SetProperty(b => b.SupplierId, inactive.SupplierId));
        var query = new GoodsReceiptQueryRepository(db);
        var options = await query.CreateFiltersAsync(default);
        Assert.Contains(options.Suppliers, s => s.Id == active.SupplierId);
        Assert.DoesNotContain(options.Suppliers, s => s.Id == inactive.SupplierId);
        var id = await DraftAsync(ready.Batch, ready.Location);
        Assert.DoesNotContain((await query.CreateFiltersAsync(default)).Suppliers, s => s.Id == active.SupplierId);
        Assert.Contains((await query.FiltersAsync(default)).Suppliers, s => s.Id == active.SupplierId);
        Assert.DoesNotContain((await query.EligibleAsync(active.SupplierId, null, 1, 20, default)).Items, b => b.Id == ready.Batch.ProductBatchId);
        await ConfirmAsync(Repository(), id);
        Assert.DoesNotContain((await query.CreateFiltersAsync(default)).Suppliers, s => s.Id == active.SupplierId);
    }

    private async Task<GoodsReceiptSnapshot> SnapshotAsync(long id)
    {
        await using var db = F.Context();
        var r = await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.GoodsReceiptId == id);
        return new(r.WarehouseLocationId, r.ReceivedAt, r.Note);
    }

    [ReceivingSqlFact]
    public async Task Location_options_report_physical_capacity_including_reserved_stock_but_not_drafts()
    {
        var (batch, location) = await EligibleAsync(weight: 50, capacity: 100);
        var (_, unlimited) = await EligibleAsync();
        await DraftAsync(batch, location);
        await using var db = F.Context();
        db.Inventories.Add(new Inventory { ProductBatchId = batch.ProductBatchId,
            WarehouseLocationId = location.WarehouseLocationId, QuantityOnHand = 60, ReservedQuantity = 20, Unit = "kg" });
        await db.SaveChangesAsync();
        var repository = new GoodsReceiptQueryRepository(db);
        var filters = await repository.FiltersAsync(default);
        var option = Assert.Single(filters.Locations, l => l.Id == location.WarehouseLocationId);
        Assert.Equal(60m, option.UsedWeightKg);
        Assert.Equal(40m, option.RemainingWeightKg);
        var empty = Assert.Single(filters.Locations, l => l.Id == unlimited.WarehouseLocationId);
        Assert.Equal(0m, empty.UsedWeightKg);
        Assert.Null(empty.MaxWeightKg);
        Assert.Null(empty.RemainingWeightKg);
        // Refresh reads current physical stock, regardless of how much is reserved.
        await db.Inventories.Where(i => i.WarehouseLocationId == location.WarehouseLocationId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.QuantityOnHand, 100m));
        option = Assert.Single((await repository.FiltersAsync(default)).Locations, l => l.Id == location.WarehouseLocationId);
        Assert.Equal(0m, option.RemainingWeightKg);
        await db.WarehouseLocations.Where(l => l.WarehouseLocationId == location.WarehouseLocationId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.MaxWeightKg, 90m));
        Assert.Equal(0m, Assert.Single((await repository.FiltersAsync(default)).Locations,
            l => l.Id == location.WarehouseLocationId).RemainingWeightKg);
        await db.Inventories.Where(i => i.WarehouseLocationId == location.WarehouseLocationId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.QuantityOnHand, 0m).SetProperty(i => i.ReservedQuantity, 0m));
        Assert.Equal(90m, Assert.Single((await repository.FiltersAsync(default)).Locations,
            l => l.Id == location.WarehouseLocationId).RemainingWeightKg);
    }

    [ReceivingSqlFact]
    public async Task Receipt_notifications_skip_drafts_and_reach_warehouse_participants_on_commit_only()
    {
        var (batch, location) = await EligibleAsync();
        await using var db = F.Context();
        async Task<Account> Account(string roleCode)
        {
            var role = await db.Roles.SingleOrDefaultAsync(r => r.RoleCode == roleCode)
                ?? new Role { RoleCode = roleCode, RoleName = roleCode, IsActive = true };
            var key = Guid.NewGuid().ToString("N");
            var account = new Account { Role = role, Username = key, Email = key + "@test.invalid",
                FullName = roleCode, PasswordHash = "test", AccountStatus = "ACTIVE" };
            db.Accounts.Add(account); await db.SaveChangesAsync(); return account;
        }
        var staff = await Account("OPERATION_STAFF"); var manager = await Account("WAREHOUSE_MANAGER");
        db.EmailVerificationTokens.Add(new EmailVerificationToken { AccountId = F.ActorId, TokenHash = Guid.NewGuid().ToString("N"), CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddHours(1), UsedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("account_id", staff.AccountId.ToString()), new Claim(ClaimTypes.Role, "OPERATION_STAFF")], "test")) } };
        var repo = new GoodsReceiptRepository(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(F.ConnectionString).Options, accessor);
        var request = new CreateGoodsReceiptRequest(batch.ProductBatchId, location.WarehouseLocationId, Today, "Notification test");
        var beforeDraft = await db.Notifications.CountAsync();
        var id = await repo.CreateAsync(request, staff.AccountId, default);
        async Task<List<Notification>> Notes(string type) => await db.Notifications.AsNoTracking()
            .Where(n => n.RelatedEntityType == "GOODS_RECEIPT" && n.RelatedEntityId == id.ToString() && n.NotificationType == type).ToListAsync();
        var drafts = await Notes("GOODS_RECEIPT_CREATED");
        Assert.Empty(drafts);
        Assert.False(await db.EmailOutbox.AnyAsync(x => x.EventKey == $"RECEIPT:{id}"));
        Assert.Equal(beforeDraft, await db.Notifications.CountAsync());
        Assert.Empty(await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).ToListAsync());
        var beforeDuplicate = await db.Notifications.CountAsync();
        await Assert.ThrowsAsync<ConflictException>(() => repo.CreateAsync(request, staff.AccountId, default));
        Assert.Equal(beforeDuplicate, await db.Notifications.CountAsync());
        var snapshot = await SnapshotAsync(id);
        await repo.ConfirmAsync(id, snapshot, staff.AccountId, default);
        var committed = await Notes("GOODS_RECEIPT_COMMITTED");
        var email = Assert.Single(await db.EmailOutbox.Where(x => x.EventKey == $"RECEIPT:{id}").ToListAsync());
        Assert.Equal(F.ActorId, email.AccountId); Assert.Null(email.SentAt);
        Assert.DoesNotContain(await db.EmailOutbox.ToListAsync(), x => x.EventKey.StartsWith($"BATCH:{batch.ProductBatchId}:IN_STOCK"));
        foreach (var accountId in new[] { staff.AccountId, manager.AccountId })
            Assert.Single(committed, n => n.AccountId == accountId);
        Assert.True(await db.Notifications.AnyAsync(n => n.AccountId == F.ActorId && n.NotificationType == "BATCH_STATUS"
            && n.RelatedEntityId == batch.ProductBatchId.ToString() && n.Message.Contains("Đã nhập kho")));
        var afterConfirm = await db.Notifications.CountAsync();
        await repo.ConfirmAsync(id, snapshot, staff.AccountId, default);
        Assert.Equal(afterConfirm, await db.Notifications.CountAsync());
        Assert.Equal(1000, await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).SumAsync(i => i.QuantityOnHand));
    }

    private static ProductBatchQrCodeService QrService(AppDbContext db, IQrImageStorage storage) => new(
        new QrCodeRepository(db), new PngQrCodeRenderer(), storage,
        new QrCodeOptions { PublicFrontendBaseUrl = "https://saw.test.invalid" },
        NullLogger<ProductBatchQrCodeService>.Instance);

    [ReceivingSqlFact]
    public async Task E_pass_lookup_draft_confirm_and_public_qr_use_the_same_eligibility()
    {
        var (batch, location) = await EligibleAsync(weight: 1234.567m, grade: "E");
        await using var db = F.Context();
        var lookup = await Service(db).EligibleAsync(F.SupplierId, batch.BatchCode, 1, 20, default);
        Assert.Equal(batch.ProductBatchId, Assert.Single(lookup.Items).Id);
        var qrRepository = new QrCodeRepository(db);
        Assert.Contains(batch.ProductBatchId, await qrRepository.GetCandidatesAsync(batch.ProductBatchId - 1, 100, default));

        // Real SQL repository/PNG renderer, fake image storage: never upload test assets to Cloudinary.
        var storage = new Mock<IQrImageStorage>();
        storage.SetupGet(s => s.IsConfigured).Returns(true);
        storage.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://image.test.invalid/e-pass.png");
        await QrService(db, storage.Object).GenerateAsync(batch.ProductBatchId, default);
        var code = await db.QrCodes.AsNoTracking().SingleAsync(q => q.ProductBatchId == batch.ProductBatchId && q.IsActive);
        Assert.Equal("READY", (await QrService(db, storage.Object).GetAsync(batch.ProductBatchId, default)).Status);
        var traceability = new TraceabilityService(new TraceabilityRepository(db));
        var trace = await traceability.GetAsync(code.PublicToken, default);
        Assert.Equal("E", trace.Quality.Grade); Assert.Equal("PASS", trace.Quality.Result);

        var historyBefore = await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId);
        var draft = await Service(db).CreateAsync(new(batch.ProductBatchId, location.WarehouseLocationId, Today, "E/PASS receipt"), F.ActorId, default);
        Assert.Equal("DRAFT", draft.ReceiptStatus);
        Assert.Equal(100, draft.ReceivedQuantity); Assert.Equal(1234.567m, draft.WeightInKg); Assert.Equal("Bao", draft.Unit);
        Assert.Empty(await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).ToListAsync());
        Assert.Equal("APPROVED_FOR_STORAGE", (await db.ProductBatches.AsNoTracking().SingleAsync(b => b.ProductBatchId == batch.ProductBatchId)).BatchStatus);
        Assert.Equal(historyBefore, await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId));

        var confirm = new ConfirmGoodsReceiptRequest(draft.Snapshot);
        var committed = await Service(db).ConfirmAsync(draft.Id, confirm, F.ActorId, default);
        Assert.Equal("COMMITTED", committed.ReceiptStatus);
        var inventory = await db.Inventories.AsNoTracking().SingleAsync(i => i.ProductBatchId == batch.ProductBatchId);
        Assert.Equal(1234.567m, inventory.QuantityOnHand); Assert.Equal(0, inventory.ReservedQuantity); Assert.Equal("kg", inventory.Unit);
        Assert.Equal("IN_STOCK", (await db.ProductBatches.AsNoTracking().SingleAsync(b => b.ProductBatchId == batch.ProductBatchId)).BatchStatus);
        Assert.Single(await db.BatchStatusHistories.Where(h => h.ProductBatchId == batch.ProductBatchId && h.NewStatus == "IN_STOCK").ToListAsync());
        var auditCount = await db.AuditLogs.CountAsync();
        var historyCount = await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId);
        await Service(db).ConfirmAsync(draft.Id, confirm, F.ActorId, default);
        Assert.Equal(1234.567m, (await db.Inventories.AsNoTracking().SingleAsync(i => i.ProductBatchId == batch.ProductBatchId)).QuantityOnHand);
        Assert.Equal(auditCount, await db.AuditLogs.CountAsync());
        Assert.Equal(historyCount, await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId));
        trace = await traceability.GetAsync(code.PublicToken, default);
        Assert.Equal("E", trace.Quality.Grade); Assert.Equal("PASS", trace.Quality.Result);
        Assert.Contains(trace.Milestones, m => m.Type == "RECEIVED");
        Assert.Equal("READY", (await QrService(db, storage.Object).GetAsync(batch.ProductBatchId, default)).Status);
        storage.Verify(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [ReceivingSqlFact]
    public async Task B_and_E_fail_are_rejected_by_lookup_draft_qr_and_public_traceability()
    {
        foreach (var grade in new[] { "B", "E" })
        {
            var (batch, location) = await EligibleAsync(grade: grade, result: "FAIL");
            await using var db = F.Context();
            Assert.Empty((await Service(db).EligibleAsync(F.SupplierId, batch.BatchCode, 1, 20, default)).Items);
            var audits = await db.AuditLogs.CountAsync();
            await Assert.ThrowsAsync<ConflictException>(() => DraftAsync(batch, location));
            Assert.Equal(audits, await db.AuditLogs.CountAsync());
            Assert.Empty(await db.GoodsReceipts.Where(r => r.ProductBatchId == batch.ProductBatchId).ToListAsync());
            Assert.Empty(await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).ToListAsync());
            Assert.DoesNotContain(batch.ProductBatchId, await new QrCodeRepository(db).GetCandidatesAsync(batch.ProductBatchId - 1, 100, default));
            var storage = new Mock<IQrImageStorage>();
            storage.SetupGet(s => s.IsConfigured).Returns(true);
            await QrService(db, storage.Object).GenerateAsync(batch.ProductBatchId, default);
            storage.Verify(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.Null(await new QrCodeRepository(db).SaveGeneratedAsync(batch.ProductBatchId, new string('a', 64),
                "https://saw.test.invalid/trace/fail", "https://image.test.invalid/fail.png", default));
            Assert.Empty(await db.QrCodes.Where(q => q.ProductBatchId == batch.ProductBatchId).ToListAsync());
            // Even a pre-existing ready QR must not expose a failed lot.
            var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            var code = new QrCode { ProductBatchId = batch.ProductBatchId, PublicToken = token,
                TraceabilityUrl = "https://saw.test.invalid/trace/" + token, QrImageUrl = "https://image.test.invalid/fail.png", IsActive = true };
            db.QrCodes.Add(code); await db.SaveChangesAsync();
            Assert.Equal("UNAVAILABLE", (await QrService(db, storage.Object).GetAsync(batch.ProductBatchId, default)).Status);
            await Assert.ThrowsAsync<GoneException>(() => new TraceabilityService(new TraceabilityRepository(db)).GetAsync(code.PublicToken, default));
        }
    }

    [ReceivingSqlFact]
    public async Task Newest_unfinished_or_failed_qc_is_not_bypassed_by_an_older_E_pass()
    {
        foreach (var state in new[] { "DRAFT", "IN_PROGRESS", "FAIL", "MISSING_COMPLETED_AT" })
        {
            // Test both before draft creation and after a draft has already been saved.
            foreach (var hasDraft in new[] { false, true })
            {
                var (batch, location) = await EligibleAsync(grade: "E");
                var id = hasDraft ? await DraftAsync(batch, location) : (long?)null;
                await using var db = F.Context();
                var previous = await db.QcInspections.AsNoTracking().SingleAsync(q => q.ProductBatchId == batch.ProductBatchId);
                var latest = F.Inspection(batch.ProductBatchId, state is "DRAFT" or "IN_PROGRESS" ? state : "COMPLETED");
                latest.StartedAt = previous.StartedAt.AddSeconds(1);
                latest.CompletedAt = state is "FAIL" ? latest.StartedAt.AddSeconds(1) : null;
                latest.QualityGrade = "E"; latest.QcResult = state == "FAIL" ? "FAIL" : "PASS";
                db.QcInspections.Add(latest); await db.SaveChangesAsync();
                var audits = await db.AuditLogs.CountAsync();
                var history = await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId);
                if (id.HasValue) await Assert.ThrowsAsync<ConflictException>(() => ConfirmAsync(Repository(), id.Value));
                else
                {
                    Assert.Empty((await Service(db).EligibleAsync(F.SupplierId, batch.BatchCode, 1, 20, default)).Items);
                    await Assert.ThrowsAsync<ConflictException>(() => DraftAsync(batch, location));
                }
                Assert.Equal(audits, await db.AuditLogs.CountAsync());
                Assert.Equal(history, await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId));
                Assert.Empty(await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).ToListAsync());
                Assert.Equal("APPROVED_FOR_STORAGE", (await db.ProductBatches.AsNoTracking().SingleAsync(b => b.ProductBatchId == batch.ProductBatchId)).BatchStatus);
                if (id.HasValue) Assert.Equal("DRAFT", (await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.GoodsReceiptId == id)).ReceiptStatus);
                Assert.DoesNotContain(batch.ProductBatchId, await new QrCodeRepository(db).GetCandidatesAsync(batch.ProductBatchId - 1, 100, default));
                var storage = new Mock<IQrImageStorage>();
                storage.SetupGet(s => s.IsConfigured).Returns(true);
                await QrService(db, storage.Object).GenerateAsync(batch.ProductBatchId, default);
                storage.Verify(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
                var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                var code = new QrCode { ProductBatchId = batch.ProductBatchId, PublicToken = token,
                    TraceabilityUrl = "https://saw.test.invalid/trace/" + token, QrImageUrl = "https://image.test.invalid/stale.png", IsActive = true };
                db.QrCodes.Add(code); await db.SaveChangesAsync();
                await Assert.ThrowsAsync<GoneException>(() => new TraceabilityService(new TraceabilityRepository(db)).GetAsync(code.PublicToken, default));
            }
        }
    }

    [ReceivingSqlFact]
    public async Task Edit_whitelist_audit_null_and_stale_edit_or_confirm_are_protected()
    {
        var (batch, location) = await EligibleAsync(); var id = await DraftAsync(batch, location);
        var (_, destination) = await EligibleAsync(); var old = await SnapshotAsync(id);
        await using var db = F.Context();
        var before = await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.GoodsReceiptId == id);
        var history = await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId);
        var request = new UpdateGoodsReceiptDraftRequest(destination.WarehouseLocationId, Today.AddDays(-1), "  edited  ", old);
        var updated = await Service(db).UpdateDraftAsync(id, request, F.ActorId, default);
        Assert.Equal("edited", updated.Note);
        var after = await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.GoodsReceiptId == id);
        Assert.Equal(before.ProductBatchId, after.ProductBatchId); Assert.Equal(before.ReceiptCode, after.ReceiptCode);
        Assert.Equal(before.OperationAccountId, after.OperationAccountId); Assert.Equal(before.ReceivedQuantity, after.ReceivedQuantity);
        Assert.Equal(before.Unit, after.Unit); Assert.Equal(before.WeightInKg, after.WeightInKg);
        Assert.Equal("DRAFT", after.ReceiptStatus); Assert.Null(after.CommittedAt);
        Assert.Equal(destination.WarehouseLocationId, after.WarehouseLocationId);
        Assert.Equal(Today.AddDays(-1).ToDateTime(TimeOnly.MinValue), after.ReceivedAt);
        Assert.Empty(await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).ToListAsync());
        Assert.Equal("APPROVED_FOR_STORAGE", (await db.ProductBatches.AsNoTracking().SingleAsync(b => b.ProductBatchId == batch.ProductBatchId)).BatchStatus);
        Assert.Equal(history, await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId));
        var audit = Assert.Single(await db.AuditLogs.Where(a => a.EntityName == "GOODS_RECEIPT" && a.EntityId == "GoodsReceiptId=" + id && a.ActionType == "UPDATE").ToListAsync());
        Assert.Equal(F.ActorId, audit.AccountId); Assert.Contains("Test receipt", audit.OldDataJson); Assert.Contains("edited", audit.NewDataJson);
        var count = await db.AuditLogs.CountAsync();
        await Assert.ThrowsAsync<ConflictException>(() => Repository().UpdateDraftAsync(id, request, F.ActorId, default));
        await Assert.ThrowsAsync<ConflictException>(() => Repository().ConfirmAsync(id, old, F.ActorId, default));
        Assert.Equal(count, await db.AuditLogs.CountAsync());
        await Service(db).UpdateDraftAsync(id, request with { ExpectedSnapshot = updated.Snapshot, Note = "  " }, F.ActorId, default);
        Assert.Null((await SnapshotAsync(id)).Note);
        await ConfirmAsync(Repository(), id);
        Assert.Equal(destination.WarehouseLocationId, (await db.Inventories.SingleAsync(i => i.ProductBatchId == batch.ProductBatchId)).WarehouseLocationId);
        var committedSnapshot = await SnapshotAsync(id);
        await Assert.ThrowsAsync<ConflictException>(() => Repository().UpdateDraftAsync(id, request with { ExpectedSnapshot = committedSnapshot }, F.ActorId, default));
    }

    private sealed class PauseCommitInterceptor : DbTransactionInterceptor
    {
        public int SessionId { get; private set; }
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            SessionId = ((SqlConnection)transaction.Connection!).ServerProcessId;
            Ready.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return result;
        }
    }

    private sealed class ReceiptReadInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource<int> Session { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("GOODS_RECEIPT")) Session.TrySetResult(((SqlConnection)command.Connection!).ServerProcessId);
            return ValueTask.FromResult(result);
        }
    }

    [ReceivingSqlFact]
    public async Task Edit_and_confirm_compete_in_both_commit_orders_on_sql_server()
    {
        foreach (var editFirst in new[] { true, false })
        {
            var (batch, location) = await EligibleAsync(); var id = await DraftAsync(batch, location);
            var old = await SnapshotAsync(id);
            var request = new UpdateGoodsReceiptDraftRequest(location.WarehouseLocationId, Today, "new reviewed note", old);
            var pause = new PauseCommitInterceptor();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(F.ConnectionString,
                sql => sql.EnableRetryOnFailure(3)).AddInterceptors(pause).Options;
            var firstRepo = new GoodsReceiptRepository(options, Accessor);
            var first = editFirst ? firstRepo.UpdateDraftAsync(id, request, F.ActorId, default)
                : firstRepo.ConfirmAsync(id, old, F.ActorId, default);
            await pause.Ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var read = new ReceiptReadInterceptor();
            var secondRepo = new GoodsReceiptRepository(new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlServer(F.ConnectionString, sql => sql.EnableRetryOnFailure(3)).AddInterceptors(read).Options, Accessor);
            var second = editFirst ? secondRepo.ConfirmAsync(id, old, F.ActorId, default)
                : secondRepo.UpdateDraftAsync(id, request, F.ActorId, default);
            try { await F.AssertBlockedAsync(await read.Session.Task.WaitAsync(TimeSpan.FromSeconds(10)), pause.SessionId); }
            finally { pause.Release.TrySetResult(); }
            await first;
            await Assert.ThrowsAsync<ConflictException>(() => second);
            await using var db = F.Context();
            var r = await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.GoodsReceiptId == id);
            Assert.Equal(editFirst ? "DRAFT" : "COMMITTED", r.ReceiptStatus);
            Assert.Equal(editFirst ? "new reviewed note" : old.Note, r.Note);
            Assert.Equal(editFirst ? 0 : 1000, await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).SumAsync(i => i.QuantityOnHand));
            Assert.Single(await db.AuditLogs.Where(a => a.EntityName == "GOODS_RECEIPT" && a.EntityId == "GoodsReceiptId=" + id && a.ActionType == "UPDATE").ToListAsync());
            if (editFirst) await ConfirmAsync(Repository(), id);
        }
    }

    [GoodsReceiptBrowserFact]
    public async Task Browser_draft_list_reopen_confirm_and_inventory()
    {
        var (batch, location) = await EligibleAsync();
        using var client = await F.ApiAsync();
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "Capstone_SAW_FE"))) root = root.Parent;
        Assert.NotNull(root);
        var start = new ProcessStartInfo("node") { WorkingDirectory = Path.Combine(root.FullName, "Capstone_SAW_FE"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("tests/goods-receipts-browser.mjs");
        start.Environment["SAW_TEST_API_URL"] = client.BaseAddress!.ToString();
        start.Environment["SAW_TEST_BATCH_ID"] = batch.ProductBatchId.ToString();
        start.Environment["SAW_TEST_BATCH_CODE"] = batch.BatchCode;
        start.Environment["SAW_TEST_SUPPLIER_ID"] = F.SupplierId.ToString();
        start.Environment["SAW_TEST_LOCATION_ID"] = location.WarehouseLocationId.ToString();
        start.Environment["SAW_TEST_TOKEN"] = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("uc28-test", "uc28-test",
            [new Claim("account_id", F.ActorId.ToString()), new Claim(ClaimTypes.Role, "OPERATION_STAFF")], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ReceivingSqlFixture.JwtKey)), SecurityAlgorithms.HmacSha256)));
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromMinutes(4)).Token); }
        catch { process.Kill(entireProcessTree: true); throw; }
        Assert.True(process.ExitCode == 0, await output + await error);
        await using var db = F.Context();
        var receipt = await db.GoodsReceipts.SingleAsync(r => r.ProductBatchId == batch.ProductBatchId);
        Assert.Equal("COMMITTED", receipt.ReceiptStatus); Assert.Equal("Browser receiving test", receipt.Note);
        Assert.Equal(1000, (await db.Inventories.SingleAsync(i => i.ProductBatchId == batch.ProductBatchId)).QuantityOnHand);
    }

    [ReceivingSqlFact]
    public async Task Draft_then_commit_uses_verified_kg_once_and_preserves_supplier_and_reserved_data()
    {
        var (batch, location) = await EligibleAsync();
        var id = await DraftAsync(batch, location);
        await using var db = F.Context();
        Assert.Empty(await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).ToListAsync());
        Assert.Equal("APPROVED_FOR_STORAGE", (await db.ProductBatches.AsNoTracking().SingleAsync(b => b.ProductBatchId == batch.ProductBatchId)).BatchStatus);
        var draft = await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.GoodsReceiptId == id);
        Assert.Equal(100, draft.ReceivedQuantity); Assert.Equal(1000, draft.WeightInKg); Assert.Equal("Bao", draft.Unit); Assert.Null(draft.CommittedAt);
        db.Inventories.Add(new Inventory { ProductBatchId = batch.ProductBatchId, WarehouseLocationId = location.WarehouseLocationId, QuantityOnHand = 30, ReservedQuantity = 5, Unit = "kg" });
        await db.SaveChangesAsync();
        await ConfirmAsync(Repository(), id);
        var auditCount = await db.AuditLogs.CountAsync();
        var historyCount = await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId);
        await ConfirmAsync(Repository(), id);
        Assert.Equal(auditCount, await db.AuditLogs.CountAsync());
        Assert.Equal(historyCount, await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId));
        var stock = await db.Inventories.AsNoTracking().SingleAsync(i => i.ProductBatchId == batch.ProductBatchId);
        Assert.Equal(1030, stock.QuantityOnHand); Assert.Equal(5, stock.ReservedQuantity); Assert.Equal(1025, stock.AvailableQuantity); Assert.Equal("kg", stock.Unit);
        var after = await db.ProductBatches.AsNoTracking().SingleAsync(b => b.ProductBatchId == batch.ProductBatchId);
        Assert.Equal("IN_STOCK", after.BatchStatus); Assert.Equal(batch.DeclaredQuantity, after.DeclaredQuantity); Assert.Equal(batch.WeightInKg, after.WeightInKg);
        Assert.Equal("Supplier note", after.Note);
        var history = await db.BatchStatusHistories.SingleAsync(h => h.ProductBatchId == batch.ProductBatchId && h.NewStatus == "IN_STOCK");
        Assert.Equal(F.ActorId, history.ChangedByAccountId);
        Assert.Contains(await db.AuditLogs.Where(a => a.EntityName == "GOODS_RECEIPT" && a.ActionType == "UPDATE").ToListAsync(), a => a.AccountId == F.ActorId && a.NewDataJson!.Contains("COMMITTED"));
        await Assert.ThrowsAsync<SqlException>(() => db.GoodsReceipts.Where(r => r.GoodsReceiptId == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Note, "forbidden")));
        await Assert.ThrowsAsync<SqlException>(() => db.GoodsReceipts.Where(r => r.GoodsReceiptId == id).ExecuteDeleteAsync());
        await Assert.ThrowsAsync<ConflictException>(() => DraftAsync(batch, location));
    }

    private sealed class RetryCommitInterceptor(bool afterCommit) : DbTransactionInterceptor
    {
        public int Failures { get; private set; }
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!afterCommit && Failures++ == 0) throw new TimeoutException("Test transient failure before commit");
            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        }
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (afterCommit && Failures++ == 0) throw new TimeoutException("Test unknown successful commit outcome");
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    [ReceivingSqlFact]
    public async Task Execution_strategy_retries_rollback_and_unknown_commit_without_double_inventory()
    {
        foreach (var afterCommit in new[] { false, true })
        {
            var (batch, location) = await EligibleAsync();
            var interceptor = new RetryCommitInterceptor(afterCommit);
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(F.ConnectionString,
                sql => sql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(10), null)).AddInterceptors(interceptor).Options;
            var repo = new GoodsReceiptRepository(options, Accessor);
            var id = await repo.CreateAsync(new(batch.ProductBatchId, location.WarehouseLocationId, Today, null), F.ActorId, default);
            Assert.True(interceptor.Failures >= 2);
            interceptor = new RetryCommitInterceptor(afterCommit);
            options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(F.ConnectionString,
                sql => sql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(10), null)).AddInterceptors(interceptor).Options;
            repo = new GoodsReceiptRepository(options, Accessor);
            await ConfirmAsync(repo, id);
            Assert.True(interceptor.Failures >= 2);
            await using var db = F.Context();
            Assert.Single(await db.GoodsReceipts.Where(r => r.ProductBatchId == batch.ProductBatchId).ToListAsync());
            Assert.Single(await db.Notifications.Where(n => n.AccountId == F.ActorId && n.NotificationType == "GOODS_RECEIPT_COMMITTED"
                && n.RelatedEntityType == "GOODS_RECEIPT" && n.RelatedEntityId == id.ToString()).ToListAsync());
            Assert.False(await db.Notifications.AnyAsync(n => n.NotificationType == "GOODS_RECEIPT_CREATED"
                && n.RelatedEntityId == id.ToString()));
            Assert.Equal(1000, (await db.Inventories.SingleAsync(i => i.ProductBatchId == batch.ProductBatchId)).QuantityOnHand);
            Assert.Single(await db.BatchStatusHistories.Where(h => h.ProductBatchId == batch.ProductBatchId && h.NewStatus == "IN_STOCK").ToListAsync());
            Assert.Single(await db.AuditLogs.Where(a => a.EntityName == "GOODS_RECEIPT" && a.ActionType == "UPDATE" && a.EntityId == "GoodsReceiptId=" + id).ToListAsync());
        }
    }

    [ReceivingSqlFact]
    public async Task Receipt_keeps_uc28_locked_and_public_qr_readable_after_stock_commit()
    {
        var (batch, location) = await EligibleAsync(); var id = await DraftAsync(batch, location);
        await using var db = F.Context();
        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        db.QrCodes.Add(new QrCode { ProductBatchId = batch.ProductBatchId, PublicToken = token,
            TraceabilityUrl = "https://test.invalid/trace/" + token, QrImageUrl = "https://test.invalid/qr.png", IsActive = true, GeneratedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await ConfirmAsync(Repository(), id);
        var publicResult = await new SAW.Application.Features.Traceability.Services.TraceabilityService(new TraceabilityRepository(db)).GetAsync(token, default);
        Assert.Equal(batch.BatchCode, publicResult.BatchCode);
        Assert.Contains(publicResult.Milestones, m => m.Type == "RECEIVED");
        var result = await new ProductBatchVerificationRepository(db, Accessor).UpdateAsync(batch.ProductBatchId,
            batch.UpdatedAt, batch.CreatedAt, F.ActorId, new(100, 1000, null, null, null, null), default);
        Assert.Equal(SAW.Application.Repositories.ProductBatchReceivingUpdateResult.QcReceived, result);
    }

    [ReceivingSqlFact]
    public async Task Concurrent_drafts_and_confirms_do_not_duplicate_stock()
    {
        var (batch, location) = await EligibleAsync();
        async Task<long?> Create() { try { return await DraftAsync(batch, location); } catch (ConflictException) { return null; } }
        var results = await Task.WhenAll(Create(), Create());
        var id = Assert.Single(results, r => r.HasValue)!.Value;
        await Task.WhenAll(ConfirmAsync(Repository(), id), ConfirmAsync(Repository(), id));
        await using var db = F.Context();
        Assert.Single(await db.GoodsReceipts.Where(r => r.ProductBatchId == batch.ProductBatchId).ToListAsync());
        Assert.Equal(1000, (await db.Inventories.SingleAsync(i => i.ProductBatchId == batch.ProductBatchId)).QuantityOnHand);
        Assert.Single(await db.BatchStatusHistories.Where(h => h.ProductBatchId == batch.ProductBatchId && h.NewStatus == "IN_STOCK").ToListAsync());
    }

    [ReceivingSqlFact]
    public async Task Competing_batches_obey_each_location_limit_not_legacy_total_limit()
    {
        foreach (var wholeWarehouse in new[] { false, true })
        {
            var (a, location) = await EligibleAsync(1000, wholeWarehouse ? null : 1500);
            var (b, secondLocation) = await EligibleAsync();
            await using var db = F.Context();
            if (wholeWarehouse)
            {
                var current = await db.Inventories.SumAsync(i => (decimal?)i.QuantityOnHand) ?? 0;
                db.WarehouseSettings.Add(new WarehouseSetting { WarehouseSettingId = 1, WarehouseName = "Test", MaxCapacityKg = current + 1500 });
                await db.SaveChangesAsync();
            }
            try
            {
                var first = await DraftAsync(a, location); var second = await DraftAsync(b, wholeWarehouse ? secondLocation : location);
                async Task<bool> Commit(long id) { try { await ConfirmAsync(Repository(), id); return true; } catch (ConflictException) { return false; } }
                var results = await Task.WhenAll(Commit(first), Commit(second));
                Assert.Equal(wholeWarehouse ? 2 : 1, results.Count(r => r));
                Assert.Equal(wholeWarehouse ? 2000 : 1000, await db.Inventories.Where(i => i.ProductBatchId == a.ProductBatchId || i.ProductBatchId == b.ProductBatchId).SumAsync(i => i.QuantityOnHand));
            }
            finally { if (wholeWarehouse) await db.WarehouseSettings.ExecuteDeleteAsync(); }
        }
    }

    [ReceivingSqlFact]
    public async Task Latest_qc_missing_verified_inactive_location_and_status_are_rechecked_at_write()
    {
        var (batch, location) = await EligibleAsync();
        var id = await DraftAsync(batch, location);
        await using var db = F.Context();
        var auditCount = await db.AuditLogs.CountAsync();
        db.QcInspections.Add(F.Inspection(batch.ProductBatchId)); await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ConflictException>(() => ConfirmAsync(Repository(), id));
        Assert.Empty(await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).ToListAsync());
        Assert.Equal("DRAFT", (await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.GoodsReceiptId == id)).ReceiptStatus);
        Assert.Equal(auditCount + 1, await db.AuditLogs.CountAsync()); // Only the fixture QC insertion.
        foreach (var state in new[] { "SUBMITTED", "PENDING_QC", "QUARANTINE", "REJECTED", "CANCELLED" })
        {
            var (invalid, loc) = await EligibleAsync();
            await db.ProductBatches.Where(b => b.ProductBatchId == invalid.ProductBatchId).ExecuteUpdateAsync(s => s.SetProperty(b => b.BatchStatus, state));
            await Assert.ThrowsAsync<ConflictException>(() => DraftAsync(invalid, loc));
        }
        var (missing, active) = await EligibleAsync();
        await db.ProductBatches.Where(b => b.ProductBatchId == missing.ProductBatchId).ExecuteUpdateAsync(s => s.SetProperty(b => b.VerifiedWeightInKg, (decimal?)null));
        await Assert.ThrowsAsync<ConflictException>(() => DraftAsync(missing, active));
        var (valid, inactive) = await EligibleAsync();
        await db.WarehouseLocations.Where(l => l.WarehouseLocationId == inactive.WarehouseLocationId).ExecuteUpdateAsync(s => s.SetProperty(l => l.LocationStatus, "INACTIVE"));
        await Assert.ThrowsAsync<ConflictException>(() => DraftAsync(valid, inactive));
    }

    [ReceivingSqlFact]
    public async Task Changed_snapshot_and_two_legacy_drafts_cannot_receive_twice()
    {
        var (batch, location) = await EligibleAsync(); var id = await DraftAsync(batch, location);
        await using var db = F.Context();
        await db.ProductBatches.Where(b => b.ProductBatchId == batch.ProductBatchId).ExecuteUpdateAsync(s => s.SetProperty(b => b.VerifiedQuantity, 101m));
        await Assert.ThrowsAsync<ConflictException>(() => ConfirmAsync(Repository(), id));
        Assert.Empty(await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).ToListAsync());
        var (legacy, loc) = await EligibleAsync(); var first = await DraftAsync(legacy, loc);
        var duplicate = new GoodsReceipt { ProductBatchId = legacy.ProductBatchId, WarehouseLocationId = loc.WarehouseLocationId,
            OperationAccountId = F.ActorId, ReceiptCode = Guid.NewGuid().ToString(), Unit = "Bao", ReceivedQuantity = 100, WeightInKg = 1000, ReceivedAt = DateTime.UtcNow };
        db.Add(duplicate); await db.SaveChangesAsync();
        async Task<bool> Commit(long receiptId) { try { await ConfirmAsync(Repository(), receiptId); return true; } catch (ConflictException) { return false; } }
        Assert.Single(await Task.WhenAll(Commit(first), Commit(duplicate.GoodsReceiptId)), x => x);
        Assert.Equal(1000, await db.Inventories.Where(i => i.ProductBatchId == legacy.ProductBatchId).SumAsync(i => i.QuantityOnHand));
    }

    [ReceivingSqlFact]
    public async Task Failure_during_stock_write_rolls_back_receipt_batch_history_and_audit()
    {
        var (batch, location) = await EligibleAsync(); var id = await DraftAsync(batch, location);
        await using var db = F.Context();
        var audits = await db.AuditLogs.CountAsync();
        var notifications = await db.Notifications.CountAsync();
        var history = await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId);
        // Test-only constraint guarantees a real SQL failure during the stock write.
        var failureDdl = "ALTER TABLE INVENTORY ADD CONSTRAINT CK_RECEIPT_TEST_FAILURE CHECK (ProductBatchID <> "
            + batch.ProductBatchId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";
        await db.Database.ExecuteSqlRawAsync(failureDdl);
        try
        {
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => ConfirmAsync(Repository(), id));
            Assert.Equal(547, Assert.IsType<SqlException>(failure.InnerException).Number);
        }
        finally { await db.Database.ExecuteSqlRawAsync("ALTER TABLE INVENTORY DROP CONSTRAINT CK_RECEIPT_TEST_FAILURE"); }
        Assert.Equal(audits, await db.AuditLogs.CountAsync());
        Assert.Equal(notifications, await db.Notifications.CountAsync());
        Assert.Equal(history, await db.BatchStatusHistories.CountAsync(h => h.ProductBatchId == batch.ProductBatchId));
        Assert.Equal("DRAFT", (await db.GoodsReceipts.SingleAsync(r => r.GoodsReceiptId == id)).ReceiptStatus);
        Assert.Equal("APPROVED_FOR_STORAGE", (await db.ProductBatches.SingleAsync(b => b.ProductBatchId == batch.ProductBatchId)).BatchStatus);
        Assert.Empty(await db.Inventories.Where(i => i.ProductBatchId == batch.ProductBatchId).ToListAsync());
    }

    [ReceivingSqlFact]
    public async Task List_filters_sort_paging_and_api_authorization_and_untrusted_fields()
    {
        var (batch, location) = await EligibleAsync();
        using var client = await F.ApiAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/operation/goods-receipts")).StatusCode);
        string Token(string role) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("uc28-test", "uc28-test",
            [new Claim("account_id", F.ActorId.ToString()), new Claim(ClaimTypes.Role, role)], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ReceivingSqlFixture.JwtKey)), SecurityAlgorithms.HmacSha256)));
        foreach (var role in new[] { "SUPPLIER", "QC_STAFF", "WAREHOUSE_MANAGER" })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(role));
            foreach (var path in new[] { "", "/1", "/filters", "/eligible-batches" })
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/operation/goods-receipts" + path)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/operation/goods-receipts", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/operation/goods-receipts/1/draft", new { })).StatusCode);
        }
        // Administrators retain read access, while all writes remain staff-only.
        foreach (var role in new[] { "ADMINISTRATOR" })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(role));
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/operation/goods-receipts")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/operation/goods-receipts", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/operation/goods-receipts/1/draft", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/operation/goods-receipts/1/confirm", new { })).StatusCode);
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token("OPERATION_STAFF"));
        var created = await client.PostAsJsonAsync("/api/operation/goods-receipts", new { productBatchId = batch.ProductBatchId,
            warehouseLocationId = location.WarehouseLocationId, receivedDate = Today, note = " test ", receivedQuantity = 1,
            weightInKg = 1, operationAccountId = -1, supplierId = -1, receiptStatus = "COMMITTED" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        await using var db = F.Context();
        var receipt = await db.GoodsReceipts.SingleAsync(r => r.ProductBatchId == batch.ProductBatchId);
        Assert.Equal(F.ActorId, receipt.OperationAccountId); Assert.Equal(1000, receipt.WeightInKg); Assert.Equal("DRAFT", receipt.ReceiptStatus); Assert.Equal("test", receipt.Note);
        var service = Service(db);
        var found = await service.SearchAsync(new(Search: batch.BatchCode, SupplierId: F.SupplierId, WarehouseLocationId: location.WarehouseLocationId, FromDate: Today, ToDate: Today, Status: "DRAFT", PageSize: 1), default);
        Assert.Equal(1, found.TotalCount); Assert.Equal(receipt.GoodsReceiptId, Assert.Single(found.Items).Id);
        var query = new GoodsReceiptQuery(PageSize: 2, SortBy: "receivedAtDesc");
        var page1 = await service.SearchAsync(query, default); var page2 = await service.SearchAsync(query with { Page = 2 }, default);
        Assert.Empty(page1.Items.Select(r => r.Id).Intersect(page2.Items.Select(r => r.Id)));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/operation/goods-receipts?page=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/operation/goods-receipts?fromDate=2026-02-02&toDate=2026-01-01")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/operation/goods-receipts/9223372036854775807")).StatusCode);
        var snapshot = new GoodsReceiptSnapshot(receipt.WarehouseLocationId, receipt.ReceivedAt, receipt.Note);
        var editPath = $"/api/operation/goods-receipts/{receipt.GoodsReceiptId}/draft";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(editPath, new {
            warehouseLocationId = location.WarehouseLocationId, receivedDate = Today, note = "tampered",
            expectedSnapshot = snapshot, receivedQuantity = 999, productBatchId = -1, receiptStatus = "COMMITTED"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(editPath,
            new UpdateGoodsReceiptDraftRequest(location.WarehouseLocationId, Today.AddDays(1), null, snapshot))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(editPath,
            new UpdateGoodsReceiptDraftRequest(location.WarehouseLocationId, Today, new string('x', 1001), snapshot))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/operation/goods-receipts/{receipt.GoodsReceiptId}/confirm", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(editPath,
            new UpdateGoodsReceiptDraftRequest(location.WarehouseLocationId, Today, null, snapshot with { Note = "stale" }))).StatusCode);
        await db.WarehouseLocations.Where(l => l.WarehouseLocationId == location.WarehouseLocationId).ExecuteUpdateAsync(s => s.SetProperty(l => l.LocationStatus, "INACTIVE"));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(editPath,
            new UpdateGoodsReceiptDraftRequest(location.WarehouseLocationId, Today, null, snapshot))).StatusCode);
        await db.WarehouseLocations.Where(l => l.WarehouseLocationId == location.WarehouseLocationId).ExecuteUpdateAsync(s => s.SetProperty(l => l.LocationStatus, "ACTIVE"));
        var confirm = await client.PutAsJsonAsync($"/api/operation/goods-receipts/{receipt.GoodsReceiptId}/confirm", new ConfirmGoodsReceiptRequest(new(receipt.WarehouseLocationId, receipt.ReceivedAt, receipt.Note)));
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(editPath,
            new UpdateGoodsReceiptDraftRequest(location.WarehouseLocationId, Today, null, snapshot))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/operation/goods-receipts/{receipt.GoodsReceiptId}/confirm", new ConfirmGoodsReceiptRequest(new(receipt.WarehouseLocationId, receipt.ReceivedAt, receipt.Note)))).StatusCode);
        var committed = await service.SearchAsync(new(Search: batch.BatchCode, Status: "COMMITTED"), default);
        Assert.Single(committed.Items);
    }
}
