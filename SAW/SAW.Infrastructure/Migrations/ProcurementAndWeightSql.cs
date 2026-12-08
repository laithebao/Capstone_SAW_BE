namespace SAW.Infrastructure.Migrations;

/// <summary>Versioned SQL for weight-policy counters and immutable procurement evidence.</summary>
public static class ProcurementAndWeightSql
{
    public static IReadOnlyList<string> Commands => [
        """
        IF EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='CK_ORDER_DETAIL_Weight')
            ALTER TABLE ORDER_DETAIL DROP CONSTRAINT CK_ORDER_DETAIL_Weight;
        ALTER TABLE ORDER_DETAIL ADD CONSTRAINT CK_ORDER_DETAIL_Weight CHECK
            (RequestedWeightKg>0 AND ApprovedWeightKg>=0 AND ApprovedWeightKg<=RequestedWeightKg
             AND ReservedWeightKg>=0 AND ReservedWeightKg<=CASE WHEN AgreedPricePer100Kg IS NOT NULL AND ApprovedWeightKg=0 THEN RequestedWeightKg ELSE ApprovedWeightKg END
             AND PickedWeightKg>=0 AND PickedWeightKg<=ReservedWeightKg);
        ALTER TABLE ORDER_DETAIL DROP COLUMN LineSubtotal,LineTotal;
        ALTER TABLE ORDER_DETAIL ADD LineSubtotal AS CONVERT(decimal(18,2),CASE WHEN AgreedPricePer100Kg IS NOT NULL THEN UnitPrice ELSE RequestedQuantity*UnitPrice END) PERSISTED;
        ALTER TABLE ORDER_DETAIL ADD LineTotal AS CONVERT(decimal(18,2),CASE WHEN AgreedPricePer100Kg IS NOT NULL THEN UnitPrice ELSE RequestedQuantity*UnitPrice END+TaxAmount) PERSISTED;
        """,
        """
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
        """,
        """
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
        """,
        """
        CREATE OR ALTER TRIGGER dbo.TR_CONTRACT_CONFIRMATION_IMMUTABLE ON dbo.CONTRACT_CONFIRMATION AFTER UPDATE,DELETE AS
        BEGIN SET NOCOUNT ON; THROW 50401,'Contract consent evidence is immutable.',1; END;
        """,
        """
        CREATE OR ALTER TRIGGER dbo.TR_SUPPLY_CONTRACT_REVISION_IMMUTABLE ON dbo.SUPPLY_CONTRACT_REVISION AFTER UPDATE,DELETE AS
        BEGIN SET NOCOUNT ON; THROW 50402,'Contract revisions are immutable.',1; END;
        """,
        """
        CREATE OR ALTER TRIGGER dbo.TR_CONTRACT_ISSUE_EVIDENCE_IMMUTABLE ON dbo.CONTRACT_ISSUE_EVIDENCE AFTER UPDATE,DELETE AS
        BEGIN SET NOCOUNT ON; THROW 50403,'Submitted contract evidence is immutable.',1; END;
        """,
        """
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
        """,
        """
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
        """,
        """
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
        """
    ];
}
