using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalesCore.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GuardMatchingInClosedMonths : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 照合し直しは仕入先の請求書の行の UPDATE なので、INSERT だけを見る tr_supplier_invoices_closed_month は止めない。
            // 状態が照合済に変わる UPDATE を、締め日が締めた月なら止める(2026-12-21 本人の決定。決定3「DB のトリガーでも止める」にそろえる)。
            // 支払で払った額が変わる UPDATE は止めない(今月の支払が締めた月の請求書に充たるのは正しい)
            migrationBuilder.Sql("""
                CREATE TRIGGER tr_supplier_invoices_matched_closed_month BEFORE UPDATE OF status ON supplier_invoices FOR EACH ROW
                WHEN (NEW.status = 'Matched' AND OLD.status <> 'Matched') EXECUTE FUNCTION reject_closed_month('closing_date');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER tr_supplier_invoices_matched_closed_month ON supplier_invoices;");
        }
    }
}
