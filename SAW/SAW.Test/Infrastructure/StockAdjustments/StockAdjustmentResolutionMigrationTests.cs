using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.AspNetCore.Http;
using Moq;
using SAW.Application.Features.QrCodes.Interfaces;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.StockAdjustments;

public sealed class StockAdjustmentResolutionMigrationTests
{
    [ReceivingSqlFact]
    public async Task Migration_has_trusted_foreign_keys_and_refuses_down_when_resolution_evidence_exists()
    {
        // Migration rollback tests own a database; business tests may legitimately create newer policy evidence.
        var fixture=new StockAdjustmentSqlFixture();await fixture.InitializeAsync();var f=fixture.Database;
        try {
            Assert.StartsWith("SAW_UC28_Test_",new SqlConnectionStringBuilder(f.ConnectionString).InitialCatalog);
            var batch=await f.BatchAsync();await using var db=f.Context();var stored=await db.ProductBatches.FindAsync(batch.ProductBatchId);stored!.BatchStatus="IN_STOCK";
            var inventory=new Inventory{ProductBatchId=batch.ProductBatchId,QuantityOnHand=100,Unit="kg",LastUpdatedAt=DateTime.UtcNow,
                WarehouseLocation=new WarehouseLocation{LocationCode="Migration-"+Guid.NewGuid().ToString("N")[..12],ZoneName="Isolated",LocationStatus="ACTIVE"}};
            db.Inventories.Add(inventory);await db.SaveChangesAsync();
            var options=new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(f.ConnectionString,s=>s.EnableRetryOnFailure()).Options;
            var repo=new StockAdjustmentRepository(options,new HttpContextAccessor(),Mock.Of<IQrImageStorage>());
            var scope=await repo.ScopeAsync(batch.ProductBatchId,"COUNT",inventory.InventoryId,default);
            var id=await repo.CreateAsync(new(Guid.NewGuid(),batch.ProductBatchId,"COUNT",inventory.InventoryId,95,"COUNTING_ERROR","Isolated migration evidence",scope.Snapshot,[]),f.ActorId,default);
            Assert.Contains("20261017204518_AddStockAdjustmentOrderResolution",await db.Database.GetAppliedMigrationsAsync());
            var unsafeKeys=await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sys.foreign_keys WHERE parent_object_id IN (OBJECT_ID('STOCK_ADJUSTMENT_RESOLUTION'),OBJECT_ID('STOCK_ADJUSTMENT_PROPOSAL'),OBJECT_ID('ORDER_AMENDMENT'),OBJECT_ID('GOODS_ISSUE_INVALIDATION')) AND (is_disabled=1 OR is_not_trusted=1)").SingleAsync();Assert.Equal(0,unsafeKeys);
            try {
                var rollback=await Assert.ThrowsAsync<SqlException>(()=>db.GetService<IMigrator>().MigrateAsync("20261016190107_AllowDisposedProductBatchStatus"));Assert.Equal(50270,rollback.Number);
                Assert.Contains("20261017204518_AddStockAdjustmentOrderResolution",await db.Database.GetAppliedMigrationsAsync());
                Assert.Equal("PENDING",await db.StockAdjustments.Where(a=>a.StockAdjustmentId==id).Select(a=>a.AdjustmentStatus).SingleAsync());
                Assert.True(await db.StockAdjustmentResolutions.AnyAsync(r=>r.StockAdjustmentId==id));
            } finally {await db.GetService<IMigrator>().MigrateAsync();}
        } finally {await fixture.DisposeAsync();}
    }
}