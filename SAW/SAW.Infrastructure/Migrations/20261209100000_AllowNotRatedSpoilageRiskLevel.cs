using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.Migrations;

/// <summary>
/// AI phân tích lô có nguy cơ hao hụt không còn phân mức rủi ro. Mỗi lô đã xét vẫn được lưu một dòng
/// với RiskLevel = NOT_RATED, nên nới CHECK constraint để chấp nhận giá trị này.
/// </summary>
[DbContext(typeof(AppDbContext))]
[Migration("20261209100000_AllowNotRatedSpoilageRiskLevel")]
public sealed class AllowNotRatedSpoilageRiskLevel : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        ReplaceRiskLevelCheck(migrationBuilder, "N'LOW', N'MEDIUM', N'HIGH', N'CRITICAL', N'NOT_RATED'");

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Dòng NOT_RATED không có mức rủi ro để quy đổi ngược nên phải xóa trước khi khôi phục ràng buộc cũ.
        migrationBuilder.Sql("DELETE FROM dbo.AI_RISK_FORECAST WHERE RiskLevel = N'NOT_RATED';");
        ReplaceRiskLevelCheck(migrationBuilder, "N'LOW', N'MEDIUM', N'HIGH', N'CRITICAL'");
    }

    private static void ReplaceRiskLevelCheck(MigrationBuilder migrationBuilder, string allowedValues) =>
        migrationBuilder.Sql($"""
            IF OBJECT_ID(N'dbo.CK_AI_RISK_FORECAST_RiskLevel', N'C') IS NOT NULL
                ALTER TABLE dbo.AI_RISK_FORECAST DROP CONSTRAINT CK_AI_RISK_FORECAST_RiskLevel;

            ALTER TABLE dbo.AI_RISK_FORECAST
                ADD CONSTRAINT CK_AI_RISK_FORECAST_RiskLevel CHECK (RiskLevel IN ({allowedValues}));
            """);
}
