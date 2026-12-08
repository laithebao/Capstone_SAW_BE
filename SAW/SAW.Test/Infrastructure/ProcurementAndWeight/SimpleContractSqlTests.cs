using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;
using SAW.Application.Features.SupplyContracts;
using SAW.Infrastructure.Contracts;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class ContractConsentSqlTests
{
    private async Task<(long Id, int Manager, int Supplier, string Hash)> SimpleContractAsync(decimal tolerance = 10)
    {
        var actors = await ArrangeAsync();
        await using var db = fixture.Database.Context();
        var original = await db.SupplyContracts.AsNoTracking().SingleAsync(c => c.SupplyContractId == actors.Id);
        var service = new SupplyContractService(new SupplyContractRepository(db, Config));
        var created = await service.CreateAsync(actors.Manager, new(original.SupplierId, original.CropTypeId, 100,
            "ONCE", 10000, Today, Today.AddMonths(1), null) { Procurement = new(QuantityTolerancePercent: tolerance) }, default);
        var manager = await db.Accounts.SingleAsync(a => a.AccountId == actors.Manager);
        Assert.Contains(manager.FullName, created.DocumentContent!);
        Assert.Contains(manager.Email, created.DocumentContent!);
        Assert.DoesNotContain("[Cần bổ sung trước khi giao kết]", created.DocumentContent!);
        Assert.DoesNotContain("Ngưỡng sản lượng nghiêm trọng", created.DocumentContent!);
        return (created.Id, actors.Manager, actors.Supplier, created.DocumentHash!);
    }

    [ReceivingSqlFact]
    public async Task Simple_contract_accepts_the_exact_tolerance_boundary_and_requires_evidence_immediately_below_it()
    {
        foreach (var (tolerance, weight, allowed) in new[] { (10m, 90m, true), (10m, 89.999m, false), (15m, 85m, true), (15m, 84.999m, false) })
        {
            var c = await SimpleContractAsync(tolerance);
            await ApproveAsync(c.Id, c.Manager, c.Supplier, c.Hash);
            if (allowed) Assert.True((await DeclareAsync(c.Id, c.Supplier, weight)).ProductBatchId > 0);
            else Assert.Contains("bằng chứng", (await Assert.ThrowsAsync<ConflictException>(() => DeclareAsync(c.Id, c.Supplier, weight))).Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [ReceivingSqlFact]
    public async Task Simple_contract_accepts_shortfall_evidence_without_a_separate_fifty_percent_rule()
    {
        var c = await SimpleContractAsync();
        await ApproveAsync(c.Id, c.Manager, c.Supplier, c.Hash);
        await Assert.ThrowsAsync<ConflictException>(() => DeclareAsync(c.Id, c.Supplier, 48));
        await using var db = fixture.Database.Context();
        var reports = new ContractIssueService(db, EvidenceConfig);
        var report=await reports.SubmitAsync(c.Id, c.Supplier, new("LOW_YIELD", Today, 48, "Crop shortfall", "Actual expected quantity is 48 kg", "Deliver remaining crop"), [Image("Actual remaining crop")], default);
        await Assert.ThrowsAsync<ConflictException>(() => DeclareAsync(c.Id, c.Supplier, 48));
        await reports.ReviewAsync(c.Id,report,c.Manager,new("APPROVED",Reason:"Approve the reported 48kg"),default);
        var batch = await DeclareAsync(c.Id, c.Supplier, 48);
        await ReceiveAsync(batch, 48);
        Assert.Equal(48, (await db.ProductBatches.AsNoTracking().SingleAsync(b => b.ProductBatchId == batch.ProductBatchId)).WeightInKg);
    }
}
