using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalesCore.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPurchasedQuantityToPurchaseOrderLines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "purchased_quantity",
                table: "purchase_order_lines",
                type: "numeric(15,3)",
                precision: 15,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            // 今ある仕入(赤伝は負)の数を、発注の明細の仕入の累計に入れる
            migrationBuilder.Sql("""
                UPDATE purchase_order_lines AS l SET purchased_quantity = s.quantity
                FROM (
                    SELECT g.purchase_order_line_id, SUM(r.quantity) AS quantity
                    FROM purchase_record_lines AS r
                    JOIN goods_receipt_lines AS g ON g.id = r.goods_receipt_line_id
                    GROUP BY g.purchase_order_line_id
                ) AS s
                WHERE l.id = s.purchase_order_line_id;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "ck_purchase_order_lines_received",
                table: "purchase_order_lines");

            migrationBuilder.AddCheckConstraint(
                name: "ck_purchase_order_lines_received",
                table: "purchase_order_lines",
                sql: "received_quantity >= purchased_quantity AND received_quantity <= quantity");

            migrationBuilder.AddCheckConstraint(
                name: "ck_purchase_order_lines_purchased",
                table: "purchase_order_lines",
                sql: "purchased_quantity >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_purchase_order_lines_purchased",
                table: "purchase_order_lines");

            migrationBuilder.DropCheckConstraint(
                name: "ck_purchase_order_lines_received",
                table: "purchase_order_lines");

            migrationBuilder.AddCheckConstraint(
                name: "ck_purchase_order_lines_received",
                table: "purchase_order_lines",
                sql: "received_quantity >= 0 AND received_quantity <= quantity");

            migrationBuilder.DropColumn(
                name: "purchased_quantity",
                table: "purchase_order_lines");
        }
    }
}
