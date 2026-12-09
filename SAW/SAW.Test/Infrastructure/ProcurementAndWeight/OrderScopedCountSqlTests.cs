using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Data.SqlClient;
using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;
using SAW.Application.Features.GoodsIssues;
using SAW.Application.Features.StockAdjustments;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class WeightPurchaseSqlTests
{
    private async Task<long> LineId(long order, long batch)
    { await using var db=F.Context(); return await db.OrderDetails.Where(l=>l.PurchaseOrderId==order&&l.RequestedProductBatchId==batch).Select(l=>l.OrderDetailId).SingleAsync(); }
    private async Task<long> OrderCount(long order, long batch, long inventory, decimal good, decimal outside=0, string kind="COUNT")
    {
        var line=await LineId(order,batch);var scope=await Adjustments().OrderScopeAsync(batch,kind,inventory,order,line,default);
        Assert.True(scope.CanRequest,scope.LockReason);
        return await Adjustments().CreateAsync(new(Guid.NewGuid(),batch,kind,inventory,kind=="COUNT"?good:null,kind=="COUNT"?"COUNTING_ERROR":"DAMAGE","Verified scoped count",scope.Snapshot,[])
            { OrderId=order,OrderDetailId=line,OutsideDamagedQuantityKg=outside },F.ActorId,default);
    }
    private async Task ReviewCount(long id,int manager,string decision="APPROVE")
    {
        var view=await Adjustments().GetReviewAsync(id,default);if(decision=="APPROVE")Assert.True(view.CanApprove,view.ApprovalLockReason);
        await Adjustments().ReviewAsync(id,new(Guid.NewGuid(),decision,"Verified evidence",view.ReviewSnapshot) { LinePrices = decision == "APPROVE" ? TestPrices(view) : [] },manager,default);
    }
    private async Task IssuePrepared(long order)
    {
        await Pick(order);
        var service=new GoodsIssueService(new GoodsIssueRepository(Options,accessor));var scope=await service.OrderAsync(order,default);
        var draft=await service.CreateAsync(new(Guid.NewGuid(),order,DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)),null,"Scoped issue",
            scope.Allocations.Select(a=>new GoodsIssueLineRequest(a.ReservationId,a.ReservedWeightKg)).ToList()),F.ActorId,default);
        await service.ConfirmAsync(draft.Summary.Id,new(Guid.NewGuid(),draft.Snapshot),F.ActorId,default);
    }
    [ReceivingSqlFact]
    public async Task Order_count_uses_400_not_1000_and_does_not_cover_shortage_from_uninspected_free_stock()
    {
        var lot=await Lot(1000);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var order=await Orders().CreateAsync(buyer,Request(lot.Batch,1000,400),default);await Approve(order.Id,manager);
        var line=await LineId(order.Id,lot.Batch);
        Assert.Equal(1000,Assert.Single((await Adjustments().ScopeAsync(lot.Batch,"COUNT",lot.Stock,default)).Stocks).SystemQuantityKg);
        var scope=await Adjustments().OrderScopeAsync(lot.Batch,"COUNT",lot.Stock,order.Id,line,default);
        Assert.Equal(400,Assert.Single(scope.Stocks).SystemQuantityKg);Assert.Equal(1000,scope.OrderContext!.WarehouseWeightKg);
        var id=await OrderCount(order.Id,lot.Batch,lot.Stock,370);var preview=await Adjustments().GetReviewAsync(id,default);
        Assert.Equal(370,Assert.Single(preview.WeightImpacts).FulfillableWeightKg);await ReviewCount(id,manager);
        await using var db=F.Context();var stock=await db.Inventories.AsNoTracking().SingleAsync(i=>i.InventoryId==lot.Stock);
        Assert.Equal(970,stock.QuantityOnHand);Assert.Equal(370,stock.ReservedQuantity);Assert.Equal(600,stock.AvailableQuantity);
        var review=await Amendments().ReviewAsync(order.Id,buyer,default);Assert.True(review.NeedsConfirmation);
        await Amendments().RespondOrderAsync(order.Id,new(Guid.NewGuid(),review.Version,false,[new(line,"KEEP")],null),buyer,default);
        await IssuePrepared(order.Id);
        Assert.Equal(600,await db.Inventories.Where(i=>i.InventoryId==lot.Stock).Select(i=>i.QuantityOnHand).SingleAsync());
        Assert.Equal(3700000,(await Orders().GetAsync(buyer,order.Id,default)).TotalAmount);
    }
    [ReceivingSqlFact]
    public Task Good_400_ships_before_outside_600_adjustment_without_double_subtraction()=>OutsideRemainder(false);
    [ReceivingSqlFact]
    public Task Outside_600_adjustment_can_precede_good_400_shipment_without_double_subtraction()=>OutsideRemainder(true);
    private async Task OutsideRemainder(bool first)
    {
        var lot=await Lot(1000);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var other=await Account("DISTRIBUTOR");var order=await Orders().CreateAsync(buyer,Request(lot.Batch,1000,400),default);await Approve(order.Id,manager);
        var parent=await OrderCount(order.Id,lot.Batch,lot.Stock,400,600);
        await using var db=F.Context();var stock=await db.Inventories.AsNoTracking().SingleAsync(i=>i.InventoryId==lot.Stock);
        Assert.Equal(1000,stock.QuantityOnHand);Assert.Equal(600,stock.QuarantinedQuantity);Assert.Equal(0,stock.AvailableQuantity);
        await Assert.ThrowsAsync<ConflictException>(()=>Orders().CreateAsync(other,Request(lot.Batch,600,100),default));
        var follow=Assert.Single((await Adjustments().GetAsync(parent,default)).FollowUpIds);
        await ReviewCount(parent,manager);Assert.Empty(await Amendments().ListAsync(order.Id,buyer,default));
        if(first)await ReviewCount(follow,manager);
        await IssuePrepared(order.Id);
        if(!first)await ReviewCount(follow,manager);
        stock=await db.Inventories.AsNoTracking().SingleAsync(i=>i.InventoryId==lot.Stock);
        Assert.Equal(0,stock.QuantityOnHand);Assert.Equal(0,stock.QuarantinedQuantity);Assert.Equal(0,stock.ReservedQuantity);
        Assert.Equal("ISSUED",(await Orders().GetAsync(buyer,order.Id,default)).Status);
    }
    [ReceivingSqlFact]
    public async Task Scoped_disposal_cancels_only_its_line_and_preserves_other_lot_picking_history()
    {
        var bad=await Lot(1000);var good=await Lot(100);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var request=Request(bad.Batch,1000,400);
        var order=await Orders().CreateAsync(buyer,request with { Lots=[request.Lots[0],Request(good.Batch,100,100).Lots[0]] },default);await Approve(order.Id,manager);
        var picking=new PickingRepository(Options,accessor);var before=await picking.GetAsync(order.Id,default);var goodLine=before.Lines.Single(l=>l.RequestedProductBatchId==good.Batch);var hold=Assert.Single(goodLine.Reservations);
        await picking.ConfirmAsync(order.Id,new(Guid.NewGuid(),hold.Id,goodLine.Id,hold.InventoryId,good.Batch,100,0,"Healthy sibling already picked"),F.ActorId,default);
        var count=await OrderCount(order.Id,bad.Batch,bad.Stock,0,0,"DISPOSAL");await ReviewCount(count,manager);
        var view=await Amendments().ReviewAsync(order.Id,buyer,default);Assert.True(view.NeedsConfirmation);Assert.Single(view.Lines,l=>l.IsCancelled);
        await Amendments().RespondOrderAsync(order.Id,new(Guid.NewGuid(),view.Version,false,[new(goodLine.Id,"KEEP")],null),buyer,default);
        var after=await picking.GetAsync(order.Id,default);Assert.Equal(100,Assert.Single(after.Lines).PickedWeightKg);
        Assert.Single(Assert.Single(after.Lines).Reservations.SelectMany(r=>r.History));
        await IssuePrepared(order.Id);await using var db=F.Context();
        Assert.Equal(600,await db.Inventories.Where(i=>i.InventoryId==bad.Stock).Select(i=>i.QuantityOnHand).SingleAsync());
        Assert.Equal("IN_STOCK",await db.ProductBatches.Where(b=>b.ProductBatchId==bad.Batch).Select(b=>b.BatchStatus).SingleAsync());
    }
    [ReceivingSqlFact]
    public async Task Multiple_changes_require_one_current_version_and_declining_one_does_not_cancel_the_other()
    {
        var a=await Lot(200);var b=await Lot(200);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");var request=Request(a.Batch,200,200);
        var order=await Orders().CreateAsync(buyer,request with { Lots=[request.Lots[0],Request(b.Batch,200,200).Lots[0]] },default);
        await Count(a.Batch,a.Stock,180,manager);var old=await Amendments().ReviewAsync(order.Id,buyer,default);await Count(b.Batch,b.Stock,160,manager);
        var current=await Amendments().ReviewAsync(order.Id,buyer,default);Assert.Equal(old.Version+1,current.Version);
        var choices=current.Lines.Select(l=>new OrderAdjustmentChoice(l.LineId,l.LineId==awaitLineA(current)?"REMOVE":"KEEP")).ToArray();
        await Assert.ThrowsAsync<ConflictException>(()=>Amendments().RespondOrderAsync(order.Id,new(Guid.NewGuid(),old.Version,false,choices,"Keep other lot"),buyer,default));
        await Amendments().RespondOrderAsync(order.Id,new(Guid.NewGuid(),current.Version,false,choices,"Keep other lot"),buyer,default);
        await IssueAll(order.Id,manager);var detail=await Orders().GetAsync(buyer,order.Id,default);
        Assert.Equal("ISSUED",detail.Status);Assert.Equal(1600000,detail.TotalAmount);Assert.Single(detail.Lines,l=>l.IsCancelled);
        static long awaitLineA(OrderAdjustmentReview review)=>review.Lines.First().LineId;
    }
    [ReceivingSqlFact]
    public async Task Scoped_count_rejects_forged_line_and_stale_reservation_and_cannot_quarantine_other_orders_stock()
    {
        var lot=await Lot(1000);var buyer=await Account("DISTRIBUTOR");var other=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var order=await Orders().CreateAsync(buyer,Request(lot.Batch,1000,400),default);var second=await Orders().CreateAsync(other,Request(lot.Batch,600,100),default);await Approve(order.Id,manager);
        var own=await LineId(order.Id,lot.Batch);var foreign=await LineId(second.Id,lot.Batch);
        await Assert.ThrowsAsync<NotFoundException>(()=>Adjustments().OrderScopeAsync(lot.Batch,"COUNT",lot.Stock,order.Id,foreign,default));
        var scope=await Adjustments().OrderScopeAsync(lot.Batch,"COUNT",lot.Stock,order.Id,own,default);
        var request=new CreateStockAdjustmentRequest(Guid.NewGuid(),lot.Batch,"COUNT",lot.Stock,400,"COUNTING_ERROR","Verify outside damage",scope.Snapshot,[]){OrderId=order.Id,OrderDetailId=own,OutsideDamagedQuantityKg=600};
        await Assert.ThrowsAsync<ConflictException>(()=>Adjustments().CreateAsync(request,F.ActorId,default));
        await Orders().CancelAsync(other,second.Id,default);
        await Assert.ThrowsAsync<ConflictException>(()=>Adjustments().CreateAsync(request,F.ActorId,default));
        await using var db=F.Context();Assert.Equal(0,await db.Inventories.Where(i=>i.InventoryId==lot.Stock).Select(i=>i.QuarantinedQuantity).SingleAsync());
    }
    [ReceivingSqlFact]
    public async Task Rejected_outside_count_stays_quarantined_and_verified_recount_can_release_good_part_once()
    {
        var lot=await Lot(1000);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var order=await Orders().CreateAsync(buyer,Request(lot.Batch,1000,400),default);await Approve(order.Id,manager);
        var parent=await OrderCount(order.Id,lot.Batch,lot.Stock,400,600);var remainder=Assert.Single((await Adjustments().GetAsync(parent,default)).FollowUpIds);
        await ReviewCount(parent,manager);await ReviewCount(remainder,manager,"REJECT");await IssuePrepared(order.Id);
        await using var db=F.Context();Assert.Equal(600,await db.Inventories.Where(i=>i.InventoryId==lot.Stock).Select(i=>i.QuarantinedQuantity).SingleAsync());
        var scope=await Adjustments().QuarantineScopeAsync(remainder,default);Assert.True(scope.CanRequest,scope.LockReason);
        var request=new CreateStockAdjustmentRequest(Guid.NewGuid(),lot.Batch,"COUNT",lot.Stock,200,"COUNTING_ERROR","Recount verified 200 kg good",scope.Snapshot,[],remainder);
        var replacement=await Adjustments().CreateAsync(request,F.ActorId,default);Assert.Equal(replacement,await Adjustments().CreateAsync(request,F.ActorId,default));
        Assert.False((await Adjustments().QuarantineScopeAsync(remainder,default)).CanRequest);
        await ReviewCount(replacement,manager);var stock=await db.Inventories.AsNoTracking().SingleAsync(i=>i.InventoryId==lot.Stock);
        Assert.Equal(200,stock.QuantityOnHand);Assert.Equal(0,stock.QuarantinedQuantity);Assert.Equal(200,stock.AvailableQuantity);
    }

    [ReceivingSqlFact]
    public async Task Grouped_reply_requires_owner_and_can_explicitly_cancel_all_remaining_lines()
    {
        var a=await Lot(200);var b=await Lot(100);var buyer=await Account("DISTRIBUTOR");var stranger=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var request=Request(a.Batch,200,200);var order=await Orders().CreateAsync(buyer,request with {Lots=[request.Lots[0],Request(b.Batch,100,100).Lots[0]]},default);
        await Count(a.Batch,a.Stock,180,manager);var view=await Amendments().ReviewAsync(order.Id,buyer,default);
        var response=new OrderAdjustmentResponse(Guid.NewGuid(),view.Version,true,[],"Customer cancels remainder");
        await Assert.ThrowsAsync<NotFoundException>(()=>Amendments().RespondOrderAsync(order.Id,response,stranger,default));
        await Amendments().RespondOrderAsync(order.Id,response,buyer,default);await Amendments().RespondOrderAsync(order.Id,response,buyer,default);
        var detail=await Orders().GetAsync(buyer,order.Id,default);Assert.Equal("CANCELLED",detail.Status);Assert.Equal(0,detail.TotalAmount);
        await using var db=F.Context();Assert.Equal(0,await db.InventoryReservations.Where(r=>r.OrderDetail.PurchaseOrderId==order.Id&&r.ReleasedAt==null).CountAsync());
    }

    [ReceivingSqlFact]
    public async Task Multi_position_order_count_uses_only_selected_hold_and_rollback_refuses_to_drop_its_evidence()
    {
        var lot=await Lot(1000);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        await using(var seed=F.Context()) {
            var original=await seed.Inventories.SingleAsync(i=>i.InventoryId==lot.Stock);original.QuantityOnHand=600;
            seed.Inventories.Add(new SAW.Domain.Entities.Inventory { ProductBatchId=lot.Batch,QuantityOnHand=400,Unit="kg",LastUpdatedAt=DateTime.UtcNow,
                WarehouseLocation=new SAW.Domain.Entities.WarehouseLocation {LocationCode="SPLIT-"+Guid.NewGuid().ToString("N")[..12],ZoneName="Scoped second position",LocationStatus="ACTIVE",MaxWeightKg=10000} });
            await seed.SaveChangesAsync();
        }
        var order=await Orders().CreateAsync(buyer,Request(lot.Batch,1000,800),default);await Approve(order.Id,manager);var line=await LineId(order.Id,lot.Batch);
        var scope=await Adjustments().OrderScopeAsync(lot.Batch,"COUNT",lot.Stock,order.Id,line,default);Assert.Equal(800,scope.OrderContext!.OrderWeightKg);Assert.Equal(600,Assert.Single(scope.Stocks).SystemQuantityKg);
        var count=await OrderCount(order.Id,lot.Batch,lot.Stock,580);await ReviewCount(count,manager);
        var review=await Amendments().ReviewAsync(order.Id,buyer,default);Assert.Equal(780,Assert.Single(review.Lines).WeightKg);
        await Amendments().RespondOrderAsync(order.Id,new(Guid.NewGuid(),review.Version,false,[new(line,"KEEP")],null),buyer,default);
        await using var db=F.Context();Assert.Equal(980,await db.Inventories.Where(i=>i.ProductBatchId==lot.Batch).SumAsync(i=>i.QuantityOnHand));
        var error=await Assert.ThrowsAsync<SqlException>(()=>db.GetService<IMigrator>().MigrateAsync("20261207192302_ProcurementAndWeightPurchasing"));Assert.Equal(50519,error.Number);
        Assert.Contains("20261208132004_OrderLineLossAndScopedCounting",await db.Database.GetAppliedMigrationsAsync());
        await IssuePrepared(order.Id);Assert.Equal(200,await db.Inventories.Where(i=>i.ProductBatchId==lot.Batch).SumAsync(i=>i.QuantityOnHand));
    }
}
