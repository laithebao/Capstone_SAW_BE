using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.SupplyContracts;
using SAW.Infrastructure.Contracts;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class ContractConsentSqlTests
{
    [ReceivingSqlFact]
    public async Task One_tonne_contract_exposes_approved_500kg_and_only_allows_delivery_after_evidence_approval()
    {
        var actors = await ArrangeAsync();
        await using var db = fixture.Database.Context();
        var seed = await db.SupplyContracts.AsNoTracking().SingleAsync(c => c.SupplyContractId == actors.Id);
        var contracts = new SupplyContractRepository(db, Config);
        var contract = await new SupplyContractService(contracts).CreateAsync(actors.Manager,
            new(seed.SupplierId, seed.CropTypeId, 1000, "ONCE", 10000, Today, Today.AddMonths(1), null)
                { Procurement = new(QuantityTolerancePercent: 10) }, default);
        await ApproveAsync(contract.Id, actors.Manager, actors.Supplier, contract.DocumentHash!);
        var reports = new ContractIssueService(db, EvidenceConfig);
        var submission = new ContractIssueSubmission("LOW_YIELD", Today, 500, "Lower crop yield", "Actual crop yield is 500kg", "Deliver the 500kg crop");
        var first = await reports.SubmitAsync(contract.Id, actors.Supplier, submission, [Image("First crop evidence")], default);
        await Assert.ThrowsAsync<ConflictException>(() => DeclareAsync(contract.Id, actors.Supplier, 500));
        // A forged legacy acceptance flag cannot override a rejected evidence decision.
        await reports.ReviewAsync(contract.Id, first, actors.Manager, new("REJECTED", true, true, "Need clearer evidence", "DELIVER"), default);
        await Assert.ThrowsAsync<ConflictException>(() => DeclareAsync(contract.Id, actors.Supplier, 500));
        var rejected = Assert.Single(await reports.ListAsync(contract.Id, actors.Supplier, "SUPPLIER", default));
        Assert.False(rejected.AcceptRemaining); Assert.False(rejected.WaiveShortfall); Assert.Null(rejected.PermittedDeliveryKg);
        var second = await reports.SubmitAsync(contract.Id, actors.Supplier, submission with { PreviousRequestId = first }, [Image("Supplemented crop evidence")], default);
        // Minimal API request: one decision and one reason; no independent waiver/receiving inputs.
        await reports.ReviewAsync(contract.Id, second, actors.Manager, new("APPROVED", Reason: "Verified 500kg actual yield"), default);
        var detail = await contracts.GetAsync(actors.Supplier, "SUPPLIER", contract.Id, default);
        Assert.Equal(1000, detail.DeliveryQuantityKg); Assert.Equal(500, detail.ApprovedDeliveryQuantityKg); Assert.Equal(500, detail.WaivedQuantityKg);
        var option = Assert.Single(await contracts.GetEligibleForBatchAsync(actors.Supplier, Today.AddDays(1), default), c => c.Id == contract.Id);
        Assert.Equal(500, option.ApprovedDeliveryQuantityKg); Assert.Equal(500, option.RemainingQuantityKg); Assert.True(option.CanDeclare);
        await Assert.ThrowsAsync<ConflictException>(() => DeclareAsync(contract.Id, actors.Supplier, 499));
        await Assert.ThrowsAsync<ConflictException>(() => DeclareAsync(contract.Id, actors.Supplier, 950));
        var batch = await DeclareAsync(contract.Id, actors.Supplier, 500);
        await ReceiveAsync(batch, 500);
        Assert.Equal("PENDING_QC", (await db.ProductBatches.AsNoTracking().SingleAsync(b => b.ProductBatchId == batch.ProductBatchId)).BatchStatus);
        Assert.False(await db.GoodsReceipts.AnyAsync(r => r.ProductBatchId == batch.ProductBatchId));
        Assert.Equal(500, (await contracts.GetAsync(actors.Supplier, "SUPPLIER", contract.Id, default)).ApprovedDeliveryQuantityKg);
    }
}
