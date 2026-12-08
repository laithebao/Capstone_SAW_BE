using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SAW.Domain.Entities;
namespace SAW.Infrastructure.Persistence.Configurations;
public sealed class OrderStockScopeConfiguration : IEntityTypeConfiguration<StockAdjustment>
{
    public void Configure(EntityTypeBuilder<StockAdjustment> b)
    {
        b.Property(x => x.ScopeType).HasMaxLength(16).HasDefaultValue("BATCH");
        b.HasOne<OrderDetail>().WithMany().HasForeignKey(x => x.ScopeOrderDetailId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StockAdjustment>().WithMany().HasForeignKey(x => x.FollowUpOfAdjustmentId).OnDelete(DeleteBehavior.Restrict);
    }
}
