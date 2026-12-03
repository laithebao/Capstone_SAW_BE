using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;
using SAW.Test.Infrastructure.ProductBatches;
using SAW.Test.Infrastructure.GoodsReceipts;

namespace SAW.Test.Infrastructure.WarehouseInventory;

public sealed class WarehouseCapacityPolicySqlTests : IAsyncLifetime
{
    private readonly GoodsReceiptSqlFixture schema = new();
    private ReceivingSqlFixture fixture => schema.Database;
    public Task InitializeAsync() => schema.InitializeAsync();
    public Task DisposeAsync() => schema.DisposeAsync();

    private async Task<WarehouseLocation> SeedAsync(decimal total, decimal locationCapacity, decimal stored = 0)
    {
        await using var db = fixture.Context();
        if (!await db.WarehouseSettings.AnyAsync())
            db.WarehouseSettings.Add(new() { WarehouseSettingId = 1, WarehouseName = "Capacity policy test", MaxCapacityKg = total });
        var location = new WarehouseLocation { LocationCode = Guid.NewGuid().ToString("N"), ZoneName = "Test location", LocationStatus = "ACTIVE", MaxWeightKg = locationCapacity };
        db.Add(location); await db.SaveChangesAsync();
        if (stored > 0)
        {
            var batch = await fixture.BatchAsync();
            db.Inventories.Add(new() { ProductBatchId = batch.ProductBatchId, WarehouseLocationId = location.WarehouseLocationId, Unit = "kg", QuantityOnHand = stored });
            await db.SaveChangesAsync();
        }
        return location;
    }

    private async Task<HttpClient> ClientAsync(string role)
    {
        var client = await fixture.ApiAsync();
        var token = new JwtSecurityToken("uc28-test", "uc28-test",
            [new Claim("account_id", fixture.ActorId.ToString()), new Claim(ClaimTypes.Role, role)],
            expires: DateTime.UtcNow.AddMinutes(20), signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ReceivingSqlFixture.JwtKey)), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        return client;
    }

    [ReceivingSqlFact]
    public async Task BothRolesRejectTotalBelowAllocatedCapacityAndAllowEqualityOrHeadroom()
    {
        await SeedAsync(100000, 20000, 100); await SeedAsync(100000, 30000);
        foreach (var role in new[] { "ADMINISTRATOR", "WAREHOUSE_MANAGER" })
        {
            using var client = await ClientAsync(role);
            using var invalid = await client.PutAsJsonAsync("/api/warehouse-settings/capacity", new { maxCapacityKg = 49999 });
            Assert.Equal(HttpStatusCode.Conflict, invalid.StatusCode);
            foreach (var amount in new[] { 50000, 100000 })
            {
                using var valid = await client.PutAsJsonAsync("/api/warehouse-settings/capacity", new { maxCapacityKg = amount });
                Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
            }
        }
    }

    [ReceivingSqlFact]
    public async Task BothRolesCannotShrinkOccupiedLocationOrOverallocateAnotherLocation()
    {
        var first = await SeedAsync(1000, 500, 100); await SeedAsync(1000, 300);
        foreach (var role in new[] { "ADMINISTRATOR", "WAREHOUSE_MANAGER" })
        {
            using var client = await ClientAsync(role);
            foreach (var invalidAmount in new[] { 10, 701 })
            {
                using var rejected = await client.PutAsJsonAsync($"/api/warehouse-locations/{first.WarehouseLocationId}",
                    new { code = first.LocationCode, name = first.ZoneName, maxWeightKg = invalidAmount });
                Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            }
            using var accepted = await client.PutAsJsonAsync($"/api/warehouse-locations/{first.WarehouseLocationId}",
                new { code = first.LocationCode, name = first.ZoneName, maxWeightKg = 700 });
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }
        await using var db = fixture.Context();
        Assert.Equal(100m, await db.Inventories.SumAsync(x => x.QuantityOnHand));
        Assert.Equal(1000m, await db.WarehouseLocations.SumAsync(x => x.MaxWeightKg));
    }

    [ReceivingSqlFact]
    public async Task CreatingTooLargeLocationIsRejectedAndDeletingEmptyLocationFreesAllocation()
    {
        var empty = await SeedAsync(1000, 1000);
        using var client = await ClientAsync("ADMINISTRATOR");
        using var invalid = await client.PostAsJsonAsync("/api/warehouse-locations", new { code = "NEW_TEST", name = "New location", maxWeightKg = 1 });
        Assert.Equal(HttpStatusCode.Conflict, invalid.StatusCode);
        using var removed = await client.DeleteAsync($"/api/warehouse-locations/{empty.WarehouseLocationId}");
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        using var valid = await client.PostAsJsonAsync("/api/warehouse-locations", new { code = "NEW_TEST", name = "New location", maxWeightKg = 1000 });
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        await using var db = fixture.Context();
        Assert.Equal("INACTIVE", (await db.WarehouseLocations.FindAsync(empty.WarehouseLocationId))!.LocationStatus);
        Assert.Equal(1000m, (await WarehouseCapacityGuard.AllocationAsync(db, null, default)).Allocated);
    }

    [ReceivingSqlFact]
    public async Task ConcurrentLocationCreationCannotOverallocateTheSameWarehouse()
    {
        await using (var db = fixture.Context())
        {
            db.WarehouseSettings.Add(new() { WarehouseSettingId = 1, WarehouseName = "Concurrency test", MaxCapacityKg = 1000 });
            await db.SaveChangesAsync();
        }
        using var admin = await ClientAsync("ADMINISTRATOR");
        using var manager = await ClientAsync("WAREHOUSE_MANAGER");
        var responses = await Task.WhenAll(
            admin.PostAsJsonAsync("/api/warehouse-locations", new { code = "RACE_ADMIN", name = "Admin location", maxWeightKg = 600 }),
            manager.PostAsJsonAsync("/api/warehouse-locations", new { code = "RACE_MANAGER", name = "Manager location", maxWeightKg = 600 }));
        try
        {
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
            await using var db = fixture.Context();
            Assert.Equal(600m, (await WarehouseCapacityGuard.AllocationAsync(db, null, default)).Allocated);
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [ReceivingSqlFact]
    public async Task MultipleUnconfiguredLegacyLocationsCanBeRepairedOneAtATime()
    {
        var first = await SeedAsync(1000, 400); var second = await SeedAsync(1000, 600);
        await using (var db = fixture.Context())
            await db.WarehouseLocations.ExecuteUpdateAsync(s => s.SetProperty(x => x.MaxWeightKg, (decimal?)null));
        using var client = await ClientAsync("ADMINISTRATOR");
        using var total = await client.PutAsJsonAsync("/api/warehouse-settings/capacity", new { maxCapacityKg = 1000 });
        Assert.Equal(HttpStatusCode.Conflict, total.StatusCode);
        foreach (var (location, capacity) in new[] { (first, 400), (second, 600) })
        {
            using var updated = await client.PutAsJsonAsync($"/api/warehouse-locations/{location.WarehouseLocationId}",
                new { code = location.LocationCode, name = location.ZoneName, maxWeightKg = capacity });
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        }
        await using var after = fixture.Context();
        var allocation = await WarehouseCapacityGuard.AllocationAsync(after, null, default);
        Assert.False(allocation.HasUnconfigured); Assert.Equal(1000m, allocation.Allocated);
    }
}
