namespace SalesCore.Application;

// 発注の API の入力と出力(2026-12-11)。金額は円。状態は英語の名前(Ordered など。受注と同じ)。

/// <summary>
/// 発注の登録。単価を省くと、発注日に有効な仕入単価(無ければ拒む。明細で入れてもらう)。入荷する倉庫は発注に1つ。
/// 発注日は省けない(省いた日付を 0001-01-01 にしない。入金日・見積日と同じ)。
/// </summary>
public sealed record CreatePurchaseOrder(string SupplierCode, string WarehouseCode, DateOnly? OrderedOn, IReadOnlyList<CreatePurchaseOrderLine>? Lines);

public sealed record CreatePurchaseOrderLine(string ProductCode, decimal Quantity, decimal? UnitCost = null);

public sealed record PurchaseOrderView(
    long Id, string Number, string Status, string SupplierCode, string WarehouseCode, DateOnly OrderedOn, decimal Amount,
    IReadOnlyList<PurchaseOrderLineView> Lines);

public sealed record PurchaseOrderLineView(long Id, string ProductCode, decimal Quantity, decimal UnitCost, decimal ReceivedQuantity, decimal RemainingQuantity);

/// <summary>発注の一覧の1行。金額は税抜合計。</summary>
public sealed record PurchaseOrderSummary(long Id, string Number, string Status, string SupplierCode, string WarehouseCode, DateOnly OrderedOn, decimal Amount);

// 入荷・検収と仕入(2026-12-14)。入荷日・検収日・合格の数は省けない(省いた値を 0001-01-01・0 にしない)

/// <summary>入荷。発注明細ごとに今回の入荷数。入荷日は発注日から日本時間の今日まで。</summary>
public sealed record ReceiveGoods(DateOnly? ReceivedOn, IReadOnlyList<ReceiveGoodsLine>? Lines);

public sealed record ReceiveGoodsLine(long PurchaseOrderLineId, decimal Quantity);

/// <summary>検収。入荷の全行に合格の数(0以上・入荷数以下)。検収日は入荷日から日本時間の今日まで。</summary>
public sealed record InspectGoods(DateOnly? InspectedOn, IReadOnlyList<InspectGoodsLine>? Lines);

public sealed record InspectGoodsLine(long GoodsReceiptLineId, decimal? AcceptedQuantity);

/// <summary>入荷。状態は Received(検収待ち)・Inspected(検収済)。仕入は検収で合格があれば立つ(赤伝でない元の仕入)。</summary>
public sealed record GoodsReceiptView(
    long Id, string Number, long PurchaseOrderId, string Status, DateOnly ReceivedOn, DateOnly? InspectedOn,
    IReadOnlyList<GoodsReceiptLineView> Lines, long? PurchaseRecordId);

public sealed record GoodsReceiptLineView(long Id, long PurchaseOrderLineId, string ProductCode, decimal Quantity, decimal? AcceptedQuantity);

/// <summary>仕入。金額は税抜(赤伝は負)。消費税は仕入先の請求書で丸める(Day72)。</summary>
public sealed record PurchaseRecordView(
    long Id, string Number, long GoodsReceiptId, string SupplierCode, string WarehouseCode, DateOnly RecordedOn, bool IsCancelled, long? ReversesId,
    decimal Amount, IReadOnlyList<PurchaseRecordLineView> Lines);

/// <summary>仕入明細。税率はパーセント(10% なら 10)。</summary>
public sealed record PurchaseRecordLineView(string ProductCode, decimal Quantity, decimal UnitCost, decimal TaxRate, decimal Amount);
