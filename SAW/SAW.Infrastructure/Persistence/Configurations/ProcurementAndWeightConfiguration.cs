using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SAW.Domain.Entities;

namespace SAW.Infrastructure.Persistence.Configurations;

public sealed class ProcurementAndWeightConfiguration : IEntityTypeConfiguration<ContractOtpChallenge>,
    IEntityTypeConfiguration<ContractConfirmation>, IEntityTypeConfiguration<ContractIssueRequest>,
    IEntityTypeConfiguration<ContractIssueEvidence>, IEntityTypeConfiguration<SupplyContract>,
    IEntityTypeConfiguration<BatchSaleOffer>, IEntityTypeConfiguration<PurchaseOrder>, IEntityTypeConfiguration<OrderDetail>,
    IEntityTypeConfiguration<WeightOrderAmendment>, IEntityTypeConfiguration<InventoryReservation>
{
    public void Configure(EntityTypeBuilder<SupplyContract> b)
    {
        b.Property(x => x.ContractMode).HasMaxLength(24).HasDefaultValue("LEGACY_PERIODIC");
        b.Property(x => x.ProcurementTermsJson).HasMaxLength(16000);
        b.Property(x => x.DeliveryQuantityKg).HasPrecision(19, 3);
    }
    public void Configure(EntityTypeBuilder<BatchSaleOffer> b)
    {
        b.Property(x => x.PricingMode).HasMaxLength(24).HasDefaultValue("LEGACY_WHOLE_LOT");
        b.Property(x => x.PricePer100Kg).HasPrecision(18, 2);
    }
    public void Configure(EntityTypeBuilder<PurchaseOrder> b)
    {
        b.Property(x => x.AdjustmentVersion).HasDefaultValue(0);
        b.Property(x => x.ConfirmedAdjustmentVersion).HasDefaultValue(0);
        b.Property(x => x.PurchasingPolicy).HasMaxLength(24).HasDefaultValue("LEGACY_WHOLE_LOT");
        b.Property(x => x.RequestPayloadHash).HasMaxLength(64);
    }
    public void Configure(EntityTypeBuilder<OrderDetail> b)
    {
        b.Property(x => x.IsCancelled).HasDefaultValue(false);
        b.Property(x => x.CancellationReason).HasMaxLength(1000);
        b.Property(x => x.AgreedPricePer100Kg).HasPrecision(18, 2);
        b.Property(x => x.OriginalAgreedWeightKg).HasPrecision(18, 3);
    }
    public void Configure(EntityTypeBuilder<InventoryReservation> b) => b.Property(x => x.PickingHistoryBaselineId).HasDefaultValue(0L);
    public void Configure(EntityTypeBuilder<WeightOrderAmendment> b)
    {
        b.ToTable("WEIGHT_ORDER_AMENDMENT", t => t.UseSqlOutputClause(false)); b.HasKey(x => x.Id);
        b.HasIndex(x => new { x.StockAdjustmentId, x.OrderDetailId }).IsUnique();
        b.Property(x => x.OriginalAgreedWeightKg).HasPrecision(18, 3);
        b.Property(x => x.PreviousWeightKg).HasPrecision(18, 3);
        b.Property(x => x.FulfillableWeightKg).HasPrecision(18, 3);
        b.Property(x => x.AgreedPricePer100Kg).HasPrecision(18, 2);
        b.Property(x => x.PreviousLineTotal).HasPrecision(18, 2);
        b.Property(x => x.ProposedLineTotal).HasPrecision(18, 2);
        b.Property(x => x.CancellationThresholdPercent).HasPrecision(5, 2);
        b.Property(x => x.State).HasMaxLength(24); b.Property(x => x.Reason).HasMaxLength(2000);
        b.Property(x => x.ResponseReason).HasMaxLength(1000);
        b.HasOne(x => x.OrderDetail).WithMany().HasForeignKey(x => x.OrderDetailId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StockAdjustment>().WithMany().HasForeignKey(x => x.StockAdjustmentId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.RespondedByAccountId).OnDelete(DeleteBehavior.Restrict);
    }
    public void Configure(EntityTypeBuilder<ContractOtpChallenge> b)
    {
        b.ToTable("CONTRACT_OTP_CHALLENGE"); b.HasKey(x => x.Id);
        b.Property(x => x.PartyType).HasMaxLength(10); b.Property(x => x.Purpose).HasMaxLength(40);
        b.Property(x => x.VerifiedEmail).HasMaxLength(254); b.Property(x => x.ContentHash).HasMaxLength(64);
        b.Property(x => x.OtpHmac).HasMaxLength(64);
        b.HasIndex(x => new { x.SupplyContractId, x.AccountId, x.CreatedAt });
        b.HasOne<SupplyContract>().WithMany().HasForeignKey(x => x.SupplyContractId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SupplyContractRevision>().WithMany().HasForeignKey(x => x.ContractRevisionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
    }
    public void Configure(EntityTypeBuilder<ContractConfirmation> b)
    {
        b.ToTable("CONTRACT_CONFIRMATION", t => t.UseSqlOutputClause(false)); b.HasKey(x => x.Id);
        b.Property(x => x.PartyType).HasMaxLength(10); b.Property(x => x.ConfirmerName).HasMaxLength(200);
        b.Property(x => x.RepresentativeCapacity).HasMaxLength(1000); b.Property(x => x.AuthorityBasis).HasMaxLength(1000);
        b.Property(x => x.VerifiedEmail).HasMaxLength(254); b.Property(x => x.Method).HasMaxLength(20);
        b.Property(x => x.ConsentVersion).HasMaxLength(40); b.Property(x => x.ContentHash).HasMaxLength(64);
        b.HasIndex(x => new { x.ContractRevisionId, x.PartyType }).IsUnique();
        b.HasIndex(x => x.ChallengeId).IsUnique();
        b.HasOne<SupplyContract>().WithMany().HasForeignKey(x => x.SupplyContractId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SupplyContractRevision>().WithMany().HasForeignKey(x => x.ContractRevisionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ContractOtpChallenge>().WithMany().HasForeignKey(x => x.ChallengeId).OnDelete(DeleteBehavior.Restrict);
    }
    public void Configure(EntityTypeBuilder<ContractIssueRequest> b)
    {
        b.ToTable("CONTRACT_ISSUE_REQUEST", t => t.UseSqlOutputClause(false)); b.HasKey(x => x.Id);
        b.Property(x => x.IssueType).HasMaxLength(30); b.Property(x => x.State).HasMaxLength(24);
        b.Property(x => x.Reason).HasMaxLength(1000); b.Property(x => x.Description).HasMaxLength(4000);
        b.Property(x => x.ProposedResolution).HasMaxLength(2000); b.Property(x => x.ReviewReason).HasMaxLength(2000);
        b.Property(x => x.NextAction).HasMaxLength(30);
        b.Property(x => x.ExpectedQuantityKg).HasPrecision(18, 3);
        b.Property(x => x.WaivedQuantityKg).HasPrecision(18, 3);
        b.Property(x => x.PermittedDeliveryKg).HasPrecision(18, 3);
        b.HasIndex(x => x.SupplyContractId).IsUnique().HasFilter("[State] = 'PENDING_REVIEW'");
        b.HasOne<SupplyContract>().WithMany().HasForeignKey(x => x.SupplyContractId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SupplyContractRevision>().WithMany().HasForeignKey(x => x.ContractRevisionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ContractIssueRequest>().WithMany().HasForeignKey(x => x.PreviousRequestId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.SubmittedByAccountId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.ReviewedByAccountId).OnDelete(DeleteBehavior.Restrict);
    }
    public void Configure(EntityTypeBuilder<ContractIssueEvidence> b)
    {
        b.ToTable("CONTRACT_ISSUE_EVIDENCE", t => t.UseSqlOutputClause(false)); b.HasKey(x => x.Id);
        b.Property(x => x.FileName).HasMaxLength(255); b.Property(x => x.StorageName).HasMaxLength(80);
        b.Property(x => x.ContentType).HasMaxLength(100); b.Property(x => x.Checksum).HasMaxLength(64);
        b.HasOne(x => x.Request).WithMany(x => x.Evidence).HasForeignKey(x => x.ContractIssueRequestId).OnDelete(DeleteBehavior.Restrict);
    }
}
