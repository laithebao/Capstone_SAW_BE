using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SAW.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OrderLineLossAndScopedCounting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "FollowUpOfAdjustmentId",
                table: "STOCK_ADJUSTMENT",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ScopeOrderDetailId",
                table: "STOCK_ADJUSTMENT",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScopeType",
                table: "STOCK_ADJUSTMENT",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "BATCH");

            migrationBuilder.AddColumn<int>(
                name: "AdjustmentVersion",
                table: "PURCHASE_ORDER",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ConfirmedAdjustmentVersion",
                table: "PURCHASE_ORDER",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "CancellationReason",
                table: "ORDER_DETAIL",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CancelledAt",
                table: "ORDER_DETAIL",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsCancelled",
                table: "ORDER_DETAIL",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "QuarantinedQuantity",
                table: "INVENTORY",
                type: "decimal(18,3)",
                precision: 18,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateIndex(
                name: "IX_STOCK_ADJUSTMENT_FollowUpOfAdjustmentId",
                table: "STOCK_ADJUSTMENT",
                column: "FollowUpOfAdjustmentId");

            migrationBuilder.CreateIndex(
                name: "IX_STOCK_ADJUSTMENT_ScopeOrderDetailId",
                table: "STOCK_ADJUSTMENT",
                column: "ScopeOrderDetailId");

            migrationBuilder.AddForeignKey(
                name: "FK_STOCK_ADJUSTMENT_ORDER_DETAIL_ScopeOrderDetailId",
                table: "STOCK_ADJUSTMENT",
                column: "ScopeOrderDetailId",
                principalTable: "ORDER_DETAIL",
                principalColumn: "OrderDetailID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_STOCK_ADJUSTMENT_STOCK_ADJUSTMENT_FollowUpOfAdjustmentId",
                table: "STOCK_ADJUSTMENT",
                column: "FollowUpOfAdjustmentId",
                principalTable: "STOCK_ADJUSTMENT",
                principalColumn: "StockAdjustmentID",
                onDelete: ReferentialAction.Restrict);
            foreach (var command in OrderStockScopeSql.Commands) migrationBuilder.Sql(command);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS(SELECT 1 FROM STOCK_ADJUSTMENT WHERE ScopeType<>'BATCH') OR EXISTS(SELECT 1 FROM ORDER_DETAIL WHERE IsCancelled=1)
                    OR EXISTS(SELECT 1 FROM INVENTORY WHERE QuarantinedQuantity<>0) OR EXISTS(SELECT 1 FROM PURCHASE_ORDER WHERE AdjustmentVersion<>0)
                    THROW 50519,'Scoped counts or line decisions exist; export and reconcile evidence before rollback.',1;
                DROP TRIGGER IF EXISTS dbo.TR_STOCK_ADJUSTMENT_SCOPE_IMMUTABLE;
                DROP TRIGGER IF EXISTS dbo.TR_CANCELLED_LINE_RESERVATION_GUARD;
                DROP TRIGGER IF EXISTS dbo.TR_ORDER_ADJUSTMENT_ISSUE_GUARD;
                DROP TRIGGER IF EXISTS dbo.TR_ORDER_LINE_CANCELLATION_GUARD;
                ALTER TABLE INVENTORY DROP CONSTRAINT CK_INVENTORY_Quarantine;
                ALTER TABLE STOCK_ADJUSTMENT DROP CONSTRAINT CK_STOCK_ADJUSTMENT_OrderScope;
                ALTER TABLE INVENTORY DROP COLUMN AvailableQuantity;
                ALTER TABLE INVENTORY ADD AvailableQuantity AS (QuantityOnHand-ReservedQuantity) PERSISTED;
                ALTER TABLE ORDER_DETAIL DROP COLUMN LineSubtotal,LineTotal;
                ALTER TABLE ORDER_DETAIL ADD LineSubtotal AS CONVERT(decimal(18,2),CASE WHEN AgreedPricePer100Kg IS NOT NULL THEN UnitPrice ELSE RequestedQuantity*UnitPrice END) PERSISTED;
                ALTER TABLE ORDER_DETAIL ADD LineTotal AS CONVERT(decimal(18,2),CASE WHEN AgreedPricePer100Kg IS NOT NULL THEN UnitPrice ELSE RequestedQuantity*UnitPrice END+TaxAmount) PERSISTED;
                DECLARE @guard nvarchar(max)=OBJECT_DEFINITION(OBJECT_ID('dbo.TR_STOCK_ADJUSTMENT_REQUEST_GUARD'));
                IF @guard IS NOT NULL BEGIN
                    SET @guard=REPLACE(@guard,'CREATE TRIGGER','CREATE OR ALTER TRIGGER');
                    SET @guard=REPLACE(@guard,'CREATE   TRIGGER','CREATE OR ALTER TRIGGER');
                    SET @guard=REPLACE(@guard,'a.ScopeType=''BATCH'' AND a.RequestId IS NOT NULL','a.RequestId IS NOT NULL');
                    EXEC sys.sp_executesql @guard;
                END;
                """);
            migrationBuilder.DropForeignKey(
                name: "FK_STOCK_ADJUSTMENT_ORDER_DETAIL_ScopeOrderDetailId",
                table: "STOCK_ADJUSTMENT");

            migrationBuilder.DropForeignKey(
                name: "FK_STOCK_ADJUSTMENT_STOCK_ADJUSTMENT_FollowUpOfAdjustmentId",
                table: "STOCK_ADJUSTMENT");

            migrationBuilder.DropIndex(
                name: "IX_STOCK_ADJUSTMENT_FollowUpOfAdjustmentId",
                table: "STOCK_ADJUSTMENT");

            migrationBuilder.DropIndex(
                name: "IX_STOCK_ADJUSTMENT_ScopeOrderDetailId",
                table: "STOCK_ADJUSTMENT");

            migrationBuilder.DropColumn(
                name: "FollowUpOfAdjustmentId",
                table: "STOCK_ADJUSTMENT");

            migrationBuilder.DropColumn(
                name: "ScopeOrderDetailId",
                table: "STOCK_ADJUSTMENT");

            migrationBuilder.DropColumn(
                name: "ScopeType",
                table: "STOCK_ADJUSTMENT");

            migrationBuilder.DropColumn(
                name: "AdjustmentVersion",
                table: "PURCHASE_ORDER");

            migrationBuilder.DropColumn(
                name: "ConfirmedAdjustmentVersion",
                table: "PURCHASE_ORDER");

            migrationBuilder.DropColumn(
                name: "CancellationReason",
                table: "ORDER_DETAIL");

            migrationBuilder.DropColumn(
                name: "CancelledAt",
                table: "ORDER_DETAIL");

            migrationBuilder.DropColumn(
                name: "IsCancelled",
                table: "ORDER_DETAIL");

            migrationBuilder.DropColumn(
                name: "QuarantinedQuantity",
                table: "INVENTORY");
        }
    }
}
