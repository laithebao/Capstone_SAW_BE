using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SAW.Application.Features.StockAdjustments;
using SAW.Infrastructure.QrCodes;
using SAW.Infrastructure.Repositories;
using SAW.Domain.Entities;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.StockAdjustments;

public sealed class StockAdjustmentMigrationTests
{
    [ReceivingSqlFact]
    public async Task Legacy_slip_is_preserved_through_Up_repeated_Up_and_Down_and_read_as_legacy_snapshot()
    {
        var f=new ReceivingSqlFixture(useMigrationBaseline:true);await f.InitializeAsync();
        try
        {
            await using var db=f.Context();
            await db.GetService<IMigrator>().MigrateAsync("20261016153240_FixGoodsIssueWorkflowTriggers");
            var batch=await f.BatchAsync();
            // Write the historical inventory shape directly: the current model also has a quarantine column introduced later.
            var location=new WarehouseLocation {LocationCode="LEGACY-ADJUSTMENT",ZoneName="Fixture",LocationStatus="ACTIVE"};
            db.Add(location);await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO INVENTORY(ProductBatchID,WarehouseLocationID,QuantityOnHand,ReservedQuantity,Unit,LastUpdatedAt) VALUES({batch.ProductBatchId},{location.WarehouseLocationId},100,0,'kg',SYSUTCDATETIME())");
            var stockId=await db.Inventories.Where(i=>i.ProductBatchId==batch.ProductBatchId).Select(i=>i.InventoryId).SingleAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO STOCK_ADJUSTMENT(AdjustmentCode,InventoryID,CreatedByAccountID,SystemQuantity,ActualQuantity,AdjustmentType,Reason,AdjustmentStatus,CreatedAt) VALUES('LEGACY-ADJUSTMENT',{stockId},{f.ActorId},100,95,'COUNTING_ERROR',N'Legacy reason','PENDING',SYSUTCDATETIME())");
            var before=await db.Database.SqlQueryRaw<decimal>("SELECT DifferenceQuantity AS Value FROM STOCK_ADJUSTMENT WHERE AdjustmentCode='LEGACY-ADJUSTMENT'").SingleAsync();Assert.Equal(-5,before);
            const string target="20261016163023_AddStockAdjustmentRequestScope";await db.GetService<IMigrator>().MigrateAsync(target);
            var id=await db.StockAdjustments.Where(a=>a.AdjustmentCode=="LEGACY-ADJUSTMENT").Select(a=>a.StockAdjustmentId).SingleAsync();
            var repo=new StockAdjustmentRepository(new DbContextOptionsBuilder<SAW.Infrastructure.Persistence.AppDbContext>().UseSqlServer(f.ConnectionString).Options,new Microsoft.AspNetCore.Http.HttpContextAccessor(),new CloudinaryQrImageStorage(new HttpClient(),new CloudinaryOptions()));
            await db.GetService<IMigrator>().MigrateAsync(target);Assert.Equal(1,await db.StockAdjustments.CountAsync());Assert.Equal(100,await db.Inventories.Where(i=>i.InventoryId==stockId).Select(i=>i.QuantityOnHand).SingleAsync());
            await db.GetService<IMigrator>().MigrateAsync("20261016153240_FixGoodsIssueWorkflowTriggers");
            Assert.Equal(before,await db.Database.SqlQueryRaw<decimal>("SELECT DifferenceQuantity AS Value FROM STOCK_ADJUSTMENT WHERE AdjustmentCode='LEGACY-ADJUSTMENT'").SingleAsync());
            await db.GetService<IMigrator>().MigrateAsync(target);
            // Up/Down data preservation above belongs to the historical schema.
            // The current repository also requires the later resolution tables.
            await db.GetService<IMigrator>().MigrateAsync();
            var detail=await repo.GetAsync(id,default);Assert.Equal("COUNT",detail.Summary.RequestKind);Assert.Equal(-5,detail.Summary.DifferenceQuantity);Assert.Null(Assert.Single(detail.Lines).ReservedQuantity);Assert.Empty(detail.Images);
            Assert.Equal("Legacy reason",detail.Reason);
        }
        finally{await f.DisposeAsync();}
    }
}
