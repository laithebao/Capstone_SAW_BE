using Microsoft.EntityFrameworkCore;
using SAW.Application.Features.GoodsIssues;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class WeightPurchaseSqlTests
{
    [ReceivingSqlFact]
    public async Task Picked_200kg_order_is_listed_from_400kg_batch_and_issue_preserves_other_buyers_stock()
    {
        var lot = await Lot(400);
        var buyer = await Account("DISTRIBUTOR");
        var other = await Account("DISTRIBUTOR");
        var manager = await Account("WAREHOUSE_MANAGER");
        var order = await Orders().CreateAsync(buyer, Request(lot.Batch, 400, 200), default);
        var otherOrder = await Orders().CreateAsync(other, Request(lot.Batch, 200, 100), default);
        await Approve(order.Id, manager);
        var issues = new GoodsIssueRepository(Options, accessor);
        Assert.Empty((await issues.EligibleAsync(order.OrderCode, 1, 20, default)).Items);

        await Pick(order.Id);
        var eligible = await issues.EligibleAsync(order.OrderCode, 1, 20, default);
        Assert.Equal(1, eligible.TotalCount);
        var selected = Assert.Single(eligible.Items);
        Assert.Equal(order.Id, selected.Id);
        var allocation = Assert.Single(selected.Allocations);
        Assert.True(allocation.CanIssue, allocation.LockReason);
        Assert.Equal(200, allocation.ReservedWeightKg);

        var service = new GoodsIssueService(issues);
        var draft = await service.CreateAsync(new(Guid.NewGuid(), order.Id,
            DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)), null, "Issue selected order only",
            [new(allocation.ReservationId, allocation.ReservedWeightKg)]), F.ActorId, default);
        await service.ConfirmAsync(draft.Summary.Id, new(Guid.NewGuid(), draft.Snapshot), F.ActorId, default);

        await using var db = F.Context();
        var stock = await db.Inventories.SingleAsync(i => i.InventoryId == lot.Stock);
        Assert.Equal(200, stock.QuantityOnHand);
        Assert.Equal(100, stock.ReservedQuantity);
        Assert.Equal(100, stock.AvailableQuantity);
        Assert.Equal(100, await db.InventoryReservations.Where(r => r.OrderDetail.PurchaseOrderId == otherOrder.Id
            && r.ReleasedAt == null).SumAsync(r => r.ReservedQuantity));
        Assert.Empty((await issues.EligibleAsync(order.OrderCode, 1, 20, default)).Items);
    }
}
