BEGIN TRANSACTION;
GO

ALTER TABLE [EMAIL_VERIFICATION_TOKEN] ADD [EmailSnapshot] nvarchar(254) NULL;
GO

CREATE TABLE dbo.SAW_PROCUREMENT_WEIGHT_TRIGGER_BACKUP(Name sysname NOT NULL PRIMARY KEY, Definition nvarchar(max) NOT NULL);
INSERT dbo.SAW_PROCUREMENT_WEIGHT_TRIGGER_BACKUP(Name,Definition)
    SELECT name,OBJECT_DEFINITION(object_id) FROM sys.triggers
    WHERE name IN('TR_INVENTORY_RESERVATION_INTEGRITY','TR_PICKING_HISTORY_SYNC');
GO

ALTER TABLE [SUPPLY_CONTRACT] DROP CONSTRAINT [CK_SUPPLY_CONTRACT_DeliveryPeriod];
GO

ALTER TABLE [SUPPLY_CONTRACT] DROP CONSTRAINT [CK_SUPPLY_CONTRACT_Status];
GO

ALTER TABLE [BATCH_SALE_OFFER] DROP CONSTRAINT [CK_BATCH_SALE_OFFER_Price];
GO

DECLARE @var0 sysname;
SELECT @var0 = [d].[name]
FROM [sys].[default_constraints] [d]
INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
WHERE ([d].[parent_object_id] = OBJECT_ID(N'[SUPPLY_CONTRACT]') AND [c].[name] = N'DeliveryQuantityKg');
IF @var0 IS NOT NULL EXEC(N'ALTER TABLE [SUPPLY_CONTRACT] DROP CONSTRAINT [' + @var0 + '];');
ALTER TABLE [SUPPLY_CONTRACT] ALTER COLUMN [DeliveryQuantityKg] decimal(19,3) NOT NULL;
GO

ALTER TABLE [SUPPLY_CONTRACT] ADD [ContractMode] nvarchar(24) NOT NULL DEFAULT N'LEGACY_PERIODIC';
GO

ALTER TABLE [SUPPLY_CONTRACT] ADD [ExpectedDeliveryDate] date NULL;
GO

ALTER TABLE [SUPPLY_CONTRACT] ADD [ExpectedHarvestDate] date NULL;
GO

ALTER TABLE [SUPPLY_CONTRACT] ADD [ProcurementTermsJson] nvarchar(max) NULL;
GO

ALTER TABLE [PURCHASE_ORDER] ADD [PurchasingPolicy] nvarchar(24) NOT NULL DEFAULT N'LEGACY_WHOLE_LOT';
GO

ALTER TABLE [PURCHASE_ORDER] ADD [RequestPayloadHash] nvarchar(64) NULL;
GO

ALTER TABLE [ORDER_DETAIL] ADD [AgreedPricePer100Kg] decimal(18,2) NULL;
GO

ALTER TABLE [ORDER_DETAIL] ADD [OriginalAgreedWeightKg] decimal(18,3) NULL;
GO

ALTER TABLE [INVENTORY_RESERVATION] ADD [PickingHistoryBaselineId] bigint NOT NULL DEFAULT CAST(0 AS bigint);
GO

ALTER TABLE [BATCH_SALE_OFFER] ADD [PricePer100Kg] decimal(18,2) NULL;
GO

ALTER TABLE [BATCH_SALE_OFFER] ADD [PricingMode] nvarchar(24) NOT NULL DEFAULT N'LEGACY_WHOLE_LOT';
GO

