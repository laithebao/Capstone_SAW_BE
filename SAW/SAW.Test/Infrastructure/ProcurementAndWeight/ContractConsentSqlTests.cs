using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SAW.Application.Exceptions;
using SAW.Application.Features.SupplyContracts;
using SAW.Application.Repositories;
using SAW.Domain.Entities;
using SAW.Infrastructure.Contracts;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;
using SAW.Test.Infrastructure.StockAdjustments;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class ContractConsentSqlTests(StockAdjustmentSqlFixture fixture) : IClassFixture<StockAdjustmentSqlFixture>
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Current;
    }
    private static readonly IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["SupplyContracts:Otp:HmacSecret"] = Convert.ToBase64String(new byte[32].Select((_,i) => (byte)(i+1)).ToArray()),
        ["SupplyContracts:Buyer:Name"] = "ISOLATED TEST BUYER", ["SupplyContracts:Buyer:TaxCode"] = "TEST-ONLY",
        ["SupplyContracts:Buyer:Address"] = "Isolated fixture", ["SupplyContracts:Buyer:Representative"] = "Test representative",
        ["SupplyContracts:Buyer:Contact"] = "0000000000",
        ["SupplyContracts:Buyer:InformationConfirmed"] = "true"
    }).Build();

    private async Task<(long Id, int Manager, int Supplier, string Hash)> ArrangeAsync()
    {
        await using var db = fixture.Database.Context();
        var suffix = Guid.NewGuid().ToString("N");
        async Task<Account> AccountAsync(string roleCode)
        {
            var role = await db.Roles.SingleOrDefaultAsync(r => r.RoleCode == roleCode);
            if (role is null) { role = new Role { RoleCode = roleCode, RoleName = roleCode, IsActive = true }; db.Roles.Add(role); await db.SaveChangesAsync(); }
            var a = new Account { RoleId = role.RoleId, FullName = "Fixture " + roleCode, Username = roleCode + suffix, Email = roleCode.ToLowerInvariant()+suffix+"@test.invalid", PasswordHash = "test-only", AccountStatus = "ACTIVE" };
            db.Accounts.Add(a); await db.SaveChangesAsync();
            db.EmailVerificationTokens.Add(new EmailVerificationToken { AccountId = a.AccountId, EmailSnapshot = a.Email, TokenHash = suffix + roleCode, CreatedAt = DateTime.UtcNow.AddMinutes(-1), UsedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(1) });
            await db.SaveChangesAsync(); return a;
        }
        var manager = await AccountAsync("WAREHOUSE_MANAGER"); var account = await AccountAsync("SUPPLIER");
        var supplier = new Supplier { AccountId = account.AccountId, SupplierCode = "TEST-"+suffix[..8], SupplierName = "Isolated test supplier", TaxCode = suffix,
            Address = "Fixture", ContactPerson = "Fixture contact", LegalRepresentative = "Fixture representative", Email = account.Email, PhoneNumber = "0901234567" };
        db.Suppliers.Add(supplier); await db.SaveChangesAsync();
        db.SupplierCropTypes.Add(new SupplierCropType { SupplierId = supplier.SupplierId, CropTypeId = fixture.Database.CropTypeId, IsActive = true }); await db.SaveChangesAsync();
        var start = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
        var terms = new ProcurementTerms(start.AddMonths(3), start.AddMonths(3).AddDays(1), "Fixture QC", "Fixture method", "Fixture deadline", "Fixture warehouse", "Fixture transport", "Fixture packaging", "Fixture delegate", "Fixture authority", "Fixture representative", "Fixture authority", SevereShortfallThresholdPercent: 50);
        var result = await new SupplyContractRepository(db, Config).CreateAsync(manager.AccountId,
            new(supplier.SupplierId, fixture.Database.CropTypeId, 100, "ONCE", 10000, start, start.AddYears(2), null) { Procurement = terms }, default);
        return (result.Id, manager.AccountId, account.AccountId, result.DocumentHash!);
    }

    private sealed class Mail : IEmailSender
    {
        public string Code { get; private set; } = "";
        public string Recipient { get; private set; } = "";
        public bool Fail { get; init; }
        public Task SendBusinessAsync(string email, string subject, string body, string messageId, CancellationToken ct)
        {
            Recipient = email;
            if (Fail) throw new InvalidOperationException("Fixture SMTP failure");
            Code = Regex.Match(body, @"Mã xác nhận của bạn: (\d{6})").Groups[1].Value;
            return Task.CompletedTask;
        }
        public Task SendEmailVerificationAsync(string email, string token, CancellationToken ct) => throw new NotSupportedException();
        public Task SendPasswordResetAsync(string email, string token, CancellationToken ct) => throw new NotSupportedException();
    }

    [ReceivingSqlFact]
    public async Task Both_parties_confirm_same_immutable_revision_and_old_endpoint_cannot_bypass()
    {
        var c = await ArrangeAsync(); await using var db = fixture.Database.Context(); var mail = new Mail();
        var consent = new ContractConsentService(db, Config, mail); var contracts = new SupplyContractRepository(db, Config);
        Assert.Equal("PENDING_WAREHOUSE", (await contracts.GetAsync(c.Manager,"WAREHOUSE_MANAGER",c.Id,default)).Status);
        await Assert.ThrowsAsync<NotFoundException>(() => contracts.GetAsync(c.Supplier,"SUPPLIER",c.Id,default));
        var buyer = await consent.SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,c.Hash),default);
        Assert.DoesNotContain(mail.Code, (await db.ContractOtpChallenges.AsNoTracking().SingleAsync(x=>x.Id==buyer.ChallengeId)).OtpHmac);
        await consent.VerifyAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(buyer.ChallengeId,mail.Code,true,c.Hash),default);
        await Assert.ThrowsAsync<ConflictException>(() => contracts.ConfirmBySupplierAsync(c.Supplier,c.Id,default));
        var seller = await consent.SendAsync(c.Id,c.Supplier,"SUPPLIER",new(true,c.Hash),default);
        await consent.VerifyAsync(c.Id,c.Supplier,"SUPPLIER",new(seller.ChallengeId,mail.Code,true,c.Hash),default);
        var detail = await contracts.GetAsync(c.Manager,"WAREHOUSE_MANAGER",c.Id,default);
        Assert.Equal("PENDING_ADMIN",detail.Status); Assert.Equal(2,detail.Confirmations.Count); Assert.All(detail.Confirmations,x=>Assert.Equal(c.Hash,x.ContentHash));
        Assert.Equal(c.Hash,detail.DocumentHash); Assert.False(detail.SupplyObligationComplete);
        await Assert.ThrowsAsync<ConflictException>(() => consent.VerifyAsync(c.Id,c.Supplier,"SUPPLIER",new(seller.ChallengeId,mail.Code,true,c.Hash),default));
        var revision = await db.SupplyContractRevisions.SingleAsync(r=>r.SupplyContractId==c.Id);
        revision.Content = "tamper"; await Assert.ThrowsAsync<DbUpdateException>(()=>db.SaveChangesAsync());
    }

    [ReceivingSqlFact]
    public async Task Wrong_codes_commit_attempt_limit_and_SMTP_failure_never_confirms()
    {
        var c = await ArrangeAsync(); await using var db = fixture.Database.Context(); var mail = new Mail();
        var consent = new ContractConsentService(db,Config,mail);
        var sent = await consent.SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,c.Hash),default);
        var wrong = mail.Code == "000000" ? "111111" : "000000";
        for(var i=0;i<5;i++) await Assert.ThrowsAsync<BadRequestException>(()=>consent.VerifyAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(sent.ChallengeId,wrong,true,c.Hash),default));
        await Assert.ThrowsAsync<ConflictException>(()=>consent.VerifyAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(sent.ChallengeId,mail.Code,true,c.Hash),default));
        Assert.Equal(5,(await db.ContractOtpChallenges.AsNoTracking().SingleAsync(x=>x.Id==sent.ChallengeId)).FailedAttempts);
        Assert.False(await db.ContractConfirmations.AnyAsync(x=>x.SupplyContractId==c.Id));
        var second = await ArrangeAsync(); await using var failureDb=fixture.Database.Context();
        await Assert.ThrowsAsync<ConflictException>(()=>new ContractConsentService(failureDb,Config,new Mail {Fail=true}).SendAsync(second.Id,second.Manager,"WAREHOUSE_MANAGER",new(true,second.Hash),default));
        Assert.True(await failureDb.ContractOtpChallenges.AnyAsync(x=>x.SupplyContractId==second.Id&&x.InvalidatedAt!=null&&x.DeliveredAt==null));
        Assert.Equal("PENDING_WAREHOUSE",(await failureDb.SupplyContracts.AsNoTracking().SingleAsync(x=>x.SupplyContractId==second.Id)).ContractStatus);
    }

    [ReceivingSqlFact]
    public async Task Resend_invalidates_old_code_and_expiry_cannot_be_bypassed_by_correct_digits()
    {
        var c=await ArrangeAsync();await using var db=fixture.Database.Context();var clock=new Clock();var mail=new Mail();
        var service=new ContractConsentService(db,Config,mail,clock);
        var first=await service.SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,c.Hash),default);var original=mail.Code;
        await Assert.ThrowsAsync<ConflictException>(()=>service.SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,c.Hash),default));
        clock.Current=clock.Current.AddSeconds(61);var second=await service.SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,c.Hash),default);
        await Assert.ThrowsAsync<ConflictException>(()=>service.VerifyAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(first.ChallengeId,original,true,c.Hash),default));
        clock.Current=clock.Current.AddMinutes(5);
        await Assert.ThrowsAsync<ConflictException>(()=>service.VerifyAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(second.ChallengeId,mail.Code,true,c.Hash),default));
        Assert.False(await db.ContractConfirmations.AnyAsync(x=>x.SupplyContractId==c.Id));
    }

    [ReceivingSqlFact]
    public async Task Email_change_revoked_account_and_other_actor_cannot_reuse_verification_or_challenge()
    {
        var c=await ArrangeAsync();await using var db=fixture.Database.Context();var mail=new Mail();var service=new ContractConsentService(db,Config,mail);
        await Assert.ThrowsAsync<NotFoundException>(()=>service.SendAsync(c.Id,c.Supplier,"WAREHOUSE_MANAGER",new(true,c.Hash),default));
        var sent=await service.SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,c.Hash),default);
        var changedEmail="changed"+Guid.NewGuid().ToString("N")+"@test.invalid";
        await db.Accounts.Where(a=>a.AccountId==c.Manager).ExecuteUpdateAsync(u=>u.SetProperty(a=>a.Email,changedEmail));
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.VerifyAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(sent.ChallengeId,mail.Code,true,c.Hash),default));
        await Assert.ThrowsAsync<ForbiddenException>(()=>service.SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,c.Hash),default));
        Assert.Empty(await db.ContractConfirmations.Where(x=>x.SupplyContractId==c.Id).ToListAsync());
    }

    [ReceivingSqlFact]
    public async Task Concurrent_verification_creates_one_confirmation_and_admin_cannot_approve_before_both_parties()
    {
        var c=await ArrangeAsync();await using var db=fixture.Database.Context();var mail=new Mail();
        var sent=await new ContractConsentService(db,Config,mail).SendAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(true,c.Hash),default);
        async Task<bool> Verify(){await using var context=fixture.Database.Context();try{await new ContractConsentService(context,Config,mail).VerifyAsync(c.Id,c.Manager,"WAREHOUSE_MANAGER",new(sent.ChallengeId,mail.Code,true,c.Hash),default);return true;}catch(ConflictException){return false;}}
        var results=await Task.WhenAll(Verify(),Verify());Assert.Single(results,x=>x);
        Assert.Single(await db.ContractConfirmations.Where(x=>x.SupplyContractId==c.Id).ToListAsync());
        var adminRole=await db.Roles.SingleOrDefaultAsync(r=>r.RoleCode=="ADMINISTRATOR");
        if(adminRole==null){adminRole=new SAW.Domain.Entities.Role{RoleCode="ADMINISTRATOR",RoleName="Fixture admin",IsActive=true};db.Roles.Add(adminRole);await db.SaveChangesAsync();}
        var key=Guid.NewGuid().ToString("N");var admin=new Account{RoleId=adminRole.RoleId,Username=key,Email=key+"@test.invalid",FullName="Isolated admin",PasswordHash="test-only",AccountStatus="ACTIVE"};db.Accounts.Add(admin);await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ConflictException>(()=>new SupplyContractRepository(db,Config).ApproveByAdminAsync(admin.AccountId,c.Id,default));
    }
}
