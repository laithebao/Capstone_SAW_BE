using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SAW.Test.Infrastructure.DistributorOrders;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed partial class WeightPurchaseSqlTests
{
    private static string Token(int actor,string role) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        "uc28-test","uc28-test",[new("account_id",actor.ToString()),new(ClaimTypes.NameIdentifier,actor.ToString()),new(ClaimTypes.Role,role)],
        expires:DateTime.UtcNow.AddHours(1),signingCredentials:new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ReceivingSqlFixture.JwtKey)),SecurityAlgorithms.HmacSha256)));

    [DistributorBrowserFact]
    public async Task Browser_weight_selection_checkout_manager_review_customer_response_use_real_API_SQL()
    {
        var lot=await Lot(112.375m);var buyer=await Account("DISTRIBUTOR");var tailBuyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        await using var db=F.Context();var batch=await db.ProductBatches.SingleAsync(b=>b.ProductBatchId==lot.Batch);
        foreach(var customer in await db.Distributors.Where(d=>d.AccountId==buyer||d.AccountId==tailBuyer).ToListAsync()) customer.PhoneNumber="0901234567";
        (await db.Accounts.SingleAsync(a=>a.AccountId==buyer)).PhoneNumber="0919999999";
        await db.SaveChangesAsync();
        using var api=await F.ApiAsync();
        var root=new DirectoryInfo(AppContext.BaseDirectory);while(root!=null&&!Directory.Exists(Path.Combine(root.FullName,"Capstone_SAW_FE")))root=root.Parent;
        Assert.NotNull(root);
        var evidence=Environment.GetEnvironmentVariable("SAW_TEST_EVIDENCE_DIRECTORY")??Path.Combine(Path.GetTempPath(),"SAW_PROCUREMENT_AND_WEIGHT_BROWSER_EVIDENCE");Directory.CreateDirectory(evidence);
        var start=new ProcessStartInfo(Environment.GetEnvironmentVariable("SAW_TEST_NODE")??"node"){WorkingDirectory=Path.Combine(root.FullName,"Capstone_SAW_FE"),UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        start.ArgumentList.Add("tests/weight-purchasing-browser.mjs");
        start.Environment["SAW_TEST_API_URL"]=api.BaseAddress!.ToString();start.Environment["SAW_TEST_EVIDENCE_DIRECTORY"]=evidence;
        start.Environment["SAW_TEST_WEIGHT_CASE"]=JsonSerializer.Serialize(new {batchId=lot.Batch,stockId=lot.Stock,batchCode=batch.BatchCode,
            buyer=new{id=buyer,role="DISTRIBUTOR",token=Token(buyer,"DISTRIBUTOR")},manager=new{id=manager,role="WAREHOUSE_MANAGER",token=Token(manager,"WAREHOUSE_MANAGER")},
            tailBuyer=new{id=tailBuyer,role="DISTRIBUTOR",token=Token(tailBuyer,"DISTRIBUTOR")},
            staff=new{id=F.ActorId,role="OPERATION_STAFF",token=Token(F.ActorId,"OPERATION_STAFF")}});
        using var process=Process.Start(start)!;var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        try{await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromMinutes(7)).Token);}catch{process.Kill(true);throw;}
        var log=await output+await error;await File.WriteAllTextAsync(Path.Combine(evidence,"weight-browser.log"),log);
        Assert.True(process.ExitCode==0,log);
        db.ChangeTracker.Clear();var order=await db.PurchaseOrders.Include(o=>o.OrderDetails).SingleAsync(o=>o.Distributor.AccountId==buyer);
        Assert.Equal("CANCELLED",order.OrderStatus);Assert.Equal(0,order.TotalAmount);
        Assert.Equal("0901234567",order.ContactPhone);
        var line=Assert.Single(order.OrderDetails);Assert.Equal(100,line.OriginalAgreedWeightKg);Assert.Equal(100,line.RequestedWeightKg);Assert.Equal(0,line.ApprovedWeightKg);
        var stock=await db.Inventories.SingleAsync(i=>i.InventoryId==lot.Stock);Assert.Equal(0,stock.ReservedQuantity);Assert.Equal(50,stock.QuantityOnHand);Assert.Equal(50,stock.AvailableQuantity);
        Assert.Equal(900000,await db.WeightOrderAmendments.Where(a=>a.OrderDetailId==line.OrderDetailId&&a.State=="ACCEPTED").Select(a=>a.ProposedLineTotal).SingleAsync());
        Assert.Equal(1,await db.WeightOrderAmendments.CountAsync(a=>a.OrderDetailId==line.OrderDetailId&&a.State=="AUTO_CANCELLED"));
        var tail=await db.PurchaseOrders.Include(o=>o.OrderDetails).SingleAsync(o=>o.Distributor.AccountId==tailBuyer);Assert.Equal("CANCELLED",tail.OrderStatus);Assert.Equal(12.375m,Assert.Single(tail.OrderDetails).OriginalAgreedWeightKg);
    }
}
