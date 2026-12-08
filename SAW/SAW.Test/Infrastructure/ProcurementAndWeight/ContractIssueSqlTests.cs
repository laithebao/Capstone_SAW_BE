using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SAW.Application.Exceptions;
using SAW.Application.Features.SupplyContracts;
using SAW.Domain.Entities;
using SAW.Infrastructure.Contracts;
using SAW.Infrastructure.QrCodes;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class ContractConsentSqlTests
{
    private IConfiguration EvidenceConfig => new ConfigurationBuilder().AddConfiguration(Config).AddInMemoryCollection(
        new Dictionary<string,string?> { ["SupplyContracts:Evidence:RootPath"]=Path.Combine(fixture.Database.SupplierStoragePath,"ContractEvidence") }).Build();
    private static ContractEvidenceUpload Image(string text)=>new("evidence.png","image/png",new PngQrCodeRenderer().RenderPng(text));
    private async Task ApproveAsync(long contract,int manager,int supplier,string hash)
    {
        await using var db=fixture.Database.Context();var mail=new Mail();var consent=new ContractConsentService(db,Config,mail);
        var buyer=await consent.SendAsync(contract,manager,"WAREHOUSE_MANAGER",new(true,hash),default);
        await consent.VerifyAsync(contract,manager,"WAREHOUSE_MANAGER",new(buyer.ChallengeId,mail.Code,true,hash),default);
        var seller=await consent.SendAsync(contract,supplier,"SUPPLIER",new(true,hash),default);
        await consent.VerifyAsync(contract,supplier,"SUPPLIER",new(seller.ChallengeId,mail.Code,true,hash),default);
        var role=await db.Roles.SingleOrDefaultAsync(r=>r.RoleCode=="ADMINISTRATOR");
        if(role==null){role=new Role{RoleCode="ADMINISTRATOR",RoleName="Isolated admin",IsActive=true};db.Roles.Add(role);await db.SaveChangesAsync();}
        var key=Guid.NewGuid().ToString("N");var admin=new Account{RoleId=role.RoleId,Username=key,Email=key+"@test.invalid",FullName="Isolated approving admin",PasswordHash="test-only",AccountStatus="ACTIVE"};db.Accounts.Add(admin);await db.SaveChangesAsync();
        await new SupplyContractRepository(db,Config).ApproveByAdminAsync(admin.AccountId,contract,default);
    }
    [ReceivingSqlFact]
    public async Task Rejected_evidence_cannot_authorize_delivery_and_the_review_remains_immutable()
    {
        var c=await ArrangeAsync();await ApproveAsync(c.Id,c.Manager,c.Supplier,c.Hash);
        await using var db=fixture.Database.Context();var service=new ContractIssueService(db,EvidenceConfig);
        var id=await service.SubmitAsync(c.Id,c.Supplier,new("LOW_YIELD",DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)),48,"Verified occurrence","Isolated crop report","Discuss remaining delivery"),[Image("first"),Image("second")],default);
        var before=Assert.Single(await service.ListAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",default));Assert.Equal(2,before.Evidence.Count);Assert.Equal("SEVERE",before.Classification);
        await service.ReviewAsync(c.Id,id,c.Manager,new("REJECTED",false,true,"Evidence rejected; sending the 48kg crop is not authorized","DELIVER"),default);
        var result=Assert.Single(await service.ListAsync(c.Id,c.Supplier,"SUPPLIER",default));Assert.Equal("REJECTED",result.State);Assert.False(result.WaiveShortfall);Assert.False(result.AcceptRemaining);Assert.Equal(0,result.WaivedQuantityKg);Assert.Null(result.PermittedDeliveryKg);
        await Assert.ThrowsAsync<ConflictException>(()=>DeclareAsync(c.Id,c.Supplier,48));
        Assert.False((await new SupplyContractRepository(db,Config).GetAsync(c.Supplier,"SUPPLIER",c.Id,default)).SupplyObligationComplete);
        await Assert.ThrowsAsync<ConflictException>(()=>service.ReviewAsync(c.Id,id,c.Manager,new("APPROVED",true,true,"Cannot rewrite decision","DELIVER"),default));
        await Assert.ThrowsAnyAsync<Exception>(()=>db.Database.ExecuteSqlInterpolatedAsync($"UPDATE CONTRACT_ISSUE_REQUEST SET ReviewReason=N'tamper' WHERE Id={id}"));
    }
    [ReceivingSqlFact]
    public async Task Need_more_evidence_creates_new_submission_and_missing_or_changed_file_cannot_support_approval()
    {
        var c=await ArrangeAsync();await ApproveAsync(c.Id,c.Manager,c.Supplier,c.Hash);
        await using var db=fixture.Database.Context();var service=new ContractIssueService(db,EvidenceConfig);
        var input=new ContractIssueSubmission("WEATHER",DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)),48,"Weather event","Detailed description","Discuss shortfall");
        var first=await service.SubmitAsync(c.Id,c.Supplier,input,[Image("first")],default);
        await service.ReviewAsync(c.Id,first,c.Manager,new("NEED_MORE_EVIDENCE",null,null,"Need dated evidence","SUPPLEMENT"),default);
        var second=await service.SubmitAsync(c.Id,c.Supplier,input with{PreviousRequestId=first},[Image("second")],default);
        var submissions=await service.ListAsync(c.Id,c.Supplier,"SUPPLIER",default);Assert.Equal(2,submissions.Count);Assert.Equal(first,submissions.Single(r=>r.Id==second).PreviousRequestId);
        var evidence=submissions.Single(r=>r.Id==second).Evidence.Single();var file=await service.FileAsync(c.Id,evidence.Id,c.Supplier,"SUPPLIER",default);
        await File.AppendAllTextAsync(file.Path,"tampered");
        await Assert.ThrowsAsync<ConflictException>(()=>service.ReviewAsync(c.Id,second,c.Manager,new("APPROVED",true,true,"Attempt to use changed evidence","DELIVER"),default));
        Assert.Equal("PENDING_REVIEW",(await db.ContractIssueRequests.AsNoTracking().SingleAsync(r=>r.Id==second)).State);
        Assert.Equal("NEED_MORE_EVIDENCE",(await db.ContractIssueRequests.AsNoTracking().SingleAsync(r=>r.Id==first)).State);
    }
    [ReceivingSqlFact]
    public async Task Forged_image_wrong_owner_and_zero_quantity_acceptance_are_rejected()
    {
        var c=await ArrangeAsync();await ApproveAsync(c.Id,c.Manager,c.Supplier,c.Hash);
        await using var db=fixture.Database.Context();var service=new ContractIssueService(db,EvidenceConfig);
        var input=new ContractIssueSubmission("WEATHER",DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)),0,"Total loss","Detailed description","Discuss termination");
        await Assert.ThrowsAsync<BadRequestException>(()=>service.SubmitAsync(c.Id,c.Supplier,input,[new("forged.png","image/png",[137,80,78,71,13,10,26,10,0])],default));
        var stranger=await ArrangeAsync();await Assert.ThrowsAsync<NotFoundException>(()=>service.SubmitAsync(c.Id,stranger.Supplier,input,[Image("stranger")],default));
        var report=await service.SubmitAsync(c.Id,c.Supplier,input,[Image("total loss")],default);
        await service.ReviewAsync(c.Id,report,c.Manager,new("APPROVED",true,true,"Discuss mutual termination; no zero batch","DISCUSS_TERMINATION"),default);
        var review=Assert.Single(await service.ListAsync(c.Id,c.Supplier,"SUPPLIER",default));
        Assert.False(review.AcceptRemaining);Assert.Equal(0,review.PermittedDeliveryKg);
        Assert.False(Assert.Single(await new SupplyContractRepository(db,Config).GetEligibleForBatchAsync(c.Supplier,Today.AddDays(1),default),r=>r.Id==c.Id).CanDeclare);
        Assert.Equal("APPROVED",(await db.SupplyContracts.AsNoTracking().SingleAsync(x=>x.SupplyContractId==c.Id)).ContractStatus);
        Assert.False((await new SupplyContractRepository(db,Config).GetAsync(c.Supplier,"SUPPLIER",c.Id,default)).SupplyObligationComplete);
    }
}
