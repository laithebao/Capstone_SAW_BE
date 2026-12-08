using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SAW.Application.Features.SupplyContracts;
using SAW.Infrastructure.Contracts;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class ContractConsentSqlTests
{
    [ReceivingSqlFact]
    public async Task Each_creating_manager_has_their_own_document_email_and_OTP_recipient_without_a_global_buyer_email()
    {
        var first=await ArrangeAsync();var second=await ArrangeAsync();
        Assert.NotEqual(first.Manager,second.Manager);
        foreach(var c in new[]{first,second})
        {
            await using var db=fixture.Database.Context();var manager=await db.Accounts.AsNoTracking().SingleAsync(a=>a.AccountId==c.Manager);
            var revision=await db.SupplyContractRevisions.AsNoTracking().SingleAsync(r=>r.SupplyContractId==c.Id);
            using(var snapshot=JsonDocument.Parse(revision.SnapshotJson!)){
                Assert.Equal(manager.Email,snapshot.RootElement.GetProperty("Buyer").GetProperty("Email").GetString());
                Assert.Equal(c.Manager,snapshot.RootElement.GetProperty("Buyer").GetProperty("SigningAccountId").GetInt32());
            }
            Assert.Contains(manager.Email,revision.Content);
            var mail=new Mail();await new ContractConsentService(db,Config,mail).SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,c.Hash),default);
            Assert.Equal(manager.Email,mail.Recipient);
            var contract=await db.SupplyContracts.AsNoTracking().SingleAsync(s=>s.SupplyContractId==c.Id);
            var terms=JsonSerializer.Deserialize<ProcurementTerms>(contract.ProcurementTermsJson!);
            var staleConfig=new ConfigurationBuilder().AddConfiguration(Config).AddInMemoryCollection(new Dictionary<string,string?>{["SupplyContracts:Buyer:Email"]="wrong-global@test.invalid"}).Build();
            var edited=await new SupplyContractRepository(db,staleConfig).UpdateByWarehouseAsync(c.Manager,c.Id,new(100,"ONCE",10000,contract.StartDate,contract.EndDate,"Manager email snapshot"){Procurement=terms},default);
            Assert.Contains(manager.Email,edited.DocumentContent!);Assert.DoesNotContain("wrong-global@test.invalid",edited.DocumentContent!);
        }
    }
}
