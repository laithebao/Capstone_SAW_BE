using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SAW.Test.Infrastructure.DistributorOrders;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;
public sealed partial class WeightPurchaseSqlTests
{
    [DistributorBrowserFact]
    public async Task Browser_reports_400_of_1000_and_confirms_multi_lot_choices_through_real_UI_API_SQL()
    {
        var a=await Lot(1000);var other=await Lot(200);var buyer=await Account("DISTRIBUTOR");var manager=await Account("WAREHOUSE_MANAGER");
        await using var db=F.Context();var firstBatch=await db.ProductBatches.SingleAsync(b=>b.ProductBatchId==a.Batch);var secondBatch=await db.ProductBatches.SingleAsync(b=>b.ProductBatchId==other.Batch);
        firstBatch.ProductName="Scoped first lot";secondBatch.ProductName="Scoped other lot";await db.SaveChangesAsync();
        var request=Request(a.Batch,1000,400);var order=await Orders().CreateAsync(buyer,request with {Lots=[request.Lots[0],Request(other.Batch,200,200).Lots[0]]},default);await Approve(order.Id,manager);
        var lineId=await LineId(order.Id,a.Batch);using var api=await F.ApiAsync();
        var root=new DirectoryInfo(AppContext.BaseDirectory);while(root!=null&&!Directory.Exists(Path.Combine(root.FullName,"Capstone_SAW_FE")))root=root.Parent;Assert.NotNull(root);
        var evidence=Path.Combine(Environment.GetEnvironmentVariable("SAW_TEST_EVIDENCE_DIRECTORY")??Path.GetTempPath(),"order-scope");Directory.CreateDirectory(evidence);
        var start=new ProcessStartInfo(Environment.GetEnvironmentVariable("SAW_TEST_NODE")??"node") { WorkingDirectory=Path.Combine(root.FullName,"Capstone_SAW_FE"),UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8 };
        start.ArgumentList.Add("tests/order-scoped-count-browser.mjs");start.Environment["SAW_TEST_API_URL"]=api.BaseAddress!.ToString();start.Environment["SAW_TEST_EVIDENCE_DIRECTORY"]=evidence;
        start.Environment["SAW_TEST_WEIGHT_CASE"]=JsonSerializer.Serialize(new {orderId=order.Id,lineId,secondName=secondBatch.ProductName,
            buyer=new{id=buyer,role="DISTRIBUTOR",token=Token(buyer,"DISTRIBUTOR")},manager=new{id=manager,role="WAREHOUSE_MANAGER",token=Token(manager,"WAREHOUSE_MANAGER")},staff=new{id=F.ActorId,role="OPERATION_STAFF",token=Token(F.ActorId,"OPERATION_STAFF")} });
        using var process=Process.Start(start)!;var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        try{await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromMinutes(5)).Token);}catch{process.Kill(true);throw;}
        var log=await output+await error;await File.WriteAllTextAsync(Path.Combine(evidence,"browser.log"),log);Assert.True(process.ExitCode==0,log);
        var detail=await Orders().GetAsync(buyer,order.Id,default);Assert.Equal(3700000,detail.TotalAmount);Assert.Single(detail.Lines,l=>l.IsCancelled);
        var parent=await db.StockAdjustments.SingleAsync(x=>x.ScopeOrderDetailId==lineId&&x.ScopeType=="ORDER");Assert.Empty((await Adjustments().GetAsync(parent.StockAdjustmentId,default)).FollowUpIds);
        await IssuePrepared(order.Id);
        Assert.Equal(600,await db.Inventories.Where(i=>i.InventoryId==a.Stock).Select(i=>i.QuantityOnHand).SingleAsync());
        Assert.Equal(0,await db.Inventories.Where(i=>i.InventoryId==a.Stock).Select(i=>i.QuarantinedQuantity).SingleAsync());
        Assert.Equal(200,await db.Inventories.Where(i=>i.InventoryId==other.Stock).Select(i=>i.AvailableQuantity).SingleAsync());
    }
}