CREATE TABLE [CONTRACT_ISSUE_REQUEST] (
    [Id] bigint NOT NULL IDENTITY,
    [SupplyContractId] bigint NOT NULL,
    [ContractRevisionId] bigint NOT NULL,
    [PreviousRequestId] bigint NULL,
    [SubmittedByAccountId] int NOT NULL,
    [IssueType] nvarchar(30) NOT NULL,
    [OccurredOn] date NOT NULL,
    [ExpectedQuantityKg] decimal(18,3) NOT NULL,
    [Reason] nvarchar(1000) NOT NULL,
    [Description] nvarchar(4000) NOT NULL,
    [ProposedResolution] nvarchar(2000) NOT NULL,
    [State] nvarchar(24) NOT NULL,
    [CreatedAt] datetime2 NOT NULL,
    [ReviewedByAccountId] int NULL,
    [ReviewedAt] datetime2 NULL,
    [ReviewReason] nvarchar(2000) NULL,
    [WaiveShortfall] bit NULL,
    [AcceptRemaining] bit NULL,
    [WaivedQuantityKg] decimal(18,3) NOT NULL,
    [PermittedDeliveryKg] decimal(18,3) NULL,
    [NextAction] nvarchar(30) NULL,
    CONSTRAINT [PK_CONTRACT_ISSUE_REQUEST] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_CONTRACT_ISSUE_REQUEST_ACCOUNT_ReviewedByAccountId] FOREIGN KEY ([ReviewedByAccountId]) REFERENCES [ACCOUNT] ([AccountID]) ON DELETE NO ACTION,
    CONSTRAINT [FK_CONTRACT_ISSUE_REQUEST_ACCOUNT_SubmittedByAccountId] FOREIGN KEY ([SubmittedByAccountId]) REFERENCES [ACCOUNT] ([AccountID]) ON DELETE NO ACTION,
    CONSTRAINT [FK_CONTRACT_ISSUE_REQUEST_CONTRACT_ISSUE_REQUEST_PreviousRequestId] FOREIGN KEY ([PreviousRequestId]) REFERENCES [CONTRACT_ISSUE_REQUEST] ([Id]) ON DELETE NO ACTION,
    CONSTRAINT [FK_CONTRACT_ISSUE_REQUEST_SUPPLY_CONTRACT_REVISION_ContractRevisionId] FOREIGN KEY ([ContractRevisionId]) REFERENCES [SUPPLY_CONTRACT_REVISION] ([Id]) ON DELETE NO ACTION,
    CONSTRAINT [FK_CONTRACT_ISSUE_REQUEST_SUPPLY_CONTRACT_SupplyContractId] FOREIGN KEY ([SupplyContractId]) REFERENCES [SUPPLY_CONTRACT] ([SupplyContractID]) ON DELETE NO ACTION
);
GO

CREATE TABLE [CONTRACT_OTP_CHALLENGE] (
    [Id] uniqueidentifier NOT NULL,
    [SupplyContractId] bigint NOT NULL,
    [ContractRevisionId] bigint NOT NULL,
    [AccountId] int NOT NULL,
    [PartyType] nvarchar(10) NOT NULL,
    [Purpose] nvarchar(40) NOT NULL,
    [VerifiedEmail] nvarchar(254) NOT NULL,
    [ContentHash] nvarchar(64) NOT NULL,
    [OtpHmac] nvarchar(64) NOT NULL,
    [CreatedAt] datetime2 NOT NULL,
    [ExpiresAt] datetime2 NOT NULL,
    [DeliveredAt] datetime2 NULL,
    [ConsumedAt] datetime2 NULL,
    [InvalidatedAt] datetime2 NULL,
    [FailedAttempts] int NOT NULL,
    CONSTRAINT [PK_CONTRACT_OTP_CHALLENGE] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_CONTRACT_OTP_CHALLENGE_ACCOUNT_AccountId] FOREIGN KEY ([AccountId]) REFERENCES [ACCOUNT] ([AccountID]) ON DELETE NO ACTION,
    CONSTRAINT [FK_CONTRACT_OTP_CHALLENGE_SUPPLY_CONTRACT_REVISION_ContractRevisionId] FOREIGN KEY ([ContractRevisionId]) REFERENCES [SUPPLY_CONTRACT_REVISION] ([Id]) ON DELETE NO ACTION,
    CONSTRAINT [FK_CONTRACT_OTP_CHALLENGE_SUPPLY_CONTRACT_SupplyContractId] FOREIGN KEY ([SupplyContractId]) REFERENCES [SUPPLY_CONTRACT] ([SupplyContractID]) ON DELETE NO ACTION
);
GO

