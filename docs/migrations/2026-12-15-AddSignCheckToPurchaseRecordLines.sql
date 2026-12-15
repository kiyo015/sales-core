START TRANSACTION;

ALTER TABLE purchase_record_lines ADD CONSTRAINT ck_purchase_record_lines_sign CHECK (quantity <> 0 AND quantity * amount >= 0);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261215015235_AddSignCheckToPurchaseRecordLines', '8.0.31');

COMMIT;

