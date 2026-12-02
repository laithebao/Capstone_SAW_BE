using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SAW.Application.Exceptions;
using SAW.Application.Features.ProductBatches.Dtos;
using SAW.Application.Features.SupplyContracts;
using SAW.Application.Repositories;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.GoodsReceipts;
using SupplierBatchRepository = SAW.Infrastructure.Repositories.Suppliers.ProductBatchRepository;

namespace SAW.Test.Infrastructure.ProductBatches;

public sealed class ContractDeliveryQuotaSqlTests(GoodsReceiptSqlFixture fixture) : IClassFixture<GoodsReceiptSqlFixture>
{
    private ReceivingSqlFixture F => fixture.Database;
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
    private IHttpContextAccessor Accessor => new HttpContextAccessor();

    private async Task<long> ContractAsync()
    {
        await using var db = F.Context();
        if (!await db.SupplierCropTypes.AnyAsync(x => x.SupplierId == F.SupplierId && x.CropTypeId == F.CropTypeId))
            db.SupplierCropTypes.Add(new() { SupplierId = F.SupplierId, CropTypeId = F.CropTypeId, IsActive = true });
        var contract = new SupplyContract
        {
            ContractCode = "QUOTA-" + Guid.NewGuid().ToString("N"), SupplierId = F.SupplierId,
            CropTypeId = F.CropTypeId, WarehouseManagerAccountId = F.ActorId,
            ContractStatus = "APPROVED", StartDate = Today, EndDate = Today.AddDays(20),
            DeliveryPeriod = "WEEK", DeliveryQuantityKg = 100, UnitPriceVndPerKg = 1000,
            CreatedAt = DateTime.UtcNow
        };
        db.Add(contract); await db.SaveChangesAsync(); return contract.SupplyContractId;
    }

