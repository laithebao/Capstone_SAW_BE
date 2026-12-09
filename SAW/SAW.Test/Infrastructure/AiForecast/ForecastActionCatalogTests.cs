using FluentAssertions;
using SAW.Infrastructure.AiForecast;
using Xunit;

namespace SAW.Test.Infrastructure.AiForecast;

public sealed class ForecastActionCatalogTests
{
    private static readonly string[] SawRoles =
        ["ADMINISTRATOR", "WAREHOUSE_MANAGER", "QC_STAFF", "OPERATION_STAFF", "SUPPLIER", "DISTRIBUTOR"];

    [Fact]
    public void EveryActionHasUniqueCodeAndARealSawRoleThatMayBeAssignedToAi()
    {
        ForecastActionCatalog.All.Select(a => a.Code).Should().OnlyHaveUniqueItems();
        ForecastActionCatalog.All.Should().OnlyContain(a => SawRoles.Contains(a.OwnerRole));
        ForecastActionCatalog.All.Should().OnlyContain(a => ForecastActionPolicy.OwnerRoles.Contains(a.OwnerRole));
        ForecastActionPolicy.OwnerRoles.Should().NotContain("OPERATION");
    }

    [Theory]
    [InlineData("RECORD_ENV_LOG", "QC_STAFF")]
    [InlineData("CREATE_STOCK_COUNT", "OPERATION_STAFF")]
    [InlineData("CREATE_DISPOSAL_REQUEST", "OPERATION_STAFF")]
    [InlineData("REVIEW_STOCK_ADJUSTMENT", "WAREHOUSE_MANAGER")]
    [InlineData("REVIEW_SALE_OFFER", "WAREHOUSE_MANAGER")]
    [InlineData("REVIEW_CROP_STANDARD", "ADMINISTRATOR")]
    public void ActionRolesMatchTheControllerPermissionsInSaw(string code, string role) =>
        ForecastActionCatalog.Find(code)!.OwnerRole.Should().Be(role);

    [Fact]
    public void Find_IsExactAndRejectsUnknownCodes()
    {
        ForecastActionCatalog.Find("record_env_log").Should().BeNull();
        ForecastActionCatalog.Find(" RECORD_ENV_LOG ").Should().NotBeNull();
        ForecastActionCatalog.Find(null).Should().BeNull();
        ForecastActionCatalog.Find("TRANSFER_LOT").Should().BeNull();
    }

    [Fact]
    public void ExpiredLotBlockedActionsAreExactlyThoseThatNeedAnUnexpiredLot()
    {
        ForecastActionCatalog.All.Where(a => a.NeedsNotExpired).Select(a => a.Code).Should()
            .BeEquivalentTo("REVIEW_SALE_OFFER", "APPROVE_PENDING_ORDERS", "PICK_AND_ISSUE_ORDERS");
    }

    [Fact]
    public void WorkflowKnowledgeFileDescribesAllRolesAndEveryCatalogAction()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "KnowledgeBase", "knowledge", "saw-system-workflows.md");
        File.Exists(path).Should().BeTrue("the workflow knowledge file must ship with the app");
        var text = File.ReadAllText(path);

        foreach (var role in SawRoles)
            text.Should().Contain(role);
        foreach (var action in ForecastActionCatalog.All)
            text.Should().Contain(action.OwnerRole);
        text.Should().Contain("DISPOSAL").And.Contain("COUNT").And.Contain("DISPOSED").And.Contain("hết hạn");
    }
}