CREATE TABLE [WEIGHT_ORDER_AMENDMENT] (
    [Id] bigint NOT NULL IDENTITY,
    [StockAdjustmentId] bigint NOT NULL,
    [OrderDetailId] bigint NOT NULL,
    [OriginalAgreedWeightKg] decimal(18,3) NOT NULL,
    [PreviousWeightKg] decimal(18,3) NOT NULL,
    [FulfillableWeightKg] decimal(18,3) NOT NULL,
    [AgreedPricePer100Kg] decimal(18,2) NOT NULL,
    [PreviousLineTotal] decimal(18,2) NOT NULL,
    [ProposedLineTotal] decimal(18,2) NOT NULL,
    [CancellationThresholdPercent] decimal(5,2) NOT NULL,
    [State] nvarchar(24) NOT NULL,
    [Reason] nvarchar(2000) NOT NULL,
    [CreatedAt] datetime2 NOT NULL,
    [RespondedAt] datetime2 NULL,
    [RespondedByAccountId] int NULL,
    [ResponseReason] nvarchar(1000) NULL,
    CONSTRAINT [PK_WEIGHT_ORDER_AMENDMENT] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_WEIGHT_ORDER_AMENDMENT_ACCOUNT_RespondedByAccountId] FOREIGN KEY ([RespondedByAccountId]) REFERENCES [ACCOUNT] ([AccountID]) ON DELETE NO ACTION,
    CONSTRAINT [FK_WEIGHT_ORDER_AMENDMENT_ORDER_DETAIL_OrderDetailId] FOREIGN KEY ([OrderDetailId]) REFERENCES [ORDER_DETAIL] ([OrderDetailID]) ON DELETE NO ACTION,
    CONSTRAINT [FK_WEIGHT_ORDER_AMENDMENT_STOCK_ADJUSTMENT_StockAdjustmentId] FOREIGN KEY ([StockAdjustmentId]) REFERENCES [STOCK_ADJUSTMENT] ([StockAdjustmentID]) ON DELETE NO ACTION
);
GO

CREATE TABLE [CONTRACT_ISSUE_EVIDENCE] (
    [Id] uniqueidentifier NOT NULL,
    [ContractIssueRequestId] bigint NOT NULL,
    [FileName] nvarchar(255) NOT NULL,
    [StorageName] nvarchar(80) NOT NULL,
    [ContentType] nvarchar(100) NOT NULL,
    [Size] bigint NOT NULL,
    [Checksum] nvarchar(64) NOT NULL,
    CONSTRAINT [PK_CONTRACT_ISSUE_EVIDENCE] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_CONTRACT_ISSUE_EVIDENCE_CONTRACT_ISSUE_REQUEST_ContractIssueRequestId] FOREIGN KEY ([ContractIssueRequestId]) REFERENCES [CONTRACT_ISSUE_REQUEST] ([Id]) ON DELETE NO ACTION
);
GO

