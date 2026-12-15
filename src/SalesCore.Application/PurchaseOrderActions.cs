using SalesCore.Domain;

namespace SalesCore.Application;

/// <summary>
/// 画面が発注・入荷・仕入のボタンと入力の欄を出すか(2026-12-15)。状態は Domain(<see cref="PurchaseOrderStatusRules"/>)、
/// 役割は <see cref="Permissions"/> と同じ決まりで見る。
/// 隠すのは使い勝手のためで、守りはユースケースの入口(ボタンを出した後に状態が変われば、押しても 409)。
/// </summary>
public static class PurchaseOrderActions
{
    /// <summary>取消は発注済(入荷の累計が0の時)だけ(2026-12-11 本人の決定)。</summary>
    public static bool CanCancel(ICurrentUser user, PurchaseOrderView order) =>
        StatusOf(order).CanCancel() && Permissions.Allows(user, Operation.ManagePurchaseOrder);

    public static bool CanReceive(ICurrentUser user, PurchaseOrderView order) =>
        StatusOf(order).CanReceive() && Permissions.Allows(user, Operation.ReceiveGoods);

    /// <summary>検収は1つの入荷に1度だけ(検収待ちの間)。</summary>
    public static bool CanInspect(ICurrentUser user, GoodsReceiptView receipt) =>
        Enum.Parse<GoodsReceiptStatus>(receipt.Status) == GoodsReceiptStatus.Received && Permissions.Allows(user, Operation.ReceiveGoods);

    /// <summary>赤伝と、取り消し済みの仕入は取り消せない(2026-12-14 本人の決定)。実在庫が足りるかは押した時にユースケースが見る。</summary>
    public static bool CanCancelPurchase(ICurrentUser user, PurchaseRecordView record) =>
        record is { ReversesId: null, IsCancelled: false } && Permissions.Allows(user, Operation.CancelPurchase);

    private static PurchaseOrderStatus StatusOf(PurchaseOrderView order) => Enum.Parse<PurchaseOrderStatus>(order.Status);
}
