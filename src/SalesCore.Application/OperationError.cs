using Microsoft.EntityFrameworkCore;
using Npgsql;
using SalesCore.Domain;

namespace SalesCore.Application;

/// <summary>
/// 操作の誤りを、HTTP の状態コードと利用者に見せる理由にする。API と画面の両方がこれを使い、同じ扱いにそろえる。
/// 業務の誤り(Domain と Application の例外型)だけ理由を見せる。標準の ArgumentException・InvalidOperationException は
/// EF Core や LINQ も投げ、内部のメッセージが見えるので扱わない(<see cref="From"/> が null。API は 500、画面は決まった文言)。
/// </summary>
public sealed record OperationError(int Status, string Message)
{
    /// <summary>一意インデックス → 何が重なったか。インデックスを足したら、ここにも足す(OperationErrorTests が止める)。</summary>
    public static IReadOnlyDictionary<string, string> UniqueConstraints { get; } = new Dictionary<string, string>
    {
        ["IX_customers_code"] = "得意先コード",
        ["IX_products_code"] = "商品コード",
        ["IX_warehouses_code"] = "倉庫コード",
        ["IX_suppliers_code"] = "仕入先コード",
        ["IX_stocks_product_id_warehouse_id"] = "同じ商品・同じ倉庫の在庫",
        ["IX_stocktakes_warehouse_id"] = "同じ倉庫の実施中の棚卸", // 同時に2人が始めた時(2026-12-08)
        ["IX_stocktake_lines_stocktake_id_product_id"] = "1回の棚卸の同じ商品",
        ["IX_tax_categories_code"] = "税区分コード",
        ["IX_tax_rates_tax_category_id_valid_from"] = "同じ税区分・同じ開始日の税率",
        ["IX_invoices_billing_customer_id_closing_date"] = "同じ請求先・同じ締め日の請求書",
        ["IX_shipment_lines_shipment_id_sales_order_line_id"] = "1回の出荷の中の同じ受注明細",
        ["IX_sales_orders_number"] = "受注番号",
        ["IX_shipments_number"] = "出荷番号",
        ["IX_sales_records_number"] = "売上番号",
        ["IX_invoices_number"] = "請求書番号",
        ["IX_quotations_number"] = "見積番号",
        ["IX_sales_orders_quotation_id"] = "同じ見積からの受注",
        ["IX_receipts_number"] = "入金番号",
        ["IX_purchase_orders_number"] = "発注番号",
        ["IX_goods_receipts_number"] = "入荷番号",
        ["IX_purchase_records_number"] = "仕入番号",
        ["IX_purchase_records_reverses_id"] = "同じ仕入の取消", // 同時に2人が取り消した時(版数より先にこちらが止める)
        ["IX_purchase_records_goods_receipt_id"] = "同じ入荷の仕入", // 検収は1度だけ(入荷の版数より先にこちらが止めることがある。2026-12-16)
        ["IX_supplier_invoices_number"] = "仕入先の請求書の番号",
        ["IX_supplier_invoices_supplier_id_supplier_invoice_number"] = "同じ仕入先・同じ請求書番号の仕入先の請求書",
        ["IX_supplier_invoices_supplier_id_closing_date"] = "同じ仕入先・同じ締め日の仕入先の請求書",
        ["IX_supplier_invoice_tax_lines_supplier_invoice_id_tax_rate"] = "1枚の仕入先の請求書の同じ税率",
        ["IX_receipts_reverses_id"] = "同じ入金の取消", // 同時に2人が取り消した時(2026-11-20)
        ["IX_payments_number"] = "支払番号",
        ["IX_payments_reverses_id"] = "同じ支払の取消", // 同時に2人が取り消した時(版数より先にこちらが止めることがある。2026-12-17)
        ["IX_monthly_closings_month"] = "同じ月の月次締め", // 月次締めどうしは表のロックで1つずつだが、念のため(2026-11-26)
        ["IX_receivable_balances_monthly_closing_id_billing_customer_id"] = "1回の月次締めの同じ請求先の残高",
        ["IX_payable_balances_monthly_closing_id_supplier_id"] = "1回の月次締めの同じ仕入先の買掛金の残高",
    };

    public static OperationError? From(Exception exception) => exception switch
    {
        UnauthenticatedException e => new(401, e.Message), // ログインしていない・トークンの期限が切れた
        ForbiddenException e => new(403, e.Message), // 役割が足りない
        NotFoundException e => new(404, e.Message),
        InvalidInputException e => new(400, e.Message),
        BusinessRuleException e => new(409, e.Message), // 状態に合わない操作・コードの重複
        DbUpdateConcurrencyException => new(409, "ほかの人が先に変更した。読み直してからやり直す。"),
        // 確かめた後、保存までの間に、ほかの人が同じものを先に登録した(同じコードの得意先・同じ締め日の請求書など)
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } unique } =>
            new(409, $"{UniqueConstraints.GetValueOrDefault(unique.ConstraintName ?? "", "同じもの")}は、ほかの人が先に登録した。読み直してからやり直す。"),
        // 確かめた後、保存までの間に、ほかの人が期間の重なる得意先別単価を先に登録した(排他制約 ex_customer_prices_no_overlap)
        // 制約の名前で分ける(税率の ex_tax_rates_no_overlap に誤った理由を返さない。PR #24 の AIレビュー)
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation, ConstraintName: "ex_customer_prices_no_overlap" } } =>
            new(409, "ほかの人が先に登録した単価と期間が重なる。読み直してからやり直す。"),
        // 仕入単価も同じ(排他制約 ex_supplier_prices_no_overlap。2026-12-07)
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation, ConstraintName: "ex_supplier_prices_no_overlap" } } =>
            new(409, "ほかの人が先に登録した仕入単価と期間が重なる。読み直してからやり直す。"),
        // 確かめた後、保存までの間に、ほかの人が月次締めした(トリガー reject_closed_month が制約の名前を付けて止める)
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.CheckViolation, ConstraintName: "ck_closed_month" } } =>
            new(409, "月次締めした月の日付になった。読み直してからやり直す。"),
        // 月次締めの表のロックと、書く側の順番が逆になった時に、PostgreSQL が片方を止める。やり直せば通る(PR #31 の AIレビュー)
        _ when IsDeadlock(exception) => new(409, "ほかの操作と重なった。やり直す。"),
        // DB の桁あふれ(22003)は扱わない。入力の桁は Domain が理由つきで止める(SalesOrderLine.EnsureLine・MasterInput.UnitPrice)ので、
        // ここに来るのは入力でない値(集計など)。利用者の入力の誤りにしない(Day42 からの持ち越し。2026-11-17)
        _ => null,
    };

    // 月次締めのロックの時はそのまま届くが、保存の時は、EF がやり直せる失敗とみて DbUpdateException をさらに InvalidOperationException で包む
    // (2026-12-23 に本当に起こして分かった。それまでは書く側が止まると 409 にならなかった)。何段包まれても、一番内側で見分ける
    private static bool IsDeadlock(Exception exception) => exception.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected };
}
