namespace SAW.Infrastructure.Migrations;

/// <summary>Additive line cancellation and quantity-scoped counting; preserves all historical evidence.</summary>
public static class OrderStockScopeSql
{
    public static IReadOnlyList<string> Commands => [
        """
        ALTER TABLE INVENTORY DROP COLUMN AvailableQuantity;
        ALTER TABLE INVENTORY ADD AvailableQuantity AS (QuantityOnHand-ReservedQuantity-QuarantinedQuantity) PERSISTED;
        IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='CK_INVENTORY_Quarantine')
            ALTER TABLE INVENTORY ADD CONSTRAINT CK_INVENTORY_Quarantine CHECK(QuarantinedQuantity>=0 AND ReservedQuantity+QuarantinedQuantity<=QuantityOnHand);
        ALTER TABLE ORDER_DETAIL DROP COLUMN LineSubtotal,LineTotal;
        ALTER TABLE ORDER_DETAIL ADD LineSubtotal AS CONVERT(decimal(18,2),CASE WHEN IsCancelled=1 THEN 0 WHEN AgreedPricePer100Kg IS NOT NULL THEN UnitPrice ELSE RequestedQuantity*UnitPrice END) PERSISTED;
        ALTER TABLE ORDER_DETAIL ADD LineTotal AS CONVERT(decimal(18,2),CASE WHEN IsCancelled=1 THEN 0 ELSE CASE WHEN AgreedPricePer100Kg IS NOT NULL THEN UnitPrice ELSE RequestedQuantity*UnitPrice END+TaxAmount END) PERSISTED;
        IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE name='CK_STOCK_ADJUSTMENT_OrderScope')
            ALTER TABLE STOCK_ADJUSTMENT ADD CONSTRAINT CK_STOCK_ADJUSTMENT_OrderScope CHECK
                ((ScopeType='BATCH' AND ScopeOrderDetailId IS NULL AND FollowUpOfAdjustmentId IS NULL)
                 OR (ScopeType='ORDER' AND ScopeOrderDetailId IS NOT NULL AND ActualQuantity<=SystemQuantity)
                 OR (ScopeType='REMAINDER' AND ScopeOrderDetailId IS NULL AND FollowUpOfAdjustmentId IS NOT NULL AND ActualQuantity<=SystemQuantity));
        """,
        """
        DECLARE @guard nvarchar(max)=OBJECT_DEFINITION(OBJECT_ID('dbo.TR_STOCK_ADJUSTMENT_REQUEST_GUARD'));
        IF @guard IS NOT NULL BEGIN
            SET @guard=REPLACE(@guard,'CREATE TRIGGER','CREATE OR ALTER TRIGGER');
            SET @guard=REPLACE(@guard,'CREATE   TRIGGER','CREATE OR ALTER TRIGGER');
            SET @guard=REPLACE(@guard,'a.RequestId IS NOT NULL AND a.RequestKind=''DISPOSAL''','a.ScopeType=''BATCH'' AND a.RequestId IS NOT NULL AND a.RequestKind=''DISPOSAL''');
            EXEC sys.sp_executesql @guard;
        END;
        """,
        """
        CREATE OR ALTER TRIGGER dbo.TR_STOCK_ADJUSTMENT_SCOPE_IMMUTABLE ON dbo.STOCK_ADJUSTMENT AFTER UPDATE AS
        BEGIN
            SET NOCOUNT ON;
            IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON i.StockAdjustmentID=d.StockAdjustmentID
                WHERE i.ScopeType<>d.ScopeType OR ISNULL(i.ScopeOrderDetailId,0)<>ISNULL(d.ScopeOrderDetailId,0)
                    OR ISNULL(i.FollowUpOfAdjustmentId,0)<>ISNULL(d.FollowUpOfAdjustmentId,0))
                THROW 50510,'Count scope and linked order evidence are immutable.',1;
        END;
        """,
        """
        CREATE OR ALTER TRIGGER dbo.TR_CANCELLED_LINE_RESERVATION_GUARD ON dbo.INVENTORY_RESERVATION AFTER INSERT,UPDATE AS
        BEGIN
            SET NOCOUNT ON;
            IF EXISTS(SELECT 1 FROM inserted r JOIN ORDER_DETAIL l ON l.OrderDetailID=r.OrderDetailID
                WHERE l.IsCancelled=1 AND r.ReservationStatus IN('RESERVED','PARTIALLY_PICKED','PICKED') AND r.ReleasedAt IS NULL)
                THROW 50511,'Cancelled lines cannot hold or pick inventory.',1;
        END;
        """,
        """
        CREATE OR ALTER TRIGGER dbo.TR_ORDER_LINE_CANCELLATION_GUARD ON dbo.ORDER_DETAIL AFTER UPDATE AS
        BEGIN
            SET NOCOUNT ON;
            IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.OrderDetailID=i.OrderDetailID WHERE
                (d.IsCancelled=1 AND (i.IsCancelled=0 OR ISNULL(i.CancellationReason,'')<>ISNULL(d.CancellationReason,'') OR ISNULL(i.CancelledAt,'19000101')<>ISNULL(d.CancelledAt,'19000101')))
                OR (i.IsCancelled=1 AND d.IsCancelled=0 AND EXISTS(SELECT 1 FROM GOODS_ISSUE_DETAIL gd JOIN GOODS_ISSUE g ON g.GoodsIssueID=gd.GoodsIssueID WHERE gd.OrderDetailID=i.OrderDetailID AND g.IssueStatus='COMMITTED')))
                THROW 50513,'Issued lines cannot be cancelled; completed line decisions are immutable.',1;
        END;
        """,
        """
        CREATE OR ALTER TRIGGER dbo.TR_ORDER_ADJUSTMENT_ISSUE_GUARD ON dbo.GOODS_ISSUE AFTER INSERT,UPDATE AS
        BEGIN
            SET NOCOUNT ON;
            IF EXISTS(SELECT 1 FROM inserted g JOIN PURCHASE_ORDER o ON o.PurchaseOrderID=g.PurchaseOrderID
                WHERE g.IssueStatus='COMMITTED' AND o.PurchasingPolicy='WEIGHT_V2' AND
                    (o.AdjustmentVersion<>o.ConfirmedAdjustmentVersion
                     OR EXISTS(SELECT 1 FROM GOODS_ISSUE_DETAIL d JOIN ORDER_DETAIL l ON l.OrderDetailID=d.OrderDetailID
                        WHERE d.GoodsIssueID=g.GoodsIssueID AND l.IsCancelled=1)
                     OR EXISTS(SELECT 1 FROM ORDER_DETAIL l WHERE l.PurchaseOrderID=o.PurchaseOrderID AND l.IsCancelled=0
                        AND NOT EXISTS(SELECT 1 FROM GOODS_ISSUE_DETAIL d WHERE d.GoodsIssueID=g.GoodsIssueID AND d.OrderDetailID=l.OrderDetailID))))
                THROW 50512,'Customer confirmation and all remaining active lines are required before issue.',1;
        END;
        """
    ];
}
