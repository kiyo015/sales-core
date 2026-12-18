using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SalesCore.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPayableBalances : Migration
    {
        // 売掛金だけを確定した月次締めの月に、仕入・支払・照合済の仕入先の請求書があれば止める(2026-12-18 本人の決定)。
        // その月の買掛金の残高が無いまま次の月を締めると、期首が0になって残高が食い違うため。止まったら、本人に相談する
        // (月次締めは取り消さない決まりなので、何もしないで通すことはしない)。PayableClosingTests が同じ SQL を流して確かめる
        public const string RejectPurchasingInClosedMonths = """
            DO $$
            DECLARE
                closed date := (SELECT max(month) FROM monthly_closings);
                found text;
            BEGIN
                IF closed IS NULL THEN
                    RETURN;
                END IF;
                SELECT string_agg(what, '、') INTO found FROM (
                    SELECT '仕入 ' || count(*) || '件' AS what FROM purchase_records WHERE recorded_on < (closed + interval '1 month')::date HAVING count(*) > 0
                    UNION ALL
                    SELECT '支払 ' || count(*) || '件' FROM payments WHERE paid_on < (closed + interval '1 month')::date HAVING count(*) > 0
                    UNION ALL
                    SELECT '照合済の仕入先の請求書 ' || count(*) || '件' FROM supplier_invoices
                    WHERE status = 'Matched' AND closing_date < (closed + interval '1 month')::date HAVING count(*) > 0
                ) AS t;
                IF found IS NOT NULL THEN
                    RAISE EXCEPTION '月次締めした % 以前の日付の購買の取引がある(%)。買掛金の残高を足す前に、本人に相談する', to_char(closed, 'YYYY-MM'), found;
                END IF;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RejectPurchasingInClosedMonths);

            migrationBuilder.CreateTable(
                name: "payable_balances",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    supplier_id = table.Column<long>(type: "bigint", nullable: false),
                    opening = table.Column<decimal>(type: "numeric(15,0)", precision: 15, scale: 0, nullable: false),
                    purchases = table.Column<decimal>(type: "numeric(15,0)", precision: 15, scale: 0, nullable: false),
                    tax = table.Column<decimal>(type: "numeric(15,0)", precision: 15, scale: 0, nullable: false),
                    paid = table.Column<decimal>(type: "numeric(15,0)", precision: 15, scale: 0, nullable: false),
                    closing = table.Column<decimal>(type: "numeric(15,0)", precision: 15, scale: 0, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    monthly_closing_id = table.Column<long>(type: "bigint", nullable: false),
                    row_version = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_payable_balances", x => x.id);
                    table.CheckConstraint("ck_payable_balances_closing", "closing = opening + purchases + tax - paid");
                    table.ForeignKey(
                        name: "FK_payable_balances_monthly_closings_monthly_closing_id",
                        column: x => x.monthly_closing_id,
                        principalTable: "monthly_closings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_payable_balances_suppliers_supplier_id",
                        column: x => x.supplier_id,
                        principalTable: "suppliers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_payable_balances_monthly_closing_id_supplier_id",
                table: "payable_balances",
                columns: new[] { "monthly_closing_id", "supplier_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_payable_balances_supplier_id",
                table: "payable_balances",
                column: "supplier_id");

            // 締めた月の日付の仕入・支払・仕入先の請求書を止める(2026-12-18 本人の決定。売掛金と同じ reject_closed_month を使う)。
            // 仕入先の請求書は締め日で見る(照合し直しは INSERT ではないので、ユースケースの EnsureOpen だけが止める)。
            // AddPayments で足した支払期限の列の既定値(-infinity)は、既存の行に入れた後は要らないので外す(PR #47 の Minor 3)
            migrationBuilder.Sql("""
                CREATE TRIGGER tr_purchase_records_closed_month BEFORE INSERT ON purchase_records FOR EACH ROW EXECUTE FUNCTION reject_closed_month('recorded_on');
                CREATE TRIGGER tr_payments_closed_month BEFORE INSERT ON payments FOR EACH ROW EXECUTE FUNCTION reject_closed_month('paid_on');
                CREATE TRIGGER tr_supplier_invoices_closed_month BEFORE INSERT ON supplier_invoices FOR EACH ROW EXECUTE FUNCTION reject_closed_month('closing_date');
                ALTER TABLE supplier_invoices ALTER COLUMN due_date DROP DEFAULT;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE supplier_invoices ALTER COLUMN due_date SET DEFAULT '-infinity'; -- AddPayments が入れた既定値(DateOnly(1, 1, 1) は -infinity になる)
                DROP TRIGGER tr_supplier_invoices_closed_month ON supplier_invoices;
                DROP TRIGGER tr_payments_closed_month ON payments;
                DROP TRIGGER tr_purchase_records_closed_month ON purchase_records;
                """);

            migrationBuilder.DropTable(
                name: "payable_balances");
        }
    }
}
