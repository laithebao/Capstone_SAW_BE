using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Moq;
using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;
using SAW.Application.Features.StockAdjustments;
using SAW.Application.Features.Picking;
using SAW.Application.Features.GoodsIssues;
using SAW.Application.Features.QrCodes.Interfaces;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;
using SAW.Test.Infrastructure.StockAdjustments;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class WeightPurchaseSqlTests(StockAdjustmentSqlFixture fixture) : IClassFixture<StockAdjustmentSqlFixture>
{
    private ReceivingSqlFixture F => fixture.Database;
    private DbContextOptions<AppDbContext> Options => new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(F.ConnectionString,s=>s.EnableRetryOnFailure()).Options;
    private readonly IHttpContextAccessor accessor = new HttpContextAccessor();
    private DistributorOrderRepository Orders() => new(Options,accessor);
    private StockAdjustmentRepository Adjustments() => new(Options,accessor,Mock.Of<IQrImageStorage>());
    private WeightAmendmentService Amendments() => new(Options,accessor);
    private async Task<int> Account(string code)
    {
        await using var db=F.Context(); var role=await db.Roles.SingleOrDefaultAsync(r=>r.RoleCode==code);
        if(role==null){role=new Role{RoleCode=code,RoleName=code,IsActive=true};db.Roles.Add(role);await db.SaveChangesAsync();}
        var key=Guid.NewGuid().ToString("N");var a=new Account{RoleId=role.RoleId,Username=key,Email=key+"@test.invalid",FullName="Isolated "+code,PasswordHash="test-only",AccountStatus="ACTIVE"};
        db.Accounts.Add(a);await db.SaveChangesAsync();
        if(code=="DISTRIBUTOR"){
            db.Distributors.Add(new Distributor{AccountId=a.AccountId,DistributorCode="W-"+key[..15],DistributorName="Isolated weight buyer",TaxCode=key[..15],ProfileStatus="ACTIVE"});
            db.EmailVerificationTokens.Add(new EmailVerificationToken{AccountId=a.AccountId,EmailSnapshot=a.Email,TokenHash=key,CreatedAt=DateTime.UtcNow.AddMinutes(-1),UsedAt=DateTime.UtcNow,ExpiresAt=DateTime.UtcNow.AddDays(1)});
            await db.SaveChangesAsync();
        }
        return a.AccountId;
    }
    private async Task<(long Batch,long Stock)> Lot(decimal kg)
    {
        var b=await F.BatchAsync();await using var db=F.Context();var batch=await db.ProductBatches.FindAsync(b.ProductBatchId);
        batch!.BatchStatus="IN_STOCK";batch.QualityGrade="A";batch.ExpiryDate=DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)).AddDays(30);
        var qc=F.Inspection(b.ProductBatchId,"COMPLETED");qc.QcResult="PASS";qc.QualityGrade="A";qc.CompletedAt=qc.StartedAt.AddSeconds(1);db.QcInspections.Add(qc);
        var stock=new Inventory{ProductBatchId=b.ProductBatchId,QuantityOnHand=kg,Unit="kg",LastUpdatedAt=DateTime.UtcNow,
            WarehouseLocation=new WarehouseLocation{LocationCode="W-"+Guid.NewGuid().ToString("N")[..15],ZoneName="Isolated",LocationStatus="ACTIVE",MaxWeightKg=10000}};
        db.Inventories.Add(stock);db.BatchSaleOffers.Add(new BatchSaleOffer{ProductBatchId=b.ProductBatchId,PricingMode=WeightPurchasePolicy.Version,PricePer100Kg=1000000,IsPublished=true,UpdatedAt=DateTime.UtcNow});
        await db.SaveChangesAsync();return(b.ProductBatchId,stock.InventoryId);
    }
    private static CreateDistributorOrderRequest Request(long batch,decimal available,decimal requested)=>
        new(Guid.NewGuid(),[new(batch,0,available){RequestedWeightKg=requested,ExpectedPricePer100Kg=1000000}],"Isolated address","0901234567",null,null){AcceptedPolicyVersion=WeightPurchasePolicy.Version};
    private async Task<(long Id,AdjustmentReviewDetail View,Guid ReviewRequestId)> Count(long batch,long stock,decimal actual,int manager,decimal? proposedTotal=null)
    {
        var repo=Adjustments();var scope=await repo.ScopeAsync(batch,"COUNT",stock,default);Assert.True(scope.CanRequest,scope.LockReason);
        var id=await repo.CreateAsync(new(Guid.NewGuid(),batch,"COUNT",stock,actual,"COUNTING_ERROR","Isolated verified count",scope.Snapshot,[]),F.ActorId,default);
        var view=await repo.GetReviewAsync(id,default);Assert.True(view.CanApprove,view.ApprovalLockReason);
        var reviewId=Guid.NewGuid();
        await repo.ReviewAsync(id,new(reviewId,"APPROVE","Isolated manager decision",view.ReviewSnapshot) { LinePrices = TestPrices(view, proposedTotal) },manager,default);return(id,view,reviewId);
    }
    [ReceivingSqlFact]
    public async Task Pending_purchase_reserves_100_then_decimal_MAX_and_cancellation_releases_only_its_own_weight()
    {
        var lot=await Lot(112.375m);var first=await Account("DISTRIBUTOR");var second=await Account("DISTRIBUTOR");var repo=Orders();
        var request=Request(lot.Batch,112.375m,100);var order=await repo.CreateAsync(first,request,default);
        Assert.Equal("PENDING",order.Status);Assert.Equal(1000000,order.TotalAmount);
        Assert.Equal(order.Id,(await repo.CreateAsync(first,request,default)).Id);
        await Assert.ThrowsAsync<ConflictException>(()=>repo.CreateAsync(first,request with{DeliveryAddress="Changed"},default));
        var tail=await repo.CreateAsync(second,Request(lot.Batch,12.375m,12.375m),default);Assert.Equal(123750,tail.TotalAmount);
        await repo.CancelAsync(first,order.Id,default);
        await using var db=F.Context();var stock=await db.Inventories.FindAsync(lot.Stock);
        Assert.Equal(12.375m,stock!.ReservedQuantity);Assert.Equal(100,stock.AvailableQuantity);
        Assert.Equal(0,await db.OrderDetails.Where(l=>l.PurchaseOrderId==tail.Id).Select(l=>l.ApprovedWeightKg).SingleAsync());
    }
    [ReceivingSqlFact]
    public async Task Two_buyers_racing_for_100_of_112_have_exactly_one_success()
    {
        var lot=await Lot(112);var buyers=new[]{await Account("DISTRIBUTOR"),await Account("DISTRIBUTOR")};
        async Task<bool> Attempt(int actor){try{await Orders().CreateAsync(actor,Request(lot.Batch,112,100),default);return true;}catch(ConflictException){return false;}}
        var results=await Task.WhenAll(buyers.Select(Attempt));Assert.Single(results,x=>x);
        await using var db=F.Context();Assert.Equal(100,await db.Inventories.Where(i=>i.InventoryId==lot.Stock).Select(i=>i.ReservedQuantity).SingleAsync());
    }
    [ReceivingSqlFact]
    public async Task Free_stock_absorbs_loss_before_any_customer_proposal()
    {
        var lot=await Lot(112);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");var order=await Orders().CreateAsync(buyer,Request(lot.Batch,112,100),default);
        var count=await Count(lot.Batch,lot.Stock,102,manager);Assert.Equal("NO_CHANGE",Assert.Single(count.View.WeightImpacts).Action);
        Assert.Empty(await Amendments().ListAsync(order.Id,buyer,default));
        await using var db=F.Context();var stock=await db.Inventories.FindAsync(lot.Stock);Assert.Equal(102,stock!.QuantityOnHand);Assert.Equal(100,stock.ReservedQuantity);
    }
    [ReceivingSqlFact]
    public async Task Proposal_85kg_uses_manager_entered_900000_can_be_accepted_before_order_approval_and_keeps_original_baseline()
    {
        var lot=await Lot(100);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");var order=await Orders().CreateAsync(buyer,Request(lot.Batch,100,100),default);
        await Count(lot.Batch,lot.Stock,85,manager,900000);var proposal=Assert.Single(await Amendments().ListAsync(order.Id,buyer,default));
        Assert.Equal("PENDING_CUSTOMER",proposal.State);Assert.Equal(900000,proposal.ProposedLineTotal);
        var response=new WeightAmendmentResponse(Guid.NewGuid(),"ACCEPT",85,null);
        await Amendments().RespondAsync(order.Id,proposal.Id,response,buyer,default);await Amendments().RespondAsync(order.Id,proposal.Id,response,buyer,default);
        await using(var db=F.Context()){
            var line=await db.OrderDetails.SingleAsync(l=>l.PurchaseOrderId==order.Id);Assert.Equal(100,line.RequestedWeightKg);Assert.Equal(100,line.OriginalAgreedWeightKg);Assert.Equal(0,line.ApprovedWeightKg);Assert.Equal(900000,line.UnitPrice);
            var warehouse=new WarehouseInventoryRepository(db,new OrderReservationAllocator(Options,accessor));
            var approved=await warehouse.ApproveDistributorOrderAsync(manager,order.Id,default);Assert.Equal(85,Assert.Single(approved.Lines).ApprovedWeightKg);Assert.Equal(900000,approved.TotalAmount);
        }
        await Count(lot.Batch,lot.Stock,49,manager);
        await using var read=F.Context();Assert.Equal("CANCELLED",await read.PurchaseOrders.Where(o=>o.PurchaseOrderId==order.Id).Select(o=>o.OrderStatus).SingleAsync());
        Assert.Equal(49,await read.Inventories.Where(i=>i.InventoryId==lot.Stock).Select(i=>i.AvailableQuantity).SingleAsync());
        Assert.Equal("IN_STOCK",await read.ProductBatches.Where(b=>b.ProductBatchId==lot.Batch).Select(b=>b.BatchStatus).SingleAsync());
    }

    private async Task Approve(long order,int manager)
    { await using var db=F.Context();await new WarehouseInventoryRepository(db,new OrderReservationAllocator(Options,accessor)).ApproveDistributorOrderAsync(manager,order,default); }
    private async Task Pick(long order)
    {
        var repo=new PickingRepository(Options,accessor);var detail=await repo.GetAsync(order,default);
        foreach(var line in detail.Lines) {
            var reservation=line.Reservations.FirstOrDefault(r=>r.Status is "RESERVED" or "PARTIALLY_PICKED");
            if(reservation==null)continue;
            await repo.ConfirmAsync(order,new(Guid.NewGuid(),reservation.Id,line.Id,reservation.InventoryId,reservation.ProductBatchId,
                line.ReservedWeightKg-line.PickedWeightKg,line.PickedWeightKg,"Isolated complete line pick"),F.ActorId,default);
        }
    }
    [ReceivingSqlFact]
    public async Task Issuing_100_of_112_keeps_remaining_12_and_other_buyers_reservation_intact()
    {
        var lot=await Lot(112);var first=await Account("DISTRIBUTOR");var second=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var order=await Orders().CreateAsync(first,Request(lot.Batch,112,100),default);var tail=await Orders().CreateAsync(second,Request(lot.Batch,12,12),default);
        await Assert.ThrowsAsync<ConflictException>(()=>new PickingRepository(Options,accessor).GetAsync(order.Id,default));
        await Approve(order.Id,manager);await Approve(tail.Id,manager);await Pick(order.Id);
        var service=new GoodsIssueService(new GoodsIssueRepository(Options,accessor));var details=await service.OrderAsync(order.Id,default);
        var draft=await service.CreateAsync(new(Guid.NewGuid(),order.Id,DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)),null,"Isolated issue",details.Allocations.Select(a=>new GoodsIssueLineRequest(a.ReservationId,a.ReservedWeightKg)).ToList()),F.ActorId,default);
        await service.ConfirmAsync(draft.Summary.Id,new(Guid.NewGuid(),draft.Snapshot),F.ActorId,default);
        await using var db=F.Context();var stock=await db.Inventories.FindAsync(lot.Stock);Assert.Equal(12,stock!.QuantityOnHand);Assert.Equal(12,stock.ReservedQuantity);
        Assert.Equal("IN_STOCK",await db.ProductBatches.Where(b=>b.ProductBatchId==lot.Batch).Select(b=>b.BatchStatus).SingleAsync());
        Assert.Equal("RESERVED",await db.PurchaseOrders.Where(o=>o.PurchaseOrderId==tail.Id).Select(o=>o.OrderStatus).SingleAsync());
        Assert.True((await Orders().GetAsync(first,order.Id,default)).CanConfirmReceipt);
        await Orders().ConfirmReceiptAsync(first,order.Id,default);
    }
    [ReceivingSqlFact]
    public async Task Approved_loss_recounts_picked_goods_without_erasing_picking_history_and_decline_cannot_release_another_order()
    {
        var lot=await Lot(200);var buyer=await Account("DISTRIBUTOR");var other=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var order=await Orders().CreateAsync(buyer,Request(lot.Batch,200,100),default);var tail=await Orders().CreateAsync(other,Request(lot.Batch,100,100),default);
        await Approve(order.Id,manager);await Pick(order.Id);
        var result=await Count(lot.Batch,lot.Stock,185,manager);
        Assert.Equal("NO_CHANGE",result.View.WeightImpacts.Single(i=>i.OrderId==order.Id).Action);
        var proposal=Assert.Single(await Amendments().ListAsync(tail.Id,other,default));Assert.Equal(85,proposal.FulfillableWeightKg);
        await Assert.ThrowsAsync<NotFoundException>(()=>Amendments().RespondAsync(tail.Id,proposal.Id,new(Guid.NewGuid(),"ACCEPT",85,null),buyer,default));
        await Amendments().RespondAsync(tail.Id,proposal.Id,new(Guid.NewGuid(),"DECLINE",85,"Cannot accept"),other,default);
        await using var db=F.Context();Assert.Equal(100,await db.Inventories.Where(i=>i.InventoryId==lot.Stock).Select(i=>i.ReservedQuantity).SingleAsync());
        Assert.Equal(100,await db.OrderDetails.Where(l=>l.PurchaseOrderId==order.Id).Select(l=>l.PickedWeightKg).SingleAsync());
        Assert.Single(await db.PickingHistories.Where(h=>h.InventoryReservation.OrderDetail.PurchaseOrderId==order.Id).ToListAsync());
        Assert.Equal("DECLINED",Assert.Single(await Amendments().ListAsync(tail.Id,other,default)).State);
    }
    [ReceivingSqlFact]
    public async Task Picked_order_after_85kg_count_requires_new_pick_and_keeps_original_picking_evidence()
    {
        var lot=await Lot(100);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var order=await Orders().CreateAsync(buyer,Request(lot.Batch,100,100),default);await Approve(order.Id,manager);await Pick(order.Id);
        await Count(lot.Batch,lot.Stock,85,manager);var proposal=Assert.Single(await Amendments().ListAsync(order.Id,buyer,default));
        Assert.False((await new PickingRepository(Options,accessor).GetAsync(order.Id,default)).Order.CanPick);
        await Amendments().RespondAsync(order.Id,proposal.Id,new(Guid.NewGuid(),"ACCEPT",85,null),buyer,default);await Pick(order.Id);
        await using var db=F.Context();Assert.Equal(85,await db.OrderDetails.Where(l=>l.PurchaseOrderId==order.Id).Select(l=>l.PickedWeightKg).SingleAsync());
        Assert.Equal(2,await db.PickingHistories.CountAsync(h=>h.InventoryReservation.OrderDetail.PurchaseOrderId==order.Id));
    }
}
