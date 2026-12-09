using System.Globalization;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SAW.Application.Features.DistributorOrders;
using SAW.Domain.Entities;
using SAW.Infrastructure.AiChat;
using SAW.Infrastructure.Repositories;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.AiChat;

public sealed class AiToolAuthorizationSqlTests(ReceivingSqlFixture fixture) : IClassFixture<ReceivingSqlFixture>
{
    [ReceivingSqlFact]
    public async Task BatchTools_AllowVisibleAndOwnedLots_ButIgnoreAccountIdSuppliedByModel()
    {
        var visible = await fixture.BatchAsync();
        var privateLot = await fixture.BatchAsync();
        var unlisted = await fixture.BatchAsync();
        await using var db = fixture.Context();
        db.Attach(visible);
        // A stock status alone is not enough: this lot is never on sale and nobody ordered it.
        db.Attach(unlisted);
        unlisted.BatchStatus = "IN_STOCK";
        visible.BatchStatus = "IN_STOCK";
        visible.QualityGrade = "A";
        foreach (var batch in new[] { visible, privateLot })
        {
            var inspection = fixture.Inspection(batch.ProductBatchId, "COMPLETED");
            inspection.CompletedAt = inspection.StartedAt.AddMinutes(1);
            inspection.QcResult = "PASS";
            inspection.QualityGrade = "A";
            db.QcInspections.Add(inspection);
        }

        var role = new Role { RoleCode = "DISTRIBUTOR", RoleName = "Distributor", IsActive = true };
        var owner = Buyer(role, "owner");
        var otherBuyer = Buyer(role, "other");
        var order = new PurchaseOrder
        {
            OrderCode = "CHAT-ORDER",
            DeliveryAddress = "Test address"
        };
        owner.PurchaseOrders.Add(order);
        db.Distributors.AddRange(owner, otherBuyer);
        await db.SaveChangesAsync();
        // The fixture creates the totals as regular columns.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ORDER_DETAIL (PurchaseOrderID, CropTypeID, RequestedProductBatchID,
                RequestedQuantity, RequestedWeightKg, Unit, LineSubtotal, LineTotal)
            VALUES ({order.PurchaseOrderId}, {fixture.CropTypeId}, {privateLot.ProductBatchId},
                1, 100, 'lot', 0, 0)
            """);

        var location = new WarehouseLocation { LocationCode = Guid.NewGuid().ToString("N")[..20], ZoneName = "Test storage", LocationStatus = "ACTIVE" };
        db.WarehouseLocations.Add(location);
        await db.SaveChangesAsync();
        // This fixture creates AvailableQuantity as a regular column, so EF cannot omit it on insert.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO INVENTORY (ProductBatchID, WarehouseLocationID, QuantityOnHand, ReservedQuantity, Unit, AvailableQuantity)
            VALUES ({visible.ProductBatchId}, {location.WarehouseLocationId}, 100, 0, 'kg', 100)
            """);
        db.BatchSaleOffers.Add(new BatchSaleOffer { ProductBatchId = visible.ProductBatchId, WholeLotPrice = 1500123m, PricePer100Kg = 1500000m,
            PricingMode = WeightPurchasePolicy.Version, IsPublished = true, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var options = new DbContextOptionsBuilder<SAW.Infrastructure.Persistence.AppDbContext>()
            .UseSqlServer(fixture.ConnectionString, sql => sql.EnableRetryOnFailure()).Options;
        var tools = new AiToolExecutor(db, NullLogger<AiToolExecutor>.Instance, null!,
            new DistributorOrderService(new DistributorOrderRepository(options, new Microsoft.AspNetCore.Http.HttpContextAccessor())));
        foreach (var tool in new[] { "GetBatchSummary", "GetBatchQcReport" })
        {
            var publicResult = await ExecuteAsync(tool, visible.BatchCode, otherBuyer.AccountId);
            publicResult["found"]!.GetValue<bool>().Should().BeTrue(tool);
            publicResult["data"]!["batchCode"]!.GetValue<string>().Should().Be(visible.BatchCode);

            var privateId = privateLot.ProductBatchId.ToString(CultureInfo.InvariantCulture);
            var ownerResult = await ExecuteAsync(tool, privateId, owner.AccountId);
            ownerResult["found"]!.GetValue<bool>().Should().BeTrue(tool);
            ownerResult["data"]!["batchCode"]!.GetValue<string>().Should().Be(privateLot.BatchCode);

            var denied = await ExecuteAsync(tool, privateId, otherBuyer.AccountId);
            denied["found"]!.GetValue<bool>().Should().BeFalse(tool);
            denied.AsObject().ContainsKey("data").Should().BeFalse();

            var unlistedId = unlisted.ProductBatchId.ToString(CultureInfo.InvariantCulture);
            foreach (var account in new[] { owner.AccountId, otherBuyer.AccountId })
            {
                var hidden = await ExecuteAsync(tool, unlistedId, account);
                hidden["found"]!.GetValue<bool>().Should().BeFalse(tool);
                hidden.AsObject().ContainsKey("data").Should().BeFalse();
            }
        }

        async Task<JsonNode> ExecuteAsync(string tool, string batchCode, int accountId)
        {
            var args = new JsonObject { ["batchCode"] = batchCode, ["accountId"] = owner.AccountId };
            return JsonNode.Parse(await tools.ExecuteAsync(tool, args, accountId, default))!;
        }
    }

    private static Distributor Buyer(Role role, string name) => new()
    {
        DistributorCode = name,
        DistributorName = name,
        TaxCode = name, ProfileStatus = "ACTIVE",
        Account = new Account
        {
            Role = role, Username = name, FullName = name, Email = $"{name}@test.invalid",
            PasswordHash = "unused-test-password", AccountStatus = "ACTIVE"
        }
    };
}
