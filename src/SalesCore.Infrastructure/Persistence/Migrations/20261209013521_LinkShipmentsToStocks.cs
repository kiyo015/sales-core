using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalesCore.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// 出荷と在庫の連動(2026-12-09)。在庫に引当済みを足し(0以上・実在庫以下)、出荷の確定の出庫から出荷明細を指す。
    /// 移行の前に指示したまま確定していない出荷は、引当が無いので取消にする(2026-12-09 本人の決定。消さず状態だけ変える)。
    /// 棚卸で在庫を入れてから、指示し直す。業務の操作ではないので監査ログは残さず、直した人は migration にする。
    /// 巻き戻しても、取消にした出荷は指示に戻さない(<see cref="Down"/>)。
    /// </summary>
    public partial class LinkShipmentsToStocks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE shipments
                SET status = 'Cancelled', row_version = row_version + 1, updated_at = now(), updated_by = 'migration'
                WHERE status = 'Instructed';
                """);

            migrationBuilder.AddColumn<decimal>(
                name: "allocated_quantity",
                table: "stocks",
                type: "numeric(15,3)",
                precision: 15,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<long>(
                name: "shipment_line_id",
                table: "stock_movements",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_stocks_allocated",
                table: "stocks",
                sql: "allocated_quantity >= 0 AND allocated_quantity <= on_hand_quantity");

            migrationBuilder.CreateIndex(
                name: "IX_stock_movements_shipment_line_id",
                table: "stock_movements",
                column: "shipment_line_id");

            migrationBuilder.AddForeignKey(
                name: "FK_stock_movements_shipment_lines_shipment_line_id",
                table: "stock_movements",
                column: "shipment_line_id",
                principalTable: "shipment_lines",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // 取消にした出荷は戻さない(どれが移行で取消になったかは updated_by = 'migration' で分かる)
            migrationBuilder.DropForeignKey(
                name: "FK_stock_movements_shipment_lines_shipment_line_id",
                table: "stock_movements");

            migrationBuilder.DropCheckConstraint(
                name: "ck_stocks_allocated",
                table: "stocks");

            migrationBuilder.DropIndex(
                name: "IX_stock_movements_shipment_line_id",
                table: "stock_movements");

            migrationBuilder.DropColumn(
                name: "allocated_quantity",
                table: "stocks");

            migrationBuilder.DropColumn(
                name: "shipment_line_id",
                table: "stock_movements");
        }
    }
}
