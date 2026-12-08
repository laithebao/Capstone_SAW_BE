using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SAW.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ProcurementAndWeightPurchasing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "EmailSnapshot", table: "EMAIL_VERIFICATION_TOKEN", type: "nvarchar(254)", maxLength: 254, nullable: true);
            // Preserve the deployed trigger definitions for a safe empty-feature rollback.
            migrationBuilder.Sql("""
                CREATE TABLE dbo.SAW_PROCUREMENT_WEIGHT_TRIGGER_BACKUP(Name sysname NOT NULL PRIMARY KEY, Definition nvarchar(max) NOT NULL);
                INSERT dbo.SAW_PROCUREMENT_WEIGHT_TRIGGER_BACKUP(Name,Definition)
                    SELECT name,OBJECT_DEFINITION(object_id) FROM sys.triggers
                    WHERE name IN('TR_INVENTORY_RESERVATION_INTEGRITY','TR_PICKING_HISTORY_SYNC');
                """);
            migrationBuilder.DropCheckConstraint(
                name: "CK_SUPPLY_CONTRACT_DeliveryPeriod",
                table: "SUPPLY_CONTRACT");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SUPPLY_CONTRACT_Status",
                table: "SUPPLY_CONTRACT");

            migrationBuilder.DropCheckConstraint(
                name: "CK_BATCH_SALE_OFFER_Price",
                table: "BATCH_SALE_OFFER");

            migrationBuilder.AlterColumn<decimal>(
                name: "DeliveryQuantityKg",
                table: "SUPPLY_CONTRACT",
                type: "decimal(19,3)",
                precision: 19,
                scale: 3,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)",
                oldPrecision: 18,
                oldScale: 2);

            migrationBuilder.AddColumn<string>(
                name: "ContractMode",
                table: "SUPPLY_CONTRACT",
                type: "nvarchar(24)",
                maxLength: 24,
                nullable: false,
                defaultValue: "LEGACY_PERIODIC");

            migrationBuilder.AddColumn<DateOnly>(
                name: "ExpectedDeliveryDate",
                table: "SUPPLY_CONTRACT",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ExpectedHarvestDate",
                table: "SUPPLY_CONTRACT",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProcurementTermsJson",
                table: "SUPPLY_CONTRACT",
                type: "nvarchar(max)",
                maxLength: 16000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PurchasingPolicy",
                table: "PURCHASE_ORDER",
                type: "nvarchar(24)",
                maxLength: 24,
                nullable: false,
                defaultValue: "LEGACY_WHOLE_LOT");

            migrationBuilder.AddColumn<string>(
                name: "RequestPayloadHash",
                table: "PURCHASE_ORDER",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "AgreedPricePer100Kg",
                table: "ORDER_DETAIL",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "OriginalAgreedWeightKg",
                table: "ORDER_DETAIL",
                type: "decimal(18,3)",
                precision: 18,
                scale: 3,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PickingHistoryBaselineId",
                table: "INVENTORY_RESERVATION",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<decimal>(
                name: "PricePer100Kg",
                table: "BATCH_SALE_OFFER",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PricingMode",
                table: "BATCH_SALE_OFFER",
                type: "nvarchar(24)",
                maxLength: 24,
                nullable: false,
                defaultValue: "LEGACY_WHOLE_LOT");

            migrationBuilder.CreateTable(
                name: "CONTRACT_ISSUE_REQUEST",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    SupplyContractId = table.Column<long>(type: "bigint", nullable: false),
                    ContractRevisionId = table.Column<long>(type: "bigint", nullable: false),
                    PreviousRequestId = table.Column<long>(type: "bigint", nullable: true),
                    SubmittedByAccountId = table.Column<int>(type: "int", nullable: false),
                    IssueType = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    OccurredOn = table.Column<DateOnly>(type: "date", nullable: false),
                    ExpectedQuantityKg = table.Column<decimal>(type: "decimal(18,3)", precision: 18, scale: 3, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    ProposedResolution = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    State = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ReviewedByAccountId = table.Column<int>(type: "int", nullable: true),
                    ReviewedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReviewReason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    WaiveShortfall = table.Column<bool>(type: "bit", nullable: true),
                    AcceptRemaining = table.Column<bool>(type: "bit", nullable: true),
                    WaivedQuantityKg = table.Column<decimal>(type: "decimal(18,3)", precision: 18, scale: 3, nullable: false),
                    PermittedDeliveryKg = table.Column<decimal>(type: "decimal(18,3)", precision: 18, scale: 3, nullable: true),
                    NextAction = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CONTRACT_ISSUE_REQUEST", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CONTRACT_ISSUE_REQUEST_ACCOUNT_ReviewedByAccountId",
                        column: x => x.ReviewedByAccountId,
                        principalTable: "ACCOUNT",
                        principalColumn: "AccountID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CONTRACT_ISSUE_REQUEST_ACCOUNT_SubmittedByAccountId",
                        column: x => x.SubmittedByAccountId,
                        principalTable: "ACCOUNT",
                        principalColumn: "AccountID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CONTRACT_ISSUE_REQUEST_CONTRACT_ISSUE_REQUEST_PreviousRequestId",
                        column: x => x.PreviousRequestId,
                        principalTable: "CONTRACT_ISSUE_REQUEST",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CONTRACT_ISSUE_REQUEST_SUPPLY_CONTRACT_REVISION_ContractRevisionId",
                        column: x => x.ContractRevisionId,
                        principalTable: "SUPPLY_CONTRACT_REVISION",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CONTRACT_ISSUE_REQUEST_SUPPLY_CONTRACT_SupplyContractId",
                        column: x => x.SupplyContractId,
                        principalTable: "SUPPLY_CONTRACT",
                        principalColumn: "SupplyContractID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CONTRACT_OTP_CHALLENGE",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SupplyContractId = table.Column<long>(type: "bigint", nullable: false),
                    ContractRevisionId = table.Column<long>(type: "bigint", nullable: false),
                    AccountId = table.Column<int>(type: "int", nullable: false),
                    PartyType = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    Purpose = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    VerifiedEmail = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: false),
                    ContentHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    OtpHmac = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DeliveredAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ConsumedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    InvalidatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    FailedAttempts = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CONTRACT_OTP_CHALLENGE", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CONTRACT_OTP_CHALLENGE_ACCOUNT_AccountId",
                        column: x => x.AccountId,
                        principalTable: "ACCOUNT",
                        principalColumn: "AccountID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CONTRACT_OTP_CHALLENGE_SUPPLY_CONTRACT_REVISION_ContractRevisionId",
                        column: x => x.ContractRevisionId,
                        principalTable: "SUPPLY_CONTRACT_REVISION",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CONTRACT_OTP_CHALLENGE_SUPPLY_CONTRACT_SupplyContractId",
                        column: x => x.SupplyContractId,
                        principalTable: "SUPPLY_CONTRACT",
                        principalColumn: "SupplyContractID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WEIGHT_ORDER_AMENDMENT",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    StockAdjustmentId = table.Column<long>(type: "bigint", nullable: false),
                    OrderDetailId = table.Column<long>(type: "bigint", nullable: false),
                    OriginalAgreedWeightKg = table.Column<decimal>(type: "decimal(18,3)", precision: 18, scale: 3, nullable: false),
                    PreviousWeightKg = table.Column<decimal>(type: "decimal(18,3)", precision: 18, scale: 3, nullable: false),
                    FulfillableWeightKg = table.Column<decimal>(type: "decimal(18,3)", precision: 18, scale: 3, nullable: false),
                    AgreedPricePer100Kg = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    PreviousLineTotal = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    ProposedLineTotal = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    CancellationThresholdPercent = table.Column<decimal>(type: "decimal(5,2)", precision: 5, scale: 2, nullable: false),
                    State = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RespondedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RespondedByAccountId = table.Column<int>(type: "int", nullable: true),
                    ResponseReason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WEIGHT_ORDER_AMENDMENT", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WEIGHT_ORDER_AMENDMENT_ACCOUNT_RespondedByAccountId",
                        column: x => x.RespondedByAccountId,
                        principalTable: "ACCOUNT",
                        principalColumn: "AccountID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WEIGHT_ORDER_AMENDMENT_ORDER_DETAIL_OrderDetailId",
                        column: x => x.OrderDetailId,
                        principalTable: "ORDER_DETAIL",
                        principalColumn: "OrderDetailID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WEIGHT_ORDER_AMENDMENT_STOCK_ADJUSTMENT_StockAdjustmentId",
                        column: x => x.StockAdjustmentId,
                        principalTable: "STOCK_ADJUSTMENT",
                        principalColumn: "StockAdjustmentID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CONTRACT_ISSUE_EVIDENCE",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ContractIssueRequestId = table.Column<long>(type: "bigint", nullable: false),
                    FileName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    StorageName = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    ContentType = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    Checksum = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CONTRACT_ISSUE_EVIDENCE", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CONTRACT_ISSUE_EVIDENCE_CONTRACT_ISSUE_REQUEST_ContractIssueRequestId",
                        column: x => x.ContractIssueRequestId,
                        principalTable: "CONTRACT_ISSUE_REQUEST",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CONTRACT_CONFIRMATION",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    SupplyContractId = table.Column<long>(type: "bigint", nullable: false),
                    ContractRevisionId = table.Column<long>(type: "bigint", nullable: false),
                    PartyType = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    AccountId = table.Column<int>(type: "int", nullable: false),
                    ConfirmerName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RepresentativeCapacity = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    AuthorityBasis = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    VerifiedEmail = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: false),
                    Method = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    ConsentVersion = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ContentHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ChallengeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ConfirmedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CONTRACT_CONFIRMATION", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CONTRACT_CONFIRMATION_ACCOUNT_AccountId",
                        column: x => x.AccountId,
                        principalTable: "ACCOUNT",
                        principalColumn: "AccountID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CONTRACT_CONFIRMATION_CONTRACT_OTP_CHALLENGE_ChallengeId",
                        column: x => x.ChallengeId,
                        principalTable: "CONTRACT_OTP_CHALLENGE",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CONTRACT_CONFIRMATION_SUPPLY_CONTRACT_REVISION_ContractRevisionId",
                        column: x => x.ContractRevisionId,
                        principalTable: "SUPPLY_CONTRACT_REVISION",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CONTRACT_CONFIRMATION_SUPPLY_CONTRACT_SupplyContractId",
                        column: x => x.SupplyContractId,
                        principalTable: "SUPPLY_CONTRACT",
                        principalColumn: "SupplyContractID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUPPLY_CONTRACT_DeliveryPeriod",
                table: "SUPPLY_CONTRACT",
                sql: "([ContractMode] = 'LEGACY_PERIODIC' AND [DeliveryPeriod] IN ('WEEK','MONTH')) OR ([ContractMode] = 'PREHARVEST_V2' AND [DeliveryPeriod] = 'ONCE')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUPPLY_CONTRACT_Status",
                table: "SUPPLY_CONTRACT",
                sql: "[ContractStatus] IN ('PENDING_WAREHOUSE','PENDING_SUPPLIER','SUPPLIER_REJECTED','PENDING_ADMIN','ADMIN_REJECTED','APPROVED','CANCELLATION_REQUESTED','PENDING_ADMIN_CANCELLATION','CANCELLATION_REJECTED','CANCELLED')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_BATCH_SALE_OFFER_Price",
                table: "BATCH_SALE_OFFER",
                sql: "([PricingMode] = 'LEGACY_WHOLE_LOT' AND [WholeLotPrice] > 0) OR ([PricingMode] = 'WEIGHT_V2' AND [PricePer100Kg] > 0)");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_CONFIRMATION_AccountId",
                table: "CONTRACT_CONFIRMATION",
                column: "AccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_CONFIRMATION_ChallengeId",
                table: "CONTRACT_CONFIRMATION",
                column: "ChallengeId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_CONFIRMATION_ContractRevisionId_PartyType",
                table: "CONTRACT_CONFIRMATION",
                columns: new[] { "ContractRevisionId", "PartyType" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_CONFIRMATION_SupplyContractId",
                table: "CONTRACT_CONFIRMATION",
                column: "SupplyContractId");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_ISSUE_EVIDENCE_ContractIssueRequestId",
                table: "CONTRACT_ISSUE_EVIDENCE",
                column: "ContractIssueRequestId");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_ISSUE_REQUEST_ContractRevisionId",
                table: "CONTRACT_ISSUE_REQUEST",
                column: "ContractRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_ISSUE_REQUEST_PreviousRequestId",
                table: "CONTRACT_ISSUE_REQUEST",
                column: "PreviousRequestId");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_ISSUE_REQUEST_ReviewedByAccountId",
                table: "CONTRACT_ISSUE_REQUEST",
                column: "ReviewedByAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_ISSUE_REQUEST_SubmittedByAccountId",
                table: "CONTRACT_ISSUE_REQUEST",
                column: "SubmittedByAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_ISSUE_REQUEST_SupplyContractId",
                table: "CONTRACT_ISSUE_REQUEST",
                column: "SupplyContractId",
                unique: true,
                filter: "[State] = 'PENDING_REVIEW'");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_OTP_CHALLENGE_AccountId",
                table: "CONTRACT_OTP_CHALLENGE",
                column: "AccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_OTP_CHALLENGE_ContractRevisionId",
                table: "CONTRACT_OTP_CHALLENGE",
                column: "ContractRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_CONTRACT_OTP_CHALLENGE_SupplyContractId_AccountId_CreatedAt",
                table: "CONTRACT_OTP_CHALLENGE",
                columns: new[] { "SupplyContractId", "AccountId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_WEIGHT_ORDER_AMENDMENT_OrderDetailId",
                table: "WEIGHT_ORDER_AMENDMENT",
                column: "OrderDetailId");

            migrationBuilder.CreateIndex(
                name: "IX_WEIGHT_ORDER_AMENDMENT_RespondedByAccountId",
                table: "WEIGHT_ORDER_AMENDMENT",
                column: "RespondedByAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_WEIGHT_ORDER_AMENDMENT_StockAdjustmentId_OrderDetailId",
                table: "WEIGHT_ORDER_AMENDMENT",
                columns: new[] { "StockAdjustmentId", "OrderDetailId" },
                unique: true);
            foreach (var command in ProcurementAndWeightSql.Commands) migrationBuilder.Sql(command);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS(SELECT 1 FROM SUPPLY_CONTRACT WHERE ContractMode<>'LEGACY_PERIODIC')
                    OR EXISTS(SELECT 1 FROM PURCHASE_ORDER WHERE PurchasingPolicy<>'LEGACY_WHOLE_LOT')
                    OR EXISTS(SELECT 1 FROM BATCH_SALE_OFFER WHERE PricingMode<>'LEGACY_WHOLE_LOT')
                    OR EXISTS(SELECT 1 FROM CONTRACT_OTP_CHALLENGE)
                    OR EXISTS(SELECT 1 FROM CONTRACT_ISSUE_REQUEST)
                    OR EXISTS(SELECT 1 FROM EMAIL_VERIFICATION_TOKEN WHERE EmailSnapshot IS NOT NULL)
                    THROW 50409,'Cannot downgrade after Procurement and weight purchasing data exists. Preserve evidence and use a forward migration.',1;
                DROP TRIGGER IF EXISTS dbo.TR_CONTRACT_CONFIRMATION_IMMUTABLE;
                DROP TRIGGER IF EXISTS dbo.TR_SUPPLY_CONTRACT_REVISION_IMMUTABLE;
                DROP TRIGGER IF EXISTS dbo.TR_CONTRACT_ISSUE_EVIDENCE_IMMUTABLE;
                DROP TRIGGER IF EXISTS dbo.TR_CONTRACT_ISSUE_REVIEW_IMMUTABLE;
                DROP TRIGGER IF EXISTS dbo.TR_WEIGHT_AMENDMENT_EVIDENCE;
                DROP TRIGGER IF EXISTS dbo.TR_WEIGHT_ORDER_LINE_BASELINE;
                DROP TRIGGER IF EXISTS dbo.TR_INVENTORY_RESERVATION_INTEGRITY;
                DROP TRIGGER IF EXISTS dbo.TR_PICKING_HISTORY_SYNC;
                DECLARE @definition nvarchar(max);
                DECLARE trigger_cursor CURSOR LOCAL FAST_FORWARD FOR SELECT Definition FROM dbo.SAW_PROCUREMENT_WEIGHT_TRIGGER_BACKUP;
                OPEN trigger_cursor; FETCH NEXT FROM trigger_cursor INTO @definition;
                WHILE @@FETCH_STATUS=0 BEGIN EXEC sys.sp_executesql @definition; FETCH NEXT FROM trigger_cursor INTO @definition; END;
                CLOSE trigger_cursor; DEALLOCATE trigger_cursor;
                DROP TABLE dbo.SAW_PROCUREMENT_WEIGHT_TRIGGER_BACKUP;
                ALTER TABLE ORDER_DETAIL DROP CONSTRAINT CK_ORDER_DETAIL_Weight;
                ALTER TABLE ORDER_DETAIL ADD CONSTRAINT CK_ORDER_DETAIL_Weight CHECK(RequestedWeightKg>0 AND ApprovedWeightKg>=0
                    AND ApprovedWeightKg<=RequestedWeightKg AND ReservedWeightKg>=0 AND ReservedWeightKg<=ApprovedWeightKg
                    AND PickedWeightKg>=0 AND PickedWeightKg<=ReservedWeightKg);
                ALTER TABLE ORDER_DETAIL DROP COLUMN LineSubtotal,LineTotal;
                ALTER TABLE ORDER_DETAIL ADD LineSubtotal AS CONVERT(decimal(18,2),RequestedQuantity*UnitPrice) PERSISTED;
                ALTER TABLE ORDER_DETAIL ADD LineTotal AS CONVERT(decimal(18,2),RequestedQuantity*UnitPrice+TaxAmount) PERSISTED;
                """);
            migrationBuilder.DropColumn(name: "EmailSnapshot", table: "EMAIL_VERIFICATION_TOKEN");
            migrationBuilder.DropTable(
                name: "CONTRACT_CONFIRMATION");

            migrationBuilder.DropTable(
                name: "CONTRACT_ISSUE_EVIDENCE");

            migrationBuilder.DropTable(
                name: "WEIGHT_ORDER_AMENDMENT");

            migrationBuilder.DropTable(
                name: "CONTRACT_OTP_CHALLENGE");

            migrationBuilder.DropTable(
                name: "CONTRACT_ISSUE_REQUEST");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SUPPLY_CONTRACT_DeliveryPeriod",
                table: "SUPPLY_CONTRACT");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SUPPLY_CONTRACT_Status",
                table: "SUPPLY_CONTRACT");

            migrationBuilder.DropCheckConstraint(
                name: "CK_BATCH_SALE_OFFER_Price",
                table: "BATCH_SALE_OFFER");

            migrationBuilder.DropColumn(
                name: "ContractMode",
                table: "SUPPLY_CONTRACT");

            migrationBuilder.DropColumn(
                name: "ExpectedDeliveryDate",
                table: "SUPPLY_CONTRACT");

            migrationBuilder.DropColumn(
                name: "ExpectedHarvestDate",
                table: "SUPPLY_CONTRACT");

            migrationBuilder.DropColumn(
                name: "ProcurementTermsJson",
                table: "SUPPLY_CONTRACT");

            migrationBuilder.DropColumn(
                name: "PurchasingPolicy",
                table: "PURCHASE_ORDER");

            migrationBuilder.DropColumn(
                name: "RequestPayloadHash",
                table: "PURCHASE_ORDER");

            migrationBuilder.DropColumn(
                name: "AgreedPricePer100Kg",
                table: "ORDER_DETAIL");

            migrationBuilder.DropColumn(
                name: "OriginalAgreedWeightKg",
                table: "ORDER_DETAIL");

            migrationBuilder.DropColumn(
                name: "PickingHistoryBaselineId",
                table: "INVENTORY_RESERVATION");

            migrationBuilder.DropColumn(
                name: "PricePer100Kg",
                table: "BATCH_SALE_OFFER");

            migrationBuilder.DropColumn(
                name: "PricingMode",
                table: "BATCH_SALE_OFFER");

            migrationBuilder.AlterColumn<decimal>(
                name: "DeliveryQuantityKg",
                table: "SUPPLY_CONTRACT",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(19,3)",
                oldPrecision: 19,
                oldScale: 3);

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUPPLY_CONTRACT_DeliveryPeriod",
                table: "SUPPLY_CONTRACT",
                sql: "[DeliveryPeriod] IN ('WEEK','MONTH')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUPPLY_CONTRACT_Status",
                table: "SUPPLY_CONTRACT",
                sql: "[ContractStatus] IN ('PENDING_SUPPLIER','SUPPLIER_REJECTED','PENDING_ADMIN','ADMIN_REJECTED','APPROVED','CANCELLATION_REQUESTED','PENDING_ADMIN_CANCELLATION','CANCELLATION_REJECTED','CANCELLED')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_BATCH_SALE_OFFER_Price",
                table: "BATCH_SALE_OFFER",
                sql: "[WholeLotPrice] > 0");
        }
    }
}