CREATE TABLE [CONTRACT_CONFIRMATION] (
    [Id] bigint NOT NULL IDENTITY,
    [SupplyContractId] bigint NOT NULL,
    [ContractRevisionId] bigint NOT NULL,
    [PartyType] nvarchar(10) NOT NULL,
    [AccountId] int NOT NULL,
    [ConfirmerName] nvarchar(200) NOT NULL,
    [RepresentativeCapacity] nvarchar(1000) NOT NULL,
    [AuthorityBasis] nvarchar(1000) NOT NULL,
    [VerifiedEmail] nvarchar(254) NOT NULL,
    [Method] nvarchar(20) NOT NULL,
    [ConsentVersion] nvarchar(40) NOT NULL,
    [ContentHash] nvarchar(64) NOT NULL,
    [ChallengeId] uniqueidentifier NOT NULL,
    [ConfirmedAt] datetime2 NOT NULL,
    CONSTRAINT [PK_CONTRACT_CONFIRMATION] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_CONTRACT_CONFIRMATION_ACCOUNT_AccountId] FOREIGN KEY ([AccountId]) REFERENCES [ACCOUNT] ([AccountID]) ON DELETE NO ACTION,
    CONSTRAINT [FK_CONTRACT_CONFIRMATION_CONTRACT_OTP_CHALLENGE_ChallengeId] FOREIGN KEY ([ChallengeId]) REFERENCES [CONTRACT_OTP_CHALLENGE] ([Id]) ON DELETE NO ACTION,
    CONSTRAINT [FK_CONTRACT_CONFIRMATION_SUPPLY_CONTRACT_REVISION_ContractRevisionId] FOREIGN KEY ([ContractRevisionId]) REFERENCES [SUPPLY_CONTRACT_REVISION] ([Id]) ON DELETE NO ACTION,
    CONSTRAINT [FK_CONTRACT_CONFIRMATION_SUPPLY_CONTRACT_SupplyContractId] FOREIGN KEY ([SupplyContractId]) REFERENCES [SUPPLY_CONTRACT] ([SupplyContractID]) ON DELETE NO ACTION
);
GO

ALTER TABLE [SUPPLY_CONTRACT] ADD CONSTRAINT [CK_SUPPLY_CONTRACT_DeliveryPeriod] CHECK (([ContractMode] = 'LEGACY_PERIODIC' AND [DeliveryPeriod] IN ('WEEK','MONTH')) OR ([ContractMode] = 'PREHARVEST_V2' AND [DeliveryPeriod] = 'ONCE'));
GO

ALTER TABLE [SUPPLY_CONTRACT] ADD CONSTRAINT [CK_SUPPLY_CONTRACT_Status] CHECK ([ContractStatus] IN ('PENDING_WAREHOUSE','PENDING_SUPPLIER','SUPPLIER_REJECTED','PENDING_ADMIN','ADMIN_REJECTED','APPROVED','CANCELLATION_REQUESTED','PENDING_ADMIN_CANCELLATION','CANCELLATION_REJECTED','CANCELLED'));
GO

ALTER TABLE [BATCH_SALE_OFFER] ADD CONSTRAINT [CK_BATCH_SALE_OFFER_Price] CHECK (([PricingMode] = 'LEGACY_WHOLE_LOT' AND [WholeLotPrice] > 0) OR ([PricingMode] = 'WEIGHT_V2' AND [PricePer100Kg] > 0));
GO

CREATE INDEX [IX_CONTRACT_CONFIRMATION_AccountId] ON [CONTRACT_CONFIRMATION] ([AccountId]);
GO

CREATE UNIQUE INDEX [IX_CONTRACT_CONFIRMATION_ChallengeId] ON [CONTRACT_CONFIRMATION] ([ChallengeId]);
GO

CREATE UNIQUE INDEX [IX_CONTRACT_CONFIRMATION_ContractRevisionId_PartyType] ON [CONTRACT_CONFIRMATION] ([ContractRevisionId], [PartyType]);
GO

CREATE INDEX [IX_CONTRACT_CONFIRMATION_SupplyContractId] ON [CONTRACT_CONFIRMATION] ([SupplyContractId]);
GO

CREATE INDEX [IX_CONTRACT_ISSUE_EVIDENCE_ContractIssueRequestId] ON [CONTRACT_ISSUE_EVIDENCE] ([ContractIssueRequestId]);
GO

CREATE INDEX [IX_CONTRACT_ISSUE_REQUEST_ContractRevisionId] ON [CONTRACT_ISSUE_REQUEST] ([ContractRevisionId]);
GO

CREATE INDEX [IX_CONTRACT_ISSUE_REQUEST_PreviousRequestId] ON [CONTRACT_ISSUE_REQUEST] ([PreviousRequestId]);
GO

