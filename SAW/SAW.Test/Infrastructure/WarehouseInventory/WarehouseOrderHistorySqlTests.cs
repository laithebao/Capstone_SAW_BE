using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SAW.Application.Features.WarehouseInventory;
using SAW.Domain.Entities;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.WarehouseInventory;

public sealed class WarehouseOrderHistorySqlTests : IAsyncLifetime
{
    private readonly ReceivingSqlFixture fixture = new();
    public Task InitializeAsync() => fixture.InitializeAsync();
    public Task DisposeAsync() => fixture.DisposeAsync();

    [ReceivingSqlFact]
    public async Task HistoryIncludesPostIssueStatesAndAllPagesWithoutDeletingOrders()
    {
        await using var db = fixture.Context();
        var buyer = new Distributor { AccountId = fixture.ActorId, DistributorCode = "HISTORY_TEST", DistributorName = "Test buyer", TaxCode = "0123456789" };
        db.Add(buyer); await db.SaveChangesAsync();
        string[] historyStatuses = ["APPROVED", "RESERVED", "PARTIALLY_PICKED", "PICKED", "PREPARED", "PARTIALLY_ISSUED", "ISSUED", "DISPATCHED", "DELIVERED", "PARTIALLY_REFUSED", "DELIVERY_REFUSED", "RETURNED", "REJECTED", "CANCELLED"];
        var created = DateTime.UtcNow.AddDays(-1);
        var orders = historyStatuses.Concat(Enumerable.Repeat("CANCELLED", 25)).Append("PENDING")
            .Select((status, index) => new PurchaseOrder { DistributorId = buyer.DistributorId, OrderCode = $"HISTORY-{index:D3}", OrderStatus = status, DeliveryAddress = "Test address", CreatedAt = created }).ToList();
        db.AddRange(orders); await db.SaveChangesAsync();
        var target = orders.Single(o => o.OrderStatus == "PICKED");
        using var client = await fixture.ApiAsync();
        var token = new JwtSecurityToken("uc28-test", "uc28-test",
            [new Claim("account_id", fixture.ActorId.ToString()), new Claim(ClaimTypes.Role, "WAREHOUSE_MANAGER")],
            expires: DateTime.UtcNow.AddMinutes(20), signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ReceivingSqlFixture.JwtKey)), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        async Task<WarehouseDistributorOrderPage> Page(string status, int page)
        {
            using var response = await client.GetAsync($"/api/warehouse-manager/orders?status={status}&page={page}&pageSize=20");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("data").Deserialize<WarehouseDistributorOrderPage>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }
        var first = await Page("HISTORY", 1); var second = await Page("HISTORY", 2);
        Assert.Equal(39, first.TotalCount); Assert.Equal(20, first.Items.Count); Assert.Equal(19, second.Items.Count);
        var all = first.Items.Concat(second.Items).ToList();
        Assert.Equal(39, all.Select(o => o.Id).Distinct().Count());
        Assert.Equal(historyStatuses.Order(), all.Select(o => o.Status).Distinct().Order());
        Assert.Equal(orders.Where(o => o.OrderStatus != "PENDING").OrderByDescending(o => o.PurchaseOrderId).Select(o => o.PurchaseOrderId), all.Select(o => o.Id));
        Assert.Single((await Page("PENDING", 1)).Items);
        foreach (var next in new[] { "ISSUED", "DELIVERED", "PARTIALLY_REFUSED" })
        {
            await db.PurchaseOrders.Where(o => o.PurchaseOrderId == target.PurchaseOrderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.OrderStatus, next));
            var updated = (await Page("HISTORY", 1)).Items.Concat((await Page("HISTORY", 2)).Items);
            Assert.Equal(next, Assert.Single(updated, o => o.Id == target.PurchaseOrderId).Status);
        }
        Assert.Equal(40, await db.PurchaseOrders.CountAsync());
        using var detail = await client.GetAsync($"/api/warehouse-manager/orders/{target.PurchaseOrderId}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
    }
}
