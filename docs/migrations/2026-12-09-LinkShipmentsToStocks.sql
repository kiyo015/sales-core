START TRANSACTION;

UPDATE shipments
SET status = 'Cancelled', row_version = row_version + 1, updated_at = now(), updated_by = 'migration'
WHERE status = 'Instructed';

ALTER TABLE stocks ADD allocated_quantity numeric(15,3) NOT NULL DEFAULT 0.0;

ALTER TABLE stock_movements ADD shipment_line_id bigint;

ALTER TABLE stocks ADD CONSTRAINT ck_stocks_allocated CHECK (allocated_quantity >= 0 AND allocated_quantity <= on_hand_quantity);

CREATE INDEX "IX_stock_movements_shipment_line_id" ON stock_movements (shipment_line_id);

ALTER TABLE stock_movements ADD CONSTRAINT "FK_stock_movements_shipment_lines_shipment_line_id" FOREIGN KEY (shipment_line_id) REFERENCES shipment_lines (id) ON DELETE RESTRICT;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261209013521_LinkShipmentsToStocks', '8.0.31');

COMMIT;