CREATE INDEX [IX_CONTRACT_ISSUE_REQUEST_ReviewedByAccountId] ON [CONTRACT_ISSUE_REQUEST] ([ReviewedByAccountId]);
GO

CREATE INDEX [IX_CONTRACT_ISSUE_REQUEST_SubmittedByAccountId] ON [CONTRACT_ISSUE_REQUEST] ([SubmittedByAccountId]);
GO

CREATE UNIQUE INDEX [IX_CONTRACT_ISSUE_REQUEST_SupplyContractId] ON [CONTRACT_ISSUE_REQUEST] ([SupplyContractId]) WHERE [State] = 'PENDING_REVIEW';
GO

CREATE INDEX [IX_CONTRACT_OTP_CHALLENGE_AccountId] ON [CONTRACT_OTP_CHALLENGE] ([AccountId]);
GO

CREATE INDEX [IX_CONTRACT_OTP_CHALLENGE_ContractRevisionId] ON [CONTRACT_OTP_CHALLENGE] ([ContractRevisionId]);
GO

CREATE INDEX [IX_CONTRACT_OTP_CHALLENGE_SupplyContractId_AccountId_CreatedAt] ON [CONTRACT_OTP_CHALLENGE] ([SupplyContractId], [AccountId], [CreatedAt]);
GO

CREATE INDEX [IX_WEIGHT_ORDER_AMENDMENT_OrderDetailId] ON [WEIGHT_ORDER_AMENDMENT] ([OrderDetailId]);
GO

CREATE INDEX [IX_WEIGHT_ORDER_AMENDMENT_RespondedByAccountId] ON [WEIGHT_ORDER_AMENDMENT] ([RespondedByAccountId]);
GO

CREATE UNIQUE INDEX [IX_WEIGHT_ORDER_AMENDMENT_StockAdjustmentId_OrderDetailId] ON [WEIGHT_ORDER_AMENDMENT] ([StockAdjustmentId], [OrderDetailId]);
GO

IF EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='CK_ORDER_DETAIL_Weight')
    ALTER TABLE ORDER_DETAIL DROP CONSTRAINT CK_ORDER_DETAIL_Weight;
ALTER TABLE ORDER_DETAIL ADD CONSTRAINT CK_ORDER_DETAIL_Weight CHECK
    (RequestedWeightKg>0 AND ApprovedWeightKg>=0 AND ApprovedWeightKg<=RequestedWeightKg
     AND ReservedWeightKg>=0 AND ReservedWeightKg<=CASE WHEN AgreedPricePer100Kg IS NOT NULL AND ApprovedWeightKg=0 THEN RequestedWeightKg ELSE ApprovedWeightKg END
     AND PickedWeightKg>=0 AND PickedWeightKg<=ReservedWeightKg);
ALTER TABLE ORDER_DETAIL DROP COLUMN LineSubtotal,LineTotal;
ALTER TABLE ORDER_DETAIL ADD LineSubtotal AS CONVERT(decimal(18,2),CASE WHEN AgreedPricePer100Kg IS NOT NULL THEN UnitPrice ELSE RequestedQuantity*UnitPrice END) PERSISTED;
ALTER TABLE ORDER_DETAIL ADD LineTotal AS CONVERT(decimal(18,2),CASE WHEN AgreedPricePer100Kg IS NOT NULL THEN UnitPrice ELSE RequestedQuantity*UnitPrice END+TaxAmount) PERSISTED;
GO

