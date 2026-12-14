START TRANSACTION;

ALTER TABLE purchase_order_lines ADD purchased_quantity numeric(15,3) NOT NULL DEFAULT 0.0;

UPDATE purchase_order_lines AS l SET purchased_quantity = s.quantity
FROM (
    SELECT g.purchase_order_line_id, SUM(r.quantity) AS quantity
    FROM purchase_record_lines AS r
    JOIN goods_receipt_lines AS g ON g.id = r.goods_receipt_line_id
    GROUP BY g.purchase_order_line_id
) AS s
WHERE l.id = s.purchase_order_line_id;

ALTER TABLE purchase_order_lines DROP CONSTRAINT ck_purchase_order_lines_received;

ALTER TABLE purchase_order_lines ADD CONSTRAINT ck_purchase_order_lines_received CHECK (received_quantity >= purchased_quantity AND received_quantity <= quantity);

ALTER TABLE purchase_order_lines ADD CONSTRAINT ck_purchase_order_lines_purchased CHECK (purchased_quantity >= 0);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261214071802_AddPurchasedQuantityToPurchaseOrderLines', '8.0.31');

COMMIT;

