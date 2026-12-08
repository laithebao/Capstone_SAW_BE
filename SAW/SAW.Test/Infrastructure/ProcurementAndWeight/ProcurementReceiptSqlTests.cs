using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.SupplyContracts;
using SAW.Domain.Entities;
using SAW.Infrastructure.Contracts;
using SAW.Infrastructure.Persistence;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;
using SupplierBatches = SAW.Infrastructure.Repositories.Suppliers.ProductBatchRepository;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class ContractConsentSqlTests
{
    private static DateOnly Today=>DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
    private async Task<ProductBatch> DeclareAsync(long contractId,int actor,decimal kg)
    {
        await using var db=fixture.Database.Context();var contract=await db.SupplyContracts.SingleAsync(c=>c.SupplyContractId==contractId);
        if(!await db.SupplierGrowingAreas.AnyAsync(a=>a.SupplierId==contract.SupplierId&&a.GrowingAreaId==fixture.Database.AreaId))
        {db.SupplierGrowingAreas.Add(new SupplierGrowingArea{SupplierId=contract.SupplierId,GrowingAreaId=fixture.Database.AreaId,JoinedAt=DateTime.UtcNow});await db.SaveChangesAsync();}
        var batch=new ProductBatch{SupplierId=contract.SupplierId,CropTypeId=contract.CropTypeId,GrowingAreaId=fixture.Database.AreaId,SupplyContractId=contractId,
            BatchCode="PREHARVEST-"+Guid.NewGuid().ToString("N")[..14],ProductName="Isolated preharvest delivery",DeclaredQuantity=kg,WeightInKg=kg,Unit="kg",
            HarvestDate=Today,ExpiryDate=Today.AddDays(30),ExpectedDeliveryDate=Today.AddDays(1),BatchStatus="SUBMITTED",CreatedAt=DateTime.UtcNow};
        await new SupplierBatches(db).AddProductBatchAsync(batch,new BatchStatusHistory{NewStatus="SUBMITTED",ChangedByAccountId=actor,ChangedAt=DateTime.UtcNow},[],default);
        return batch;
    }
    private async Task ReceiveAsync(ProductBatch batch,decimal kg)
    {
        await using var db=fixture.Database.Context();
        Assert.True(await new ProductBatchVerificationRepository(db,new HttpContextAccessor()).ConfirmAsync(batch.ProductBatchId,batch.SupplierId,
            new(kg,kg,null,null,null,"Actual weighed delivery"),new(){ProductBatchId=batch.ProductBatchId,OldStatus="SUBMITTED",NewStatus="PENDING_QC",ChangedByAccountId=fixture.Database.ActorId,ChangedAt=DateTime.UtcNow},default));
    }
    [ReceivingSqlFact]
    public async Task Approved_48kg_delivery_credits_48kg_inventory_and_waives_52kg_without_allowing_a_second_batch()
    {
        var c=await ArrangeAsync();await ApproveAsync(c.Id,c.Manager,c.Supplier,c.Hash);
        await using var db=fixture.Database.Context();var reports=new ContractIssueService(db,EvidenceConfig);
        await Assert.ThrowsAsync<ConflictException>(()=>DeclareAsync(c.Id,c.Supplier,50));
        var report=await reports.SubmitAsync(c.Id,c.Supplier,new("LOW_YIELD",Today,48,"Crop shortfall","Actual estimated total 48kg","Receive the remaining goods subject to QC"),[Image("48kg crop shortfall")],default);
        await Assert.ThrowsAsync<ConflictException>(()=>DeclareAsync(c.Id,c.Supplier,48));
        await reports.ReviewAsync(c.Id,report,c.Manager,new("APPROVED",Reason:"Approve evidence and the 48kg crop quantity"),default);
        var batch=await DeclareAsync(c.Id,c.Supplier,48);
        await Assert.ThrowsAsync<ConflictException>(()=>DeclareAsync(c.Id,c.Supplier,48));
        await Assert.ThrowsAsync<ConflictException>(()=>ReceiveAsync(batch,47));await ReceiveAsync(batch,48);
        var contracts=new SupplyContractRepository(db,Config);
        var before=Assert.Single(await contracts.GetEligibleForBatchAsync(c.Supplier,Today.AddDays(1),default),r=>r.Id==c.Id);
        Assert.Equal(48,before.PendingQuantityKg);Assert.Equal(0,before.DeliveredQuantityKg);Assert.Equal(48,before.OutstandingQuantityKg);Assert.False(before.CanDeclare);
        // QC transitions are covered by their own real-API tests. This fixture records their completed PASS result.
        await db.ProductBatches.Where(b=>b.ProductBatchId==batch.ProductBatchId).ExecuteUpdateAsync(u=>u.SetProperty(b=>b.BatchStatus,"APPROVED_FOR_STORAGE").SetProperty(b=>b.QualityGrade,"A"));
        var qc=fixture.Database.Inspection(batch.ProductBatchId,"COMPLETED");qc.QcResult="PASS";qc.QualityGrade="A";qc.StartedAt=DateTime.UtcNow.AddSeconds(-2);qc.CompletedAt=DateTime.UtcNow;
        var location=new WarehouseLocation{LocationCode="PRE-"+Guid.NewGuid().ToString("N")[..12],ZoneName="Isolated procurement storage",LocationStatus="ACTIVE",MaxWeightKg=1000};db.AddRange(qc,location);await db.SaveChangesAsync();
        var options=new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(fixture.Database.ConnectionString,s=>s.EnableRetryOnFailure()).Options;
        // A later report does not reopen receiving approval once the delivery has entered QC.
        await reports.SubmitAsync(c.Id,c.Supplier,new("HARVEST_DELAY",Today,48,"Additional crop note","The received delivery is already undergoing QC","Keep the original accepted delivery"),[Image("Additional crop note")],default);
        var receipts=new GoodsReceiptRepository(options,new HttpContextAccessor());var draft=await receipts.CreateAsync(new(batch.ProductBatchId,location.WarehouseLocationId,Today,null),fixture.Database.ActorId,default);
        var receipt=await db.GoodsReceipts.AsNoTracking().SingleAsync(r=>r.GoodsReceiptId==draft);
        await receipts.ConfirmAsync(draft,new(receipt.WarehouseLocationId,receipt.ReceivedAt,receipt.Note),fixture.Database.ActorId,default);
        await receipts.ConfirmAsync(draft,new(receipt.WarehouseLocationId,receipt.ReceivedAt,receipt.Note),fixture.Database.ActorId,default);
        var progress=Assert.Single(await contracts.GetEligibleForBatchAsync(c.Supplier,Today.AddDays(1),default),r=>r.Id==c.Id);
        Assert.Equal(48,progress.DeliveredQuantityKg);Assert.Equal(0,progress.PendingQuantityKg);Assert.Equal(0,progress.OutstandingQuantityKg);Assert.False(progress.CanDeclare);
        Assert.True((await contracts.GetAsync(c.Supplier,"SUPPLIER",c.Id,default)).SupplyObligationComplete);
        Assert.Equal(48,(await contracts.GetAsync(c.Supplier,"SUPPLIER",c.Id,default)).ApprovedDeliveryQuantityKg);
        Assert.Equal(48,await db.Inventories.Where(i=>i.ProductBatchId==batch.ProductBatchId).SumAsync(i=>i.QuantityOnHand));
        await Assert.ThrowsAsync<ConflictException>(()=>DeclareAsync(c.Id,c.Supplier,52));
    }
    [ReceivingSqlFact]
    public async Task Rejected_or_cancelled_batch_never_credits_receipt_and_separate_procurements_do_not_replace_each_other()
    {
        var c=await ArrangeAsync();await ApproveAsync(c.Id,c.Manager,c.Supplier,c.Hash);
        await using var db=fixture.Database.Context();var original=await db.SupplyContracts.AsNoTracking().SingleAsync(x=>x.SupplyContractId==c.Id);
        var terms=System.Text.Json.JsonSerializer.Deserialize<ProcurementTerms>(original.ProcurementTermsJson!);
        var second=await new SupplyContractRepository(db,Config).CreateAsync(c.Manager,new(original.SupplierId,original.CropTypeId,100,"ONCE",10000,Today,Today.AddYears(2),null){Procurement=terms},default);
        await ApproveAsync(second.Id,c.Manager,c.Supplier,second.DocumentHash!);
        Assert.Equal(2,(await new SupplyContractRepository(db,Config).GetEligibleForBatchAsync(c.Supplier,Today.AddDays(1),default)).Count);
        var batch=await DeclareAsync(c.Id,c.Supplier,100);await db.ProductBatches.Where(b=>b.ProductBatchId==batch.ProductBatchId).ExecuteUpdateAsync(u=>u.SetProperty(b=>b.BatchStatus,"REJECTED"));
        var progress=Assert.Single(await new SupplyContractRepository(db,Config).GetEligibleForBatchAsync(c.Supplier,Today.AddDays(1),default),r=>r.Id==c.Id);
        Assert.Equal(0,progress.DeliveredQuantityKg);Assert.Equal(100,progress.OutstandingQuantityKg);Assert.True(progress.CanDeclare);
        var replacement=await DeclareAsync(c.Id,c.Supplier,100);Assert.NotEqual(batch.ProductBatchId,replacement.ProductBatchId);
    }
}
