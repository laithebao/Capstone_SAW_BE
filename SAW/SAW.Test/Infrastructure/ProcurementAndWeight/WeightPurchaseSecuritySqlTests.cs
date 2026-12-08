using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;
using SAW.Application.Features.GoodsIssues;
using SAW.Application.Features.StockAdjustments;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class WeightPurchaseSqlTests
{
    [ReceivingSqlFact]
    public async Task Exact_50_percent_loss_cancels_all_unissued_lines_and_releases_only_that_orders_other_batch()
    {
        var first=await Lot(100);var otherLot=await Lot(200);
        var buyer=await Account("DISTRIBUTOR");var other=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var request=Request(first.Batch,100,100);
        var order=await Orders().CreateAsync(buyer,request with { Lots=[request.Lots[0],Request(otherLot.Batch,200,100).Lots[0]] },default);
        var unaffected=await Orders().CreateAsync(other,Request(otherLot.Batch,100,100),default);
        var count=await Count(first.Batch,first.Stock,50,manager);var preview=Assert.Single(count.View.WeightImpacts);
        Assert.Equal(50,preview.LossPercent);Assert.Equal(50,preview.FulfillableWeightKg);Assert.Equal("CANCEL_ORDER",preview.Action);
        Assert.Equal(2000000,preview.PreviousOrderTotal);Assert.Equal(0,preview.ProposedOrderTotal);
        await using var db=F.Context();
        Assert.Equal("CANCELLED",await db.PurchaseOrders.Where(o=>o.PurchaseOrderId==order.Id).Select(o=>o.OrderStatus).SingleAsync());
        Assert.Equal("PENDING",await db.PurchaseOrders.Where(o=>o.PurchaseOrderId==unaffected.Id).Select(o=>o.OrderStatus).SingleAsync());
        Assert.Equal(100,await db.Inventories.Where(i=>i.InventoryId==otherLot.Stock).Select(i=>i.ReservedQuantity).SingleAsync());
        Assert.Equal(50,await db.Inventories.Where(i=>i.InventoryId==first.Stock).Select(i=>i.AvailableQuantity).SingleAsync());
        Assert.Equal("AUTO_CANCELLED",Assert.Single(await Amendments().ListAsync(order.Id,buyer,default)).State);
        Assert.Single(await db.Notifications.Where(n=>n.AccountId==buyer&&n.RelatedEntityType=="PURCHASE_ORDER"&&n.RelatedEntityId==order.Id.ToString()&&n.Message.Contains("50%")).ToListAsync());
        var beforeNotifications=await db.Notifications.CountAsync(n=>n.AccountId==buyer);
        var beforeEmails=await db.EmailOutbox.CountAsync();
        Assert.Single(await db.EmailOutbox.Where(e=>e.AccountId==buyer&&e.EventKey=="WEIGHT:CANCEL:"+order.Id+":"+count.Id).ToListAsync());
        await Adjustments().ReviewAsync(count.Id,new ReviewStockAdjustmentRequest(count.ReviewRequestId,"APPROVE","Isolated manager decision",count.View.ReviewSnapshot),manager,default);
        Assert.Equal(beforeNotifications,await db.Notifications.CountAsync(n=>n.AccountId==buyer));Assert.Equal(beforeEmails,await db.EmailOutbox.CountAsync());
    }

    [ReceivingSqlFact]
    public async Task Weight_order_baseline_and_agreed_rate_cannot_be_changed_directly_in_SQL()
    {
        var lot=await Lot(100);var buyer=await Account("DISTRIBUTOR");var order=await Orders().CreateAsync(buyer,Request(lot.Batch,100,100),default);
        await using var db=F.Context();var line=await db.OrderDetails.SingleAsync(l=>l.PurchaseOrderId==order.Id);
        await Assert.ThrowsAsync<SqlException>(()=>db.OrderDetails.Where(l=>l.OrderDetailId==line.OrderDetailId).ExecuteUpdateAsync(u=>u.SetProperty(l=>l.OriginalAgreedWeightKg,200m)));
        await Assert.ThrowsAsync<SqlException>(()=>db.OrderDetails.Where(l=>l.OrderDetailId==line.OrderDetailId).ExecuteUpdateAsync(u=>u.SetProperty(l=>l.AgreedPricePer100Kg,2000000m)));
        await Assert.ThrowsAsync<SqlException>(()=>db.OrderDetails.Where(l=>l.OrderDetailId==line.OrderDetailId).ExecuteUpdateAsync(u=>u.SetProperty(l=>l.UnitPrice,1m)));
        Assert.Equal(1000000,(await Orders().GetAsync(buyer,order.Id,default)).TotalAmount);
    }

    [ReceivingSqlFact]
    public async Task New_multiline_order_cannot_create_a_goods_issue_for_only_one_line()
    {
        var first=await Lot(100);var second=await Lot(100);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var request=Request(first.Batch,100,100);
        var order=await Orders().CreateAsync(buyer,request with { Lots=[request.Lots[0],Request(second.Batch,100,100).Lots[0]] },default);
        await Approve(order.Id,manager);await Pick(order.Id);
        var issues=new GoodsIssueService(new GoodsIssueRepository(Options,accessor));var scope=await issues.OrderAsync(order.Id,default);
        var firstAllocation=scope.Allocations.First();
        await Assert.ThrowsAsync<ConflictException>(()=>issues.CreateAsync(new(Guid.NewGuid(),order.Id,DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)),null,"Incomplete issue",
            [new GoodsIssueLineRequest(firstAllocation.ReservationId,firstAllocation.ReservedWeightKg)]),F.ActorId,default));
        await using var db=F.Context();Assert.False(await db.GoodsIssues.AnyAsync(g=>g.PurchaseOrderId==order.Id));
        Assert.Equal(200,await db.InventoryReservations.Where(r=>r.OrderDetail.PurchaseOrderId==order.Id&&r.ReleasedAt==null).SumAsync(r=>r.ReservedQuantity));
    }

    [ReceivingSqlFact]
    public async Task Concurrent_accept_and_decline_have_one_committed_response_and_never_release_other_orders()
    {
        var lot=await Lot(200);var buyer=await Account("DISTRIBUTOR");var other=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var unaffected=await Orders().CreateAsync(other,Request(lot.Batch,200,100),default);
        var order=await Orders().CreateAsync(buyer,Request(lot.Batch,100,100),default);await Count(lot.Batch,lot.Stock,185,manager);
        var proposal=Assert.Single(await Amendments().ListAsync(order.Id,buyer,default));
        async Task<bool> Respond(string decision){try{await Amendments().RespondAsync(order.Id,proposal.Id,new(Guid.NewGuid(),decision,85,"Isolated concurrent decision"),buyer,default);return true;}catch(ConflictException){return false;}}
        Assert.Single(await Task.WhenAll(Respond("ACCEPT"),Respond("DECLINE")),success=>success);
        var result=Assert.Single(await Amendments().ListAsync(order.Id,buyer,default));Assert.Contains(result.State,new[]{"ACCEPTED","DECLINED"});
        await using var db=F.Context();Assert.Equal(100,await db.InventoryReservations.Where(r=>r.OrderDetail.PurchaseOrderId==unaffected.Id&&r.ReleasedAt==null).SumAsync(r=>r.ReservedQuantity));
    }

    private async Task IssueAll(long order,int manager)
    {
        await Approve(order,manager);await Pick(order);
        var service=new GoodsIssueService(new GoodsIssueRepository(Options,accessor));var scope=await service.OrderAsync(order,default);
        var draft=await service.CreateAsync(new(Guid.NewGuid(),order,DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)),null,"Isolated complete issue",
            scope.Allocations.Select(a=>new GoodsIssueLineRequest(a.ReservationId,a.ReservedWeightKg)).ToList()),F.ActorId,default);
        await service.ConfirmAsync(draft.Summary.Id,new(Guid.NewGuid(),draft.Snapshot),F.ActorId,default);
    }

    [ReceivingSqlFact]
    public async Task Shipped_300_and_400_kg_orders_remain_unchanged_when_the_remaining_300_becomes_250_then_100()
    {
        var lot=await Lot(1000);var a=await Account("DISTRIBUTOR");var b=await Account("DISTRIBUTOR");var c=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        var orderA=await Orders().CreateAsync(a,Request(lot.Batch,1000,300),default);
        var orderB=await Orders().CreateAsync(b,Request(lot.Batch,700,400),default);
        var orderC=await Orders().CreateAsync(c,Request(lot.Batch,300,300),default);
        await IssueAll(orderA.Id,manager);await IssueAll(orderB.Id,manager);
        var shippedA=await Orders().GetAsync(a,orderA.Id,default);var shippedB=await Orders().GetAsync(b,orderB.Id,default);
        await Count(lot.Batch,lot.Stock,250,manager);var proposal=Assert.Single(await Amendments().ListAsync(orderC.Id,c,default));
        Assert.Equal(300,proposal.OriginalAgreedWeightKg);Assert.Equal(250,proposal.FulfillableWeightKg);Assert.Equal(2500000,proposal.ProposedLineTotal);
        Assert.Empty(await Amendments().ListAsync(orderA.Id,a,default));Assert.Empty(await Amendments().ListAsync(orderB.Id,b,default));
        await Amendments().RespondAsync(orderC.Id,proposal.Id,new(Guid.NewGuid(),"ACCEPT",250,null),c,default);
        await Count(lot.Batch,lot.Stock,100,manager);
        Assert.Equal("CANCELLED",(await Orders().GetAsync(c,orderC.Id,default)).Status);
        var afterA=await Orders().GetAsync(a,orderA.Id,default);var afterB=await Orders().GetAsync(b,orderB.Id,default);
        Assert.Equal(shippedA.Status,afterA.Status);Assert.Equal(shippedA.TotalAmount,afterA.TotalAmount);Assert.Equal(300,Assert.Single(afterA.Lines).WeightKg);
        Assert.Equal(shippedB.Status,afterB.Status);Assert.Equal(shippedB.TotalAmount,afterB.TotalAmount);Assert.Equal(400,Assert.Single(afterB.Lines).WeightKg);
        await using var db=F.Context();var stock=await db.Inventories.SingleAsync(i=>i.InventoryId==lot.Stock);
        Assert.Equal(100,stock.QuantityOnHand);Assert.Equal(100,stock.AvailableQuantity);Assert.Equal(0,stock.ReservedQuantity);
        Assert.Equal(2,await db.GoodsIssues.CountAsync(g=>g.IssueStatus=="COMMITTED"&&new[]{orderA.Id,orderB.Id}.Contains(g.PurchaseOrderId)));
    }
}
