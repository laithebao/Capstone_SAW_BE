namespace SAW.Application.Features.DistributorOrders;

public sealed record LossStock(long InventoryId, decimal RemainingKg);
public sealed record LossHold(long InventoryId, decimal WeightKg);
public sealed record LossObligation(long OrderId, long LineId, DateTime CreatedAt, decimal OriginalKg,
    decimal CurrentKg, IReadOnlyList<LossHold> Holds);
public sealed record LossAllocation(long OrderId, long LineId, decimal FulfillableKg, bool CancelOrder,
    IReadOnlyList<LossHold> Holds);

/// <summary>Free stock absorbs loss first. Older submitted obligations have priority. Only the same batch is reallocated.</summary>
public static class WeightLossAllocation
{
    public static IReadOnlyList<LossAllocation> Allocate(IReadOnlyList<LossStock> stock, IReadOnlyList<LossObligation> obligations)
    {
        if (stock.Any(s => s.RemainingKg < 0) || obligations.Any(o => o.OriginalKg <= 0 || o.CurrentKg <= 0 || o.CurrentKg > o.OriginalKg))
            throw new ArgumentException("Invalid physical stock or immutable obligation baseline.");
        var cancelled = new Dictionary<long,(long LineId,decimal PotentialKg)>();
        var ordered = obligations.OrderBy(o => o.CreatedAt).ThenBy(o => o.OrderId).ThenBy(o => o.LineId).ToArray();
        // A cancelled multi-line order releases its earlier allocations as well. Rebuild from the same snapshot.
        while (true)
        {
            var pool = stock.ToDictionary(s => s.InventoryId, s => s.RemainingKg);
            var result = new List<LossAllocation>();
            var restart = false;
            foreach (var obligation in ordered)
            {
                if (cancelled.TryGetValue(obligation.OrderId,out var cause)) { result.Add(new(obligation.OrderId, obligation.LineId,
                    cause.LineId == obligation.LineId ? cause.PotentialKg : obligation.CurrentKg, true, [])); continue; }
                var remaining = obligation.CurrentKg;
                var allocations = new Dictionary<long,decimal>();
                void Take(long inventory,decimal ceiling) {
                    var amount = Math.Min(remaining,Math.Min(ceiling,pool.GetValueOrDefault(inventory)));
                    if (amount <= 0) return;
                    allocations[inventory]=allocations.GetValueOrDefault(inventory)+amount;
                    pool[inventory]-=amount; remaining-=amount;
                }
                foreach (var hold in obligation.Holds.OrderBy(h=>h.InventoryId)) Take(hold.InventoryId,hold.WeightKg);
                foreach (var inventory in pool.Keys.Order()) Take(inventory,pool[inventory]);
                var fulfillable = obligation.CurrentKg - remaining;
                if (WeightPurchasePolicy.MustCancel(obligation.OriginalKg, fulfillable))
                {
                    cancelled.Add(obligation.OrderId,(obligation.LineId,fulfillable)); restart = true; break;
                }
                result.Add(new(obligation.OrderId, obligation.LineId, fulfillable, false, allocations.Select(a=>new LossHold(a.Key,a.Value)).ToList()));
            }
            if (!restart) return result;
        }
    }
}