CREATE OR ALTER TRIGGER dbo.TR_INVENTORY_RESERVATION_INTEGRITY
ON dbo.INVENTORY_RESERVATION AFTER INSERT,UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS(SELECT 1 FROM inserted i JOIN ORDER_DETAIL d ON d.OrderDetailID=i.OrderDetailID
        JOIN INVENTORY v ON v.InventoryID=i.InventoryID JOIN PRODUCT_BATCH b ON b.ProductBatchID=v.ProductBatchID
        WHERE b.CropTypeID<>d.CropTypeID OR (d.RequestedProductBatchID IS NOT NULL AND d.RequestedProductBatchID<>b.ProductBatchID))
        THROW 50110,'Reservation crop/batch mismatch.',1;
    IF EXISTS(SELECT 1 FROM ORDER_DETAIL d JOIN PURCHASE_ORDER o ON o.PurchaseOrderID=d.PurchaseOrderID
        CROSS APPLY(SELECT SUM(r.ReservedQuantity) Kg FROM INVENTORY_RESERVATION r WHERE r.OrderDetailID=d.OrderDetailID
            AND r.ReservationStatus IN('RESERVED','PARTIALLY_PICKED','PICKED')) r
        WHERE d.OrderDetailID IN(SELECT OrderDetailID FROM inserted)
            AND r.Kg>CASE WHEN o.PurchasingPolicy='WEIGHT_V2' AND o.OrderStatus='PENDING' THEN d.RequestedWeightKg ELSE d.ApprovedWeightKg END)
        THROW 50111,'Reservation exceeds the pending requested or approved line weight.',1;
END;
GO

CREATE OR ALTER TRIGGER dbo.TR_PICKING_HISTORY_SYNC ON dbo.PICKING_HISTORY AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    ;WITH Affected AS(SELECT DISTINCT InventoryReservationID FROM inserted),
    Totals AS(SELECT r.InventoryReservationID,r.ReservedQuantity,ISNULL(SUM(ph.PickedQuantity),0) TotalPicked
        FROM INVENTORY_RESERVATION r JOIN Affected a ON a.InventoryReservationID=r.InventoryReservationID
        LEFT JOIN PICKING_HISTORY ph ON ph.InventoryReservationID=r.InventoryReservationID AND ph.PickingHistoryID>r.PickingHistoryBaselineId
        GROUP BY r.InventoryReservationID,r.ReservedQuantity)
    UPDATE r SET PickedQuantity=t.TotalPicked,ReservationStatus=CASE WHEN t.TotalPicked=0 THEN 'RESERVED'
        WHEN t.TotalPicked<t.ReservedQuantity THEN 'PARTIALLY_PICKED' ELSE 'PICKED' END
    FROM INVENTORY_RESERVATION r JOIN Totals t ON t.InventoryReservationID=r.InventoryReservationID;
    IF EXISTS(SELECT 1 FROM INVENTORY_RESERVATION r JOIN inserted i ON i.InventoryReservationID=r.InventoryReservationID
        WHERE r.PickedQuantity>r.ReservedQuantity) THROW 50105,'Picked quantity cannot exceed reserved quantity.',1;
END;
GO

CREATE OR ALTER TRIGGER dbo.TR_CONTRACT_CONFIRMATION_IMMUTABLE ON dbo.CONTRACT_CONFIRMATION AFTER UPDATE,DELETE AS
BEGIN SET NOCOUNT ON; THROW 50401,'Contract consent evidence is immutable.',1; END;
GO

CREATE OR ALTER TRIGGER dbo.TR_SUPPLY_CONTRACT_REVISION_IMMUTABLE ON dbo.SUPPLY_CONTRACT_REVISION AFTER UPDATE,DELETE AS
BEGIN SET NOCOUNT ON; THROW 50402,'Contract revisions are immutable.',1; END;
GO

CREATE OR ALTER TRIGGER dbo.TR_CONTRACT_ISSUE_EVIDENCE_IMMUTABLE ON dbo.CONTRACT_ISSUE_EVIDENCE AFTER UPDATE,DELETE AS
BEGIN SET NOCOUNT ON; THROW 50403,'Submitted contract evidence is immutable.',1; END;
GO

