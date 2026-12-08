using SAW.Application.Features.DistributorOrders;
namespace SAW.Test.Application.ProcurementAndWeight;

public sealed class WeightLossAllocationTests
{
    private static LossObligation Obligation(long order, decimal original = 100, decimal current = 100) =>
        new(order, order, new DateTime(2026, 1, 1).AddMinutes(order), original, current, [new(1, current)]);
    [Theory]
    [InlineData(112,100,"NO_CHANGE")]
    [InlineData(102,100,"NO_CHANGE")]
    [InlineData(85,85,"PROPOSE")]
    [InlineData(50.001,50.001,"PROPOSE")]
    [InlineData(50,50,"CANCEL")]
    [InlineData(0,0,"CANCEL")]
    public void Physical_loss_is_not_automatically_the_customers_loss(decimal actual, decimal expected, string action)
    {
        var result = Assert.Single(WeightLossAllocation.Allocate([new(1,actual)], [Obligation(1)]));
        Assert.Equal(expected,result.FulfillableKg); Assert.Equal(action=="CANCEL",result.CancelOrder);
    }
    [Fact]
    public void Original_baseline_is_used_after_a_previous_accepted_amendment()
    { Assert.True(Assert.Single(WeightLossAllocation.Allocate([new(1,45)], [Obligation(1,100,80)])).CancelOrder); }
    [Fact]
    public void Oldest_order_has_priority_and_cancelled_obligation_does_not_destroy_remaining_stock()
    {
        var result=WeightLossAllocation.Allocate([new(1,150)], [Obligation(2),Obligation(1)]);
        Assert.Equal(100,result.Single(a=>a.OrderId==1).FulfillableKg);
        Assert.True(result.Single(a=>a.OrderId==2).CancelOrder);
        Assert.Equal(100,result.Sum(a=>a.Holds.Sum(h=>h.WeightKg)));
    }
    [Fact]
    public void Same_batch_other_position_can_preserve_the_agreed_quantity()
    {
        var result=Assert.Single(WeightLossAllocation.Allocate([new(1,40),new(2,60)], [Obligation(1)]));
        Assert.False(result.CancelOrder); Assert.Equal(100,result.FulfillableKg); Assert.Equal(2,result.Holds.Count);
    }
}
