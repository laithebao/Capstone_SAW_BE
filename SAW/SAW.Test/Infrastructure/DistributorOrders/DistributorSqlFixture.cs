using SAW.Test.Infrastructure.ProductBatches;
using SAW.Test.Infrastructure.StockAdjustments;

namespace SAW.Test.Infrastructure.DistributorOrders;

// Exercise the complete migrated warehouse schema, including submit-time reservation synchronization.
public sealed class DistributorSqlFixture : IAsyncLifetime
{
    private readonly StockAdjustmentSqlFixture warehouse = new();
    public ReceivingSqlFixture Database => warehouse.Database;
    public Task InitializeAsync() => warehouse.InitializeAsync();
    public Task DisposeAsync() => warehouse.DisposeAsync();
}