using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SalesCore.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPayments : Migration
    {
        // 既存の仕入先の請求書の支払期限(Up の中の説明を見る)
        private const string FillDueDates = """
            UPDATE supplier_invoices AS i
            SET due_date = (date_trunc('month', i.closing_date) + make_interval(months => s.payment_months))::date
                + LEAST(s.payment_day,
                    EXTRACT(DAY FROM date_trunc('month', i.closing_date) + make_interval(months => s.payment_months + 1) - INTERVAL '1 day')::int) - 1
            FROM suppliers AS s
            WHERE s.id = i.supplier_id;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateSequence(
                name: "payment_number_seq",
                maxValue: 999999L);

            migrationBuilder.AddColumn<DateOnly>(
                name: "due_date",
                table: "supplier_invoices",
                type: "date",
                nullable: false,
                defaultValue: new DateOnly(1, 1, 1));

            // 既存の仕入先の請求書(2026-12-16 から)の支払期限を、仕入先の支払条件と締め日から入れる(0001-01-01 で残さない)。
            // Supplier.DueDateFor と同じ計算: 締め日の月から支払月だけ後の月の支払日(その月に無い日は末日。31 は月末)
            migrationBuilder.Sql(FillDueDates);

            migrationBuilder.AddColumn<decimal>(
                name: "paid_amount",
                table: "supplier_invoices",
                type: "numeric(15,0)",
                precision: 15,
                scale: 0,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateTable(
                name: "payments",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    supplier_id = table.Column<long>(type: "bigint", nullable: false),
                    paid_on = table.Column<DateOnly>(type: "date", nullable: false),
                    amount = table.Column<decimal>(type: "numeric(15,0)", precision: 15, scale: 0, nullable: false),
                    reverses_id = table.Column<long>(type: "bigint", nullable: true),
                    is_cancelled = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    number = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValueSql: "'PY-' || lpad(nextval('payment_number_seq')::text, 6, '0')"),
                    row_version = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_payments", x => x.id);
                    table.CheckConstraint("ck_payments_amount", "amount <> 0");
                    table.ForeignKey(
                        name: "FK_payments_payments_reverses_id",
                        column: x => x.reverses_id,
                        principalTable: "payments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_payments_suppliers_supplier_id",
                        column: x => x.supplier_id,
                        principalTable: "suppliers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "payment_allocations",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    supplier_invoice_id = table.Column<long>(type: "bigint", nullable: false),
                    amount = table.Column<decimal>(type: "numeric(15,0)", precision: 15, scale: 0, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    payment_id = table.Column<long>(type: "bigint", nullable: false),
                    row_version = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_payment_allocations", x => x.id);
                    table.ForeignKey(
                        name: "FK_payment_allocations_payments_payment_id",
                        column: x => x.payment_id,
                        principalTable: "payments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_payment_allocations_supplier_invoices_supplier_invoice_id",
                        column: x => x.supplier_invoice_id,
                        principalTable: "supplier_invoices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_supplier_invoices_paid",
                table: "supplier_invoices",
                sql: "(status = 'Matched' OR paid_amount = 0) AND ((total_amount >= 0 AND paid_amount BETWEEN 0 AND total_amount) OR (total_amount < 0 AND paid_amount BETWEEN total_amount AND 0))");

            migrationBuilder.CreateIndex(
                name: "IX_payment_allocations_payment_id",
                table: "payment_allocations",
                column: "payment_id");

            migrationBuilder.CreateIndex(
                name: "IX_payment_allocations_supplier_invoice_id",
                table: "payment_allocations",
                column: "supplier_invoice_id");

            migrationBuilder.CreateIndex(
                name: "IX_payments_number",
                table: "payments",
                column: "number",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_payments_reverses_id",
                table: "payments",
                column: "reverses_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_payments_supplier_id",
                table: "payments",
                column: "supplier_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "payment_allocations");

            migrationBuilder.DropTable(
                name: "payments");

            migrationBuilder.DropCheckConstraint(
                name: "ck_supplier_invoices_paid",
                table: "supplier_invoices");

            migrationBuilder.DropColumn(
                name: "due_date",
                table: "supplier_invoices");

            migrationBuilder.DropColumn(
                name: "paid_amount",
                table: "supplier_invoices");

            migrationBuilder.DropSequence(
                name: "payment_number_seq");
        }
    }
}
