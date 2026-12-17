namespace SalesCore.Application;

/// <summary>ユースケースの操作。どの役割ができるかは <see cref="Permissions"/>。</summary>
public enum Operation
{
    ViewSalesOrder,
    RegisterSalesOrder,
    CancelSalesOrder,
    ApproveSalesOrder,
    ApprovePendingSalesOrder,
    InstructShipment,
    ConfirmShipment,
    CancelShipment,
    ViewShipment,
    CloseInvoice,
    ViewInvoice,
    ViewMasters,
    RegisterMaster,
    RegisterCustomerPrice,
    InvalidateCustomerPrice,
    ViewQuotation,
    ManageQuotation,
    ViewReceipt,
    RegisterReceipt,
    CancelReceipt,
    CloseMonth,
    ViewReceivableBalance,
    ViewPurchasing,
    ManageSupplier,
    Stocktake,
    ManagePurchaseOrder,
    ReceiveGoods,
    CancelPurchase,
    MatchSupplierInvoice,
    Pay,
}

/// <summary>ログインしていない利用者の操作(API は 401)。</summary>
public sealed class UnauthenticatedException() : Exception("ログインしていない。");

/// <summary>役割が足りない操作(API は 403)。</summary>
public sealed class ForbiddenException(string message) : Exception(message);

/// <summary>
/// 役割ごとにできる操作(業務ルール集「8.」の「役割」の表)。ユースケースの入口で <see cref="Require"/> を呼ぶ。
/// 画面と API の両方がユースケースを通るので、ここで止めれば両方の経路に効く。
/// </summary>
public static class Permissions
{
    // 参照は全員(購買も。2026-12-04 本人の決定)
    private static readonly string[] Everyone = [Roles.Sales, Roles.Accounting, Roles.Purchasing, Roles.Admin];

    // 業務ルール集の表と同じ内容。PermissionTests が表を読んで、ここと食い違えば落ちる
    private static readonly Dictionary<Operation, string[]> Allowed = new()
    {
        // 受注・出荷・請求書の参照
        [Operation.ViewSalesOrder] = Everyone,
        [Operation.ViewShipment] = Everyone,
        [Operation.ViewInvoice] = Everyone,
        // 受注の登録・取消、受注の承認(税抜合計100万円未満 = 受付の受注)
        [Operation.RegisterSalesOrder] = [Roles.Sales, Roles.Admin],
        [Operation.CancelSalesOrder] = [Roles.Sales, Roles.Admin],
        [Operation.ApproveSalesOrder] = [Roles.Sales, Roles.Admin],
        // 受注の承認(税抜合計100万円以上 = 承認待ちの受注。100万円は基準額の既定値)
        [Operation.ApprovePendingSalesOrder] = [Roles.Admin],
        // 出荷の指示・確定・取消
        [Operation.InstructShipment] = [Roles.Sales, Roles.Admin],
        [Operation.ConfirmShipment] = [Roles.Sales, Roles.Admin],
        [Operation.CancelShipment] = [Roles.Sales, Roles.Admin],
        // 締め請求
        [Operation.CloseInvoice] = [Roles.Accounting, Roles.Admin],
        // マスタ(得意先・商品・倉庫・得意先別単価)の参照と、マスタ(得意先・商品・倉庫)の登録・変更
        [Operation.ViewMasters] = Everyone,
        [Operation.RegisterMaster] = [Roles.Admin],
        // 得意先別単価の登録・無効化(2026-11-13・11-16 本人の決定)
        [Operation.RegisterCustomerPrice] = [Roles.Admin],
        [Operation.InvalidateCustomerPrice] = [Roles.Admin],
        // 見積・入金・売掛金の残高の参照(2026-11-13 本人の決定。売掛金の残高は 2026-11-27 に作った)
        [Operation.ViewQuotation] = Everyone,
        [Operation.ViewReceipt] = Everyone,
        [Operation.ViewReceivableBalance] = Everyone,
        // 見積の登録・変更・提出・失注・受注化(2026-11-13・11-17 本人の決定。受注の登録と同じ)
        [Operation.ManageQuotation] = [Roles.Sales, Roles.Admin],
        // 入金の登録・取消(2026-11-13 本人の決定。締め請求と同じ)
        [Operation.RegisterReceipt] = [Roles.Accounting, Roles.Admin],
        [Operation.CancelReceipt] = [Roles.Accounting, Roles.Admin],
        // 月次締め(2026-11-13 本人の決定。締め請求と同じ)
        [Operation.CloseMonth] = [Roles.Accounting, Roles.Admin],
        // 段階4の参照(仕入先・仕入単価から。在庫・発注などは作った日に同じ操作で確かめる。2026-12-04 本人の決定)
        [Operation.ViewPurchasing] = Everyone,
        // 仕入先・仕入単価の登録・変更(2026-12-03 本人の決定。得意先別単価と同じ管理者だけ)
        [Operation.ManageSupplier] = [Roles.Admin],
        // 棚卸(開始・数える・確定・中止。2026-12-04 本人の決定。在庫を数えるのは現場の購買)
        [Operation.Stocktake] = [Roles.Purchasing, Roles.Admin],
        // 発注の登録・取消(2026-12-03 本人の決定。発注・入荷・検収は購買)。承認は無い(2026-12-11 本人の決定)
        [Operation.ManagePurchaseOrder] = [Roles.Purchasing, Roles.Admin],
        // 入荷・検収(2026-12-03 本人の決定。発注・入荷・検収は購買)
        [Operation.ReceiveGoods] = [Roles.Purchasing, Roles.Admin],
        // 仕入の取消(2026-12-14 本人の決定。入荷・検収と同じ。検収した人が自分の誤りを直せる)
        [Operation.CancelPurchase] = [Roles.Purchasing, Roles.Admin],
        // 仕入先の請求書の登録・照合(照合し直し・不一致の取消も。2026-12-03 本人の決定。照合と支払は経理)
        [Operation.MatchSupplierInvoice] = [Roles.Accounting, Roles.Admin],
        // 支払の登録・取消(2026-12-03 本人の決定。照合と支払は経理。作ったのは 2026-12-17)
        [Operation.Pay] = [Roles.Accounting, Roles.Admin],
    };

    // 表に無い操作は管理者だけ(書き忘れた時に、拒む側に倒す。業務ルール集「役割」)
    private static readonly string[] Default = [Roles.Admin];

    /// <summary>ログインしていなければ <see cref="UnauthenticatedException"/>、役割が足りなければ <see cref="ForbiddenException"/>。</summary>
    public static void Require(ICurrentUser user, Operation operation)
    {
        if (!user.IsAuthenticated) throw new UnauthenticatedException();
        var allowed = Allowed.GetValueOrDefault(operation, Default);
        if (!Allows(user, operation))
        {
            throw new ForbiddenException($"この操作({operation})は {string.Join("・", allowed)} だけができる。");
        }
    }

    /// <summary>
    /// 操作できるか。画面がメニューやボタンを出すかを決めるのに使う(使い勝手のため。守りは <see cref="Require"/>)。
    /// 同じ表から決めるので、出したボタンが入口で拒まれることはない。
    /// </summary>
    public static bool Allows(ICurrentUser user, Operation operation) =>
        user.IsAuthenticated && Allowed.GetValueOrDefault(operation, Default).Any(user.IsInRole);
}
