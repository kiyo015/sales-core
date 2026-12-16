using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SalesCore.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSupplierInvoices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_purchase_records_goods_receipt_id",
                table: "purchase_records");

            migrationBuilder.CreateSequence(
                name: "supplier_invoice_number_seq",
                maxValue: 999999L);

            migrationBuilder.AddColumn<long>(
                name: "supplier_invoice_id",
                table: "purchase_records",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "supplier_invoices",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    supplier_id = table.Column<long>(type: "bigint", nullable: false),
                    supplier_invoice_number = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    closing_date = table.Column<DateOnly>(type: "date", nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    total_amount = table.Column<decimal>(type: "numeric(15,0)", precision: 15, scale: 0, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    number = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValueSql: "'SI-' || lpad(nextval('supplier_invoice_number_seq')::text, 6, '0')"),
                    row_version = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_supplier_invoices", x => x.id);
                    table.ForeignKey(
                        name: "FK_supplier_invoices_suppliers_supplier_id",
                        column: x => x.supplier_id,
                        principalTable: "suppliers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "supplier_invoice_tax_lines",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    tax_rate = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false),
                    taxable_amount = table.Column<decimal>(type: "numeric(15,0)", precision: 15, scale: 0, nullable: false),
                    tax_amount = table.Column<decimal>(type: "numeric(15,0)", precision: 15, scale: 0, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    row_version = table.Column<int>(type: "integer", nullable: false),
                    supplier_invoice_id = table.Column<long>(type: "bigint", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_supplier_invoice_tax_lines", x => x.id);
                    table.ForeignKey(
                        name: "FK_supplier_invoice_tax_lines_supplier_invoices_supplier_invoi~",
                        column: x => x.supplier_invoice_id,
                        principalTable: "supplier_invoices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_purchase_records_goods_receipt_id",
                table: "purchase_records",
                column: "goods_receipt_id",
                unique: true,
                filter: "reverses_id IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_purchase_records_supplier_invoice_id",
                table: "purchase_records",
                column: "supplier_invoice_id");

            migrationBuilder.CreateIndex(
                name: "IX_supplier_invoice_tax_lines_supplier_invoice_id_tax_rate",
                table: "supplier_invoice_tax_lines",
                columns: new[] { "supplier_invoice_id", "tax_rate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_supplier_invoices_number",
                table: "supplier_invoices",
                column: "number",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_supplier_invoices_supplier_id_closing_date",
                table: "supplier_invoices",
                columns: new[] { "supplier_id", "closing_date" },
                unique: true,
                filter: "status <> 'Cancelled'");

            migrationBuilder.CreateIndex(
                name: "IX_supplier_invoices_supplier_id_supplier_invoice_number",
                table: "supplier_invoices",
                columns: new[] { "supplier_id", "supplier_invoice_number" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_purchase_records_supplier_invoices_supplier_invoice_id",
                table: "purchase_records",
                column: "supplier_invoice_id",
                principalTable: "supplier_invoices",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_purchase_records_supplier_invoices_supplier_invoice_id",
                table: "purchase_records");

            migrationBuilder.DropTable(
                name: "supplier_invoice_tax_lines");

            migrationBuilder.DropTable(
                name: "supplier_invoices");

            migrationBuilder.DropIndex(
                name: "IX_purchase_records_goods_receipt_id",
                table: "purchase_records");

            migrationBuilder.DropIndex(
                name: "IX_purchase_records_supplier_invoice_id",
                table: "purchase_records");

            migrationBuilder.DropColumn(
                name: "supplier_invoice_id",
                table: "purchase_records");

            migrationBuilder.DropSequence(
                name: "supplier_invoice_number_seq");

            migrationBuilder.CreateIndex(
                name: "IX_purchase_records_goods_receipt_id",
                table: "purchase_records",
                column: "goods_receipt_id");
        }
    }
}
