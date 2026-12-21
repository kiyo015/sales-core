START TRANSACTION;

CREATE TRIGGER tr_supplier_invoices_matched_closed_month BEFORE UPDATE OF status ON supplier_invoices FOR EACH ROW
WHEN (NEW.status = 'Matched' AND OLD.status <> 'Matched') EXECUTE FUNCTION reject_closed_month('closing_date');

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261221011924_GuardMatchingInClosedMonths', '8.0.31');

COMMIT;

