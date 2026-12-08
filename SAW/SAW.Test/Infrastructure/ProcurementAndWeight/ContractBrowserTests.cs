using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using SAW.Domain.Entities;
using SAW.Infrastructure.QrCodes;
using SAW.Test.Infrastructure.DistributorOrders;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class ContractConsentSqlTests
{
    private static string BrowserToken(int id,string role)=>new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("uc28-test","uc28-test",
        [new("account_id",id.ToString()),new(ClaimTypes.NameIdentifier,id.ToString()),new(ClaimTypes.Role,role)],expires:DateTime.UtcNow.AddHours(1),
        signingCredentials:new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ReceivingSqlFixture.JwtKey)),SecurityAlgorithms.HmacSha256)));

    [DistributorBrowserFact]
    public async Task Browser_two_party_real_SMTP_OTP_admin_approval_crop_evidence_and_review_use_real_API_SQL()
    {
        var c=await ArrangeAsync();var f=fixture.Database;
        await using var db=f.Context();var adminRole=await db.Roles.SingleOrDefaultAsync(r=>r.RoleCode=="ADMINISTRATOR")??new Role{RoleCode="ADMINISTRATOR",RoleName="Isolated admin",IsActive=true};
        var key=Guid.NewGuid().ToString("N");var admin=new Account{Role=adminRole,Username=key,Email=key+"@test.invalid",FullName="Isolated browser admin",PasswordHash="test-only",AccountStatus="ACTIVE"};db.Accounts.Add(admin);await db.SaveChangesAsync();
        var manager=await db.Accounts.SingleAsync(a=>a.AccountId==c.Manager);var supplier=await db.Accounts.SingleAsync(a=>a.AccountId==c.Supplier);
        var contract=await db.SupplyContracts.SingleAsync(x=>x.SupplyContractId==c.Id);
        var supplierCode=await db.Suppliers.Where(s=>s.AccountId==c.Supplier).Select(s=>s.SupplierCode).SingleAsync();
        await using var smtp=new LoopbackSmtp();
        foreach(var item in Config.AsEnumerable().Where(p=>p.Value!=null))f.ApiEnvironmentOverrides[item.Key.Replace(":","__")]=item.Value!;
        f.ApiEnvironmentOverrides["Email__DeliveryMode"]="Smtp";f.ApiEnvironmentOverrides["Smtp__Host"]="127.0.0.1";f.ApiEnvironmentOverrides["Smtp__Port"]=smtp.Port.ToString();f.ApiEnvironmentOverrides["Smtp__EnableSsl"]="false";
        f.ApiEnvironmentOverrides["Smtp__Username"]="";f.ApiEnvironmentOverrides["Smtp__Password"]="";f.ApiEnvironmentOverrides["Smtp__FromEmail"]="fixture@test.invalid";
        f.ApiEnvironmentOverrides["Smtp__EmailVerificationUrl"]="http://127.0.0.1/verify-email";
        using var api=await f.ApiAsync();var root=new DirectoryInfo(AppContext.BaseDirectory);while(root!=null&&!Directory.Exists(Path.Combine(root.FullName,"Capstone_SAW_FE")))root=root.Parent;Assert.NotNull(root);
        var inputs=Path.Combine(f.SupplierStoragePath,"BrowserInputs");Directory.CreateDirectory(inputs);
        var first=Path.Combine(inputs,"weather-evidence.png");var second=Path.Combine(inputs,"field-evidence.png");await File.WriteAllBytesAsync(first,new PngQrCodeRenderer().RenderPng("Isolated weather evidence"));await File.WriteAllBytesAsync(second,new PngQrCodeRenderer().RenderPng("Isolated field evidence"));
        var evidence=Environment.GetEnvironmentVariable("SAW_TEST_EVIDENCE_DIRECTORY")??Path.Combine(Path.GetTempPath(),"SAW_PROCUREMENT_AND_WEIGHT_CONTRACT_BROWSER_EVIDENCE");Directory.CreateDirectory(evidence);
        var start=new ProcessStartInfo(Environment.GetEnvironmentVariable("SAW_TEST_NODE")??"node"){WorkingDirectory=Path.Combine(root.FullName,"Capstone_SAW_FE"),UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        start.ArgumentList.Add("tests/procurement-contract-browser.mjs");start.Environment["SAW_TEST_API_URL"]=api.BaseAddress!.ToString();start.Environment["SAW_TEST_EVIDENCE_DIRECTORY"]=evidence;
        start.Environment["SAW_TEST_CONTRACT_CASE"]=JsonSerializer.Serialize(new{contractId=c.Id,contractCode=contract.ContractCode,supplierCode,expectedHash=c.Hash,files=new[]{first,second},
            startDate=contract.StartDate.ToString("yyyy-MM-dd"),endDate=contract.EndDate.ToString("yyyy-MM-dd"),
            expectedHarvestDate=contract.ExpectedHarvestDate!.Value.ToString("yyyy-MM-dd"),expectedDeliveryDate=contract.ExpectedDeliveryDate!.Value.ToString("yyyy-MM-dd"),
            manager=new{id=c.Manager,email=manager.Email,role="WAREHOUSE_MANAGER",token=BrowserToken(c.Manager,"WAREHOUSE_MANAGER")},
            supplier=new{id=c.Supplier,email=supplier.Email,role="SUPPLIER",token=BrowserToken(c.Supplier,"SUPPLIER")},
            admin=new{id=admin.AccountId,email=admin.Email,role="ADMINISTRATOR",token=BrowserToken(admin.AccountId,"ADMINISTRATOR")}});
        using var process=Process.Start(start)!;var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();var codes=new List<string>();var bridge=new object();
        smtp.Received=(email,body)=>{var match=Regex.Match(body,@"Mã xác nhận của bạn: (\d{6})");if(!match.Success)return;lock(bridge){codes.Add(match.Groups[1].Value);if(!process.HasExited){process.StandardInput.WriteLine(JsonSerializer.Serialize(new{email,code=match.Groups[1].Value}));process.StandardInput.Flush();}}};
        try{await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromMinutes(8)).Token);}catch{process.Kill(true);throw;}
        smtp.Received=null;var log=await output+await error;
        Assert.False(codes.Any(code=>log.Contains(code,StringComparison.Ordinal)),"Verification codes must never be written to browser evidence logs.");
        await File.WriteAllTextAsync(Path.Combine(evidence,"contract-browser.log"),log);Assert.True(process.ExitCode==0,log);
        using var proof=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(evidence,"contract-browser.json")));var testedId=proof.RootElement.GetProperty("contractId").GetInt64();Assert.NotEqual(c.Id,testedId);
        db.ChangeTracker.Clear();var tested=await db.SupplyContracts.SingleAsync(x=>x.SupplyContractId==testedId);Assert.Equal(c.Manager,tested.WarehouseManagerAccountId);Assert.Equal("APPROVED",tested.ContractStatus);
        var hash=proof.RootElement.GetProperty("expectedHash").GetString();Assert.Equal(hash,(await db.SupplyContractRevisions.SingleAsync(r=>r.SupplyContractId==testedId)).ContentHash);
        var confirmations=await db.ContractConfirmations.Where(x=>x.SupplyContractId==testedId).ToListAsync();Assert.Equal(2,confirmations.Count);Assert.All(confirmations,x=>Assert.Equal(hash,x.ContentHash));
        var reports=await db.ContractIssueRequests.Include(r=>r.Evidence).Where(r=>r.SupplyContractId==testedId).OrderBy(r=>r.Id).ToListAsync();Assert.Equal(2,reports.Count);
        Assert.Equal("REJECTED",reports[0].State);Assert.False(reports[0].WaiveShortfall);Assert.False(reports[0].AcceptRemaining);
        var report=reports[1];Assert.Equal(reports[0].Id,report.PreviousRequestId);Assert.Equal("APPROVED",report.State);Assert.True(report.WaiveShortfall);Assert.True(report.AcceptRemaining);Assert.Equal(52,report.WaivedQuantityKg);Assert.Equal(48,report.PermittedDeliveryKg);Assert.Equal(2,report.Evidence.Count);
        Assert.False(await db.ProductBatches.AnyAsync(b=>b.SupplyContractId==testedId));
        Assert.False(await db.GoodsReceipts.AnyAsync(r=>r.ProductBatch.SupplyContractId==testedId));
    }
}