    private async Task<ProductBatch> DeclarationAsync(long contractId, DateOnly? delivery = null)
    {
        var batch = await F.BatchAsync();
        await using var db = F.Context();
        await db.ProductBatches.Where(x => x.ProductBatchId == batch.ProductBatchId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.SupplyContractId, contractId).SetProperty(x => x.ExpectedDeliveryDate, delivery ?? Today)
            .SetProperty(x => x.BatchStatus, "SUBMITTED").SetProperty(x => x.DeclaredQuantity, 5m)
            .SetProperty(x => x.WeightInKg, 50m).SetProperty(x => x.Unit, "Bao")
            .SetProperty(x => x.VerifiedQuantity, (decimal?)null).SetProperty(x => x.VerifiedWeightInKg, (decimal?)null));
        return await db.ProductBatches.AsNoTracking().SingleAsync(x => x.ProductBatchId == batch.ProductBatchId);
    }

    private async Task<SupplyContractBatchOption> SummaryAsync(long id, DateOnly? date = null)
    {
        await using var db = F.Context();
        return Assert.Single(await new SupplyContractRepository(db).GetEligibleForBatchAsync(F.ActorId, date ?? Today, default), x => x.Id == id);
    }

    private async Task ReceiveAsync(ProductBatch batch, decimal weight)
    {
        await using var db = F.Context();
        Assert.True(await new ProductBatchVerificationRepository(db, Accessor).ConfirmAsync(
            batch.ProductBatchId, F.SupplierId, new(4, weight, "Bao", 4, weight / 4, "Actual receiving"),
            new() { ProductBatchId = batch.ProductBatchId, OldStatus = "SUBMITTED", NewStatus = "PENDING_QC",
                ChangedByAccountId = F.ActorId, ChangedAt = DateTime.UtcNow }, default));
    }

    private async Task<long> DraftAsync(ProductBatch batch)
    {
        await using var db = F.Context();
        // QC completion is seeded here; its actual state transitions have separate regression tests.
        await db.ProductBatches.Where(x => x.ProductBatchId == batch.ProductBatchId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.BatchStatus, "APPROVED_FOR_STORAGE").SetProperty(x => x.QualityGrade, "A"));
        var qc = F.Inspection(batch.ProductBatchId, "COMPLETED");
        qc.QcResult = "PASS"; qc.QualityGrade = "A"; qc.CompletedAt = DateTime.UtcNow;
        var location = new WarehouseLocation { LocationCode = Guid.NewGuid().ToString("N"), ZoneName = "Quota test", LocationStatus = "ACTIVE" };
        db.AddRange(qc, location); await db.SaveChangesAsync();
        return await Receipts().CreateAsync(new(batch.ProductBatchId, location.WarehouseLocationId, Today, null), F.ActorId, default);
    }

    private GoodsReceiptRepository Receipts() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(F.ConnectionString, sql => sql.EnableRetryOnFailure(3)).Options, Accessor);

    private async Task CommitAsync(long receiptId)
    {
        await using var db = F.Context();
        var receipt = await db.GoodsReceipts.AsNoTracking().SingleAsync(x => x.GoodsReceiptId == receiptId);
        await Receipts().ConfirmAsync(receiptId, new(receipt.WarehouseLocationId, receipt.ReceivedAt, receipt.Note), F.ActorId, default);
    }

    private static void AssertProgress(SupplyContractBatchOption value, decimal delivered, decimal pending, decimal remaining)
    {
        Assert.Equal(delivered, value.DeliveredQuantityKg);
        Assert.Equal(pending, value.PendingQuantityKg);
        Assert.Equal(delivered + pending, value.UsedQuantityKg);
        Assert.Equal(remaining, value.RemainingQuantityKg);
        Assert.Equal(Math.Max(0, 100 - delivered), value.OutstandingQuantityKg);
    }

    [ReceivingSqlFact]
    public async Task ActualReceiptReconcilesDeclarationAndRemainsCreditedAfterReplayAndStockLifecycle()
    {
        var id = await ContractAsync(); var batch = await DeclarationAsync(id);
        AssertProgress(await SummaryAsync(id), 0, 50, 50);
        await ReceiveAsync(batch, 48);
        AssertProgress(await SummaryAsync(id), 0, 48, 52);
        var receipt = await DraftAsync(batch);
        AssertProgress(await SummaryAsync(id), 0, 48, 52);
        await CommitAsync(receipt); await CommitAsync(receipt);
        AssertProgress(await SummaryAsync(id), 48, 0, 52);
        await using var db = F.Context();
        Assert.Equal(48, await db.Inventories.Where(x => x.ProductBatchId == batch.ProductBatchId).SumAsync(x => x.QuantityOnHand));
        foreach (var status in new[] { "RESERVED", "PARTIALLY_ISSUED", "ISSUED", "DISPOSED" })
        {
            await db.ProductBatches.Where(x => x.ProductBatchId == batch.ProductBatchId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.BatchStatus, status));
            AssertProgress(await SummaryAsync(id), 48, 0, 52);
        }
        // The real HTTP endpoint must expose the same totals, not only repository callers.
        using var client = await F.ApiAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            "uc28-test", "uc28-test", [new Claim("account_id", F.ActorId.ToString()), new Claim(ClaimTypes.Role, "SUPPLIER")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ReceivingSqlFixture.JwtKey)), SecurityAlgorithms.HmacSha256))));
        using var response = await client.GetAsync($"/api/supply-contracts/eligible-for-batch?expectedDeliveryDate={Today:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var option = payload.RootElement.GetProperty("data").EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == id);
        Assert.Equal(48, option.GetProperty("deliveredQuantityKg").GetDecimal());
        Assert.Equal(52, option.GetProperty("remainingQuantityKg").GetDecimal());
        Assert.Equal(52, option.GetProperty("outstandingQuantityKg").GetDecimal());
    }

    [ReceivingSqlFact]
    public async Task ReceivingRejectionAndQcFailureReleaseAllPendingQuota()
    {
        var id = await ContractAsync(); var rejected = await DeclarationAsync(id);
        await using (var db = F.Context())
            Assert.True(await new ProductBatchVerificationRepository(db, Accessor).RejectAsync(rejected.ProductBatchId, F.SupplierId, "Rejected on arrival",
                new() { ProductBatchId = rejected.ProductBatchId, OldStatus = "SUBMITTED", NewStatus = "REJECTED", ChangedByAccountId = F.ActorId, ChangedAt = DateTime.UtcNow }, default));
        AssertProgress(await SummaryAsync(id), 0, 0, 100);
        var failedQc = await DeclarationAsync(id); await ReceiveAsync(failedQc, 48);
        await using (var db = F.Context())
            await db.ProductBatches.Where(x => x.ProductBatchId == failedQc.ProductBatchId).ExecuteUpdateAsync(s => s.SetProperty(x => x.BatchStatus, "REJECTED"));
        AssertProgress(await SummaryAsync(id), 0, 0, 100);
        var cancelled = await DeclarationAsync(id);
        await using (var db = F.Context())
            await db.ProductBatches.Where(x => x.ProductBatchId == cancelled.ProductBatchId).ExecuteUpdateAsync(s => s.SetProperty(x => x.BatchStatus, "CANCELLED"));
        AssertProgress(await SummaryAsync(id), 0, 0, 100);
    }

    [ReceivingSqlFact]
    public async Task UpdatedReceivingWeightAndOtherPeriodsDoNotLeaveStaleReservations()
    {
        var id = await ContractAsync(); var batch = await DeclarationAsync(id); await ReceiveAsync(batch, 48);
        await using var db = F.Context();
        var current = await db.ProductBatches.AsNoTracking().SingleAsync(x => x.ProductBatchId == batch.ProductBatchId);
        var result = await new ProductBatchVerificationRepository(db, Accessor).UpdateAsync(
            batch.ProductBatchId, current.UpdatedAt, current.CreatedAt, F.ActorId,
            new(4, 47, "Bao", 4, 11.75m, "Corrected"), default);
        Assert.Equal(ProductBatchReceivingUpdateResult.Updated, result);
        AssertProgress(await SummaryAsync(id), 0, 47, 53);
        var nextPeriod = await DeclarationAsync(id, Today.AddDays(7)); await ReceiveAsync(nextPeriod, 80);
        AssertProgress(await SummaryAsync(id), 0, 47, 53);
        AssertProgress(await SummaryAsync(id, Today.AddDays(7)), 0, 80, 20);
        await db.ProductBatches.Where(x => x.ProductBatchId == batch.ProductBatchId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.VerifiedWeightInKg, 105m));
        AssertProgress(await SummaryAsync(id), 0, 105, 0);
    }

    [ReceivingSqlFact]
    public async Task ConcurrentDeclarationsCanUseOnlyTheActualRemainingQuota()
    {
        var id = await ContractAsync(); var batch = await DeclarationAsync(id); await ReceiveAsync(batch, 48);
        await CommitAsync(await DraftAsync(batch));
        async Task<bool> DeclareAsync()
        {
            await using var db = F.Context();
            var next = new ProductBatch { BatchCode = Guid.NewGuid().ToString("N"), SupplierId = F.SupplierId,
                SupplyContractId = id, CropTypeId = F.CropTypeId, GrowingAreaId = F.AreaId, ProductName = "Remainder",
                Unit = "Kg", DeclaredQuantity = 52, WeightInKg = 52, HarvestDate = Today, ExpectedDeliveryDate = Today,
                BatchStatus = "SUBMITTED", CreatedAt = DateTime.UtcNow };
            try
            {
                await new SupplierBatchRepository(db).AddProductBatchAsync(next, new() { NewStatus = "SUBMITTED", ChangedByAccountId = F.ActorId, ChangedAt = DateTime.UtcNow }, null);
                return true;
            }
            catch (ConflictException) { return false; }
        }
        var results = await Task.WhenAll(DeclareAsync(), DeclareAsync());
        Assert.Single(results, x => x);
        AssertProgress(await SummaryAsync(id), 48, 52, 0);
    }

    [ReceivingSqlFact]
    public async Task RejectedCancellationRestoresEligibilityButKeepsApprovedContractImmutable()
    {
        var id = await ContractAsync();
        await using (var db = F.Context())
        {
            var repository = new SupplyContractRepository(db);
            await repository.RequestCancellationBySupplierAsync(F.ActorId, id, "Cannot continue supply", default);
            Assert.DoesNotContain(await repository.GetEligibleForBatchAsync(F.ActorId, Today, default), x => x.Id == id);
            await repository.RejectCancellationByWarehouseAsync(F.ActorId, id, "Continue existing contract", default);
            Assert.True(await new SupplierBatchRepository(db).IsSupplyContractEligibleForBatchAsync(F.SupplierId, id, F.CropTypeId, Today, Today));
            var page = await repository.ListAsync(F.ActorId, "SUPPLIER", new(), default);
            Assert.True(Assert.Single(page.Items, x => x.Id == id).IsEffective);
            await Assert.ThrowsAsync<ConflictException>(() => repository.UpdateByWarehouseAsync(F.ActorId, id,
                new(100, "WEEK", 2000, Today, Today.AddDays(20), null), default));
        }
        AssertProgress(await SummaryAsync(id), 0, 0, 100);
        var batch = await DeclarationAsync(id);
        await ReceiveAsync(batch, 48); await CommitAsync(await DraftAsync(batch));
        AssertProgress(await SummaryAsync(id), 48, 0, 52);
        var newer = await ContractAsync();
        await using (var db = F.Context())
        {
            Assert.False(await new SupplierBatchRepository(db).IsSupplyContractEligibleForBatchAsync(F.SupplierId, id, F.CropTypeId, Today, Today));
            var contracts = await new SupplyContractRepository(db).GetEligibleForBatchAsync(F.ActorId, Today, default);
            Assert.Equal(newer, Assert.Single(contracts).Id);
        }
    }

    [ReceivingSqlFact]
    public async Task ContractRevisionUsesActualCommittedWeightAsItsMinimumQuantity()
    {
        var id = await ContractAsync(); var batch = await DeclarationAsync(id);
        await ReceiveAsync(batch, 48); await CommitAsync(await DraftAsync(batch));
        await using var db = F.Context();
        // An editable revision with linked historical batches, not permission to edit APPROVED.
        await db.SupplyContracts.Where(x => x.SupplyContractId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ContractStatus, "PENDING_SUPPLIER"));
        var repo = new SupplyContractRepository(db);
        await Assert.ThrowsAsync<ConflictException>(() => repo.UpdateByWarehouseAsync(F.ActorId, id,
            new(47, "WEEK", 1000, Today, Today.AddDays(20), null), default));
        var updated = await repo.UpdateByWarehouseAsync(F.ActorId, id,
            new(48, "WEEK", 1000, Today, Today.AddDays(20), null), default);
        Assert.Equal(48, updated.DeliveryQuantityKg);
    }
}