CREATE OR ALTER TRIGGER dbo.TR_CONTRACT_ISSUE_REVIEW_IMMUTABLE ON dbo.CONTRACT_ISSUE_REQUEST AFTER UPDATE,DELETE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS(SELECT 1 FROM deleted d LEFT JOIN inserted i ON i.Id=d.Id WHERE i.Id IS NULL OR d.State<>'PENDING_REVIEW'
        OR i.SupplyContractId<>d.SupplyContractId OR i.ContractRevisionId<>d.ContractRevisionId
        OR i.ExpectedQuantityKg<>d.ExpectedQuantityKg OR i.Reason<>d.Reason OR i.Description<>d.Description
        OR i.ProposedResolution<>d.ProposedResolution OR i.IssueType<>d.IssueType OR i.OccurredOn<>d.OccurredOn
        OR i.SubmittedByAccountId<>d.SubmittedByAccountId OR i.CreatedAt<>d.CreatedAt
        OR ISNULL(i.PreviousRequestId,0)<>ISNULL(d.PreviousRequestId,0))
        THROW 50404,'Submitted reports and completed decisions are immutable; submit a new report.',1;
END;
GO

CREATE OR ALTER TRIGGER dbo.TR_WEIGHT_AMENDMENT_EVIDENCE ON dbo.WEIGHT_ORDER_AMENDMENT AFTER UPDATE,DELETE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS(SELECT 1 FROM deleted d LEFT JOIN inserted i ON i.Id=d.Id WHERE i.Id IS NULL OR d.State<>'PENDING_CUSTOMER'
        OR i.StockAdjustmentId<>d.StockAdjustmentId OR i.OrderDetailId<>d.OrderDetailId
        OR i.OriginalAgreedWeightKg<>d.OriginalAgreedWeightKg OR i.PreviousWeightKg<>d.PreviousWeightKg
        OR i.FulfillableWeightKg<>d.FulfillableWeightKg OR i.AgreedPricePer100Kg<>d.AgreedPricePer100Kg
        OR i.PreviousLineTotal<>d.PreviousLineTotal OR i.ProposedLineTotal<>d.ProposedLineTotal
        OR i.CancellationThresholdPercent<>d.CancellationThresholdPercent OR i.Reason<>d.Reason OR i.CreatedAt<>d.CreatedAt)
        THROW 50405,'Stock-loss proposal and final response evidence are immutable.',1;
END;
GO

CREATE OR ALTER TRIGGER dbo.TR_WEIGHT_ORDER_LINE_BASELINE ON dbo.ORDER_DETAIL AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.OrderDetailID=i.OrderDetailID
        WHERE d.AgreedPricePer100Kg IS NOT NULL AND (i.AgreedPricePer100Kg IS NULL OR i.AgreedPricePer100Kg<>d.AgreedPricePer100Kg
        OR ISNULL(i.OriginalAgreedWeightKg,0)<>ISNULL(d.OriginalAgreedWeightKg,0) OR i.RequestedWeightKg<>d.RequestedWeightKg
        OR i.RequestedQuantity<>d.RequestedQuantity OR i.Unit<>d.Unit OR i.PurchaseOrderID<>d.PurchaseOrderID
        OR ISNULL(i.RequestedProductBatchID,0)<>ISNULL(d.RequestedProductBatchID,0)))
        THROW 50406,'Original weight, selected batch and agreed rate are immutable.',1;
    IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.OrderDetailID=i.OrderDetailID
        WHERE d.AgreedPricePer100Kg IS NOT NULL AND i.UnitPrice<>d.UnitPrice AND NOT EXISTS(
            SELECT 1 FROM WEIGHT_ORDER_AMENDMENT m WHERE m.OrderDetailId=i.OrderDetailID AND m.State='ACCEPTED'
            AND m.ProposedLineTotal=i.UnitPrice AND m.AgreedPricePer100Kg=i.AgreedPricePer100Kg))
        THROW 50407,'A changed line amount requires accepted immutable weight-amendment evidence.',1;
END;
GO

INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
VALUES (N'20261207192302_ProcurementAndWeightPurchasing', N'8.0.0');
GO

COMMIT;
GO
