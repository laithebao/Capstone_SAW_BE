using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.StockAdjustments;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class WeightPurchaseSqlTests
{
    [ReceivingSqlFact]
    public async Task Each_ordered_lot_gets_its_own_manual_price_and_customer_can_keep_any_combination()
    {
        foreach (var bothDamaged in new[] { false, true })
        foreach (var choice in new (bool KeepA, bool KeepB, bool CancelAll)[] { (true, true, false),
            (false, true, false), (true, false, false), (false, false, false), (false, false, true) })
        {
            var a = await Lot(100); var b = await Lot(200);
            var buyer = await Account("DISTRIBUTOR"); var manager = await Account("WAREHOUSE_MANAGER");
            var initial = Request(a.Batch, 100, 100);
            var order = await Orders().CreateAsync(buyer, initial with { Lots = [initial.Lots[0], Request(b.Batch, 200, 200).Lots[0]] }, default);
            await Approve(order.Id, manager);
            var lineA = await LineId(order.Id, a.Batch); var lineB = await LineId(order.Id, b.Batch);
            var reportA = await OrderCount(order.Id, a.Batch, a.Stock, 90);
            long? reportB = bothDamaged ? await OrderCount(order.Id, b.Batch, b.Stock, 180) : null;
            var viewA = await Adjustments().GetReviewAsync(reportA, default);
            Assert.Equal(lineA, Assert.Single(viewA.WeightImpacts).LineId);
            var approveA = new ReviewStockAdjustmentRequest(Guid.NewGuid(), "APPROVE", "Price of A only", viewA.ReviewSnapshot)
                { LinePrices = [new(lineA, 880000)] };
            await Assert.ThrowsAsync<BadRequestException>(() => Adjustments().ReviewAsync(reportA,
                approveA with { LinePrices = [new(lineA, 880000), new(lineB, 1710000)] }, manager, default));
            await Adjustments().ReviewAsync(reportA, approveA, manager, default);
            var first = await Amendments().ReviewAsync(order.Id, buyer, default);
            Assert.Equal(880000, first.Lines.Single(l => l.LineId == lineA).LineTotal);
            Assert.Equal(2000000, first.Lines.Single(l => l.LineId == lineB).LineTotal);
            if (reportB is { } id)
            {
                await Assert.ThrowsAsync<ConflictException>(() => Amendments().RespondOrderAsync(order.Id,
                    new(Guid.NewGuid(), first.Version, false, [new(lineA, "KEEP"), new(lineB, "KEEP")], null), buyer, default));
                var viewB = await Adjustments().GetReviewAsync(id, default);
                Assert.Equal(lineB, Assert.Single(viewB.WeightImpacts).LineId);
                await Adjustments().ReviewAsync(id, new(Guid.NewGuid(), "APPROVE", "Price of B only", viewB.ReviewSnapshot)
                    { LinePrices = [new(lineB, 1710000)] }, manager, default);
            }
            var view = await Amendments().ReviewAsync(order.Id, buyer, default);
            var priceB = bothDamaged ? 1710000m : 2000000m;
            Assert.Equal(880000 + priceB, view.TotalAmount);
            Assert.Equal(bothDamaged ? 2 : 1, (await Amendments().ListAsync(order.Id, buyer, default)).Count);
            await Amendments().RespondOrderAsync(order.Id, new(Guid.NewGuid(), view.Version, choice.CancelAll,
                [new(lineA, choice.KeepA ? "KEEP" : "REMOVE"), new(lineB, choice.KeepB ? "KEEP" : "REMOVE")], "Customer lot choices"), buyer, default);
            var expected = choice.CancelAll ? 0 : (choice.KeepA ? 880000 : 0) + (choice.KeepB ? priceB : 0);
            var result = await Orders().GetAsync(buyer, order.Id, default);
            Assert.Equal(expected, result.TotalAmount);
            Assert.Equal(choice.CancelAll || !choice.KeepA, result.Lines.Single(l => l.BatchId == a.Batch).IsCancelled);
            Assert.Equal(choice.CancelAll || !choice.KeepB, result.Lines.Single(l => l.BatchId == b.Batch).IsCancelled);
            if (expected == 0) Assert.Equal("CANCELLED", result.Status);
            else
            {
                await IssuePrepared(order.Id);
                Assert.Equal(expected, (await Orders().GetAsync(buyer, order.Id, default)).TotalAmount);
            }
        }
    }

    private static IReadOnlyList<AdjustmentLinePrice> TestPrices(AdjustmentReviewDetail view, decimal? total = null) =>
        view.WeightImpacts.Where(i => i.Action == "PROPOSE").Select(i => new AdjustmentLinePrice(i.LineId,
            total ?? SAW.Application.Features.DistributorOrders.WeightPurchasePolicy.Total(i.FulfillableWeightKg, i.AgreedPricePer100Kg))).ToList();
    [ReceivingSqlFact]
    public async Task Missing_price_rolls_back_review_and_manual_price_is_immutable_and_replay_safe()
    {
        var lot = await Lot(100); var buyer = await Account("DISTRIBUTOR"); var manager = await Account("WAREHOUSE_MANAGER");
        var order = await Orders().CreateAsync(buyer, Request(lot.Batch, 100, 100), default);
        var repo = Adjustments(); var scope = await repo.ScopeAsync(lot.Batch, "COUNT", lot.Stock, default);
        var id = await repo.CreateAsync(new(Guid.NewGuid(), lot.Batch, "COUNT", lot.Stock, 95, "COUNTING_ERROR", "Verified count", scope.Snapshot, []), F.ActorId, default);
        var view = await repo.GetReviewAsync(id, default); var impact = Assert.Single(view.WeightImpacts);
        Assert.True(impact.RequiresManagerPrice); Assert.Equal(0, impact.ProposedLineTotal);
        var request = new ReviewStockAdjustmentRequest(Guid.NewGuid(), "APPROVE", "Manager price", view.ReviewSnapshot);
        await Assert.ThrowsAsync<BadRequestException>(() => repo.ReviewAsync(id, request, manager, default));
        await using var db = F.Context();
        Assert.Equal("PENDING", await db.StockAdjustments.Where(a => a.StockAdjustmentId == id).Select(a => a.AdjustmentStatus).SingleAsync());
        Assert.Equal(100, await db.Inventories.Where(i => i.InventoryId == lot.Stock).Select(i => i.QuantityOnHand).SingleAsync());
        Assert.Empty(await Amendments().ListAsync(order.Id, buyer, default));
        request = request with { LinePrices = [new(impact.LineId, 980000)] };
        await repo.ReviewAsync(id, request, manager, default); await repo.ReviewAsync(id, request, manager, default);
        await Assert.ThrowsAsync<ConflictException>(() => repo.ReviewAsync(id, request with { LinePrices = [new(impact.LineId, 950000)] }, manager, default));
        var proposal = Assert.Single(await Amendments().ListAsync(order.Id, buyer, default)); Assert.Equal(980000, proposal.ProposedLineTotal);
        Assert.False(Assert.Single((await repo.GetReviewAsync(id, default)).WeightImpacts).RequiresManagerPrice);
        var customer = await Amendments().ReviewAsync(order.Id, buyer, default); Assert.Equal(980000, customer.TotalAmount);
        await Amendments().RespondOrderAsync(order.Id, new(Guid.NewGuid(), customer.Version, false, [new(impact.LineId, "KEEP")], null), buyer, default);
        await IssueAll(order.Id, manager);
        Assert.Equal(980000, (await Orders().GetAsync(buyer, order.Id, default)).TotalAmount);
    }

    [ReceivingSqlFact]
    public async Task Adjustment_lookup_filters_zero_stock_before_count_and_pagination()
    {
        var zero = await Lot(100); var positive = await Lot(50); var name = "Lookup-" + Guid.NewGuid().ToString("N");
        await using var db = F.Context();
        await db.ProductBatches.Where(b => b.ProductBatchId == zero.Batch || b.ProductBatchId == positive.Batch).ExecuteUpdateAsync(u => u.SetProperty(b => b.ProductName, name));
        await db.Inventories.Where(i => i.InventoryId == zero.Stock).ExecuteUpdateAsync(u => u.SetProperty(i => i.QuantityOnHand, 0));
        var page = await Adjustments().BatchesAsync(name, 1, 1, default);
        Assert.Equal(1, page.TotalCount); Assert.Equal(positive.Batch, Assert.Single(page.Items).Id);
        Assert.Empty((await Adjustments().BatchesAsync(name, 2, 1, default)).Items);
    }
}
