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
    public async Task Editing_a_contract_invalidates_old_challenges_and_never_reuses_prior_consent_for_the_new_hash()
    {
        var c=await ArrangeAsync();await using var db=fixture.Database.Context();var mail=new Mail();var clock=new Clock();
        var consent=new ContractConsentService(db,Config,mail,clock);var repo=new SupplyContractRepository(db,Config);
        var sent=await consent.SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,c.Hash),default);var oldCode=mail.Code;
        var contract=await db.SupplyContracts.AsNoTracking().SingleAsync(x=>x.SupplyContractId==c.Id);
        var terms=System.Text.Json.JsonSerializer.Deserialize<ProcurementTerms>(contract.ProcurementTermsJson!);
        var edited=await repo.UpdateByWarehouseAsync(c.Manager,c.Id,new(100,"ONCE",11000,contract.StartDate,contract.EndDate,"Revised price"){Procurement=terms},default);
        Assert.Equal(2,edited.Revision);Assert.NotEqual(c.Hash,edited.DocumentHash);
        await Assert.ThrowsAsync<ConflictException>(()=>consent.VerifyAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(sent.ChallengeId,oldCode,true,c.Hash),default));
        Assert.False(await db.ContractConfirmations.AnyAsync(x=>x.SupplyContractId==c.Id));
        Assert.True(await db.ContractOtpChallenges.AnyAsync(x=>x.Id==sent.ChallengeId&&x.InvalidatedAt!=null));
        clock.Current=clock.Current.AddSeconds(61);
        var current=await consent.SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,edited.DocumentHash!),default);
        await consent.VerifyAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(current.ChallengeId,mail.Code,true,edited.DocumentHash!),default);
        var beforeSupplier=await repo.GetAsync(c.Manager,"WAREHOUSE_MANAGER",c.Id,default);
        Assert.Single(beforeSupplier.Confirmations);Assert.Equal(edited.DocumentHash,beforeSupplier.Confirmations[0].ContentHash);
        Assert.Equal("PENDING_SUPPLIER",beforeSupplier.Status);
    }
}
